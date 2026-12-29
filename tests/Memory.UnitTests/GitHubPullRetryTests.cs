using System.Reflection;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.UnitTests;

public sealed class GitHubPullRetryTests
{
    [Theory]
    [InlineData(SourceKind.GitHubPull)]
    [InlineData(SourceKind.LocalRepo)]
    public async Task Retry_preserves_only_unchanged_pull_requests(SourceKind kind)
    {
        await using var database = new Store();
        var context = DispatchProxy.Create<IApplicationDbContext, Tables>();
        ((Tables)context).Db = database;
        var actor = new Actor();
        var clock = new Clock();
        var sync = new SourceSyncService(context, new ChunkingService(), null!, null!, clock, null!, actor);
        var source = new SourceConnection
        {
            TenantId = actor.Current.TenantId,
            OwnerUserId = actor.Current.UserId,
            ProjectId = "test",
            SourceKind = kind
        };
        async Task<bool> Import(string review, string sourceVersion)
        {
            clock.UtcNow = clock.UtcNow.AddMinutes(1);
            var metadata = JsonSerializer.Serialize(new { sourceVersion, connectorId = source.Id, syncedAt = clock.UtcNow });
            var changed = await sync.UpsertConnectorMemoryAsync(source, "github-pr:demo/example:1", MemoryScope.Project,
                "PR #1", $"Review Comments:\n- fixture: {review}", "1 review", "https://example.com/1", metadata,
                ["artifact"], 0.63m, 0.81m, default);
            await database.SaveChangesAsync();
            database.ChangeTracker.Clear();
            return changed;
        }

        Assert.True(await Import("first", "v1"));
        var initial = await context.MemoryItems.AsNoTracking().SingleAsync();
        var chunk = await context.MemoryItemChunks.AsNoTracking().SingleAsync();
        if (kind == SourceKind.LocalRepo)
        {
            Assert.True(await Import("first", "v1"));
            Assert.Equal(2, await context.MemoryItemRevisions.CountAsync());
            return;
        }

        Assert.False(await Import("first", "v1"));
        var retry = await context.MemoryItems.AsNoTracking().SingleAsync();
        Assert.Equal(initial.Id, retry.Id);
        Assert.Equal(initial.Version, retry.Version);
        Assert.Equal(initial.UpdatedAt, retry.UpdatedAt);
        Assert.Equal(initial.MetadataJson, retry.MetadataJson);
        Assert.Equal(chunk.Id, (await context.MemoryItemChunks.AsNoTracking().SingleAsync()).Id);
        Assert.Equal(1, await context.MemoryItemRevisions.CountAsync());
        Assert.True(await Import("edited", "v1"));
        Assert.True(await Import("edited", "v2"));
        Assert.Equal(3, await context.MemoryItemRevisions.CountAsync());
        Assert.Equal(3, (await context.MemoryItems.SingleAsync()).Version);
        var stored = await context.MemoryItems.SingleAsync();
        stored.MetadataJson = "{invalid";
        await database.SaveChangesAsync();
        Assert.True(await Import("edited", "v2"));
        Assert.Equal(4, await context.MemoryItemRevisions.CountAsync());
    }

    public class Tables : DispatchProxy
    {
        public DbContext Db { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_MemoryItems" => Db.Set<MemoryItem>(),
            "get_MemoryItemChunks" => Db.Set<MemoryItemChunk>(),
            "get_MemoryItemRevisions" => Db.Set<MemoryItemRevision>(),
            _ => throw new NotSupportedException(method?.Name)
        };
    }

    private sealed class Store() : DbContext(new DbContextOptionsBuilder<Store>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<MemoryItem>().Ignore(x => x.OutgoingLinks).Ignore(x => x.IncomingLinks)
                .Ignore(x => x.Supersedes).Ignore(x => x.SupersededBy).Ignore(x => x.SuccessorEvidence);
            model.Entity<MemoryItemChunk>().Ignore(x => x.Vectors);
            model.Entity<MemoryItemRevision>();
        }
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UnixEpoch;
    }

    private sealed class Actor : IRequestActorAccessor
    {
        public ContextHubRequestActor Current { get; set; } = new(Guid.NewGuid(), Guid.NewGuid(), "fixture",
            TenantUserRole.Member, [SecurityScopes.MemoryWrite], ["test"], true);
    }
}
