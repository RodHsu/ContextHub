\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '1min';
SET LOCAL search_path = public, pg_catalog, pg_temp;
SET LOCAL timezone = 'UTC';
SELECT pg_advisory_xact_lock(941221);

CREATE TEMP TABLE expected_migrations (name text PRIMARY KEY) ON COMMIT DROP;
INSERT INTO pg_temp.expected_migrations (name) VALUES
-- EXACT_RETAINED_MIGRATIONS
;
SELECT set_config('qa.retained_fingerprint', :'retained_fingerprint', true);

CREATE FUNCTION pg_temp.qa_assert_state(allow_retained boolean) RETURNS boolean
LANGUAGE plpgsql AS $guard$
DECLARE
    migration_name constant text := '077_canonical_tag_telemetry_event_metadata.sql';
    event_table regclass := to_regclass('public.canonical_tag_telemetry_events');
    retained_fingerprint text;
    migrated boolean;
    column_count integer;
    exact_column_count integer;
    constraint_count integer;
    exact_constraint_count integer;
BEGIN
    IF event_table IS NULL THEN
        RAISE EXCEPTION '077 QA event table absent';
    END IF;

    SELECT EXISTS (SELECT FROM public.schema_migrations WHERE name = migration_name) INTO migrated;
    IF EXISTS (
        SELECT name FROM pg_temp.expected_migrations
        EXCEPT SELECT name FROM public.schema_migrations
    ) OR EXISTS (
        SELECT name FROM public.schema_migrations WHERE name <> migration_name
        EXCEPT SELECT name FROM pg_temp.expected_migrations
    ) THEN
        RAISE EXCEPTION '077 QA migration names differ';
    END IF;

    SELECT encode(sha256(convert_to(string_agg(
        name || '|' || to_char(applied_at AT TIME ZONE 'UTC', 'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),
        E'\n' ORDER BY name COLLATE "C"), 'UTF8')), 'hex')
    INTO retained_fingerprint
    FROM public.schema_migrations WHERE name <> migration_name;
    IF retained_fingerprint IS DISTINCT FROM current_setting('qa.retained_fingerprint') THEN
        RAISE EXCEPTION '077 QA retained UTC fingerprint differs';
    END IF;

    SELECT count(*), count(*) FILTER (WHERE NOT attnotnull AND NOT atthasdef AND
        ((attname = 'result_count' AND format_type(atttypid, atttypmod) = 'integer') OR
         (attname = 'locale' AND format_type(atttypid, atttypmod) = 'character varying(64)')))
    INTO column_count, exact_column_count
    FROM pg_attribute
    WHERE attrelid = event_table AND attnum > 0 AND NOT attisdropped
      AND attname IN ('result_count', 'locale');

    SELECT count(*), count(*) FILTER (WHERE contype = 'c' AND NOT convalidated
        AND pg_get_expr(conbin, conrelid) = '(result_count >= 0)')
    INTO constraint_count, exact_constraint_count
    FROM pg_constraint
    WHERE conrelid = event_table AND conname = 'ck_canonical_tag_telemetry_result_count';

    IF migrated AND column_count = 2 AND exact_column_count = 2
        AND constraint_count = 1 AND exact_constraint_count = 1 THEN
        RETURN false;
    END IF;
    IF allow_retained AND NOT migrated AND column_count = 0 AND constraint_count = 0 THEN
        RETURN true;
    END IF;
    RAISE EXCEPTION '077 QA ledger and catalog state disagree';
END;
$guard$;

SELECT pg_temp.qa_assert_state(true) AS apply_077 \gset
\if :apply_077
-- EXACT_077_MIGRATION
INSERT INTO public.schema_migrations (name) VALUES ('077_canonical_tag_telemetry_event_metadata.sql');
\if :inject_failure
DO $fault$ BEGIN RAISE EXCEPTION '077 QA injected failure after DDL and ledger insert'; END; $fault$;
\endif
\endif

SELECT pg_temp.qa_assert_state(false);
COMMIT;
