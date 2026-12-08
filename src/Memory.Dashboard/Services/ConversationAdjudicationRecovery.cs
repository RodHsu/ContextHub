using Memory.Application;

namespace Memory.Dashboard.Services;

internal sealed class ConversationAdjudicationRecovery
{
    private readonly Dictionary<DashboardExportAccount, PendingConversationAdjudication> _pending = [];

    internal PendingConversationAdjudication? Read(DashboardExportAccount account) => _pending.GetValueOrDefault(account);

    internal bool TryBegin(DashboardExportAccount account, PendingConversationAdjudication pending)
        => _pending.TryAdd(account, pending);

    internal void Confirm(DashboardExportAccount account, PendingConversationAdjudication pending)
    {
        if (ReferenceEquals(Read(account), pending)) _pending.Remove(account);
    }
}

internal sealed record PendingConversationAdjudication(
    ConversationAdjudicationRequest Request,
    string EvidenceFingerprint,
    string PreviousStatus,
    string ExpectedOutcome);
