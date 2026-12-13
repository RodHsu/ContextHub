using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Dashboard.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Memory.DashboardTests;

public sealed class DashboardTenantInvitationEntryTests(DashboardApplicationFactory factory)
    : IClassFixture<DashboardApplicationFactory>
{
    [Fact]
    public void Invitation_storage_failure_classification_handles_wrapped_timeouts()
    {
        Assert.True(DashboardTenantInvitationRoutes.IsStorageFailure(new InvalidOperationException("Provider failure", new TimeoutException())));
        var writeFailure = new DbUpdateException("Database write failed", new TimeoutException());
        Assert.True(DashboardTenantInvitationRoutes.IsStorageFailure(new InvalidOperationException("Provider failure", writeFailure)));
        Assert.False(DashboardTenantInvitationRoutes.IsStorageFailure(new InvalidOperationException("Invalid invitation account")));
    }

    [Fact]
    public async Task Invitation_routes_are_unavailable_by_default()
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var redeem = await client.GetAsync(DashboardTenantInvitationRoutes.Redeem);
        using var manage = await client.GetAsync(DashboardTenantInvitationRoutes.Manage);
        redeem.StatusCode.Should().Be(HttpStatusCode.NotFound);
        manage.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Enabled_invitation_management_still_requires_a_signed_in_session()
    {
        await using var isolated = factory.WithWebHostBuilder(builder =>
            builder.UseSetting(DashboardTenantInvitationRoutes.EnabledKey, "true"));
        using var client = isolated.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync(DashboardTenantInvitationRoutes.Manage);
        response.StatusCode.Should().Be(HttpStatusCode.Found);
        var location = new Uri(client.BaseAddress!, response.Headers.Location!);
        location.AbsolutePath.Should().Be("/login");
        WebUtility.UrlDecode(location.Query).Should().Contain(DashboardTenantInvitationRoutes.Manage);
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
            .And.Contain($"method=\"post\" action=\"{DashboardLanguage.PreferencePath}\"")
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
        using var invalidPage = await client.GetAsync(valid.Headers.Location);
        invalidPage.Headers.CacheControl!.NoStore.Should().BeTrue();
        var invalidHtml = WebUtility.HtmlDecode(await invalidPage.Content.ReadAsStringAsync());
        invalidHtml.Should().Contain("id=\"invitation-redemption-error\"")
            .And.Contain("role=\"alert\"")
            .And.Contain(english ? "Could not redeem the invitation." : "無法領取邀請。");
        Regex.Matches(invalidHtml, "aria-describedby=\"invitation-redemption-error\"").Should().HaveCount(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redemption_availability_notice_is_localized_and_keeps_the_clean_form(bool english)
    {
        await using var isolated = factory.WithWebHostBuilder(builder =>
            builder.UseSetting(DashboardTenantInvitationRoutes.EnabledKey, "true"));
        using var client = isolated.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (english)
            client.DefaultRequestHeaders.Add("Cookie", ".AspNetCore.Culture=c=|uic=en");

        using var response = await client.GetAsync($"{DashboardTenantInvitationRoutes.Redeem}?error=unavailable");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        html.Should().Contain("role=\"alert\"")
            .And.Contain(english ? "The redemption result could not be confirmed." : "暫時無法確認邀請領取結果。")
            .And.Contain("name=\"__RequestVerificationToken\"")
            .And.NotContain("aria-describedby=\"invitation-redemption-error\"")
            .And.NotContain(english ? "Check the code and password" : "請核對代碼與密碼");
    }
}
