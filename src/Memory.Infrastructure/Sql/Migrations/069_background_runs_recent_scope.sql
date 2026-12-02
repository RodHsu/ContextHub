-- Support recent background history within a fixed tenant and canonical project.
CREATE INDEX pi1_background_runs_recent_scope ON authority.background_runs
    (tenant_id, public.project_identity_key(project_id), updated_at DESC);
