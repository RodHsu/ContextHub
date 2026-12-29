using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Memory.McpProtocolTests;

public sealed class McpProtocolTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [Fact]
    public async Task Manifest_tool_preserves_explicit_failure_code_instead_of_generic_server_error()
    {
        var type = typeof(Memory.McpServer.MemoryMcpTools);
        var args = type.GetConstructors().Single().GetParameters()
            .Select(p => p.ParameterType == typeof(IMemoryManifestService) ? (object)new RejectManifest() : null).ToArray();
        var tools = (Memory.McpServer.MemoryMcpTools)Activator.CreateInstance(type, args)!;
        var read = () => tools.memory_manifest_read(new("ContextHub", Guid.NewGuid()));
        (await read.Should().ThrowAsync<ModelContextProtocol.McpException>()).Which.Message.Should().Be("manifest-expired");
        var verify = () => tools.memory_manifest_verify(new("ContextHub", Guid.NewGuid(), [Guid.NewGuid()]));
        (await verify.Should().ThrowAsync<ModelContextProtocol.McpException>()).Which.Message.Should().Be("manifest-access-changed");
    }

    private sealed class RejectManifest : IMemoryManifestService
    {
        public Task<MemoryManifestPage> ReadAsync(MemoryManifestReadRequest request, CancellationToken cancellationToken)
            => throw new MemoryManifestException("manifest-expired");
        public Task<IReadOnlyList<MemoryManifestVerification>> VerifyAsync(MemoryManifestVerifyRequest request, CancellationToken cancellationToken)
            => throw new MemoryManifestException("manifest-access-changed");
    }

    [DockerRequiredFact]
    public async Task Streamable_http_managed_file_discovery_requires_an_explicit_project()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var callId = 0;
        foreach (var tool in new[] { "managed_files_list", "managed_files_search" })
        {
            var arguments = new Dictionary<string, object?>();
            if (tool == "managed_files_search")
                arguments["query"] = "managed-file-discovery-test";

            var omitted = ExtractSseJson(await SendMcpAsync(client, null, ++callId, "tools/call", new { name = tool, arguments }));
            (omitted.TryGetProperty("error", out _) ||
                omitted.GetProperty("result").GetProperty("isError").GetBoolean()).Should().BeTrue();

            foreach (var project in new[] { "", " \t " })
            {
                arguments["projectId"] = project;
                var invalid = await SendMcpAsync(client, null, ++callId, "tools/call", new { name = tool, arguments });
                ExtractSseJson(invalid).GetProperty("result").GetProperty("isError").GetBoolean().Should().BeTrue();
                ExtractToolText(invalid).Should().EndWith("projectId is required.");
            }

            arguments["projectId"] = "default";
            var valid = ExtractSseJson(await SendMcpAsync(client, null, ++callId, "tools/call", new { name = tool, arguments }))
                .GetProperty("result");
            (valid.TryGetProperty("isError", out var error) && error.GetBoolean()).Should().BeFalse();
        }
    }

    [DockerRequiredFact]
    public async Task Streamable_http_manifest_contract_is_published_and_replays_one_snapshot()
    {
        var project = "manifest-http-" + Guid.NewGuid().ToString("N");
        Guid[] expectedIds;
        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var user = await db.TenantUsers.SingleAsync(x => x.Username == "contract-test-admin");
            var now = DateTimeOffset.UtcNow;
            var rows = Enumerable.Range(0, 237).Select(i => new MemoryItem
            {
                TenantId = user.TenantId,
                OwnerUserId = user.Id,
                ProjectId = i % 2 == 0 ? project : project.ToUpperInvariant(),
                ExternalKey = Guid.NewGuid().ToString(),
                Scope = MemoryScope.Project,
                MemoryType = MemoryType.Fact,
                Version = i % 3 + 1,
                Status = (MemoryStatus)(i % 4),
                CreatedAt = now,
                UpdatedAt = now,
                Content = "stopped-manifest-body",
                SourceRef = "private-manifest-locator"
            }).ToArray();
            db.MemoryItems.AddRange(rows);
            await db.SaveChangesAsync();
            expectedIds = rows.Select(x => x.Id).ToArray();
        }
        using var client = environment.GetFactory().CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client);
        await using var mcp = await McpClient.CreateAsync(transport);
        var tools = await mcp.ListToolsAsync();
        tools.Select(x => x.Name).Should().Contain(["memory_manifest_read", "memory_manifest_verify"]);
        var requestId = Guid.NewGuid();
        var args = new { name = "memory_manifest_read", arguments = new { request = new { projectId = project, requestId, allAuthorizedProjects = false, pageSize = 100 } } };
        var first = ExtractToolJson(await SendMcpAsync(client, null!, 30, "tools/call", args));
        var replay = ExtractToolJson(await SendMcpAsync(client, null!, 31, "tools/call", args));
        replay.GetProperty("snapshotId").GetString().Should().Be(first.GetProperty("snapshotId").GetString());
        first.GetProperty("countInvariantSatisfied").GetBoolean().Should().BeTrue();
        var ids = new List<Guid>();
        var page = first;
        var messageId = 32;
        while (true)
        {
            page.GetProperty("authorizedTotal").GetInt32().Should().Be(first.GetProperty("authorizedTotal").GetInt32());
            page.GetProperty("countInvariantSatisfied").GetBoolean().Should().BeTrue();
            foreach (var item in page.GetProperty("items").EnumerateArray())
            {
                item.TryGetProperty("content", out _).Should().BeFalse();
                item.TryGetProperty("summary", out _).Should().BeFalse();
                item.TryGetProperty("sourceRef", out _).Should().BeFalse();
                ids.Add(item.GetProperty("memoryId").GetGuid());
            }
            if (page.GetProperty("endOfSnapshot").GetBoolean()) break;
            var continuation = new
            {
                name = "memory_manifest_read",
                arguments = new
                {
                    request = new
                    {
                        projectId = project,
                        requestId,
                        allAuthorizedProjects = false,
                        pageSize = 100,
                        snapshotId = first.GetProperty("snapshotId").GetGuid(),
                        cursor = page.GetProperty("nextCursor").GetString()
                    }
                }
            };
            page = ExtractToolJson(await SendMcpAsync(client, null!, messageId++, "tools/call", continuation));
            var repeated = ExtractToolJson(await SendMcpAsync(client, null!, messageId++, "tools/call", continuation));
            repeated.ToString().Should().Be(page.ToString());
        }
        ids.Should().HaveCount(first.GetProperty("authorizedTotal").GetInt32());
        ids.Distinct().Should().HaveCount(ids.Count);
        ids.Should().Contain(expectedIds);
        var verified = ExtractToolJson(await SendMcpAsync(client, null!, messageId, "tools/call", new
        {
            name = "memory_manifest_verify",
            arguments = new
            {
                request = new
                {
                    projectId = project.ToUpperInvariant(),
                    snapshotId = first.GetProperty("snapshotId").GetGuid(),
                    memoryIds = expectedIds.Take(100).ToArray()
                }
            }
        }));
        verified.EnumerateArray().Should().HaveCount(100);
        verified.EnumerateArray().Should().OnlyContain(x => x.GetProperty("state").GetString() == "Unchanged");
    }

    [DockerRequiredFact]
    public async Task Streamable_http_work_item_definition_and_status_remain_independent_through_legacy_creation_and_edit_replay()
    {
        var projectId = $"work-item-definition-{Guid.NewGuid():N}";
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);

        var created = await CallToolAsync(30, "project_work_item_create", new
        {
            projectId,
            title = "Verify status and definition independently"
        });
        var workItemId = created.GetProperty("id").GetGuid();
        workItemId.Should().NotBeEmpty();
        created.GetProperty("status").GetString().Should().Be(nameof(ProjectWorkItemStatus.Pending));
        created.GetProperty("definitionState").GetString().Should().Be(nameof(ProjectWorkItemDefinitionState.Draft));
        var createdRevision = created.GetProperty("revision").GetInt64();

        var definitionEdit = new WorkItemEditCommand(
            projectId, workItemId, createdRevision, Guid.NewGuid().ToString("N"), WorkItemEditOperation.Update,
            new WorkItemEditPatch(DefinitionState: ProjectWorkItemDefinitionState.ReadyForDevelopment));
        var editPath = $"/api/work-items/{workItemId:D}/edits";
        using var definitionResponse = await client.PostAsJsonAsync(editPath, definitionEdit);
        definitionResponse.EnsureSuccessStatusCode();
        var firstReceipt = (await definitionResponse.Content.ReadFromJsonAsync<WorkItemEditReceipt>())!;
        firstReceipt.ReceiptId.Should().NotBeEmpty();
        firstReceipt.HistoryId.Should().NotBeNull();
        firstReceipt.Changed.Should().BeTrue();
        firstReceipt.Replayed.Should().BeFalse();
        firstReceipt.PreviousRevision.Should().Be(createdRevision);
        firstReceipt.Revision.Should().Be(createdRevision + 1);
        firstReceipt.Result.Status.Should().Be(ProjectWorkItemStatus.Pending);
        firstReceipt.Result.DefinitionState.Should().Be(ProjectWorkItemDefinitionState.ReadyForDevelopment);

        var started = await CallToolAsync(31, "project_work_item_update", new
        {
            id = workItemId,
            status = nameof(ProjectWorkItemStatus.InProgress),
            expectedRevision = firstReceipt.Revision,
            requestId = Guid.NewGuid().ToString("N")
        });
        started.GetProperty("id").GetGuid().Should().Be(workItemId);
        started.GetProperty("status").GetString().Should().Be(nameof(ProjectWorkItemStatus.InProgress));
        started.GetProperty("definitionState").GetString().Should().Be(nameof(ProjectWorkItemDefinitionState.ReadyForDevelopment));
        var currentRevision = started.GetProperty("revision").GetInt64();
        currentRevision.Should().Be(firstReceipt.Revision + 1);

        using var replayResponse = await client.PostAsJsonAsync(editPath, definitionEdit);
        replayResponse.EnsureSuccessStatusCode();
        var replay = (await replayResponse.Content.ReadFromJsonAsync<WorkItemEditReceipt>())!;
        replay.Should().BeEquivalentTo(firstReceipt with { Replayed = true });

        var current = (await client.GetFromJsonAsync<ProjectWorkItemResult>(
            $"/api/work-items/{workItemId:D}?projectId={projectId}"))!;
        current.Id.Should().Be(workItemId);
        current.Status.Should().Be(ProjectWorkItemStatus.InProgress);
        current.DefinitionState.Should().Be(ProjectWorkItemDefinitionState.ReadyForDevelopment);
        current.Revision.Should().Be(currentRevision);

        var listed = await CallToolAsync(32, "project_work_items_list", new
        {
            projectId,
            status = nameof(ProjectWorkItemStatus.InProgress),
            definitionState = nameof(ProjectWorkItemDefinitionState.ReadyForDevelopment)
        });
        var listedItem = listed.EnumerateArray().Should()
            .ContainSingle(item => item.GetProperty("id").GetGuid() == workItemId).Subject;
        listedItem.GetProperty("status").GetString().Should().Be(nameof(ProjectWorkItemStatus.InProgress));
        listedItem.GetProperty("definitionState").GetString().Should().Be(nameof(ProjectWorkItemDefinitionState.ReadyForDevelopment));
        listedItem.GetProperty("revision").GetInt64().Should().Be(currentRevision);

        async Task<JsonElement> CallToolAsync(int id, string name, object request)
        {
            var payload = await SendMcpAsync(client, null, id, "tools/call", new { name, arguments = new { request } });
            return ExtractToolJson(payload);
        }
    }

    [DockerRequiredFact]
    public async Task Streamable_http_memory_edits_use_original_intent_and_return_only_the_exact_scoped_receipt()
    {
        var projectId = $"Mcp-Memory-Edit-{Guid.NewGuid():N}";
        var factory = environment.GetFactory();
        MemoryDocument memory;
        using (var scope = factory.Services.CreateScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            memory = await scope.ServiceProvider.GetRequiredService<IMemoryService>().UpsertAsync(new(
                projectId, MemoryScope.Project, MemoryType.Fact, "Original title", "Original body",
                "", "test", "memory-edit-protocol", [], 0.5m, 0.5m, ProjectId: projectId), default);
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var edit = new MemoryEditCommand(projectId.ToLowerInvariant(), memory.Id, memory.Version,
            Guid.NewGuid().ToString("N"), new(Content: "Updated synthetic content"));
        (await ErrorAsync(41, edit with { ExpectedVersion = 0 })).Should().Contain(SafeEditConflictCodes.MissingReadVersion);
        var first = ExtractToolJson(await CallAsync(42, "memory_edit", edit)).Deserialize<MemoryEditReceipt>(JsonSerializerOptions.Web)!;
        first.PreviousVersion.Should().Be(memory.Version);
        first.Version.Should().Be(memory.Version + 1);
        first.ProjectId.Should().Be(projectId);
        first.RequestHash.Should().Be(MemoryEditContract.Hash(edit));
        first.Replayed.Should().BeFalse();
        var replay = ExtractToolJson(await CallAsync(43, "memory_edit", edit)).Deserialize<MemoryEditReceipt>(JsonSerializerOptions.Web)!;
        replay.Should().BeEquivalentTo(first with { Replayed = true });
        (await ErrorAsync(44, edit with { Patch = new(Title: "Changed intent") })).Should().Contain(SafeEditConflictCodes.RequestIdentityMismatch);
        (await ErrorAsync(45, edit with { RequestId = Guid.NewGuid().ToString("N") })).Should().Contain(SafeEditConflictCodes.StaleReadVersion);

        var lookup = new MemoryEditRecoveryRequest(projectId, memory.Id, edit.RequestId, MemoryEditContract.Hash(edit));
        var recovered = ExtractToolJson(await CallAsync(46, "memory_edit_receipt_get", lookup)).Deserialize<MemoryEditReceipt>(JsonSerializerOptions.Web)!;
        recovered.Should().BeEquivalentTo(first with { Replayed = true });
        var mismatch = ExtractSseJson(await CallAsync(47, "memory_edit_receipt_get",
            lookup with { ExpectedRequestHash = new string('0', 64) })).GetProperty("result");
        mismatch.GetProperty("isError").GetBoolean().Should().BeTrue();
        mismatch.GetRawText().Should().Contain(SafeEditConflictCodes.RequestIdentityMismatch);
        var absent = ExtractSseJson(await CallAsync(48, "memory_edit_receipt_get", lookup with { MemoryId = Guid.NewGuid() })).GetProperty("result");
        var wrongProject = ExtractSseJson(await CallAsync(49, "memory_edit_receipt_get", lookup with { ProjectId = projectId + "-wrong" })).GetProperty("result");
        wrongProject.GetRawText().Should().Be(absent.GetRawText());

        using var verification = factory.Services.CreateScope();
        var db = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await db.MemoryItems.AsNoTracking().SingleAsync(x => x.Id == memory.Id)).Version.Should().Be(first.Version);
        (await db.MemoryEditReceipts.CountAsync(x => x.MemoryItemId == memory.Id)).Should().Be(1);

        Task<string> CallAsync(int id, string name, object request) =>
            SendMcpAsync(client, null, id, "tools/call", new { name, arguments = new { request = JsonSerializer.SerializeToElement(request, JsonSerializerOptions.Web) } });

        async Task<string> ErrorAsync(int id, MemoryEditCommand request)
        {
            var result = ExtractSseJson(await CallAsync(id, "memory_edit", request)).GetProperty("result");
            result.GetProperty("isError").GetBoolean().Should().BeTrue();
            var error = result.GetRawText();
            error.Should().NotContain(request.Patch.Content ?? request.Patch.Title!);
            return error;
        }
    }

    [DockerRequiredFact]
    public async Task Streamable_http_memory_history_lists_summaries_and_requires_exact_existing_scope_for_body()
    {
        var projectId = $"Mcp-History-{Guid.NewGuid():N}";
        var factory = environment.GetFactory();
        Guid memoryId;
        const string previousBody = "Synthetic previous version text.";
        using (var scope = factory.Services.CreateScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            var service = scope.ServiceProvider.GetRequiredService<IMemoryService>();
            var request = new MemoryUpsertRequest(
                ExternalKey: $"fixture:{projectId}",
                Scope: MemoryScope.Project,
                MemoryType: MemoryType.Fact,
                Title: "Historical fixture",
                Content: previousBody,
                Summary: "A distinct historical summary.",
                SourceType: "test",
                SourceRef: "memory-history-protocol",
                Tags: [],
                Importance: 0.6m,
                Confidence: 1m,
                ProjectId: projectId);
            var created = await service.UpsertAsync(request, default);
            memoryId = created.Id;
            await service.UpsertAsync(request with { Content = "Current version text." }, default);
        }

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var history = ExtractToolJson(await SendMcpAsync(client, null, 41, "tools/call", new
        {
            name = "memory_revisions_list",
            arguments = new { projectId = projectId.ToLowerInvariant(), memoryId, page = 2, pageSize = 1 }
        }));
        history.GetProperty("totalCount").GetInt32().Should().Be(2);
        var row = history.GetProperty("items").EnumerateArray().Single();
        row.TryGetProperty("content", out _).Should().BeFalse();
        row.GetProperty("version").GetInt32().Should().Be(1);
        var revisionId = row.GetProperty("id").GetGuid();
        var body = ExtractToolJson(await BodyAsync(42, projectId.ToLowerInvariant(), revisionId));
        body.GetProperty("projectId").GetString().Should().Be(projectId);
        body.GetProperty("content").GetString().Should().Be(previousBody);
        var absent = ExtractSseJson(await BodyAsync(43, projectId, Guid.NewGuid())).GetProperty("result");
        ExtractSseJson(await BodyAsync(44, projectId + "-other", revisionId)).GetProperty("result").GetRawText()
            .Should().Be(absent.GetRawText());

        Task<string> BodyAsync(int callId, string requestedProjectId, Guid requestedRevisionId)
            => SendMcpAsync(client, null, callId, "tools/call", new
            {
                name = "memory_revision_get",
                arguments = new { projectId = requestedProjectId, memoryId, revisionId = requestedRevisionId }
            });
    }

    [DockerRequiredFact]
    public async Task Streamable_http_work_item_lookup_reads_current_revision_only_in_its_explicit_project()
    {
        var projectId = $"work-item-lookup-{Guid.NewGuid():N}";
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var created = ExtractToolJson(await SendMcpAsync(client, null, 30, "tools/call", new
        {
            name = "project_work_item_create",
            arguments = new { request = new { projectId, title = "Lookup by scoped identity" } }
        }));
        var id = created.GetProperty("id").GetGuid();
        var current = ExtractToolJson(await LookupAsync(31, projectId.ToUpperInvariant(), id, false));
        current.GetProperty("projectId").GetString().Should().Be(projectId);
        current.GetProperty("revision").GetInt64().Should().Be(created.GetProperty("revision").GetInt64());
        var unavailable = ExtractSseJson(await LookupAsync(32, projectId, Guid.NewGuid(), true)).GetProperty("result");
        ExtractSseJson(await LookupAsync(33, projectId + "-other", id, true)).GetProperty("result").GetRawText()
            .Should().Be(unavailable.GetRawText());

        await SendMcpAsync(client, null, 34, "tools/call", new
        {
            name = "project_work_item_archive",
            arguments = new { workItemId = id, expectedRevision = current.GetProperty("revision").GetInt64(), requestId = Guid.NewGuid().ToString("N") }
        });
        ExtractSseJson(await LookupAsync(35, projectId, id, false)).GetProperty("result").GetRawText()
            .Should().Be(unavailable.GetRawText());
        var archived = ExtractToolJson(await LookupAsync(36, projectId, id, true));
        archived.GetProperty("isArchived").GetBoolean().Should().BeTrue();
        archived.GetProperty("revision").GetInt64().Should().Be(current.GetProperty("revision").GetInt64() + 1);

        Task<string> LookupAsync(int messageId, string scope, Guid workItemId, bool includeArchived)
            => SendMcpAsync(client, null, messageId, "tools/call", new
            {
                name = "project_work_item_get",
                arguments = new { projectId = scope, workItemId, includeArchived }
            });
    }

    [DockerRequiredFact]
    public async Task Streamable_http_member_discussion_read_requires_ownership_and_a_readable_project()
    {
        var factory = environment.GetFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenantId = await db.TenantUsers.Where(user => user.Username == "contract-test-admin").Select(user => user.TenantId).SingleAsync();
        var reader = $"member-reader-{Guid.NewGuid():N}";
        var host = $"member-host-{Guid.NewGuid():N}";
        var foreignTenant = new Tenant { Slug = host, DisplayName = "Other MCP tenant" };
        var member = new TenantUser { TenantId = tenantId, Username = reader, Role = TenantUserRole.Member };
        var peer = new TenantUser { TenantId = tenantId, Username = host, Role = TenantUserRole.Member };
        var foreign = new TenantUser { TenantId = foreignTenant.Id, Username = reader, Role = TenantUserRole.Member };
        var ownedThread = Thread(member);
        var peerThread = Thread(peer);
        var foreignThread = Thread(foreign);
        db.AddRange(foreignTenant, member, peer, foreign);
        await db.SaveChangesAsync();
        db.AddRange(ownedThread, peerThread, foreignThread);
        await db.SaveChangesAsync();

        client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-TenantId", tenantId.ToString("D"));
        client.DefaultRequestHeaders.Add("X-ContextHub-Act-As-UserId", member.Id.ToString("D"));

        var visible = ExtractToolJson(await ReadAsync(90, ownedThread.Id));
        visible.GetProperty("id").GetGuid().Should().Be(ownedThread.Id);
        visible.GetProperty("readerProjectId").GetString().Should().Be(reader);
        var unavailable = ExtractSseJson(await ReadAsync(91, Guid.NewGuid())).GetProperty("result").GetRawText();
        ExtractSseJson(await ReadAsync(92, peerThread.Id)).GetProperty("result").GetRawText().Should().Be(unavailable);
        ExtractSseJson(await ReadAsync(93, foreignThread.Id)).GetProperty("result").GetRawText().Should().Be(unavailable);

        db.TenantProjectGrants.Add(new TenantProjectGrant { TenantId = tenantId, ProjectId = host, CanRead = false, CanWrite = false });
        await db.SaveChangesAsync();
        ExtractSseJson(await ReadAsync(94, ownedThread.Id)).GetProperty("result").GetRawText().Should().Be(unavailable);

        DiscussionThread Thread(TenantUser owner) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            HostProjectId = host,
            Title = "Synthetic participant-scoped discussion",
            Participants = [new() { ProjectId = host }, new() { ProjectId = reader }],
            Messages = [new() { SenderProjectId = host, Content = "Synthetic discussion message" }]
        };

        Task<string> ReadAsync(int messageId, Guid threadId)
            => SendMcpAsync(client, null, messageId, "tools/call", new
            {
                name = "discussion_thread_get",
                arguments = new { threadId, readerProjectId = reader }
            });
    }

    [DockerRequiredFact]
    public async Task Streamable_http_project_aliases_update_one_record_and_preserve_its_original_spelling()
    {
        var factory = environment.GetFactory();
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client);
        await using var mcpClient = await McpClient.CreateAsync(transport);
        _ = await mcpClient.ListToolsAsync();
        var suffix = "-" + Guid.NewGuid().ToString("N");
        var originalProject = "Tt" + suffix;
        string? originalId = null;
        var callId = 10;
        foreach (var prefix in new[] { "Tt", "TT", "tT", "tt" })
        {
            var alias = prefix + suffix;
            var updated = await SendMcpAsync(client, null!, callId++, "tools/call", new
            {
                name = "project_information_upsert",
                arguments = new { request = new { projectId = alias, description = "Project alias protocol fixture" } }
            });
            var id = ExtractToolJsonField(updated, "memoryId");
            originalId ??= id;
            id.Should().Be(originalId);
            ExtractToolJsonField(updated, "projectId").Should().Be(originalProject);
            var read = await SendMcpAsync(client, null!, callId++, "tools/call", new
            {
                name = "project_information_get",
                arguments = new { projectId = alias }
            });
            ExtractToolJsonField(read, "memoryId").Should().Be(originalId);
            ExtractToolJsonField(read, "projectId").Should().Be(originalProject);
        }
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        (await db.MemoryItems.CountAsync(x => ProjectContext.Matches(x.ProjectId, originalProject)
            && x.ExternalKey == "system:project-information")).Should().Be(1);
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Mcp_Should_Reject_Anonymous_Request()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = null;

        using var response = await client.PostAsync(
            "/mcp",
            new StringContent("""{"jsonrpc":"2.0","id":"anonymous","method":"tools/list"}""", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.Unauthorized);
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Should_Normalize_ChatGpt_Legacy_Metadata_And_Preserve_Modern_Metadata()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);

        using var legacyRequest = CreateRawProtocolRequest(
            "2025-11-25",
            """
            {"jsonrpc":"2.0","id":"legacy-chatgpt","method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2025-11-25","io.modelcontextprotocol/clientInfo":{"name":"ChatGPT","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}}
            """,
            staleSessionId: "stale-session-from-prior-release");
        using var legacyResponse = await client.SendAsync(legacyRequest);
        var legacyPayload = await legacyResponse.Content.ReadAsStringAsync();

        legacyResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, legacyPayload);
        legacyPayload.Should().Contain("tools");
        legacyPayload.Should().NotContain("The reserved per-request metadata key '_meta/io.modelcontextprotocol/clientCapabilities' is not valid with protocol version '2025-11-25'.");

        using var modernRequest = CreateRawProtocolRequest(
            "2026-07-28",
            """
            {"jsonrpc":"2.0","id":"modern","method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"protocol-test","version":"1"},"io.modelcontextprotocol/clientCapabilities":{}}}}
            """);
        using var modernResponse = await client.SendAsync(modernRequest);
        var modernPayload = await modernResponse.Content.ReadAsStringAsync();

        modernResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, modernPayload);
        modernPayload.Should().Contain("tools");

        using var mismatchRequest = CreateRawProtocolRequest(
            "2025-11-25",
            """
            {"jsonrpc":"2.0","id":"mismatch","method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}}}}
            """);
        using var mismatchResponse = await client.SendAsync(mismatchRequest);
        var mismatchPayload = await mismatchResponse.Content.ReadAsStringAsync();

        mismatchResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        mismatchPayload.Should().Contain("protocol version mismatch");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Server_Discover_Should_Advertise_Modern_Protocol_Without_Transport_Session()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MemoryApplicationFactory.TestBootstrapToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "server/discover",
                @params = new
                {
                    _meta = new Dictionary<string, object>
                    {
                        ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                        ["io.modelcontextprotocol/clientInfo"] = new { name = "raw-discovery-test", version = "1.0" },
                        ["io.modelcontextprotocol/clientCapabilities"] = new { }
                    }
                }
            })
        };
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "server/discover");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        response.Headers.Contains("Mcp-Session-Id").Should().BeFalse();
        var result = ExtractSseJson(await response.Content.ReadAsStringAsync()).GetProperty("result");
        result.GetProperty("supportedVersions").EnumerateArray()
            .Select(static version => version.GetString())
            .Should()
            .Contain("2026-07-28");
        result.GetProperty("_meta")
            .GetProperty("io.modelcontextprotocol/serverInfo")
            .GetProperty("name")
            .GetString()
            .Should()
            .NotBeNullOrWhiteSpace();
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Mcp_Should_Reject_Untrusted_Origin_And_Accept_Configured_Origin()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MemoryApplicationFactory.TestBootstrapToken);

        using var rejectedRequest = CreateModernRequest("tools/list");
        rejectedRequest.Headers.Add("Origin", "https://attacker.example.test");
        using var rejectedResponse = await client.SendAsync(rejectedRequest);
        rejectedResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);

        using var acceptedRequest = CreateModernRequest("tools/list");
        acceptedRequest.Headers.Add("Origin", "https://trusted-mcp.example.test");
        using var acceptedResponse = await client.SendAsync(acceptedRequest);
        acceptedResponse.EnsureSuccessStatusCode();
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Modern_Request_Should_Reject_Missing_Or_Mismatched_Routing_Headers()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MemoryApplicationFactory.TestBootstrapToken);

        using var missingHeaderRequest = CreateModernRequest("tools/list", includeRoutingHeaders: false);
        using var missingHeaderResponse = await client.SendAsync(missingHeaderRequest);
        missingHeaderResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await missingHeaderResponse.Content.ReadAsStringAsync()).Should().Contain("-32020");

        using var mismatchedMethodRequest = CreateModernRequest("tools/list");
        mismatchedMethodRequest.Headers.Remove("Mcp-Method");
        mismatchedMethodRequest.Headers.Add("Mcp-Method", "tools/call");
        using var mismatchedMethodResponse = await client.SendAsync(mismatchedMethodRequest);
        mismatchedMethodResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await mismatchedMethodResponse.Content.ReadAsStringAsync()).Should().Contain("-32020");

        using var mismatchedNameRequest = CreateModernRequest("tools/call", "memory_search", new { query = "security" });
        mismatchedNameRequest.Headers.Remove("Mcp-Name");
        mismatchedNameRequest.Headers.Add("Mcp-Name", "memory_upsert");
        using var mismatchedNameResponse = await client.SendAsync(mismatchedNameRequest);
        mismatchedNameResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await mismatchedNameResponse.Content.ReadAsStringAsync()).Should().Contain("-32020");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Modern_Endpoint_Should_Reject_Legacy_Stream_Methods_And_Stale_Session_Headers()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MemoryApplicationFactory.TestBootstrapToken);

        using var getResponse = await client.GetAsync("/mcp");
        getResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.MethodNotAllowed);

        using var deleteResponse = await client.DeleteAsync("/mcp");
        deleteResponse.StatusCode.Should().Be(System.Net.HttpStatusCode.MethodNotAllowed);

        using var request = CreateModernRequest("tools/list");
        request.Headers.Add("Mcp-Session-Id", "attacker-controlled-session");
        request.Headers.Add("Last-Event-ID", "stale-event");
        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Mcp-Session-Id is not valid with stateless MCP protocol version");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Legacy_Initialize_And_Tools_List_Should_Work_Without_Transport_Session()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MemoryApplicationFactory.TestBootstrapToken);

        using var initializeRequest = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { },
                    clientInfo = new { name = "legacy-compatibility-test", version = "1.0" }
                }
            })
        };
        initializeRequest.Headers.Add("MCP-Protocol-Version", "2025-11-25");
        initializeRequest.Headers.Accept.ParseAdd("application/json");
        initializeRequest.Headers.Accept.ParseAdd("text/event-stream");

        using var initializeResponse = await client.SendAsync(initializeRequest);
        initializeResponse.EnsureSuccessStatusCode();
        initializeResponse.Headers.Contains("Mcp-Session-Id").Should().BeFalse();

        using var listRequest = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 2,
                method = "tools/list",
                @params = new { }
            })
        };
        listRequest.Headers.Add("MCP-Protocol-Version", "2025-11-25");
        listRequest.Headers.Accept.ParseAdd("application/json");
        listRequest.Headers.Accept.ParseAdd("text/event-stream");

        using var listResponse = await client.SendAsync(listRequest);
        listResponse.EnsureSuccessStatusCode();
        (await listResponse.Content.ReadAsStringAsync()).Should().Contain("memory_search");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Modern_Request_Should_Reject_Header_And_Meta_Version_Mismatch()
    {
        using var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            MemoryApplicationFactory.TestBootstrapToken);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "tools/list",
                @params = new
                {
                    _meta = new Dictionary<string, object>
                    {
                        ["io.modelcontextprotocol/protocolVersion"] = "2025-11-25",
                        ["io.modelcontextprotocol/clientCapabilities"] = new { }
                    }
                }
            })
        };
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", "tools/list");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(System.Net.HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("protocol version mismatch");
    }

    internal static HttpRequestMessage CreateModernRequest(
        string method,
        string? name = null,
        object? arguments = null,
        bool includeRoutingHeaders = true)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["_meta"] = new Dictionary<string, object>
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new { name = "security-contract-test", version = "1.0" },
                ["io.modelcontextprotocol/clientCapabilities"] = new { }
            }
        };
        if (name is not null)
        {
            parameters["name"] = name;
            parameters["arguments"] = arguments ?? new { };
        }

        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = Guid.NewGuid().ToString("N"),
                method,
                @params = parameters
            })
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        if (includeRoutingHeaders)
        {
            request.Headers.Add("Mcp-Method", method);
            if (name is not null)
            {
                request.Headers.Add("Mcp-Name", name);
            }
        }

        return request;
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Tools_List_And_Call_Should_Work_With_Modern_Stateless_Protocol()
    {
        var toolCallStartedAt = DateTimeOffset.UtcNow;
        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
            var processor = scope.ServiceProvider.GetRequiredService<IBackgroundJobProcessor>();
            var dbContext = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();

            await memoryService.UpsertAsync(
                new MemoryUpsertRequest(
                    ExternalKey: "repo:mcp:1",
                    Scope: MemoryScope.Project,
                    MemoryType: MemoryType.Artifact,
                    Title: "MCP transport note",
                    Content: "The MCP endpoint uses Streamable HTTP at /mcp.",
                    Summary: "MCP endpoint note",
                    SourceType: "document",
                    SourceRef: "spec",
                    Tags: ["mcp", "transport"],
                    Importance: 0.8m,
                    Confidence: 0.95m),
                CancellationToken.None);

            dbContext.RuntimeLogEntries.AddRange(
                new RuntimeLogEntry
                {
                    ServiceName = "mcp-server",
                    Category = "Memory.McpProtocolTests",
                    Level = "Error",
                    Message = "MCP log search validation event.",
                    Exception = "System.Exception: synthetic",
                    TraceId = "trace-mcp-log-1",
                    RequestId = "request-mcp-log-1",
                    PayloadJson = """{"kind":"mcp-test"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new RuntimeLogEntry
                {
                    ServiceName = "worker",
                    Category = "Memory.McpProtocolTests",
                    Level = "Warning",
                    Message = "MCP log search validation event from worker.",
                    Exception = string.Empty,
                    TraceId = "trace-mcp-log-2",
                    RequestId = "request-mcp-log-2",
                    PayloadJson = """{"kind":"mcp-test-worker"}""",
                    CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-1)
                });

            await dbContext.SaveChangesAsync(CancellationToken.None);
            await processor.ProcessNextAsync(CancellationToken.None);
        }

        var captureHandler = new SessionCaptureHandler(environment.GetFactory().Server.CreateHandler());
        using var client = new HttpClient(captureHandler)
        {
            BaseAddress = environment.GetFactory().Server.BaseAddress
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client);

        await using var mcpClient = await McpClient.CreateAsync(transport);
        var tools = await mcpClient.ListToolsAsync();
        tools.Should().NotBeEmpty();
        mcpClient.NegotiatedProtocolVersion.Should().Be("2026-07-28");

        var sessionId = captureHandler.SessionId;
        sessionId.Should().BeNull("MCP 2026-07-28 uses stateless Streamable HTTP");

        var toolsPayload = await SendMcpAsync(client, sessionId!, 2, "tools/list", new { });
        var bootstrapPayload = await SendMcpAsync(client, sessionId!, 3, "tools/call", new
        {
            name = "describe_context_hub",
            arguments = new { }
        });
        var bootstrapWithProjectPayload = await SendMcpAsync(client, sessionId!, 4, "tools/call", new
        {
            name = "describe_context_hub",
            arguments = new
            {
                projectId = "ContextHub"
            }
        });
        var searchPayload = await SendMcpAsync(client, sessionId!, 5, "tools/call", new
        {
            name = "memory_search",
            arguments = new
            {
                query = "MCP endpoint",
                limit = 5,
                includeArchived = false
            }
        });
        var logPayload = await SendMcpAsync(client, sessionId!, 6, "tools/call", new
        {
            name = "log_search",
            arguments = new
            {
                request = new
                {
                    query = "validation event",
                    serviceName = "mcp-server,worker",
                    level = "Error,Warning",
                    limit = 5
                }
            }
        });
        var userPreferencePayload = await SendMcpAsync(client, sessionId!, 7, "tools/call", new
        {
            name = "user_preference_upsert",
            arguments = new
            {
                request = new
                {
                    key = "preferred-language",
                    kind = "CommunicationStyle",
                    title = "偏好繁體中文",
                    content = "回覆預設使用繁體中文。",
                    rationale = "長期偏好",
                    tags = new[] { "language" }
                }
            }
        });
        var userPreferenceUpdatePayload = await SendMcpAsync(client, sessionId!, 8, "tools/call", new
        {
            name = "user_preference_upsert",
            arguments = new
            {
                request = new
                {
                    key = "preferred-language",
                    kind = "CommunicationStyle",
                    title = "偏好繁體中文",
                    content = "回覆預設使用繁體中文，技術名詞保留英文。",
                    rationale = "更新偏好",
                    tags = new[] { "language", "style" }
                }
            }
        });
        var contextPayload = await SendMcpAsync(client, sessionId!, 9, "tools/call", new
        {
            name = "build_working_context",
            arguments = new
            {
                request = new
                {
                    query = "請依照我的偏好建立工作上下文",
                    limit = 3,
                    recentLogLimit = 3
                }
            }
        });

        var bootstrap = ExtractToolJson(bootstrapPayload);
        var bootstrapProject = bootstrap.GetProperty("project");
        var bootstrapWithProject = ExtractToolJson(bootstrapWithProjectPayload);
        var bootstrapWithProjectInfo = bootstrapWithProject.GetProperty("project");
        var listedTools = ExtractSseJson(toolsPayload).GetProperty("result").GetProperty("tools");
        var bootstrapTool = listedTools.EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "describe_context_hub");
        var trackerExclusionTool = listedTools.EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "project_work_item_set_governance_exclusion");
        var workItemCreateTool = listedTools.EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "project_work_item_create");
        var workItemUpdateTool = listedTools.EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "project_work_item_update");
        var workItemListTool = listedTools.EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "project_work_items_list");
        var governanceBatchTool = listedTools.EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "governance_batch_execute");
        listedTools.GetArrayLength().Should().Be(94);
        var bootstrapResult = ExtractSseJson(bootstrapPayload).GetProperty("result");

        toolsPayload.Should().Contain("describe_context_hub");
        toolsPayload.Should().Contain("memory_search");
        toolsPayload.Should().Contain("log_search");
        toolsPayload.Should().Contain("user_preference_upsert");
        toolsPayload.Should().Contain("governance_contract_get");
        toolsPayload.Should().Contain("governance_run_get");
        toolsPayload.Should().Contain("governance_runs_list");
        toolsPayload.Should().Contain(GovernanceToolContract.SchemaHash);
        governanceBatchTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("request")
            .GetProperty("properties").EnumerateObject().Select(x => x.Name).Should().Contain([
                "governanceRunId", "projectIds", "snapshotToken", "cursor", "maxMutations", "maxDurationSeconds",
                "allowedActionTypes", "maxRiskLevel", "dryRun", "allowHardDelete", "allowMaturedDelete",
                "semanticAutoResolutionConfidenceThreshold", "toolContractVersion", "schemaHash", "isReReview", "executionMode"
            ]);
        governanceBatchTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("request")
            .GetProperty("properties").GetProperty("allowedActionTypes").GetProperty("items").GetProperty("enum")
            .EnumerateArray().Select(x => x.GetString()).Should().Contain([
                nameof(GovernanceBatchActionType.Quarantine),
                nameof(GovernanceBatchActionType.MaturedDelete),
                nameof(GovernanceBatchActionType.SemanticReevaluate),
                nameof(GovernanceBatchActionType.SkillMetadataProposal)
            ]);
        governanceBatchTool.GetProperty("description").GetString().Should().Contain(GovernanceToolContract.SchemaHash);
        PublishedToolSchemaHash.Compute(governanceBatchTool).Should().Be(GovernanceToolContract.SchemaHash);
        var runGetTool = listedTools.EnumerateArray()
            .Single(tool => tool.GetProperty("name").GetString() == "governance_run_get");
        foreach (var toolName in new[] { "governance_contract_get", "governance_run_get", "governance_runs_list" })
        {
            var annotations = listedTools.EnumerateArray()
                .Single(tool => tool.GetProperty("name").GetString() == toolName)
                .GetProperty("annotations");
            annotations.GetProperty("readOnlyHint").GetBoolean().Should().BeTrue();
            annotations.GetProperty("destructiveHint").GetBoolean().Should().BeFalse();
            annotations.GetProperty("openWorldHint").GetBoolean().Should().BeFalse();
            annotations.GetProperty("idempotentHint").GetBoolean().Should().BeTrue();
        }
        runGetTool.GetProperty("outputSchema").GetProperty("properties").EnumerateObject().Select(x => x.Name).Should().Contain([
            "runExists", "status", "latestBatchReceived", "requestIdentityHash", "latestBatch",
            "auditIds", "finalSnapshotToken", "finalConvergenceStatus", "stoppedReason"
        ]);
        governanceBatchTool.GetProperty("outputSchema").GetProperty("properties").EnumerateObject().Select(x => x.Name).Should().Contain([
            "scannedCount", "attemptedCount", "appliedCount", "noOpCount", "failedCount", "deferredCount",
            "requiresUserDecisionCount", "nextCursor", "hasMore", "items", "auditIds", "stoppedReason", "errorCode", "succeeded"
        ]);
        bootstrapTool.GetProperty("outputSchema").GetProperty("type").GetString().Should().Be("object");
        trackerExclusionTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("request")
            .GetProperty("properties").EnumerateObject().Select(x => x.Name).Should().Contain([
                "workItemId", "projectId", "governanceRunId", "reason", "excluded"
            ]);
        workItemCreateTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("request")
            .GetProperty("properties").EnumerateObject().Select(x => x.Name).Should().Contain("definitionState");
        workItemUpdateTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("request")
            .GetProperty("properties").EnumerateObject().Select(x => x.Name).Should().Contain("definitionState");
        workItemListTool.GetProperty("inputSchema").GetProperty("properties").GetProperty("request")
            .GetProperty("properties").EnumerateObject().Select(x => x.Name).Should().Contain("definitionState").And.NotContain("query");
        workItemCreateTool.GetProperty("outputSchema").GetProperty("properties").EnumerateObject()
            .Select(x => x.Name).Should().Contain("definitionState");
        bootstrapResult.TryGetProperty("structuredContent", out var bootstrapStructuredContent).Should().BeTrue();
        bootstrapStructuredContent.GetProperty("service").GetProperty("name").GetString().Should().Be("ContextHub");
        bootstrap.GetProperty("service").GetProperty("name").GetString().Should().Be("ContextHub");
        bootstrapProject.GetProperty("projectIdProvided").GetBoolean().Should().BeFalse();
        if (bootstrapProject.TryGetProperty("projectId", out var bootstrapProjectId))
        {
            bootstrapProjectId.ValueKind.Should().Be(JsonValueKind.Null);
        }

        bootstrapProject.GetProperty("guidance").GetString().Should().Contain("projectId");
        bootstrap.GetProperty("userPreferences").GetProperty("bootstrapDisclosure").GetString().Should().Be("summary-and-policy");
        bootstrapWithProjectInfo.GetProperty("projectIdProvided").GetBoolean().Should().BeTrue();
        bootstrapWithProjectInfo.GetProperty("projectId").GetString().Should().Be("ContextHub");
        bootstrapWithProjectInfo.GetProperty("recommendedWorkingContextCall").GetString().Should().Contain("projectId=\"ContextHub\"");
        searchPayload.Should().Contain("MCP transport note");
        logPayload.Should().Contain("trace-mcp-log-1");
        logPayload.Should().Contain("trace-mcp-log-2");
        userPreferencePayload.Should().Contain("preferred-language");
        ExtractToolJsonField(userPreferenceUpdatePayload, "content").Should().Contain("技術名詞保留英文");
        contextPayload.Should().Contain("userPreferences");

        using var verificationScope = environment.GetFactory().Services.CreateScope();
        var recordedToolCalls = await verificationScope.ServiceProvider
            .GetRequiredService<MemoryDbContext>()
            .McpToolCallEvents
            .AsNoTracking()
            .Where(x => x.CreatedAt >= toolCallStartedAt && x.ServiceName == "mcp-server")
            .ToListAsync();
        recordedToolCalls.Should().HaveCount(7);
        recordedToolCalls.Should().OnlyContain(x => x.Success);
        recordedToolCalls.Select(x => x.ToolName).Should().Contain([
            "describe_context_hub",
            "memory_search",
            "log_search",
            "user_preference_upsert",
            "build_working_context"
        ]);
        recordedToolCalls.Should().Contain(x =>
            x.ToolName == "describe_context_hub" && x.ProjectId == "ContextHub");

    }

    [DockerRequiredFact]
    public async Task Sdk_Client_Should_List_Tools_And_Call_Search()
    {
        using var httpClient = environment.GetFactory().CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(httpClient.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, httpClient);

        await using var client = await McpClient.CreateAsync(transport);
        var tools = await client.ListToolsAsync();

        tools.Should().NotBeEmpty();
        tools.Select(x => x.ProtocolTool.Name).Should().Contain("describe_context_hub");
        var searchInput = tools.Single(x => x.ProtocolTool.Name == "memory_search").ProtocolTool.InputSchema;
        searchInput.GetProperty("properties").TryGetProperty("canonicalTag", out _).Should().BeTrue();
        if (searchInput.TryGetProperty("required", out var searchRequired))
        {
            searchRequired.EnumerateArray().Select(field => field.GetString()).Should().NotContain("canonicalTag");
        }
        tools.Select(x => x.ProtocolTool.Name).Should().Contain("user_preference_upsert");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Mcp_Response_Should_Disable_Cache_Transform_And_Buffering()
    {
        using var httpClient = environment.GetFactory().CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = "initialize",
                @params = new
                {
                    protocolVersion = "2025-06-18",
                    capabilities = new { },
                    clientInfo = new
                    {
                        name = "mcp-header-test",
                        version = "1.0"
                    }
                }
            })
        };
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await httpClient.SendAsync(request);

        response.EnsureSuccessStatusCode();
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.CacheControl.NoTransform.Should().BeTrue();
        response.Headers.TryGetValues("Cloudflare-CDN-Cache-Control", out var cloudflareCacheControl).Should().BeTrue();
        cloudflareCacheControl.Should().ContainSingle("no-store");
        response.Headers.TryGetValues("CDN-Cache-Control", out var cdnCacheControl).Should().BeTrue();
        cdnCacheControl.Should().ContainSingle("no-store");
        response.Headers.TryGetValues("X-Accel-Buffering", out var buffering).Should().BeTrue();
        buffering.Should().ContainSingle("no");
    }

    [DockerRequiredFact]
    public async Task Sdk_Client_Should_List_Working_Context_Template_And_Read_Legacy_Working_Context_Uri()
    {
        var projectId = $"Vital_AirMeet_BackEnd_{Guid.NewGuid():N}";

        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();

            await memoryService.UpsertAsync(
                new MemoryUpsertRequest(
                    ExternalKey: $"repo:mcp:resource:{projectId}",
                    Scope: MemoryScope.Project,
                    MemoryType: MemoryType.Fact,
                    Title: "Legacy working-context resource fixture",
                    Content: "This fixture validates MCP resources/read compatibility for working-context URIs.",
                    Summary: "working-context resource compatibility",
                    SourceType: "document",
                    SourceRef: "mcp-tests",
                    Tags: ["mcp", "resource"],
                    Importance: 0.8m,
                    Confidence: 0.9m,
                    ProjectId: projectId),
                CancellationToken.None);
        }

        using var httpClient = environment.GetFactory().CreateClient();
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(httpClient.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, httpClient);

        await using var client = await McpClient.CreateAsync(transport);
        var templates = await client.ListResourceTemplatesAsync();
        var payload = await client.ReadResourceAsync(
            $"working-context://{projectId}?query={Uri.EscapeDataString("啟動錯誤 duplicate key")}&limit=3&recentLogLimit=2",
            null,
            CancellationToken.None);

        templates.Select(x => x.UriTemplate).Should().Contain("working-context://{projectId}{?query,limit,recentLogLimit,queryMode,useSummaryLayer,includedProjectIds}");
        payload.Contents.Should().ContainSingle(x => x is TextResourceContents);
        ((TextResourceContents)payload.Contents[0]).Text.Should().Contain(projectId);
        ((TextResourceContents)payload.Contents[0]).Text.Should().Contain("Legacy working-context resource fixture");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Working_Context_Resource_Should_Read_Supported_Uri_Forms_And_Return_Client_Errors()
    {
        var projectId = $"Vital_AirMeet_Document_{Guid.NewGuid():N}";
        var query = "working-context resource compatibility";

        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();

            await memoryService.UpsertAsync(
                new MemoryUpsertRequest(
                    ExternalKey: $"repo:mcp:resource-raw:{projectId}",
                    Scope: MemoryScope.Project,
                    MemoryType: MemoryType.Fact,
                    Title: "Raw working-context resource fixture",
                    Content: "This fixture validates raw MCP resources/read behavior for both working-context URI forms.",
                    Summary: "working-context resource compatibility",
                    SourceType: "document",
                    SourceRef: "mcp-tests",
                    Tags: ["mcp", "resource"],
                    Importance: 0.8m,
                    Confidence: 0.9m,
                    ProjectId: projectId),
                CancellationToken.None);
        }

        var captureHandler = new SessionCaptureHandler(environment.GetFactory().Server.CreateHandler());
        using var client = new HttpClient(captureHandler)
        {
            BaseAddress = environment.GetFactory().Server.BaseAddress
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client);

        await using var mcpClient = await McpClient.CreateAsync(transport);
        _ = await mcpClient.ListResourceTemplatesAsync();

        var sessionId = captureHandler.SessionId;
        sessionId.Should().BeNull("MCP 2026-07-28 uses stateless Streamable HTTP");

        var escapedProjectId = Uri.EscapeDataString(projectId);
        var escapedQuery = Uri.EscapeDataString(query);
        var templatesPayload = await SendMcpAsync(client, sessionId!, 2, "resources/templates/list", new { });
        var authorityPayload = await SendMcpAsync(client, sessionId!, 3, "resources/read", new
        {
            uri = $"working-context://{escapedProjectId}?query={escapedQuery}&limit=3&recentLogLimit=2"
        });
        var pathPayload = await SendMcpAsync(client, sessionId!, 4, "resources/read", new
        {
            uri = $"working-context:///{escapedProjectId}?query={escapedQuery}&limit=3&recentLogLimit=2"
        });
        var missingQueryPayload = await SendMcpAsync(client, sessionId!, 5, "resources/read", new
        {
            uri = $"working-context://{escapedProjectId}?limit=1"
        });
        var missingProjectPayload = await SendMcpAsync(client, sessionId!, 6, "resources/read", new
        {
            uri = "working-context://?query=mcp"
        });

        templatesPayload.Should().Contain("working-context://{projectId}{?query,limit,recentLogLimit,queryMode,useSummaryLayer,includedProjectIds}");
        ExtractResourceText(authorityPayload).Should().Contain(projectId);
        ExtractResourceText(authorityPayload).Should().Contain("Raw working-context resource fixture");
        ExtractResourceText(pathPayload).Should().Contain(projectId);
        ExtractResourceText(pathPayload).Should().Contain("Raw working-context resource fixture");

        var missingQueryError = ExtractError(missingQueryPayload);
        missingQueryError.GetProperty("code").GetInt32().Should().Be(-32602);
        missingQueryError.GetProperty("message").GetString().Should().Contain("requires query");
        missingQueryError.GetProperty("message").GetString().Should().NotBe("An error occurred.");

        var missingProjectError = ExtractError(missingProjectPayload);
        missingProjectError.GetProperty("code").GetInt32().Should().Be(-32602);
        missingProjectError.GetProperty("message").GetString().Should().Contain("requires projectId");
        missingProjectError.GetProperty("message").GetString().Should().NotBe("An error occurred.");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Conversation_Ingest_Tool_Should_Create_And_Promote_Insights()
    {
        var conversationId = $"mcp-conversation-{Guid.NewGuid():N}";

        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            var dbContext = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            dbContext.InstanceSettings.Add(new InstanceSetting
            {
                InstanceId = ProjectContext.DefaultProjectId,
                SettingKey = "behavior",
                ValueJson = JsonSerializer.Serialize(new InstanceBehaviorSettingsResult(
                    true,
                    true,
                    true,
                    20,
                    "Automatic",
                    240,
                    ProjectContext.DefaultProjectId,
                    MemoryQueryMode.CurrentOnly,
                    false,
                    true,
                    new DashboardSnapshotPollingSettingsResult(
                        30,
                        30,
                        10,
                        30,
                        5,
                        5,
                        1),
                    10,
                    5,
                    8,
                    10,
                    30)),
                Revision = 1,
                UpdatedAt = DateTimeOffset.UtcNow,
                UpdatedBy = "mcp-tests"
            });
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }

        var captureHandler = new SessionCaptureHandler(environment.GetFactory().Server.CreateHandler());
        using var client = new HttpClient(captureHandler)
        {
            BaseAddress = environment.GetFactory().Server.BaseAddress
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client);

        await using var mcpClient = await McpClient.CreateAsync(transport);
        var tools = await mcpClient.ListToolsAsync();
        tools.Select(x => x.ProtocolTool.Name).Should().Contain("conversation_ingest");
        tools.Select(x => x.ProtocolTool.Name).Should().Contain(new[]
        {
            "project_hierarchy_set_children",
            "project_hierarchy_get_children",
            "discussion_thread_create",
            "discussion_threads_list",
            "discussion_thread_get",
            "discussion_thread_close",
            "discussion_thread_archive",
            "discussion_thread_restore",
            "discussion_message_create",
            "project_work_item_create",
            "project_work_item_update",
            "project_work_item_set_governance_exclusion",
            "project_work_item_checklist_update",
            "project_work_item_archive",
            "project_work_item_restore",
            "project_work_item_get",
            "memory_revisions_list",
            "memory_revision_get",
            "project_work_items_list",
            "knowledge_review",
            "conversation_insight_set_disposition",
            "governance_finding_set_disposition",
            "governance_finding_reopen"
        });

        var sessionId = captureHandler.SessionId;
        sessionId.Should().BeNull("MCP 2026-07-28 uses stateless Streamable HTTP");

        var ingestPayload = await SendMcpAsync(client, sessionId!, 2, "tools/call", new
        {
            name = "conversation_ingest",
            arguments = new
            {
                request = new
                {
                    conversationId = conversationId,
                    turnId = "turn-1",
                    eventType = "SessionCheckpoint",
                    sourceKind = "HostEvent",
                    sourceSystem = "codex",
                    sourceRef = "mcp-tests",
                    projectName = "ContextHub",
                    userMessageSummary = "使用者偏好回覆預設使用繁體中文。",
                    agentMessageSummary = "系統決定採用 shared summary layer。"
                }
            }
        });

        ExtractToolText(ingestPayload).Should().Contain("automationScheduled");

        using (var scope = environment.GetFactory().Services.CreateScope())
        {
            UseBootstrapActor(scope.ServiceProvider);
            var processor = scope.ServiceProvider.GetRequiredService<IBackgroundJobProcessor>();
            var dbContext = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            await DrainConversationAutomationAsync(processor, dbContext, conversationId, CancellationToken.None);
        }

        var insightPayload = await SendMcpAsync(client, sessionId!, 3, "tools/call", new
        {
            name = "conversation_insights_list",
            arguments = new
            {
                request = new
                {
                    conversationId = conversationId,
                    limit = 20
                }
            }
        });

        insightPayload.Should().Contain("Promoted");
        insightPayload.Should().Contain("PreferenceCandidate");
    }

    [DockerRequiredFact]
    public async Task Raw_Http_Memory_Upsert_Should_Default_SourceType_When_Omitted()
    {
        var externalKey = $"repo:mcp:missing-source-type:{Guid.NewGuid():N}";
        var captureHandler = new SessionCaptureHandler(environment.GetFactory().Server.CreateHandler());
        using var client = new HttpClient(captureHandler)
        {
            BaseAddress = environment.GetFactory().Server.BaseAddress
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(client.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, client);

        await using var mcpClient = await McpClient.CreateAsync(transport);
        _ = await mcpClient.ListToolsAsync();

        var sessionId = captureHandler.SessionId;
        sessionId.Should().BeNull("MCP 2026-07-28 uses stateless Streamable HTTP");

        var upsertPayload = await SendMcpAsync(client, sessionId!, 2, "tools/call", new
        {
            name = "memory_upsert",
            arguments = new
            {
                request = new
                {
                    externalKey,
                    scope = "Project",
                    memoryType = "Fact",
                    title = "Missing sourceType fallback",
                    content = "When sourceType is omitted, memory_upsert should still persist a document memory.",
                    summary = "Fallback test",
                    sourceRef = "mcp-tests",
                    tags = new[] { "mcp", "fallback" },
                    importance = 0.8m,
                    confidence = 0.9m,
                    projectId = ProjectContext.DefaultProjectId
                }
            }
        });

        ExtractToolJsonField(upsertPayload, "sourceType").Should().Be("document");

        using var scope = environment.GetFactory().Services.CreateScope();
        UseBootstrapActor(scope.ServiceProvider);
        var dbContext = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var document = await dbContext.MemoryItems.SingleAsync(x => x.ExternalKey == externalKey, CancellationToken.None);

        document.SourceType.Should().Be("document");
        dbContext.RuntimeLogEntries.Should().NotContain(x =>
            x.Category == "ModelContextProtocol.Server.McpServer" &&
            x.Message.Contains("\"memory_upsert\"", StringComparison.Ordinal));
    }

    private static async Task DrainConversationAutomationAsync(
        IBackgroundJobProcessor processor,
        MemoryDbContext dbContext,
        string conversationId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await processor.ProcessNextAsync(cancellationToken);

            var promoted = await dbContext.ConversationInsights.AnyAsync(
                x => x.ConversationId == conversationId &&
                     x.PromotionStatus == ConversationPromotionStatus.Promoted,
                cancellationToken);

            if (promoted)
            {
                return;
            }
        }
    }

    private static async Task<string> SendMcpAsync(HttpClient client, string? sessionId, int id, string method, object @params)
    {
        var parameters = JsonSerializer.SerializeToNode(@params) as JsonObject ?? new JsonObject();
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            parameters["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject
                {
                    ["name"] = "ContextHub.McpProtocolTests",
                    ["version"] = "1.0"
                },
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject()
            };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = parameters
            })
        };
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
            request.Headers.Add("Mcp-Method", method);
            if (GetModernRoutingName(method, parameters) is { Length: > 0 } name)
            {
                request.Headers.Add("Mcp-Name", name);
            }
        }
        else
        {
            request.Headers.Add("Mcp-Session-Id", sessionId);
            request.Headers.Add("MCP-Protocol-Version", "2025-03-26");
        }
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static string? GetModernRoutingName(string method, JsonObject parameters)
        => method switch
        {
            "resources/read" or "resources/subscribe" or "resources/unsubscribe" =>
                parameters["uri"]?.GetValue<string>(),
            "prompts/get" or "tools/call" => parameters["name"]?.GetValue<string>(),
            _ => null
        };

    private static HttpRequestMessage CreateRawProtocolRequest(string protocolVersion, string json, string? staleSessionId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("MCP-Protocol-Version", protocolVersion);
        if (string.Equals(protocolVersion, "2026-07-28", StringComparison.Ordinal))
        {
            request.Headers.Add("Mcp-Method", "tools/list");
        }
        if (!string.IsNullOrWhiteSpace(staleSessionId))
        {
            request.Headers.Add("Mcp-Session-Id", staleSessionId);
        }

        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        return request;
    }

    private static void UseBootstrapActor(IServiceProvider services)
    {
        var dbContext = services.GetRequiredService<MemoryDbContext>();
        var user = dbContext.TenantUsers
            .Include(x => x.Tenant)
            .Single(x => x.Username == "contract-test-admin");

        services.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            user.TenantId,
            user.Id,
            user.Username,
            user.Role,
            [
                SecurityScopes.MemoryRead,
                SecurityScopes.MemoryWrite,
                SecurityScopes.PreferencesRead,
                SecurityScopes.PreferencesWrite,
                SecurityScopes.TokenManage,
                SecurityScopes.SecurityManage,
                SecurityScopes.DashboardActAs
            ],
            [],
            IsAuthenticated: true);
    }

    private static string ExtractToolText(string payload)
    {
        return ExtractSseJson(payload)
            .GetProperty("result")
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString()
            ?? string.Empty;
    }

    private static string ExtractToolJsonField(string payload, string fieldName)
    {
        var root = ExtractToolJson(payload);
        return root.TryGetProperty(fieldName, out var value)
            ? value.GetString() ?? string.Empty
            : string.Empty;
    }

    private static JsonElement ExtractToolJson(string payload)
    {
        using var document = JsonDocument.Parse(ExtractToolText(payload));
        return document.RootElement.Clone();
    }

    private static string ExtractResourceText(string payload)
    {
        return ExtractSseJson(payload)
            .GetProperty("result")
            .GetProperty("contents")[0]
            .GetProperty("text")
            .GetString()
            ?? string.Empty;
    }

    private static JsonElement ExtractError(string payload)
        => ExtractSseJson(payload).GetProperty("error");

    internal static JsonElement ExtractSseJson(string payload)
    {
        if (payload.TrimStart().StartsWith('{'))
        {
            using var jsonDocument = JsonDocument.Parse(payload);
            return jsonDocument.RootElement.Clone();
        }

        var dataLine = payload
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.StartsWith("data: ", StringComparison.Ordinal))
            ?? throw new InvalidOperationException("Expected SSE data line.");

        using var document = JsonDocument.Parse(dataLine["data: ".Length..]);
        return document.RootElement.Clone();
    }

    private sealed class SessionCaptureHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
    {
        public string? SessionId { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (string.IsNullOrWhiteSpace(SessionId) &&
                (response.Headers.TryGetValues("Mcp-Session-Id", out var values) ||
                 response.Headers.TryGetValues("mcp-session-id", out values)))
            {
                SessionId = values.SingleOrDefault();
            }

            return response;
        }
    }
}
