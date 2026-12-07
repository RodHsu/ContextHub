using System.Security.Cryptography;
using System.Text.Json;
using Memory.Application;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.JSInterop;

namespace Memory.Dashboard.Services;

internal interface IWorkItemEditBrowserRecoveryStore
{
    Task<WorkItemEditRecoveryCheckpoint?> ReadAsync(string identity, string project, Guid workItemId, CancellationToken ct);
    Task<WorkItemEditRecoveryCheckpoint?> ReserveAsync(WorkItemEditRecoveryCheckpoint checkpoint, CancellationToken ct);
    Task ClearAsync(WorkItemEditRecoveryCheckpoint checkpoint, CancellationToken ct);
    Task EnsureCurrentIdentityAsync(string identity);
}

internal sealed class WorkItemEditBrowserRecoveryStore(IJSRuntime js, IDataProtectionProvider protection,
    AuthenticationStateProvider authentication) : IWorkItemEditBrowserRecoveryStore
{
    private const string Purpose = "ContextHub.Dashboard.WorkItemEditRecovery.v1";
    private const string StoragePrefix = "contexthub:workitem-recovery:v1:";

    public async Task<WorkItemEditRecoveryCheckpoint?> ReadAsync(string identity, string project, Guid workItemId, CancellationToken ct)
    {
        await EnsureCurrentIdentityAsync(identity);
        var key = Key(identity, project, workItemId);
        var stored = await js.InvokeAsync<string?>("contextHubWorkItemRecovery.read", ct, key);
        await EnsureCurrentIdentityAsync(identity);
        return stored is null ? null : Decode(stored, key, identity, project, workItemId);
    }

    public async Task<WorkItemEditRecoveryCheckpoint?> ReserveAsync(WorkItemEditRecoveryCheckpoint checkpoint, CancellationToken ct)
    {
        await EnsureCurrentIdentityAsync(checkpoint.IdentityKey);
        var key = Key(checkpoint.IdentityKey, checkpoint.ProjectId, checkpoint.WorkItemId);
        var ciphertext = protection.CreateProtector(Purpose, key).Protect(JsonSerializer.Serialize(checkpoint));
        var existing = await js.InvokeAsync<string?>("contextHubWorkItemRecovery.reserve", ct, key, ciphertext);
        await EnsureCurrentIdentityAsync(checkpoint.IdentityKey);
        return existing is null ? null : Decode(existing, key, checkpoint.IdentityKey, checkpoint.ProjectId, checkpoint.WorkItemId);
    }

    public async Task ClearAsync(WorkItemEditRecoveryCheckpoint checkpoint, CancellationToken ct)
    {
        await EnsureCurrentIdentityAsync(checkpoint.IdentityKey);
        var key = Key(checkpoint.IdentityKey, checkpoint.ProjectId, checkpoint.WorkItemId);
        var stored = await js.InvokeAsync<string?>("contextHubWorkItemRecovery.read", ct, key);
        await EnsureCurrentIdentityAsync(checkpoint.IdentityKey);
        if (stored is null) return;
        var current = Decode(stored, key, checkpoint.IdentityKey, checkpoint.ProjectId, checkpoint.WorkItemId);
        if (current.RequestId != checkpoint.RequestId || current.ExpectedRequestHash != checkpoint.ExpectedRequestHash ||
            current.HashVersion != checkpoint.HashVersion ||
            !await js.InvokeAsync<bool>("contextHubWorkItemRecovery.clearIfMatching", ct, key, stored))
            throw new InvalidOperationException("The persisted edit identity cannot be cleared.");
        await EnsureCurrentIdentityAsync(checkpoint.IdentityKey);
    }

    public async Task EnsureCurrentIdentityAsync(string identity)
    {
        var state = await authentication.GetAuthenticationStateAsync();
        if (string.IsNullOrEmpty(identity) || WorkItemEditorIdentity.SubjectKey(state.User) != identity)
            throw new UnauthorizedAccessException("The trusted editor identity changed.");
    }

    private WorkItemEditRecoveryCheckpoint Decode(string ciphertext, string key, string identity, string project, Guid workItemId)
    {
        if (ciphertext.Length is 0 or > 4096) throw new InvalidDataException("Invalid protected recovery record.");
        var value = JsonSerializer.Deserialize<WorkItemEditRecoveryCheckpoint>(protection.CreateProtector(Purpose, key).Unprotect(ciphertext));
        if (value is null || value.IdentityKey != identity || value.WorkItemId != workItemId ||
            !ProjectContext.Matches(value.ProjectId, project))
            throw new InvalidDataException("The protected recovery scope does not match.");

        var normalized = WorkItemEditRecovery.Normalize(new(value.ProjectId, value.WorkItemId,
            value.RequestId, value.ExpectedRequestHash, value.HashVersion));
        return value with { ProjectId = normalized.ProjectId, RequestId = normalized.RequestId, ExpectedRequestHash = normalized.ExpectedRequestHash };
    }

    private static string Key(string identity, string project, Guid workItemId)
        => StoragePrefix + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { identity, project = ProjectContext.IdentityKey(project), workItemId }))).ToLowerInvariant();
}
