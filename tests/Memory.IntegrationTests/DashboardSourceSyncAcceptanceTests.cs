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
}
