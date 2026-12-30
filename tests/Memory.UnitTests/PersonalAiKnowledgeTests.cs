using Memory.Application;
using Memory.Domain;
using Memory.Infrastructure;

namespace Memory.UnitTests;

public sealed class PersonalAiKnowledgeTests
{
    private static MemoryItem Sample() => new()
    {
        TenantId = Guid.NewGuid(),
        OwnerUserId = Guid.NewGuid(),
        ProjectId = "Project",
        SourceType = "manual",
        Scope = MemoryScope.Project,
        Title = "Title",
        Content = "Example"
    };

    [Fact]
    public void Personal_memory_version_is_bound_to_owner_tags_and_authority()
    {
        var row = Sample();
        var first = Assert.IsType<PersonalAiSource>(PersonalAiKnowledge.Source(row));
        row.OwnerUserId = Guid.NewGuid();
        Assert.NotEqual(first.Version, PersonalAiKnowledge.Source(row)?.Version);
        row.Tags = ["no-export"];
        Assert.Null(PersonalAiKnowledge.Source(row));
        row.Tags = [];
        row.AuthorityState = MemoryAuthorityState.Superseded;
        Assert.Null(PersonalAiKnowledge.Source(row));
    }

    [Theory]
    [InlineData("summary-layer", "{}", "derived")]
    [InlineData("manual", "{\"allowExport\":false}", "disallowed")]
    [InlineData("manual", "{}", "password=synthetic")]
    [InlineData("unknown", "{}", "unknown provenance")]
    [InlineData("manual", "invalid", "invalid policy")]
    public void Unverified_or_restricted_rows_are_not_forwarded(string type, string metadata, string text)
    {
        var row = Sample();
        row.SourceType = type;
        row.MetadataJson = metadata;
        row.Content = text;
        Assert.Null(PersonalAiKnowledge.Source(row));
    }

    [Fact]
    public void Insights_expose_only_summaries_and_exclude_tool_calls_and_proposals()
    {
        var insight = new ConversationInsight
        {
            ProjectId = "Project",
            Title = "Title",
            Summary = "Summary",
            Content = "Excluded body",
            MetadataJson = "{\"origin\":\"agent-summary\"}"
        };
        var source = Assert.IsType<PersonalAiSource>(PersonalAiKnowledge.Source(insight));
        Assert.Equal("Summary", source.Content);
        insight.SourceSystem = ChatGptProposalService.SourceSystem;
        insight.Tags = ["chatgpt-proposal"];
        Assert.Null(PersonalAiKnowledge.Source(insight));
        insight.Tags = ["tool-call"];
        Assert.Null(PersonalAiKnowledge.Source(insight));
        insight.Tags = [];
        insight.PromotionStatus = ConversationPromotionStatus.Promoted;
        Assert.Null(PersonalAiKnowledge.Source(insight));
    }

    [Theory]
    [InlineData("user", "Preference", "Preference", true)]
    [InlineData("user", "Preference", "Summary", false)]
    [InlineData("project", "Insight", "Extract", true)]
    [InlineData("project", "Insight", "Tags", false)]
    [InlineData("shared", "Memory", "Summary", false)]
    [InlineData("project", "Memory", "Delete", false)]
    [InlineData("project", "Memory", "Merge", false)]
    public void Wrong_action_or_automatic_consent_is_denied(string project, string kind, string action, bool automatic)
    {
        var source = new PersonalAiSource(Guid.NewGuid(), kind, project, "Title", "Content", "v1");
        Assert.Throws<PersonalAiException>(() => PersonalAiKnowledge.ValidateAction(source, new(source.Id, action, "Example", ""), automatic));
    }

    [Fact]
    public void Only_same_scope_exact_low_risk_duplicates_can_auto_merge()
    {
        var row = Sample();
        var other = Sample();
        other.TenantId = row.TenantId;
        other.OwnerUserId = row.OwnerUserId;
        PersonalAiKnowledge.CheckMerge(row, other, true);
        other.Content += " difference";
        Assert.Throws<PersonalAiException>(() => PersonalAiKnowledge.CheckMerge(row, other, true));
        other.Content = row.Content;
        other.Importance = 0.9m;
        Assert.Throws<PersonalAiException>(() => PersonalAiKnowledge.CheckMerge(row, other, true));
        other.ProjectId = "Other";
        Assert.Throws<PersonalAiException>(() => PersonalAiKnowledge.CheckMerge(row, other, false));
        other.ProjectId = row.ProjectId;
        other.OwnerUserId = Guid.NewGuid();
        Assert.Throws<PersonalAiException>(() => PersonalAiKnowledge.CheckMerge(row, other, false));
    }

    [Fact]
    public async Task Service_or_unbound_actor_cannot_access_any_sources()
    {
        var actors = new RequestActorAccessor();
        var service = new PersonalAiKnowledge(null!, actors, null!, null!);
        await Assert.ThrowsAsync<PersonalAiException>(() => service.ReadAsync(new(), null, 0, 20, default));
        actors.Current = new(Guid.NewGuid(), Guid.NewGuid(), "fixture", TenantUserRole.Admin,
            [SecurityScopes.MemoryRead], [], true, IsServiceActor: true);
        await Assert.ThrowsAsync<PersonalAiException>(() => service.ReadAsync(new(), null, 0, 20, default));
    }
}
