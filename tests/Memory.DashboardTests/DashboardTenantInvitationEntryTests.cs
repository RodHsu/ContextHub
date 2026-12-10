using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Memory.DashboardTests;

public sealed class DashboardTenantInvitationEntryTests(DashboardApplicationFactory factory)
    : IClassFixture<DashboardApplicationFactory>
{
    [Fact]
    public async Task Invitation_routes_are_unavailable_by_default()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var redeem = await client.GetAsync(DashboardTenantInvitationRoutes.Redeem);
        using var manage = await client.GetAsync(DashboardTenantInvitationRoutes.Manage);
        redeem.StatusCode.Should().Be(HttpStatusCode.NotFound);
        manage.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Isolated_redeem_form_posts_credentials_and_rejects_missing_antiforgery(bool english)
    {
        await using var isolated = factory.WithWebHostBuilder(builder =>
            builder.UseSetting(DashboardTenantInvitationRoutes.EnabledKey, "true"));
        using var client = isolated.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (english)
            client.DefaultRequestHeaders.Add("Cookie", ".AspNetCore.Culture=c=|uic=en");

        using var page = await client.GetAsync(DashboardTenantInvitationRoutes.Redeem);
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        page.Headers.CacheControl!.NoStore.Should().BeTrue();
        var html = await page.Content.ReadAsStringAsync();
        html.Should().Contain($"method=\"post\" action=\"{DashboardTenantInvitationRoutes.Submit}\"")
            .And.Contain("for=\"invitation-code\"")
            .And.Contain("autocomplete=\"new-password\"");
        WebUtility.HtmlDecode(html).Should().Contain(english ? "Redeem member invitation" : "領取成員邀請");
        var token = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        token.Success.Should().BeTrue();

        var fields = new Dictionary<string, string> { ["Code"] = "synthetic", ["Password"] = "short", ["Confirmation"] = "short" };
        using var invalid = await client.PostAsync(DashboardTenantInvitationRoutes.Submit, new FormUrlEncodedContent(fields));
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest, "unexpected redirect was {0}", invalid.Headers.Location);
        invalid.Headers.Location.Should().BeNull();
        (await invalid.Content.ReadAsStringAsync()).Should().Contain(english
            ? "Invitation form validation failed"
            : "邀請表單驗證失敗");

        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
        using var valid = await client.PostAsync(DashboardTenantInvitationRoutes.Submit, new FormUrlEncodedContent(fields));
        valid.StatusCode.Should().Be(HttpStatusCode.Found);
        valid.Headers.Location!.OriginalString.Should().Be($"{DashboardTenantInvitationRoutes.Redeem}?error=invalid");
    }
}
