using System.Reflection;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.UnitTests;

public sealed class ProjectDiscussionReadScopeTests
{
    [Theory]
    [InlineData("unresolved-account", null)]
    [InlineData("missing-read-scope", null)]
    [InlineData("out-of-scope-reader", " outside ")]
    public async Task Discussion_detail_requires_authority_before_accessing_the_thread_store(string reason, string? readerProject)
    {
        var actor = Actor();
        actor = reason switch
        {
            "unresolved-account" => actor with { TenantId = null },
            "missing-read-scope" => actor with { Scopes = [SecurityScopes.MemoryWrite] },
            _ => actor
        };
        var context = DispatchProxy.Create<IApplicationDbContext, DiscussionReadContext>();
        var service = CreateService(context, actor);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetThreadAsync(Guid.NewGuid(), readerProject, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetPageAsync(Guid.NewGuid(), readerProject, new(), default));
        Assert.Equal(0, ((DiscussionReadContext)context).ThreadAccesses);
    }

    [Fact]
    public async Task Discussion_detail_preserves_participant_resolution_and_hides_unavailable_threads()
    {
        var actor = Actor();
        await using var database = new DiscussionDatabase();
        var visible = Thread(actor.TenantId, actor.UserId, "partner");
        var outOfProject = Thread(actor.TenantId, actor.UserId, "different-partner");
        var otherOwner = Thread(actor.TenantId, Guid.NewGuid(), "partner");
        var otherTenant = Thread(Guid.NewGuid(), actor.UserId, "partner");
        database.AddRange(visible, outOfProject, otherOwner, otherTenant);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        var context = DispatchProxy.Create<IApplicationDbContext, DiscussionReadContext>();
        ((DiscussionReadContext)context).Threads = database.Set<DiscussionThread>();
        var service = CreateService(context, actor);

        var confirmed = await service.GetThreadAsync(visible.Id, " partner ", default);
        Assert.NotNull(confirmed);
        Assert.Equal(visible.Id, confirmed.Id);
        Assert.Equal("partner", confirmed.ReaderProjectId);
        Assert.Equal("Synthetic message", Assert.Single(confirmed.Messages).Content);
        Assert.Equal("partner", (await service.GetThreadAsync(visible.Id, null, default))?.ReaderProjectId);

        Assert.Null(await service.GetThreadAsync(outOfProject.Id, "partner", default));
        Assert.Null(await service.GetThreadAsync(outOfProject.Id, null, default));
        Assert.Null(await service.GetThreadAsync(otherOwner.Id, "partner", default));
        Assert.Null(await service.GetThreadAsync(otherTenant.Id, "partner", default));
        Assert.Null(await service.GetThreadAsync(Guid.NewGuid(), "partner", default));

        ((DiscussionReadContext)context).Messages = database.Set<DiscussionMessage>();
        var anchor = visible.Messages.Single().Id;
        var page = await service.GetPageAsync(visible.Id, "partner", new(MessageId: anchor), default);
        Assert.Equal(anchor, Assert.Single(page!.Messages).Id);
        Assert.Null(await service.GetPageAsync(visible.Id, "partner", new(MessageId: otherTenant.Messages.Single().Id), default));
        Assert.Null(await service.GetPageAsync(visible.Id, "partner", new(BeforeMessageId: outOfProject.Messages.Single().Id), default));
        foreach (var denied in new[] { otherTenant, otherOwner, outOfProject })
            Assert.Null(await service.GetPageAsync(denied.Id, "partner", new(), default));
        foreach (var limit in new[] { 0, -1, 51 })
            await Assert.ThrowsAsync<ArgumentException>(() => service.GetPageAsync(visible.Id, "partner", new(limit), default));

        var administrator = CreateService(context, actor with { Role = TenantUserRole.Admin });
        Assert.Null(await administrator.GetThreadAsync(otherOwner.Id, "partner", default));
        var delegated = CreateService(context, actor with { IsServiceActor = true });
        Assert.Equal(otherOwner.Id, (await delegated.GetThreadAsync(otherOwner.Id, "partner", default))?.Id);
        Assert.Null(await delegated.GetThreadAsync(otherTenant.Id, "partner", default));

        var revokedHost = CreateService(context, actor with { DeniedReadProjectIds = [" HOST "] });
        Assert.Null(await revokedHost.GetThreadAsync(visible.Id, "partner", default));
        Assert.Null(await revokedHost.GetPageAsync(visible.Id, "partner", new(), default));
        Assert.Empty(await revokedHost.ListThreadsAsync(new("partner"), default));
        Assert.False(database.ChangeTracker.HasChanges());
    }

    private static ContextHubRequestActor Actor() => new(Guid.NewGuid(), Guid.NewGuid(), "discussion-reader", TenantUserRole.Member,
        [SecurityScopes.MemoryRead], ["partner"], true);

    private static ProjectDiscussionService CreateService(IApplicationDbContext context, ContextHubRequestActor actor)
        => new(context, new Clock(), new RequestActorAccessor { Current = actor });

    private static DiscussionThread Thread(Guid? tenant, Guid? owner, string participant) => new()
    {
        TenantId = tenant,
        OwnerUserId = owner,
        HostProjectId = "host",
        Title = "Synthetic discussion",
        Participants = [new() { ProjectId = "host" }, new() { ProjectId = participant }],
        Messages = [new() { SenderProjectId = "host", Content = "Synthetic message" }]
    };

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class DiscussionDatabase()
        : DbContext(new DbContextOptionsBuilder<DiscussionDatabase>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<DiscussionThread>().HasMany(thread => thread.Participants).WithOne(participant => participant.Thread)
                .HasForeignKey(participant => participant.ThreadId);
            model.Entity<DiscussionThread>().HasMany(thread => thread.Messages).WithOne(message => message.Thread)
                .HasForeignKey(message => message.ThreadId);
            model.Entity<DiscussionParticipant>().HasKey(participant => new { participant.ThreadId, participant.ProjectId });
        }
    }

    public class DiscussionReadContext : DispatchProxy
    {
        public DbSet<DiscussionThread>? Threads { get; set; }
        public DbSet<DiscussionMessage>? Messages { get; set; }
        public int ThreadAccesses { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_DiscussionMessages") return Messages;
            if (targetMethod?.Name != $"get_{nameof(IApplicationDbContext.DiscussionThreads)}")
                throw new NotSupportedException(targetMethod?.Name);

            ThreadAccesses++;
            return Threads ?? throw new InvalidOperationException("This policy test must not access the thread store.");
        }
    }
}
