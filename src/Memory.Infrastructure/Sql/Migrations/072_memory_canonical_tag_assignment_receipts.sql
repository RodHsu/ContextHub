CREATE TABLE memory_canonical_tag_assignment_audits (
    id uuid PRIMARY KEY,
    tenant_id uuid NOT NULL,
    actor_user_id uuid NOT NULL,
    project_id text NOT NULL,
    project_key text COLLATE "C" NOT NULL,
    resource_type text NOT NULL,
    target_id uuid NOT NULL,
    target_version integer NOT NULL,
    definition_id uuid NOT NULL,
    binding_id uuid NOT NULL,
    request_id text COLLATE "C" NOT NULL,
    previous_definition_revision bigint NOT NULL,
    definition_revision bigint NOT NULL,
    assigned_at timestamptz NOT NULL,
    CONSTRAINT ck_memory_canonical_tag_assignment_scope CHECK (
        length(project_key) > 0 AND project_key = public.project_identity_key(project_id) AND
        resource_type IN ('Project', 'Memory')
    ),
    CONSTRAINT ck_memory_canonical_tag_assignment_request CHECK (
        request_id ~ '^[A-Za-z0-9_.-]{1,128}$'
    ),
    CONSTRAINT ck_memory_canonical_tag_assignment_revision CHECK (
        target_version > 0 AND previous_definition_revision > 0 AND
        definition_revision::numeric = previous_definition_revision::numeric + 1
    )
);

CREATE UNIQUE INDEX ux_memory_canonical_tag_assignment_request
    ON memory_canonical_tag_assignment_audits (tenant_id, actor_user_id, project_key, request_id);

CREATE UNIQUE INDEX ux_memory_canonical_tag_assignment_binding
    ON memory_canonical_tag_assignment_audits (binding_id);

CREATE TRIGGER trg_memory_canonical_tag_assignment_audit_immutable
    BEFORE UPDATE OR DELETE ON memory_canonical_tag_assignment_audits
    FOR EACH ROW EXECUTE FUNCTION audit.reject_immutable_mutation();
