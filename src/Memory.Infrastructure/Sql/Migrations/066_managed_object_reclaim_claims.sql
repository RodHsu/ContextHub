CREATE TABLE IF NOT EXISTS managed_object_reclaim_claims (
    managed_object_id uuid PRIMARY KEY REFERENCES managed_objects(id) ON DELETE RESTRICT,
    claim_id uuid NOT NULL,
    kind text NOT NULL,
    encryption_generation integer NOT NULL,
    attempt_id uuid NULL,
    lease_expires_at timestamptz NULL,
    attempt_count integer NOT NULL,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    CONSTRAINT ck_managed_object_reclaim_claim_ids CHECK (
        managed_object_id <> '00000000-0000-0000-0000-000000000000'
        AND claim_id <> '00000000-0000-0000-0000-000000000000'
    ),
    CONSTRAINT ck_managed_object_reclaim_claim_kind CHECK (kind IN ('FilePrimary', 'StagedExpiry')),
    CONSTRAINT ck_managed_object_reclaim_claim_generation CHECK (encryption_generation > 0),
    CONSTRAINT ck_managed_object_reclaim_claim_times CHECK (
        isfinite(created_at) AND isfinite(updated_at) AND updated_at >= created_at
    ),
    CONSTRAINT ck_managed_object_reclaim_claim_lease CHECK (
        attempt_count >= 0
        AND (attempt_id IS NULL) = (lease_expires_at IS NULL)
        AND (attempt_id IS NULL OR (
            attempt_id <> '00000000-0000-0000-0000-000000000000'
            AND attempt_count > 0
            AND isfinite(lease_expires_at)
            AND lease_expires_at > updated_at
        ))
    )
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_managed_object_reclaim_claim_id
    ON managed_object_reclaim_claims (claim_id);
