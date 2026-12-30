using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.McpServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Stubs = Memory.IntegrationTests.PersonalAiKnowledgeIntegrationTests.NoExternalServices;

namespace Memory.IntegrationTests;

public sealed class PersonalAiFlowTests
{
    private const string Variable = "CONTEXTHUB_PERSONAL_AI_TEST_POSTGRES";
    private sealed class LocalFactAttribute : FactAttribute
    {
        public LocalFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
                Skip = "Requires an isolated loopback pai_test PostgreSQL fixture with database creation privileges.";
        }
    }

    private sealed class SyntheticHandler(Guid expected) : HttpMessageHandler
    {
        public int Batches { get; private set; }
        public int Probes { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("api.openai.com", request.RequestUri!.Host);
            Assert.Equal("synthetic-only", request.Headers.Authorization!.Parameter);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            var prompt = json.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
            Assert.DoesNotContain("excluded", prompt);
            PersonalAiSuggestion[] suggestions = [];
            if (prompt.Contains("Example content"))
            {
                Assert.Contains(expected.ToString(), prompt);
                Batches++;
                suggestions = [new(expected, "Summary", "Revised", "Synthetic example")];
            }
            else Probes++;
            var content = JsonSerializer.Serialize(new { suggestions }, JsonSerializerOptions.Web);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    choices = new[] { new { message = new { content } } },
                    usage = new { prompt_tokens = 128, completion_tokens = 50 }
                })
            };
        }
    }

    [LocalFact]
    public async Task Dashboard_to_worker_to_encrypted_receipt_and_personal_undo()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(Variable));
        if (options.Host != "127.0.0.1" || options.Database != "pai_test") throw new InvalidOperationException();
        var database = $"pai_flow_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(options.ConnectionString);
        await admin.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE {database}", admin).ExecuteNonQueryAsync();
        try
        {
            options.Database = database;
            options.Pooling = false;
            await RunAsync(options.ConnectionString);
        }
        finally
        {
            await new NpgsqlCommand($"DROP DATABASE {database}", admin).ExecuteNonQueryAsync();
        }
    }

    private static async Task RunAsync(string connection)
    {
        await using var ds = NpgsqlDataSource.Create(connection);
        await new DatabaseMigrationHostedService(ds, NullLogger<DatabaseMigrationHostedService>.Instance).StartAsync(default);
        var tenant = new Tenant { Slug = "synthetic" };
        var user = new TenantUser { TenantId = tenant.Id, Username = "alice" };
        var peer = new TenantUser { TenantId = tenant.Id, Username = "bob" };
        MemoryItem Item(Guid owner, string text) => new()
        {
            TenantId = tenant.Id,
            OwnerUserId = owner,
            ProjectId = "Example",
            SourceType = "manual",
            Scope = MemoryScope.Project,
            Title = "Title",
            Content = text,
            Summary = "Before",
            ExternalKey = Guid.NewGuid().ToString(),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var item = Item(user.Id, "Example content");
        var excluded = Item(user.Id, "excluded by tag");
        excluded.Tags = ["no-export"];
        var handler = new SyntheticHandler(item.Id);
        using var transport = new HttpClient(handler);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["ContextHub:SecretKey"] = Guid.NewGuid().ToString("N");
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication();
        builder.Services.AddDbContext<MemoryDbContext>(o => o.UseNpgsql(connection));
        builder.Services.AddSingleton<IRequestActorAccessor, RequestActorAccessor>();
        builder.Services.AddSingleton<ISecretProtector, AesSecretProtector>();
        builder.Services.AddSingleton<IClock, SystemClock>();
        builder.Services.AddSingleton<IPersonalAiProvider>(new PersonalAiProvider(builder.Configuration, transport));
        builder.Services.AddScoped<IPersonalAiKnowledge, PersonalAiKnowledge>();
        builder.Services.AddScoped<PersonalAiService>();
        builder.Services.AddScoped<IMemoryService>(sp =>
        {
            var db = sp.GetRequiredService<MemoryDbContext>();
            var clock = sp.GetRequiredService<IClock>();
            return new MemoryService(db, new ChunkingService(), null!,
                new DeterministicEmbeddingProvider(Options.Create(new EmbeddingOptions { ModelKey = "deterministic-384" })),
                DispatchProxy.Create<ICacheVersionStore, Stubs>(), null!, null!,
                DispatchProxy.Create<IBackgroundJobQueue, Stubs>(), clock,
                DispatchProxy.Create<IInstanceBehaviorSettingsAccessor, Stubs>(), null!, null!, sp.GetRequiredService<IRequestActorAccessor>(),
                DispatchProxy.Create<IMaintenanceCoordinator, Stubs>(), null!, new SuggestedActionReconciliationService(db, clock));
        });
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ContextHubAuthentication.DashboardServiceClaim, "true")], "fixture"));
            var current = context.Request.Headers.ContainsKey("peer") ? peer : user;
            var bound = !context.Request.Headers.ContainsKey("unbound");
            context.RequestServices.GetRequiredService<IRequestActorAccessor>().Current =
                new(tenant.Id, current.Id, current.Username, TenantUserRole.Member,
                    [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], ["Example"], true,
                    IsInteractiveUser: bound, AuthenticationSessionId: bound ? $"dashboard:{Guid.NewGuid()}" : "");
            await next();
        });
        app.UseAuthorization();
        app.MapPersonalAi();
        await app.StartAsync();
        await using var scope = app.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        store.AddRange(tenant, user, peer);
        await store.SaveChangesAsync();
        store.AddRange(item, excluded, Item(peer.Id, "excluded other owner"));
        await store.SaveChangesAsync();
        store.ChangeTracker.Clear();
        using var client = app.GetTestClient();
        const string path = "/api/personal-ai";
        client.DefaultRequestHeaders.Add("unbound", "true");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        client.DefaultRequestHeaders.Clear();
        var settings = new PersonalAiSettings { Provider = "OpenAI", Model = "synthetic", Projects = ["Example"], Mode = "Assisted" };
        using var tested = await client.PostAsJsonAsync(path + "/test", new PersonalAiSave(settings, "synthetic-only"));
        tested.EnsureSuccessStatusCode();
        using var saved = await client.PostAsJsonAsync(path + "/save", new PersonalAiSave(settings, "synthetic-only"));
        saved.EnsureSuccessStatusCode();
        Assert.DoesNotContain("synthetic-only", await saved.Content.ReadAsStringAsync());
        var version = (await saved.Content.ReadFromJsonAsync<PersonalAiState>())!.Settings.Version;
        var command = new PersonalAiCommand(version, Guid.NewGuid());
        (await client.PostAsJsonAsync(path + "/run", command)).EnsureSuccessStatusCode();
        async Task<bool> PollAsync()
        {
            await using var worker = app.Services.CreateAsyncScope();
            return await worker.ServiceProvider.GetRequiredService<PersonalAiService>().ProcessAsync(default);
        }
        var claims = await Task.WhenAll(PollAsync(), PollAsync());
        Assert.Single(claims, claimed => claimed);
        Assert.Equal(1, handler.Batches);
        var state = await client.GetFromJsonAsync<PersonalAiState>(path);
        Assert.Equal(1, handler.Probes);
        Assert.Equal(178, Assert.Single(state!.Runs, r => r.Message == "connection_test").Tokens);
        Assert.Equal("Completed", Assert.Single(state.Runs, r => r.Id == command.RequestId).Status);
        var decision = Assert.Single(state.Proposals);
        Assert.Equal("Applied", decision.Status);
        var record = await store.Set<AiDecision>().AsNoTracking().SingleAsync();
        Assert.DoesNotContain("Revised", record.Payload);
        Assert.DoesNotContain("Before", record.Receipt!);
        async Task<string> Summary() => (await store.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == item.Id)).Summary;
        Assert.Equal("Revised", await Summary());
        client.DefaultRequestHeaders.Add("peer", "true");
        Assert.Empty((await client.GetFromJsonAsync<PersonalAiState>(path))!.Proposals);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync($"{path}/proposals/{decision.Id}/restore", command)).StatusCode);
        client.DefaultRequestHeaders.Clear();
        var restore = $"{path}/proposals/{decision.Id}/restore";
        (await client.PostAsJsonAsync(restore, command)).EnsureSuccessStatusCode();
        Assert.Equal("Before", await Summary());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(restore, command)).StatusCode);
        var capped = settings with { Version = version, RunUsd = 1m };
        using var budget = await client.PostAsJsonAsync(path + "/test", new PersonalAiSave(capped, null));
        Assert.Equal(HttpStatusCode.BadRequest, budget.StatusCode);
        Assert.Contains("budget_exceeded", await budget.Content.ReadAsStringAsync());
        Assert.Equal(1, handler.Probes);
    }
}
