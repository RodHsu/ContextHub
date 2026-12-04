CREATE TABLE authority.scheduled_governance_pending_insights (
    tenant_id UUID NOT NULL,
    owner_user_id UUID NOT NULL,
    project_key TEXT COLLATE "C" NOT NULL CHECK (project_key <> ''),
    insight_id UUID NOT NULL,
    source_version BIGINT NOT NULL CHECK (source_version > 0),
    PRIMARY KEY (tenant_id, owner_user_id, project_key, insight_id)
);
