using System.Security.Cryptography;
using System.Text.Json;

namespace Memory.Application;

internal sealed record TopologyImpactApprovalProof(
    Guid TenantId, Guid OwnerUserId, string SessionId, string ParentKey, string ChildKey,
    string Dimension, long Revision, DateTimeOffset ExpiresAt, byte[] SnapshotDigest)
{
    private const string Purpose = "ContextHub.TopologyDisablePreview.v1";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    internal static TopologyImpactApprovalProof Create(
        TopologyImpactCoverageRequest request, ContextHubRequestActor actor, TopologyImpactCoverageSnapshot snapshot, DateTimeOffset now)
        => new(actor.TenantId!.Value, actor.UserId!.Value, actor.AuthenticationSessionId,
            ProjectContext.IdentityKey(request.ParentProjectId), ProjectContext.IdentityKey(request.ChildProjectId),
            request.Dimension, request.ExpectedRevision, now.Add(Lifetime), Digest(snapshot));

    internal string Protect(ISecretProtector protector)
        => protector.ProtectForPurpose(JsonSerializer.Serialize(this), Purpose);

    internal static TopologyImpactApprovalProof Read(
        string token, ISecretProtector protector, TopologyImpactCoverageRequest request,
        ContextHubRequestActor actor, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096)
            throw Conflict();

        TopologyImpactApprovalProof? proof;
        try
        {
            proof = JsonSerializer.Deserialize<TopologyImpactApprovalProof>(protector.UnprotectForPurpose(token, Purpose));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or JsonException)
        {
            throw Conflict();
        }

        if (proof is null || proof.SnapshotDigest is not { Length: 32 } || proof.ExpiresAt <= now ||
            proof.TenantId != actor.TenantId || proof.OwnerUserId != actor.UserId ||
            !string.Equals(proof.SessionId, actor.AuthenticationSessionId, StringComparison.Ordinal) ||
            proof.ParentKey != ProjectContext.IdentityKey(request.ParentProjectId) ||
            proof.ChildKey != ProjectContext.IdentityKey(request.ChildProjectId) || proof.Dimension != request.Dimension ||
            proof.Revision != request.ExpectedRevision)
            throw Conflict();

        return proof;
    }

    internal void RequireCurrent(TopologyImpactCoverageSnapshot snapshot, DateTimeOffset now)
    {
        if (ExpiresAt <= now || !CryptographicOperations.FixedTimeEquals(SnapshotDigest, Digest(snapshot)))
            throw Conflict();
    }

    private static byte[] Digest(TopologyImpactCoverageSnapshot snapshot)
        => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            snapshot.TargetEdgeId,
            Edges = snapshot.Edges.OrderBy(row => row.Id),
            Rules = snapshot.Rules.OrderBy(row => row.OwnerUserId)
                .ThenBy(row => row.Rule.ProjectId, StringComparer.Ordinal)
                .ThenBy(row => row.Rule.PrincipalId, StringComparer.Ordinal)
                .ThenBy(row => row.Rule.Right, StringComparer.Ordinal)
                .ThenBy(row => row.Rule.Effect).ThenBy(row => row.Rule.Source),
            Versions = snapshot.Versions.OrderBy(row => row.Id)
        }));

    private static SafeEditConflictException Conflict()
        => new(SafeEditConflictCodes.StaleReadVersion);
}
