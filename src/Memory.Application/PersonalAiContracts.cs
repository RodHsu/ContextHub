namespace Memory.Application;

public sealed record PersonalAiSettings
{
    public long Version { get; set; }
    public string Provider { get; set; } = "OpenAI";
    public string Model { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public bool HasKey { get; set; }
    public string[] Projects { get; set; } = [];
    public bool Shared { get; set; }
    public bool Preferences { get; set; }
    public bool Insights { get; set; }
    public string Mode { get; set; } = "Suggest";
    public string TimeZone { get; set; } = "Asia/Taipei";
    public string Time { get; set; } = "03:00";
    public string Frequency { get; set; } = "Daily";
    public int[] Days { get; set; } = [];
    public int RunTokens { get; set; } = 16000;
    public int MonthTokens { get; set; } = 200000;
    public decimal? RunUsd { get; set; }
    public decimal? MonthUsd { get; set; }
    public bool Enabled { get; set; }
    public int FullScanDays { get; set; } = 30;
}
public sealed record PersonalAiSave(PersonalAiSettings Settings, string? ApiKey);
public sealed record PersonalAiCommand(long Version, Guid RequestId);
public sealed record PersonalAiState(PersonalAiSettings Settings, DateTimeOffset[] Next, PersonalAiRun[] Runs, PersonalAiProposal[] Proposals);
public sealed record PersonalAiRun(Guid Id, DateTimeOffset Created, string Status, string Message, int Processed, int Skipped, int Tokens, decimal? Usd);
public sealed record PersonalAiProposal(Guid Id, Guid RunId, string Project, string Title, PersonalAiSuggestion Suggestion, string Status);
public sealed record PersonalAiSource(Guid Id, string Kind, string Project, string Title, string Content, string Version);
public sealed record PersonalAiSuggestion(Guid Id, string Action, string Value, string Reason, Guid? TargetId = null);
public sealed record PersonalAiReply(PersonalAiSuggestion[] Suggestions, int Tokens, decimal? Usd);
public sealed record PersonalAiEstimate(int Tokens, decimal? Usd);
public sealed class PersonalAiException(string code, bool uncertain = false) : Exception(code)
{
    public bool Uncertain { get; } = uncertain;
}
public interface IPersonalAiProvider
{
    PersonalAiEstimate Estimate(PersonalAiSettings settings, PersonalAiSource[] sources);
    Task<PersonalAiReply> AnalyzeAsync(PersonalAiSettings settings, string? apiKey, PersonalAiSource[] sources, CancellationToken ct);
}
public interface IPersonalAiKnowledge
{
    Task ValidateAsync(PersonalAiSource[] sources, CancellationToken ct);
    Task<PersonalAiSource[]> ReadAsync(PersonalAiSettings settings, DateTimeOffset? since, int offset, int limit, CancellationToken ct);
    Task<string> ApplyAsync(PersonalAiSource[] sources, PersonalAiSuggestion suggestion, bool automatic, CancellationToken ct);
    Task RestoreAsync(string receipt, CancellationToken ct);
}
