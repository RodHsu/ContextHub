using System.Reflection;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Pages;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class SkillVersionComparisonTests
{
    [Fact]
    public async Task Skills_only_compares_adjacent_versions_and_never_offers_a_comparison_for_the_oldest()
    {
        var skill = Skill("First skill", "1.4.0", "1.3.0", "1.0.0");
        var calls = new List<(Guid Skill, Guid Left, Guid Right)>();
        await using var fixture = new Fixture([skill], (id, left, right, _) =>
        {
            calls.Add((id, left, right));
            return Task.FromResult(Diff(skill, left, right, "expected-new-file.md"));
        });
        await fixture.OpenAsync(skill.Name);

        fixture.Renderer.Elements().Where(element => element.Tag == "button" && element.Text.Trim() == "Diff previous")
            .Select(element => (string?)element.Attribute("aria-label"))
            .Should().Equal("Diff previous: 1.3.0 → 1.4.0", "Diff previous: 1.0.0 → 1.3.0");
        await fixture.CompareAsync("1.0.0", "1.3.0");
        calls.Should().Equal((skill.Id, skill.Versions[2].Id, skill.Versions[1].Id));
        fixture.HasText("Version diff 1.0.0 → 1.3.0").Should().BeTrue();
        fixture.HasText("expected-new-file.md").Should().BeTrue();
    }

    [Theory]
    [InlineData("version", false)]
    [InlineData("version", true)]
    [InlineData("skill", false)]
    [InlineData("skill", true)]
    [InlineData("account", false)]
    [InlineData("account", true)]
    [InlineData("refresh", false)]
    [InlineData("refresh", true)]
    public async Task Skills_discards_an_older_comparison_after_the_version_skill_account_or_registry_changes(string change, bool fail)
    {
        var skill = Skill("First skill", "1.4.0", "1.3.0", "1.0.0");
        var other = Skill("Other skill", "2.0.0");
        var stale = new TaskCompletionSource<SkillVersionDiffResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = new Fixture([skill, other], (_, left, right, token) =>
        {
            if (right != skill.Versions[0].Id) return Task.FromResult(Diff(skill, left, right, "current-file.md"));
            started.SetResult(token);
            return stale.Task;
        });
        await fixture.OpenAsync(skill.Name);
        var pending = fixture.CompareAsync("1.3.0", "1.4.0");
        try
        {
            var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (change)
            {
                case "version": await fixture.CompareAsync("1.0.0", "1.3.0"); break;
                case "skill": await fixture.SelectAsync(other.Name); break;
                case "refresh": await fixture.RefreshAsync(); break;
                default:
                    await fixture.Renderer.Dispatcher.InvokeAsync(() => fixture.Authentication.ChangeAccount());
                    await fixture.Renderer.FlushAsync();
                    break;
            }
            token.IsCancellationRequested.Should().BeTrue();

            if (fail) stale.SetException(new HttpRequestException("older private details"));
            else stale.SetResult(Diff(skill, skill.Versions[1].Id, skill.Versions[0].Id, "older-file.md"));
            await pending.WaitAsync(TimeSpan.FromSeconds(5));

            fixture.HasText("older-file.md").Should().BeFalse();
            fixture.HasText("older private details").Should().BeFalse();
            fixture.HasText("目前無法讀取版本差異").Should().BeFalse();
            fixture.HasText("current-file.md").Should().Be(change == "version");
        }
        finally
        {
            stale.TrySetCanceled();
        }
    }

    [Fact]
    public async Task Skills_rejects_a_diff_for_a_reversed_version_pair()
    {
        var skill = Skill("First skill", "1.4.0", "1.3.0");
        await using var fixture = new Fixture([skill], (_, left, right, _) =>
            Task.FromResult(Diff(skill, right, left, "reversed-file.md")));
        await fixture.OpenAsync(skill.Name);

        await fixture.CompareAsync("1.3.0", "1.4.0");

        fixture.HasText("無法確認回傳的比較版本").Should().BeTrue();
        fixture.HasText("reversed-file.md").Should().BeFalse();
    }

    private static SkillSummaryResult Skill(string name, params string[] versions)
    {
        var id = Guid.NewGuid();
        var rows = versions.Select(version => new SkillVersionSummaryResult(Guid.NewGuid(), id, version,
            SkillLifecycleStatus.Published, "fixture", [], [], [], SkillSourceKind.Repository, "fixture", "revision",
            SkillTrustLevel.SourceVerified, false, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null)).ToArray();
        return new(id, name, name, "Fixture skill", "", [], [], "MIT", [], SkillRiskLevel.Low, 1, "fixture", rows[0].Id,
            [], rows, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);
    }

    private static SkillVersionDiffResult Diff(SkillSummaryResult skill, Guid left, Guid right, string path)
        => new(skill.Id, skill.Versions.Single(row => row.Id == left), skill.Versions.Single(row => row.Id == right),
            [path], [], [], false, false);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;
        public WorkItemEditorTestRenderer Renderer { get; }
        public SkillCanonicalTagPanelTests.TagAuthenticationState Authentication { get; } = new();

        public Fixture(IReadOnlyList<SkillSummaryResult> skills,
            Func<Guid, Guid, Guid, CancellationToken, Task<SkillVersionDiffResult>> readDiff)
        {
            var api = DispatchProxy.Create<IContextHubApiClient, FileMetadataReadTests.FileReadApiProxy>();
            ((FileMetadataReadTests.FileReadApiProxy)(object)api).Handler = (method, args) => method switch
            {
                nameof(IContextHubApiClient.GetSkillsAsync) => Task.FromResult(skills),
                nameof(IContextHubApiClient.GetSkillAnalyticsAsync) => Empty<SkillTelemetryAggregateResult>(),
                nameof(IContextHubApiClient.GetSkillAnalyticsTrendAsync) => Empty<SkillTelemetryTrendPointResult>(),
                nameof(IContextHubApiClient.GetSkillGovernanceAsync) => Task.FromResult<SkillMetadataGovernanceReviewResult>(null!),
                nameof(IContextHubApiClient.GetSkillSearchGenerationsAsync) => Empty<SkillSearchGenerationResult>(),
                nameof(IContextHubApiClient.GetSkillResolutionsAsync) => Empty<SkillResolutionDetailResult>(),
                nameof(IContextHubApiClient.GetSkillSourceObservationsAsync) => Empty<SkillSourceObservationResult>(),
                nameof(IContextHubApiClient.GetProjectInformationProjectsAsync) => Empty<ProjectInformationListItem>(),
                nameof(IContextHubApiClient.DiffSkillVersionsAsync) => readDiff((Guid)args[0]!, (Guid)args[1]!, (Guid)args[2]!, (CancellationToken)args[3]!),
                _ => throw new InvalidOperationException(method)
            };
            services = new ServiceCollection().AddLogging().AddSingleton(api)
                .AddSingleton<AuthenticationStateProvider>(Authentication)
                .AddSingleton<NavigationManager>(new TestNavigationManager()).BuildServiceProvider();
            Renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public async Task OpenAsync(string skill)
        {
            await Renderer.MountAsync<Skills>();
            await SelectAsync(skill);
        }

        public Task SelectAsync(string skill) => ClickAsync(element => element.Text.Trim() == skill);

        public Task RefreshAsync() => ClickAsync(element => element.Text.Trim() == "重新整理");

        public Task CompareAsync(string previous, string current)
            => ClickAsync(element => (string?)element.Attribute("aria-label") == $"Diff previous: {previous} → {current}");

        public bool HasText(string value)
            => Renderer.Elements().Any(element => string.Join(' ', element.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains(value, StringComparison.Ordinal));

        private Task ClickAsync(Func<WorkItemEditorElement, bool> predicate)
            => Renderer.DispatchAsync(Renderer.Elements().Single(element => element.Tag == "button" && predicate(element)),
                "onclick", new MouseEventArgs());

        private static Task<IReadOnlyList<T>> Empty<T>() => Task.FromResult<IReadOnlyList<T>>([]);

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeRendererAsync();
            services.Dispose();
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://context-hub.example.test/", "https://context-hub.example.test/skills");

        protected override void NavigateToCore(string uri, bool forceLoad)
            => throw new InvalidOperationException("Navigation is not supported by this rendering fixture.");
    }
}
