using System.Globalization;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Memory.Application;

internal static class ManagedFileQuarantineRescanApproval
{
    internal const string ReasonPrefix = "ExternalApprovalVerifiedRescanRequired:";

    internal static string ReasonForRevision(long revision)
        => ReasonPrefix + revision.ToString(CultureInfo.InvariantCulture);

    internal static IQueryable<FileAccessEvent> Records(IQueryable<FileAccessEvent> events, Guid? tenantId, Guid fileId, Guid versionId)
        => events.AsNoTracking().Where(approval => approval.TenantId == tenantId && approval.FileAssetId == fileId &&
            approval.FileVersionId == versionId && approval.Operation == FileOperation.SecurityRelease && approval.Allowed);
}
