\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '1min';
SET LOCAL search_path = public, pg_catalog, pg_temp;
SET LOCAL timezone = 'UTC';
SELECT pg_advisory_xact_lock(941221);

CREATE TEMP TABLE expected_migrations (name text PRIMARY KEY) ON COMMIT DROP;
INSERT INTO pg_temp.expected_migrations (name) VALUES
('001_initial.sql'),
('002_project_isolation.sql'),
('003_instance_settings.sql'),
('004_conversation_automation.sql'),
('005_hub_workflow.sql'),
('006_retrieval_telemetry.sql'),
('007_dashboard_polling_cadence.sql'),
('008_security_multi_tenant_tokens.sql'),
('009_user_ownership_and_dashboard_users.sql'),
('010_telemetry_retention_maintenance.sql'),
('011_retrieval_telemetry_daily_summaries.sql'),
('012_retrieval_telemetry_partition_readiness.sql'),
('013_embedding_usage_hourly.sql'),
('014_chatgpt_oauth_clients.sql'),
('015_agent_connectivity.sql'),
('016_project_discussions.sql'),
('017_project_work_items.sql'),
('018_project_work_item_checklists.sql'),
('019_chatgpt_oauth_token_state.sql'),
('020_hub_workflow_ownership.sql'),
('020_project_lifecycle_archival.sql'),
('021_full_knowledge_governance.sql'),
('021_mcp_tool_call_telemetry.sql'),
('022_governance_terminal_convergence.sql'),
('023_governance_live_overlay.sql'),
('024_governance_batch_executor.sql'),
('025_governance_review_generations.sql'),
('026_autonomous_governance_retention.sql'),
('027_governance_run_receipts.sql'),
('028_governance_run_receipt_outcome_recovery.sql'),
('029_governance_scope_binding_receipts.sql'),
('030_governance_exception_observability.sql'),
('031_governance_exception_delta.sql'),
('032_retention_worker_claims.sql'),
('033_authority_supersession.sql'),
('034_scheduled_governance_reliability.sql'),
('035_governance_evidence_aging.sql'),
('036_conversation_automation_tenant_scope.sql'),
('037_natural_origin_evidence_ledger.sql'),
('038_governance_evidence_integrity.sql'),
('039_scheduled_acceptance_receipt_evidence.sql'),
('040_agent_skills.sql'),
('041_scheduled_governance_authority_epochs.sql'),
('041a_memory_score_reconciliation.sql'),
('042_memory_score_contract.sql'),
('043_agent_execution.sql'),
('044_project_work_item_definition_state.sql'),
('045_platform_foundation_a.sql'),
('046_managed_storage_encryption_gateway.sql'),
('047_managed_files_dlp_tag_governance.sql'),
('048_secrets_ssh_password_step_up.sql'),
('049_mfa_totp_webauthn.sql'),
('050_platform_foundation_c_agent_resources.sql'),
('051_legacy_artifact_managed_file_cutover.sql'),
('052_conversation_adjudication.sql'),
('053_durable_cache_revisions.sql'),
('054_dashboard_graph_projection.sql'),
('055_cache_metrics.sql'),
('056_project_identity.sql'),
('057_request_arrival_observations.sql'),
('058_request_arrival_clock_v2.sql'),
('059_work_item_editing_core.sql'),
('060_work_item_proposal_dispatch.sql'),
('061_clear_legacy_dashboard_seed_credential.sql'),
('062_managed_download_file_version_pin.sql'),
('063_managed_chunk_locator_format.sql'),
('064_memory_edit_receipts.sql'),
('065_skill_canonical_tag_assignment_receipts.sql'),
('066_managed_object_reclaim_claims.sql'),
('067_skill_canonical_tag_binding_receipts.sql'),
('068_canonical_tag_merge_receipts.sql'),
('069_background_runs_recent_scope.sql'),
('070_managed_ciphertext_audit_state.sql'),
('071_file_canonical_tag_assignment_receipts.sql'),
('072_memory_canonical_tag_assignment_receipts.sql'),
('073_scheduled_governance_resource_claims.sql'),
('074_scheduled_governance_request_effect_budget.sql'),
('075_scheduled_governance_pending_insights.sql'),
('076_conversation_adjudication_source_version.sql')
;
SELECT set_config('qa.retained_fingerprint', :'retained_fingerprint', true);

CREATE FUNCTION pg_temp.qa_assert_state(allow_retained boolean) RETURNS boolean
LANGUAGE plpgsql AS $guard$
DECLARE
    migration_name constant text := '077_canonical_tag_telemetry_event_metadata.sql';
    event_table regclass := to_regclass('public.canonical_tag_telemetry_events');
    retained_fingerprint text;
    migrated boolean;
    column_count integer;
    exact_column_count integer;
    constraint_count integer;
    exact_constraint_count integer;
BEGIN
    IF event_table IS NULL THEN
        RAISE EXCEPTION '077 QA event table absent';
    END IF;

    SELECT EXISTS (SELECT FROM public.schema_migrations WHERE name = migration_name) INTO migrated;
    IF EXISTS (
        SELECT name FROM pg_temp.expected_migrations
        EXCEPT SELECT name FROM public.schema_migrations
    ) OR EXISTS (
        SELECT name FROM public.schema_migrations WHERE name <> migration_name
        EXCEPT SELECT name FROM pg_temp.expected_migrations
    ) THEN
        RAISE EXCEPTION '077 QA migration names differ';
    END IF;

    SELECT encode(sha256(convert_to(string_agg(
        name || '|' || to_char(applied_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
        E'\n' ORDER BY name COLLATE "C"), 'UTF8')), 'hex')
    INTO retained_fingerprint
    FROM public.schema_migrations WHERE name <> migration_name;
    IF retained_fingerprint IS DISTINCT FROM current_setting('qa.retained_fingerprint') THEN
        RAISE EXCEPTION '077 QA retained UTC fingerprint differs';
    END IF;

    SELECT count(*), count(*) FILTER (WHERE NOT attnotnull AND NOT atthasdef AND
        ((attname = 'result_count' AND format_type(atttypid, atttypmod) = 'integer') OR
         (attname = 'locale' AND format_type(atttypid, atttypmod) = 'character varying(64)')))
    INTO column_count, exact_column_count
    FROM pg_attribute
    WHERE attrelid = event_table AND attnum > 0 AND NOT attisdropped
      AND attname IN ('result_count', 'locale');

    SELECT count(*), count(*) FILTER (WHERE contype = 'c' AND NOT convalidated
        AND pg_get_expr(conbin, conrelid) = '(result_count >= 0)')
    INTO constraint_count, exact_constraint_count
    FROM pg_constraint
    WHERE conrelid = event_table AND conname = 'ck_canonical_tag_telemetry_result_count';

    IF migrated AND column_count = 2 AND exact_column_count = 2
        AND constraint_count = 1 AND exact_constraint_count = 1 THEN
        RETURN false;
    END IF;
    IF allow_retained AND NOT migrated AND column_count = 0 AND constraint_count = 0 THEN
        RETURN true;
    END IF;
    RAISE EXCEPTION '077 QA ledger and catalog state disagree';
END;
$guard$;

SELECT pg_temp.qa_assert_state(true) AS apply_077 \gset
\if :apply_077
ALTER TABLE canonical_tag_telemetry_events
    ADD COLUMN result_count integer NULL,
    ADD COLUMN locale varchar(64) NULL,
    ADD CONSTRAINT ck_canonical_tag_telemetry_result_count
        CHECK (result_count >= 0) NOT VALID;
INSERT INTO public.schema_migrations (name) VALUES ('077_canonical_tag_telemetry_event_metadata.sql');
\endif

SELECT pg_temp.qa_assert_state(false);
COMMIT;
