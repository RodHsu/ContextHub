using FluentAssertions;
using Memory.Application;
using Memory.Domain;

namespace Memory.UnitTests;

public sealed class TopologyImpactApprovalProofTests
{
    [Fact]
    public void Equivalent_snapshot_order_is_accepted_but_updated_authority_revision_is_stale()
    {
        var (request, actor, snapshot, now) = Fixture();
        var proof = TopologyImpactApprovalProof.Create(request, actor, snapshot, now);
        var shuffled = snapshot with
        {
            Edges = snapshot.Edges.Reverse().ToArray(),
            Rules = snapshot.Rules.Reverse().ToArray(),
            Versions = snapshot.Versions.Reverse().ToArray()
        };
        proof.RequireCurrent(shuffled, now);

        var revised = snapshot.Versions[0] with { Policy = snapshot.Versions[0].Policy + 1 };
        var changed = snapshot with { Versions = [revised, snapshot.Versions[1]] };
        var apply = () => proof.RequireCurrent(changed, now);
        apply.Should().Throw<SafeEditConflictException>().Which.Code.Should().Be(SafeEditConflictCodes.StaleReadVersion);
    }

    [Fact]
    public void Preview_expiration_is_rechecked_after_the_authority_lock()
    {
        var (request, actor, snapshot, now) = Fixture();
        var proof = TopologyImpactApprovalProof.Create(request, actor, snapshot, now);
        proof.RequireCurrent(snapshot, proof.ExpiresAt.AddTicks(-1));

        var apply = () => proof.RequireCurrent(snapshot, proof.ExpiresAt);
        apply.Should().Throw<SafeEditConflictException>().Which.Code.Should().Be(SafeEditConflictCodes.StaleReadVersion);
    }

    private static (TopologyImpactCoverageRequest Request, ContextHubRequestActor Actor,
        TopologyImpactCoverageSnapshot Snapshot, DateTimeOffset Now) Fixture()
    {
        var tenant = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var target = Guid.NewGuid();
        return (
            new("parent", "child", "repository", 4),
            new(tenant, owner, "fixture", TenantUserRole.Owner, [], [], true, IsInteractiveUser: true,
                AuthenticationSessionId: "fixture-session"),
            new(target,
                [new(target, owner, new("parent", "child", "repository", true, 4)),
                 new(Guid.NewGuid(), owner, new("child", "leaf", "repository", true, 3))],
                [new(owner, new("parent", "*", "read", AuthorizationEffect.Allow, AuthorizationRuleSource.PolicyDerived, "")),
                 new(owner, new("leaf", "reviewer", "write", AuthorizationEffect.Deny, AuthorizationRuleSource.ExplicitGrant, ""))])
            {
                Versions = [new(Guid.NewGuid(), owner, "parent", 3, 2, 1), new(Guid.NewGuid(), owner, "child", 4, 0, 0)]
            },
            DateTimeOffset.Parse("2026-12-04T00:00:00Z"));
    }
}
