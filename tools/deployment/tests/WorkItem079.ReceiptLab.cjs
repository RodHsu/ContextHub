const assert = require('node:assert/strict');
const { spawnSync } = require('node:child_process');
const { createHash, randomUUID } = require('node:crypto');
const { readFileSync } = require('node:fs');

// Disposable fixtures only. No deployment endpoint, credentials or authorization.
const { plan, old, next, initial, ddl } = JSON.parse(readFileSync(0, 'utf8'));
const hash = value => createHash('sha256').update(value).digest('hex');
const file = '079_project_work_item_in_development.sql';
assert.deepEqual(next, [...old, file]);
assert.equal(old.length, 82);
assert.ok(next.every(name => /^[0-9a-z_]+\.sql$/.test(name)));
assert.equal(hash(ddl), '53f22a8a25849c479555aaa780335b4a7810940aa43b33dd60d7404a8818ba51');
const tx = randomUUID();
const provider = randomUUID();
const windowId = randomUUID();
const binding = hash(JSON.stringify([plan, next, hash(ddl), provider, windowId, tx]));
const image = 'pgvector/pgvector:pg17-trixie@sha256:a74b9af952f5609c090120bf938b0c8bca56c33ed9fb05643fd9fceec52c4a08';
const created = [];
function docker(args, input, loseReply = false) {
    const result = spawnSync('docker', args, {
        input, encoding: 'utf8', timeout: 30000,
        stdio: ['pipe', loseReply ? 'ignore' : 'pipe', 'pipe']
    });
    if (result.error) throw result.error;
    if (loseReply) {
        assert.notEqual(result.status, 0);
        assert.match(result.stderr, /terminating connection due to administrator command/);
        return;
    }
    if (result.status !== 0) throw Error(result.stderr.slice(0, 400));
    return result.stdout.trim();
}
function start(role) {
    const id = docker(['run', '--pull=never', '-d', '--network', 'none', '--name', 'ch079-' + role,
        '--label', 'batch=' + tx, '--cpus', '0.22', '--memory', '256m',
        '-e', 'POSTGRES_HOST_AUTH_METHOD=trust', image, 'postgres', '-c', 'listen_addresses=127.0.0.1']);
    assert.match(id, /^[a-f0-9]{64}$/);
    created.push(id);
    return id;
}
function sql(id, script, loseReply) {
    return docker(['exec', '-i', id, 'psql', '-XqAt', '-v', 'ON_ERROR_STOP=1', '-U', 'postgres'], script, loseReply);
}
function ready(id) {
    for (let i = 0; i < 15; i++) {
        try {
            docker(['exec', id, 'pg_isready', '-h', '127.0.0.1', '-U', 'postgres']);
            const state = sql(id, "SELECT current_setting('fsync'),current_setting('synchronous_commit'),current_setting('full_page_writes'),system_identifier FROM pg_control_system()");
            assert.match(state, /^on\|on\|on\|[0-9]+$/);
            return state;
        } catch (error) {
            if (i === 14) throw error;
            Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 500);
        }
    }
}
const ledger = names => "ARRAY['" + names.join("','") + "']::text[]";
const rows = '(SELECT array_agg(name ORDER BY name COLLATE "C") FROM schema_migrations)';
const check = "(SELECT pg_get_constraintdef(oid) FROM pg_constraint WHERE conrelid='project_work_items'::regclass AND conname='ck_project_work_items_definition_state' AND contype='c' AND convalidated)";
const dropped = 'COMMIT; SELECT pg_terminate_backend(pg_backend_pid());';
const scope = `provider='${provider}' AND window_id='${windowId}' AND epoch=1 AND tx='${tx}'
    AND binding='${binding}' AND NOT revoked AND expires>clock_timestamp() AND window_end>clock_timestamp()`;
const consume = `UPDATE witness SET revision=revision+1 WHERE ${scope} AND revision=0 RETURNING tx`;
const durable = `SELECT xid FROM marker WHERE tx='${tx}' AND binding='${binding}'
    AND ${rows}=${ledger(next)} AND ${check}=(SELECT body FROM expected WHERE applied)`;
const witness = `SELECT xid FROM witness WHERE ${scope} AND revision=1`;
try {
    const db = start('migration');
    const external = start('witness');
    const localId = ready(db);
    const remoteId = ready(external);
    assert.notEqual(localId, remoteId);
    console.log(JSON.stringify({ tx, provider, windowId, binding, plan, localId, remoteId }));
    sql(db, `CREATE TABLE marker(singleton boolean PRIMARY KEY CHECK(singleton), tx uuid UNIQUE NOT NULL,
        binding text NOT NULL, xid xid8 NOT NULL);
        CREATE TABLE schema_migrations(name text PRIMARY KEY);
        INSERT INTO schema_migrations SELECT unnest(${ledger(old)});
        CREATE TABLE project_work_items(definition_state text NOT NULL);
        ${initial}
        CREATE TABLE expected(applied boolean PRIMARY KEY,body text NOT NULL);
        INSERT INTO expected VALUES(false,${check});
        ${ddl}
        INSERT INTO expected VALUES(true,${check});
        ${initial}`);
    sql(external, `CREATE TABLE witness(provider uuid PRIMARY KEY, window_id uuid, epoch bigint, tx uuid UNIQUE,
        binding text, expires timestamptz, window_end timestamptz, revoked boolean, revision bigint, xid xid8);
        INSERT INTO witness VALUES('${provider}','${windowId}',1,'${tx}','${binding}',
        now()+interval '5 minutes',now()+interval '6 minutes',false,0,NULL)`);
    assert.equal(sql(external, consume), tx);
    assert.equal(sql(db, durable), '');
    console.log('PASS spent intent alone has no local outcome');
    sql(db, `BEGIN;
        LOCK TABLE schema_migrations, project_work_items, marker IN ACCESS EXCLUSIVE MODE NOWAIT;
        DO $$ BEGIN IF EXISTS(SELECT FROM marker) OR ${rows} IS DISTINCT FROM ${ledger(old)}
            OR ${check} IS DISTINCT FROM (SELECT body FROM expected WHERE NOT applied)
            THEN RAISE EXCEPTION 'precondition'; END IF; END $$;
        ${ddl}
        INSERT INTO schema_migrations VALUES('${file}');
        INSERT INTO marker VALUES(true,'${tx}','${binding}',pg_current_xact_id());
        DO $$ BEGIN IF NOT EXISTS(${durable}) THEN RAISE EXCEPTION 'postcondition'; END IF; END $$;
        ${dropped}`, true);
    function restart(id, identity) {
        docker(['kill', id]);
        docker(['start', id]);
        assert.equal(ready(id), identity);
    }
    restart(db, localId);
    restart(external, remoteId);
    const xid = sql(db, 'BEGIN READ ONLY;' + durable + ';COMMIT;');
    assert.match(xid, /^[1-9][0-9]*$/);
    assert.equal(sql(external, consume), '');
    assert.equal(sql(external, witness.replace('SELECT xid', 'SELECT xid IS NULL')), 't');
    console.log('PASS post-commit reply discarded, both clusters restarted, original marker', xid);
    // Rebuild once from a fresh observed marker. This is not the original acknowledgment.
    const rebuild = `UPDATE witness SET xid='${xid}' WHERE ${scope} AND revision=1 AND xid IS NULL RETURNING tx`;
    for (const change of ["binding='wrong'", 'revoked=true', 'expires=now()', 'epoch=2']) {
        assert.equal(sql(external, 'BEGIN;UPDATE witness SET ' + change + ';' + rebuild + ';ROLLBACK;'), '');
        console.log('PASS reconstruction refused', change);
    }
    sql(external, 'BEGIN;' + rebuild + ';' + dropped, true);
    restart(external, remoteId);
    assert.equal(sql(external, rebuild), '');
    assert.equal(sql(external, witness), xid);
    assert.equal(sql(db, durable), xid);
    console.log('PASS lost reconstruction reply, same transaction read back, duplicate write refused');
    assert.equal(sql(external, "BEGIN;UPDATE witness SET xid='1';" + witness + " AND xid='" + xid + "';ROLLBACK;"), '');
    console.log('PASS wrong xid rejected');
    for (const change of ["provider=gen_random_uuid()", "window_id=gen_random_uuid()", "binding='wrong'",
        "tx=gen_random_uuid()", 'epoch=2', 'revision=2', 'revoked=true', 'expires=now()', 'window_end=now()']) {
        assert.equal(sql(external, 'BEGIN;UPDATE witness SET ' + change + ';' + witness + ';ROLLBACK;'), '');
        console.log('PASS rejected', change);
    }
    for (const change of ['DELETE FROM marker', "UPDATE marker SET binding='wrong'", 'UPDATE marker SET tx=gen_random_uuid()']) {
        assert.equal(sql(db, 'BEGIN;' + change + ';' + durable + ';ROLLBACK;'), '');
        console.log('PASS rejected', change);
    }
    assert.equal(sql(external, witness), xid);
    assert.equal(sql(db, durable), xid);
    console.log('PASS historical evidence only, deployable=false');
} finally {
    for (const id of created) {
        assert.equal(docker(['inspect', '--format', '{{.Config.Labels.batch}}', id]), tx);
        docker(['rm', '-fv', id]);
    }
    assert.equal(docker(['ps', '-aq', '--filter', 'label=batch=' + tx]), '');
    console.log('PASS removed', created.length);
}
