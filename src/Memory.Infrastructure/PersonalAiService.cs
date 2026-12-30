using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Memory.Infrastructure;

public sealed partial class PersonalAiService(
    MemoryDbContext db, IRequestActorAccessor actors, ISecretProtector protector,
    IPersonalAiProvider provider, IPersonalAiKnowledge knowledge, IConfiguration configuration)
{
    private Guid Tenant => actors.Current.TenantId ?? throw new UnauthorizedAccessException();
    private Guid Owner => actors.Current.UserId ?? throw new UnauthorizedAccessException();
    private IQueryable<AiProfile> Profiles => db.Set<AiProfile>().Where(x => x.Tenant == Tenant && x.Owner == Owner);
    private IQueryable<AiJob> Jobs => db.Set<AiJob>().Where(x => x.Tenant == Tenant && x.Owner == Owner);
    private IQueryable<AiDecision> Decisions => db.Set<AiDecision>().Where(x => x.Tenant == Tenant && x.Owner == Owner);
    private string Purpose(string kind) => $"personal-ai:{Tenant:N}:{Owner:N}:{kind}";
    private string Protect(string text, string kind) => protector.ProtectForPurpose(text, Purpose(kind));
    private string Unprotect(string text, string kind) => protector.UnprotectForPurpose(text, Purpose(kind));
    private AiPayload Payload(AiDecision d) => JsonSerializer.Deserialize<AiPayload>(Unprotect(d.Payload, $"proposal:{d.Id}"))!;
    private static PersonalAiSettings Settings(AiProfile? p) => p == null ? new() : JsonSerializer.Deserialize<PersonalAiSettings>(p.Config)!;
    private static void Verify(long version, AiProfile? p)
    {
        if (version != (p?.Version ?? 0)) throw new PersonalAiException("version_conflict");
    }

    private void Authorize(PersonalAiSettings s)
    {
        var actor = actors.Current;
        ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryRead);
        if (actor.IsServiceActor || Tenant == Guid.Empty || Owner == Guid.Empty) throw new UnauthorizedAccessException();
        ActorAuthorization.EnsureProjectsAllowed(actor, s.Projects, false);
        if (s.Preferences) ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.PreferencesRead);
        if (s.Mode != "Suggest") ActorAuthorization.EnsureScopeAllowed(actor, SecurityScopes.MemoryWrite);
        if (s.Shared) ActorAuthorization.EnsureProjectAllowed(actor, ProjectContext.SharedProjectId, false);
    }

    public async Task<PersonalAiState> StateAsync(CancellationToken ct)
    {
        var s = Settings(await Profiles.AsNoTracking().SingleOrDefaultAsync(ct));
        var reports = await Jobs.AsNoTracking().OrderByDescending(x => x.Created).Take(40)
            .Select(x => new PersonalAiRun(x.Id, x.Created, x.Status, x.Message, x.Processed, x.Skipped, x.Tokens, x.Usd)).ToArrayAsync(ct);
        var rows = await Decisions.AsNoTracking().OrderByDescending(x => x.Status == "Pending").ThenByDescending(x => x.Created).Take(100).ToArrayAsync(ct);
        var proposals = new List<PersonalAiProposal>();
        foreach (var row in rows)
        {
            var data = Payload(row);
            var source = data.Sources.First(x => x.Id == data.Suggestion.Id);
            if (!ActorAuthorization.IsProjectAllowed(actors.Current, source.Project, false) ||
                source.Kind == "Preference" && !actors.Current.HasScope(SecurityScopes.PreferencesRead)) continue;
            proposals.Add(new(row.Id, row.Job, source.Project, source.Title, data.Suggestion, row.Status));
        }
        return new(s, s.Enabled ? PersonalAiSchedule.Next(s, DateTimeOffset.UtcNow) : [], reports, proposals.ToArray());
    }

    public async Task<PersonalAiState> ConfigureAsync(string operation, PersonalAiSave request, CancellationToken ct)
    {
        var s = request.Settings ?? throw new PersonalAiException("invalid_settings");
        var next = PersonalAiSchedule.Next(s, DateTimeOffset.UtcNow);
        Authorize(s);
        var profile = await Profiles.SingleOrDefaultAsync(ct);
        Verify(s.Version, profile);
        var old = Settings(profile);
        if (operation == "preview") return new(s, next, [], []);
        if (operation is not ("test" or "save")) throw new PersonalAiException("invalid_settings");
        if (string.IsNullOrWhiteSpace(configuration["ContextHub:SecretKey"])) throw new PersonalAiException("unavailable");
        var same = old.Provider == s.Provider && old.Endpoint == s.Endpoint && profile?.Cipher.Length > 0;
        var key = string.IsNullOrEmpty(request.ApiKey) ? same ? Unprotect(profile!.Cipher, "key") : null : request.ApiKey;
        s.HasKey = key != null;
        if (operation == "save" && s.Projects.Length == 0 && (s.Insights || !s.Preferences && !s.Shared))
            throw new PersonalAiException("invalid_settings");
        var connectionChanged = profile is not { Version: > 0 } || !string.IsNullOrEmpty(request.ApiKey) ||
            old.Model != s.Model || old.Provider != s.Provider || old.Endpoint != s.Endpoint ||
            !old.HasKey && s.Provider is not ("Ollama" or "LocalOpenAI");
        if (profile == null)
        {
            profile = new AiProfile { Tenant = Tenant, Owner = Owner, Config = JsonSerializer.Serialize(old) };
            db.Add(profile);
            await db.SaveChangesAsync(ct);
        }
        if (operation == "test" || connectionChanged)
        {
            await VerifyConnectionAsync(s, key, operation == "save", ct);
            if (operation == "test") return new(s, next, [], []);
        }
        profile.Cipher = key == null ? "" : Protect(key, "key");
        if (connectionChanged || old.Shared != s.Shared || old.Insights != s.Insights || old.Preferences != s.Preferences ||
            !old.Projects.SequenceEqual(s.Projects, ProjectContext.IdentityComparer))
        {
            profile.Since = profile.LastFull = null;
            profile.Reviewed = [];
        }
        await UpdateAsync(profile, s, ct);
        return await StateAsync(ct);
    }

    private async Task VerifyConnectionAsync(PersonalAiSettings s, string? key, bool reuse, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var proof = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(configuration["ContextHub:SecretKey"]!),
            JsonSerializer.SerializeToUtf8Bytes(new { Purpose = Purpose("probe"), s.Version, s.Provider, s.Model, s.Endpoint, key })));
        var expiry = now.AddMinutes(-10);
        if (reuse && await Jobs.AnyAsync(x => x.Status == "Completed" && x.Updated > expiry && x.Verification == proof, ct))
            return;
        if (await Jobs.AnyAsync(x => x.Status == "Pending" || x.Status == "Running", ct))
            throw new PersonalAiException("already_running");
        var estimate = provider.Estimate(s, []);
        var probe = new AiJob
        {
            Tenant = Tenant,
            Owner = Owner,
            Id = Guid.NewGuid(),
            Version = s.Version,
            Status = "Running",
            Created = now,
            Updated = now,
            Message = "connection_test"
        };
        if (!await FitsBudgetAsync(probe, s, estimate, ct)) throw new PersonalAiException("budget_exceeded");
        probe.Tokens = estimate.Tokens;
        probe.Usd = estimate.Usd;
        db.Add(probe);
        await db.SaveChangesAsync(ct);
        try
        {
            await EnsureRunningAsync(probe, ct);
            var reply = await provider.AnalyzeAsync(s, key, [], ct);
            probe.Status = "Completed";
            probe.Tokens = reply.Tokens;
            probe.Usd = reply.Usd;
            probe.Verification = proof;
        }
        catch (PersonalAiException e)
        {
            probe.Status = "Failed";
            probe.Message = e.Message;
            if (!e.Uncertain) { probe.Tokens = 0; probe.Usd = 0; }
            throw;
        }
        finally
        {
            probe.Updated = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    private async Task UpdateAsync(AiProfile profile, PersonalAiSettings s, CancellationToken ct)
    {
        s.Version = ++profile.Version;
        profile.Config = JsonSerializer.Serialize(s);
        profile.Due = s.Enabled ? PersonalAiSchedule.Next(s, DateTimeOffset.UtcNow)[0] : null;
        var active = await Jobs.Where(x => x.Status == "Pending" || x.Status == "Running").ToListAsync(ct);
        foreach (var job in active) job.Status = "Cancelled";
        await db.SaveChangesAsync(ct);
    }

    public async Task CommandAsync(string operation, PersonalAiCommand request, CancellationToken ct)
    {
        var p = await Profiles.SingleOrDefaultAsync(ct) ?? throw new PersonalAiException("invalid_settings");
        Verify(request.Version, p);
        var s = Settings(p);
        if (operation is "pause" or "revoke")
        {
            s.Enabled = false;
            if (operation == "revoke")
            {
                p.Cipher = "";
                s.HasKey = false;
            }
            await UpdateAsync(p, s, ct);
            return;
        }
        if (operation != "run" || request.RequestId == Guid.Empty || p.Version == 0) throw new PersonalAiException("invalid_settings");
        Authorize(s);
        if (!s.HasKey && s.Provider is not ("LocalOpenAI" or "Ollama")) throw new PersonalAiException("invalid_connection");
        if (await Jobs.AnyAsync(x => x.Id == request.RequestId, ct)) return;
        if (await Jobs.AnyAsync(x => x.Status == "Pending" || x.Status == "Running", ct)) throw new PersonalAiException("already_running");
        var now = DateTimeOffset.UtcNow;
        db.Add(new AiJob { Id = request.RequestId, Tenant = Tenant, Owner = Owner, Version = p.Version, Created = now, Updated = now });
        await db.SaveChangesAsync(ct);
    }

    public async Task DecideAsync(Guid id, string action, long version, CancellationToken ct, bool automatic = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var profile = await db.Set<AiProfile>().FromSqlInterpolated(
            $"SELECT * FROM personal_ai_profiles WHERE \"Tenant\"={Tenant} AND \"Owner\"={Owner} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(ct) ?? throw new PersonalAiException("stale_proposal");
        Verify(version, profile);
        var row = await Decisions.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new PersonalAiException("stale_proposal");
        var data = Payload(row);
        var proposal = data.Suggestion;
        if (action == "restore" && row.Status == "Applied" && row.Receipt != null)
        {
            await knowledge.RestoreAsync(Unprotect(row.Receipt, $"receipt:{id}"), ct);
            row.Status = "Restored";
        }
        else if (action == "reject" && row.Status == "Pending") row.Status = "Rejected";
        else if (action == "approve" && row.Status == "Pending" && proposal.Action != "Conflict")
        {
            if (automatic && !await Jobs.AnyAsync(x => x.Id == row.Job && x.Status == "Running" && x.Version == version, ct))
                throw new PersonalAiException("stale_proposal");
            var receipt = await knowledge.ApplyAsync(data.Sources, proposal, automatic, ct);
            row.Receipt = Protect(receipt, $"receipt:{id}");
            row.Status = "Applied";
        }
        else throw new PersonalAiException("stale_proposal");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }
}
