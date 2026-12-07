using System.Security.Claims;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.JSInterop;

namespace Memory.DashboardTests;

public sealed class WorkItemEditBrowserRecoveryStoreTests
{
    [Fact]
    public async Task Scope_and_current_authority_isolate_receipts_in_the_same_tab()
    {
        var auth = new BrowserAuthentication();
        var js = new SessionStorage();
        var provider = new EphemeralDataProtectionProvider();
        var store = new WorkItemEditBrowserRecoveryStore(js, provider, auth);
        var first = Checkpoint(auth.Identity);
        await store.ReserveAsync(first, default);
        var saved = js.Entries.Should().ContainSingle().Which;
        saved.Key.Should().NotContain(first.IdentityKey).And.NotContain(first.ProjectId);
        saved.Value.Should().NotContain(first.RequestId).And.NotContain(first.ExpectedRequestHash);

        auth.User = BrowserAuthentication.CreateUser();
        var other = first with { IdentityKey = auth.Identity, RequestId = "other-request" };
        (await store.ReadAsync(other.IdentityKey, "CONTEXTHUB", other.WorkItemId, default)).Should().BeNull();
        await FluentActions.Awaiting(() => store.ReadAsync(first.IdentityKey, first.ProjectId, first.WorkItemId, default))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        await store.ReserveAsync(other, default);
        var reopened = new WorkItemEditBrowserRecoveryStore(js, provider, auth);
        (await reopened.ReadAsync(other.IdentityKey, other.ProjectId, other.WorkItemId, default)).Should().Be(other);

        var otherKey = js.Entries.Keys.Single(key => key != saved.Key);
        js.Entries[otherKey] = saved.Value;
        await FluentActions.Awaiting(() => reopened.ReadAsync(other.IdentityKey, other.ProjectId, other.WorkItemId, default))
            .Should().ThrowAsync<System.Security.Cryptography.CryptographicException>();
    }

    [Fact]
    public async Task Clear_preserves_a_checkpoint_replaced_after_its_read()
    {
        var auth = new BrowserAuthentication();
        var js = new SessionStorage();
        var store = new WorkItemEditBrowserRecoveryStore(js, new EphemeralDataProtectionProvider(), auth);
        var original = Checkpoint(auth.Identity);
        await store.ReserveAsync(original, default);
        var key = js.Entries.Keys.Should().ContainSingle().Which;
        var replacement = original with { RequestId = "replacement" };
        js.BeforeClear = async () =>
        {
            js.Entries.Remove(key);
            await store.ReserveAsync(replacement, default);
        };
        await FluentActions.Awaiting(() => store.ClearAsync(original, default))
            .Should().ThrowAsync<InvalidOperationException>();
        (await store.ReadAsync(original.IdentityKey, original.ProjectId, original.WorkItemId, default)).Should().Be(replacement);
    }

    [Fact]
    public async Task Revoked_scope_cannot_finish_an_acknowledged_reservation()
    {
        var auth = new BrowserAuthentication();
        var js = new SessionStorage();
        var store = new WorkItemEditBrowserRecoveryStore(js, new EphemeralDataProtectionProvider(), auth);
        var original = Checkpoint(auth.Identity);
        js.AfterReserve = () => auth.User = BrowserAuthentication.CreateUser();
        await FluentActions.Awaiting(() => store.ReserveAsync(original, default))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        (await store.ReadAsync(auth.Identity, original.ProjectId, original.WorkItemId, default)).Should().BeNull();
        js.Entries.Should().ContainSingle();
    }

    private static WorkItemEditRecoveryCheckpoint Checkpoint(string identity)
        => new(identity, "ContextHub", Guid.NewGuid(), "test-request-123", new string('a', 64), WorkItemEditContract.IntentHashVersion);

    private sealed class BrowserAuthentication : AuthenticationStateProvider
    {
        public ClaimsPrincipal User { get; set; } = CreateUser();
        public string Identity => WorkItemEditorIdentity.SubjectKey(User);
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(User));

        public static ClaimsPrincipal CreateUser() => new(new ClaimsIdentity([
            new Claim("contexthub:tenant_id", Guid.NewGuid().ToString()),
            new Claim("contexthub:user_id", Guid.NewGuid().ToString())
        ], "fixture"));
    }

    private sealed class SessionStorage : IJSRuntime
    {
        public Dictionary<string, string> Entries { get; } = new(StringComparer.Ordinal);
        public Func<Task>? BeforeClear { get; set; }
        public Action? AfterReserve { get; set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = (string)args![0]!;
            object? result = Entries.GetValueOrDefault(key);
            switch (identifier)
            {
                case "contextHubWorkItemRecovery.read":
                    break;
                case "contextHubWorkItemRecovery.reserve":
                    Entries.TryAdd(key, (string)args[1]!);
                    AfterReserve?.Invoke();
                    break;
                case "contextHubWorkItemRecovery.clearIfMatching":
                    if (BeforeClear is { } beforeClear)
                        await beforeClear();
                    result = Entries.GetValueOrDefault(key) == (string)args[1]! && Entries.Remove(key);
                    break;
                default:
                    throw new InvalidOperationException(identifier);
            }

            return (TValue)result!;
        }
    }
}
