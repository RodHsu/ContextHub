CREATE TABLE authority.managed_ciphertext_audit_state (
    scope SMALLINT PRIMARY KEY CHECK (scope = 1),
    format_version SMALLINT NOT NULL DEFAULT 1 CHECK (format_version = 1),
    progress JSONB CHECK (progress IS NULL OR jsonb_typeof(progress) = 'object'),
    last_completion JSONB CHECK (last_completion IS NULL OR jsonb_typeof(last_completion) = 'object'),
    last_completed_at TIMESTAMPTZ,
    eligible_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp(),
    lease_token UUID,
    lease_expires_at TIMESTAMPTZ,
    CHECK ((last_completion IS NULL) = (last_completed_at IS NULL)),
    CHECK ((lease_token IS NULL) = (lease_expires_at IS NULL))
);

INSERT INTO authority.managed_ciphertext_audit_state (scope) VALUES (1);
