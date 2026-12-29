-- Snapshot diagnostic for readers with the original five definition states.
-- Run as a separate psql -X -f invocation. This does not authorize a rollback.
\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL row_security = off;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '30s';

DO $check$
BEGIN
    IF pg_is_in_recovery() THEN
        RAISE EXCEPTION 'Run the compatibility check on the writer database.';
    END IF;

    IF EXISTS (
        SELECT 1 FROM public.project_work_items
        WHERE definition_state IS NULL OR definition_state NOT IN
            ('Discussing', 'Draft', 'ReadyForDevelopment', 'Frozen', 'Superseded')
    ) THEN
        RAISE EXCEPTION 'Incompatible Work Item definition state in current or archived rows.';
    END IF;

    -- WorkItemEditStore persists Web JSON with numeric enum values.
    -- IS NOT TRUE also rejects a missing path, including an absent receipt result.
    IF EXISTS (
        SELECT 1 FROM public.work_item_edit_history
        WHERE ((before_json -> 'definitionState')::text IN ('0', '1', '2', '3', '4')) IS NOT TRUE
           OR ((after_json -> 'definitionState')::text IN ('0', '1', '2', '3', '4')) IS NOT TRUE
    ) THEN
        RAISE EXCEPTION 'Incompatible Work Item definition state in edit history.';
    END IF;

    IF EXISTS (
        SELECT 1 FROM public.work_item_edit_receipts
        WHERE ((result_json #> '{result,definitionState}')::text IN ('0', '1', '2', '3', '4')) IS NOT TRUE
    ) THEN
        RAISE EXCEPTION 'Incompatible Work Item definition state in edit receipts.';
    END IF;
END
$check$;
COMMIT;
\echo WorkItemDefinitionSnapshotCompatible
