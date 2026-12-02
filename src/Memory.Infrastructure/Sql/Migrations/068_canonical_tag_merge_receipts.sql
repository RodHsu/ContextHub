CREATE TABLE IF NOT EXISTS canonical_tag_merge_receipts (
    id uuid PRIMARY KEY,
    tenant_id uuid NOT NULL,
    actor_user_id uuid NOT NULL,
    project_id text NOT NULL,
    project_key text COLLATE "C" NOT NULL,
    request_id text COLLATE "C" NOT NULL,
    source_id uuid NOT NULL,
    target_id uuid NOT NULL,
    source_revision bigint NOT NULL,
    target_revision bigint NOT NULL,
    impact_sha256 text COLLATE "C" NOT NULL,
    affected_bindings integer NOT NULL,
    conflicting_bindings integer NOT NULL,
    applied_at timestamptz NOT NULL,
    CONSTRAINT ck_canonical_tag_merge_scope CHECK (
        length(project_key) > 0 AND project_key = public.project_identity_key(project_id)
    ),
    CONSTRAINT ck_canonical_tag_merge_request CHECK (request_id ~ '^[A-Za-z0-9_.-]{1,128}$'),
    CONSTRAINT ck_canonical_tag_merge_pair CHECK (source_id <> target_id AND source_revision > 0 AND target_revision > 0),
    CONSTRAINT ck_canonical_tag_merge_impact CHECK (impact_sha256 ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ck_canonical_tag_merge_counts CHECK (affected_bindings >= conflicting_bindings AND conflicting_bindings >= 0)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_canonical_tag_merge_receipt_request
    ON canonical_tag_merge_receipts (tenant_id, actor_user_id, project_key, request_id);

DROP TRIGGER IF EXISTS trg_canonical_tag_merge_receipt_immutable ON canonical_tag_merge_receipts;
CREATE TRIGGER trg_canonical_tag_merge_receipt_immutable
    BEFORE UPDATE OR DELETE ON canonical_tag_merge_receipts
    FOR EACH ROW EXECUTE FUNCTION audit.reject_immutable_mutation();
