-- Bootstrap only in a newly created dedicated database. Credentials are provisioned separately.
-- These NOLOGIN roles are capability groups, never the deployer's administrative identity.
BEGIN;
DO $$ BEGIN
    IF current_database() <> 'ctx_release_approval' THEN
        RAISE EXCEPTION 'Dedicated authority database required';
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname IN
        ('ctx_release_owner','ctx_release_issuer','ctx_release_broker')) THEN
        RAISE EXCEPTION 'Authority roles already exist; use a reviewed migration';
    END IF;
END $$;
CREATE ROLE ctx_release_owner NOLOGIN;
CREATE ROLE ctx_release_issuer NOLOGIN;
CREATE ROLE ctx_release_broker NOLOGIN;
CREATE SCHEMA release_authority AUTHORIZATION ctx_release_owner;
REVOKE ALL ON SCHEMA release_authority FROM PUBLIC;
GRANT USAGE ON SCHEMA release_authority TO ctx_release_issuer, ctx_release_broker;
SET LOCAL ROLE ctx_release_owner;

CREATE TABLE release_authority.state (
    singleton boolean PRIMARY KEY CHECK(singleton),
    provider_id uuid NOT NULL DEFAULT gen_random_uuid(),
    epoch bigint NOT NULL DEFAULT 0 CHECK(epoch >= 0),
    revision bigint NOT NULL DEFAULT 0 CHECK(revision >= 0),
    window_id uuid, binding text,
    deadline timestamptz, active boolean NOT NULL DEFAULT false,
    completed_prefix integer CHECK(completed_prefix IN (0,4))
);
INSERT INTO release_authority.state(singleton) VALUES(true);
CREATE FUNCTION release_authority.require_durable()
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    IF current_setting('synchronous_commit')<>'on' OR current_setting('fsync')<>'on' OR
       current_setting('full_page_writes')<>'on' THEN
        RAISE EXCEPTION 'Durable provider session required' USING ERRCODE='55000';
    END IF;
END $$;
CREATE FUNCTION release_authority.provider_identity()
RETURNS uuid LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT provider_id FROM release_authority.state WHERE singleton
$$;
CREATE TABLE release_authority.grants (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    epoch bigint NOT NULL, revision bigint NOT NULL,
    window_id uuid NOT NULL, binding text NOT NULL,
    operation text NOT NULL CHECK(operation IN ('Install','Recover','Complete','Reopen')),
    prefix integer NOT NULL CHECK(prefix BETWEEN 0 AND 4),
    deadline timestamptz NOT NULL,
    issuer name NOT NULL DEFAULT session_user,
    revoked_at timestamptz, spent_at timestamptz,
    CHECK(revoked_at IS NULL OR spent_at IS NULL),
    CHECK(operation <> 'Install' OR prefix=0),
    CHECK(operation NOT IN ('Complete','Reopen') OR prefix IN (0,4))
);
CREATE UNIQUE INDEX one_consumption_per_revision ON release_authority.grants(revision)
    WHERE spent_at IS NOT NULL;

CREATE FUNCTION release_authority.begin_window(scope_hash text, seconds integer)
RETURNS TABLE(window_id uuid,epoch bigint,revision bigint)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM release_authority.require_durable();
    IF scope_hash IS NULL OR scope_hash !~ '^[A-F0-9]{64}$' OR seconds IS NULL OR seconds NOT BETWEEN 1 AND 1800 THEN
        RAISE EXCEPTION 'Invalid scope or lifetime';
    END IF;
    RETURN QUERY UPDATE release_authority.state s
    SET epoch=s.epoch+1,revision=s.revision+1,window_id=gen_random_uuid(),binding=scope_hash,
        deadline=clock_timestamp()+make_interval(secs=>seconds),active=true,completed_prefix=null
    WHERE singleton RETURNING s.window_id,s.epoch,s.revision;
END $$;

CREATE FUNCTION release_authority.issue(w uuid,e bigint,scope_hash text,op text,idx integer,seconds integer)
RETURNS uuid LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE s release_authority.state%ROWTYPE;
        ticket uuid;
BEGIN
    PERFORM release_authority.require_durable();
    SELECT * INTO s FROM release_authority.state WHERE singleton FOR UPDATE;
    IF w IS NULL OR e IS NULL OR scope_hash IS NULL OR op IS NULL OR idx IS NULL OR seconds IS NULL OR
       NOT s.active OR s.window_id<>w OR s.epoch<>e OR s.binding<>scope_hash OR
       s.deadline<=clock_timestamp() OR seconds NOT BETWEEN 1 AND 120 THEN
        RAISE EXCEPTION 'Window unavailable';
    END IF;
    IF op='Reopen' AND s.completed_prefix IS DISTINCT FROM idx THEN
        RAISE EXCEPTION 'No matching completion';
    END IF;
    INSERT INTO release_authority.grants(epoch,revision,window_id,binding,operation,prefix,deadline)
    VALUES(e,s.revision,w,scope_hash,op,idx,
        LEAST(s.deadline,clock_timestamp()+make_interval(secs=>seconds))) RETURNING id INTO ticket;
    RETURN ticket;
END $$;

CREATE FUNCTION release_authority.revoke(ticket uuid)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM release_authority.require_durable();
    UPDATE release_authority.grants SET revoked_at=clock_timestamp()
    WHERE id=ticket AND revoked_at IS NULL AND spent_at IS NULL;
    RETURN FOUND;
END $$;

CREATE PROCEDURE release_authority.consume(ticket uuid,w uuid,e bigint,scope_hash text,op text,idx integer,OUT accepted boolean)
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE s release_authority.state%ROWTYPE;
        g release_authority.grants%ROWTYPE;
        at_time timestamptz;
BEGIN
    accepted:=false;
    PERFORM release_authority.require_durable();
    SELECT * INTO s FROM release_authority.state WHERE singleton FOR UPDATE;
    SELECT * INTO g FROM release_authority.grants WHERE id=ticket FOR UPDATE;
    IF NOT FOUND THEN RETURN; END IF;
    at_time:=clock_timestamp();
    IF w IS NULL OR e IS NULL OR scope_hash IS NULL OR op IS NULL OR idx IS NULL OR
       NOT s.active OR s.window_id<>w OR s.epoch<>e OR s.binding<>scope_hash OR
       g.window_id<>w OR g.epoch<>e OR g.binding<>scope_hash OR g.revision<>s.revision OR
       g.operation<>op OR g.prefix<>idx OR g.revoked_at IS NOT NULL OR g.spent_at IS NOT NULL OR
       s.deadline<=at_time OR g.deadline<=at_time THEN RETURN; END IF;
    IF op='Reopen' AND s.completed_prefix IS DISTINCT FROM idx THEN RETURN; END IF;
    UPDATE release_authority.grants SET spent_at=at_time WHERE id=ticket;
    UPDATE release_authority.state SET revision=revision+1,
        completed_prefix=CASE WHEN op IN ('Complete','Reopen') THEN idx ELSE null END,
        active=(op<>'Reopen') WHERE singleton;
    accepted:=true;
END $$;

-- Call on a separate connection after the consume transaction commits.
CREATE FUNCTION release_authority.confirmed(ticket uuid,w uuid,e bigint,scope_hash text,op text,idx integer)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (SELECT 1 FROM release_authority.grants g JOIN release_authority.state s ON s.singleton
        WHERE g.id=ticket AND g.window_id=w AND g.epoch=e AND g.binding=scope_hash
          AND g.operation=op AND g.prefix=idx AND g.spent_at IS NOT NULL AND g.revoked_at IS NULL
          AND g.deadline>clock_timestamp() AND s.deadline>clock_timestamp()
          AND s.epoch=e AND s.window_id=w AND s.binding=scope_hash AND s.revision=g.revision+1)
$$;

CREATE FUNCTION release_authority.close_window(w uuid,e bigint)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
BEGIN
    PERFORM release_authority.require_durable();
    UPDATE release_authority.state SET active=false,revision=revision+1,completed_prefix=null
    WHERE singleton AND window_id=w AND epoch=e AND (active OR completed_prefix IS NOT NULL);
    RETURN FOUND;
END $$;

-- Restores existing admission after maintenance. It grants no maintenance operation.
CREATE FUNCTION release_authority.admission_ready(ticket uuid,w uuid,e bigint,scope_hash text,idx integer,provider uuid)
RETURNS boolean LANGUAGE sql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
    SELECT EXISTS (SELECT 1 FROM release_authority.grants g JOIN release_authority.state s ON s.singleton
        WHERE g.id=ticket AND g.window_id=w AND g.epoch=e AND g.binding=scope_hash AND g.prefix=idx
          AND g.operation='Reopen' AND g.spent_at IS NOT NULL AND g.revoked_at IS NULL
          AND s.provider_id=provider AND s.epoch=e AND s.window_id=w AND s.binding=scope_hash
          AND s.revision=g.revision+1 AND NOT s.active AND s.completed_prefix=idx)
        AND current_setting('fsync')='on' AND current_setting('full_page_writes')='on'
$$;

REVOKE ALL ON ALL TABLES IN SCHEMA release_authority FROM PUBLIC,ctx_release_issuer,ctx_release_broker;
REVOKE ALL ON ALL ROUTINES IN SCHEMA release_authority FROM PUBLIC;
GRANT EXECUTE ON FUNCTION release_authority.begin_window(text,integer),
    release_authority.issue(uuid,bigint,text,text,integer,integer),release_authority.revoke(uuid),
    release_authority.close_window(uuid,bigint) TO ctx_release_issuer;
GRANT EXECUTE ON PROCEDURE release_authority.consume(uuid,uuid,bigint,text,text,integer) TO ctx_release_broker;
GRANT EXECUTE ON FUNCTION release_authority.confirmed(uuid,uuid,bigint,text,text,integer) TO ctx_release_broker;
GRANT EXECUTE ON FUNCTION release_authority.provider_identity() TO ctx_release_broker,ctx_release_issuer;
GRANT EXECUTE ON FUNCTION release_authority.admission_ready(uuid,uuid,bigint,text,integer,uuid) TO ctx_release_broker;
RESET ROLE;
COMMIT;
