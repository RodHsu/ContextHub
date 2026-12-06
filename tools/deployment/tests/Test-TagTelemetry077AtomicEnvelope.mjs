import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { createHash, randomUUID } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { setTimeout } from 'node:timers/promises';

const baseline = '84a5b79b30b2cda7fdf62846dc8c58609058c58d';
const candidate = '2edb7b28f94dacdd8182ae1e819d7149d37a4a60';
const directory = 'src/Memory.Infrastructure/Sql/Migrations';
const migration = '077_canonical_tag_telemetry_event_metadata.sql';
const migrationSha = '8a533d59c4c41fa1d493bc594b73fa4f6744d9515adff475f81ff92136b58aa7';
const postgres = 'pgvector/pgvector:pg17-trixie@sha256:a74b9af952f5609c090120bf938b0c8bca56c33ed9fb05643fd9fceec52c4a08';
const hash = bytes => createHash('sha256').update(bytes).digest('hex');

function run(command, args, input) {
    const result = spawnSync(command, args, { input, timeout: 180_000, maxBuffer: 4 * 1024 * 1024 });
    if (result.error) throw result.error;
    return result;
}

function checked(command, args, input) {
    const result = run(command, args, input);
    assert.equal(result.status, 0, result.stderr.toString());
    return result.stdout;
}

function gitMigrations(revision) {
    return checked('git', ['ls-tree', '-r', '--name-only', revision, '--', directory])
        .toString().trim().split(/\r?\n/)
        .map(path => path.slice(directory.length + 1)).sort();
}

const retained = gitMigrations(baseline);
assert.equal(retained.length, 79);
assert.ok(retained.every(name => /^[0-9]{3}[a-z]?_[a-z0-9_]+\.sql$/.test(name)), 'Unexpected Git ledger filename');
assert.ok(!retained.includes(migration));
assert.deepEqual(gitMigrations(candidate), [...retained, migration].sort());
assert.equal(checked('git', ['diff', '--name-status', baseline, candidate, '--', directory]).toString().trim(),
    'A\t' + directory + '/' + migration);
const migrationBytes = checked('git', ['show', candidate + ':' + directory + '/' + migration]);
assert.equal(hash(migrationBytes), migrationSha);
const records = retained.map((name, index) => ({
    name,
    utc: new Date(Date.UTC(2030, 0, 1, 0, 0, index)).toISOString().replace('.000Z', '.000000Z'),
}));
const retainedFingerprint = hash(records.map(({ name, utc }) => name + '|' + utc).join('\n'));
const template = readFileSync(new URL('./TagTelemetry077AtomicEnvelope.sql', import.meta.url), 'utf8');
assert.equal(template.split('-- EXACT_RETAINED_MIGRATIONS').length, 2);
const [beforeDdl, afterDdl, extra] = template.replace(
    '-- EXACT_RETAINED_MIGRATIONS',
    records.map(({ name }) => "('" + name + "')").join(',\n'),
).split('-- EXACT_077_MIGRATION');
assert.ok(beforeDdl && afterDdl && extra === undefined);
assert.ok(beforeDdl.includes('SELECT pg_advisory_xact_lock(941221);'));
const preamble = Buffer.from(beforeDdl);
const envelope = Buffer.concat([preamble, migrationBytes, Buffer.from(afterDdl)]);
assert.equal(hash(envelope.subarray(preamble.length, preamble.length + migrationBytes.length)), migrationSha);

const reviewedEnvelope = readFileSync(new URL('./TagTelemetry077ReviewedEnvelope.sql', import.meta.url));
const reviewedEnvelopeSha = hash(reviewedEnvelope);
assert.equal(reviewedEnvelopeSha, 'c24186e6c446743cc92165379d8342a3e0c3e37f1dfcb89c5476f8166a78310b');
assert.ok(reviewedEnvelope.includes(migrationBytes) && !reviewedEnvelope.includes('inject_failure'));

const oldMigration = checked('git', [
    'show', baseline + ':' + directory + '/047_managed_files_dlp_tag_governance.sql',
]).toString();
const telemetryStart = oldMigration.indexOf('CREATE TABLE IF NOT EXISTS canonical_tag_telemetry_events');
const telemetryEnd = oldMigration.indexOf('CREATE INDEX IF NOT EXISTS ix_canonical_tag_telemetry_window', telemetryStart);
assert.ok(telemetryStart >= 0 && telemetryEnd > telemetryStart);
const telemetryTable = oldMigration.slice(telemetryStart, telemetryEnd);

const seed = [
    'CREATE TABLE schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now());',
    'CREATE TABLE tenants (id uuid PRIMARY KEY);',
    'CREATE TABLE tenant_users (id uuid PRIMARY KEY);',
    'CREATE TABLE canonical_tag_definitions (id uuid PRIMARY KEY);',
    telemetryTable,
    "INSERT INTO canonical_tag_definitions VALUES ('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa');",
    'INSERT INTO canonical_tag_telemetry_events ' +
        '(id, definition_id, project_id, kind, reason_code, query_hash, resource_type, actor_type, created_at) VALUES ' +
        "('bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb','aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','Synthetic','Selection'," +
        "'Synthetic','','File','Agent','2030-01-01T00:00:00Z');",
    'INSERT INTO schema_migrations VALUES ' + records.map(({ name, utc }) =>
        "('" + name + "','" + utc + "')").join(',\n') + ';',
].join('\n');

const snapshot = [
    "SELECT jsonb_build_array((SELECT jsonb_agg(jsonb_build_array(name, extract(epoch from applied_at)) " +
        'ORDER BY name COLLATE "C") FROM schema_migrations),',
    "to_regclass('public.canonical_tag_telemetry_events') IS NOT NULL,",
    "(SELECT jsonb_agg(jsonb_build_array(attname,atttypid,atttypmod,attnotnull,atthasdef) ORDER BY attname) " +
        "FROM pg_attribute WHERE attrelid = to_regclass('public.canonical_tag_telemetry_events') " +
        "AND NOT attisdropped AND attname IN ('result_count','locale')),",
    "(SELECT jsonb_agg(jsonb_build_array(pg_get_constraintdef(oid), convalidated)) FROM pg_constraint " +
        "WHERE conrelid = to_regclass('public.canonical_tag_telemetry_events') " +
        "AND conname = 'ck_canonical_tag_telemetry_result_count'));",
].join('\n');

const identifier = 'contexthub-077-qa-' + randomUUID();
let container;

function psql(database, input, variables = []) {
    return run('docker', [
        'exec', '-i', '-e', 'PGTZ=America/Los_Angeles', container, 'psql',
        '-XqAt', '-v', 'ON_ERROR_STOP=1', ...variables, '-U', 'postgres', '-d', database,
    ], input);
}

function sql(database, input) {
    const result = psql(database, input);
    assert.equal(result.status, 0, result.stderr.toString());
    return result.stdout.toString().trim();
}

function apply(database, injectFailure = false) {
    return psql(database, injectFailure ? envelope : reviewedEnvelope, [
        '-v', 'retained_fingerprint=' + retainedFingerprint,
        '-v', 'inject_failure=' + (injectFailure ? 'on' : 'off'),
    ]);
}

function setup(database) {
    sql('postgres', 'CREATE DATABASE ' + database + ';');
    sql(database, seed);
}

function reject(database, mutation, message, injectFailure = false) {
    setup(database);
    if (mutation) sql(database, mutation);
    const before = sql(database, snapshot);
    const result = apply(database, injectFailure);
    assert.equal(result.status, 3, result.stderr.toString());
    assert.match(result.stderr.toString(), message);
    assert.equal(sql(database, snapshot), before, 'Rejected transaction changed its prior ledger or catalog');
    console.log(database + ': PASS');
}

const summary = { baseline, candidate, retainedMigrations: retained.length, migrationSha, retainedFingerprint, reviewedEnvelopeSha };
if (process.argv[2] === '--verify-source') {
    console.log(JSON.stringify({ ...summary, sourceOnly: true }));
} else {
    assert.equal(process.argv.length, 2, 'Unexpected fixture arguments');
    try {
        container = checked('docker', [
            'run', '--detach', '--rm', '--network', 'none', '--name', identifier,
            '-e', 'POSTGRES_HOST_AUTH_METHOD=trust', '-e', 'POSTGRES_INITDB_ARGS=--locale=C --encoding=UTF8', postgres,
        ]).toString().trim();
        assert.match(container, /^[a-f0-9]{64}$/);
        const deadline = Date.now() + 60_000;
        while (run('docker', ['exec', container, 'pg_isready', '-h', '127.0.0.1', '-U', 'postgres']).status !== 0) {
            assert.ok(Date.now() < deadline, 'The isolated PostgreSQL socket did not become ready');
            await setTimeout(250);
        }

        setup('valid_case');
        assert.equal(sql('valid_case', 'SELECT count(*) FROM schema_migrations;'), '79');
        const initial = apply('valid_case');
        assert.equal(initial.status, 0, initial.stderr.toString());
        assert.equal(sql('valid_case', 'SELECT count(*) FROM schema_migrations;'), '80');
        assert.equal(sql('valid_case', 'SELECT count(*) FROM canonical_tag_telemetry_events ' +
            'WHERE result_count IS NULL AND locale IS NULL;'), '1');
        const beforeReplay = sql('valid_case', snapshot);
        const replay = apply('valid_case');
        assert.equal(replay.status, 0, replay.stderr.toString());
        assert.equal(sql('valid_case', snapshot), beforeReplay, 'Replay changed a ledger time or catalog');
        console.log('valid_case and unchanged replay: PASS');

        reject('wrong_fingerprint', "UPDATE schema_migrations SET applied_at = applied_at + interval '1 second' " +
            "WHERE name = '001_initial.sql';", /077 QA retained UTC fingerprint differs/);
        reject('wrong_names', "UPDATE schema_migrations SET name = '001_wrong.sql' WHERE name = '001_initial.sql';",
            /077 QA migration names differ/);
        reject('missing_table', 'DROP TABLE canonical_tag_telemetry_events;', /077 QA event table absent/);
        reject('partial_columns', 'ALTER TABLE canonical_tag_telemetry_events ADD COLUMN result_count integer;',
            /077 QA ledger and catalog state disagree/);
        reject('ledger_only', "INSERT INTO schema_migrations (name) VALUES ('" + migration + "');",
            /077 QA ledger and catalog state disagree/);
        reject('rollback_fault', null, /077 QA injected failure after DDL and ledger insert/, true);
        const retry = apply('rollback_fault');
        assert.equal(retry.status, 0, retry.stderr.toString());
        assert.equal(sql('rollback_fault', 'SELECT count(*) FROM schema_migrations;'), '80');
        console.log('retry after rollback: PASS');

        console.log(JSON.stringify({ ...summary, postgres, migratedMigrations: 80, runtimePassed: true }));
    } finally {
        if (container) checked('docker', ['rm', '-f', container]);
    }
}
