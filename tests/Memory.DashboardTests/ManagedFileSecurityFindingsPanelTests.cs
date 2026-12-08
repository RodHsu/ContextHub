using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Components.Shared;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Memory.DashboardTests;

public sealed class ManagedFileSecurityFindingsPanelTests
{
    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, false, 25)]
    [InlineData(HttpStatusCode.Forbidden, false, false, 0)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, false, 0)]
    [InlineData(HttpStatusCode.OK, false, true, 0)]
    public async Task Findings_only_retry_the_failed_page_for_the_same_account_and_valid_response_contract(
        HttpStatusCode secondStatus, bool replaceAccount, bool invalidContinuation, int expectedOffset)
    {
        var source = new ManagedFileInventoryResult(Guid.NewGuid(), Guid.NewGuid(), "fixture.txt", "fixture",
            FileAssetState.Active, 2, FileVersionLifecycle.Ready, FileClassification.Normal, 3, false, null, 0, null, 0,
            DateTimeOffset.UnixEpoch);
        var authentication = new SkillCanonicalTagPanelTests.TagAuthenticationState();
        var originalAccount = authentication.Account;
        using var transport = new FindingsTransport(source, secondStatus, invalidContinuation);
        using var http = new HttpClient(transport) { BaseAddress = new Uri("https://backend.test") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<AuthenticationStateProvider>(authentication)
            .AddSingleton<IContextHubApiClient>(new ContextHubApiClient(http)).BuildServiceProvider();
        await using var renderer = new WorkItemEditorTestRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.MountAsync<ManagedFileSecurityFindingsPanel>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(ManagedFileSecurityFindingsPanel.Source)] = source,
            [nameof(ManagedFileSecurityFindingsPanel.IsCurrentSource)] = (Func<bool>)(() => true)
        }));

        await ClickAsync("讀取安全發現");
        await ClickAsync("下一頁發現");
        renderer.Elements().Should().NotContain(element => element.Tag == "table" || element.Tag == "nav");
        renderer.Elements().Should().Contain(element => Equals(element.Attribute("role"), "alert"));
        if (replaceAccount) authentication.ChangeAccount();
        await ClickAsync("讀取安全發現");

        transport.Offsets.Should().Equal(0, 25, expectedOffset);
        transport.Accounts.Should().Equal(originalAccount, originalAccount, authentication.Account);
        renderer.Elements().Should().Contain(element => element.Tag == "table");

        Task ClickAsync(string label) => renderer.DispatchAsync(renderer.Elements().Single(element =>
            element.Tag == "button" && element.Text.Trim() == label), "onclick", new MouseEventArgs());
    }

    private sealed class FindingsTransport(ManagedFileInventoryResult source, HttpStatusCode secondStatus,
        bool invalidContinuation) : HttpMessageHandler
    {
        public List<int> Offsets { get; } = [];
        public List<DashboardExportAccount> Accounts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            request.Method.Should().Be(HttpMethod.Get);
            uri.AbsolutePath.Should().Be($"/api/files/{source.FileId:D}/versions/{source.FileVersionId:D}/security-findings");
            request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var account).Should().BeTrue();
            Accounts.Add(account!);
            var query = QueryHelpers.ParseQuery(uri.Query);
            query["projectId"].ToString().Should().Be(source.ProjectId);
            query["classificationRevision"].ToString().Should().Be("3");
            var offset = int.Parse(query["offset"].ToString(), CultureInfo.InvariantCulture);
            Offsets.Add(offset);
            if (Offsets.Count == 2 && secondStatus != HttpStatusCode.OK)
                return Task.FromResult(new HttpResponseMessage(secondStatus));

            var finding = new ManagedFileSecurityFinding(SecurityFindingCategory.PolicyViolation, SecurityFindingSeverity.Low,
                SecurityFindingDisposition.Resolved, DateTimeOffset.UnixEpoch);
            var items = Enumerable.Repeat(finding, offset == 0 ? FileMetadataReadState.PageSize : 1).ToArray();
            var page = new ManagedFileSecurityFindingsPage(source.FileId, source.FileVersionId, source.ProjectId,
                source.ClassificationRevision, offset, offset == 0 || (Offsets.Count == 2 && invalidContinuation), items);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(page) });
        }
    }
}
