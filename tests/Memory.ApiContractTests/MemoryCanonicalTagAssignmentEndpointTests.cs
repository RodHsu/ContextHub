using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.ApiContractTests;

public sealed class MemoryCanonicalTagAssignmentEndpointTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Project_and_knowledge_queries_use_the_current_owned_row_and_kind()
    {
        var seed = await SeedAsync();
        using var writer = Client(seed.WriterToken);
        using var reader = Client(seed.ReaderToken);
        var projectPath = ProjectPath(seed.Project.ToUpperInvariant());
        var knowledgePath = KnowledgePath(seed.Knowledge.Id);
        using var candidateResponse = await writer.GetAsync(projectPath + "/candidates?limit=1");
        var first = await ReadPageAsync<Candidate>(candidateResponse);
        first.TargetId.Should().Be(seed.Information.Id);
        ProjectContext.Matches(first.ProjectId, seed.Project).Should().BeTrue();
        first.TargetVersion.Should().Be(seed.Information.Version);
        first.Offset.Should().Be(0);
        first.HasMore.Should().BeTrue();
        first.Items.Should().Equal(new Candidate(seed.Alpha.Id, seed.Alpha.CanonicalName, seed.Alpha.Revision));

        using var secondResponse = await writer.GetAsync(projectPath + "/candidates?limit=1&offset=1&search=bet");
        var second = await ReadPageAsync<Candidate>(secondResponse);
        second.Offset.Should().Be(1);
        second.HasMore.Should().BeFalse();
        second.Items.Should().BeEmpty();
        using var prefixResponse = await writer.GetAsync(projectPath + "/candidates?limit=1&search=bet");
        (await ReadPageAsync<Candidate>(prefixResponse)).Items.Should()
            .Equal(new Candidate(seed.Beta.Id, seed.Beta.CanonicalName, seed.Beta.Revision));

        using var projectBindingsResponse = await reader.GetAsync(projectPath);
        var projectBindings = await ReadPageAsync<Binding>(projectBindingsResponse);
        projectBindings.TargetId.Should().Be(seed.Information.Id);
        projectBindings.TargetVersion.Should().Be(seed.Information.Version);
        projectBindings.Items.Should().Equal(new Binding(seed.ExistingBindingId, seed.Bound.Id,
            seed.Bound.CanonicalName, seed.Bound.Revision));
        using var knowledgeBindingsResponse = await reader.GetAsync(ForProject(knowledgePath, seed.Project));
        var knowledgeBindings = await ReadPageAsync<Binding>(knowledgeBindingsResponse);
        knowledgeBindings.TargetId.Should().Be(seed.Knowledge.Id);
        knowledgeBindings.TargetVersion.Should().Be(seed.Knowledge.Version);
        knowledgeBindings.Items.Should().BeEmpty();
        using var knowledgeCandidatesResponse = await writer.GetAsync(ForProject(knowledgePath + "/candidates", seed.Project));
        (await ReadPageAsync<Candidate>(knowledgeCandidatesResponse)).Items.Select(tag => tag.DefinitionId)
            .Should().Equal(seed.Alpha.Id, seed.Beta.Id, seed.Bound.Id);

        using var unauthorizedCandidates = await reader.GetAsync(projectPath + "/candidates");
        unauthorizedCandidates.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var unauthorizedWrite = await reader.PostAsJsonAsync(knowledgePath, Command(seed.Knowledge, seed.Alpha));
        unauthorizedWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        await AssertHiddenAsync(await writer.GetAsync(ProjectPath(seed.InferredProject)));
        await AssertHiddenAsync(await writer.GetAsync(ProjectPath(seed.ForeignProject) + "/candidates"));
        await AssertHiddenAsync(await writer.GetAsync(ForProject(KnowledgePath(seed.ForeignMemoryId), seed.Project)));
        await AssertHiddenAsync(await writer.GetAsync(ForProject(KnowledgePath(seed.Information.Id), seed.Project)));
        await AssertHiddenAsync(await writer.GetAsync(ForProject(KnowledgePath(seed.Knowledge.Id), seed.Destination)));
        foreach (var id in seed.IneligibleMemoryIds)
        {
            await AssertHiddenAsync(await writer.GetAsync(ForProject(KnowledgePath(id) + "/candidates", seed.Project)));
        }
        await AssertHiddenAsync(await writer.PostAsJsonAsync(knowledgePath,
            Command(seed.Knowledge, seed.Alpha) with { DefinitionId = seed.ForeignDefinitionId }));
    }

    [DockerRequiredFact]
    public async Task Parallel_knowledge_assignment_persists_one_binding_and_replays_across_host_restart()
    {
        var seed = await SeedAsync();
        var command = Command(seed.Knowledge, seed.Alpha);
        var path = KnowledgePath(command.TargetId);
        Receipt firstReceipt;
        using (var first = Client(seed.WriterToken))
        using (var second = Client(seed.WriterToken))
        using (var scope = environment.GetFactory().Services.CreateScope())
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
        {
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            Task<Receipt> firstRequest;
            Task<Receipt> secondRequest;
            await using (var transaction = await db.Database.BeginTransactionAsync(deadline.Token))
            {
                await db.AcquireTransactionLockAsync(
                    $"canonical-tag-mutation:{seed.TenantId:N}:{ProjectContext.IdentityKey(seed.Project)}", deadline.Token);
                var blockerPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
                firstRequest = AssignAsync(first, path, command, deadline.Token);
                secondRequest = AssignAsync(second, path, command with { ProjectId = seed.Project.ToUpperInvariant() }, deadline.Token);
                await WaitForBlockedRequestsAsync(blockerPid, deadline.Token);
                await transaction.CommitAsync(deadline.Token);
            }

            var receipts = await Task.WhenAll(firstRequest, secondRequest);
            firstReceipt = receipts.Single(receipt => !receipt.Replayed);
            receipts.Single(receipt => receipt.Replayed).Should().Be(firstReceipt with { Replayed = true });
        }

        firstReceipt.ReceiptId.Should().NotBeEmpty();
        firstReceipt.BindingId.Should().NotBeEmpty();
        firstReceipt.TargetId.Should().Be(seed.Knowledge.Id);
        firstReceipt.TargetVersion.Should().Be(seed.Knowledge.Version);
        ProjectContext.Matches(firstReceipt.ProjectId, seed.Project).Should().BeTrue();
        firstReceipt.DefinitionId.Should().Be(seed.Alpha.Id);
        firstReceipt.RequestId.Should().Be(command.RequestId);
        firstReceipt.PreviousDefinitionRevision.Should().Be(seed.Alpha.Revision);
        firstReceipt.DefinitionRevision.Should().Be(seed.Alpha.Revision + 1);
        firstReceipt.AssignedAt.Should().BeAfter(seed.Knowledge.CreatedAt.AddMinutes(-1));

        await environment.RestartApplicationAsync();
        using var restarted = Client(seed.WriterToken);
        (await AssignAsync(restarted, path, command)).Should().Be(firstReceipt with { Replayed = true });
        await AssertConflictAsync(restarted, path, command with { DefinitionId = seed.Beta.Id }, "RequestIdentityMismatch");
        await AssertConflictAsync(restarted, path, command with { ExpectedTargetVersion = command.ExpectedTargetVersion + 1 },
            "RequestIdentityMismatch");
        await AssertConflictAsync(restarted, ProjectPath(seed.Project), Command(seed.Information, seed.Alpha) with
        {
            RequestId = command.RequestId,
            ExpectedDefinitionRevision = firstReceipt.DefinitionRevision
        }, "RequestIdentityMismatch");
        await AssertConflictAsync(restarted, path, command with
        {
            RequestId = Guid.NewGuid().ToString("N"),
            ExpectedDefinitionRevision = firstReceipt.DefinitionRevision
        }, "AlreadyAssigned");
        using var boundResponse = await restarted.GetAsync(ForProject(path, seed.Project));
        (await ReadPageAsync<Binding>(boundResponse)).Items.Should().Equal(
            new Binding(firstReceipt.BindingId, seed.Alpha.Id, seed.Alpha.CanonicalName, firstReceipt.DefinitionRevision));

        using var verification = environment.GetFactory().Services.CreateScope();
        var final = verification.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var resourceId = seed.Knowledge.Id.ToString("D");
        var binding = await final.CanonicalTagBindings.AsNoTracking().SingleAsync(row =>
            row.ResourceType == "Memory" && row.ResourceId == resourceId);
        binding.Id.Should().Be(firstReceipt.BindingId);
        binding.DefinitionId.Should().Be(seed.Alpha.Id);
        (await ReadReceiptIdsAsync(final, seed.Knowledge.Id)).Should().Equal(firstReceipt.ReceiptId);
        (await ReadReceiptIdsAsync(final, seed.Information.Id)).Should().BeEmpty();
        Func<Task> updateReceipt = () => final.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE memory_canonical_tag_assignment_audits SET assigned_at = assigned_at WHERE id = {firstReceipt.ReceiptId}");
        Func<Task> deleteReceipt = () => final.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM memory_canonical_tag_assignment_audits WHERE id = {firstReceipt.ReceiptId}");
        await updateReceipt.Should().ThrowAsync<PostgresException>();
        await deleteReceipt.Should().ThrowAsync<PostgresException>();
        (await final.CanonicalTagDefinitions.AsNoTracking().SingleAsync(row => row.Id == seed.Alpha.Id))
            .Revision.Should().Be(seed.Alpha.Revision + 1);
        await AssertUntouchedAsync(final, seed.Knowledge);
        await AssertUntouchedAsync(final, seed.Information);
    }

    [DockerRequiredFact]
    public async Task Project_archive_and_recreation_never_retarget_old_bindings_or_receipts()
    {
        var seed = await SeedAsync();
        using var writer = Client(seed.WriterToken);
        var path = ProjectPath(seed.Project);
        var command = Command(seed.Information, seed.Alpha);
        var firstReceipt = await AssignAsync(writer, path, command);
        firstReceipt.TargetId.Should().Be(seed.Information.Id);
        using var boundResponse = await writer.GetAsync(path);
        var bound = await ReadPageAsync<Binding>(boundResponse);
        bound.Items.Should().Contain(new Binding(firstReceipt.BindingId, seed.Alpha.Id,
            seed.Alpha.CanonicalName, firstReceipt.DefinitionRevision));
        var resourcePath = path[..^"/canonical-tags".Length];
        using (var detailsResponse = await writer.GetAsync(resourcePath))
        {
            detailsResponse.EnsureSuccessStatusCode();
            var details = await detailsResponse.Content.ReadFromJsonAsync<ProjectInformationResult>();
            details!.DisplayName.Should().Be(seed.Information.Title);
            details.IsHidden.Should().BeTrue();
        }
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await AssertUntouchedAsync(db, seed.Information);

        using (var archived = await writer.PostAsJsonAsync(resourcePath + "/lifecycle",
            new ProjectLifecycleUpdateRequest(seed.Project, ProjectLifecycleAction.Archive)))
        {
            archived.EnsureSuccessStatusCode();
            (await archived.Content.ReadFromJsonAsync<ProjectInformationResult>())!.IsArchived.Should().BeTrue();
        }
        await AssertHiddenAsync(await writer.GetAsync(path));
        await AssertHiddenAsync(await writer.PostAsJsonAsync(path, command));

        // Replace only the synthetic archived ProjectInfo row, leaving old bindings and receipts in PostgreSQL.
        (await db.MemoryItems.Where(item => item.Id == seed.Information.Id).ExecuteDeleteAsync()).Should().Be(1);
        using (var created = await writer.PutAsJsonAsync(resourcePath, new { projectId = seed.Project, description = "New fixture row" }))
        {
            created.EnsureSuccessStatusCode();
            var row = await created.Content.ReadFromJsonAsync<ProjectInformationResult>();
            row!.MemoryId.Should().NotBe(seed.Information.Id);
            row.MemoryId.Should().NotBeEmpty();
        }
        using var recreatedResponse = await writer.GetAsync(path);
        var recreated = await ReadPageAsync<Binding>(recreatedResponse);
        recreated.TargetId.Should().NotBe(seed.Information.Id);
        recreated.Items.Should().BeEmpty();
        await AssertHiddenAsync(await writer.PostAsJsonAsync(path, command));
        (await db.CanonicalTagBindings.CountAsync(tag => tag.Id == firstReceipt.BindingId)).Should().Be(1);
        (await ReadReceiptIdsAsync(db, seed.Information.Id)).Should().Equal(firstReceipt.ReceiptId);
        (await ReadReceiptIdsAsync(db, recreated.TargetId)).Should().BeEmpty();
    }

    [DockerRequiredFact]
    public async Task Stale_observations_and_a_knowledge_move_do_not_create_or_transfer_a_binding()
    {
        var seed = await SeedAsync();
        using var writer = Client(seed.WriterToken);
        var path = KnowledgePath(seed.Knowledge.Id);
        var command = Command(seed.Knowledge, seed.Alpha);
        using var scope = environment.GetFactory().Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        await db.MemoryItems.Where(row => row.Id == seed.Knowledge.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Version, row => row.Version + 1));
        await AssertConflictAsync(writer, path, command, "TargetObservationChanged");
        command = command with { ExpectedTargetVersion = command.ExpectedTargetVersion + 1 };
        await db.CanonicalTagDefinitions.Where(row => row.Id == seed.Alpha.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Revision, row => row.Revision + 1));
        await AssertConflictAsync(writer, path, command, "StaleDefinitionRevision", seed.Alpha.Revision + 1);
        var knowledgeId = seed.Knowledge.Id.ToString("D");
        (await db.CanonicalTagBindings.CountAsync(tag => tag.ResourceType == "Memory" && tag.ResourceId == knowledgeId))
            .Should().Be(0);
        (await ReadReceiptIdsAsync(db, seed.Knowledge.Id)).Should().BeEmpty();

        command = command with { ExpectedDefinitionRevision = command.ExpectedDefinitionRevision + 1 };
        var assigned = await AssignAsync(writer, path, command);
        using var moved = await writer.PostAsJsonAsync($"/api/memories/{knowledgeId}/move",
            new { targetProjectId = seed.Destination, sourceProjectId = seed.Project });
        moved.EnsureSuccessStatusCode();
        var document = await moved.Content.ReadFromJsonAsync<MemoryDocument>();
        document!.Tags.Should().Equal(seed.Knowledge.Tags);
        document.Title.Should().Be(seed.Knowledge.Title);
        document.Content.Should().Be(seed.Knowledge.Content);
        document.ProjectId.Should().Be(seed.Destination);
        await AssertHiddenAsync(await writer.GetAsync(ForProject(path, seed.Project)));
        await AssertHiddenAsync(await writer.PostAsJsonAsync(path, command));
        using var destinationResponse = await writer.GetAsync(ForProject(path, seed.Destination));
        var destination = await ReadPageAsync<Binding>(destinationResponse);
        destination.TargetId.Should().Be(seed.Knowledge.Id);
        destination.Items.Should().BeEmpty();
        var existing = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.Id == assigned.BindingId);
        existing.ProjectId.Should().Be(seed.Project);
        (await ReadReceiptIdsAsync(db, seed.Knowledge.Id)).Should().Equal(assigned.ReceiptId);
    }

    private async Task<Seed> SeedAsync()
    {
        using var scope = environment.GetFactory().Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MemoryDbContext>();
        var owner = await db.TenantUsers.SingleAsync(row => row.Username == "contract-test-admin");
        var suffix = Guid.NewGuid().ToString("N");
        var project = "Canonical-Memory-" + suffix;
        var destination = project + "-destination";
        var inferred = project + "-inferred";
        var foreignProject = project + "-foreign";
        var now = DateTimeOffset.UtcNow;
        var other = new TenantUser
        {
            TenantId = owner.TenantId,
            Username = "canonical-other-" + suffix,
            DisplayName = "Other synthetic owner",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.TenantUsers.Add(other);
        await db.SaveChangesAsync();

        var information = Item(project, DurableMemoryGovernancePolicy.ProjectInformationExternalKey, owner.Id, MemoryType.Artifact);
        information.SourceType = "project-information";
        information.SourceRef = project;
        information.Tags = ["project-information", "project-hidden", "legacy-info"];
        information.MetadataJson = """{"isHidden":true}""";
        var knowledge = Item(project);
        var foreign = Item(project, ownedBy: other.Id);
        var archived = Item(project);
        archived.Status = MemoryStatus.Archived;
        var readonlyMemory = Item(project);
        readonlyMemory.IsReadOnly = true;
        var preference = Item(project, type: MemoryType.Preference);
        var pendingAuthority = Item(project);
        pendingAuthority.AuthorityState = MemoryAuthorityState.Pending;
        db.MemoryItems.AddRange(information, knowledge, foreign, archived, readonlyMemory, preference, pendingAuthority,
            Item(inferred), Item(foreignProject, DurableMemoryGovernancePolicy.ProjectInformationExternalKey, other.Id, MemoryType.Artifact));
        var alpha = Tag("Alpha");
        var beta = Tag("Beta");
        var bound = Tag("Bound");
        var outside = Tag("Outside", inProject: destination);
        var otherTag = Tag("Foreign", other.Id);
        var inactive = Tag("Hidden candidate");
        inactive.Status = CanonicalTagStatus.Deprecated;
        db.CanonicalTagDefinitions.AddRange(alpha, beta, bound, outside, otherTag, inactive);
        await db.SaveChangesAsync();

        var existing = new CanonicalTagBinding
        {
            TenantId = owner.TenantId,
            OwnerUserId = owner.Id,
            ProjectId = project,
            DefinitionId = bound.Id,
            ResourceType = "Project",
            ResourceId = information.Id.ToString("D"),
            Status = "Active",
            CreatedAt = now
        };
        db.CanonicalTagBindings.Add(existing);
        await db.SaveChangesAsync();

        var security = services.GetRequiredService<ITenantSecurityService>();
        var allowed = new[] { project, destination, inferred, foreignProject };
        var writer = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic memory tag writer",
            Scopes: [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], AllowedProjectIds: allowed), default);
        var reader = await security.CreateTokenAsync(new(owner.TenantId, owner.Id, "Synthetic memory tag reader",
            Scopes: [SecurityScopes.MemoryRead], AllowedProjectIds: allowed), default);
        return new Seed(owner.TenantId, project, destination, inferred, foreignProject, information, knowledge,
            foreign.Id, [archived.Id, readonlyMemory.Id, preference.Id, pendingAuthority.Id], alpha, beta, bound, otherTag.Id, existing.Id,
            writer.PlainToken, reader.PlainToken);

        MemoryItem Item(string inProject, string? key = null, Guid? ownedBy = null, MemoryType type = MemoryType.Fact) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = ownedBy ?? owner.Id,
            ProjectId = inProject,
            ExternalKey = key ?? $"tag-fixture:{Guid.NewGuid():N}",
            Scope = MemoryScope.Project,
            MemoryType = type,
            Title = "Synthetic display title",
            Content = "Synthetic retained body",
            Summary = "Synthetic summary",
            SourceType = "fixture",
            SourceRef = "memory-canonical-tag-tests",
            Tags = ["legacy-one", "legacy-two"],
            Version = 3,
            CreatedAt = now,
            UpdatedAt = now
        };

        CanonicalTagDefinition Tag(string name, Guid? ownedBy = null, string? inProject = null) => new()
        {
            TenantId = owner.TenantId,
            OwnerUserId = ownedBy ?? owner.Id,
            ProjectId = inProject ?? project,
            CanonicalName = name,
            NormalizedName = CanonicalTagResolver.NormalizeTag(name),
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    private async Task WaitForBlockedRequestsAsync(int blockerPid, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(environment.PostgresConnectionString);
        await connection.OpenAsync(ct);
        await using var query = new NpgsqlCommand("""
            SELECT count(DISTINCT pid) FROM pg_locks
            WHERE locktype = 'advisory' AND NOT granted AND @blocker = ANY(pg_blocking_pids(pid))
            """, connection);
        query.Parameters.AddWithValue("blocker", blockerPid);
        while ((long)(await query.ExecuteScalarAsync(ct))! < 2)
            await Task.Delay(20, ct);
    }

    private HttpClient Client(string token)
    {
        var client = environment.GetFactory().CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task AssertUntouchedAsync(MemoryDbContext db, MemoryItem before)
    {
        var current = await db.MemoryItems.AsNoTracking().SingleAsync(row => row.Id == before.Id);
        current.Title.Should().Be(before.Title);
        current.Content.Should().Be(before.Content);
        current.Tags.Should().Equal(before.Tags);
        current.Version.Should().Be(before.Version);
    }

    private static Task<Guid[]> ReadReceiptIdsAsync(MemoryDbContext db, Guid targetId)
        => db.Database.SqlQuery<Guid>(
            $"SELECT id AS \"Value\" FROM memory_canonical_tag_assignment_audits WHERE target_id = {targetId}").ToArrayAsync();

    private static async Task<Page<T>> ReadPageAsync<T>(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<Page<T>>())!;
    }

    private static async Task<Receipt> AssignAsync(HttpClient client, string path, Assignment command, CancellationToken ct = default)
    {
        using var response = await client.PostAsJsonAsync(path, command, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<Receipt>(ct))!;
    }

    private static async Task AssertConflictAsync(HttpClient client, string path, Assignment command, string code, long? revision = null)
    {
        using var response = await client.PostAsJsonAsync(path, command);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be(code);
        if (revision.HasValue)
            body.GetProperty("definitionRevision").GetInt64().Should().Be(revision.Value);
    }

    private static async Task AssertHiddenAsync(HttpResponseMessage response)
    {
        using (response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            (await response.Content.ReadAsStringAsync()).Should().BeEmpty();
        }
    }

    private static Assignment Command(MemoryItem row, CanonicalTagDefinition definition)
        => new(row.Id, row.ProjectId, row.Version, definition.Id, definition.Revision, Guid.NewGuid().ToString("N"));

    private static string ProjectPath(string project) => $"/api/projects/information/{Uri.EscapeDataString(project)}/canonical-tags";
    private static string KnowledgePath(Guid id) => $"/api/memories/{id:D}/canonical-tags";
    private static string ForProject(string path, string project) => $"{path}?projectId={Uri.EscapeDataString(project)}";

    private sealed record Candidate(Guid DefinitionId, string Name, long DefinitionRevision);
    private sealed record Binding(Guid BindingId, Guid DefinitionId, string Name, long DefinitionRevision);
    private sealed record Page<T>(Guid TargetId, string ProjectId, int TargetVersion, int Offset, bool HasMore, IReadOnlyList<T> Items);
    private sealed record Assignment(Guid TargetId, string ProjectId, int ExpectedTargetVersion, Guid DefinitionId,
        long ExpectedDefinitionRevision, string RequestId);
    private sealed record Receipt(Guid ReceiptId, Guid TargetId, string ProjectId, int TargetVersion, Guid DefinitionId, Guid BindingId,
        string RequestId, long PreviousDefinitionRevision, long DefinitionRevision, DateTimeOffset AssignedAt, bool Replayed);
    private sealed record Seed(Guid TenantId, string Project, string Destination, string InferredProject, string ForeignProject,
        MemoryItem Information, MemoryItem Knowledge, Guid ForeignMemoryId, IReadOnlyList<Guid> IneligibleMemoryIds,
        CanonicalTagDefinition Alpha, CanonicalTagDefinition Beta, CanonicalTagDefinition Bound, Guid ForeignDefinitionId,
        Guid ExistingBindingId, string WriterToken, string ReaderToken);
}
