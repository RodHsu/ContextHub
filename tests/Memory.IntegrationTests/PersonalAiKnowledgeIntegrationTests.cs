using System.Data;
using System.Reflection;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class PersonalAiKnowledgeIntegrationTests
{
    private const string ConnectionVariable = "CONTEXTHUB_PERSONAL_AI_TEST_POSTGRES";

    private sealed class LocalDatabaseFactAttribute : FactAttribute
    {
        public LocalDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
                Skip = "Requires an explicitly selected migrated loopback test database.";
        }
    }

    public class NoExternalServices : DispatchProxy
    {
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "IncrementProjectAsync" or "IncrementUserAsync" => Task.FromResult(1L),
            "EnsureWriteAllowedAsync" => Task.CompletedTask,
            "EnqueueAsync" => Task.FromResult(((MemoryJob)args![0]!).Id),
            "GetCurrentAsync" => Task.FromResult(InstanceBehaviorSettingsAccessor.CreateDefault() with { SharedSummaryAutoRefreshEnabled = false }),
            _ => throw new NotSupportedException(targetMethod?.Name)
        };
    }

    [LocalDatabaseFact]
    public async Task Selected_owner_only_approval_undo_and_stale_read_guards_work_in_postgresql()
    {
        var options = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable(ConnectionVariable)!);
        Assert.True(options.Host is "127.0.0.1" or "::1");
        Assert.True(options.Database != null &&
            (options.Database.Contains("test", StringComparison.OrdinalIgnoreCase) || options.Database.Contains("pai", StringComparison.OrdinalIgnoreCase)));
        await using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>().UseNpgsql(options.ConnectionString).Options);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        var tenant = new Tenant { Slug = $"test-{Guid.NewGuid():N}" };
        var foreign = new Tenant { Slug = $"test-{Guid.NewGuid():N}" };
        var user = new TenantUser { TenantId = tenant.Id, Username = $"self-{Guid.NewGuid():N}" };
        var peer = new TenantUser { TenantId = tenant.Id, Username = $"peer-{Guid.NewGuid():N}" };
        var stranger = new TenantUser { TenantId = foreign.Id, Username = $"other-{Guid.NewGuid():N}" };
        db.Tenants.AddRange(tenant, foreign);
        db.TenantUsers.AddRange(user, peer, stranger);
        await db.SaveChangesAsync();
        var actor = new ContextHubRequestActor(tenant.Id, user.Id, user.Username, TenantUserRole.Admin,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite, SecurityScopes.PreferencesRead, SecurityScopes.PreferencesWrite], ["Example"], true);
        var actors = new RequestActorAccessor { Current = actor };
        var clock = new SystemClock();
        var memories = new MemoryService(db, new ChunkingService(), null!,
            new DeterministicEmbeddingProvider(Options.Create(new EmbeddingOptions { ModelKey = "deterministic-384" })),
            DispatchProxy.Create<ICacheVersionStore, NoExternalServices>(), null!, null!,
            DispatchProxy.Create<IBackgroundJobQueue, NoExternalServices>(), clock,
            DispatchProxy.Create<IInstanceBehaviorSettingsAccessor, NoExternalServices>(), null!, null!, actors,
            DispatchProxy.Create<IMaintenanceCoordinator, NoExternalServices>(), null!, new SuggestedActionReconciliationService(db, clock));
        var service = new PersonalAiKnowledge(db, actors, memories, clock);
        MemoryItem Create(TenantUser owner, string project = "Example") => new()
        {
            ProjectId = project,
            OwnerUserId = owner.Id,
            TenantId = owner.TenantId,
            ExternalKey = Guid.NewGuid().ToString("N"),
            Scope = MemoryScope.Project,
            SourceType = "manual",
            Title = "Title",
            Content = "Content",
            Summary = "Before",
            CreatedAt = clock.UtcNow,
            UpdatedAt = clock.UtcNow
        };
        var first = Create(user);
        var second = Create(user);
        var shared = Create(user, "shared");
        shared.IsReadOnly = true;
        var restricted = Create(user);
        restricted.Tags = ["no-export"];
        db.MemoryItems.AddRange(first, second, shared, restricted, Create(peer), Create(stranger), Create(peer, "shared"), Create(user, "Elsewhere"));
        var session = new ConversationSession { TenantId = tenant.Id, OwnerUserId = user.Id, ProjectId = first.ProjectId, ConversationId = Guid.NewGuid().ToString("N") };
        var checkpoint = new ConversationCheckpoint
        {
            Session = session,
            TenantId = tenant.Id,
            OwnerUserId = user.Id,
            ProjectId = session.ProjectId,
            ConversationId = session.ConversationId,
            DedupKey = Guid.NewGuid().ToString("N")
        };
        var insight = new ConversationInsight
        {
            Session = session,
            Checkpoint = checkpoint,
            TenantId = tenant.Id,
            OwnerUserId = user.Id,
            ProjectId = session.ProjectId,
            ConversationId = session.ConversationId,
            DedupKey = Guid.NewGuid().ToString("N"),
            Title = "Insight",
            Summary = "Derived summary",
            Content = "Excluded detail",
            UpdatedAt = clock.UtcNow
        };
        db.ConversationInsights.Add(insight);
        await db.SaveChangesAsync();
        var preference = await memories.UpsertUserPreferenceAsync(
            new("example", UserPreferenceKind.ToolingPreference, "Title", "Original", "Rationale"), default);
        db.ChangeTracker.Clear();

        var selected = new PersonalAiSettings { Projects = ["EXAMPLE", "Example", "shared", "user"] };
        var own = await service.ReadAsync(selected, null, 0, 20, default);
        Assert.Equal(2, own.Length);
        Assert.Contains(own, s => s.Id == first.Id);
        Assert.Contains(own, s => s.Id == second.Id);
        var all = selected with { Shared = true, Preferences = true, Insights = true };
        var batch = await service.ReadAsync(all, null, 0, 20, default);
        Assert.Equal(5, batch.Length);
        Assert.Single(batch, s => s.Id == shared.Id);
        Assert.Single(batch, s => s.Id == preference.Id);
        Assert.Single(batch, s => s.Id == insight.Id && s.Content == insight.Summary);
        Assert.Equal(batch.Skip(3), await service.ReadAsync(all, null, 3, 2, default));
        await service.ValidateAsync(batch, default);

        async Task<MemoryItem> Read(Guid id) => await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == id);
        var receipt = await service.ApplyAsync(batch, new(first.Id, "Summary", "After", "example"), true, default);
        Assert.Equal("After", (await Read(first.Id)).Summary);
        await Assert.ThrowsAsync<PersonalAiException>(() => service.ValidateAsync(batch, default));
        actors.Current = actor with { UserId = peer.Id };
        await Assert.ThrowsAsync<PersonalAiException>(() => service.RestoreAsync(receipt, default));
        actors.Current = actor with { DeniedWriteProjectIds = [first.ProjectId] };
        await Assert.ThrowsAsync<PersonalAiException>(() => service.RestoreAsync(receipt, default));
        actors.Current = actor;
        await service.RestoreAsync(receipt, default);
        Assert.Equal("Before", (await Read(first.Id)).Summary);
        await Assert.ThrowsAsync<PersonalAiException>(() => service.RestoreAsync(receipt, default));

        var updated = await service.ReadAsync(selected, null, 0, 20, default);
        var merged = await service.ApplyAsync(updated, new(first.Id, "Merge", "", "duplicate", second.Id), true, default);
        Assert.Equal(MemoryStatus.Archived, (await Read(first.Id)).Status);
        await service.RestoreAsync(merged, default);
        Assert.Equal(MemoryStatus.Active, (await Read(first.Id)).Status);
        var preferenceUndo = await service.ApplyAsync(batch, new(preference.Id, "Preference", "Edited", "example"), false, default);
        Assert.Equal("Edited", (await Read(preference.Id)).Content);
        await service.RestoreAsync(preferenceUndo, default);
        Assert.Equal("Original", (await Read(preference.Id)).Content);
        var extracted = await service.ApplyAsync(batch, new(insight.Id, "Extract", "Approved content", "example"), false, default);
        var promoted = await db.ConversationInsights.AsNoTracking().SingleAsync(x => x.Id == insight.Id);
        Assert.Equal(ConversationPromotionStatus.Promoted, promoted.PromotionStatus);
        await service.RestoreAsync(extracted, default);
        Assert.Equal(MemoryStatus.Archived, (await Read(promoted.PromotedMemoryId!.Value)).Status);
        Assert.Equal(ConversationPromotionStatus.Pending, (await db.ConversationInsights.AsNoTracking().SingleAsync(x => x.Id == insight.Id)).PromotionStatus);
        await transaction.RollbackAsync();
    }
}
