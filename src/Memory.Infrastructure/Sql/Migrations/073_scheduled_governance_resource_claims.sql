CREATE TABLE authority.scheduled_governance_resource_claims (
    tenant_id UUID NOT NULL,
    project_key TEXT COLLATE "C" NOT NULL CHECK (project_key <> ''),
    resource_kind SMALLINT NOT NULL CHECK (resource_kind > 0),
    resource_id UUID NOT NULL,
    fence BIGINT NOT NULL CHECK (fence > 0),
    owner_user_id UUID,
    worker_id UUID,
    run_id TEXT COLLATE "C",
    token_hash BYTEA,
    expires_at TIMESTAMPTZ,
    completion_deadline TIMESTAMPTZ,
    PRIMARY KEY (tenant_id, project_key, resource_kind, resource_id),
    CHECK (
        (owner_user_id IS NULL AND worker_id IS NULL AND run_id IS NULL AND token_hash IS NULL
            AND expires_at IS NULL AND completion_deadline IS NULL)
        OR
        (owner_user_id IS NOT NULL AND worker_id IS NOT NULL AND run_id IS NOT NULL
            AND token_hash IS NOT NULL AND octet_length(token_hash) = 32
            AND expires_at IS NOT NULL AND completion_deadline IS NOT NULL AND expires_at <= completion_deadline)
    )
);

CREATE TABLE authority.scheduled_governance_claim_effects (
    id UUID NOT NULL UNIQUE,
    tenant_id UUID NOT NULL,
    project_key TEXT COLLATE "C" NOT NULL CHECK (project_key <> ''),
    resource_kind SMALLINT NOT NULL CHECK (resource_kind = 2),
    resource_id UUID NOT NULL,
    source_version BIGINT NOT NULL CHECK (source_version > 0),
    intent SMALLINT NOT NULL CHECK (intent = 1),
    evidence_resource_id UUID NOT NULL,
    run_id TEXT COLLATE "C" NOT NULL CHECK (run_id <> ''),
    request_hash TEXT COLLATE "C" NOT NULL CHECK (request_hash ~ '^[a-f0-9]{64}$'),
    owner_user_id UUID NOT NULL,
    fence BIGINT NOT NULL CHECK (fence > 0),
    outcome SMALLINT NOT NULL CHECK (outcome IN (1, 2)),
    completed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (tenant_id, project_key, resource_kind, resource_id, source_version, intent)
);

CREATE TRIGGER trg_scheduled_governance_claim_effect_immutable
    BEFORE UPDATE OR DELETE ON authority.scheduled_governance_claim_effects
    FOR EACH ROW EXECUTE FUNCTION audit.reject_immutable_mutation();

CREATE TRIGGER trg_scheduled_governance_claim_effect_reject_truncate
    BEFORE TRUNCATE ON authority.scheduled_governance_claim_effects
    FOR EACH STATEMENT EXECUTE FUNCTION audit.reject_immutable_mutation();
