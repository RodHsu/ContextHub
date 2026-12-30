using Memory.Application;
using Microsoft.EntityFrameworkCore;

namespace Memory.Infrastructure;

internal sealed class AiProfile
{
    public Guid Tenant { get; set; }
    public Guid Owner { get; set; }
    public long Version { get; set; }
    public string Config { get; set; } = "";
    public string Cipher { get; set; } = "";
    public DateTimeOffset? Due { get; set; }
    public DateTimeOffset? LastFull { get; set; }
    public DateTimeOffset? Since { get; set; }
    public string[] Reviewed { get; set; } = [];
}

internal sealed class AiJob
{
    public Guid Id { get; set; }
    public Guid Tenant { get; set; }
    public Guid Owner { get; set; }
    public long Version { get; set; }
    public DateTimeOffset Created { get; set; }
    public DateTimeOffset Updated { get; set; }
    public DateTimeOffset? Slot { get; set; }
    public string Status { get; set; } = "Pending";
    public string Message { get; set; } = "";
    public string? Verification { get; set; }
    public int Processed { get; set; }
    public int Skipped { get; set; }
    public int Tokens { get; set; }
    public decimal? Usd { get; set; } = 0;
}

internal sealed class AiDecision
{
    public Guid Id { get; set; }
    public Guid Job { get; set; }
    public Guid Tenant { get; set; }
    public Guid Owner { get; set; }
    public DateTimeOffset Created { get; set; }
    public string Status { get; set; } = "Pending";
    public string Payload { get; set; } = "";
    public string? Receipt { get; set; }
}

internal sealed record AiPayload(PersonalAiSource[] Sources, PersonalAiSuggestion Suggestion);

public sealed partial class MemoryDbContext
{
    private static void ConfigurePersonalAi(ModelBuilder model)
    {
        var profiles = model.Entity<AiProfile>().ToTable("personal_ai_profiles");
        profiles.HasKey(x => new { x.Tenant, x.Owner });
        profiles.Property(x => x.Version).IsConcurrencyToken();
        profiles.HasIndex(x => x.Due);
        var jobs = model.Entity<AiJob>().ToTable("personal_ai_jobs");
        jobs.HasKey(x => new { x.Tenant, x.Owner, x.Id });
        jobs.Property(x => x.Status).IsConcurrencyToken();
        jobs.HasIndex(x => new { x.Tenant, x.Owner, x.Slot }).IsUnique();
        jobs.HasIndex(x => new { x.Status, x.Updated });
        var decisions = model.Entity<AiDecision>().ToTable("personal_ai_decisions");
        decisions.HasKey(x => new { x.Tenant, x.Owner, x.Id });
        decisions.Property(x => x.Status).IsConcurrencyToken();
        decisions.HasIndex(x => new { x.Tenant, x.Owner, x.Created });
    }
}
