using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;

namespace Memory.UnitTests;

public sealed class ProjectWorkItemReadTests
{
    private static readonly Guid Tenant = Guid.NewGuid(), Owner = Guid.NewGuid();
    private static ContextHubRequestActor Actor(bool service = false) => new(Tenant, Owner, "reader", TenantUserRole.Member,
        [SecurityScopes.MemoryRead], ["ContextHub"], true, service);
    private static ProjectWorkItem Item(Guid? owner = null, Guid? tenant = null) => new()
    {
        TenantId = tenant ?? Tenant,
        OwnerUserId = owner ?? Owner,
        ProjectId = "ContextHub",
        Title = "read",
        UpdatedAt = DateTimeOffset.UnixEpoch,
        ChecklistItems = []
    };
    private static ProjectWorkItemService Service(ContextHubRequestActor actor, params ProjectWorkItem[] items)
    {
        var db = DispatchProxy.Create<IApplicationDbContext, ReadContext>();
        ((ReadContext)db).Items = new ReadSet<ProjectWorkItem>(items);
        return new(db, new RequestActorAccessor { Current = actor }, new Clock());
    }

    private static ProjectWorkItemService EditingService(ContextHubRequestActor actor, Editing editing, params ProjectWorkItem[] items)
    {
        var db = DispatchProxy.Create<IApplicationDbContext, ReadContext>();
        ((ReadContext)db).Items = new ReadSet<ProjectWorkItem>(items);
        return new(db, new RequestActorAccessor { Current = actor }, new Clock(), () => editing);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("archive")]
    [InlineData("restore")]
    [InlineData("checklist")]
    [InlineData("governance-exclusion")]
    public async Task Legacy_writers_without_original_revision_reject_instead_of_filling_the_stored_revision(string operation)
    {
        var item = Item(); item.Revision = 900;
        var editing = new Editing();
        var service = EditingService(Actor() with
        {
            Role = TenantUserRole.Owner,
            Scopes = [SecurityScopes.MemoryWrite, SecurityScopes.GovernanceTrackerManage]
        }, editing, item);
        Func<Task> call = operation switch
        {
            "archive" => () => service.SetArchivedAsync(new(item.Id), default),
            "restore" => () => service.SetArchivedAsync(new(item.Id, Archived: false), default),
            "checklist" => () => service.SetChecklistItemCompletionAsync(new(item.Id, Guid.NewGuid(), false), default),
            "governance-exclusion" => () => service.SetGovernanceExclusionAsync(new(item.Id, item.ProjectId, "run", "reason"), default),
            _ => () => service.UpdateAsync(new(item.Id, Title: "draft"), default)
        };
        (await call.Should().ThrowAsync<SafeEditConflictException>()).Which.Code.Should().Be(SafeEditConflictCodes.MissingReadVersion);
        editing.Command.Should().BeNull(); item.Revision.Should().Be(900);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Typed_writer_resolves_the_canonical_project_with_original_revision_and_receipt_identity(bool serviceActor)
    {
        var item = Item(owner: serviceActor ? Guid.NewGuid() : null);
        item.ProjectId = "contexthub";
        item.Revision = 900;
        var editing = new Editing();
        var service = EditingService(Actor(serviceActor) with { Scopes = [SecurityScopes.MemoryWrite] }, editing, item);
        var result = await service.UpdateAsync(new(item.Id, ExpectedRevision: 7, RequestId: "original-key",
            Edit: new(DueAt: new(EditDueAtMode.Clear))), default);
        editing.Command!.ExpectedRevision.Should().Be(7);
        editing.Command.ProjectId.Should().Be(item.ProjectId);
        editing.Command.RequestId.Should().Be("original-key");
        editing.Command.Patch.DueAt!.Mode.Should().Be(EditDueAtMode.Clear);
        result.EditReceipt!.RequestId.Should().Be("original-key");
        result.EditReceipt.RequestHash.Should().Be(WorkItemEditContract.Hash(editing.Command));
        // The fake only observes adapter dispatch. It does not accept a stale write or simulate persistence.
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("admin-owner")]
    [InlineData("tenant")]
    [InlineData("service-tenant")]
    [InlineData("project")]
    [InlineData("service-project")]
    [InlineData("missing")]
    public async Task Unavailable_target_never_reaches_the_versioned_editor(string boundary)
    {
        var item = boundary switch
        {
            "owner" or "admin-owner" => Item(owner: Guid.NewGuid()),
            "tenant" or "service-tenant" => Item(tenant: Guid.NewGuid()),
            _ => Item()
        };
        if (boundary is "project" or "service-project") item.ProjectId = "Other";
        var editing = new Editing();
        var actor = Actor(service: boundary is "service-project" or "service-tenant") with
        {
            Role = boundary == "admin-owner" ? TenantUserRole.Admin : TenantUserRole.Member,
            Scopes = [SecurityScopes.MemoryWrite]
        };
        var service = EditingService(actor, editing, boundary == "missing" ? [] : [item]);
        await FluentActions.Awaiting(() => service.UpdateAsync(new(item.Id, ExpectedRevision: 1, RequestId: "key"), default))
            .Should().ThrowAsync<KeyNotFoundException>().WithMessage("Work item is unavailable.");
        editing.Command.Should().BeNull();
    }

    [Theory]
    [InlineData("Other", false)]
    [InlineData("AnotherAllowed", false)]
    [InlineData(" contexthub ", true)]
    public async Task Explicit_governance_project_must_be_authorized_and_match_the_target(string project, bool allowed)
    {
        var item = Item();
        var editing = new Editing();
        var actor = Actor() with
        {
            Role = TenantUserRole.Owner,
            AllowedProjectIds = ["ContextHub", "AnotherAllowed"],
            Scopes = [SecurityScopes.MemoryWrite, SecurityScopes.GovernanceTrackerManage]
        };
        var service = EditingService(actor, editing, item);
        var request = new ProjectWorkItemGovernanceExclusionRequest(item.Id, project, "run", "synthetic reason",
            ExpectedRevision: 1, RequestId: "governance-key");
        if (allowed)
        {
            await service.SetGovernanceExclusionAsync(request, default);
            editing.Command!.ProjectId.Should().Be(item.ProjectId);
            editing.Command.Operation.Should().Be(WorkItemEditOperation.GovernanceExclusion);
        }
        else
        {
            await FluentActions.Awaiting(() => service.SetGovernanceExclusionAsync(request, default))
                .Should().ThrowAsync<KeyNotFoundException>().WithMessage("Work item is unavailable.");
            editing.Command.Should().BeNull();
        }
    }

    [Fact]
    public void Versioned_target_query_uses_the_existing_project_identity_functions_in_postgresql_sql()
    {
        using var db = new MemoryDbContext(new DbContextOptionsBuilder<MemoryDbContext>()
            .UseNpgsql("Host=localhost;Database=unused;Username=unused;Password=unused").Options);
        var query = ProjectWorkItemService.VersionedTargetProjects(db.ProjectWorkItems.AsNoTracking(), Actor(), Guid.NewGuid(), "contexthub");

        query.ToQueryString().Should().Contain("project_identity_key").And.Contain("project_identity_equals")
            .And.Contain("tenant_id").And.Contain("owner_user_id");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_service_actor_without_a_resolved_tenant_user_cannot_access_the_work_item_store(bool missingTenant)
    {
        var context = DispatchProxy.Create<IApplicationDbContext, ReadContext>();
        var editing = new Editing();
        var actor = Actor(service: true) with
        {
            TenantId = missingTenant ? null : Tenant,
            UserId = missingTenant ? Owner : null,
            Scopes = [SecurityScopes.MemoryWrite]
        };
        var service = new ProjectWorkItemService(context, new RequestActorAccessor { Current = actor }, new Clock(), () => editing);

        await FluentActions.Awaiting(() => service.UpdateAsync(new(Guid.NewGuid(), ExpectedRevision: 1, RequestId: "synthetic"), default))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        ((ReadContext)context).WorkItemReads.Should().Be(0);
        editing.Command.Should().BeNull();
    }

    private sealed class Editing : IWorkItemEditingService
    {
        public WorkItemEditCommand? Command { get; private set; }
        public Task<WorkItemEditReceipt> ApplyAsync(WorkItemEditCommand command, CancellationToken ct)
        {
            Command = command;
            var result = WorkItemEditProjection.ToResult(new ProjectWorkItem { Id = command.WorkItemId, ProjectId = command.ProjectId, Revision = command.ExpectedRevision!.Value });
            return Task.FromResult(new WorkItemEditReceipt(Guid.NewGuid(), null, command.ProjectId, command.WorkItemId, command.RequestId,
                WorkItemEditContract.Hash(command), WorkItemEditContract.IntentHashVersion, command.Operation, command.ExpectedRevision.Value,
                command.ExpectedRevision.Value, false, DateTimeOffset.UnixEpoch, result));
        }
        public Task<WorkItemEditReceipt?> ReadReceiptAsync(WorkItemEditRecoveryRequest request, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Get_respects_owner_tenant_and_service_actor_boundaries()
    {
        var own = Item(); var otherOwner = Item(Guid.NewGuid()); var otherTenant = Item(tenant: Guid.NewGuid());
        var service = Service(Actor(), own, otherOwner, otherTenant);
        (await service.GetAsync(own.Id, false, default))!.Id.Should().Be(own.Id);
        (await service.GetAsync(otherOwner.Id, false, default)).Should().BeNull();
        (await service.GetAsync(otherTenant.Id, false, default)).Should().BeNull();
        (await service.GetAsync(Guid.NewGuid(), false, default)).Should().BeNull();
        var machine = Service(Actor(service: true), otherOwner, otherTenant);
        (await machine.GetAsync(otherOwner.Id, false, default))!.Id.Should().Be(otherOwner.Id);
        (await machine.GetAsync(otherTenant.Id, false, default)).Should().BeNull();
    }

    [Fact]
    public async Task Get_excludes_archived_unless_requested_and_returns_ordered_checklist()
    {
        var item = Item(); item.ArchivedAt = DateTimeOffset.UtcNow;
        item.ChecklistItems = [new() { Content = "last", SortOrder = 2 }, new() { Content = "first", SortOrder = 0 }];
        var service = Service(Actor(), item);
        (await service.GetAsync(item.Id, false, default)).Should().BeNull();
        var result = await service.GetAsync(item.Id, true, default);
        result!.ChecklistItems.Select(x => x.Content).Should().Equal("first", "last");
        result.IsArchived.Should().BeTrue();
    }

    [Fact]
    public async Task Scoped_get_requires_matching_project_authority_and_keeps_the_current_revision()
    {
        var active = Item();
        active.Revision = 7;
        var archived = Item();
        archived.ArchivedAt = DateTimeOffset.UnixEpoch;
        var otherProject = Item();
        otherProject.ProjectId = "AnotherProject";
        var otherOwner = Item(owner: Guid.NewGuid());
        var otherTenant = Item(tenant: Guid.NewGuid());
        var actor = Actor() with { AllowedProjectIds = ["ContextHub", "AnotherProject"] };
        var service = Service(actor, active, archived, otherProject, otherOwner, otherTenant);

        var result = await service.GetInProjectAsync(" contexthub ", active.Id, false, default);
        result!.ProjectId.Should().Be("ContextHub");
        result.Revision.Should().Be(7);
        (await service.GetInProjectAsync("AnotherProject", active.Id, true, default)).Should().BeNull();
        (await service.GetInProjectAsync("ContextHub", otherProject.Id, true, default)).Should().BeNull();
        (await service.GetInProjectAsync("ContextHub", otherOwner.Id, true, default)).Should().BeNull();
        (await service.GetInProjectAsync("ContextHub", otherTenant.Id, true, default)).Should().BeNull();
        (await service.GetInProjectAsync("ContextHub", Guid.NewGuid(), true, default)).Should().BeNull();
        (await Service(Actor(), otherProject).GetInProjectAsync("AnotherProject", otherProject.Id, true, default)).Should().BeNull();
        (await service.GetInProjectAsync("ContextHub", archived.Id, false, default)).Should().BeNull();
        (await service.GetInProjectAsync("ContextHub", archived.Id, true, default))!.IsArchived.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("*")]
    [InlineData("shared")]
    [InlineData("user")]
    public async Task Scoped_get_does_not_fall_back_or_use_a_non_project_scope(string? projectId)
    {
        var item = Item();
        var service = Service(Actor() with { AllowedProjectIds = [] }, item);
        (await service.GetInProjectAsync(projectId!, item.Id, true, default)).Should().BeNull();
    }

    [Fact]
    public async Task Get_requires_read_scope_before_resolving_item_visibility()
    {
        var item = Item();
        Func<Task> missingScope = () => Service(Actor() with { Scopes = [] }, item).GetAsync(item.Id, false, default);
        await missingScope.Should().ThrowAsync<UnauthorizedAccessException>();
        item.ProjectId = "Other";
        Func<Task> hiddenMissingScope = () => Service(Actor() with { Scopes = [] }, item).GetAsync(item.Id, true, default);
        await hiddenMissingScope.Should().ThrowAsync<UnauthorizedAccessException>();
        Func<Task> unknownMissingScope = () => Service(Actor() with { Scopes = [] }).GetAsync(Guid.NewGuid(), false, default);
        await unknownMissingScope.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Get_hides_disallowed_project_like_missing_item(bool serviceActor, bool archived)
    {
        var hidden = Item(serviceActor ? Guid.NewGuid() : Owner);
        hidden.ProjectId = "PrivateProject";
        hidden.Title = "Private title";
        if (archived) hidden.ArchivedAt = DateTimeOffset.UnixEpoch;
        var service = Service(Actor(serviceActor), hidden);

        (await service.GetAsync(hidden.Id, false, default)).Should().BeNull();
        (await service.GetAsync(hidden.Id, true, default)).Should().BeNull();
        (await service.GetAsync(Guid.NewGuid(), true, default)).Should().BeNull();
    }

    [Theory]
    [InlineData("contexthub", false)]
    [InlineData("SHARED", false)]
    [InlineData("user", false)]
    [InlineData("Other", true)]
    public async Task Get_preserves_existing_project_identity_and_unrestricted_grants(string projectId, bool unrestricted)
    {
        var item = Item();
        item.ProjectId = projectId;
        var actor = unrestricted ? Actor() with { AllowedProjectIds = [] } : Actor();

        (await Service(actor, item).GetAsync(item.Id, false, default))!.Id.Should().Be(item.Id);
    }

    [Fact]
    public async Task List_offset_is_after_actor_project_filters_and_has_a_stable_tie_break()
    {
        var a = Item(); a.Id = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var b = Item(); b.Id = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var hidden = Item(Guid.NewGuid()); var archived = Item(); archived.ArchivedAt = DateTimeOffset.UtcNow;
        var other = Item(); other.ProjectId = "Other";
        var service = Service(Actor(), b, hidden, archived, other, a);
        var first = await service.ListAsync(new("ContextHub", Limit: 1), default);
        var second = await service.ListAsync(new("ContextHub", Limit: 1, Offset: 1), default);
        first.Select(x => x.Id).Should().Equal(a.Id);
        second.Select(x => x.Id).Should().Equal(b.Id);
        (await service.ListAsync(new("ContextHub", Offset: 2), default)).Should().BeEmpty();
        (await service.ListAsync(new("ContextHub", Limit: 1, Offset: -1), default)).Single().Id.Should().Be(a.Id);
    }

    private sealed class Clock : IClock { public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch; }
    public class ReadContext : DispatchProxy
    {
        public DbSet<ProjectWorkItem> Items { get; set; } = null!;
        public int WorkItemReads { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != "get_ProjectWorkItems")
                throw new InvalidOperationException("Read path must not save or access unrelated sets.");

            WorkItemReads++;
            return Items;
        }
    }
    private sealed class ReadSet<T>(IEnumerable<T> items) : DbSet<T>, IQueryable<T> where T : class
    {
        public override Microsoft.EntityFrameworkCore.Metadata.IEntityType EntityType => throw new NotSupportedException();
        private readonly IQueryable<T> query = new ReadQuery<T>(items);
        Type IQueryable.ElementType => typeof(T);
        Expression IQueryable.Expression => query.Expression;
        IQueryProvider IQueryable.Provider => query.Provider;
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => query.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => query.GetEnumerator();
    }
    private sealed class ReadQuery<T> : EnumerableQuery<T>, IAsyncEnumerable<T>, IQueryable<T>
    {
        public ReadQuery(IEnumerable<T> items) : base(items) { }
        public ReadQuery(Expression expression) : base(expression) { }
        IQueryProvider IQueryable.Provider => new ReadProvider(this);
        public IAsyncEnumerator<T> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => new AsyncEnumerator<T>(this.AsEnumerable().GetEnumerator(), cancellationToken);
    }
    private sealed class ReadProvider(IQueryProvider inner) : IAsyncQueryProvider
    {
        public IQueryable CreateQuery(Expression expression) => throw new NotSupportedException();
        public IQueryable<T> CreateQuery<T>(Expression expression) => new ReadQuery<T>(expression);
        public object? Execute(Expression expression) => inner.Execute(expression);
        public T Execute<T>(Expression expression) => inner.Execute<T>(expression);
        public T ExecuteAsync<T>(Expression expression, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = typeof(T).GenericTypeArguments.Single();
            return (T)typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(type)
                .Invoke(null, [inner.Execute(expression)])!;
        }
    }
    private sealed class AsyncEnumerator<T>(IEnumerator<T> inner, CancellationToken token) : IAsyncEnumerator<T>
    {
        public T Current => inner.Current;
        public ValueTask DisposeAsync() { inner.Dispose(); return ValueTask.CompletedTask; }
        public ValueTask<bool> MoveNextAsync() { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(inner.MoveNext()); }
    }
}
