using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class PersonalAiExecutionTests
{
    private const string ConnectionVariable = "CONTEXTHUB_PERSONAL_AI_TEST_POSTGRES";
    private const string Project = "same-project";

    private sealed class IsolatedPostgresFactAttribute : FactAttribute
    {
        public IsolatedPostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
                Skip = "Requires the isolated, migrated personal AI PostgreSQL fixture.";
        }
    }

    [IsolatedPostgresFact]
    public async Task Due_and_manual_jobs_preserve_owner_budget_pause_and_revocation_boundaries()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable));
        if (connection.Host != "127.0.0.1" || connection.Database != "pai_test")
            throw new InvalidOperationException("A dedicated loopback pai_test database is required.");

        var options = new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql(connection.ConnectionString, npgsql => npgsql.UseVector()).Options;
        await using var db = new MemoryDbContext(options);
        // ProcessAsync polls the whole queue. Do not run it alongside other profiles.
        Assert.False(await db.Set<AiProfile>().AnyAsync());
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Slug = "pai-" + Guid.NewGuid().ToString("N"), DisplayName = "Synthetic", CreatedAt = now, UpdatedAt = now };
        var alice = Member(tenant);
        var bob = Member(tenant);
        var actors = new RequestActorAccessor();
        var original = actors.Current;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ContextHub:SecretKey"] = Guid.NewGuid().ToString("N")
        }).Build();
        var protector = new AesSecretProtector(config, null!);
        var provider = new RecordingProvider(actors);
        var knowledge = new SyntheticKnowledge(actors);
        var service = new PersonalAiService(db, actors, protector, provider, knowledge, config);
        try
        {
            db.AddRange(tenant, alice, bob);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            actors.Current = Actor(alice);
            var a = await service.ConfigureAsync("save", Save(alice, true), default);
            Assert.True(a.Settings.HasKey);
            Assert.Equal(3, a.Next.Length);
            var profile = await db.Set<AiProfile>().SingleAsync(p => p.Tenant == tenant.Id && p.Owner == alice.Id);
            Assert.DoesNotContain(Key(alice.Id), profile.Cipher);
            Assert.DoesNotContain(Key(alice.Id), profile.Config);
            profile.Due = now.AddMinutes(-1);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            // Simulate a fresh Worker poll without a logged-in browser or request actor.
            actors.Current = ContextHubRequestActor.Unrestricted;
            Assert.True(await service.ProcessAsync(default));
            Assert.Same(ContextHubRequestActor.Unrestricted, actors.Current);
            Assert.False(await service.ProcessAsync(default));
            Assert.Equal(alice.Id, Assert.Single(provider.Owners));
            actors.Current = Actor(alice);
            a = await service.StateAsync(default);
            var scheduled = Assert.Single(a.Runs, x => x.Processed == 1);
            Assert.Equal("Completed", scheduled.Status);
            Assert.Equal(600, scheduled.Tokens);
            Assert.Equal(0.03m, scheduled.Usd);
            var pending = Assert.Single(a.Proposals);
            Assert.Equal("Pending", pending.Status);
            Assert.Equal(alice.Username, pending.Title);
            var due = await db.Set<AiProfile>().Where(p => p.Tenant == tenant.Id && p.Owner == alice.Id).Select(p => p.Due).SingleAsync();
            Assert.True(due > now);

            actors.Current = Actor(bob);
            var empty = await service.StateAsync(default);
            Assert.Empty(empty.Runs);
            Assert.Empty(empty.Proposals);
            Assert.False(empty.Settings.HasKey);
            var b = await service.ConfigureAsync("save", Save(bob, false), default);
            var inaccessible = await Assert.ThrowsAsync<PersonalAiException>(() =>
                service.DecideAsync(pending.Id, "reject", b.Settings.Version, default));
            Assert.Equal("stale_proposal", inaccessible.Message);
            var manual = new PersonalAiCommand(b.Settings.Version, Guid.NewGuid());
            await service.CommandAsync("run", manual, default);
            await service.CommandAsync("run", manual, default);
            actors.Current = ContextHubRequestActor.Unrestricted;
            Assert.True(await service.ProcessAsync(default));
            Assert.False(await service.ProcessAsync(default));
            actors.Current = Actor(bob);
            b = await service.StateAsync(default);
            Assert.Equal("Completed", Assert.Single(b.Runs, r => r.Id == manual.RequestId).Status);
            Assert.Equal(bob.Username, Assert.Single(b.Proposals).Title);
            Assert.Equal(new[] { alice.Id, bob.Id }, provider.Owners);

            // The actual 600 tokens from the first run leave less than a 720-token reservation.
            actors.Current = Actor(alice);
            var limited = new PersonalAiCommand(a.Settings.Version, Guid.NewGuid());
            await service.CommandAsync("run", limited, default);
            Assert.True(await service.ProcessAsync(default));
            var skipped = Assert.Single((await service.StateAsync(default)).Runs, r => r.Id == limited.RequestId);
            Assert.Equal("budget_exceeded", skipped.Message);
            Assert.Equal(1, skipped.Skipped);
            Assert.Equal(0, skipped.Tokens);
            Assert.Equal(due, await db.Set<AiProfile>().Where(p => p.Tenant == tenant.Id && p.Owner == alice.Id).Select(p => p.Due).SingleAsync());

            var cancelled = new PersonalAiCommand(a.Settings.Version, Guid.NewGuid());
            await service.CommandAsync("run", cancelled, default);
            await service.CommandAsync("pause", new(a.Settings.Version, Guid.NewGuid()), default);
            Assert.False(await service.ProcessAsync(default));
            a = await service.StateAsync(default);
            Assert.False(a.Settings.Enabled);
            Assert.Empty(a.Next);
            Assert.Equal("Cancelled", Assert.Single(a.Runs, r => r.Id == cancelled.RequestId).Status);
            await service.CommandAsync("revoke", new(a.Settings.Version, Guid.NewGuid()), default);
            a = await service.StateAsync(default);
            Assert.False(a.Settings.HasKey);
            Assert.Empty((await db.Set<AiProfile>().AsNoTracking().SingleAsync(p => p.Tenant == tenant.Id && p.Owner == alice.Id)).Cipher);
            var revoked = await Assert.ThrowsAsync<PersonalAiException>(() =>
                service.CommandAsync("run", new(a.Settings.Version, Guid.NewGuid()), default));
            Assert.Equal("invalid_connection", revoked.Message);

            actors.Current = Actor(bob);
            var renewed = b.Settings with { MonthTokens = 5000 };
            b = await service.ConfigureAsync("save", new(renewed, null), default);
            var interrupted = new PersonalAiCommand(b.Settings.Version, Guid.NewGuid());
            await service.CommandAsync("run", interrupted, default);
            knowledge.BeforeSend = async () =>
            {
                await using var second = new MemoryDbContext(options);
                var dashboard = new PersonalAiService(second, actors, protector, provider, knowledge, config);
                await dashboard.CommandAsync("pause", new(interrupted.Version, Guid.NewGuid()), default);
            };
            Assert.True(await service.ProcessAsync(default));
            knowledge.BeforeSend = null;
            b = await service.StateAsync(default);
            var cancelledInFlight = Assert.Single(b.Runs, r => r.Id == interrupted.RequestId);
            Assert.Equal("Cancelled", cancelledInFlight.Status);
            Assert.Equal(0, cancelledInFlight.Tokens);
            Assert.Equal(new[] { alice.Id, bob.Id }, provider.Owners);
            var denied = new PersonalAiCommand(b.Settings.Version, Guid.NewGuid());
            await service.CommandAsync("run", denied, default);
            await db.TenantUsers.Where(x => x.TenantId == tenant.Id && x.Id == bob.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(u => u.Status, TenantUserStatus.Disabled));
            actors.Current = ContextHubRequestActor.Unrestricted;
            Assert.True(await service.ProcessAsync(default));
            var blocked = await db.Set<AiJob>().AsNoTracking()
                .SingleAsync(j => j.Tenant == tenant.Id && j.Owner == bob.Id && j.Id == denied.RequestId);
            Assert.Equal("Failed", blocked.Status);
            Assert.Equal("access_denied", blocked.Message);
            Assert.Equal(new[] { alice.Id, bob.Id }, provider.Owners);
            Assert.Equal(0, knowledge.Writes);
        }
        finally
        {
            actors.Current = original;
            db.ChangeTracker.Clear();
            await db.Set<AiDecision>().Where(x => x.Tenant == tenant.Id).ExecuteDeleteAsync();
            await db.Set<AiJob>().Where(x => x.Tenant == tenant.Id).ExecuteDeleteAsync();
            await db.Set<AiProfile>().Where(x => x.Tenant == tenant.Id).ExecuteDeleteAsync();
            await db.TenantUsers.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private static TenantUser Member(Tenant tenant)
    {
        var name = Guid.NewGuid().ToString("N");
        return new TenantUser
        {
            Id = Guid.Parse(name),
            TenantId = tenant.Id,
            Username = name,
            DisplayName = name,
            Email = name + "@example.invalid",
            CreatedAt = tenant.CreatedAt,
            UpdatedAt = tenant.CreatedAt
        };
    }

    private static string Key(Guid id) => $"synthetic-{id:N}";

    private static ContextHubRequestActor Actor(TenantUser user) =>
        new(user.TenantId, user.Id, user.Username, user.Role, [SecurityScopes.MemoryRead], [Project], true, IsInteractiveUser: true);

    private static PersonalAiSave Save(TenantUser user, bool enabled) =>
        new(new PersonalAiSettings
        {
            Projects = [Project],
            Model = "synthetic",
            Enabled = enabled,
            TimeZone = "UTC",
            Time = DateTimeOffset.UtcNow.AddHours(1).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            RunTokens = 1000,
            MonthTokens = 1000
        }, Key(user.Id));

    private sealed class RecordingProvider(IRequestActorAccessor actors) : IPersonalAiProvider
    {
        public List<Guid> Owners { get; } = [];

        public PersonalAiEstimate Estimate(PersonalAiSettings settings, PersonalAiSource[] sources)
            => sources.Length == 0 ? new(10, 0.001m) : new(720, 0.04m);

        public Task<PersonalAiReply> AnalyzeAsync(PersonalAiSettings settings, string? apiKey, PersonalAiSource[] sources, CancellationToken ct)
        {
            var id = actors.Current.UserId ?? throw new InvalidOperationException("Missing owner");
            Assert.Equal(Key(id), apiKey);
            if (sources.Length == 0) return Task.FromResult(new PersonalAiReply([], 8, 0.001m));
            var source = Assert.Single(sources);
            Assert.Equal(id.ToString("N"), source.Title);
            Owners.Add(id);
            return Task.FromResult(new PersonalAiReply([new(source.Id, "Summary", "Example", "Synthetic")], 600, 0.03m));
        }
    }

    private sealed class SyntheticKnowledge(IRequestActorAccessor actors) : IPersonalAiKnowledge
    {
        public int Writes { get; private set; }
        public Func<Task>? BeforeSend { get; set; }

        public Task ValidateAsync(PersonalAiSource[] sources, CancellationToken ct)
        {
            Assert.Equal(actors.Current.Username, Assert.Single(sources).Title);
            return BeforeSend?.Invoke() ?? Task.CompletedTask;
        }

        public Task<PersonalAiSource[]> ReadAsync(PersonalAiSettings settings, DateTimeOffset? since, int offset, int limit, CancellationToken ct)
        {
            Assert.Equal(Project, Assert.Single(settings.Projects));
            return Task.FromResult<PersonalAiSource[]>([new(Guid.NewGuid(), "Memory", Project, actors.Current.Username, "Example", "1")]);
        }

        public Task<string> ApplyAsync(PersonalAiSource[] sources, PersonalAiSuggestion suggestion, bool automatic, CancellationToken ct)
        {
            Writes++;
            throw new InvalidOperationException("Suggest mode may not write.");
        }

        public Task RestoreAsync(string receipt, CancellationToken ct) => throw new NotSupportedException();
    }
}
