using System.Data.Common;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Pgvector.EntityFrameworkCore;

namespace Memory.IntegrationTests;

public sealed class DiscussionPagingTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Concurrent_replies_at_one_clock_tick_are_visible_once_and_cursor_never_regresses()
    {
        var services = environment.GetFactory().Services;
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var admin = await db.TenantUsers.AsNoTracking().SingleAsync(u => u.Username == "contract-test-admin");
        var actor = new ContextHubRequestActor(admin.TenantId, admin.Id, admin.Username, admin.Role,
            [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], ["host", "peer"], true);
        await ExerciseAsync(services, actor);
    }

    public static async Task ExerciseAsync(IServiceProvider services, ContextHubRequestActor actor)
    {
        using var scope = services.CreateScope();
        var clock = new FixedClock();
        ProjectDiscussionService Service(IServiceScope current) => new(current.ServiceProvider.GetRequiredService<MemoryDbContext>(),
            clock, new RequestActorAccessor { Current = actor });
        var service = Service(scope);
        var thread = await service.CreateThreadAsync(new("host", "host", "Concurrent fixture", ["host", "peer"], "Start"), default);
        var first = thread.Messages.Single().Id;
        async Task<DiscussionMessageResult> Append(int i)
        {
            using var writer = services.CreateScope();
            return await Service(writer).AddMessageAsync(new(thread.Id, "peer", $"Reply {i}"), default);
        }

        var replies = await Task.WhenAll(Enumerable.Range(0, 6).Select(Append));
        var page = await service.GetPageAsync(thread.Id, "host", new(3, AfterMessageId: first), default);
        Assert.True(page!.HasNewer);
        var next = await service.GetPageAsync(thread.Id, "host", new(3, AfterMessageId: page.Messages[^1].Id), default);
        Assert.False(next!.HasNewer);
        var read = page.Messages.Concat(next.Messages).ToArray();
        Assert.Equal(replies.Select(m => m.Id).Order(), read.Select(m => m.Id).Order());
        Assert.Equal(6, read.Select(m => m.CreatedAt).Distinct().Count());
        Assert.Equal(6, (await service.ListThreadsAsync(new("host"), default)).Single(t => t.Id == thread.Id).UnreadCount);
        Assert.Single((await service.GetPageAsync(thread.Id, "peer", new(MessageId: first), default))!.UnreadMessageIds!);
        async Task Acknowledge(Guid id)
        {
            using var reader = services.CreateScope();
            await Service(reader).AdvanceThreadReadCursorAsync(thread.Id, "host", id, default);
        }

        await Task.WhenAll(Acknowledge(read[4].Id), Acknowledge(read[1].Id));
        await Acknowledge(read[4].Id);
        await Acknowledge(read[1].Id);
        Assert.Equal(read[5].Id, Assert.Single((await service.GetPageAsync(thread.Id, "host", new(), default))!.UnreadMessageIds!));

        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var interceptor = new ArchiveBeforeUpdate(async () =>
        {
            using var archive = services.CreateScope();
            await Service(archive).SetThreadArchivedAsync(thread.Id, true, default);
        });
        var options = new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql(db.Database.GetDbConnection(), o => o.UseVector())
            .AddInterceptors(interceptor).Options;
        await using var racing = new MemoryDbContext(options);
        var racingService = new ProjectDiscussionService(racing, clock, new RequestActorAccessor { Current = actor });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            racingService.AdvanceThreadReadCursorAsync(thread.Id, "host", read[5].Id, default));
        Assert.Contains("archived", error.Message);
        Assert.True(interceptor.Triggered);
        Assert.Equal(read[4].CreatedAt, await db.DiscussionParticipants.AsNoTracking()
            .Where(p => p.ThreadId == thread.Id && p.ProjectId == "host").Select(p => p.LastReadAt).SingleAsync());
    }

    private sealed class ArchiveBeforeUpdate(Func<Task> archive) : DbCommandInterceptor
    {
        public bool Triggered { get; private set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Triggered && command.CommandText.Contains("UPDATE discussion_participants", StringComparison.Ordinal))
            {
                Triggered = true;
                await archive();
            }
            return result;
        }
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch.AddDays(1);
    }
}
