using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
        Assert.Equal(read[5].Id, Assert.Single((await service.GetPageAsync(thread.Id, "host", new(), default))!.UnreadMessageIds!));
    }

    private sealed class FixedClock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch.AddDays(1);
    }
}
