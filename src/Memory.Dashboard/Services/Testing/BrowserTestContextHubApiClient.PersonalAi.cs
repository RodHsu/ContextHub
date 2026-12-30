using Memory.Application;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private PersonalAiState _ai = new(new(), [], [], []);

    public Task<PersonalAiState> PersonalAiAsync(PersonalAiOperation operation, DashboardExportAccount account,
        CancellationToken cancellationToken, PersonalAiSave? save = null, PersonalAiCommand? command = null, Guid? proposalId = null)
    {
        if (account.SessionId is null) throw new UnauthorizedAccessException();
        var next = save is null ? [] : PersonalAiSchedule.Next(save.Settings, new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        switch (operation)
        {
            case PersonalAiOperation.Preview:
                return Task.FromResult(_ai with { Next = next });
            case PersonalAiOperation.Save:
                _ai = _ai with
                {
                    Settings = save!.Settings with { HasKey = save.ApiKey is not null || _ai.Settings.HasKey, Version = _ai.Settings.Version + 1 },
                    Next = next
                };
                break;
            case PersonalAiOperation.Pause:
            case PersonalAiOperation.Revoke:
                _ai = _ai with
                {
                    Settings = _ai.Settings with
                    {
                        HasKey = operation == PersonalAiOperation.Pause && _ai.Settings.HasKey,
                        Enabled = false,
                        Version = _ai.Settings.Version + 1
                    }
                };
                break;
            case PersonalAiOperation.Run:
                var run = new PersonalAiRun(Guid.NewGuid(), DateTimeOffset.UtcNow, "Completed", "", 2, 0, 545, 0.02m);
                _ai = _ai with
                {
                    Runs =
                    [
                        run,
                        new(Guid.NewGuid(), run.Created.AddMinutes(-1), "Failed", "provider_timeout", 0, 0, 200, 0.04m),
                        new(Guid.NewGuid(), run.Created.AddMinutes(-2), "Cancelled", "cancelled", 0, 0, 0, 0m),
                        new(Guid.NewGuid(), run.Created.AddMinutes(-3), "Completed", "connection_test", 0, 0, 30, null)
                    ],
                    Proposals =
                    [
                        new(Guid.NewGuid(), run.Id, "dashboard-test", "Example", new(Guid.NewGuid(), "Summary", "Updated", "Example reason"), "Pending"),
                        new(Guid.NewGuid(), run.Id, "shared", "Review", new(Guid.NewGuid(), "Summary", "Manual", "Example reason"), "Pending"),
                        new(Guid.NewGuid(), run.Id, "dashboard-test", "Dispute", new(Guid.NewGuid(), "Conflict", "Manual", "Example reason"), "Pending")
                    ]
                };
                break;
            case PersonalAiOperation.Approve:
            case PersonalAiOperation.Reject:
            case PersonalAiOperation.Restore:
                var status = operation switch
                {
                    PersonalAiOperation.Approve => "Applied",
                    PersonalAiOperation.Reject => "Rejected",
                    _ => "Restored"
                };
                _ai = _ai with { Proposals = _ai.Proposals.Select(p => p.Id == proposalId ? p with { Status = status } : p).ToArray() };
                break;
        }
        return Task.FromResult(_ai);
    }
}
