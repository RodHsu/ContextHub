-- Can be built concurrently before applying this transactional migration.
CREATE INDEX IF NOT EXISTS ix_activity_projection_resumable_runs
    ON authority.background_runs (tenant_id, public.project_identity_key(project_id), mode, created_at DESC)
    WHERE job_type = 'activity-v1' AND status IN ('Running', 'RetryScheduled');

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_index
        WHERE indexrelid = 'authority.ix_activity_projection_resumable_runs'::regclass AND indisvalid
    ) THEN
        RAISE EXCEPTION 'The activity projection resumable index is invalid';
    END IF;
END;
$$;

ALTER TABLE monitoring.projection_states
    ADD COLUMN reconciliation_anchor_at timestamptz,
    ADD COLUMN incremental_run_revision bigint NOT NULL DEFAULT 0,
    ADD COLUMN full_run_revision bigint NOT NULL DEFAULT 0;
