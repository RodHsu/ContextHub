CREATE TABLE tenant_member_invitations (
    id uuid PRIMARY KEY,
    tenant_id uuid NOT NULL REFERENCES tenants(id) ON DELETE CASCADE,
    issued_by_user_id uuid NOT NULL,
    username text NOT NULL,
    display_name text NOT NULL,
    role text NOT NULL CHECK (role = 'Member'),
    code_digest text NOT NULL CHECK (code_digest ~ '^[0-9a-f]{64}$'),
    issued_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz NULL,
    redeemed_at timestamptz NULL,
    CONSTRAINT ck_tenant_member_invitation_lifecycle CHECK (
        expires_at > issued_at AND
        (revoked_at IS NULL OR (revoked_at >= issued_at AND revoked_at < expires_at)) AND
        (redeemed_at IS NULL OR (redeemed_at >= issued_at AND redeemed_at < expires_at)) AND
        (revoked_at IS NULL OR redeemed_at IS NULL)
    )
);

CREATE UNIQUE INDEX ux_tenant_member_invitations_code_digest
    ON tenant_member_invitations (code_digest);
CREATE INDEX ix_tenant_member_invitations_account
    ON tenant_member_invitations (tenant_id, username, expires_at);
CREATE INDEX ix_tenant_member_invitations_recent
    ON tenant_member_invitations (tenant_id, issued_at);
