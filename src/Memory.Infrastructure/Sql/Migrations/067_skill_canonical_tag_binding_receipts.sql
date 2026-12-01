CREATE TABLE IF NOT EXISTS skill_canonical_tag_binding_receipts (
    id uuid PRIMARY KEY,
    tenant_id uuid NOT NULL,
    actor_user_id uuid NOT NULL,
    project_id text NOT NULL,
    project_key text COLLATE "C" NOT NULL,
    skill_id uuid NOT NULL,
    definition_id uuid NOT NULL,
    binding_id uuid NOT NULL,
    request_id text COLLATE "C" NOT NULL,
    operation text NOT NULL,
    restores_removal_receipt_id uuid REFERENCES skill_canonical_tag_binding_receipts (id),
    previous_definition_revision bigint NOT NULL,
    definition_revision bigint NOT NULL,
    changed_at timestamptz NOT NULL,
    CONSTRAINT ck_skill_canonical_tag_binding_receipt_scope CHECK (
        length(project_key) > 0 AND project_key = public.project_identity_key(project_id)
    ),
    CONSTRAINT ck_skill_canonical_tag_binding_receipt_request CHECK (
        request_id ~ '^[A-Za-z0-9_.-]{1,128}$'
    ),
    CONSTRAINT ck_skill_canonical_tag_binding_receipt_operation CHECK (
        (operation = 'Remove' AND restores_removal_receipt_id IS NULL) OR
        (operation = 'Restore' AND restores_removal_receipt_id IS NOT NULL)
    ),
    CONSTRAINT ck_skill_canonical_tag_binding_receipt_revision CHECK (
        previous_definition_revision > 0 AND definition_revision::numeric = previous_definition_revision::numeric + 1
    )
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_skill_canonical_tag_binding_receipt_request
    ON skill_canonical_tag_binding_receipts (tenant_id, actor_user_id, project_key, request_id);

CREATE UNIQUE INDEX IF NOT EXISTS ux_skill_canonical_tag_binding_receipt_revision
    ON skill_canonical_tag_binding_receipts (binding_id, definition_revision);

CREATE UNIQUE INDEX IF NOT EXISTS ux_skill_canonical_tag_binding_receipt_restoration
    ON skill_canonical_tag_binding_receipts (restores_removal_receipt_id);

CREATE INDEX IF NOT EXISTS ix_skill_canonical_tag_binding_receipt_skill
    ON skill_canonical_tag_binding_receipts (tenant_id, actor_user_id, project_key, skill_id);

DROP TRIGGER IF EXISTS trg_skill_canonical_tag_binding_receipt_immutable ON skill_canonical_tag_binding_receipts;
CREATE TRIGGER trg_skill_canonical_tag_binding_receipt_immutable
    BEFORE UPDATE OR DELETE ON skill_canonical_tag_binding_receipts
    FOR EACH ROW EXECUTE FUNCTION audit.reject_immutable_mutation();
