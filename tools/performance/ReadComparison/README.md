# Comparing bounded read projections

This standalone .NET 10 test application runs outside the service solution. Its only database target is a disposable PostgreSQL instance on IPv4 loopback. Use an empty cluster, never an existing database. The harness creates synthetic tables, rows and project identity functions. The GraphQL endpoint exists only for this experiment.

## Running

1. Build `ReadComparison.csproj` and initialize a private PostgreSQL 17 test cluster with a temporary `fixture` superuser, password authentication, UTF-8 and C locale. Bind only to 127.0.0.1 on an unused port. Set the startup option `-c lab.isolated=discussion`. Use a fresh cluster for each invocation.
2. Inject `LAB_PG_PORT` and `LAB_PG_EPHEMERAL` (the disposable fixture password) into the test process only. Do not pass secrets on the command line or log them.
3. Run `dotnet run --no-build --project tools/performance/ReadComparison` from the repository root. The first line identifies PostgreSQL. Capture the following CSV until process exit. A nonzero exit invalidates the run. For a separate isolated discussion concurrency check use `-- --race` on a new fixture.
4. Stop the temporary cluster, discard the fixture and clear its process environment. No runtime services or production credentials are needed.

## What is measured

All three loopback routes share an injected synthetic actor and the same read models. The history case uses the application page service over 512 replies and returns 15 messages. The other cases use test-only EF projections over 2,000 work items across two projects, returning 40 recent titles or counts by project and status. Two excluded rows test tenant and project boundaries. A denied participant must fail every scenario. Every response must match the canonical ordered rows. GraphQL.NET executes only three fixed documents. A field outside the projection, aliases and nesting beyond the allowed shape are rejected before execution. No resolver performs per-row queries.

These are equivalent projection routes, not a benchmark of every field of the deployed API. The MCP path uses the SDK and compatibility middleware with a dedicated read tool. The benchmark excludes authentication handshakes, external proxies, TLS and production contention. It tests transport costs after authorization with one local client. It does not exercise a shared response cache or arbitrary GraphQL queries.

Five unrecorded warmup rounds precede 20 requests per route with fresh HTTP connections (rounds -19 through 0) and 40 with keep-alive (1 through 40, including the first connection). Order rotates. This is connection cold versus warm, with the database and application already warm. Use nearest ranks for p50 and p95.

* `httpOut` and `httpIn` count HTTP/1.1 stream bytes written and received including headers and framing, excluding TCP/IP. `body` counts response bytes after HTTP framing. `json` measures a common JSON serialization of the decoded rows.
* `queries` counts EF reader commands. `ms` ends after the full response body arrives. `cpuMs`, `workingSet` and `allocated` measure shared client/server process CPU delta, working set bytes and allocation delta. They exclude PostgreSQL. CPU timer resolution and garbage collection make small differences noisy.
* `tokenEstimate` uses one unit per four ASCII characters and one per non-ASCII UTF-16 code unit, rounded up across the response text or MCP text block. This is a heuristic. Escaping and MCP dual text/structured output affect the comparison. No tokenizer billing claim is implied.
* `errors` records projection or byte-counter mismatches. The run stops on HTTP, parsing or validation failures.

For any broader GraphQL rollout, authorize every field and tenant before resolution, cap query depth, cardinality and cost, isolate cache keys by actor and scope, and test batch loading and cursor consistency. This experiment deliberately limits the schema to the allowlisted documents.
