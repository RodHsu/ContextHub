using System.Net;
using Memory.Application;

namespace Memory.Dashboard.Services.Testing;

internal sealed partial class BrowserTestContextHubApiClient
{
    private const string EditReadbackProject = "dashboard-test";
    private static readonly Guid EditReadbackMemoryId = Guid.Parse("78127b00-bd69-4a10-ae11-23e58ace3801");
    private DashboardExportAccount? _editReadbackAccount;
    private MemoryDocument? _editReadbackDocument;
    private MemoryEditCommand? _editReadbackConflict;
    private int _editReadbackWriteAttempts;
    private int _editReadbackDetailRequestsAfterCommit;

    private bool IsMemoryEditReadbackFixture => IsFixtureEnabled("memoryEditReadback");
    private MemoryDocument MemoryEditFixtureDocument => _editReadbackDocument ??= CreateMemory(
        0, "memory-readback-fixture", "MEMORY-READBACK-FIXTURE", "Synthetic memory edit only", false) with
    {
        Id = EditReadbackMemoryId,
        ProjectId = EditReadbackProject,
        Version = 4,
        Content = "Original synthetic memory body before the conflict."
    };

    private MemoryDocument ReadMemoryEditFixture(Guid id, string projectId, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (id != EditReadbackMemoryId || !ProjectContext.Matches(projectId, EditReadbackProject) || account is null ||
            (_editReadbackAccount is not null && _editReadbackAccount != account))
        {
            throw new UnauthorizedAccessException("The synthetic memory edit is not available under that account and project.");
        }

        _editReadbackAccount ??= account;
        return MemoryEditFixtureDocument;
    }

    private MemoryDocument ReadMemoryEditFixtureDetails(Guid id, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        var document = ReadMemoryEditFixture(id, EditReadbackProject, account, cancellationToken);
        if (document.Version < 6) return document;
        if (_editReadbackWriteAttempts != 2)
        {
            throw new InvalidOperationException("Only the conflict and the single explicit write after adoption are expected.");
        }

        if (++_editReadbackDetailRequestsAfterCommit == 1)
        {
            throw new HttpRequestException("Synthetic detail read failed after a confirmed write.", null, HttpStatusCode.ServiceUnavailable);
        }

        return document;
    }

    private MemoryEditReceipt ApplyMemoryEditFixture(MemoryEditCommand command, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        var document = ReadMemoryEditFixture(command.MemoryId, command.ProjectId, account, cancellationToken);
        if (++_editReadbackWriteAttempts == 1 && document.Version == 4 && command.ExpectedVersion == 4)
        {
            _editReadbackConflict = command;
            _editReadbackDocument = document with
            {
                Version = 5,
                Content = "Newer synthetic comparison body from another edit."
            };
            throw new SafeEditConflictException(SafeEditConflictCodes.StaleReadVersion, 5);
        }

        if (_editReadbackWriteAttempts != 2 || _editReadbackConflict is not { } conflict || document.Version != 5 ||
            command.ExpectedVersion != 5 || command.RequestId == conflict.RequestId ||
            string.IsNullOrWhiteSpace(command.Patch.Content) || command.Patch.Content != conflict.Patch.Content)
        {
            throw new InvalidOperationException("Adopt the fresh version and submit the preserved draft once.");
        }

        _editReadbackDocument = document with
        {
            Version = 6,
            Content = command.Patch.Content,
            UpdatedAt = DomainLoadDate
        };

        return new(Guid.NewGuid(), EditReadbackProject, document.Id, command.RequestId, MemoryEditContract.Hash(command),
            MemoryEditContract.IntentHashVersion, 5, 6, Guid.NewGuid(), DomainLoadDate);
    }
}
