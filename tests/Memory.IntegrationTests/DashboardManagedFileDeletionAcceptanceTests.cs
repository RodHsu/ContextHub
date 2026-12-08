extern alias dashboard;

using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Memory.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using DashboardApiClient = dashboard::Memory.Dashboard.Services.IContextHubApiClient;

namespace Memory.IntegrationTests;

public sealed class DashboardManagedFileDeletionAcceptanceTests(ContainerTestEnvironment environment)
    : IClassFixture<ContainerTestEnvironment>
{
    [DockerRequiredTheory]
    [InlineData(TenantUserRole.Admin)]
    [InlineData(TenantUserRole.Member)]
    public async Task Signed_in_file_owner_replays_logical_deletion_only_within_owned_resources(TenantUserRole role)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        await using var backend = environment.GetFactory().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Dashboard:ApiToken"] = MemoryApplicationFactory.TestBootstrapToken })));
        backend.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var backendHttp = backend.CreateClient();
        await using var seed = backend.Services.CreateAsyncScope();
        var db = seed.ServiceProvider.GetRequiredService<MemoryDbContext>();
        var tenant = await db.TenantUsers.Where(user => user.Username == "contract-test-admin")
            .Select(user => user.Tenant!).SingleAsync(ct);
        var project = $"signed-delete-{Guid.NewGuid():N}";
        var ownerPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var otherPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var owner = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"{project}-owner", ownerPassword);
        var other = SignedInDashboardFixture.CreateAdmin(tenant.Id, $"{project}-other", otherPassword);
        owner.Role = other.Role = role;
        var foreignTenant = new Tenant { Slug = project, DisplayName = "Foreign fixture tenant" };
        var foreignPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var foreign = SignedInDashboardFixture.CreateAdmin(foreignTenant.Id, $"{project}-foreign", foreignPassword);
        foreign.Role = role;
        db.Tenants.Add(foreignTenant);
        db.TenantUsers.AddRange(owner, other, foreign);
        await db.SaveChangesAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var ordinary = Asset("synthetic-delete.txt");
        var held = Asset("synthetic-held.txt");
        var previous = Version(ordinary, 1);
        var latest = Version(ordinary, 2);
        var heldVersion = Version(held, 1);
        db.FileVersions.AddRange(previous, latest, heldVersion);
        db.FileRelations.Add(new FileRelation
        {
            FileAsset = held,
            Kind = FileRelationKind.LegalHold,
            TargetProjectId = project,
            TargetId = "synthetic-hold",
            Purpose = "Synthetic retention acceptance",
            CreatedAt = now
        });
        await db.SaveChangesAsync(ct);
        seed.ServiceProvider.GetRequiredService<IRequestActorAccessor>().Current = new ContextHubRequestActor(
            tenant.Id, owner.Id, owner.Username, TenantUserRole.Admin, [SecurityScopes.MemoryRead, SecurityScopes.MemoryWrite],
            [project], IsAuthenticated: true);
        var foundation = seed.ServiceProvider.GetRequiredService<IPlatformFoundationStore>();
        foreach (var asset in new[] { ordinary, held })
        {
            await foundation.UpsertExplicitGrantAsync(Grant(asset, "metadata"), ct);
            await foundation.UpsertExplicitGrantAsync(Grant(asset, "delete"), ct);
        }

        await using var dashboard = SignedInDashboardFixture.Create(backendHttp.BaseAddress!, environment.PostgresConnectionString);
        var ownerAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, owner.Username, ownerPassword, "/files", ct);
        var otherAccount = await SignedInDashboardFixture.SignInAsync(dashboard, tenant.Slug, other.Username, otherPassword, "/files", ct);
        var foreignAccount = await SignedInDashboardFixture.SignInAsync(dashboard, foreignTenant.Slug, foreign.Username, foreignPassword, "/files", ct);
        ownerAccount.UserId.Should().Be(owner.Id);
        otherAccount.UserId.Should().Be(other.Id);
        await using var clientScope = dashboard.Services.CreateAsyncScope();
        var client = clientScope.ServiceProvider.GetRequiredService<DashboardApiClient>();
        var before = Assert.IsType<ManagedFileMetadataPage>(await client.GetManagedFilePageAsync(project, 10, 0, ownerAccount, ct)).Items;
        before.Select(file => file.FileId).Should().BeEquivalentTo(new[] { ordinary.Id, held.Id });
        var target = before.Single(file => file.FileId == ordinary.Id);
        target.FileVersionId.Should().Be(latest.Id);
        var request = DeleteRequest(target);

        foreach (var unauthorized in new[] { otherAccount, foreignAccount })
        {
            if (role == TenantUserRole.Member || unauthorized.TenantId != tenant.Id)
            {
                (await client.GetManagedFilePageAsync(project, 10, 0, unauthorized, ct))!.Items.Should()
                    .NotContain(file => file.FileId == ordinary.Id || file.FileId == held.Id);
            }
            var denied = () => client.RequestManagedFileDeleteAsync(request, unauthorized, ct);
            (await denied.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        var ordinaryRecords = db.FileDeletionRecords.AsNoTracking().Where(record => record.FileAssetId == ordinary.Id);
        (await ordinaryRecords.AnyAsync(ct)).Should().BeFalse();

        if (role == TenantUserRole.Member)
        {
            var grant = new TenantProjectGrant { TenantId = tenant.Id, ProjectId = project, CanRead = true, CanWrite = false };
            db.TenantProjectGrants.Add(grant);
            await db.SaveChangesAsync(ct);
            (await client.GetManagedFilePageAsync(project, 10, 0, ownerAccount, ct))!.Items.Should().HaveCount(2);
            var deniedByGrant = () => client.RequestManagedFileDeleteAsync(request, ownerAccount, ct);
            (await deniedByGrant.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await ordinaryRecords.AnyAsync(ct)).Should().BeFalse();

            grant.CanWrite = true;
            await db.SaveChangesAsync(ct);
        }

        var heldTarget = before.Single(file => file.FileId == held.Id);
        var heldRequest = DeleteRequest(heldTarget);
        var blocked = await client.RequestManagedFileDeleteAsync(heldRequest, ownerAccount, ct);
        blocked.RequestId.Should().Be(heldRequest.RequestId);
        blocked.RequiresUserDecision.Should().BeTrue();
        blocked.State.Should().Be(FileDeletionState.DeleteRequested);
        blocked.Records.Should().ContainSingle().Which.LegalHold.Should().BeTrue();

        var first = await client.RequestManagedFileDeleteAsync(request, ownerAccount, ct);
        first.RequestId.Should().Be(request.RequestId);
        first.RequiresUserDecision.Should().BeFalse();
        first.State.Should().Be(FileDeletionState.PhysicalDeletePending);
        first.Records.Should().HaveCount(2).And.OnlyContain(record => record.FileAssetId == ordinary.Id &&
            record.RequestId == request.RequestId && record.ManagedObjectId == Guid.Empty);
        var replay = await client.RequestManagedFileDeleteAsync(request, ownerAccount, ct);
        replay.Should().BeEquivalentTo(first);
        var persisted = await ordinaryRecords.ToArrayAsync(ct);
        persisted.Select(record => record.Id).Should().BeEquivalentTo(first.Records.Select(record => record.Id));
        persisted.Select(record => record.ManagedObjectId).Should().BeEquivalentTo(new[] { previous.ManagedObjectId, latest.ManagedObjectId });
        var versions = db.FileVersions.AsNoTracking().Where(version => version.FileAssetId == ordinary.Id);
        (await versions.ToArrayAsync(ct)).Should().HaveCount(2).And.OnlyContain(version =>
            version.Lifecycle == FileVersionLifecycle.LogicalDeleted && !version.SearchProjectionAllowed && !version.EmbeddingAllowed);
        var heldState = await db.FileAssets.AsNoTracking().Where(asset => asset.Id == held.Id).Select(asset => asset.State).SingleAsync(ct);
        heldState.Should().Be(FileAssetState.Active);
        var fileObjects = new[] { previous.ManagedObjectId, latest.ManagedObjectId, heldVersion.ManagedObjectId };
        (await db.ManagedObjects.AsNoTracking().Where(item => fileObjects.Contains(item.Id)).ToArrayAsync(ct))
            .Should().HaveCount(3).And.OnlyContain(item => item.State == ManagedObjectState.Ready);
        var after = Assert.IsType<ManagedFileMetadataPage>(await client.GetManagedFilePageAsync(project, 10, 0, ownerAccount, ct)).Items;
        after.Should().ContainSingle().Which.FileId.Should().Be(held.Id);

        FileAsset Asset(string name) => new()
        {
            TenantId = tenant.Id,
            OwnerUserId = owner.Id,
            ProjectId = project,
            LogicalFileName = name,
            NormalizedFileName = name,
            State = FileAssetState.Active,
            CreatedByActorId = owner.Id.ToString("D"),
            CreatedAt = now,
            UpdatedAt = now
        };

        FileVersion Version(FileAsset asset, int number)
        {
            var content = new ManagedObject
            {
                TenantId = tenant.Id,
                OwnerUserId = owner.Id,
                ProjectId = project,
                State = ManagedObjectState.Ready,
                StorageId = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                PlaintextLength = 1,
                PlaintextSha256 = new string('a', 64),
                ChunkSize = 65536,
                ChunkCount = 1,
                KeyId = "synthetic-storage-key",
                WrappedDek = new byte[32],
                WrapNonce = new byte[12],
                WrapTag = new byte[16],
                CreatedAt = now,
                UpdatedAt = now,
                StagedUntil = now
            };
            return new FileVersion
            {
                FileAsset = asset,
                ManagedObject = content,
                VersionNumber = number,
                ContentSha256 = content.PlaintextSha256!,
                DeduplicationScopeKey = $"{asset.Id:D}:{number}",
                Classification = FileClassification.Normal,
                ClassificationRevision = number,
                Lifecycle = FileVersionLifecycle.Ready,
                SearchProjectionAllowed = true,
                EmbeddingAllowed = true,
                CreatedAt = now,
                UpdatedAt = now
            };
        }

        AuthorizationRuleUpsertRequest Grant(FileAsset asset, string right) => new(Guid.NewGuid(), project,
            owner.Id.ToString("D"), right, AuthorizationEffect.Allow, "Signed-in deletion acceptance", 0, "File", asset.Id.ToString("D"));

        static FileDeleteRequest DeleteRequest(ManagedFileInventoryResult row) => new(row.FileId,
            "Synthetic logical deletion acceptance", Guid.NewGuid().ToString("N"),
            new FileDeleteTarget(row.ProjectId, row.FileVersionId, row.ClassificationRevision));
    }
}
