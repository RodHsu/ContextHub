using GraphQL;
using GraphQL.Types;
using GraphQL.SystemTextJson;
using Memory.McpTransport;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.IntegrationTests;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector.EntityFrameworkCore;

var port = int.Parse(Environment.GetEnvironmentVariable("LAB_PG_PORT")!);
var connection = new NpgsqlConnectionStringBuilder
{
    Host = "127.0.0.1",
    Port = port,
    Username = "fixture",
    Password = Environment.GetEnvironmentVariable("LAB_PG_EPHEMERAL") ?? throw new InvalidOperationException(),
    Database = "postgres",
    Pooling = true,
    SslMode = SslMode.Disable
}.ConnectionString;
var actor = new ContextHubRequestActor(Guid.NewGuid(), Guid.NewGuid(), "fixture", TenantUserRole.Member,
    [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], ["host", "peer"], true);
var counter = new QueryCount();
var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Error);
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddDbContext<MemoryDbContext>(o => o.UseNpgsql(connection, x => x.UseVector()).AddInterceptors(counter));
var id = Guid.NewGuid();
builder.Services.AddSingleton(actor);
builder.Services.AddScoped(sp => new Reads(sp.GetRequiredService<MemoryDbContext>(), actor, id));
builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools<Reads>();
await using var app = builder.Build();
var provider = app.Services;
await using var scope = provider.CreateAsyncScope();
var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
await db.Database.OpenConnectionAsync();
var marker = await db.Database.SqlQueryRaw<string>("SELECT current_setting('lab.isolated') AS \"Value\"").SingleAsync();
if (marker != "discussion") throw new InvalidOperationException("Disposable local cluster required.");

static string Migration(string name)
{
    var assembly = typeof(MemoryDbContext).Assembly;
    using var text = new StreamReader(assembly.GetManifestResourceStream(assembly.GetManifestResourceNames()
        .Single(n => n.EndsWith("." + name + ".sql", StringComparison.Ordinal)))!);
    return text.ReadToEnd();
}

var sql = "CREATE TABLE tenants(id uuid primary key); CREATE TABLE tenant_users(id uuid primary key);"
    + Migration("016_project_discussions")
    + "ALTER TABLE discussion_threads ADD COLUMN archived_at timestamptz;"
    + Migration("056_project_identity").Split("DO $project_identity_indexes$")[0];
await db.Database.ExecuteSqlRawAsync(sql);
await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO tenants VALUES ({actor.TenantId}); INSERT INTO tenant_users VALUES ({actor.UserId})");
Console.WriteLine("PostgreSQL " + db.Database.GetDbConnection().ServerVersion);
if (args.Contains("--race"))
{
    await DiscussionPagingTests.ExerciseAsync(provider, actor);
    Console.WriteLine("PASS concurrent appends, retry, tied clock, unread count, archive during acknowledgement");
    return;
}

var taskSql = Migration("017_project_work_items").Split("CREATE TABLE IF NOT EXISTS project_work_item_checklist_items")[0]
    + "ALTER TABLE project_work_items ADD COLUMN archived_at timestamptz";
await using (var command = new NpgsqlCommand(taskSql, (NpgsqlConnection)db.Database.GetDbConnection()))
    await command.ExecuteNonQueryAsync();
var owner = actor.UserId!.Value;
var tenant = actor.TenantId!.Value;
var foreign = Guid.NewGuid();
await db.Database.ExecuteSqlInterpolatedAsync($"""
    INSERT INTO tenants VALUES ({foreign});
    INSERT INTO discussion_threads(id,tenant_id,owner_user_id,host_project_id,title,created_at,updated_at)
    VALUES ({id},{tenant},{owner},'host','Fixture',now(),now());
    INSERT INTO discussion_participants VALUES ({id},'host','-infinity'), ({id},'peer','-infinity');
    INSERT INTO discussion_messages
    SELECT gen_random_uuid(),{id},'host',n::text || repeat('測',1024),now()+n*interval '1 second'
    FROM generate_series(1,512) n;
    INSERT INTO project_work_items(id,tenant_id,owner_user_id,project_id,title,status,priority,created_at,updated_at)
    SELECT gen_random_uuid(),{tenant},{owner},CASE WHEN n%2=0 THEN 'host' ELSE 'peer' END,
        '項目 '||n,CASE WHEN n%3=0 THEN 'Completed' ELSE 'Pending' END,1,now(),now()+n*interval '1 second'
    FROM generate_series(1,2000) n;
    INSERT INTO project_work_items(id,tenant_id,owner_user_id,project_id,title,status,priority,created_at,updated_at)
    VALUES (gen_random_uuid(),{foreign},{owner},'host','EXCLUDED','Pending',1,now(),now()+interval '1 year'),
           (gen_random_uuid(),{tenant},{owner},'outside','EXCLUDED','Pending',1,now(),now()+interval '1 year');
    """);

var reads = scope.ServiceProvider.GetRequiredService<Reads>();
var expected = new Dictionary<string, Projection>();
foreach (var key in Reads.Cases) expected[key] = await reads.Read(key);
if (expected["history"].Rows.Length != 15 || expected["tasks"].Rows.Length != 40 ||
    expected["tasks"].Rows.Any(r => r.Value == "EXCLUDED") ||
    expected["dashboard"].Rows.Sum(r => int.Parse(r.Value)) != 2000) throw new InvalidOperationException("Fixture mismatch");
foreach (var key in Reads.Cases)
{
    try
    {
        await new Reads(db, actor with { DeniedReadProjectIds = ["peer"] }, id).Read(key);
        throw new InvalidOperationException("Denied reader obtained data");
    }
    catch (UnauthorizedAccessException) { }
}

var query = new ObjectGraphType { Name = "Query" };
foreach (var key in Reads.Cases)
{
    query.Field<ProjectionType>(key).ResolveAsync(async context =>
        await context.RequestServices!.GetRequiredService<Reads>().Read(key));
}
using var schema = new Schema { Query = query };
var executor = new DocumentExecuter();
var serializer = new GraphQLSerializer();
app.UseMcpProtocolCompatibility();
app.MapMcp("/mcp");
app.MapGet("/read/{key}", (string key, Reads read) => read.Read(key));
app.MapPost("/graphql", async (HttpContext http) =>
{
    var input = await http.Request.ReadFromJsonAsync<GraphRequest>();
    // Only persisted shapes are executable. No arbitrary aliases, fragments or field expansion.
    if (input is null || !Reads.Cases.Any(key => input.Query == GraphRequest.Document(key)))
        return Results.BadRequest();
    var result = await executor.ExecuteAsync(options =>
    {
        options.Schema = schema;
        options.Query = input.Query;
        options.RequestServices = http.RequestServices;
    });
    if (result.Errors?.Count > 0) throw new InvalidOperationException(result.Errors.First().Message);
    return Results.Text(serializer.Serialize(result), "application/json");
});
await app.StartAsync();
try
{
    await Bench.RunAsync(app.Urls.Single(), expected, counter);
}
finally
{
    await app.StopAsync();
}

internal sealed record GraphRequest(string Query)
{
    public static string Document(string name) => $"{{ {name} {{ rows {{ key label value }} }} }}";
}

internal sealed class ProjectionType : ObjectGraphType<Projection>
{
    public ProjectionType() => Field<ListGraphType<RowType>>("rows").Resolve(c => c.Source.Rows);
}

internal sealed class RowType : ObjectGraphType<Row>
{
    public RowType()
    {
        Field(r => r.Key);
        Field(r => r.Label);
        Field(r => r.Value);
    }
}
