using System.Data.Common;
using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using ModelContextProtocol.Server;

internal sealed class QueryCount : DbCommandInterceptor
{
    public int Count { get; private set; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Count++;
        return ValueTask.FromResult(result);
    }
}

internal sealed record Row(string Key, string Label, string Value);
internal sealed record Projection(Row[] Rows);

internal sealed class Reads(MemoryDbContext db, ContextHubRequestActor actor, Guid discussion)
{
    internal static readonly string[] Cases = ["history", "tasks", "dashboard"];

    public async Task<Projection> Read(string scenario)
    {
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        foreach (var project in new[] { "host", "peer" })
            ActorAuthorization.EnsureProjectAllowed(actor, project, false);

        if (scenario == "history")
        {
            var service = new ProjectDiscussionService(db, new Clock(), new RequestActorAccessor { Current = actor });
            var page = await service.GetPageAsync(discussion, "peer", new(15), default)
                ?? throw new UnauthorizedAccessException();
            return new(page.Messages.Select(m => new Row(m.Id.ToString(), m.SenderProjectId, m.Content)).ToArray());
        }

        var visible = db.ProjectWorkItems.AsNoTracking().Where(w => w.TenantId == actor.TenantId
            && w.OwnerUserId == actor.UserId && w.ArchivedAt == null && (w.ProjectId == "host" || w.ProjectId == "peer"));
        if (scenario == "tasks")
        {
            var items = await visible.OrderByDescending(w => w.UpdatedAt).ThenBy(w => w.Id).Take(40)
                .Select(w => new { w.Id, w.ProjectId, w.Title }).ToArrayAsync();
            return new(items.Select(w => new Row(w.Id.ToString(), w.ProjectId, w.Title)).ToArray());
        }
        if (scenario == "dashboard")
        {
            var groups = await visible.GroupBy(w => new { w.ProjectId, w.Status })
                .Select(g => new { g.Key.ProjectId, g.Key.Status, Count = g.Count() })
                .OrderBy(g => g.ProjectId).ThenBy(g => g.Status).ToArrayAsync();
            return new(groups.Select(g => new Row(g.ProjectId, g.Status.ToString(), g.Count.ToString())).ToArray());
        }
        throw new ArgumentException("Unknown projection.");
    }

    [McpServerTool(UseStructuredContent = true)]
    public static Task<Projection> read_projection(Reads reads, string scenario) => reads.Read(scenario);

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }
}
