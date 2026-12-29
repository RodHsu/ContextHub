using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Memory.McpServer;
using Memory.McpTransport;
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
    public async Task Rest_offset_and_legacy_detail_coexist_with_bounded_reads()
    {
        var actor = new ContextHubRequestActor(Guid.NewGuid(), Guid.NewGuid(), "fixture", TenantUserRole.Member,
            [SecurityScopes.MemoryRead], ["partner"], true);
        await using var database = new DiscussionDatabase();
        DiscussionThread Thread(int count) => new()
        {
            TenantId = actor.TenantId,
            OwnerUserId = actor.UserId,
            HostProjectId = "host",
            UpdatedAt = DateTimeOffset.UnixEpoch.AddMinutes(count),
            Participants = [new() { ProjectId = "host" }, new() { ProjectId = "partner" }],
            Messages = Enumerable.Range(1, count).Select(i => new DiscussionMessage
            {
                SenderProjectId = i == count ? "partner" : "host",
                Content = $"Row {i}",
                CreatedAt = DateTimeOffset.UnixEpoch.AddSeconds(i)
            }).ToList()
        };
        var second = Thread(45);
        database.AddRange(second, Thread(46));
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();
        var context = DispatchProxy.Create<IApplicationDbContext, Store>();
        ((Store)context).Database = database;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IProjectDiscussionService>(
            new ProjectDiscussionService(context, new Clock(), new FixtureActor { Current = actor }));
        await using var app = builder.Build();
        app.MapGroup("/api/discussions").MapDiscussionReads();
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        const string path = "/api/discussions/threads";
        var all = await client.GetFromJsonAsync<DiscussionThreadResult[]>(path + "?projectId=partner");
        Assert.Equal(2, all!.Length);
        var row = Assert.Single((await client.GetFromJsonAsync<DiscussionThreadResult[]>(path + "?projectId=partner&limit=1&offset=1"))!);
        Assert.Equal(second.Id, row.Id);
        Assert.Equal(all[1].Id, row.Id);
        Assert.Equal(new[] { "host", "partner" }, row.ParticipantProjectIds);
        Assert.Equal(44, row.UnreadCount);
        Assert.Equal(all[1].UnreadCount, row.UnreadCount);
        var url = $"{path}/{row.Id}?readerProjectId=partner";
        var full = await client.GetFromJsonAsync<DiscussionThreadDetailResult>(url);
        Assert.Equal(45, full!.Messages.Count);
        var page = await client.GetFromJsonAsync<DiscussionThreadDetailResult>(url + "&limit=2");
        Assert.Equal(full.Messages.TakeLast(2).Select(m => m.Id), page!.Messages.Select(m => m.Id));
        Assert.True(page.HasOlder);
        var anchor = full.Messages[0].Id;
        var receipt = await client.GetFromJsonAsync<DiscussionThreadDetailResult>(url + "&messageId=" + anchor);
        Assert.Equal(anchor, Assert.Single(receipt!.Messages).Id);
        using var invalid = await client.GetAsync(url + "&limit=0");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, invalid.StatusCode);
    }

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
        app.UseMcpProtocolCompatibility();
        app.MapMcp("/mcp");
        await app.StartAsync();
        await VerifyRawAsync(app.Urls.Single(), large.Id);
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

    private static async Task VerifyRawAsync(string address, Guid threadId)
    {
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        async Task<JsonElement> Send(HttpRequestMessage request, int status = 200)
        {
            using (request)
            using (var response = await http.SendAsync(request))
            {
                Assert.Equal(status, (int)response.StatusCode);
                Assert.False(response.Headers.Contains("Mcp-Session-Id"));
                return McpProtocolTests.ExtractSseJson(await response.Content.ReadAsStringAsync());
            }
        }

        foreach (var method in new[] { "server/discover", "tools/list" })
        {
            var result = (await Send(McpProtocolTests.CreateModernRequest(method))).GetProperty("result");
            Assert.Equal(0, result.GetProperty("ttlMs").GetInt64());
            Assert.Equal("private", result.GetProperty("cacheScope").GetString());
            if (method == "server/discover")
            {
                Assert.Contains("2026-07-28", result.GetProperty("supportedVersions").EnumerateArray().Select(v => v.GetString()));
                Assert.NotEmpty(result.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo").GetProperty("name").GetString()!);
            }
            else
            {
                var tool = result.GetProperty("tools").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "discussion_thread_get");
                Assert.True(tool.GetProperty("inputSchema").GetProperty("properties").TryGetProperty("afterMessageId", out _));
            }
        }

        HttpRequestMessage Call() => McpProtocolTests.CreateModernRequest("tools/call", "discussion_thread_get",
            new { threadId, readerProjectId = "partner", limit = 2 });
        var call = (await Send(Call())).GetProperty("result");
        Assert.Equal(2, call.GetProperty("structuredContent").GetProperty("messages").GetArrayLength());
        foreach (var header in new[] { "Mcp-Name", "Mcp-Method" })
        {
            foreach (var mismatch in new[] { false, true })
            {
                var invalid = Call();
                invalid.Headers.Remove(header);
                if (mismatch) invalid.Headers.Add(header, "wrong");
                Assert.Equal(-32020, (await Send(invalid, 400)).GetProperty("error").GetProperty("code").GetInt32());
            }
        }
        var missingVersion = Call();
        missingVersion.Headers.Remove("MCP-Protocol-Version");
        await Send(missingVersion, 400);
        foreach (var key in new[] { "protocolVersion", "clientCapabilities" })
        {
            var missing = Call();
            var body = System.Text.Json.Nodes.JsonNode.Parse(await missing.Content!.ReadAsStringAsync())!;
            body["params"]!["_meta"]!.AsObject().Remove("io.modelcontextprotocol/" + key);
            missing.Content.Dispose();
            missing.Content = System.Net.Http.Json.JsonContent.Create(body);
            await Send(missing, 400);
        }
        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            using var probe = new HttpRequestMessage(method, "/mcp");
            using var rejected = await http.SendAsync(probe);
            Assert.Equal(System.Net.HttpStatusCode.MethodNotAllowed, rejected.StatusCode);
        }
        var stale = Call();
        stale.Headers.Add("Mcp-Session-Id", "synthetic");
        await Send(stale, 400);
        var wrong = Call();
        wrong.Headers.Remove("MCP-Protocol-Version");
        wrong.Headers.Add("MCP-Protocol-Version", "2025-11-25");
        await Send(wrong, 400);
        foreach (var method in new[] { "initialize", "tools/list" })
        {
            var legacy = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = System.Net.Http.Json.JsonContent.Create(new
                {
                    jsonrpc = "2.0",
                    id = 1,
                    method,
                    @params = method == "initialize" ? (object)new
                    {
                        protocolVersion = "2025-11-25",
                        capabilities = new { },
                        clientInfo = new { name = "fixture", version = "1" }
                    } : new { }
                })
            };
            legacy.Headers.Add("MCP-Protocol-Version", "2025-11-25");
            legacy.Headers.Accept.ParseAdd("application/json, text/event-stream");
            var result = (await Send(legacy)).GetProperty("result");
            Assert.True(result.TryGetProperty(method == "initialize" ? "protocolVersion" : "tools", out _));
        }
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
