using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Memory.Application;
using Memory.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Memory.Dashboard.Services;

public interface IContextHubApiClient : IWorkItemEditingApi, IMemoryEditingApi
{
    Task<PersonalAiState> PersonalAiAsync(PersonalAiOperation operation, DashboardExportAccount account,
        CancellationToken cancellationToken, PersonalAiSave? save = null, PersonalAiCommand? command = null, Guid? proposalId = null)
        => Task.FromException<PersonalAiState>(new NotSupportedException());
    Task<SystemStatusResult> GetStatusAsync(CancellationToken cancellationToken);
    Task<DashboardOverviewResult> GetOverviewAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<ConversationAdjudicationReviewPage> GetConversationAdjudicationPageAsync(string projectId, int offset,
        string? expectedInventoryToken, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<ConversationAdjudicationReviewPage>(new NotSupportedException());
    Task<ConversationAdjudicationReceipt> ApplyConversationAdjudicationAsync(ConversationAdjudicationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<ConversationAdjudicationReceipt>(new NotSupportedException());
    Task<ConversationAdjudicationReceiptLookupResult> ReadConversationAdjudicationReceiptAsync(ConversationAdjudicationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<ConversationAdjudicationReceiptLookupResult>(new NotSupportedException());
    Task<DashboardRuntimeResult> GetRuntimeAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<DashboardMonitoringResult> GetMonitoringAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<CacheMetricsWindowResult?> GetCacheMetricsAsync(string period, CancellationToken cancellationToken, DashboardExportAccount? account = null,
        bool preserveFailureStatusCode = false)
        => Task.FromResult<CacheMetricsWindowResult?>(null);
    Task<DashboardGraphRefreshStatus?> GetGraphRefreshStatusAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null,
        bool preserveFailureStatusCode = false)
        => Task.FromResult<DashboardGraphRefreshStatus?>(null);
    Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, CancellationToken cancellationToken);
    Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ManagedFileUsageResult?> GetManagedFileUsageAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileUsageResult?>(null);
    Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, CancellationToken cancellationToken);
    Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken);
    Task<ManagedFileMetadataPage?> GetManagedFilePageAsync(string projectId, int limit, int offset, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileMetadataPage?>(null);
    Task<ManagedFileMetadataPage?> GetManagedFilePageAsync(string projectId, int limit, int offset, DashboardExportAccount account,
        CancellationToken cancellationToken);
    Task<ManagedFileMetadataPage?> SearchFileMetadataPageAsync(string projectId, string name, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken = default)
        => Task.FromResult<ManagedFileMetadataPage?>(null);
    Task<ManagedFileDlpSummary?> GetManagedFileDlpSummaryAsync(string projectId, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileDlpSummary?>(null);
    Task<ManagedFileDlpSummary?> GetManagedFileDlpSummaryAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken);
    Task<ManagedFileInventoryResult?> GetManagedFileMetadataAsync(string projectId, Guid fileId, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileInventoryResult?>(null);
    Task<ManagedFileInventoryResult?> GetManagedFileMetadataAsync(string projectId, Guid fileId, DashboardExportAccount account,
        CancellationToken cancellationToken);
    Task<ManagedFileMetadataPage?> GetManagedFileVersionsAsync(string projectId, Guid fileId, int limit, int offset, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileMetadataPage?>(null);
    Task<ManagedFileMetadataPage?> GetManagedFileVersionsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ManagedFileInventoryResult?> GetManagedFileVersionAsync(string projectId, Guid fileId, Guid versionId, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileInventoryResult?>(null);
    Task<ManagedFileInventoryResult?> GetManagedFileVersionAsync(string projectId, Guid fileId, Guid versionId,
        DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ManagedFileQuarantineReviewResult?> GetManagedFileQuarantineReviewAsync(string projectId, Guid fileId, Guid versionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileQuarantineReviewResult?>(null);
    Task<ManagedFileSecurityFindingsPage?> GetManagedFileSecurityFindingsAsync(string projectId, Guid fileId, Guid versionId,
        long classificationRevision, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileSecurityFindingsPage?>(null);
    Task<ManagedFileParentPage?> GetManagedFileParentsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileParentPage?>(null);
    Task<ManagedFileCanonicalTagPage?> GetManagedFileCanonicalTagsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileCanonicalTagPage?>(null);
    Task<ManagedFileCanonicalTagCandidatesResult?> GetManagedFileCanonicalTagCandidatesAsync(string projectId, Guid fileId,
        string? search, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileCanonicalTagCandidatesResult?>(null);
    Task<ManagedFileCanonicalTagAssignmentReceipt> AssignManagedFileCanonicalTagAsync(ManagedFileCanonicalTagAssignmentRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<ManagedFileCanonicalTagAssignmentReceipt>(new NotSupportedException());
    Task<MemoryCanonicalTagBindingsResult?> GetMemoryCanonicalTagBindingsAsync(MemoryCanonicalTagTargetKind kind, string projectId,
        Guid targetId, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<MemoryCanonicalTagBindingsResult?>(null);
    Task<MemoryCanonicalTagCandidatesResult?> GetMemoryCanonicalTagCandidatesAsync(MemoryCanonicalTagTargetKind kind, string projectId,
        Guid targetId, string? search, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<MemoryCanonicalTagCandidatesResult?>(null);
    Task<MemoryCanonicalTagAssignmentReceipt> AssignMemoryCanonicalTagAsync(MemoryCanonicalTagTargetKind kind,
        MemoryCanonicalTagAssignmentRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<MemoryCanonicalTagAssignmentReceipt>(new NotSupportedException());
    Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<SecretSummary> CreateSecretWithPasswordAsync(string projectId, string name, SecretKind kind, string password,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<SecretSummary>(new NotSupportedException());
    Task<SecretVersionResult> UploadInitialSecretVersionAsync(string projectId, Guid secretId, long expectedRevision,
        string password, string requestId, ReadOnlyMemory<byte> material, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<SecretVersionResult>(new NotSupportedException());
    Task<PersonalTotpSetup> StartPersonalTotpAsync(string password, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<PersonalTotpSetup>(new NotSupportedException());
    Task<PersonalTotpCompletion> ConfirmPersonalTotpAsync(Guid factorId, string code, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<PersonalTotpCompletion>(new NotSupportedException());
    Task<PersonalWebAuthnOptions> StartPersonalWebAuthnAsync(
        string password, WebAuthnCredentialKind kind, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<PersonalWebAuthnOptions>(new NotSupportedException());
    Task<PersonalWebAuthnOptions> StartPersonalWebAuthnWithTotpAsync(
        string code, WebAuthnCredentialKind kind, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<PersonalWebAuthnOptions>(new NotSupportedException());
    Task<PersonalWebAuthnCompletion> CompletePersonalWebAuthnAsync(
        Guid ceremonyId, JsonElement credential, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<PersonalWebAuthnCompletion>(new NotSupportedException());
    Task<PersonalWebAuthnOptions> StartPersonalRecoveryCodeRotationAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<PersonalWebAuthnOptions>(new NotSupportedException());
    Task<PersonalRecoveryCodeRotationResult> CompletePersonalRecoveryCodeRotationAsync(
        Guid ceremonyId, JsonElement credential, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<PersonalRecoveryCodeRotationResult>(new NotSupportedException());
    Task<PersonalMfaStatus?> GetPersonalMfaStatusAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<PersonalMfaStatus?>(null);
    Task<SecretManagementExpiry?> GetSecretManagementExpiryAsync(string projectId, Guid secretId, DashboardExportAccount account, CancellationToken ct)
        => Task.FromResult<SecretManagementExpiry?>(null);
    Task<SecretManagementExpiry?> GetSecretManagementExpiryAsync(string projectId, Guid secretId, CancellationToken ct)
        => Task.FromResult<SecretManagementExpiry?>(null);
    Task<SecretManagementLeasePage?> GetSecretManagementLeasesAsync(string projectId, Guid secretId, int limit, int offset, DashboardExportAccount account, CancellationToken ct)
        => Task.FromResult<SecretManagementLeasePage?>(null);
    Task<SecretManagementLeasePage?> GetSecretManagementLeasesAsync(string projectId, Guid secretId, int limit, int offset, CancellationToken ct)
        => Task.FromResult<SecretManagementLeasePage?>(null);
    Task<SecretManagementHistoryPage?> GetSecretManagementHistoryAsync(string projectId, Guid secretId, int limit, int offset, DashboardExportAccount account, CancellationToken ct)
        => Task.FromResult<SecretManagementHistoryPage?>(null);
    Task<SecretManagementHistoryPage?> GetSecretManagementHistoryAsync(string projectId, Guid secretId, int limit, int offset, CancellationToken ct)
        => Task.FromResult<SecretManagementHistoryPage?>(null);
    Task<ManagedFileContentMetadata?> ReadFileContentMetadataAsync(string projectId, Guid fileId, Guid versionId, string purpose, DashboardExportAccount account, CancellationToken ct)
        => Task.FromResult<ManagedFileContentMetadata?>(null);
    Task<ManagedFileContentMetadata?> ReadFileReuseSourceAsync(string projectId, Guid fileId, Guid versionId, string purpose,
        DashboardExportAccount account, CancellationToken ct)
        => Task.FromException<ManagedFileContentMetadata?>(new NotSupportedException());
    Task<ManagedFileReuseReceipt> ConfirmManagedFileReuseAsync(ConfirmManagedFileReuseRequest request, DashboardExportAccount account, CancellationToken ct)
        => Task.FromException<ManagedFileReuseReceipt>(new NotSupportedException());
    Task<FileDeleteResult> RequestManagedFileDeleteAsync(FileDeleteRequest request, DashboardExportAccount account, CancellationToken ct = default)
        => Task.FromException<FileDeleteResult>(new NotSupportedException());
    Task<ManagedFileAuditPage?> ReadFileAuditAsync(string projectId, Guid fileId, Guid versionId, int limit, int offset, DashboardExportAccount account, CancellationToken ct)
        => Task.FromResult<ManagedFileAuditPage?>(null);
    Task<CanonicalTagRegistryPage?> GetCanonicalTagRegistryAsync(string projectId, string search, CanonicalTagStatus? status, int offset, int limit, CancellationToken cancellationToken)
        => Task.FromResult<CanonicalTagRegistryPage?>(null);
    Task<CanonicalTagRegistryPage?> GetBoundCanonicalTagRegistryAsync(string projectId, string search, CanonicalTagStatus? status,
        int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagRegistryPage?>(new NotSupportedException());
    Task<CanonicalTagLifecyclePreviewResult?> PreviewCanonicalTagLifecycleAsync(string projectId, Guid definitionId, long expectedRevision,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagLifecyclePreviewResult?>(new NotSupportedException());
    Task<CanonicalTagLifecycleResult> ApplyCanonicalTagLifecycleAsync(string projectId, CanonicalTagLifecycleRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagLifecycleResult>(new NotSupportedException());
    Task<IReadOnlyList<CanonicalTagQualityWindow>?> GetCanonicalTagQualityAsync(string projectId, int days, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>(null);
    Task<IReadOnlyList<CanonicalTagQualityWindow>?> GetBoundCanonicalTagQualityAsync(string projectId, int days,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<CanonicalTagQualityWindow>?>(null);
    Task<CanonicalTagMergePreview?> GetCanonicalTagMergePreviewAsync(string projectId, Guid sourceId, Guid targetId, CancellationToken cancellationToken)
        => Task.FromResult<CanonicalTagMergePreview?>(null);
    Task<CanonicalTagMergePreview?> GetBoundCanonicalTagMergePreviewAsync(string projectId, Guid sourceId, Guid targetId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagMergePreview?>(new NotSupportedException());
    Task<CanonicalTagMergeConfirmationResult> ConfirmCanonicalTagMergeAsync(string projectId, ConfirmCanonicalTagMergeRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagMergeConfirmationResult>(new NotSupportedException());
    Task<CanonicalTagSplitPreview> PreviewCanonicalTagSplitAsync(string projectId, Guid sourceId, IReadOnlyList<string> candidateResourceIds,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagSplitPreview>(new NotSupportedException());
    Task<CanonicalTagSplitReview> ReviewCanonicalTagSplitAsync(string projectId, Guid proposalId, Guid targetId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagSplitReview>(new NotSupportedException());
    Task<CanonicalTagSplitConfirmationResult> ConfirmCanonicalTagSplitAsync(string projectId, ConfirmCanonicalTagSplitRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<CanonicalTagSplitConfirmationResult>(new NotSupportedException());
    Task<EffectiveRightsResult> GetEffectiveRightsAsync(string projectId, IReadOnlyList<string> rights, string? resourceType, string? resourceId, CancellationToken cancellationToken);
    Task<EffectiveRightsResult> GetEffectiveRightsAsync(string projectId, IReadOnlyList<string> rights, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken);
    Task<EffectiveRightsResult?> GetCurrentProjectRightsAsync(string projectId, IReadOnlyList<string> rights,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<EffectiveRightsResult?>(null);
    Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(StepUpOperationClass operation, string purpose, string? resourceType, string? resourceId, CancellationToken cancellationToken);
    Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(StepUpOperationClass operation, string purpose, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken);
    Task<PagedResult<MemoryListItemResult>> GetMemoriesAsync(MemoryListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<IReadOnlyList<ConversationCheckpointSearchResult>> SearchConversationCheckpointsAsync(ConversationCheckpointSearchRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<IReadOnlyList<ChatGptProposalResult>> GetChatGptProposalsAsync(ChatGptProposalListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<ChatGptProposalResult> ApproveChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<ChatGptProposalResult> RejectChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, CancellationToken cancellationToken);
    Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(string? query, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(string? query, int limit, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(bool includeInactive, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(
        bool includeInactive, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ProjectInformationResult?> GetProjectInformationAsync(string projectId, CancellationToken cancellationToken);
    Task<ProjectInformationResult?> GetProjectInformationAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ProjectWorkItemCounts?> GetProjectWorkItemCountsAsync(string projectId, CancellationToken cancellationToken)
        => Task.FromResult<ProjectWorkItemCounts?>(null);
    Task<ProjectWorkItemCounts?> GetProjectWorkItemCountsAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ProjectWorkItemCounts?>(null);
    Task<ProjectInformationResult> UpsertProjectInformationAsync(ProjectInformationUpdateRequest request, CancellationToken cancellationToken);
    Task<ProjectInformationResult> UpsertProjectInformationAsync(
        ProjectInformationUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ProjectInformationResult> UpdateProjectLifecycleAsync(ProjectLifecycleUpdateRequest request, CancellationToken cancellationToken);
    Task<ProjectInformationResult> UpdateProjectLifecycleAsync(
        ProjectLifecycleUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ProjectHierarchyResult> GetProjectChildrenAsync(string parentProjectId, CancellationToken cancellationToken);
    Task<ProjectHierarchyResult> GetProjectChildrenAsync(
        string parentProjectId, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<ProjectHierarchyResult> SetProjectChildrenAsync(ProjectHierarchySetChildrenRequest request, CancellationToken cancellationToken);
    Task<ProjectHierarchyResult> SetProjectChildrenAsync(
        ProjectHierarchySetChildrenRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsAsync(DiscussionThreadListRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsAsync(DiscussionThreadListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<DiscussionThreadDetailResult?> GetDiscussionThreadAsync(Guid threadId, string readerProjectId, CancellationToken cancellationToken);
    Task<DiscussionThreadDetailResult?> GetDiscussionThreadAsync(Guid threadId, string readerProjectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<DiscussionThreadResult?> CloseDiscussionThreadAsync(Guid threadId, CancellationToken cancellationToken);
    Task<DiscussionThreadResult?> CloseDiscussionThreadAsync(Guid threadId, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<DiscussionThreadResult?> SetDiscussionThreadArchivedAsync(Guid threadId, bool archived, CancellationToken cancellationToken);
    Task<DiscussionThreadResult?> SetDiscussionThreadArchivedAsync(Guid threadId, bool archived, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<DiscussionThreadResult?> AdvanceDiscussionThreadReadCursorAsync(Guid threadId, string readerProjectId, Guid lastReadMessageId, CancellationToken cancellationToken);
    Task<DiscussionThreadResult?> AdvanceDiscussionThreadReadCursorAsync(Guid threadId, string readerProjectId, Guid lastReadMessageId, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<DiscussionThreadDetailResult> CreateDiscussionThreadAsync(DiscussionThreadCreateRequest request, CancellationToken cancellationToken);
    Task<DiscussionThreadDetailResult> CreateDiscussionThreadAsync(DiscussionThreadCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<DiscussionMessageResult> CreateDiscussionMessageAsync(DiscussionMessageCreateRequest request, CancellationToken cancellationToken);
    Task<DiscussionMessageResult> CreateDiscussionMessageAsync(DiscussionMessageCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(ProjectWorkItemListRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(
        ProjectWorkItemListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<IReadOnlyList<ProjectWorkItemResult>>(new NotSupportedException("Account-bound work item listing is unavailable."));
    Task<AgentExecutionDashboardResult> GetAgentExecutionDashboardAsync(string projectId, CancellationToken cancellationToken);
    Task<AgentExecutionDashboardResult> GetAgentExecutionDashboardAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAgentExecutionDashboardAsync(projectId, cancellationToken);
    Task<IReadOnlyList<AgentExecutionResult>> GetAgentExecutionsAsync(AgentExecutionListRequest request, CancellationToken cancellationToken);
    Task<AgentExecutionResult?> GetAgentExecutionAsync(Guid executionId, CancellationToken cancellationToken);
    Task<AgentExecutionResult?> GetAgentExecutionAsync(Guid executionId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAgentExecutionAsync(executionId, cancellationToken);
    Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(ProjectWorkItemCreateRequest request, CancellationToken cancellationToken);
    Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(
        ProjectWorkItemCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<ProjectWorkItemResult>(new NotSupportedException("Account-bound work item creation is unavailable."));
    Task<ProjectWorkItemResult> UpdateProjectWorkItemAsync(ProjectWorkItemUpdateRequest request, CancellationToken cancellationToken);
    Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, CancellationToken cancellationToken);
    Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<PagedResult<MemoryRevisionResult>?> GetMemoryRevisionsAsync(string projectId, Guid memoryId, int page, int pageSize, CancellationToken cancellationToken);
    Task<MemoryRevisionBodyResult?> GetMemoryRevisionAsync(string projectId, Guid memoryId, Guid revisionId, CancellationToken cancellationToken);
    Task<MemoryTransferDownloadResult> ExportMemoriesAsync(MemoryExportRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserPreferenceResult>> ExportPreferencesAsync(int limit, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<MemoryImportPreviewResult> PreviewMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken);
    Task<MemoryImportApplyResult> ApplyMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserPreferenceResult>> GetPreferencesAsync(UserPreferenceKind? kind, bool includeArchived, int limit, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false);
    Task<UserPreferenceResult> UpsertPreferenceAsync(UserPreferenceUpsertRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false);
    Task<UserPreferenceResult> ArchivePreferenceAsync(Guid id, bool archived, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false);
    Task<IReadOnlyList<LogEntryResult>> SearchLogsAsync(LogQueryRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<LogEntryResult?> GetLogAsync(long id, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<PagedResult<JobListItemResult>> GetJobsAsync(JobListRequest request, CancellationToken cancellationToken);
    Task<PagedResult<JobListItemResult>> GetJobsAsync(JobListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetJobsAsync(request, cancellationToken);
    Task<JobResult> GetJobAsync(Guid id, DashboardExportAccount? account, CancellationToken cancellationToken);
    Task<EnqueueReindexResult> EnqueueReindexAsync(EnqueueReindexRequest request, CancellationToken cancellationToken);
    Task<EnqueueReindexResult> EnqueueReindexAsync(EnqueueReindexRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => EnqueueReindexAsync(request, cancellationToken);
    Task<EnqueueSummaryRefreshResult> EnqueueSummaryRefreshAsync(EnqueueSummaryRefreshRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<MaintenanceStatusResult> GetMaintenanceStatusAsync(CancellationToken cancellationToken);
    Task<MaintenanceStatusResult> GetMaintenanceStatusAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMaintenanceStatusAsync(cancellationToken);
    Task<MaintenanceStatusResult> ScheduleMaintenanceAsync(MaintenanceWindowRequest request, CancellationToken cancellationToken);
    Task<MaintenanceStatusResult> ScheduleMaintenanceAsync(MaintenanceWindowRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => ScheduleMaintenanceAsync(request, cancellationToken);
    Task<MaintenanceStatusResult> StartMaintenanceDrainAsync(Guid? runId, CancellationToken cancellationToken);
    Task<MaintenanceStatusResult> StartMaintenanceDrainAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => StartMaintenanceDrainAsync(runId, cancellationToken);
    Task<MaintenanceStatusResult> StartMaintenanceAsync(Guid? runId, CancellationToken cancellationToken);
    Task<MaintenanceStatusResult> StartMaintenanceAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => StartMaintenanceAsync(runId, cancellationToken);
    Task<MaintenanceStatusResult> CompleteMaintenanceAsync(Guid? runId, CancellationToken cancellationToken);
    Task<MaintenanceStatusResult> CompleteMaintenanceAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => CompleteMaintenanceAsync(runId, cancellationToken);
    Task<MaintenanceStatusResult> CancelMaintenanceAsync(Guid? runId, CancellationToken cancellationToken);
    Task<MaintenanceStatusResult> CancelMaintenanceAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => CancelMaintenanceAsync(runId, cancellationToken);
    Task<IReadOnlyList<MaintenanceRunResult>> GetMaintenanceRunsAsync(int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaintenanceRunResult>> GetMaintenanceRunsAsync(int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMaintenanceRunsAsync(limit, cancellationToken);
    Task<MemoryDataRetentionRunResult> RunMemoryDataRetentionAsync(MemoryDataRetentionRunRequest request, CancellationToken cancellationToken);
    Task<MemoryDataRetentionRunResult> RunMemoryDataRetentionAsync(MemoryDataRetentionRunRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => RunMemoryDataRetentionAsync(request, cancellationToken);
    Task<IReadOnlyList<SourceConnectionResult>> GetSourcesAsync(SourceListRequest request, CancellationToken cancellationToken);
    Task<SourceConnectionResult> CreateSourceAsync(SourceConnectionCreateRequest request, CancellationToken cancellationToken);
    Task<SourceConnectionResult> UpdateSourceAsync(SourceConnectionUpdateRequest request, CancellationToken cancellationToken);
    Task<EnqueueSourceSyncResult> SyncSourceAsync(Guid id, SourceSyncRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<SourceSyncRunResult>> GetSourceRunsAsync(Guid id, string? projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<GovernanceFindingResult>> GetGovernanceFindingsAsync(GovernanceFindingListRequest request, CancellationToken cancellationToken);
    Task<GovernanceAnalyzeResult> AnalyzeGovernanceAsync(GovernanceAnalyzeRequest request, CancellationToken cancellationToken);
    Task<GovernanceFindingResult> AcceptGovernanceFindingAsync(Guid id, CancellationToken cancellationToken);
    Task<GovernanceFindingResult> DismissGovernanceFindingAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<EvaluationSuiteResult>> GetEvaluationSuitesAsync(string projectId, CancellationToken cancellationToken);
    Task<EvaluationSuiteResult> CreateEvaluationSuiteAsync(EvaluationSuiteCreateRequest request, CancellationToken cancellationToken);
    Task<EvaluationRunResult> RunEvaluationAsync(EvaluationRunRequest request, CancellationToken cancellationToken);
    Task<EvaluationRunResult?> GetEvaluationRunAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<SuggestedActionResult>> GetSuggestedActionsAsync(SuggestedActionListRequest request, CancellationToken cancellationToken);
    Task<SuggestedActionMutationResult> AcceptSuggestedActionAsync(Guid id, CancellationToken cancellationToken);
    Task<SuggestedActionResult> DismissSuggestedActionAsync(Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<TenantResult>> GetTenantsAsync(bool includeArchived, int limit, CancellationToken cancellationToken);
    Task<TenantResult> CreateTenantAsync(TenantCreateRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<TenantUserResult>> GetTenantUsersAsync(Guid tenantId, bool includeArchived, CancellationToken cancellationToken);
    Task<TenantUserResult> CreateTenantUserAsync(TenantUserCreateRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<TenantProjectGrantResult>> GetTenantProjectGrantsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<TenantProjectGrantResult> UpsertTenantProjectGrantAsync(TenantProjectGrantUpsertRequest request, CancellationToken cancellationToken);
    Task<IReadOnlyList<ApiTokenResult>> GetApiTokensAsync(Guid tenantId, bool includeRevoked, CancellationToken cancellationToken);
    Task<ApiTokenCreatedResult> CreateApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken);
    Task<ApiTokenResult> UpdateApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken);
    Task<ApiTokenCreatedResult> RegenerateApiTokenAsync(Guid tokenId, CancellationToken cancellationToken);
    Task<ApiTokenResult> RevokeApiTokenAsync(Guid tokenId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SecurityAuditEventResult>> GetSecurityAuditEventsAsync(Guid? tenantId, int limit, CancellationToken cancellationToken);
    Task<CurrentUserResult> GetCurrentUserAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ApiTokenResult>> GetMyApiTokensAsync(bool includeRevoked, CancellationToken cancellationToken);
    Task<ApiTokenCreatedResult> CreateMyApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken);
    Task<ApiTokenResult> UpdateMyApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken);
    Task<ApiTokenCreatedResult> RegenerateMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken);
    Task<ApiTokenResult> RevokeMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken);
    Task<IReadOnlyList<StorageTableSummaryResult>> GetStorageTablesAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<StorageTableRowsResult> GetStorageRowsAsync(StorageRowsRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null);
    Task<PerformanceMeasureResult> MeasurePerformanceAsync(PerformanceMeasureRequest request, CancellationToken cancellationToken,
        DashboardExportAccount? account = null);
    Task<AgentConnectivitySettingsResult> GetAgentConnectivitySettingsAsync(CancellationToken cancellationToken);
    Task<AgentConnectivityStatusResult> GetAgentConnectivityStatusAsync(string? projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentConnectivitySummaryResult>> GetAgentConnectivitySummariesAsync(AgentConnectivitySummaryQuery request, CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentConnectivityRecentObservationResult>> GetRecentAgentConnectivityObservationsAsync(string? projectId, string? agentId, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<SkillCanonicalTagBindingsResult?> GetSkillCanonicalTagsAsync(
        Guid skillId, string projectId, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<SkillCanonicalTagBindingsResult?>(null);
    Task<SkillCanonicalTagCandidatesResult?> GetSkillCanonicalTagCandidatesAsync(
        Guid skillId, string projectId, string? search, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<SkillCanonicalTagCandidatesResult?>(null);
    Task<SkillCanonicalTagAssignmentReceipt> AssignSkillCanonicalTagAsync(
        SkillCanonicalTagAssignmentRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<SkillCanonicalTagAssignmentReceipt>(new NotSupportedException());
    Task<RestorableSkillCanonicalTags?> GetRestorableSkillCanonicalTagsAsync(
        Guid skillId, string projectId, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<RestorableSkillCanonicalTags?>(null);
    Task<SkillCanonicalTagBindingOperationResult> ApplySkillCanonicalTagBindingAsync(
        SkillCanonicalTagBindingRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<SkillCanonicalTagBindingOperationResult>(new NotSupportedException());
    Task<TopologyPreviewEdgesPage?> GetTopologyPreviewEdgesAsync(
        TopologyPreviewEdgesQuery query, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<TopologyPreviewEdgesPage?>(null);
    Task<TopologyImpactPreviewResult> PreviewTopologyImpactAsync(
        TopologyImpactPreviewRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<TopologyImpactPreviewResult>(new NotSupportedException());
    Task<TopologyImpactCoverageResult> PreviewTopologyImpactCoverageAsync(
        TopologyImpactCoverageRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<TopologyImpactCoverageResult>(new NotSupportedException());
    Task<TopologyImpactApplyResult> ApplyTopologyImpactAsync(
        TopologyImpactApplyRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<TopologyImpactApplyResult>(new NotSupportedException());
    Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, DashboardExportAccount account,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(CancellationToken cancellationToken);
    Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(DashboardExportAccount account, CancellationToken cancellationToken);
    Task<SkillReindexResult> ReindexSkillsAsync(SkillReindexRequest request, CancellationToken cancellationToken);
    Task<SkillReindexResult> ReindexSkillsAsync(SkillReindexRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<SkillReindexResult> ReindexSkillsConditionallyAsync(SkillReindexRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyList<SkillSearchGenerationResult>> GetSkillSearchGenerationsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillSearchGenerationResult>> GetSkillSearchGenerationsAsync(DashboardExportAccount account,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<SkillReindexResult> ActivateSkillSearchGenerationAsync(SkillSearchGenerationActivateRequest request, CancellationToken cancellationToken);
    Task<SkillReindexResult> ActivateSkillSearchGenerationAsync(SkillSearchGenerationActivateRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<SkillReindexResult> ActivateSkillSearchGenerationConditionallyAsync(SkillSearchGenerationActivateRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request, CancellationToken cancellationToken);
    Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<SkillImportPreviewResult> PreviewSkillImportAsync(SkillImportPreviewRequest request, CancellationToken cancellationToken);
    Task<SkillImportPreviewResult> PreviewSkillImportAsync(SkillImportPreviewRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => Task.FromException<SkillImportPreviewResult>(new NotSupportedException());
    Task<SkillImportResult> ImportSkillAsync(SkillImportRequest request, CancellationToken cancellationToken);
    Task<SkillImportResult> ImportSkillAsync(SkillImportRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<SkillImportResult>(new NotSupportedException());
    Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, CancellationToken cancellationToken);
    Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<SkillVersionSummaryResult>(new NotSupportedException());
    Task<SkillVersionSummaryResult> ChangeSkillVersionLifecycleAsync(SkillLifecycleRequest request, CancellationToken cancellationToken);
    Task<SkillVersionSummaryResult> ChangeSkillVersionLifecycleAsync(SkillLifecycleRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => Task.FromException<SkillVersionSummaryResult>(new NotSupportedException());
    Task<SkillSummaryResult> SetSkillDefaultVersionAsync(SkillDefaultVersionRequest request, CancellationToken cancellationToken);
    Task<SkillSummaryResult> SetSkillDefaultVersionAsync(SkillDefaultVersionRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => Task.FromException<SkillSummaryResult>(new NotSupportedException());
    Task<SkillSummaryResult?> GetBoundSkillAsync(Guid skillId, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromException<SkillSummaryResult?>(new NotSupportedException());
    Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, CancellationToken cancellationToken);
    Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<PortableSkillBundle> ExportSkillVersionAsync(Guid skillVersionId, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId, CancellationToken cancellationToken);
    Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId,
        DashboardExportAccount account, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request, CancellationToken cancellationToken);
    Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request, DashboardExportAccount account, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken);
}

public sealed class SkillPublishApiException(HttpStatusCode statusCode, string code) : HttpRequestException(code, null, statusCode)
{
    public string Code { get; } = code;
}

public sealed class PersonalTotpSetup
{
    public required Guid FactorId { get; init; }
    public required string Secret { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed class PersonalTotpCompletion
{
    public required IReadOnlyList<string> RecoveryCodes { get; init; }
}

public sealed record PersonalRecoveryCodeRotationResult(IReadOnlyList<string> RecoveryCodes)
{
    public override string ToString() => nameof(PersonalRecoveryCodeRotationResult);
}

public sealed class PersonalWebAuthnOptions
{
    public required Guid CeremonyId { get; init; }
    public required JsonElement Options { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed class PersonalWebAuthnCompletion
{
    public required bool Registered { get; init; }
}

public sealed partial class ContextHubApiClient(HttpClient httpClient) : IContextHubApiClient
{
    public Task<ConversationAdjudicationReviewPage> GetConversationAdjudicationPageAsync(string projectId, int offset,
        string? expectedInventoryToken, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetRequiredAsync<ConversationAdjudicationReviewPage>(
            QueryHelpers.AddQueryString("/api/conversations/adjudication-preview", new Dictionary<string, string?>
            {
                ["projectId"] = projectId,
                ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                ["limit"] = "25",
                ["includeActions"] = "true",
                ["includeInventoryToken"] = "true",
                ["expectedInventoryToken"] = expectedInventoryToken
            }), cancellationToken, FailureStatus.ForbiddenOnly, account);

    public Task<ConversationAdjudicationReceipt> ApplyConversationAdjudicationAsync(ConversationAdjudicationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<ConversationAdjudicationRequest, ConversationAdjudicationReceipt>(
            "/api/conversations/adjudications", request, account, cancellationToken);

    public Task<ConversationAdjudicationReceiptLookupResult> ReadConversationAdjudicationReceiptAsync(ConversationAdjudicationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<ConversationAdjudicationRequest, ConversationAdjudicationReceiptLookupResult>(
            "/api/conversations/adjudications/receipt-lookup", request, account, cancellationToken);

    private static readonly JsonSerializerOptions AssessmentMonitorJsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true
    };

    private const int MaxGetAttempts = 3;

    public Task<SystemStatusResult> GetStatusAsync(CancellationToken cancellationToken)
        => GetRequiredAsync<SystemStatusResult>("/api/status", cancellationToken);

    public Task<DashboardOverviewResult> GetOverviewAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => GetRequiredAsync<DashboardOverviewResult>("/api/dashboard/overview", cancellationToken, FailureStatus.Direct, account);

    public Task<DashboardRuntimeResult> GetRuntimeAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => GetRequiredAsync<DashboardRuntimeResult>("/api/dashboard/runtime", cancellationToken, FailureStatus.Direct, account);

    public Task<DashboardMonitoringResult> GetMonitoringAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => GetRequiredAsync<DashboardMonitoringResult>("/api/dashboard/monitoring", cancellationToken, FailureStatus.Direct, account);

    public Task<CacheMetricsWindowResult?> GetCacheMetricsAsync(string period, CancellationToken cancellationToken, DashboardExportAccount? account = null,
        bool preserveFailureStatusCode = false)
        => GetOptionalTelemetryAsync<CacheMetricsWindowResult>(
            QueryHelpers.AddQueryString("/api/dashboard/cache-metrics", "period", period), cancellationToken, preserveFailureStatusCode, account);

    public Task<DashboardGraphRefreshStatus?> GetGraphRefreshStatusAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null,
        bool preserveFailureStatusCode = false)
        => GetOptionalTelemetryAsync<DashboardGraphRefreshStatus>("/api/dashboard/graph-refresh", cancellationToken, preserveFailureStatusCode, account);

    private async Task<T?> GetOptionalTelemetryAsync<T>(string url, CancellationToken cancellationToken, bool preserveFailureStatusCode = false,
        DashboardExportAccount? account = null) where T : class
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (account is not null) request.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented)
        {
            return null;
        }

        return await ReadRequiredAsync<T>(response, cancellationToken, preserveFailureStatusCode ? FailureStatus.Direct : FailureStatus.None);
    }

    public Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, CancellationToken cancellationToken)
        => ReadOperationsAsync(projectId, null, cancellationToken);

    public Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return ReadOperationsAsync(projectId, account, cancellationToken);
    }

    private Task<DashboardOperationsResult> ReadOperationsAsync(string? projectId, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        var query = string.IsNullOrWhiteSpace(projectId) ||
                    string.Equals(projectId, ProjectContext.AllProjectIdsSentinel, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $"?projectId={Uri.EscapeDataString(projectId)}";
        return GetRequiredAsync<DashboardOperationsResult>($"/api/dashboard/operations{query}", cancellationToken, FailureStatus.Direct, account);
    }

    public async Task<ManagedFileUsageResult?> GetManagedFileUsageAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var path = QueryHelpers.AddQueryString("/api/dashboard/operations/managed-file-usage", "projectId", projectId.Trim());
        var payload = await GetAccountBoundTelemetryAsync<ManagedFileUsagePayload>(path, account, cancellationToken, FailureStatus.Direct);
        return payload?.ToResult();
    }

    private sealed record ManagedFileUsagePayload(
        [property: JsonRequired] long ReadyObjectCount,
        [property: JsonRequired] long ReadyObjectPlaintextBytes,
        [property: JsonRequired] long LiveVersionCount,
        [property: JsonRequired] long LiveVersionLogicalBytes,
        [property: JsonRequired] long ActiveUploadCount,
        [property: JsonRequired] long ActiveUploadDeclaredBytes,
        [property: JsonRequired] long ActiveUploadReceivedBytes,
        [property: JsonRequired] long PendingPrimaryDeletionObjectCount,
        [property: JsonRequired] long PendingPrimaryDeletionPlaintextBytes,
        [property: JsonRequired] long PrimaryDeletedObjectCount,
        [property: JsonRequired] long PrimaryDeletedPlaintextBytes)
    {
        public ManagedFileUsageResult ToResult()
        {
            if (this is not
                {
                    ReadyObjectCount: >= 0,
                    ReadyObjectPlaintextBytes: >= 0,
                    LiveVersionCount: >= 0,
                    LiveVersionLogicalBytes: >= 0,
                    ActiveUploadCount: >= 0,
                    ActiveUploadDeclaredBytes: >= 0,
                    ActiveUploadReceivedBytes: >= 0,
                    PendingPrimaryDeletionObjectCount: >= 0,
                    PendingPrimaryDeletionPlaintextBytes: >= 0,
                    PrimaryDeletedObjectCount: >= 0,
                    PrimaryDeletedPlaintextBytes: >= 0
                })
            {
                throw new JsonException("ContextHub API returned an incomplete or invalid managed file usage summary.");
            }

            return new()
            {
                ReadyObjectCount = ReadyObjectCount,
                ReadyObjectPlaintextBytes = ReadyObjectPlaintextBytes,
                LiveVersionCount = LiveVersionCount,
                LiveVersionLogicalBytes = LiveVersionLogicalBytes,
                ActiveUploadCount = ActiveUploadCount,
                ActiveUploadDeclaredBytes = ActiveUploadDeclaredBytes,
                ActiveUploadReceivedBytes = ActiveUploadReceivedBytes,
                PendingPrimaryDeletionObjectCount = PendingPrimaryDeletionObjectCount,
                PendingPrimaryDeletionPlaintextBytes = PendingPrimaryDeletionPlaintextBytes,
                PrimaryDeletedObjectCount = PrimaryDeletedObjectCount,
                PrimaryDeletedPlaintextBytes = PrimaryDeletedPlaintextBytes
            };
        }
    }

    public Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, CancellationToken cancellationToken)
        => ReadManagedFileAssessmentMonitorAsync(projectId, null, cancellationToken);

    public Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return ReadManagedFileAssessmentMonitorAsync(projectId, account, cancellationToken);
    }

    private async Task<ManagedFileAssessmentMonitorResult> ReadManagedFileAssessmentMonitorAsync(string projectId, DashboardExportAccount? account,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var url = QueryHelpers.AddQueryString("/api/dashboard/operations/managed-file-assessments", "projectId", projectId);
        var payload = await GetRequiredAsync<JsonElement>(url, cancellationToken, FailureStatus.Direct, account);
        var result = payload.Deserialize<ManagedFileAssessmentMonitorResult>(AssessmentMonitorJsonOptions);
        if (result is null || result.FromUtc.Offset != TimeSpan.Zero || result.ToUtc.Offset != TimeSpan.Zero ||
            result.ToUtc - result.FromUtc != TimeSpan.FromHours(24) ||
            result.AppliedCount < 0 || result.ScannerUnavailableCount < 0 || result.ParserUnsupportedCount < 0)
        {
            throw new JsonException("ContextHub API returned an invalid managed file assessment summary.");
        }

        return result;
    }

    public Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, CancellationToken cancellationToken)
        => ReadLegacyManagedFilesAsync(projectId, limit, null, cancellationToken);

    public Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return ReadLegacyManagedFilesAsync(projectId, limit, account, cancellationToken);
    }

    private Task<IReadOnlyList<ManagedFileInventoryResult>> ReadLegacyManagedFilesAsync(string projectId, int limit, DashboardExportAccount? account,
        CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<ManagedFileInventoryResult>>(QueryHelpers.AddQueryString("/api/files", new Dictionary<string, string?>
        {
            ["projectId"] = projectId,
            ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), cancellationToken, FailureStatus.LegacyInventory, account);

    public Task<ManagedFileMetadataPage?> GetManagedFilePageAsync(string projectId, int limit, int offset, CancellationToken cancellationToken)
        => GetOptionalTelemetryAsync<ManagedFileMetadataPage>(FileMetadataUrl("/api/files/inventory", projectId, limit, offset), cancellationToken, preserveFailureStatusCode: true);

    public Task<ManagedFileMetadataPage?> GetManagedFilePageAsync(string projectId, int limit, int offset, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<ManagedFileMetadataPage>(FileMetadataUrl("/api/files/inventory", projectId, limit, offset),
            account, cancellationToken, FailureStatus.Direct);

    public Task<ManagedFileMetadataPage?> SearchFileMetadataPageAsync(string projectId, string name, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken = default)
        => PostAccountBoundAsync<ManagedFileNameSearchRequest, ManagedFileMetadataPage?>(
            "/api/files/inventory/search", new(projectId, name, limit, offset), account, cancellationToken,
            async (response, token) => response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented
                ? null
                : await ReadRequiredAsync<ManagedFileMetadataPage>(response, token, FailureStatus.Direct));

    public Task<ManagedFileDlpSummary?> GetManagedFileDlpSummaryAsync(string projectId, CancellationToken cancellationToken)
        => ReadManagedFileDlpSummaryAsync(projectId, null, cancellationToken);

    public Task<ManagedFileDlpSummary?> GetManagedFileDlpSummaryAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return ReadManagedFileDlpSummaryAsync(projectId, account, cancellationToken);
    }

    private async Task<ManagedFileDlpSummary?> ReadManagedFileDlpSummaryAsync(string projectId, DashboardExportAccount? account,
        CancellationToken cancellationToken)
    {
        var project = ProjectContext.Normalize(projectId);
        if (ProjectContext.Matches(project, ProjectContext.DefaultProjectId) ||
            project.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal))
        {
            throw new ArgumentException("An explicit project is required.", nameof(projectId));
        }

        var path = FileMetadataUrl("/api/files/dlp-summary", project);
        var payload = account is null
            ? await GetOptionalTelemetryAsync<DlpSummaryPayload>(path, cancellationToken, preserveFailureStatusCode: true)
            : await GetAccountBoundTelemetryAsync<DlpSummaryPayload>(path, account, cancellationToken, FailureStatus.Direct);
        if (payload is not { VisibleLatestVersions: long visible, Quarantined: long quarantined, NeedsRescan: long rescan, InitialPending: long pending } ||
            visible < 0 || quarantined < 0 || rescan < 0 || pending < 0 ||
            quarantined > visible || rescan > visible || pending > visible)
        {
            return null;
        }

        return new(visible, quarantined, rescan, pending);
    }

    private sealed record DlpSummaryPayload(long? VisibleLatestVersions, long? Quarantined, long? NeedsRescan, long? InitialPending);

    public Task<ManagedFileInventoryResult?> GetManagedFileMetadataAsync(string projectId, Guid fileId, CancellationToken cancellationToken)
        => GetOptionalTelemetryAsync<ManagedFileInventoryResult>(FileMetadataUrl($"/api/files/{fileId:D}", projectId), cancellationToken, preserveFailureStatusCode: true);

    public Task<ManagedFileInventoryResult?> GetManagedFileMetadataAsync(string projectId, Guid fileId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<ManagedFileInventoryResult>(FileMetadataUrl($"/api/files/{fileId:D}", projectId),
            account, cancellationToken, FailureStatus.Direct);

    public Task<ManagedFileParentPage?> GetManagedFileParentsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<ManagedFileParentPage>(FileMetadataUrl($"/api/files/{fileId:D}/parents", projectId, limit, offset),
            account, cancellationToken, FailureStatus.Direct);

    public async Task<ManagedFileCanonicalTagPage?> GetManagedFileCanonicalTagsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Get, FileMetadataUrl($"/api/files/{fileId:D}/canonical-tags", projectId, limit, offset));
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented) return null;
        return await ReadRequiredAsync<ManagedFileCanonicalTagPage>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<ManagedFileMetadataPage?> GetManagedFileVersionsAsync(string projectId, Guid fileId, int limit, int offset, CancellationToken cancellationToken)
        => GetOptionalTelemetryAsync<ManagedFileMetadataPage>(FileMetadataUrl($"/api/files/{fileId:D}/versions", projectId, limit, offset), cancellationToken, preserveFailureStatusCode: true);

    public Task<ManagedFileMetadataPage?> GetManagedFileVersionsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<ManagedFileMetadataPage>(FileMetadataUrl($"/api/files/{fileId:D}/versions", projectId, limit, offset),
            account, cancellationToken, FailureStatus.Direct);

    public Task<ManagedFileInventoryResult?> GetManagedFileVersionAsync(string projectId, Guid fileId, Guid versionId, CancellationToken cancellationToken)
        => GetOptionalTelemetryAsync<ManagedFileInventoryResult>(FileMetadataUrl($"/api/files/{fileId:D}/versions/{versionId:D}", projectId), cancellationToken, preserveFailureStatusCode: true);

    public Task<ManagedFileInventoryResult?> GetManagedFileVersionAsync(string projectId, Guid fileId, Guid versionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<ManagedFileInventoryResult>(FileMetadataUrl($"/api/files/{fileId:D}/versions/{versionId:D}", projectId),
            account, cancellationToken, FailureStatus.Direct);

    public async Task<ManagedFileQuarantineReviewResult?> GetManagedFileQuarantineReviewAsync(string projectId, Guid fileId, Guid versionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var payload = await GetAccountBoundTelemetryAsync<QuarantineReviewPayload>(
            FileMetadataUrl($"/api/files/{fileId:D}/versions/{versionId:D}/quarantine-review", projectId),
            account, cancellationToken, FailureStatus.Direct);
        return payload is
        {
            ProjectId: { } project, ClassificationRevision: long revision, NeedsRescan: bool needsRescan,
            ApprovedRescanPending: bool approvedPending
        } && payload.FileId == fileId && payload.FileVersionId == versionId &&
            ProjectContext.Matches(project, projectId) && revision > 0 && (!approvedPending || needsRescan)
            ? new(fileId, versionId, project, revision, needsRescan, approvedPending)
            : null;
    }

    public Task<ManagedFileSecurityFindingsPage?> GetManagedFileSecurityFindingsAsync(string projectId, Guid fileId, Guid versionId,
        long classificationRevision, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var path = FileMetadataUrl($"/api/files/{fileId:D}/versions/{versionId:D}/security-findings", projectId, limit, offset);
        path = QueryHelpers.AddQueryString(path, "classificationRevision",
            classificationRevision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return GetAccountBoundTelemetryAsync<ManagedFileSecurityFindingsPage>(path, account, cancellationToken, FailureStatus.Direct);
    }

    private sealed record QuarantineReviewPayload(Guid FileId, Guid FileVersionId, string? ProjectId,
        long? ClassificationRevision, bool? NeedsRescan, bool? ApprovedRescanPending);

    private static string FileMetadataUrl(string path, string projectId, int? limit = null, int? offset = null)
    {
        if (string.IsNullOrWhiteSpace(projectId)) throw new ArgumentException("A project is required.", nameof(projectId));
        if (limit is <= 0 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset is < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        return QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["projectId"] = projectId.Trim(),
            ["limit"] = limit?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["offset"] = offset?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
    }

    public Task<ManagedFileCanonicalTagCandidatesResult?> GetManagedFileCanonicalTagCandidatesAsync(string projectId, Guid fileId,
        string? search, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var path = FileMetadataUrl($"/api/files/{fileId:D}/canonical-tags/candidates", projectId, limit, offset);
        if (!string.IsNullOrWhiteSpace(search))
            path = QueryHelpers.AddQueryString(path, "search", search);

        return GetAccountBoundTelemetryAsync<ManagedFileCanonicalTagCandidatesResult>(path, account, cancellationToken, FailureStatus.Direct);
    }

    public Task<ManagedFileCanonicalTagAssignmentReceipt> AssignManagedFileCanonicalTagAsync(ManagedFileCanonicalTagAssignmentRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<ManagedFileCanonicalTagAssignmentRequest, ManagedFileCanonicalTagAssignmentReceipt>(
            $"/api/files/{request.FileId:D}/canonical-tags", request, account, cancellationToken);

    public Task<MemoryCanonicalTagBindingsResult?> GetMemoryCanonicalTagBindingsAsync(MemoryCanonicalTagTargetKind kind,
        string projectId, Guid targetId, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<MemoryCanonicalTagBindingsResult>(
            MemoryCanonicalTagReadUrl(kind, projectId, targetId, false, null, limit, offset), account, cancellationToken, FailureStatus.Direct);

    public Task<MemoryCanonicalTagCandidatesResult?> GetMemoryCanonicalTagCandidatesAsync(MemoryCanonicalTagTargetKind kind,
        string projectId, Guid targetId, string? search, int limit, int offset, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<MemoryCanonicalTagCandidatesResult>(
            MemoryCanonicalTagReadUrl(kind, projectId, targetId, true, search, limit, offset), account, cancellationToken, FailureStatus.Direct);

    public Task<MemoryCanonicalTagAssignmentReceipt> AssignMemoryCanonicalTagAsync(MemoryCanonicalTagTargetKind kind,
        MemoryCanonicalTagAssignmentRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<MemoryCanonicalTagAssignmentRequest, MemoryCanonicalTagAssignmentReceipt>(
            MemoryCanonicalTagPath(kind, request.ProjectId, request.TargetId), request, account, cancellationToken);

    private static string MemoryCanonicalTagReadUrl(MemoryCanonicalTagTargetKind kind, string projectId, Guid targetId,
        bool candidates, string? search, int limit, int offset)
    {
        var path = MemoryCanonicalTagPath(kind, projectId, targetId) + (candidates ? "/candidates" : string.Empty);
        return QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["projectId"] = kind == MemoryCanonicalTagTargetKind.Knowledge ? projectId.Trim() : null,
            ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["offset"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["search"] = string.IsNullOrWhiteSpace(search) ? null : search.Trim()
        });
    }

    internal static string MemoryCanonicalTagPath(MemoryCanonicalTagTargetKind kind, string projectId, Guid targetId)
        => kind switch
        {
            MemoryCanonicalTagTargetKind.Project => $"/api/projects/information/{Uri.EscapeDataString(projectId.Trim())}/canonical-tags",
            MemoryCanonicalTagTargetKind.Knowledge => $"/api/memories/{targetId:D}/canonical-tags",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    public Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, CancellationToken cancellationToken)
        => ReadSecretsAsync(projectId, null, cancellationToken);

    public Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return ReadSecretsAsync(projectId, account, cancellationToken);
    }

    private Task<IReadOnlyList<SecretSummary>> ReadSecretsAsync(string projectId, DashboardExportAccount? account, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<SecretSummary>>(QueryHelpers.AddQueryString("/api/secrets", "projectId", projectId),
            cancellationToken, FailureStatus.LegacyInventory, account);

    public Task<SecretManagementExpiry?> GetSecretManagementExpiryAsync(string projectId, Guid secretId, DashboardExportAccount account, CancellationToken ct)
        => GetAccountBoundTelemetryAsync<SecretManagementExpiry>(FileMetadataUrl($"/api/secrets/{secretId:D}/management/expiry", projectId), account, ct);

    public Task<SecretManagementExpiry?> GetSecretManagementExpiryAsync(string projectId, Guid secretId, CancellationToken ct)
        => GetOptionalTelemetryAsync<SecretManagementExpiry>(FileMetadataUrl($"/api/secrets/{secretId:D}/management/expiry", projectId), ct);

    public Task<SecretManagementLeasePage?> GetSecretManagementLeasesAsync(string projectId, Guid secretId, int limit, int offset, DashboardExportAccount account, CancellationToken ct)
        => GetAccountBoundTelemetryAsync<SecretManagementLeasePage>(FileMetadataUrl($"/api/secrets/{secretId:D}/management/leases", projectId, limit, offset), account, ct);

    public Task<SecretManagementLeasePage?> GetSecretManagementLeasesAsync(string projectId, Guid secretId, int limit, int offset, CancellationToken ct)
        => GetOptionalTelemetryAsync<SecretManagementLeasePage>(FileMetadataUrl($"/api/secrets/{secretId:D}/management/leases", projectId, limit, offset), ct);

    public Task<SecretManagementHistoryPage?> GetSecretManagementHistoryAsync(string projectId, Guid secretId, int limit, int offset, DashboardExportAccount account, CancellationToken ct)
        => GetAccountBoundTelemetryAsync<SecretManagementHistoryPage>(FileMetadataUrl($"/api/secrets/{secretId:D}/management/history", projectId, limit, offset), account, ct);

    public Task<SecretManagementHistoryPage?> GetSecretManagementHistoryAsync(string projectId, Guid secretId, int limit, int offset, CancellationToken ct)
        => GetOptionalTelemetryAsync<SecretManagementHistoryPage>(FileMetadataUrl($"/api/secrets/{secretId:D}/management/history", projectId, limit, offset), ct);

    public Task<ManagedFileContentMetadata?> ReadFileReuseSourceAsync(string projectId, Guid fileId, Guid versionId, string purpose,
        DashboardExportAccount account, CancellationToken ct)
        => ReadFileContentMetadataAsync(projectId, fileId, versionId, purpose, account, ct);

    public async Task<ManagedFileContentMetadata?> ReadFileContentMetadataAsync(string projectId, Guid fileId, Guid versionId, string purpose,
        DashboardExportAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(purpose) || purpose.Trim().Length > 200)
            throw new ArgumentException("An explicit project and bounded purpose are required.");
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/files/{fileId:D}/versions/{versionId:D}/content-metadata")
        {
            Content = JsonContent.Create(new FileContentMetadataRequest(projectId.Trim(), purpose))
        };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ManagedFileContentMetadata>(cancellationToken: ct);
    }

    public async Task<ManagedFileReuseReceipt> ConfirmManagedFileReuseAsync(ConfirmManagedFileReuseRequest request, DashboardExportAccount account, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/files/uploads/reuse") { Content = JsonContent.Create(request) };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ManagedFileReuseReceipt>(cancellationToken: ct)
            ?? throw new InvalidDataException("The file reuse receipt is missing.");
    }

    public async Task<FileDeleteResult> RequestManagedFileDeleteAsync(FileDeleteRequest request, DashboardExportAccount account,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(request.Target);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/files/{request.FileId:D}/delete")
        {
            Content = JsonContent.Create(new { request.Reason, request.RequestId, request.Target })
        };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, ct);
        var receipt = await ReadRequiredAsync<FileDeleteResponse>(response, ct, FailureStatus.Direct);
        if (!string.Equals(receipt.RequestId, request.RequestId, StringComparison.Ordinal) ||
            receipt.Records is not { Length: > 0 } || !Enum.IsDefined(receipt.State) ||
            receipt.Records.Any(record => record is null || record.DeletionId == Guid.Empty ||
                record.FileAssetId != request.FileId || !Enum.IsDefined(record.State) ||
                (record.State == FileDeletionState.DeleteRequested) != (record.LegalHold || record.ReferenceBlocked)) ||
            receipt.Records.Select(record => record.DeletionId).Distinct().Count() != receipt.Records.Length ||
            (receipt.RequiresUserDecision
                ? receipt.State != FileDeletionState.DeleteRequested || !receipt.Records.Any(record => record.State == FileDeletionState.DeleteRequested)
                : receipt.State != receipt.Records.Max(record => record.State) || receipt.Records.Any(record => record.State == FileDeletionState.DeleteRequested)))
        {
            throw new InvalidDataException("The deletion receipt does not match the file request.");
        }

        var records = receipt.Records.Select(record => new FileDeletionRecord
        {
            Id = record.DeletionId,
            FileAssetId = record.FileAssetId,
            RequestId = receipt.RequestId,
            State = record.State,
            LegalHold = record.LegalHold,
            ReferenceBlocked = record.ReferenceBlocked,
            RetainUntil = record.RetainUntil
        }).ToArray();
        return new(receipt.RequiresUserDecision, receipt.State, records) { RequestId = receipt.RequestId };
    }

    private sealed record FileDeleteResponse(string RequestId, bool RequiresUserDecision, FileDeletionState State, FileDeleteResponseRecord[] Records);

    private sealed record FileDeleteResponseRecord(Guid DeletionId, Guid FileAssetId, FileDeletionState State, bool LegalHold,
        bool ReferenceBlocked, DateTimeOffset? RetainUntil);

    public Task<ManagedFileAuditPage?> ReadFileAuditAsync(string projectId, Guid fileId, Guid versionId, int limit, int offset, DashboardExportAccount account, CancellationToken ct)
        => GetAccountBoundTelemetryAsync<ManagedFileAuditPage>(FileMetadataUrl($"/api/files/{fileId:D}/versions/{versionId:D}/audit", projectId, limit, offset), account, ct, FailureStatus.Direct);

    public Task<CanonicalTagRegistryPage?> GetCanonicalTagRegistryAsync(
        string projectId, string search, CanonicalTagStatus? status, int offset, int limit, CancellationToken cancellationToken)
        => GetOptionalTelemetryAsync<CanonicalTagRegistryPage>(CanonicalTagRegistryUrl(
            $"/api/canonical-tags/{Uri.EscapeDataString(projectId.Trim())}/registry", null, search, status, offset, limit), cancellationToken);

    public Task<CanonicalTagRegistryPage?> GetBoundCanonicalTagRegistryAsync(string projectId, string search, CanonicalTagStatus? status,
        int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<CanonicalTagRegistryPage>(CanonicalTagRegistryUrl(
            "/api/canonical-tags/registry", projectId.Trim(), search, status, offset, limit),
            account, cancellationToken, FailureStatus.Direct);

    public Task<CanonicalTagLifecyclePreviewResult?> PreviewCanonicalTagLifecycleAsync(string projectId, Guid definitionId, long expectedRevision,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<CanonicalTagLifecyclePreviewResult>(QueryHelpers.AddQueryString(
            "/api/canonical-tags/lifecycle-preview", new Dictionary<string, string?>
            {
                ["projectId"] = projectId.Trim(),
                ["definitionId"] = definitionId.ToString("D"),
                ["expectedRevision"] = expectedRevision.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }), account, cancellationToken, FailureStatus.Direct);

    public Task<CanonicalTagLifecycleResult> ApplyCanonicalTagLifecycleAsync(string projectId, CanonicalTagLifecycleRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<CanonicalTagLifecycleRequest, CanonicalTagLifecycleResult>(
            QueryHelpers.AddQueryString("/api/canonical-tags/lifecycle", new Dictionary<string, string?>
            {
                ["projectId"] = projectId.Trim(),
                ["includeReceipt"] = "true"
            }), request, account, cancellationToken);

    private static string CanonicalTagRegistryUrl(string path, string? projectId, string search, CanonicalTagStatus? status, int offset, int limit)
        => QueryHelpers.AddQueryString(
            path,
            new Dictionary<string, string?>
            {
                ["projectId"] = projectId,
                ["search"] = search,
                ["status"] = status?.ToString(),
                ["offset"] = offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });

    public Task<IReadOnlyList<CanonicalTagQualityWindow>?> GetCanonicalTagQualityAsync(string projectId, int days, CancellationToken cancellationToken)
        => GetOptionalTelemetryAsync<IReadOnlyList<CanonicalTagQualityWindow>>(CanonicalTagQualityUrl(projectId, days), cancellationToken);

    public Task<IReadOnlyList<CanonicalTagQualityWindow>?> GetBoundCanonicalTagQualityAsync(string projectId, int days,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<IReadOnlyList<CanonicalTagQualityWindow>>(CanonicalTagQualityUrl(projectId, days), account, cancellationToken);

    private static string CanonicalTagQualityUrl(string projectId, int days)
    {
        if (string.IsNullOrWhiteSpace(projectId)) throw new ArgumentException("A project is required.", nameof(projectId));
        if (days is not 7 and not 30 and not 90) throw new ArgumentOutOfRangeException(nameof(days));
        return QueryHelpers.AddQueryString($"/api/canonical-tags/{Uri.EscapeDataString(projectId.Trim())}/quality",
            new Dictionary<string, string?>
            {
                ["days"] = days.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["minimumSamples"] = "20"
            });
    }

    public Task<CanonicalTagMergePreview?> GetCanonicalTagMergePreviewAsync(string projectId, Guid sourceId, Guid targetId, CancellationToken cancellationToken)
        => GetOptionalTelemetryAsync<CanonicalTagMergePreview>(CanonicalTagMergePreviewUrl(projectId, sourceId, targetId), cancellationToken);

    public async Task<CanonicalTagMergePreview?> GetBoundCanonicalTagMergePreviewAsync(string projectId, Guid sourceId, Guid targetId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Get, CanonicalTagMergePreviewUrl(projectId, sourceId, targetId));
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented) return null;
        return await ReadRequiredAsync<CanonicalTagMergePreview>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<CanonicalTagMergeConfirmationResult> ConfirmCanonicalTagMergeAsync(string projectId, ConfirmCanonicalTagMergeRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/canonical-tags/{Uri.EscapeDataString(projectId.Trim())}/merge/confirm")
        {
            Content = JsonContent.Create(request)
        };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<CanonicalTagMergeConfirmationResult>(response, cancellationToken, FailureStatus.Direct);
    }

    private static string CanonicalTagMergePreviewUrl(string projectId, Guid sourceId, Guid targetId)
    {
        if (string.IsNullOrWhiteSpace(projectId)) throw new ArgumentException("A project is required.", nameof(projectId));
        if (sourceId == Guid.Empty || targetId == Guid.Empty || sourceId == targetId)
            throw new ArgumentException("Two distinct tag IDs are required.");
        return QueryHelpers.AddQueryString(
            $"/api/canonical-tags/{Uri.EscapeDataString(projectId.Trim())}/merge-preview",
            new Dictionary<string, string?> { ["sourceId"] = sourceId.ToString("D"), ["targetId"] = targetId.ToString("D") });
    }

    public Task<CanonicalTagSplitPreview> PreviewCanonicalTagSplitAsync(string projectId, Guid sourceId, IReadOnlyList<string> candidateResourceIds,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<CanonicalTagSplitPreviewBody, CanonicalTagSplitPreview>(
            CanonicalTagSplitUrl("split-preview", projectId), new(sourceId, candidateResourceIds), account, cancellationToken);

    public async Task<CanonicalTagSplitReview> ReviewCanonicalTagSplitAsync(string projectId, Guid proposalId, Guid targetId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var path = QueryHelpers.AddQueryString(CanonicalTagSplitUrl("split-review", projectId),
            new Dictionary<string, string?> { ["proposalId"] = proposalId.ToString("D"), ["targetId"] = targetId.ToString("D") });
        using var message = new HttpRequestMessage(HttpMethod.Get, path);
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<CanonicalTagSplitReview>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<CanonicalTagSplitConfirmationResult> ConfirmCanonicalTagSplitAsync(string projectId, ConfirmCanonicalTagSplitRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<ConfirmCanonicalTagSplitRequest, CanonicalTagSplitConfirmationResult>(
            CanonicalTagSplitUrl("split/confirm", projectId), request, account, cancellationToken);

    private static string CanonicalTagSplitUrl(string action, string projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return QueryHelpers.AddQueryString($"/api/canonical-tags/{action}", "projectId", projectId.Trim());
    }

    private sealed record CanonicalTagSplitPreviewBody(Guid SourceId, IReadOnlyList<string> CandidateResourceIds);

    public Task<EffectiveRightsResult> GetEffectiveRightsAsync(
        string projectId,
        IReadOnlyList<string> rights,
        string? resourceType,
        string? resourceId,
        CancellationToken cancellationToken)
        => GetRequiredAsync<EffectiveRightsResult>(EffectiveRightsUrl(projectId, rights, resourceType, resourceId), cancellationToken);

    public Task<EffectiveRightsResult> GetEffectiveRightsAsync(string projectId, IReadOnlyList<string> rights, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<EffectiveRightsResult>(EffectiveRightsUrl(projectId, rights, resourceType, resourceId),
            cancellationToken, FailureStatus.Direct, account);
    }

    private static string EffectiveRightsUrl(string projectId, IReadOnlyList<string> rights, string? resourceType, string? resourceId)
        => QueryHelpers.AddQueryString(
            $"/api/projects/hierarchy/{Uri.EscapeDataString(projectId)}/effective-rights",
            new Dictionary<string, string?>
            {
                ["rights"] = string.Join(',', rights),
                ["resourceType"] = resourceType,
                ["resourceId"] = resourceId
            });

    public Task<EffectiveRightsResult?> GetCurrentProjectRightsAsync(string projectId, IReadOnlyList<string> rights,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<EffectiveRightsResult>(QueryHelpers.AddQueryString(
            "/api/projects/hierarchy/effective-rights/current",
            new Dictionary<string, string?> { ["projectId"] = projectId, ["rights"] = string.Join(',', rights) }),
            account, cancellationToken, FailureStatus.Direct);

    public Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(
        StepUpOperationClass operation,
        string purpose,
        string? resourceType,
        string? resourceId,
        CancellationToken cancellationToken)
        => GetRequiredAsync<StepUpAuthorizationResult>(StepUpRequirementUrl(operation, purpose, resourceType, resourceId), cancellationToken);

    public Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(StepUpOperationClass operation, string purpose, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<StepUpAuthorizationResult>(StepUpRequirementUrl(operation, purpose, resourceType, resourceId),
            cancellationToken, FailureStatus.Direct, account);
    }

    private static string StepUpRequirementUrl(StepUpOperationClass operation, string purpose, string? resourceType, string? resourceId)
        => QueryHelpers.AddQueryString("/api/step-up/requirements", new Dictionary<string, string?>
        {
            ["operation"] = operation.ToString(),
            ["purpose"] = purpose,
            ["resourceType"] = resourceType,
            ["resourceId"] = resourceId
        });

    public Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<SkillSummaryResult>>(SkillsUrl(projectId, includeArchived), cancellationToken);

    public Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<IReadOnlyList<SkillSummaryResult>>(SkillsUrl(projectId, includeArchived), cancellationToken, exportAccount: account);
    }

    private static string SkillsUrl(string? projectId, bool includeArchived)
        => QueryHelpers.AddQueryString("/api/skills", new Dictionary<string, string?>
        {
            ["projectId"] = projectId,
            ["includeArchived"] = includeArchived.ToString()
        });

    public Task<SkillCanonicalTagBindingsResult?> GetSkillCanonicalTagsAsync(
        Guid skillId, string projectId, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        if (skillId == Guid.Empty) throw new ArgumentException("A Skill is required.", nameof(skillId));
        if (offset > 10_000) throw new ArgumentOutOfRangeException(nameof(offset));
        if (string.IsNullOrWhiteSpace(projectId) || projectId.Contains(ProjectContext.AllProjectIdsSentinel, StringComparison.Ordinal))
            throw new ArgumentException("An explicit project is required.", nameof(projectId));

        return GetAccountBoundTelemetryAsync<SkillCanonicalTagBindingsResult>(
            FileMetadataUrl($"/api/skills/{skillId:D}/canonical-tags", projectId, limit, offset),
            account, cancellationToken, FailureStatus.Direct);
    }

    public Task<SkillCanonicalTagCandidatesResult?> GetSkillCanonicalTagCandidatesAsync(
        Guid skillId, string projectId, string? search, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var path = FileMetadataUrl($"/api/skills/{skillId:D}/canonical-tags/candidates", projectId, limit, offset);
        if (!string.IsNullOrWhiteSpace(search))
            path = QueryHelpers.AddQueryString(path, "search", search);

        return GetAccountBoundTelemetryAsync<SkillCanonicalTagCandidatesResult>(path, account, cancellationToken, FailureStatus.Direct);
    }

    public Task<SkillCanonicalTagAssignmentReceipt> AssignSkillCanonicalTagAsync(
        SkillCanonicalTagAssignmentRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillCanonicalTagAssignmentRequest, SkillCanonicalTagAssignmentReceipt>(
            $"/api/skills/{request.SkillId:D}/canonical-tags", request, account, cancellationToken);

    public Task<RestorableSkillCanonicalTags?> GetRestorableSkillCanonicalTagsAsync(
        Guid skillId, string projectId, int offset, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<RestorableSkillCanonicalTags>(
            FileMetadataUrl($"/api/skills/{skillId:D}/canonical-tags/restorable", projectId, limit, offset), account, cancellationToken);

    public Task<SkillCanonicalTagBindingOperationResult> ApplySkillCanonicalTagBindingAsync(
        SkillCanonicalTagBindingRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillCanonicalTagBindingRequest, SkillCanonicalTagBindingOperationResult>(
            $"/api/skills/{request.SkillId:D}/canonical-tags/binding-operations", request, account, cancellationToken);

    public Task<TopologyPreviewEdgesPage?> GetTopologyPreviewEdgesAsync(
        TopologyPreviewEdgesQuery query, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<TopologyPreviewEdgesPage>(QueryHelpers.AddQueryString(
            "/api/projects/hierarchy/impact-preview/edges",
            new Dictionary<string, string?>
            {
                ["childProjectId"] = query.ChildProjectId,
                ["limit"] = query.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["offset"] = query.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }), account, cancellationToken, FailureStatus.Direct);

    public Task<TopologyImpactPreviewResult> PreviewTopologyImpactAsync(
        TopologyImpactPreviewRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<TopologyImpactPreviewRequest, TopologyImpactPreviewResult>(
            "/api/projects/hierarchy/impact-preview", request, account, cancellationToken);

    public Task<TopologyImpactCoverageResult> PreviewTopologyImpactCoverageAsync(
        TopologyImpactCoverageRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<TopologyImpactCoverageRequest, TopologyImpactCoverageResult>(
            "/api/projects/hierarchy/impact-preview/coverage", request, account, cancellationToken, requireCookieSession: true);

    public Task<TopologyImpactApplyResult> ApplyTopologyImpactAsync(
        TopologyImpactApplyRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<TopologyImpactApplyRequest, TopologyImpactApplyResult>(
            "/api/projects/hierarchy/impact-preview/apply", request, account, cancellationToken, requireCookieSession: true);

    public async Task<PersonalMfaStatus?> GetPersonalMfaStatusAsync(DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var status = await GetAccountBoundTelemetryAsync<PersonalMfaStatusPayload>(
            "/api/step-up/mfa/status", account, cancellationToken, FailureStatus.Direct);
        return status is { HasActiveTotp: bool totp, HasActiveWebAuthn: bool webAuthn }
            ? new PersonalMfaStatus(totp, webAuthn)
            : null;
    }

    public Task<SecretSummary> CreateSecretWithPasswordAsync(string projectId, string name, SecretKind kind, string password,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, SecretSummary>("/api/secrets/dashboard/create",
            new { projectId, name, kind = (int)kind, password }, account, cancellationToken, requireCookieSession: true);

    public async Task<SecretVersionResult> UploadInitialSecretVersionAsync(string projectId, Guid secretId, long expectedRevision,
        string password, string requestId, ReadOnlyMemory<byte> material, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var path = $"/api/secrets/{secretId:D}/dashboard/initial-version";
        StepUpAssertionResult assertion;
        try
        {
            assertion = await PostAccountBoundAsync<object, StepUpAssertionResult>($"{path}/authorize",
                new { projectId, expectedRevision, password }, account, cancellationToken, requireCookieSession: true);
        }
        finally
        {
            password = string.Empty;
        }

        if (assertion.AssertionId == Guid.Empty || string.IsNullOrEmpty(assertion.Nonce) ||
            assertion.Revision < 1 || assertion.MaxUses != 1 || assertion.ExpiresAt <= DateTimeOffset.UtcNow ||
            assertion.AuthenticationMethod != AuthenticationMethod.Password || assertion.AssuranceLevel != AssuranceLevel.Aal1 ||
            assertion.ResourceType != "Secret" || assertion.ResourceId != secretId.ToString("D") ||
            assertion.Purpose != SecretManagementService.DashboardInitialVersionPurpose(expectedRevision))
            throw new InvalidOperationException("The initial Secret version assertion did not match the request.");

        using var message = new HttpRequestMessage(HttpMethod.Post, $"{path}?projectId={Uri.EscapeDataString(projectId)}")
        {
            Content = new ReadOnlyMemoryContent(material)
        };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        message.Options.Set(DashboardExportAccount.RequireCookieSessionOption, true);
        message.Headers.Add("X-Expected-Secret-Revision", expectedRevision.ToString(CultureInfo.InvariantCulture));
        message.Headers.Add("X-Request-Id", requestId);
        message.Headers.Add("X-Step-Up-Assertion-Id", assertion.AssertionId.ToString("D"));
        message.Headers.Add("X-Step-Up-Nonce", assertion.Nonce);
        message.Headers.Add("X-Step-Up-Revision", assertion.Revision.ToString(CultureInfo.InvariantCulture));

        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"API 回應 {(int)response.StatusCode} {response.StatusCode}。", null, response.StatusCode);
        return await ReadRequiredAsync<SecretVersionResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<PersonalTotpSetup> StartPersonalTotpAsync(string password, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, PersonalTotpSetup>(
            "/api/step-up/mfa/personal/totp/start", new { password }, account, cancellationToken, requireCookieSession: true);

    public Task<PersonalTotpCompletion> ConfirmPersonalTotpAsync(
        Guid factorId, string code, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, PersonalTotpCompletion>(
            "/api/step-up/mfa/personal/totp/confirm", new { factorId, code }, account, cancellationToken, requireCookieSession: true);

    public Task<PersonalWebAuthnOptions> StartPersonalWebAuthnAsync(
        string password, WebAuthnCredentialKind kind, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, PersonalWebAuthnOptions>(
            "/api/step-up/mfa/personal/webauthn/start", new { password, kind = (int)kind }, account, cancellationToken, requireCookieSession: true);

    public Task<PersonalWebAuthnOptions> StartPersonalWebAuthnWithTotpAsync(
        string code, WebAuthnCredentialKind kind, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, PersonalWebAuthnOptions>(
            "/api/step-up/mfa/personal/webauthn/start-with-totp", new { code, kind = (int)kind }, account, cancellationToken, requireCookieSession: true);

    public Task<PersonalWebAuthnCompletion> CompletePersonalWebAuthnAsync(
        Guid ceremonyId, JsonElement credential, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, PersonalWebAuthnCompletion>(
            "/api/step-up/mfa/personal/webauthn/complete", new { ceremonyId, credential }, account, cancellationToken, requireCookieSession: true);

    public Task<PersonalWebAuthnOptions> StartPersonalRecoveryCodeRotationAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, PersonalWebAuthnOptions>(
            "/api/step-up/mfa/personal/recovery-codes/start", new { }, account, cancellationToken, requireCookieSession: true);

    public Task<PersonalRecoveryCodeRotationResult> CompletePersonalRecoveryCodeRotationAsync(
        Guid ceremonyId, JsonElement credential, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<object, PersonalRecoveryCodeRotationResult>(
            "/api/step-up/mfa/personal/recovery-codes/complete", new { ceremonyId, credential }, account, cancellationToken, requireCookieSession: true);

    private sealed record PersonalMfaStatusPayload(bool? HasActiveTotp, bool? HasActiveWebAuthn);

    private async Task<T?> GetAccountBoundTelemetryAsync<T>(
        string path, DashboardExportAccount account, CancellationToken cancellationToken, FailureStatus failureStatus = FailureStatus.None) where T : class
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Get, path);
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NotImplemented) return null;
        return await ReadRequiredAsync<T>(response, cancellationToken, failureStatus);
    }

    private async Task<TResult> PostAccountBoundAsync<TRequest, TResult>(
        string path, TRequest request, DashboardExportAccount account, CancellationToken cancellationToken,
        Func<HttpResponseMessage, CancellationToken, Task<TResult>>? readResponse = null, bool requireCookieSession = false,
        FailureStatus failureStatus = FailureStatus.Direct)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(request) };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        if (requireCookieSession)
            message.Options.Set(DashboardExportAccount.RequireCookieSessionOption, true);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (requireCookieSession && !response.IsSuccessStatusCode)
            throw new HttpRequestException($"API 回應 {(int)response.StatusCode} {response.StatusCode}。", null, response.StatusCode);
        if (readResponse is not null)
            return await readResponse(response, cancellationToken);
        return await ReadRequiredAsync<TResult>(response, cancellationToken, failureStatus);
    }

    public Task<AgentExecutionDashboardResult> GetAgentExecutionDashboardAsync(string projectId, CancellationToken cancellationToken)
        => GetRequiredAsync<AgentExecutionDashboardResult>($"/api/agent-executions/dashboard/{Uri.EscapeDataString(projectId)}", cancellationToken, FailureStatus.Direct);

    public Task<AgentExecutionDashboardResult> GetAgentExecutionDashboardAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetRequiredAsync<AgentExecutionDashboardResult>($"/api/agent-executions/dashboard/{Uri.EscapeDataString(projectId)}", cancellationToken, FailureStatus.Direct, account);

    public Task<IReadOnlyList<AgentExecutionResult>> GetAgentExecutionsAsync(AgentExecutionListRequest request, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<AgentExecutionResult>>(QueryHelpers.AddQueryString("/api/agent-executions", new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["status"] = request.Status?.ToString(),
            ["limit"] = request.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["offset"] = request.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }), cancellationToken);

    public Task<AgentExecutionResult?> GetAgentExecutionAsync(Guid executionId, CancellationToken cancellationToken)
        => ReadAgentExecutionAsync(executionId, null, cancellationToken);

    public Task<AgentExecutionResult?> GetAgentExecutionAsync(Guid executionId, DashboardExportAccount account, CancellationToken cancellationToken)
        => ReadAgentExecutionAsync(executionId, account, cancellationToken);

    private async Task<AgentExecutionResult?> ReadAgentExecutionAsync(Guid executionId, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/agent-executions/{executionId:D}");
        if (account is not null) request.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadRequiredAsync<AgentExecutionResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/skills/analytics", new SkillAnalyticsRequest(projectId, WindowDays: windowDays), cancellationToken);
        return await ReadRequiredAsync<IReadOnlyList<SkillTelemetryAggregateResult>>(response, cancellationToken);
    }

    public Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillAnalyticsRequest, IReadOnlyList<SkillTelemetryAggregateResult>>("/api/skills/analytics",
            new(projectId, WindowDays: windowDays), account, cancellationToken,
            static (response, token) => ReadRequiredAsync<IReadOnlyList<SkillTelemetryAggregateResult>>(response, token));

    public async Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/skills/analytics/trend", new SkillAnalyticsRequest(projectId, WindowDays: windowDays), cancellationToken);
        return await ReadRequiredAsync<IReadOnlyList<SkillTelemetryTrendPointResult>>(response, cancellationToken);
    }

    public Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillAnalyticsRequest, IReadOnlyList<SkillTelemetryTrendPointResult>>("/api/skills/analytics/trend",
            new(projectId, WindowDays: windowDays), account, cancellationToken,
            static (response, token) => ReadRequiredAsync<IReadOnlyList<SkillTelemetryTrendPointResult>>(response, token));

    public async Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/skills/governance/review", new SkillMetadataGovernancePolicy(), cancellationToken);
        return await ReadRequiredAsync<SkillMetadataGovernanceReviewResult>(response, cancellationToken);
    }

    public Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillMetadataGovernancePolicy, SkillMetadataGovernanceReviewResult>("/api/skills/governance/review",
            new(), account, cancellationToken, static (response, token) => ReadRequiredAsync<SkillMetadataGovernanceReviewResult>(response, token));

    public async Task<SkillReindexResult> ReindexSkillsAsync(SkillReindexRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/skills/reindex", request, cancellationToken);
        return await ReadRequiredAsync<SkillReindexResult>(response, cancellationToken);
    }

    public Task<SkillReindexResult> ReindexSkillsAsync(SkillReindexRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillReindexRequest, SkillReindexResult>("/api/skills/reindex", request, account, cancellationToken);

    public Task<SkillReindexResult> ReindexSkillsConditionallyAsync(SkillReindexRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request.ExpectedActive);
        return PostConditionalIndexSwitchAsync("/api/skills/reindex/conditional", request, account, cancellationToken);
    }

    public Task<IReadOnlyList<SkillSearchGenerationResult>> GetSkillSearchGenerationsAsync(CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<SkillSearchGenerationResult>>("/api/skills/search-generations", cancellationToken);

    public Task<IReadOnlyList<SkillSearchGenerationResult>> GetSkillSearchGenerationsAsync(DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<IReadOnlyList<SkillSearchGenerationResult>>("/api/skills/search-generations", cancellationToken,
            FailureStatus.Direct, account);
    }

    public async Task<SkillReindexResult> ActivateSkillSearchGenerationAsync(SkillSearchGenerationActivateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/skills/search-generations/{request.GenerationId:D}/activate", request, cancellationToken);
        return await ReadRequiredAsync<SkillReindexResult>(response, cancellationToken);
    }

    public Task<SkillReindexResult> ActivateSkillSearchGenerationAsync(SkillSearchGenerationActivateRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillSearchGenerationActivateRequest, SkillReindexResult>(
            $"/api/skills/search-generations/{request.GenerationId:D}/activate", request, account, cancellationToken);

    public Task<SkillReindexResult> ActivateSkillSearchGenerationConditionallyAsync(SkillSearchGenerationActivateRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request.ExpectedActive);
        return PostConditionalIndexSwitchAsync($"/api/skills/search-generations/{request.GenerationId:D}/activate/conditional",
            request, account, cancellationToken);
    }

    private async Task<SkillReindexResult> PostConditionalIndexSwitchAsync<TRequest>(string path, TRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(request) };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            throw new ConditionalSkillIndexUnavailableException(response.StatusCode);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                using var problem = JsonDocument.Parse(payload);
                if (problem.RootElement.ValueKind == JsonValueKind.Object &&
                    problem.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
                    code.GetString() == "skill-search-generation-conflict")
                    throw new ConditionalSkillIndexConflictException();
            }
            catch (JsonException)
            {
                // An unrelated conflict is still returned as an HTTP error.
            }
        }

        return await ReadRequiredAsync<SkillReindexResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/skills/analytics/reconcile", request, cancellationToken);
        return await ReadRequiredAsync<SkillTelemetryReconciliationResult>(response, cancellationToken);
    }

    public Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillTelemetryReconciliationRequest, SkillTelemetryReconciliationResult>(
            "/api/skills/analytics/reconcile", request, account, cancellationToken, failureStatus: FailureStatus.None);

    public async Task<SkillImportPreviewResult> PreviewSkillImportAsync(SkillImportPreviewRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/skills/import/preview", request, cancellationToken);
        return await ReadRequiredAsync<SkillImportPreviewResult>(response, cancellationToken);
    }

    public Task<SkillImportPreviewResult> PreviewSkillImportAsync(SkillImportPreviewRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillImportPreviewRequest, SkillImportPreviewResult>(
            "/api/skills/import/preview", request, account, cancellationToken);

    public async Task<SkillImportResult> ImportSkillAsync(SkillImportRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/skills/import", request, cancellationToken);
        return await ReadRequiredAsync<SkillImportResult>(response, cancellationToken);
    }

    public Task<SkillImportResult> ImportSkillAsync(SkillImportRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedContentHash);
        return PostAccountBoundAsync<SkillImportRequest, SkillImportResult>("/api/skills/import", request, account, cancellationToken);
    }

    public async Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/skills/versions/{request.SkillVersionId:D}/publish", request, cancellationToken);
        return await ReadRequiredAsync<SkillVersionSummaryResult>(response, cancellationToken);
    }

    public Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillPublishRequest, SkillVersionSummaryResult>(
            $"/api/skills/versions/{request.SkillVersionId:D}/publish", request, account, cancellationToken, ReadSkillPublicationAsync);

    private static async Task<SkillVersionSummaryResult> ReadSkillPublicationAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var expectedCode = response.StatusCode switch
        {
            HttpStatusCode.Conflict => SkillPublishApprovalRequiredException.Code,
            HttpStatusCode.BadRequest => SkillPublishApprovalEvidenceInvalidException.Code,
            _ => null
        };
        if (expectedCode is not null)
        {
            var payload = await response.Content.ReadAsStringAsync(cancellationToken);
            try
            {
                using var problem = JsonDocument.Parse(payload);
                if (problem.RootElement.ValueKind == JsonValueKind.Object &&
                    problem.RootElement.TryGetProperty("code", out var code) &&
                    code.ValueKind == JsonValueKind.String && code.GetString() == expectedCode)
                    throw new SkillPublishApiException(response.StatusCode, expectedCode);
            }
            catch (JsonException)
            {
                // Unrecognized responses keep their original HTTP failure status.
            }
        }

        return await ReadRequiredAsync<SkillVersionSummaryResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<SkillVersionSummaryResult> ChangeSkillVersionLifecycleAsync(SkillLifecycleRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/skills/versions/{request.SkillVersionId:D}/lifecycle", request, cancellationToken);
        return await ReadRequiredAsync<SkillVersionSummaryResult>(response, cancellationToken);
    }

    public Task<SkillVersionSummaryResult> ChangeSkillVersionLifecycleAsync(SkillLifecycleRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request.Target);
        return PostAccountBoundAsync<SkillLifecycleRequest, SkillVersionSummaryResult>(
            $"/api/skills/versions/{request.SkillVersionId:D}/lifecycle", request, account, cancellationToken);
    }

    public async Task<SkillSummaryResult> SetSkillDefaultVersionAsync(SkillDefaultVersionRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/skills/{request.SkillId:D}/default", request, cancellationToken);
        return await ReadRequiredAsync<SkillSummaryResult>(response, cancellationToken);
    }

    public async Task<SkillSummaryResult> SetSkillDefaultVersionAsync(SkillDefaultVersionRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.ExpectedContentHash);
        using var message = new HttpRequestMessage(HttpMethod.Put, $"/api/skills/{request.SkillId:D}/default")
        {
            Content = JsonContent.Create(request)
        };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<SkillSummaryResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<SkillSummaryResult?> GetBoundSkillAsync(Guid skillId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetAccountBoundTelemetryAsync<SkillSummaryResult>($"/api/skills/{skillId:D}", account, cancellationToken, FailureStatus.Direct);

    public async Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/skills/{request.SkillId:D}/bindings", request, cancellationToken);
        return await ReadRequiredAsync<SkillBindingResult>(response, cancellationToken);
    }

    public async Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Put, $"/api/skills/{request.SkillId:D}/bindings")
        {
            Content = JsonContent.Create(request)
        };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<SkillBindingResult>(response, cancellationToken);
    }

    public Task<PortableSkillBundle> ExportSkillVersionAsync(Guid skillVersionId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<PortableSkillBundle>($"/api/skills/versions/{skillVersionId:D}/export", cancellationToken, exportAccount: account);
    }

    public Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId, CancellationToken cancellationToken)
        => GetRequiredAsync<SkillVersionDiffResult>(SkillVersionDiffUrl(skillId, leftVersionId, rightVersionId), cancellationToken);

    public Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<SkillVersionDiffResult>(SkillVersionDiffUrl(skillId, leftVersionId, rightVersionId),
            cancellationToken, exportAccount: account);
    }

    private static string SkillVersionDiffUrl(Guid skillId, Guid leftVersionId, Guid rightVersionId)
        => QueryHelpers.AddQueryString($"/api/skills/{skillId:D}/versions/diff", new Dictionary<string, string?>
        {
            ["leftVersionId"] = leftVersionId.ToString("D"),
            ["rightVersionId"] = rightVersionId.ToString("D")
        });

    public Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<SkillSourceObservationResult>>(SkillSourceObservationsUrl(skillId), cancellationToken, FailureStatus.Direct);

    public Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<IReadOnlyList<SkillSourceObservationResult>>(SkillSourceObservationsUrl(skillId), cancellationToken, FailureStatus.Direct, account);
    }

    private static string SkillSourceObservationsUrl(Guid skillId) => $"/api/skills/{skillId:D}/source-observations";

    public async Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/skills/{request.SkillId:D}/source-observations", request, cancellationToken);
        return await ReadRequiredAsync<SkillSourceObservationResult>(response, cancellationToken);
    }

    public Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<SkillSourceObservationRequest, SkillSourceObservationResult>(
            SkillSourceObservationsUrl(request.SkillId), request, account, cancellationToken, failureStatus: FailureStatus.None);

    public Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<SkillResolutionDetailResult>>(SkillResolutionsUrl(projectId, limit), cancellationToken);

    public Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<IReadOnlyList<SkillResolutionDetailResult>>(SkillResolutionsUrl(projectId, limit),
            cancellationToken, exportAccount: account);
    }

    private static string SkillResolutionsUrl(string? projectId, int limit)
        => QueryHelpers.AddQueryString("/api/skills/resolutions", new Dictionary<string, string?>
        {
            ["projectId"] = projectId,
            ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });

    public Task<PagedResult<MemoryListItemResult>> GetMemoriesAsync(MemoryListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => GetRequiredAsync<PagedResult<MemoryListItemResult>>(BuildMemoriesUrl(request), cancellationToken, FailureStatus.Direct, account);

    public Task<IReadOnlyList<ConversationCheckpointSearchResult>> SearchConversationCheckpointsAsync(ConversationCheckpointSearchRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var query = new Dictionary<string, string?>
        {
            ["query"] = request.Query,
            ["projectId"] = request.ProjectId,
            ["conversationId"] = request.ConversationId,
            ["limit"] = request.Limit.ToString()
        };

        return GetRequiredAsync<IReadOnlyList<ConversationCheckpointSearchResult>>(
            QueryHelpers.AddQueryString("/api/conversations/checkpoints/search", query),
            cancellationToken, FailureStatus.Direct, account);
    }

    public async Task<IReadOnlyList<ChatGptProposalResult>> GetChatGptProposalsAsync(ChatGptProposalListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        if (request.ProposalId is { } id)
            return [await GetRequiredAsync<ChatGptProposalResult>($"/api/chatgpt/proposals/{id:D}", cancellationToken, FailureStatus.Direct, account)];

        var query = new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["status"] = request.Status?.ToString(),
            ["limit"] = request.Limit.ToString(),
            ["offset"] = request.Offset == 0 ? null : request.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

        return await GetRequiredAsync<IReadOnlyList<ChatGptProposalResult>>(
            QueryHelpers.AddQueryString("/api/chatgpt/proposals", query),
            cancellationToken, FailureStatus.Direct, account);
    }

    public async Task<ChatGptProposalResult> ApproveChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => await DecideChatGptProposalAsync(id, "approve", note, cancellationToken, account);

    public async Task<ChatGptProposalResult> RejectChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => await DecideChatGptProposalAsync(id, "reject", note, cancellationToken, account);

    private async Task<ChatGptProposalResult> DecideChatGptProposalAsync(Guid id, string decision, string note,
        CancellationToken cancellationToken, DashboardExportAccount? account)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/chatgpt/proposals/{id:D}/{decision}") { Content = JsonContent.Create(new { note }) };
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<ChatGptProposalResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, CancellationToken cancellationToken)
        => GetRequiredAsync<MemoryGraphResult>(BuildMemoryGraphUrl(request), cancellationToken);

    public Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<MemoryGraphResult>(BuildMemoryGraphUrl(request), cancellationToken, FailureStatus.Direct, account);
    }

    public Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(string? query, int limit, CancellationToken cancellationToken)
        => GetMemoryProjectsCoreAsync(query, limit, null, cancellationToken);

    public Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(
        string? query, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetMemoryProjectsCoreAsync(query, limit, account, cancellationToken);
    }

    private Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsCoreAsync(
        string? query, int limit, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        var queryString = new Dictionary<string, string?>
        {
            ["query"] = query,
            ["limit"] = limit.ToString()
        };

        return GetRequiredAsync<IReadOnlyList<ProjectSuggestionResult>>(
            QueryHelpers.AddQueryString("/api/memories/projects", queryString), cancellationToken,
            account is null ? FailureStatus.None : FailureStatus.Direct, account);
    }

    public Task<ProjectInformationResult?> GetProjectInformationAsync(string projectId, CancellationToken cancellationToken)
        => GetProjectInformationCoreAsync(projectId, null, cancellationToken);

    public Task<ProjectInformationResult?> GetProjectInformationAsync(
        string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetProjectInformationCoreAsync(projectId, account, cancellationToken);
    }

    private async Task<ProjectInformationResult?> GetProjectInformationCoreAsync(
        string projectId, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"/api/projects/information/{Uri.EscapeDataString(projectId)}");
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ConfirmProjectInformationAsync(projectId, ReadRequiredAsync<ProjectInformationResult>(response, cancellationToken,
            account is null ? FailureStatus.LegacyInventory : FailureStatus.Direct));
    }

    public Task<ProjectWorkItemCounts?> GetProjectWorkItemCountsAsync(string projectId, CancellationToken cancellationToken)
        => GetProjectWorkItemCountsCoreAsync(projectId, null, cancellationToken);

    public Task<ProjectWorkItemCounts?> GetProjectWorkItemCountsAsync(
        string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectWorkItemCountsCoreAsync(projectId, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    private async Task<ProjectWorkItemCounts?> GetProjectWorkItemCountsCoreAsync(
        string projectId, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        var path = account is null
            ? $"/api/projects/information/{Uri.EscapeDataString(projectId)}?includeWorkItemCounts=true"
            : QueryHelpers.AddQueryString("/api/work-items/counts", "projectId", projectId);
        using var message = new HttpRequestMessage(HttpMethod.Get, path);
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        var projection = await ReadRequiredAsync<WorkItemCountsProjection>(response, cancellationToken,
            account is null ? FailureStatus.LegacyInventory : FailureStatus.Direct);
        if (projection.Information?.ProjectId is not { Length: > 0 } responseProjectId
            || !ProjectContext.Matches(projectId, responseProjectId)
            || projection.WorkItemCounts is not { Completed: long completed, Eligible: long eligible }
            || completed < 0 || eligible < completed)
        {
            return null;
        }

        return new(completed, eligible);
    }

    private sealed record WorkItemCountsProjection(WorkItemCountsProject? Information, WorkItemCountValues? WorkItemCounts);
    private sealed record WorkItemCountsProject(string? ProjectId);
    private sealed record WorkItemCountValues(long? Completed, long? Eligible);

    public Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(bool includeInactive, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<ProjectInformationListItem>>(
            QueryHelpers.AddQueryString("/api/projects/information/", "includeInactive", includeInactive.ToString()),
            cancellationToken, FailureStatus.LegacyInventory);

    public Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(
        bool includeInactive, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetRequiredAsync<IReadOnlyList<ProjectInformationListItem>>(
            QueryHelpers.AddQueryString("/api/projects/information/", "includeInactive", includeInactive.ToString()),
            cancellationToken, FailureStatus.Direct, account);
    }

    public async Task<ProjectInformationResult> UpsertProjectInformationAsync(ProjectInformationUpdateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/projects/information/{Uri.EscapeDataString(request.ProjectId)}", request, cancellationToken);
        return await ConfirmProjectInformationAsync(request.ProjectId, ReadRequiredAsync<ProjectInformationResult>(response, cancellationToken));
    }

    public Task<ProjectInformationResult> UpsertProjectInformationAsync(
        ProjectInformationUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => ConfirmProjectInformationAsync(request.ProjectId, PutAccountBoundAsync<ProjectInformationUpdateRequest, ProjectInformationResult>(
            $"/api/projects/information/{Uri.EscapeDataString(request.ProjectId)}", request, account, cancellationToken));

    public async Task<ProjectInformationResult> UpdateProjectLifecycleAsync(ProjectLifecycleUpdateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            $"/api/projects/information/{Uri.EscapeDataString(request.ProjectId)}/lifecycle",
            request,
            cancellationToken);
        return await ConfirmProjectInformationAsync(request.ProjectId, ReadRequiredAsync<ProjectInformationResult>(response, cancellationToken));
    }

    public Task<ProjectInformationResult> UpdateProjectLifecycleAsync(
        ProjectLifecycleUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => ConfirmProjectInformationAsync(request.ProjectId, PostAccountBoundAsync<ProjectLifecycleUpdateRequest, ProjectInformationResult>(
            $"/api/projects/information/{Uri.EscapeDataString(request.ProjectId)}/lifecycle", request, account, cancellationToken));

    public Task<ProjectHierarchyResult> GetProjectChildrenAsync(string parentProjectId, CancellationToken cancellationToken)
        => ConfirmHierarchyParentAsync(parentProjectId, GetRequiredAsync<ProjectHierarchyResult>(
            $"/api/projects/hierarchy/{Uri.EscapeDataString(parentProjectId)}", cancellationToken, FailureStatus.LegacyInventory));

    public Task<ProjectHierarchyResult> GetProjectChildrenAsync(
        string parentProjectId, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return ConfirmHierarchyParentAsync(parentProjectId, GetRequiredAsync<ProjectHierarchyResult>(
            $"/api/projects/hierarchy/{Uri.EscapeDataString(parentProjectId)}", cancellationToken, FailureStatus.Direct, account));
    }

    public async Task<ProjectHierarchyResult> SetProjectChildrenAsync(ProjectHierarchySetChildrenRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/projects/hierarchy/{Uri.EscapeDataString(request.ParentProjectId)}", new { childProjectIds = request.ChildProjectIds }, cancellationToken);
        return await ConfirmHierarchyParentAsync(request.ParentProjectId, ReadRequiredAsync<ProjectHierarchyResult>(response, cancellationToken));
    }

    public Task<ProjectHierarchyResult> SetProjectChildrenAsync(
        ProjectHierarchySetChildrenRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => ConfirmHierarchyParentAsync(request.ParentProjectId, PutAccountBoundAsync<object, ProjectHierarchyResult>(
            $"/api/projects/hierarchy/{Uri.EscapeDataString(request.ParentProjectId)}",
            new { childProjectIds = request.ChildProjectIds }, account, cancellationToken));

    private static async Task<ProjectHierarchyResult> ConfirmHierarchyParentAsync(string requestedParent, Task<ProjectHierarchyResult> response)
    {
        var hierarchy = await response;
        ConfirmProjectIdentity(requestedParent, hierarchy.ParentProjectId);
        return hierarchy;
    }

    private static async Task<ProjectInformationResult> ConfirmProjectInformationAsync(string requestedProject, Task<ProjectInformationResult> response)
    {
        var information = await response;
        ConfirmProjectIdentity(requestedProject, information.ProjectId);
        return information;
    }

    private static void ConfirmProjectIdentity(string requestedProject, string receivedProject)
    {
        if (!ProjectContext.Matches(ProjectContext.Normalize(requestedProject), receivedProject))
            throw new InvalidOperationException("無法確認回應所屬的專案。請重新載入專案資料。");
    }

    private async Task<TResult> PutAccountBoundAsync<TRequest, TResult>(
        string path, TRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(request) };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<TResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsAsync(DiscussionThreadListRequest request, CancellationToken cancellationToken)
        => GetDiscussionThreadsCoreAsync(request, null, cancellationToken);

    public Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsAsync(DiscussionThreadListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetDiscussionThreadsCoreAsync(request, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    private Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsCoreAsync(DiscussionThreadListRequest request, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["hostProjectId"] = request.HostProjectId,
            ["status"] = request.Status,
            ["limit"] = request.Limit.ToString(),
            ["includeArchived"] = request.IncludeArchived.ToString(),
            ["offset"] = request.Offset == 0 ? null : request.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        return GetRequiredAsync<IReadOnlyList<DiscussionThreadResult>>(QueryHelpers.AddQueryString("/api/discussions/threads", query), cancellationToken,
            FailureStatus.Direct, account);
    }

    public Task<DiscussionThreadDetailResult?> GetDiscussionThreadAsync(Guid threadId, string readerProjectId, CancellationToken cancellationToken)
        => GetDiscussionThreadCoreAsync(threadId, readerProjectId, null, cancellationToken);

    public Task<DiscussionThreadDetailResult?> GetDiscussionThreadAsync(Guid threadId, string readerProjectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetDiscussionThreadCoreAsync(threadId, readerProjectId, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    private Task<DiscussionThreadDetailResult?> GetDiscussionThreadCoreAsync(Guid threadId, string readerProjectId, DashboardExportAccount? account, CancellationToken cancellationToken)
        => GetRequiredAsync<DiscussionThreadDetailResult?>($"/api/discussions/threads/{threadId:D}?readerProjectId={Uri.EscapeDataString(readerProjectId)}",
            cancellationToken, FailureStatus.Direct, account);

    public Task<DiscussionThreadResult?> CloseDiscussionThreadAsync(Guid threadId, CancellationToken cancellationToken)
        => SendDiscussionAsync<DiscussionThreadResult?>($"/api/discussions/threads/{threadId:D}/close", null, null, cancellationToken);

    public Task<DiscussionThreadResult?> CloseDiscussionThreadAsync(Guid threadId, DashboardExportAccount account, CancellationToken cancellationToken)
        => SendDiscussionAsync<DiscussionThreadResult?>($"/api/discussions/threads/{threadId:D}/close", null, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    public Task<DiscussionThreadResult?> SetDiscussionThreadArchivedAsync(Guid threadId, bool archived, CancellationToken cancellationToken)
        => SetDiscussionThreadArchivedCoreAsync(threadId, archived, null, cancellationToken);

    public Task<DiscussionThreadResult?> SetDiscussionThreadArchivedAsync(Guid threadId, bool archived, DashboardExportAccount account, CancellationToken cancellationToken)
        => SetDiscussionThreadArchivedCoreAsync(threadId, archived, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    private Task<DiscussionThreadResult?> SetDiscussionThreadArchivedCoreAsync(Guid threadId, bool archived, DashboardExportAccount? account, CancellationToken cancellationToken)
        => SendDiscussionAsync<DiscussionThreadResult?>($"/api/discussions/threads/{threadId:D}/{(archived ? "archive" : "restore")}", null, account, cancellationToken);

    public Task<DiscussionThreadResult?> AdvanceDiscussionThreadReadCursorAsync(Guid threadId, string readerProjectId, Guid lastReadMessageId, CancellationToken cancellationToken)
        => AdvanceDiscussionThreadReadCursorCoreAsync(threadId, readerProjectId, lastReadMessageId, null, cancellationToken);

    public Task<DiscussionThreadResult?> AdvanceDiscussionThreadReadCursorAsync(Guid threadId, string readerProjectId, Guid lastReadMessageId, DashboardExportAccount account, CancellationToken cancellationToken)
        => AdvanceDiscussionThreadReadCursorCoreAsync(threadId, readerProjectId, lastReadMessageId, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    private Task<DiscussionThreadResult?> AdvanceDiscussionThreadReadCursorCoreAsync(Guid threadId, string readerProjectId, Guid lastReadMessageId, DashboardExportAccount? account, CancellationToken cancellationToken)
        => SendDiscussionAsync<DiscussionThreadResult?>($"/api/discussions/threads/{threadId:D}/read", JsonContent.Create(new { ReaderProjectId = readerProjectId, LastReadMessageId = lastReadMessageId }), account, cancellationToken);

    public Task<DiscussionThreadDetailResult> CreateDiscussionThreadAsync(DiscussionThreadCreateRequest request, CancellationToken cancellationToken)
        => SendDiscussionAsync<DiscussionThreadDetailResult>("/api/discussions/threads", JsonContent.Create(request), null, cancellationToken);

    public Task<DiscussionThreadDetailResult> CreateDiscussionThreadAsync(DiscussionThreadCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => SendDiscussionAsync<DiscussionThreadDetailResult>("/api/discussions/threads", JsonContent.Create(request), account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    public Task<DiscussionMessageResult> CreateDiscussionMessageAsync(DiscussionMessageCreateRequest request, CancellationToken cancellationToken)
        => CreateDiscussionMessageCoreAsync(request, null, cancellationToken);

    public Task<DiscussionMessageResult> CreateDiscussionMessageAsync(DiscussionMessageCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => CreateDiscussionMessageCoreAsync(request, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    private Task<DiscussionMessageResult> CreateDiscussionMessageCoreAsync(DiscussionMessageCreateRequest request, DashboardExportAccount? account, CancellationToken cancellationToken)
        => SendDiscussionAsync<DiscussionMessageResult>($"/api/discussions/threads/{request.ThreadId:D}/messages",
            JsonContent.Create(new { request.SenderProjectId, request.Content }), account, cancellationToken, FailureStatus.Direct);

    private async Task<TResult> SendDiscussionAsync<TResult>(string path, HttpContent? content, DashboardExportAccount? account,
        CancellationToken cancellationToken, FailureStatus failureStatus = FailureStatus.None)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<TResult>(response, cancellationToken, account is null ? failureStatus : FailureStatus.Direct);
    }

    public Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(ProjectWorkItemListRequest request, CancellationToken cancellationToken)
        => GetProjectWorkItemsCoreAsync(request, null, cancellationToken);

    public Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(
        ProjectWorkItemListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectWorkItemsCoreAsync(request, account ?? throw new ArgumentNullException(nameof(account)), cancellationToken);

    private Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsCoreAsync(
        ProjectWorkItemListRequest request, DashboardExportAccount? account, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<ProjectWorkItemResult>>(QueryHelpers.AddQueryString("/api/work-items", new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["status"] = request.Status?.ToString(),
            ["excludeStatus"] = request.ExcludeStatus?.ToString(),
            ["definitionState"] = request.DefinitionState?.ToString(),
            ["limit"] = request.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["offset"] = request.Offset == 0 ? null : request.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["query"] = request.Query,
            ["includeArchived"] = request.IncludeArchived.ToString()
        }), cancellationToken, account is null ? FailureStatus.LegacyInventory : FailureStatus.Direct, account);

    public async Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(ProjectWorkItemCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/work-items", request, cancellationToken);
        return await ReadRequiredAsync<ProjectWorkItemResult>(response, cancellationToken);
    }

    public Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(
        ProjectWorkItemCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<ProjectWorkItemCreateRequest, ProjectWorkItemResult>(
            "/api/work-items", request, account, cancellationToken);

    public async Task<ProjectWorkItemResult> UpdateProjectWorkItemAsync(ProjectWorkItemUpdateRequest request, CancellationToken cancellationToken)
    {
        // A nullable legacy DTO cannot carry property presence. Omit unspecified values;
        // explicit clearing is represented by the typed Edit.DueAt change.
        var body = new Dictionary<string, object?> { ["expectedRevision"] = request.ExpectedRevision, ["requestId"] = request.RequestId, ["operation"] = request.Operation };
        if (request.Edit is not null) body["edit"] = request.Edit;
        if (request.Title is not null) body["title"] = request.Title;
        if (request.Description is not null) body["description"] = request.Description;
        if (request.Tags is not null) body["tags"] = request.Tags;
        if (request.Status.HasValue) body["status"] = request.Status.Value;
        if (request.Priority.HasValue) body["priority"] = request.Priority.Value;
        if (request.DueAt.HasValue) body["dueAt"] = request.DueAt.Value;
        if (request.DefinitionState.HasValue) body["definitionState"] = request.DefinitionState.Value;
        using var response = await httpClient.PutAsJsonAsync($"/api/work-items/{request.Id:D}", body, cancellationToken);
        await EnsureWorkItemResponseAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<ProjectWorkItemResult>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("Work item response is unavailable.");
    }

    public Task<ProjectWorkItemResult?> GetWorkItemForEditAsync(string projectId, Guid workItemId, CancellationToken ct)
        => GetWorkItemForEditCoreAsync(projectId, workItemId, null, ct);

    public Task<ProjectWorkItemResult?> GetWorkItemForEditAsync(string projectId, Guid workItemId, DashboardExportAccount account, CancellationToken ct)
        => GetWorkItemForEditCoreAsync(projectId, workItemId, account ?? throw new ArgumentNullException(nameof(account)), ct);

    private async Task<ProjectWorkItemResult?> GetWorkItemForEditCoreAsync(string projectId, Guid workItemId, DashboardExportAccount? account, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectId) || workItemId == Guid.Empty) throw new ArgumentException("An explicit work item scope is required.");
        var url = QueryHelpers.AddQueryString($"/api/work-items/{workItemId:D}", new Dictionary<string, string?> { ["projectId"] = projectId, ["includeArchived"] = "true" });
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<ProjectWorkItemResult>(cancellationToken: ct);
        if (result is not null && (result.Id != workItemId || !ProjectContext.Matches(result.ProjectId, projectId)))
            throw new InvalidDataException("Work item response scope is inconsistent.");
        return result;
    }

    public Task<WorkItemEditReceipt> ApplyWorkItemEditAsync(WorkItemEditCommand command, CancellationToken ct)
        => ApplyWorkItemEditCoreAsync(command, null, ct);

    public Task<WorkItemEditReceipt> ApplyWorkItemEditAsync(WorkItemEditCommand command, DashboardExportAccount account, CancellationToken ct)
        => ApplyWorkItemEditCoreAsync(command, account ?? throw new ArgumentNullException(nameof(account)), ct);

    private async Task<WorkItemEditReceipt> ApplyWorkItemEditCoreAsync(WorkItemEditCommand command, DashboardExportAccount? account, CancellationToken ct)
    {
        var normalized = WorkItemEditContract.Normalize(command);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/work-items/{normalized.WorkItemId:D}/edits")
            {
                Content = JsonContent.Create(normalized)
            };
            if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
            using var response = await httpClient.SendAsync(message, ct);
            await EnsureWorkItemResponseAsync(response, ct);
            return await response.Content.ReadFromJsonAsync<WorkItemEditReceipt>(cancellationToken: ct)
                ?? throw new InvalidDataException("Edit receipt response is unavailable.");
        }
        catch (NotSupportedException error)
        {
            // Once this adapter is entered, unsupported encoding/decoding must not be
            // confused with the interface's explicitly pre-dispatch unsupported case.
            throw new InvalidDataException("Edit submission outcome could not be decoded.", error);
        }
    }

    public Task<WorkItemEditReceipt?> RecoverWorkItemEditAsync(WorkItemEditRecoveryRequest request, CancellationToken ct)
        => RecoverWorkItemEditCoreAsync(request, null, ct);

    public Task<WorkItemEditReceipt?> RecoverWorkItemEditAsync(WorkItemEditRecoveryRequest request, DashboardExportAccount account, CancellationToken ct)
        => RecoverWorkItemEditCoreAsync(request, account ?? throw new ArgumentNullException(nameof(account)), ct);

    private async Task<WorkItemEditReceipt?> RecoverWorkItemEditCoreAsync(WorkItemEditRecoveryRequest request, DashboardExportAccount? account, CancellationToken ct)
    {
        var normalized = WorkItemEditRecovery.Normalize(request);
        var url = QueryHelpers.AddQueryString($"/api/work-items/{normalized.WorkItemId:D}/edit-receipts", new Dictionary<string, string?>
        {
            ["projectId"] = normalized.ProjectId,
            ["requestId"] = normalized.RequestId,
            ["expectedRequestHash"] = normalized.ExpectedRequestHash,
            ["hashVersion"] = normalized.HashVersion
        });
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null; // Not proof the original request never arrived.
        await EnsureWorkItemResponseAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<WorkItemEditReceipt>(cancellationToken: ct);
    }

    private static async Task EnsureWorkItemResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            var code = root.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (code is not (SafeEditConflictCodes.MissingReadVersion or SafeEditConflictCodes.StaleReadVersion or
                SafeEditConflictCodes.RequestIdentityMismatch or SafeEditConflictCodes.RequiresReopen))
                throw new InvalidDataException("Edit conflict response is unsupported.");
            long? revision = root.TryGetProperty("currentRevision", out var current) && current.ValueKind == JsonValueKind.Number && current.TryGetInt64(out var parsed) && parsed > 0 ? parsed : null;
            throw new SafeEditConflictException(code, revision);
        }
        response.EnsureSuccessStatusCode();
    }

    public Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, CancellationToken cancellationToken)
        => GetMemoryDetailsCoreAsync(id, null, cancellationToken);

    public Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return GetMemoryDetailsCoreAsync(id, account, cancellationToken);
    }

    private async Task<MemoryDetailsResult?> GetMemoryDetailsCoreAsync(
        Guid id, DashboardExportAccount? account, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, $"/api/memories/{id}/details");
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadRequiredAsync<MemoryDetailsResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<MemoryDocument?> GetMemoryForEditAsync(string projectId, Guid memoryId, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
    {
        if (string.IsNullOrWhiteSpace(projectId) || memoryId == Guid.Empty)
            throw new ArgumentException("An explicit memory edit target is required.");
        using var message = new HttpRequestMessage(HttpMethod.Get, $"/api/memories/{memoryId:D}");
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var document = await response.Content.ReadFromJsonAsync<MemoryDocument>(cancellationToken: cancellationToken);
        return document is not null && document.Id == memoryId && ProjectContext.Matches(document.ProjectId, projectId)
            ? document : null;
    }

    public async Task<MemoryEditReceipt> ApplyMemoryEditAsync(MemoryEditCommand command, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
    {
        var normalized = MemoryEditContract.Normalize(command);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/memories/{normalized.MemoryId:D}/edits")
            {
                Content = JsonContent.Create(normalized)
            };
            if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
            using var response = await httpClient.SendAsync(message, cancellationToken);
            await EnsureMemoryEditResponseAsync(response, cancellationToken);
            return await response.Content.ReadFromJsonAsync<MemoryEditReceipt>(cancellationToken: cancellationToken)
                ?? throw new InvalidDataException("The memory edit receipt is unavailable.");
        }
        catch (NotSupportedException error)
        {
            throw new InvalidDataException("The memory edit response could not be decoded.", error);
        }
    }

    public async Task<MemoryEditReceipt?> RecoverMemoryEditAsync(MemoryEditRecoveryRequest request, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
    {
        var normalized = MemoryEditContract.Normalize(request);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/memories/{normalized.MemoryId:D}/edits/receipt")
        {
            Content = JsonContent.Create(normalized)
        };
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureMemoryEditResponseAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<MemoryEditReceipt>(cancellationToken: cancellationToken);
    }

    private static async Task EnsureMemoryEditResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            var root = document.RootElement;
            var code = root.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (code is not (SafeEditConflictCodes.MissingReadVersion or SafeEditConflictCodes.StaleReadVersion or
                SafeEditConflictCodes.RequestIdentityMismatch))
                throw new InvalidDataException("The memory edit conflict response is unsupported.");
            long? version = code == SafeEditConflictCodes.StaleReadVersion &&
                root.TryGetProperty("currentVersion", out var current) && current.ValueKind == JsonValueKind.Number &&
                current.TryGetInt32(out var parsed) && parsed > 0 ? parsed : null;
            throw new SafeEditConflictException(code, version);
        }
        response.EnsureSuccessStatusCode();
    }

    public Task<PagedResult<MemoryRevisionResult>?> GetMemoryRevisionsAsync(
        string projectId, Guid memoryId, int page, int pageSize, CancellationToken cancellationToken)
        => GetMemoryHistoryAsync<PagedResult<MemoryRevisionResult>>(
            QueryHelpers.AddQueryString($"/api/memories/{memoryId}/revisions", new Dictionary<string, string?>
            {
                ["projectId"] = projectId,
                ["page"] = page.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["pageSize"] = pageSize.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }), cancellationToken);

    public Task<MemoryRevisionBodyResult?> GetMemoryRevisionAsync(string projectId, Guid memoryId, Guid revisionId, CancellationToken cancellationToken)
        => GetMemoryHistoryAsync<MemoryRevisionBodyResult>(
            QueryHelpers.AddQueryString($"/api/memories/{memoryId}/revisions/{revisionId}", "projectId", projectId), cancellationToken);

    private async Task<T?> GetMemoryHistoryAsync<T>(string url, CancellationToken cancellationToken) where T : class
    {
        using var response = await httpClient.GetAsync(url, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return await ReadRequiredAsync<T>(response, cancellationToken);
    }

    public async Task<MemoryTransferDownloadResult> ExportMemoriesAsync(MemoryExportRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/memories/export") { Content = JsonContent.Create(request) };
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<MemoryTransferDownloadResult>(response, cancellationToken);
    }

    public Task<IReadOnlyList<UserPreferenceResult>> ExportPreferencesAsync(int limit, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        var url = QueryHelpers.AddQueryString("/api/user/preferences", new Dictionary<string, string?>
        {
            ["includeArchived"] = bool.TrueString,
            ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
        return GetRequiredAsync<IReadOnlyList<UserPreferenceResult>>(url, cancellationToken, exportAccount: account);
    }

    public async Task<MemoryImportPreviewResult> PreviewMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/memories/import/preview", request, cancellationToken);
        return await ReadRequiredAsync<MemoryImportPreviewResult>(response, cancellationToken);
    }

    public async Task<MemoryImportApplyResult> ApplyMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/memories/import/apply", request, cancellationToken);
        return await ReadRequiredAsync<MemoryImportApplyResult>(response, cancellationToken);
    }

    public Task<IReadOnlyList<UserPreferenceResult>> GetPreferencesAsync(UserPreferenceKind? kind, bool includeArchived, int limit, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
    {
        var query = new Dictionary<string, string?>
        {
            ["includeArchived"] = includeArchived.ToString(),
            ["limit"] = limit.ToString()
        };

        if (kind.HasValue)
        {
            query["kind"] = kind.Value.ToString();
        }

        return GetRequiredAsync<IReadOnlyList<UserPreferenceResult>>(
            QueryHelpers.AddQueryString("/api/user/preferences", query), cancellationToken,
            preserveFailureStatusCode ? FailureStatus.Direct : FailureStatus.None, account);
    }

    public async Task<UserPreferenceResult> UpsertPreferenceAsync(UserPreferenceUpsertRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/api/user/preferences") { Content = JsonContent.Create(request) };
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<UserPreferenceResult>(response, cancellationToken, preserveFailureStatusCode ? FailureStatus.Direct : FailureStatus.None);
    }

    public async Task<UserPreferenceResult> ArchivePreferenceAsync(Guid id, bool archived, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
    {
        using var message = new HttpRequestMessage(HttpMethod.Patch, $"/api/user/preferences/{id}") { Content = JsonContent.Create(new { archived }) };
        if (account is not null) message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<UserPreferenceResult>(response, cancellationToken, preserveFailureStatusCode ? FailureStatus.Direct : FailureStatus.None);
    }

    public Task<IReadOnlyList<LogEntryResult>> SearchLogsAsync(LogQueryRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => GetRequiredAsync<IReadOnlyList<LogEntryResult>>(BuildLogsUrl(request), cancellationToken, FailureStatus.Direct, account);

    public async Task<LogEntryResult?> GetLogAsync(long id, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/logs/{id}");
        if (account is not null) request.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadRequiredAsync<LogEntryResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<PagedResult<JobListItemResult>> GetJobsAsync(JobListRequest request, CancellationToken cancellationToken)
        => GetRequiredAsync<PagedResult<JobListItemResult>>(BuildJobsUrl(request), cancellationToken, FailureStatus.Direct);

    public Task<PagedResult<JobListItemResult>> GetJobsAsync(JobListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetRequiredAsync<PagedResult<JobListItemResult>>(BuildJobsUrl(request), cancellationToken, FailureStatus.Direct, account);

    public Task<JobResult> GetJobAsync(Guid id, DashboardExportAccount? account, CancellationToken cancellationToken)
        => GetRequiredAsync<JobResult>($"/api/jobs/{id:D}", cancellationToken, FailureStatus.Direct, account);

    public async Task<EnqueueReindexResult> EnqueueReindexAsync(EnqueueReindexRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/jobs/reindex", request, cancellationToken);
        return await ReadRequiredAsync<EnqueueReindexResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<EnqueueReindexResult> EnqueueReindexAsync(EnqueueReindexRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<EnqueueReindexRequest, EnqueueReindexResult>("/api/jobs/reindex", request, account, cancellationToken);

    public async Task<EnqueueSummaryRefreshResult> EnqueueSummaryRefreshAsync(EnqueueSummaryRefreshRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        if (account is not null)
            return await PostAccountBoundAsync<EnqueueSummaryRefreshRequest, EnqueueSummaryRefreshResult>(
                "/api/jobs/summary-refresh", request, account, cancellationToken);

        using var response = await httpClient.PostAsJsonAsync("/api/jobs/summary-refresh", request, cancellationToken);
        return await ReadRequiredAsync<EnqueueSummaryRefreshResult>(response, cancellationToken);
    }

    public Task<MaintenanceStatusResult> GetMaintenanceStatusAsync(CancellationToken cancellationToken)
        => GetRequiredAsync<MaintenanceStatusResult>("/api/maintenance/status", cancellationToken, FailureStatus.Direct);

    public Task<MaintenanceStatusResult> GetMaintenanceStatusAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => GetRequiredAsync<MaintenanceStatusResult>("/api/maintenance/status", cancellationToken, FailureStatus.Direct, account);

    public async Task<MaintenanceStatusResult> ScheduleMaintenanceAsync(MaintenanceWindowRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/maintenance/windows", request, cancellationToken);
        return await ReadRequiredAsync<MaintenanceStatusResult>(response, cancellationToken);
    }

    public Task<MaintenanceStatusResult> ScheduleMaintenanceAsync(MaintenanceWindowRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<MaintenanceWindowRequest, MaintenanceStatusResult>("/api/maintenance/windows", request, account, cancellationToken);

    public async Task<MaintenanceStatusResult> StartMaintenanceDrainAsync(Guid? runId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(BuildMaintenanceRunActionUrl(runId, "drain"), null, cancellationToken);
        return await ReadRequiredAsync<MaintenanceStatusResult>(response, cancellationToken);
    }

    public Task<MaintenanceStatusResult> StartMaintenanceDrainAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostMaintenanceActionAsync(runId, "drain", account, cancellationToken);

    public async Task<MaintenanceStatusResult> StartMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(BuildMaintenanceRunActionUrl(runId, "start"), null, cancellationToken);
        return await ReadRequiredAsync<MaintenanceStatusResult>(response, cancellationToken);
    }

    public Task<MaintenanceStatusResult> StartMaintenanceAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostMaintenanceActionAsync(runId, "start", account, cancellationToken);

    public async Task<MaintenanceStatusResult> CompleteMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(BuildMaintenanceRunActionUrl(runId, "complete"), null, cancellationToken);
        return await ReadRequiredAsync<MaintenanceStatusResult>(response, cancellationToken);
    }

    public Task<MaintenanceStatusResult> CompleteMaintenanceAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostMaintenanceActionAsync(runId, "complete", account, cancellationToken);

    public async Task<MaintenanceStatusResult> CancelMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync(BuildMaintenanceRunActionUrl(runId, "cancel"), null, cancellationToken);
        return await ReadRequiredAsync<MaintenanceStatusResult>(response, cancellationToken);
    }

    public Task<MaintenanceStatusResult> CancelMaintenanceAsync(Guid? runId, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostMaintenanceActionAsync(runId, "cancel", account, cancellationToken);

    private async Task<MaintenanceStatusResult> PostMaintenanceActionAsync(Guid? runId, string action, DashboardExportAccount account, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, BuildMaintenanceRunActionUrl(runId, action));
        message.Options.Set(DashboardExportAccount.RequestOption, account);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        return await ReadRequiredAsync<MaintenanceStatusResult>(response, cancellationToken);
    }

    public Task<IReadOnlyList<MaintenanceRunResult>> GetMaintenanceRunsAsync(int limit, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<MaintenanceRunResult>>(BuildMaintenanceRunsUrl(limit), cancellationToken, FailureStatus.Direct);

    public Task<IReadOnlyList<MaintenanceRunResult>> GetMaintenanceRunsAsync(int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<MaintenanceRunResult>>(BuildMaintenanceRunsUrl(limit), cancellationToken, FailureStatus.Direct, account);

    private static string BuildMaintenanceRunsUrl(int limit)
        => QueryHelpers.AddQueryString("/api/maintenance/runs", "limit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public async Task<MemoryDataRetentionRunResult> RunMemoryDataRetentionAsync(MemoryDataRetentionRunRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/maintenance/memory-data-retention/run", request, cancellationToken);
        return await ReadRequiredAsync<MemoryDataRetentionRunResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<MemoryDataRetentionRunResult> RunMemoryDataRetentionAsync(MemoryDataRetentionRunRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PostAccountBoundAsync<MemoryDataRetentionRunRequest, MemoryDataRetentionRunResult>("/api/maintenance/memory-data-retention/run", request, account, cancellationToken);

    public Task<IReadOnlyList<SourceConnectionResult>> GetSourcesAsync(SourceListRequest request, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<SourceConnectionResult>>(BuildSourcesUrl(request), cancellationToken, FailureStatus.Direct);

    public async Task<SourceConnectionResult> CreateSourceAsync(SourceConnectionCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/sources", request, cancellationToken);
        return await ReadRequiredAsync<SourceConnectionResult>(response, cancellationToken);
    }

    public async Task<SourceConnectionResult> UpdateSourceAsync(SourceConnectionUpdateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PatchAsJsonAsync($"/api/sources/{request.Id}", new
        {
            request.Name,
            request.ConfigJson,
            request.SecretJson,
            request.Enabled,
            request.ProjectId
        }, cancellationToken);
        return await ReadRequiredAsync<SourceConnectionResult>(response, cancellationToken);
    }

    public async Task<EnqueueSourceSyncResult> SyncSourceAsync(Guid id, SourceSyncRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/sources/{id}/sync", new
        {
            request.Trigger,
            request.Force,
            request.ProjectId
        }, cancellationToken);
        return await ReadRequiredAsync<EnqueueSourceSyncResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<IReadOnlyList<SourceSyncRunResult>> GetSourceRunsAsync(Guid id, string? projectId, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["projectId"] = projectId
        };

        return GetRequiredAsync<IReadOnlyList<SourceSyncRunResult>>(QueryHelpers.AddQueryString($"/api/sources/{id}/runs", query), cancellationToken);
    }

    public Task<IReadOnlyList<GovernanceFindingResult>> GetGovernanceFindingsAsync(GovernanceFindingListRequest request, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<GovernanceFindingResult>>(BuildGovernanceUrl(request), cancellationToken, FailureStatus.Direct);

    public async Task<GovernanceAnalyzeResult> AnalyzeGovernanceAsync(GovernanceAnalyzeRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/governance/analyze", request, cancellationToken);
        return await ReadRequiredAsync<GovernanceAnalyzeResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<GovernanceFindingResult> AcceptGovernanceFindingAsync(Guid id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/governance/findings/{id}/accept", null, cancellationToken);
        return await ReadRequiredAsync<GovernanceFindingResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<GovernanceFindingResult> DismissGovernanceFindingAsync(Guid id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/governance/findings/{id}/dismiss", null, cancellationToken);
        return await ReadRequiredAsync<GovernanceFindingResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<IReadOnlyList<EvaluationSuiteResult>> GetEvaluationSuitesAsync(string projectId, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<EvaluationSuiteResult>>(QueryHelpers.AddQueryString("/api/evaluation/suites", new Dictionary<string, string?> { ["projectId"] = projectId }), cancellationToken, FailureStatus.Direct);

    public async Task<EvaluationSuiteResult> CreateEvaluationSuiteAsync(EvaluationSuiteCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/evaluation/suites", request, cancellationToken);
        return await ReadRequiredAsync<EvaluationSuiteResult>(response, cancellationToken);
    }

    public async Task<EvaluationRunResult> RunEvaluationAsync(EvaluationRunRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/evaluation/runs", request, cancellationToken);
        return await ReadRequiredAsync<EvaluationRunResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<EvaluationRunResult?> GetEvaluationRunAsync(Guid id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync($"/api/evaluation/runs/{id}", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        return await ReadRequiredAsync<EvaluationRunResult>(response, cancellationToken);
    }

    public Task<IReadOnlyList<SuggestedActionResult>> GetSuggestedActionsAsync(SuggestedActionListRequest request, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<SuggestedActionResult>>(BuildActionsUrl(request), cancellationToken, FailureStatus.Direct);

    public async Task<SuggestedActionMutationResult> AcceptSuggestedActionAsync(Guid id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/actions/{id}/accept", null, cancellationToken);
        return await ReadRequiredAsync<SuggestedActionMutationResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public async Task<SuggestedActionResult> DismissSuggestedActionAsync(Guid id, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/actions/{id}/dismiss", null, cancellationToken);
        return await ReadRequiredAsync<SuggestedActionResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<IReadOnlyList<TenantResult>> GetTenantsAsync(bool includeArchived, int limit, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<TenantResult>>(QueryHelpers.AddQueryString("/api/security/tenants", new Dictionary<string, string?>
        {
            ["includeArchived"] = includeArchived.ToString(),
            ["limit"] = limit.ToString()
        }), cancellationToken);

    public async Task<TenantResult> CreateTenantAsync(TenantCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/security/tenants", request, cancellationToken);
        return await ReadSecurityCommandAsync<TenantResult>(response, "tenant", cancellationToken);
    }

    public Task<IReadOnlyList<TenantUserResult>> GetTenantUsersAsync(Guid tenantId, bool includeArchived, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<TenantUserResult>>(QueryHelpers.AddQueryString($"/api/security/tenants/{tenantId}/users", new Dictionary<string, string?>
        {
            ["includeArchived"] = includeArchived.ToString()
        }), cancellationToken);

    public async Task<TenantUserResult> CreateTenantUserAsync(TenantUserCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/security/tenants/{request.TenantId}/users", new
        {
            request.Username,
            request.DisplayName,
            request.Email,
            request.Role,
            Password = request.PasswordHash
        }, cancellationToken);
        return await ReadSecurityCommandAsync<TenantUserResult>(response, "user", cancellationToken);
    }

    public Task<IReadOnlyList<TenantProjectGrantResult>> GetTenantProjectGrantsAsync(Guid tenantId, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<TenantProjectGrantResult>>($"/api/security/tenants/{tenantId}/project-grants", cancellationToken);

    public async Task<TenantProjectGrantResult> UpsertTenantProjectGrantAsync(TenantProjectGrantUpsertRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PutAsJsonAsync($"/api/security/tenants/{request.TenantId}/project-grants/{Uri.EscapeDataString(request.ProjectId)}", new
        {
            request.CanRead,
            request.CanWrite,
            request.CanManageTokens
        }, cancellationToken);
        return await ReadSecurityCommandAsync<TenantProjectGrantResult>(response, "projectGrant", cancellationToken);
    }

    public Task<IReadOnlyList<ApiTokenResult>> GetApiTokensAsync(Guid tenantId, bool includeRevoked, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<ApiTokenResult>>(QueryHelpers.AddQueryString($"/api/security/tenants/{tenantId}/tokens", new Dictionary<string, string?>
        {
            ["includeRevoked"] = includeRevoked.ToString()
        }), cancellationToken, FailureStatus.Direct);

    public async Task<ApiTokenCreatedResult> CreateApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync($"/api/security/tenants/{request.TenantId}/tokens", new
        {
            request.OwnerUserId,
            request.Name,
            request.Notes,
            request.Scopes,
            request.AllowedProjectIds,
            request.ExpiresAt
        }, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenCreatedResult>(response, "token", cancellationToken);
    }

    public async Task<ApiTokenResult> UpdateApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PatchAsJsonAsync($"/api/security/tokens/{tokenId}", request, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenResult>(response, "token", cancellationToken);
    }

    public async Task<ApiTokenResult> RevokeApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/security/tokens/{tokenId}/revoke", null, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenResult>(response, "token", cancellationToken);
    }

    public async Task<ApiTokenCreatedResult> RegenerateApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/security/tokens/{tokenId}/regenerate", null, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenCreatedResult>(response, "token", cancellationToken);
    }

    public Task<IReadOnlyList<SecurityAuditEventResult>> GetSecurityAuditEventsAsync(Guid? tenantId, int limit, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string?>
        {
            ["limit"] = limit.ToString()
        };

        if (tenantId.HasValue)
        {
            query["tenantId"] = tenantId.Value.ToString();
        }

        return GetRequiredAsync<IReadOnlyList<SecurityAuditEventResult>>(QueryHelpers.AddQueryString("/api/security/audit-events", query), cancellationToken);
    }

    public Task<CurrentUserResult> GetCurrentUserAsync(CancellationToken cancellationToken)
        => GetRequiredAsync<CurrentUserResult>("/api/me", cancellationToken);

    public Task<IReadOnlyList<ApiTokenResult>> GetMyApiTokensAsync(bool includeRevoked, CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<ApiTokenResult>>(QueryHelpers.AddQueryString("/api/me/tokens", new Dictionary<string, string?>
        {
            ["includeRevoked"] = includeRevoked.ToString()
        }), cancellationToken, FailureStatus.Direct);

    public async Task<ApiTokenCreatedResult> CreateMyApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync("/api/me/tokens", new
        {
            request.Name,
            request.Notes,
            request.Scopes,
            request.AllowedProjectIds,
            request.ExpiresAt
        }, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenCreatedResult>(response, "token", cancellationToken);
    }

    public async Task<ApiTokenResult> UpdateMyApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PatchAsJsonAsync($"/api/me/tokens/{tokenId}", request, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenResult>(response, "token", cancellationToken);
    }

    public async Task<ApiTokenResult> RevokeMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/me/tokens/{tokenId}/revoke", null, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenResult>(response, "token", cancellationToken);
    }

    public async Task<ApiTokenCreatedResult> RegenerateMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsync($"/api/me/tokens/{tokenId}/regenerate", null, cancellationToken);
        return await ReadSecurityCommandAsync<ApiTokenCreatedResult>(response, "token", cancellationToken);
    }

    private static async Task<T> ReadSecurityCommandAsync<T>(HttpResponseMessage response, string field, CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            HttpValidationProblemDetails? problem;
            try
            {
                problem = await response.Content.ReadFromJsonAsync<HttpValidationProblemDetails>(cancellationToken);
            }
            catch (JsonException)
            {
                problem = null;
            }

            if (problem?.Errors.TryGetValue(field, out var messages) == true)
            {
                foreach (var message in messages ?? [])
                {
                    if (SecurityCommandValidationException.Translate(field, message) is { } localized)
                        throw new SecurityCommandValidationException(localized);
                }
            }
        }

        return await ReadRequiredAsync<T>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<IReadOnlyList<StorageTableSummaryResult>> GetStorageTablesAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => GetRequiredAsync<IReadOnlyList<StorageTableSummaryResult>>("/api/storage/tables", cancellationToken, FailureStatus.Direct, account);

    public Task<StorageTableRowsResult> GetStorageRowsAsync(StorageRowsRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => GetRequiredAsync<StorageTableRowsResult>(BuildStorageRowsUrl(request), cancellationToken, FailureStatus.Direct, account);

    public async Task<PerformanceMeasureResult> MeasurePerformanceAsync(PerformanceMeasureRequest request, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
    {
        if (account is not null)
            return await PostAccountBoundAsync<PerformanceMeasureRequest, PerformanceMeasureResult>("/api/performance/measure",
                request, account, cancellationToken);
        using var response = await httpClient.PostAsJsonAsync("/api/performance/measure", request, cancellationToken);
        return await ReadRequiredAsync<PerformanceMeasureResult>(response, cancellationToken, FailureStatus.Direct);
    }

    public Task<AgentConnectivitySettingsResult> GetAgentConnectivitySettingsAsync(CancellationToken cancellationToken)
        => GetRequiredAsync<AgentConnectivitySettingsResult>("/api/agent-connectivity/settings", cancellationToken, FailureStatus.LegacyInventory);

    public Task<AgentConnectivityStatusResult> GetAgentConnectivityStatusAsync(string? projectId, CancellationToken cancellationToken)
        => GetRequiredAsync<AgentConnectivityStatusResult>(
            QueryHelpers.AddQueryString("/api/agent-connectivity/status", new Dictionary<string, string?>
            {
                ["projectId"] = projectId
            }),
            cancellationToken, FailureStatus.LegacyInventory);

    public Task<IReadOnlyList<AgentConnectivitySummaryResult>> GetAgentConnectivitySummariesAsync(
        AgentConnectivitySummaryQuery request,
        CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<AgentConnectivitySummaryResult>>(
            BuildAgentConnectivitySummariesUrl(request), cancellationToken, FailureStatus.LegacyInventory);

    public Task<IReadOnlyList<AgentConnectivityRecentObservationResult>> GetRecentAgentConnectivityObservationsAsync(
        string? projectId,
        string? agentId,
        int limit,
        CancellationToken cancellationToken)
        => GetRequiredAsync<IReadOnlyList<AgentConnectivityRecentObservationResult>>(
            QueryHelpers.AddQueryString("/api/agent-connectivity/recent", new Dictionary<string, string?>
            {
                ["projectId"] = projectId,
                ["agentId"] = agentId,
                ["limit"] = limit.ToString()
            }),
            cancellationToken, FailureStatus.LegacyInventory);

    private enum FailureStatus { None, ForbiddenOnly, Direct, LegacyInventory }

    internal static HttpRequestException? GetInventoryHttpFailure(Exception exception) => exception switch
    {
        HttpRequestException failure => failure,
        InvalidOperationException { InnerException: HttpRequestException failure } => failure,
        _ => null
    };

    private Task<T> GetRequiredAsync<T>(string url, CancellationToken cancellationToken, FailureStatus failureStatus = FailureStatus.None, DashboardExportAccount? exportAccount = null)
        => GetAndReadAsync<T>(url, cancellationToken, failureStatus, exportAccount);

    private async Task<T> GetAndReadAsync<T>(string url, CancellationToken cancellationToken, FailureStatus failureStatus, DashboardExportAccount? exportAccount)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (exportAccount is not null) request.Options.Set(DashboardExportAccount.RequestOption, exportAccount);
                using var response = await httpClient.SendAsync(request, cancellationToken);
                if (attempt < MaxGetAttempts && IsTransientStatusCode(response.StatusCode))
                {
                    await DelayBeforeRetryAsync(attempt, cancellationToken);
                    continue;
                }

                return await ReadRequiredAsync<T>(response, cancellationToken, failureStatus);
            }
            catch (Exception ex) when (!(failureStatus != FailureStatus.None &&
                ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }) &&
                ShouldRetryGet(ex, cancellationToken, attempt))
            {
                await DelayBeforeRetryAsync(attempt, cancellationToken);
            }
        }
    }

    private static bool ShouldRetryGet(Exception exception, CancellationToken cancellationToken, int attempt)
        => attempt < MaxGetAttempts &&
            !cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or TaskCanceledException;

    internal static bool IsTransientStatusCode(HttpStatusCode statusCode)
        => statusCode is
            HttpStatusCode.RequestTimeout or
            HttpStatusCode.BadGateway or
            HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout;

    private static Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        var delay = TimeSpan.FromMilliseconds(attempt * 150);
        return Task.Delay(delay, cancellationToken);
    }

    private static async Task<T> ReadRequiredAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken, FailureStatus failureStatus = FailureStatus.None)
    {
        if (!response.IsSuccessStatusCode)
        {
            var message = await BuildApiErrorMessageAsync(response, cancellationToken);
            if (failureStatus == FailureStatus.Direct || (failureStatus != FailureStatus.None && response.StatusCode == HttpStatusCode.Forbidden))
                throw new HttpRequestException(message, null, response.StatusCode);
            if (failureStatus == FailureStatus.LegacyInventory)
                throw new InvalidOperationException(message, new HttpRequestException(message, null, response.StatusCode));
            throw new InvalidOperationException(message);
        }

        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException($"ContextHub API returned an empty payload for '{typeof(T).Name}'.");
    }

    private static async Task<string> BuildApiErrorMessageAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var prefix = $"API 回應 {(int)response.StatusCode} {response.StatusCode}";
        var payload = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return $"{prefix}。";
        }

        if (TryExtractProblemDetails(payload, out var detail))
        {
            return $"{prefix}：{detail}";
        }

        var singleLine = payload
            .ReplaceLineEndings(" ")
            .Trim();

        if (singleLine.Length > 280)
        {
            singleLine = $"{singleLine[..280].TrimEnd()}…";
        }

        return $"{prefix}：{singleLine}";
    }

    private static bool TryExtractProblemDetails(string payload, out string detail)
    {
        detail = string.Empty;

        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            var parts = new List<string>();

            if (root.TryGetProperty("title", out var titleElement))
            {
                var title = titleElement.GetString();
                if (!string.IsNullOrWhiteSpace(title))
                {
                    parts.Add(title.Trim());
                }
            }

            if (root.TryGetProperty("detail", out var detailElement))
            {
                var problemDetail = detailElement.GetString();
                if (!string.IsNullOrWhiteSpace(problemDetail))
                {
                    parts.Add(problemDetail.Trim());
                }
            }

            if (root.TryGetProperty("errors", out var errorsElement) && errorsElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in errorsElement.EnumerateObject())
                {
                    var messages = property.Value.ValueKind == JsonValueKind.Array
                        ? property.Value.EnumerateArray()
                            .Select(item => item.GetString())
                            .Where(item => !string.IsNullOrWhiteSpace(item))
                            .Select(item => item!.Trim())
                            .ToArray()
                        : [];

                    if (messages.Length == 0)
                    {
                        continue;
                    }

                    parts.Add($"{property.Name}: {string.Join("、", messages)}");
                }
            }

            if (parts.Count == 0)
            {
                return false;
            }

            detail = string.Join(" ", parts);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string BuildMemoriesUrl(MemoryListRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["query"] = request.Query,
            ["scope"] = request.Scope?.ToString(),
            ["memoryType"] = request.MemoryType?.ToString(),
            ["status"] = request.Status?.ToString(),
            ["sourceType"] = request.SourceType,
            ["tag"] = request.Tag,
            ["projectId"] = request.ProjectId,
            ["projectQuery"] = request.ProjectQuery,
            ["includedProjectIds"] = request.IncludedProjectIds is null ? null : string.Join(",", request.IncludedProjectIds),
            ["queryMode"] = request.QueryMode.ToString(),
            ["useSummaryLayer"] = request.UseSummaryLayer.ToString(),
            ["page"] = request.Page.ToString(),
            ["pageSize"] = request.PageSize.ToString()
        };

        return QueryHelpers.AddQueryString("/api/memories", query);
    }

    private static string BuildMemoryGraphUrl(MemoryGraphRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["query"] = request.Query,
            ["tag"] = request.Tag,
            ["projectId"] = request.ProjectId,
            ["projectQuery"] = request.ProjectQuery,
            ["includedProjectIds"] = request.IncludedProjectIds is null ? null : string.Join(",", request.IncludedProjectIds),
            ["queryMode"] = request.QueryMode.ToString(),
            ["useSummaryLayer"] = request.UseSummaryLayer.ToString(),
            ["graphMode"] = request.GraphMode.ToString(),
            ["maxNodes"] = request.MaxNodes.ToString(),
            ["includeSimilarity"] = request.IncludeSimilarity.ToString(),
            ["scope"] = request.Scope?.ToString(),
            ["memoryType"] = request.MemoryType?.ToString(),
            ["status"] = request.Status?.ToString(),
            ["sourceType"] = request.SourceType
        };

        return QueryHelpers.AddQueryString("/api/memories/graph", query);
    }

    private static string BuildJobsUrl(JobListRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["status"] = request.Status?.ToString(),
            ["jobType"] = request.JobType?.ToString(),
            ["page"] = request.Page.ToString(),
            ["pageSize"] = request.PageSize.ToString()
        };

        return QueryHelpers.AddQueryString("/api/jobs", query);
    }

    private static string BuildMaintenanceRunActionUrl(Guid? runId, string action)
        => runId.HasValue
            ? $"/api/maintenance/windows/{runId.Value:D}/{action}"
            : $"/api/maintenance/windows/current/{action}";

    private static string BuildLogsUrl(LogQueryRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["query"] = request.Query,
            ["serviceName"] = request.ServiceName,
            ["level"] = request.Level,
            ["traceId"] = request.TraceId,
            ["requestId"] = request.RequestId,
            ["from"] = request.From?.ToString("O"),
            ["to"] = request.To?.ToString("O"),
            ["limit"] = request.Limit.ToString()
        };

        return QueryHelpers.AddQueryString("/api/logs/search", query);
    }

    private static string BuildStorageRowsUrl(StorageRowsRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["query"] = request.Query,
            ["column"] = request.Column,
            ["page"] = request.Page.ToString(),
            ["pageSize"] = request.PageSize.ToString()
        };

        return QueryHelpers.AddQueryString($"/api/storage/{request.Table}", query);
    }

    private static string BuildAgentConnectivitySummariesUrl(AgentConnectivitySummaryQuery request)
    {
        var query = new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["agentId"] = request.AgentId,
            ["mcpMethod"] = request.McpMethod,
            ["fromUtc"] = request.FromUtc?.ToString("O"),
            ["toUtc"] = request.ToUtc?.ToString("O"),
            ["limit"] = request.Limit.ToString()
        };

        return QueryHelpers.AddQueryString("/api/agent-connectivity/summaries", query);
    }

    private static string BuildSourcesUrl(SourceListRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["enabled"] = request.Enabled?.ToString(),
            ["sourceKind"] = request.SourceKind?.ToString()
        };

        return QueryHelpers.AddQueryString("/api/sources", query);
    }

    private static string BuildGovernanceUrl(GovernanceFindingListRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["type"] = request.Type?.ToString(),
            ["status"] = request.Status?.ToString(),
            ["limit"] = request.Limit.ToString(),
            ["offset"] = request.Offset == 0 ? null : request.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

        return QueryHelpers.AddQueryString("/api/governance/findings", query);
    }

    private static string BuildActionsUrl(SuggestedActionListRequest request)
    {
        var query = new Dictionary<string, string?>
        {
            ["projectId"] = request.ProjectId,
            ["status"] = request.Status?.ToString(),
            ["type"] = request.Type?.ToString(),
            ["limit"] = request.Limit.ToString(),
            ["offset"] = request.Offset == 0 ? null : request.Offset.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };

        return QueryHelpers.AddQueryString("/api/actions", query);
    }
}

internal sealed class ConditionalSkillIndexConflictException()
    : HttpRequestException("The active Skill search generation changed.", null, HttpStatusCode.Conflict);

internal sealed class ConditionalSkillIndexUnavailableException(HttpStatusCode statusCode)
    : HttpRequestException("Conditional Skill search generation switch is unavailable.", null, statusCode);
