CREATE TABLE authority.scheduled_governance_claim_requests (
    tenant_id UUID NOT NULL,
    owner_user_id UUID NOT NULL,
    run_id TEXT COLLATE "C" NOT NULL CHECK (run_id <> ''),
    snapshot_hash TEXT COLLATE "C" NOT NULL CHECK (snapshot_hash ~ '^[a-f0-9]{64}$'),
    request_hash TEXT COLLATE "C" NOT NULL CHECK (request_hash ~ '^[a-f0-9]{64}$'),
    PRIMARY KEY (tenant_id, owner_user_id, run_id, snapshot_hash)
);

CREATE TRIGGER trg_scheduled_governance_claim_request_immutable
    BEFORE UPDATE OR DELETE ON authority.scheduled_governance_claim_requests
    FOR EACH ROW EXECUTE FUNCTION audit.reject_immutable_mutation();

CREATE TRIGGER trg_scheduled_governance_claim_request_reject_truncate
    BEFORE TRUNCATE ON authority.scheduled_governance_claim_requests
    FOR EACH STATEMENT EXECUTE FUNCTION audit.reject_immutable_mutation();

CREATE INDEX ix_scheduled_governance_claim_effect_request
    ON authority.scheduled_governance_claim_effects (tenant_id, owner_user_id, run_id, request_hash)
    WHERE outcome = 1;
