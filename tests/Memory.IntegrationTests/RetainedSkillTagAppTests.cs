using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Memory.IntegrationTests;

public sealed class RetainedSkillTagAppFactAttribute : FactAttribute
{
    public RetainedSkillTagAppFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RetainedSkillTagAppTests.ReceiptVariable) is null)
            Skip = "The exact local pre-065 app bundle and fixture receipt are required.";
        else if (!DockerTestGate.Current.IsAvailable)
            Skip = DockerTestGate.Current.Reason;
    }
}

public sealed class RetainedSkillTagBindingAppFactAttribute : FactAttribute
{
    public RetainedSkillTagBindingAppFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RetainedSkillTagAppTests.BindingReceiptVariable) is null)
            Skip = "The exact pre-067 app bundle and fixture receipt are required.";
        else if (!DockerTestGate.Current.IsAvailable)
            Skip = DockerTestGate.Current.Reason;
    }
}

public sealed class RetainedCanonicalTagMergeAppFactAttribute : FactAttribute
{
    public RetainedCanonicalTagMergeAppFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RetainedSkillTagAppTests.MergeReceiptVariable) is null)
            Skip = "The exact pre-068 app bundle and fixture receipt are required.";
        else if (!DockerTestGate.Current.IsAvailable)
            Skip = DockerTestGate.Current.Reason;
    }
}

public sealed class RetainedSkillTagAppTests
{
    public const string ReceiptVariable = "CONTEXTHUB_SKILL_TAG_RETAINED_RECEIPT";
    public const string BindingReceiptVariable = "CONTEXTHUB_SKILL_TAG_BINDING_RETAINED_RECEIPT";
    public const string MergeReceiptVariable = "CONTEXTHUB_CANONICAL_TAG_MERGE_RETAINED_RECEIPT";
    private const string ReceiptHashVariable = "CONTEXTHUB_SKILL_TAG_RETAINED_RECEIPT_SHA256";
    private const string BindingReceiptHashVariable = "CONTEXTHUB_SKILL_TAG_BINDING_RETAINED_RECEIPT_SHA256";
    private const string MergeReceiptHashVariable = "CONTEXTHUB_CANONICAL_TAG_MERGE_RETAINED_RECEIPT_SHA256";
    private const string DotnetVariable = "CONTEXTHUB_SKILL_TAG_RETAINED_DOTNET";
    private const string RetainedSource = "b0517c19943b95f0c36688862915b2430d1a1956";
    private const string RetainedTree = "40742eb72ae2502617b0794d57287a8d6b78cc25";
    private const string EntryAssembly = "Memory.McpServer.dll";

    [RetainedSkillTagAppFact]
    public async Task Retained_pre065_reads_committed_binding_and_roll_forward_replays_original_audit()
    {
        using var retained = await RetainedBundle.OpenAsync();
        var environment = new ContainerTestEnvironment();
        try
        {
            await environment.InitializeAsync();
            var factory = environment.GetFactory();
            var seed = await SeedAsync(factory);
            var connectionString = environment.PostgresConnectionString!;
            var ledger = await LoadLedgerAsync(connectionString);
            ledger.Should().HaveCount(68).And.Contain(row => row.Name == "064_memory_edit_receipts.sql")
                .And.Contain(row => row.Name == "065_skill_canonical_tag_assignment_receipts.sql");
            var request = new SkillCanonicalTagAssignmentRequest(seed.SkillId, seed.ProjectId, seed.TagId,
                1, Guid.NewGuid().ToString("N"));
            var route = $"/api/skills/{seed.SkillId:D}/canonical-tags";
            var committed = await AssignAsync(factory, seed, route, request);
            committed.Replayed.Should().BeFalse();
            committed.DefinitionRevision.Should().Be(2);
            committed.PreviousDefinitionRevision.Should().Be(1);
            var snapshot = await ReadStateAsync(connectionString, seed);
            snapshot.SkillsMetadataVersion.Should().Be(1);
            snapshot.DefinitionRevision.Should().Be(committed.DefinitionRevision);
            snapshot.Provenance.Should().Be($"skill-tag-assignment:{committed.ReceiptId:D}");
            snapshot.BindingId.Should().Be(committed.BindingId);
            snapshot.Audit.Should().Be(committed);

            var start = CreateRetainedStart(retained.Directory, factory.Services.GetRequiredService<IConfiguration>(), out var address);
            await factory.DisposeAsync();
            await VerifyRetainedReadsAsync(start, address, seed, route, committed);
            (await LoadLedgerAsync(connectionString)).Should().Equal(ledger);
            (await ReadStateAsync(connectionString, seed)).Should().Be(snapshot);

            await environment.RestartApplicationAsync();
            var replay = await AssignAsync(environment.GetFactory(), seed, route,
                request with { ProjectId = seed.ProjectId.ToUpperInvariant() });
            replay.Should().Be(committed with { Replayed = true });
            (await ReadStateAsync(connectionString, seed)).Should().Be(snapshot);
            (await LoadLedgerAsync(connectionString)).Should().Equal(ledger);
        }
        finally
        {
            await environment.DisposeAsync();
        }
    }

    [RetainedSkillTagBindingAppFact]
    public async Task Retained_pre067_preserves_manual_removal_and_original_assignment_on_roll_forward()
    {
        using var retained = await RetainedBundle.OpenAsync(BindingReceiptVariable, BindingReceiptHashVariable,
            "fefc65640aa4375c5633a3efa167a2c55086f30a", "0af42c1985738276764e4d915df77fd0d480efd3", 808);
        var environment = new ContainerTestEnvironment();
        try
        {
            await environment.InitializeAsync();
            var factory = environment.GetFactory();
            var seed = await SeedAsync(factory);
            var connection = environment.PostgresConnectionString!;
            var ledger = await LoadLedgerAsync(connection);
            ledger.Should().HaveCount(70).And.Contain(row => row.Name == "067_skill_canonical_tag_binding_receipts.sql");
            var route = $"/api/skills/{seed.SkillId:D}/canonical-tags";
            var assign = new SkillCanonicalTagAssignmentRequest(seed.SkillId, seed.ProjectId, seed.TagId, 1, Guid.NewGuid().ToString("N"));
            var original = await AssignAsync(factory, seed, route, assign);
            var remove = new SkillCanonicalTagBindingRequest(seed.SkillId, seed.ProjectId, seed.TagId, original.BindingId,
                original.DefinitionRevision, Guid.NewGuid().ToString("N"), SkillCanonicalTagBindingOperation.Remove);
            SkillCanonicalTagBindingOperationResult removed;
            using (var client = factory.CreateClient())
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.AssignToken);
                removed = await ApplyBindingAsync(client, route, remove);
            }
            var removedState = await ReadStateAsync(connection, seed, "Removed");
            removedState.Audit.Should().Be(original);
            removedState.DefinitionRevision.Should().Be(removed.DefinitionRevision);

            var start = CreateRetainedStart(retained.Directory, factory.Services.GetRequiredService<IConfiguration>(), out var address);
            await factory.DisposeAsync();
            await WithRetainedClientAsync(start, address, async client =>
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ReadToken);
                var active = await client.GetFromJsonAsync<SkillCanonicalTagBindingsResult>(
                    route + "?projectId=" + Uri.EscapeDataString(seed.ProjectId));
                active!.Items.Should().BeEmpty();
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.AssignToken);
                using var response = await client.PostAsJsonAsync(route, assign);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                (await response.Content.ReadFromJsonAsync<SkillCanonicalTagAssignmentReceipt>()).Should().Be(original with { Replayed = true });
                using var unavailable = await client.GetAsync(route + "/restorable?projectId=" + Uri.EscapeDataString(seed.ProjectId));
                unavailable.StatusCode.Should().Be(HttpStatusCode.NotFound);
            });
            (await LoadLedgerAsync(connection)).Should().Equal(ledger);
            (await ReadStateAsync(connection, seed, "Removed")).Should().Be(removedState);

            await environment.RestartApplicationAsync();
            using var restarted = environment.GetFactory().CreateClient();
            restarted.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.AssignToken);
            (await ApplyBindingAsync(restarted, route, remove)).Should().Be(removed with { Replayed = true });
            var restore = remove with
            {
                ExpectedDefinitionRevision = removed.DefinitionRevision,
                ExpectedRemovalReceiptId = removed.ReceiptId,
                Operation = SkillCanonicalTagBindingOperation.Restore,
                RequestId = Guid.NewGuid().ToString("N")
            };
            var restored = await ApplyBindingAsync(restarted, route, restore);
            restored.BindingId.Should().Be(original.BindingId);
            restored.RestoresRemovalReceiptId.Should().Be(removed.ReceiptId);
            var state = await ReadStateAsync(connection, seed);
            state.Should().Be(removedState with { DefinitionRevision = restored.DefinitionRevision });
            (await LoadLedgerAsync(connection)).Should().Equal(ledger);
        }
        finally
        {
            await environment.DisposeAsync();
        }
    }

    private static async Task<SkillCanonicalTagBindingOperationResult> ApplyBindingAsync(
        HttpClient client, string route, SkillCanonicalTagBindingRequest request)
    {
        using var response = await client.PostAsJsonAsync(route + "/binding-operations", request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<SkillCanonicalTagBindingOperationResult>())!;
    }

    [RetainedCanonicalTagMergeAppFact]
    public async Task Retained_pre068_reads_committed_redirect_and_roll_forward_replays_the_exact_merge_receipt()
    {
        using var retained = await RetainedBundle.OpenAsync(MergeReceiptVariable, MergeReceiptHashVariable,
            "5f985a1cb5a6f9bef094b43894040a5228e7cbdc", "437a794924a2fb451d371e16e0dd99716fecc423", 817);
        var environment = new ContainerTestEnvironment();
        try
        {
            await environment.InitializeAsync();
            var factory = environment.GetFactory();
            var seed = await SeedAsync(factory);
            var connection = environment.PostgresConnectionString!;
            var ledger = await LoadLedgerAsync(connection);
            ledger.Should().HaveCount(71).And.Contain(row => row.Name == "068_canonical_tag_merge_receipts.sql");
            var assignmentRoute = $"/api/skills/{seed.SkillId:D}/canonical-tags";
            var assign = new SkillCanonicalTagAssignmentRequest(seed.SkillId, seed.ProjectId, seed.TagId, 1, Guid.NewGuid().ToString("N"));
            var original = await AssignAsync(factory, seed, assignmentRoute, assign);
            var target = new CanonicalTagDefinition
            {
                TenantId = seed.TenantId,
                OwnerUserId = seed.OwnerId,
                ProjectId = seed.ProjectId,
                CanonicalName = "Synthetic merge target",
                NormalizedName = "synthetic-merge-target",
                Revision = 1
            };
            using (var setup = factory.Services.CreateScope())
            {
                var db = setup.ServiceProvider.GetRequiredService<MemoryDbContext>();
                db.CanonicalTagDefinitions.Add(target);
                await db.SaveChangesAsync();
            }

            var root = $"/api/canonical-tags/{Uri.EscapeDataString(seed.ProjectId)}";
            var mergeRoute = root + "/merge/confirm";
            ConfirmCanonicalTagMergeRequest request;
            CanonicalTagMergeConfirmationResult receipt;
            using (var client = factory.CreateClient())
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
                var preview = (await client.GetFromJsonAsync<CanonicalTagMergePreview>(
                    $"{root}/merge-preview?sourceId={seed.TagId:D}&targetId={target.Id:D}"))!;
                var proof = preview.Confirmation!;
                request = new(seed.TagId, target.Id, proof.SourceRevision, proof.TargetRevision, proof.ImpactSha256, Guid.NewGuid().ToString("N"));
                using var response = await client.PostAsJsonAsync(mergeRoute, request);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                receipt = (await response.Content.ReadFromJsonAsync<CanonicalTagMergeConfirmationResult>())!;
                receipt.Replayed.Should().BeFalse();
            }

            var start = CreateRetainedStart(retained.Directory, factory.Services.GetRequiredService<IConfiguration>(), out var address);
            await factory.DisposeAsync();
            await WithRetainedClientAsync(start, address, async client =>
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
                var registry = (await client.GetFromJsonAsync<CanonicalTagRegistryPage>(root + "/registry"))!;
                registry.Items.Should().ContainSingle(item => item.DefinitionId == seed.TagId && item.Status == CanonicalTagStatus.Superseded &&
                    item.RedirectToId == target.Id);
                registry.Items.Should().ContainSingle(item => item.DefinitionId == target.Id && item.Status == CanonicalTagStatus.Active);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.AssignToken);
                using var originalResponse = await client.PostAsJsonAsync(assignmentRoute, assign);
                originalResponse.StatusCode.Should().Be(HttpStatusCode.OK);
                (await originalResponse.Content.ReadFromJsonAsync<SkillCanonicalTagAssignmentReceipt>()).Should().Be(original with { Replayed = true });
            });
            (await LoadLedgerAsync(connection)).Should().Equal(ledger);

            await environment.RestartApplicationAsync();
            using var restarted = environment.GetFactory().CreateClient();
            restarted.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MemoryApplicationFactory.TestBootstrapToken);
            using var replay = await restarted.PostAsJsonAsync(mergeRoute, request);
            replay.StatusCode.Should().Be(HttpStatusCode.OK);
            (await replay.Content.ReadFromJsonAsync<CanonicalTagMergeConfirmationResult>()).Should().Be(receipt with { Replayed = true });
            (await LoadLedgerAsync(connection)).Should().Equal(ledger);
        }
        finally { await environment.DisposeAsync(); }
    }

    private static async Task<Seed> SeedAsync(MemoryApplicationFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var user = await db.TenantUsers.SingleAsync(row => row.Username == "contract-test-admin");
        var key = Guid.NewGuid().ToString("N");
        var project = $"SkillsRetained-{key}";
        var now = DateTimeOffset.UtcNow;
        var skill = new Skill
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            StableKey = $"retained-{key}",
            Name = "Synthetic rollback Skill",
            CreatedAt = now,
            UpdatedAt = now
        };
        var tag = new CanonicalTagDefinition
        {
            TenantId = user.TenantId,
            OwnerUserId = user.Id,
            ProjectId = project,
            CanonicalName = "Synthetic tag",
            NormalizedName = "synthetic-tag",
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Skills.Add(skill);
        db.CanonicalTagDefinitions.Add(tag);
        await db.SaveChangesAsync();
        var security = scope.ServiceProvider.GetRequiredService<ITenantSecurityService>();
        var assignToken = await security.CreateTokenAsync(new(user.TenantId, user.Id, "Synthetic assignment manager",
            Scopes: [SecurityScopes.SkillsManage], AllowedProjectIds: [project]), default);
        var readToken = await security.CreateTokenAsync(new(user.TenantId, user.Id, "Synthetic retained Skill reader",
            Scopes: [SecurityScopes.SkillsRead], AllowedProjectIds: [project]), default);
        var auditToken = await security.CreateTokenAsync(new(user.TenantId, user.Id, "Synthetic retained security audit reader",
            Scopes: [SecurityScopes.SecurityManage], AllowedProjectIds: [project]), default);
        readToken.Token.Scopes.Should().Equal(SecurityScopes.SkillsRead);
        readToken.Token.AllowedProjectIds.Should().Equal(project);
        return new(user.TenantId, user.Id, project, skill.Id, tag.Id, assignToken.PlainToken, readToken.PlainToken, auditToken.PlainToken);
    }

    private static async Task<SkillCanonicalTagAssignmentReceipt> AssignAsync(MemoryApplicationFactory factory,
        Seed seed, string route, SkillCanonicalTagAssignmentRequest request)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.AssignToken);
        using var response = await client.PostAsJsonAsync(route, request);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        return (await response.Content.ReadFromJsonAsync<SkillCanonicalTagAssignmentReceipt>())!;
    }

    private static async Task<BindingState> ReadStateAsync(string connectionString, Seed seed, string expectedStatus = "Active")
    {
        await using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql(connectionString, options => options.UseVector()).Options);
        var definition = await db.CanonicalTagDefinitions.AsNoTracking().SingleAsync(row => row.Id == seed.TagId);
        var skill = await db.Skills.AsNoTracking().SingleAsync(row => row.Id == seed.SkillId);
        var resourceId = seed.SkillId.ToString("D");
        var binding = await db.CanonicalTagBindings.AsNoTracking().SingleAsync(row => row.DefinitionId == seed.TagId &&
            row.ResourceType == "Skill" && row.ResourceId == resourceId);
        binding.Status.Should().Be(expectedStatus);
        binding.ProjectId.Should().Be(seed.ProjectId);
        binding.OwnerUserId.Should().Be(seed.OwnerId);
        var audit = await db.SkillCanonicalTagAssignmentAudits.AsNoTracking().SingleAsync(row => row.SkillId == seed.SkillId);
        audit.TenantId.Should().Be(seed.TenantId);
        audit.ActorUserId.Should().Be(seed.OwnerId);
        var receipt = new SkillCanonicalTagAssignmentReceipt(audit.Id, audit.SkillId, audit.ProjectId, audit.DefinitionId,
            audit.BindingId, audit.RequestId, audit.PreviousDefinitionRevision, audit.DefinitionRevision, audit.AssignedAt);
        return new(skill.MetadataVersion, definition.Revision, binding.Id, binding.EvidenceRef, receipt);
    }

    private static async Task<LedgerEntry[]> LoadLedgerAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT name, applied_at FROM schema_migrations ORDER BY name", connection);
        await using var reader = await command.ExecuteReaderAsync();
        var entries = new List<LedgerEntry>();
        while (await reader.ReadAsync()) entries.Add(new(reader.GetString(0), reader.GetDateTime(1)));
        return entries.ToArray();
    }

    private static async Task VerifyRetainedReadsAsync(ProcessStartInfo start, Uri address, Seed seed, string route,
        SkillCanonicalTagAssignmentReceipt committed)
    {
        await WithRetainedClientAsync(start, address, async client =>
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.ReadToken);
            using var response = await client.GetAsync(route + "?projectId=" + Uri.EscapeDataString(seed.ProjectId.ToLowerInvariant()));
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            var rows = (await response.Content.ReadFromJsonAsync<SkillCanonicalTagBindingsResult>())!;
            rows.SkillId.Should().Be(seed.SkillId);
            rows.Items.Should().ContainSingle().Which.Should().Be(new SkillCanonicalTagBindingResult(
                committed.BindingId, committed.DefinitionId, "Synthetic tag", committed.DefinitionRevision, "Manual", 1m));

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", seed.AuditToken);
            using var auditRead = await client.GetAsync($"/api/security/audit-events?tenantId={seed.TenantId:D}&limit=100");
            auditRead.StatusCode.Should().Be(HttpStatusCode.OK);
            var auditRows = (await auditRead.Content.ReadFromJsonAsync<SecurityAuditEventResult[]>())!;
            auditRows.Should().NotBeEmpty().And.Contain(row => row.EventType == SecurityAuditEventType.ApiTokenCreated);
        });
    }

    private static async Task WithRetainedClientAsync(ProcessStartInfo start, Uri address, Func<HttpClient, Task> read)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the retained Skills test app.");
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(10) };
            await WaitForReadyAsync(client, process);
            await read(client);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static ProcessStartInfo CreateRetainedStart(string bundle, IConfiguration fixture, out Uri address)
    {
        var start = new ProcessStartInfo(AbsoluteFixturePath(DotnetVariable))
        {
            WorkingDirectory = bundle,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.Combine(bundle, EntryAssembly));
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "TEMP", "TMP", "TMPDIR" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        foreach (var key in new[]
                 {
                     "ConnectionStrings:Postgres", "ConnectionStrings:Redis", "Embeddings:Provider", "Embeddings:Profile",
                     "Embeddings:ModelKey", "Embeddings:Dimensions", "Embeddings:MaxTokens", "Memory:Namespace",
                     "ContextHub:Security:RequireAuthentication", "ContextHub:Security:BootstrapToken",
                     "ContextHub:Security:BootstrapTenantSlug", "ContextHub:Security:BootstrapUsername",
                     "ContextHub:Security:BootstrapAllowedProjectIds", "ContextHub:Security:AllowedMcpOrigins:0"
                 })
            start.Environment[key.Replace(":", "__", StringComparison.Ordinal)] = fixture[key]
                ?? throw new InvalidOperationException($"Missing isolated fixture configuration key '{key}'.");
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        start.Environment["DOTNET_ENVIRONMENT"] = "Testing";
        start.Environment["Logging__LogLevel__Default"] = "None";
        start.Environment["DatabaseLogging__MinimumLevel"] = "Critical";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(CultureInfo.InvariantCulture);
        address = new Uri($"http://127.0.0.1:{port}");
        start.Environment["ASPNETCORE_URLS"] = address.AbsoluteUri;
        return start;
    }

    private static async Task WaitForReadyAsync(HttpClient client, Process process)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            while (!deadline.IsCancellationRequested)
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Retained Skills test app exited with code {process.ExitCode} before readiness.");
                try
                {
                    using var response = await client.GetAsync("/health/ready", deadline.Token);
                    if (response.StatusCode == HttpStatusCode.OK) return;
                }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                await Task.Delay(200, deadline.Token);
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        throw new TimeoutException("Retained Skills test app was not ready before its deadline.");
    }

    private static string AbsoluteFixturePath(string name)
    {
        var path = Environment.GetEnvironmentVariable(name);
        if (path is null || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException($"{name} must be an absolute fixture path.");
        return Path.GetFullPath(path);
    }

    private sealed record Seed(Guid TenantId, Guid OwnerId, string ProjectId, Guid SkillId, Guid TagId,
        string AssignToken, string ReadToken, string AuditToken);
    private sealed record LedgerEntry(string Name, DateTime AppliedAt);
    private sealed record BindingState(long SkillsMetadataVersion, long DefinitionRevision, Guid BindingId,
        string Provenance, SkillCanonicalTagAssignmentReceipt Audit);

    private sealed class RetainedBundle(string directory) : IDisposable
    {
        private readonly List<FileStream> _held = [];
        public string Directory { get; } = directory;

        public static async Task<RetainedBundle> OpenAsync(string receiptVariable = ReceiptVariable, string hashVariable = ReceiptHashVariable,
            string expectedSource = RetainedSource, string expectedTree = RetainedTree, int trackedFiles = 766)
        {
            var path = AbsoluteFixturePath(receiptVariable);
            var hash = Environment.GetEnvironmentVariable(hashVariable)
                ?? throw new InvalidOperationException($"{hashVariable} is required.");
            var directory = Path.Combine(Path.GetDirectoryName(path)!, "app");
            var retained = new RetainedBundle(directory);
            try
            {
                using var document = await JsonDocument.ParseAsync(await retained.HoldAsync(path, hash));
                document.RootElement.GetProperty("source").GetString().Should().Be(expectedSource);
                document.RootElement.GetProperty("tree").GetString().Should().Be(expectedTree);
                document.RootElement.GetProperty("trackedFiles").GetInt32().Should().Be(trackedFiles);
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in document.RootElement.GetProperty("files").EnumerateArray())
                {
                    var name = entry.GetProperty("path").GetString()!;
                    name.Split('/').Should().NotContain(part => part == "" || part == "." || part == "..");
                    name.Should().NotContain("\\").And.NotContain(":");
                    names.Add(name).Should().BeTrue();
                    await retained.HoldAsync(Path.Combine(directory, name), entry.GetProperty("sha256").GetString()!);
                }

                foreach (var required in new[] { EntryAssembly, "Memory.Application.dll", "Memory.Infrastructure.dll", "Memory.Domain.dll",
                             "Memory.McpServer.deps.json", "Memory.McpServer.runtimeconfig.json" })
                    names.Should().Contain(required);
                names.Should().BeEquivalentTo(System.IO.Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
                    .Select(file => Path.GetRelativePath(directory, file).Replace('\\', '/')));
                return retained;
            }
            catch
            {
                retained.Dispose();
                throw;
            }
        }

        private async Task<FileStream> HoldAsync(string path, string expectedHash)
        {
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _held.Add(stream);
            Convert.ToHexString(await SHA256.HashDataAsync(stream)).Should().Be(expectedHash.ToUpperInvariant());
            stream.Position = 0;
            return stream;
        }

        public void Dispose()
        {
            foreach (var stream in _held) stream.Dispose();
        }
    }
}
