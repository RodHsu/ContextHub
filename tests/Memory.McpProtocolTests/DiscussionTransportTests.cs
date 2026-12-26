using System.Reflection;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Memory.McpServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;

namespace Memory.McpProtocolTests;

public sealed class DiscussionTransportTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Streamable_http_long_and_short_discussions()
    {
        var actor = new ContextHubRequestActor(Guid.NewGuid(), Guid.NewGuid(), "fixture", TenantUserRole.Member,
            [SecurityScopes.MemoryRead], ["partner"], true);
        await using var database = new DiscussionDatabase();
        DiscussionThread Thread(int count) => new()
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            HostProjectId = "host",
            Title = "Synthetic",
            Participants = [new() { ProjectId = "host" }, new() { ProjectId = "partner" }],
            Messages = Enumerable.Range(0, count).Select(i => new DiscussionMessage
            {
                SenderProjectId = "host",
                Content = $"{i} " + new string('測', 1024),
                CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(i / 2)
            }).ToList()
        };
        var small = Thread(39);
        var large = Thread(512);
        database.AddRange(small, large);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        var context = DispatchProxy.Create<IApplicationDbContext, Store>();
        ((Store)context).Database = database;
        var service = new ProjectDiscussionService(context, new Clock(), new FixtureActor { Current = actor });
        var args = typeof(MemoryMcpTools).GetConstructors().Single().GetParameters()
            .Select(p => p.ParameterType == typeof(IProjectDiscussionService) ? (object)service : null).ToArray();
        var tools = (MemoryMcpTools)Activator.CreateInstance(typeof(MemoryMcpTools), args)!;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddMcpServer().WithHttpTransport(o => o.Stateless = true).WithTools(tools);
        await using var app = builder.Build();
        app.MapMcp("/mcp");
        await app.StartAsync();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(app.Urls.Single() + "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }));
        async Task<DiscussionThreadDetailResult> Read(Guid id, string? cursor = null, Guid? anchor = null)
        {
            var arguments = new Dictionary<string, object?> { ["threadId"] = id, ["readerProjectId"] = "partner" };
            if (cursor is not null) arguments[cursor] = anchor;
            var result = await client.CallToolAsync("discussion_thread_get", arguments);
            Assert.NotEqual(true, result.IsError);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(result).Length;
            Assert.InRange(bytes, 1, 240_000);
            var page = result.StructuredContent!.Value.Deserialize<DiscussionThreadDetailResult>(JsonSerializerOptions.Web)!;
            output.WriteLine($"messages={page.Messages.Count} resultBytes={bytes}");
            Assert.Equal(page.Messages.Select(m => m.Id), page.UnreadMessageIds);
            return page;
        }

        async Task<int> Unread()
        {
            var result = await client.CallToolAsync("discussion_threads_list",
                new Dictionary<string, object?> { ["request"] = new { projectId = "partner" } });
            Assert.NotEqual(true, result.IsError);
            var root = result.StructuredContent!.Value;
            var list = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("result");
            return list.EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == large.Id).GetProperty("unreadCount").GetInt32();
        }

        Assert.Equal(512, await Unread());
        var sample = await Read(small.Id);
        Assert.True(sample.HasOlder);
        Assert.Null(await service.GetPageAsync(large.Id, "partner", new(MessageId: sample.Messages[0].Id), default));
        var latest = await Read(large.Id);
        Assert.False(latest.HasNewer);
        var original = large.Messages.OrderBy(m => m.CreatedAt).ThenBy(m => m.Id).Select(m => m.Id).ToArray();
        var tail = latest.Messages[^1].Id;
        Assert.Equal(original[^1], tail);
        var appended = new DiscussionMessage
        {
            ThreadId = large.Id,
            SenderProjectId = "host",
            CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(600),
            Content = "New notification"
        };
        database.Add(appended);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        var ids = latest.Messages.Select(m => m.Id).ToList();
        var page = latest;
        while (page.HasOlder)
        {
            page = await Read(large.Id, "beforeMessageId", page.Messages[0].Id);
            Assert.NotEmpty(page.Messages);
            Assert.True(page.HasNewer);
            ids.InsertRange(0, page.Messages.Select(m => m.Id));
            Assert.True(ids.Count <= original.Length);
        }
        Assert.Equal(original, ids);
        var receipt = await Read(large.Id, "messageId", original[123]);
        Assert.Equal(original[123], Assert.Single(receipt.Messages).Id);
        var invalid = await client.CallToolAsync("discussion_thread_get", new Dictionary<string, object?>
        {
            ["threadId"] = large.Id,
            ["readerProjectId"] = "partner",
            ["messageId"] = tail,
            ["afterMessageId"] = tail
        });
        Assert.True(invalid.IsError);
        var updates = await Read(large.Id, "afterMessageId", tail);
        Assert.Equal(appended.Id, Assert.Single(updates.Messages).Id);
        Assert.Equal(updates.Messages, (await Read(large.Id, "afterMessageId", tail)).Messages);
        Assert.Empty((await Read(large.Id, "afterMessageId", appended.Id)).Messages);
        Assert.Equal(513, await Unread());
        Assert.False(await database.Set<DiscussionParticipant>().AnyAsync(p => p.LastReadAt > DateTimeOffset.MinValue));
    }

    public class Store : DispatchProxy
    {
        public DbContext Database { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            "get_DiscussionThreads" => Database.Set<DiscussionThread>(),
            "get_DiscussionMessages" => Database.Set<DiscussionMessage>(),
            _ => throw new NotSupportedException(method?.Name)
        };
    }

    private sealed class FixtureActor : IRequestActorAccessor
    {
        public required ContextHubRequestActor Current { get; set; }
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class DiscussionDatabase()
        : DbContext(new DbContextOptionsBuilder<DiscussionDatabase>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options)
    {
        protected override void OnModelCreating(ModelBuilder model)
        {
            model.Entity<DiscussionThread>().HasMany(t => t.Participants).WithOne(p => p.Thread).HasForeignKey(p => p.ThreadId);
            model.Entity<DiscussionThread>().HasMany(t => t.Messages).WithOne(m => m.Thread).HasForeignKey(m => m.ThreadId);
            model.Entity<DiscussionParticipant>().HasKey(p => new { p.ThreadId, p.ProjectId });
        }
    }
}
