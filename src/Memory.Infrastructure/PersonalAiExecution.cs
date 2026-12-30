using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Infrastructure;

public sealed partial class PersonalAiService
{
    // The PostgreSQL job row is both the durable queue and the usage reservation.
    // Never replay an interrupted dispatch: its provider may already have billed it.
    public async Task<bool> ProcessAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var cutoff = now.AddMinutes(-10);
        await db.Set<AiJob>().Where(x => x.Status == "Running" && x.Updated < cutoff)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "Failed").SetProperty(x => x.Message, "interrupted"), ct);
        await ScheduleAsync(now, ct);
        db.ChangeTracker.Clear();
        var job = await ClaimAsync(now, ct);
        if (job == null) return false;
        var previous = actors.Current;
        try
        {
            await ExecuteAsync(job, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            var code = ex switch
            {
                PersonalAiException e => e.Message,
                UnauthorizedAccessException => "access_denied",
                _ => "unavailable"
            };
            await db.Set<AiJob>().Where(x => x.Tenant == job.Tenant && x.Owner == job.Owner && x.Id == job.Id && x.Status == "Running")
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, x => x.Processed > 0 ? "Partial" : "Failed")
                    .SetProperty(x => x.Message, code), ct);
        }
        finally { actors.Current = previous; }
        return true;
    }

    private async Task<AiJob?> ClaimAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var rows = await db.Set<AiJob>().FromSqlRaw("""
            SELECT * FROM personal_ai_jobs WHERE "Status" = 'Pending'
            ORDER BY "Updated", "Id" LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        var job = rows.SingleOrDefault();
        if (job != null)
        {
            job.Status = "Running";
            job.Updated = now;
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return job;
    }

    private async Task ScheduleAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var due = await db.Set<AiProfile>().FromSqlInterpolated($"""
            SELECT p.* FROM personal_ai_profiles p WHERE p."Due" <= {now}
            AND NOT EXISTS (SELECT 1 FROM personal_ai_jobs j WHERE j."Tenant" = p."Tenant" AND
                j."Owner" = p."Owner" AND j."Status" IN ('Pending','Running'))
            ORDER BY p."Due" LIMIT 16 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);
        foreach (var p in due)
        {
            db.Add(new AiJob { Id = Guid.NewGuid(), Tenant = p.Tenant, Owner = p.Owner, Version = p.Version, Created = now, Updated = now, Slot = p.Due });
            p.Due = PersonalAiSchedule.Next(Settings(p), now)[0];
        }
        if (due.Count > 0) await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task<(AiProfile Profile, ContextHubRequestActor Actor)> BindAsync(AiJob job, CancellationToken ct)
    {
        var user = await db.TenantUsers.AsNoTracking().SingleOrDefaultAsync(u => u.Id == job.Owner && u.TenantId == job.Tenant
            && u.Status == TenantUserStatus.Active && u.Tenant!.Status == TenantStatus.Active, ct)
            ?? throw new UnauthorizedAccessException();
        var profile = await db.Set<AiProfile>().AsNoTracking().SingleAsync(p => p.Tenant == job.Tenant && p.Owner == job.Owner, ct);
        Verify(job.Version, profile);
        var s = Settings(profile);
        if (job.Slot != null && !s.Enabled) throw new UnauthorizedAccessException();
        var scopes = new List<string> { SecurityScopes.MemoryRead };
        if (s.Preferences) scopes.Add(SecurityScopes.PreferencesRead);
        if (s.Mode != "Suggest") scopes.Add(SecurityScopes.MemoryWrite);
        actors.Current = await ActorAuthorization.BindMemberProjectGrantsAsync(
            new(job.Tenant, job.Owner, user.Username, user.Role, scopes, s.Projects, true), db, ct);
        Authorize(s);
        return (profile, actors.Current);
    }

    private async Task ExecuteAsync(AiJob job, CancellationToken ct)
    {
        var (p, owner) = await BindAsync(job, ct);
        actors.Current = owner;
        var s = Settings(p);
        var started = DateTimeOffset.UtcNow;
        var full = p.LastFull == null || p.LastFull.Value.AddDays(s.FullScanDays) <= started;
        var sources = await knowledge.ReadAsync(s, full ? null : p.Since, 0, 10001, ct);
        if (sources.Length > 10000) throw new PersonalAiException("scope_too_large");
        // Resume partial scans by immutable source version. Never resend earlier, paid batches just
        // because a later batch reached its budget. The version stamp includes owner and source ID.
        var reviewed = p.Reviewed.Intersect(sources.Select(x => x.Version)).ToHashSet();
        db.Attach(p);

        var auto = new List<Guid>();
        foreach (var project in sources.Where(x => !reviewed.Contains(x.Version)).GroupBy(x => x.Project))
        {
            var pending = new Queue<PersonalAiSource[]>(project.Chunk(4));
            while (pending.TryDequeue(out var batch))
            {
                var estimate = provider.Estimate(s, batch);
                var reply = await DispatchAsync(job, s, batch, estimate, ct);
                if (reply == null)
                {
                    if (batch.Length > 1)
                    {
                        foreach (var source in batch) pending.Enqueue([source]);
                        continue;
                    }
                    job.Skipped += batch.Length;
                    job.Message = "budget_exceeded";
                    continue;
                }
                foreach (var suggestion in reply.Suggestions)
                {
                    var source = batch.Single(x => x.Id == suggestion.Id);
                    var item = suggestion;
                    var related = batch.Where(x => x.Id == source.Id || x.Id == item.TargetId).ToArray();
                    var id = Guid.NewGuid();
                    db.Add(new AiDecision
                    {
                        Id = id,
                        Job = job.Id,
                        Tenant = Tenant,
                        Owner = Owner,
                        Created = DateTimeOffset.UtcNow,
                        Payload = Protect(JsonSerializer.Serialize(new AiPayload(related, item)), $"proposal:{id}")
                    });
                    if (source.Kind == "Memory" && !ProjectContext.IsShared(source.Project) &&
                        (s.Mode != "Suggest" && item.Action is "Summary" or "Tags"
                        || s.Mode == "Auto" && item.Action is "Archive" or "Merge")) auto.Add(id);
                }
                job.Processed += batch.Length;
                reviewed.UnionWith(batch.Select(x => x.Version));
                p.Reviewed = reviewed.ToArray();
                job.Updated = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
            }
        }

        foreach (var id in auto)
        {
            db.ChangeTracker.Clear();
            actors.Current = (await BindAsync(job, ct)).Actor;
            try { await DecideAsync(id, "approve", job.Version, ct, automatic: true); }
            catch (Exception ex) when (ex is PersonalAiException or InvalidOperationException or DbUpdateConcurrencyException)
            {
                job.Message = "review_required";
            }
        }
        db.ChangeTracker.Clear();
        actors.Current = (await BindAsync(job, ct)).Actor;
        var current = await Jobs.SingleAsync(x => x.Id == job.Id, ct);
        if (current.Status != "Running") return;
        if (job.Skipped == 0)
        {
            var profile = await Profiles.SingleAsync(ct);
            Verify(job.Version, profile);
            profile.Since = started;
            if (full) profile.LastFull = started;
            profile.Reviewed = [];
        }
        current.Skipped = job.Skipped;
        current.Message = job.Message;
        current.Updated = DateTimeOffset.UtcNow;
        current.Status = job.Skipped == 0 ? "Completed" : "Partial";
        await db.SaveChangesAsync(ct);
    }

    private async Task EnsureRunningAsync(AiJob job, CancellationToken ct)
    {
        if (!await Jobs.AnyAsync(x => x.Id == job.Id && x.Status == "Running" &&
            db.Set<AiProfile>().Any(p => p.Tenant == x.Tenant && p.Owner == x.Owner && p.Version == x.Version), ct))
            throw new PersonalAiException("version_conflict");
    }

    private async Task<bool> FitsBudgetAsync(AiJob job, PersonalAiSettings s,
        PersonalAiEstimate estimate, CancellationToken ct)
    {
        var month = new DateTimeOffset(job.Created.Year, job.Created.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var others = await Jobs.AsNoTracking().Where(x => x.Created >= month && x.Id != job.Id)
            .Select(x => new { x.Tokens, x.Usd }).ToArrayAsync(ct);
        return PersonalAiSchedule.CanReserve(s, estimate, job.Tokens, others.Sum(x => (long)x.Tokens) + job.Tokens, job.Usd,
            others.Any(x => x.Usd == null) ? null : others.Sum(x => x.Usd) + job.Usd);
    }

    private async Task<PersonalAiReply?> DispatchAsync(AiJob job, PersonalAiSettings s, PersonalAiSource[] batch,
        PersonalAiEstimate estimate, CancellationToken ct)
    {
        if (!await FitsBudgetAsync(job, s, estimate, ct)) return null;
        var beforeTokens = job.Tokens;
        var beforeUsd = job.Usd;
        for (var attempt = 0; ; attempt++)
        {
            var (profile, owner) = await BindAsync(job, ct);
            actors.Current = owner;
            await knowledge.ValidateAsync(batch, ct);
            var key = profile.Cipher.Length == 0 ? null : Unprotect(profile.Cipher, "key");
            await EnsureRunningAsync(job, ct);
            job.Tokens += estimate.Tokens;
            job.Usd += estimate.Usd;
            job.Updated = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            try
            {
                await EnsureRunningAsync(job, ct);
                var reply = await provider.AnalyzeAsync(s, key, batch, ct);
                job.Tokens = checked(beforeTokens + reply.Tokens);
                job.Usd = beforeUsd + reply.Usd;
                return reply;
            }
            catch (PersonalAiException ex) when (!ex.Uncertain)
            {
                job.Tokens = beforeTokens;
                job.Usd = beforeUsd;
                await db.SaveChangesAsync(ct);
                if (ex.Message != "rate_limited" || attempt > 0) throw;
                await Task.Delay(TimeSpan.FromSeconds(3), ct);
            }
        }
    }
}
