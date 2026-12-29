using System.Net.Http.Json;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Memory.IntegrationTests;

public sealed class DashboardSourceSyncAcceptanceTests(ContainerTestEnvironment environment) : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredFact]
    public async Task Local_docs_sync_records_a_failed_run_and_reads_back_a_successful_retry()
    {
        const string content = "Isolated Dashboard source sync acceptance fixture.";
        var factory = environment.GetFactory();
        using var client = factory.CreateClient();
        var projectId = $"dashboard-source-{Guid.NewGuid():N}";
        var fixtureDirectory = Directory.CreateTempSubdirectory("contexthub-source-");
        var sourcePath = Path.Combine(fixtureDirectory.FullName, "documents");
        try
        {
            using var createResponse = await client.PostAsJsonAsync("/api/sources",
                new SourceConnectionCreateRequest("Dashboard source acceptance", SourceKind.LocalDocs,
                    JsonSerializer.Serialize(new { rootPath = sourcePath }), ProjectId: projectId));
            createResponse.EnsureSuccessStatusCode();
            var source = Assert.IsType<SourceConnectionResult>(await createResponse.Content.ReadFromJsonAsync<SourceConnectionResult>());
            Assert.Equal(projectId, source.ProjectId);
            Assert.Null(source.LastSuccessfulSyncAt);

            var failedJob = await EnqueueAsync();
            var missingDirectory = await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(failedJob));
            Assert.Contains("does not exist", missingDirectory.Message);
            var failedRun = Assert.Single(await ReadRunsAsync());
            Assert.Equal(SourceSyncStatus.Failed, failedRun.Status);
            Assert.True(failedRun.ErrorCount > 0);
            Assert.NotNull(failedRun.CompletedAt);

            Directory.CreateDirectory(sourcePath);
            await File.WriteAllTextAsync(Path.Combine(sourcePath, "source-fixture.md"), content);
            var retryJob = await EnqueueAsync();
            Assert.NotEqual(failedJob, retryJob);
            await ProcessAsync(retryJob);

            var runs = await ReadRunsAsync();
            Assert.Equal(2, runs.Length);
            Assert.Contains(runs, run => run.Id == failedRun.Id && run.Status == SourceSyncStatus.Failed);
            var successfulRun = Assert.Single(runs, run => run.Status == SourceSyncStatus.Completed);
            Assert.Equal(1, successfulRun.ScannedCount);
            Assert.Equal(1, successfulRun.UpsertedCount);
            Assert.Equal(0, successfulRun.ErrorCount);
            Assert.NotNull(successfulRun.CompletedAt);

            var sources = await client.GetFromJsonAsync<SourceConnectionResult[]>($"/api/sources?projectId={projectId}");
            var reloaded = Assert.Single(Assert.IsType<SourceConnectionResult[]>(sources));
            Assert.Equal(source.Id, reloaded.Id);
            Assert.Equal(successfulRun.CompletedAt, reloaded.LastSuccessfulSyncAt);
            Assert.Equal(successfulRun.CursorAfter, reloaded.LastCursor);

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
            var imported = await db.MemoryItems.AsNoTracking().SingleAsync(item => item.ProjectId == projectId);
            Assert.Equal("source-fixture.md", imported.Title);
            Assert.Equal(content, imported.Content);

            async Task<Guid> EnqueueAsync()
            {
                using var response = await client.PostAsJsonAsync($"/api/sources/{source.Id:D}/sync",
                    new SourceSyncRequest(source.Id, ProjectId: projectId));
                response.EnsureSuccessStatusCode();
                var job = Assert.IsType<EnqueueSourceSyncResult>(await response.Content.ReadFromJsonAsync<EnqueueSourceSyncResult>());
                Assert.Equal(MemoryJobStatus.Pending, job.Status);
                return job.JobId;
            }

            async Task ProcessAsync(Guid jobId)
            {
                using var worker = factory.Services.CreateScope();
                var workerDb = worker.ServiceProvider.GetRequiredService<MemoryDbContext>();
                var admin = await workerDb.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
                worker.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current =
                    new ContextHubRequestActor(admin.TenantId, admin.Id, admin.Username, admin.Role,
                        [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [projectId], true, IsServiceActor: true);
                await worker.ServiceProvider.GetRequiredService<ISourceSyncService>().ProcessSyncJobAsync(jobId, CancellationToken.None);
            }

            async Task<SourceSyncRunResult[]> ReadRunsAsync()
                => Assert.IsType<SourceSyncRunResult[]>(await client.GetFromJsonAsync<SourceSyncRunResult[]>(
                    $"/api/sources/{source.Id:D}/runs?projectId={projectId}"));
        }
        finally
        {
            fixtureDirectory.Delete(recursive: true);
        }
    }

    [DockerRequiredFact]
    public async Task Repo_and_runtime_log_sync_use_the_actual_file_and_postgres_connectors()
    {
        var factory = environment.GetFactory();
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var admin = await db.TenantUsers.AsNoTracking().SingleAsync(user => user.Username == "contract-test-admin");
        var projectId = $"dashboard-connectors-{Guid.NewGuid():N}";
        scope.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current =
            new ContextHubRequestActor(admin.TenantId, admin.Id, admin.Username, admin.Role,
                [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite], [projectId], true, IsServiceActor: true);

        var fixtureDirectory = Directory.CreateTempSubdirectory("contexthub-repo-sync-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(fixtureDirectory.FullName, "README.md"), "Synthetic repository connector fixture.");
            Directory.CreateDirectory(Path.Combine(fixtureDirectory.FullName, ".git"));
            await File.WriteAllTextAsync(Path.Combine(fixtureDirectory.FullName, ".git", "excluded.md"), "Excluded repository metadata.");
            var repoRun = await CreateAndSyncAsync(SourceKind.LocalRepo, new { rootPath = fixtureDirectory.FullName });
            Assert.Equal(1, repoRun.ScannedCount);
            Assert.Equal(1, repoRun.UpsertedCount);

            var at = DateTimeOffset.UtcNow.AddMinutes(-2);
            db.RuntimeLogEntries.AddRange(Enumerable.Range(1, 500).Select(index => new RuntimeLogEntry
            {
                ProjectId = projectId.ToUpperInvariant(),
                ServiceName = "source-proof",
                Level = "Warning",
                Message = $"source-log-{index:000}",
                CreatedAt = at.AddMilliseconds(index)
            }));
            db.RuntimeLogEntries.Add(new RuntimeLogEntry
            {
                ProjectId = $"other-{projectId}",
                ServiceName = "source-proof",
                Level = "Warning",
                Message = "outside-source-log-project",
                CreatedAt = at
            });
            await db.SaveChangesAsync();
            var logRun = await CreateAndSyncAsync(SourceKind.RuntimeLogRule, new
            {
                serviceName = "source-proof",
                level = "Warning",
                timeWindowMinutes = 10,
                minimumOccurrences = 500
            });
            Assert.Equal(500, logRun.ScannedCount);
            Assert.Equal(1, logRun.UpsertedCount);

            var memories = await db.MemoryItems.AsNoTracking().Where(item => item.ProjectId == projectId).ToListAsync();
            Assert.Equal(2, memories.Count);
            Assert.Single(memories, item => item.Title == "README.md");
            var imported = Assert.Single(memories, item => item.Title.StartsWith("source-proof log slice", StringComparison.Ordinal));
            Assert.Contains("source-log-001", imported.Content);
            Assert.Contains("source-log-500", imported.Content);
            Assert.DoesNotContain("outside-source-log-project", imported.Content);
        }
        finally
        {
            fixtureDirectory.Delete(recursive: true);
        }

        async Task<SourceSyncRunResult> CreateAndSyncAsync(SourceKind kind, object config)
        {
            using var create = await client.PostAsJsonAsync("/api/sources",
                new SourceConnectionCreateRequest($"{kind} acceptance", kind, JsonSerializer.Serialize(config), ProjectId: projectId));
            create.EnsureSuccessStatusCode();
            var source = Assert.IsType<SourceConnectionResult>(await create.Content.ReadFromJsonAsync<SourceConnectionResult>());
            using var enqueue = await client.PostAsJsonAsync($"/api/sources/{source.Id:D}/sync",
                new SourceSyncRequest(source.Id, ProjectId: projectId));
            enqueue.EnsureSuccessStatusCode();
            var job = Assert.IsType<EnqueueSourceSyncResult>(await enqueue.Content.ReadFromJsonAsync<EnqueueSourceSyncResult>());
            await scope.ServiceProvider.GetRequiredService<ISourceSyncService>().ProcessSyncJobAsync(job.JobId, CancellationToken.None);
            var runs = Assert.IsType<SourceSyncRunResult[]>(await client.GetFromJsonAsync<SourceSyncRunResult[]>(
                $"/api/sources/{source.Id:D}/runs?projectId={projectId}"));
            var result = Assert.Single(runs);
            Assert.Equal(SourceSyncStatus.Completed, result.Status);
            Assert.Equal(0, result.ErrorCount);
            return result;
        }
    }

}
