using Microsoft.Extensions.Logging;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Memory.DashboardTests;

public sealed class DashboardUiTests : IClassFixture<DashboardApplicationFactory>
{
    internal const string DashboardApiToken = "dashboard-test-api-token";
    private readonly DashboardApplicationFactory _factory;

    public DashboardUiTests(DashboardApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Login_Page_Should_Render_NginxUi_Style_Shell()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var response = await client.GetAsync("/login");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(response);

        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        html.Should().Contain("ContextHub");
        html.Should().Contain("登入 ContextHub");
        html.Should().Contain("login-card");
        html.Should().Contain("登入");
        html.Should().Contain("name=\"Username\" autocomplete=\"username\" placeholder=\"admin\" autofocus");
        html.Should().Contain("UI v");
        html.Should().Contain("favicon.svg");
        html.Should().Contain("dashboard-viewport.js");
    }

    [Fact]
    public async Task Login_Page_Static_Assets_Should_Be_Served_With_NonHtml_Content()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var loginResponse = await client.GetAsync("/login");
        loginResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await loginResponse.Content.ReadAsStringAsync();

        var cssPath = ExtractAssetPath(html, "<link rel=\"stylesheet\" href=\"([^\"]*app[^\"]*\\.css)\"");
        var blazorScriptPath = ExtractAssetPath(html, "<script src=\"([^\"]*blazor\\.web[^\"]*\\.js)\"");
        var viewportScriptPath = ExtractAssetPath(html, "<script type=\"module\" src=\"([^\"]*dashboard-viewport[^\"]*\\.js)\"");
        var sessionScriptPath = ExtractAssetPath(html, "<script src=\"([^\"]*dashboard-session[^\"]*\\.js)\"");

        using var cssResponse = await client.GetAsync(cssPath);
        cssResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStaticAssetCacheHeaders(cssResponse);
        cssResponse.Content.Headers.ContentType?.MediaType.Should().Be("text/css");
        (await cssResponse.Content.ReadAsStringAsync()).Should().NotBeNullOrWhiteSpace();

        using var blazorScriptResponse = await client.GetAsync(blazorScriptPath);
        blazorScriptResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStaticAssetCacheHeaders(blazorScriptResponse);
        blazorScriptResponse.Content.Headers.ContentType?.MediaType.Should().Contain("javascript");
        (await blazorScriptResponse.Content.ReadAsStringAsync()).Should().NotStartWith("<!DOCTYPE html>", "framework script should not fall back to an HTML error page");

        using var viewportScriptResponse = await client.GetAsync(viewportScriptPath);
        viewportScriptResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStaticAssetCacheHeaders(viewportScriptResponse);
        viewportScriptResponse.Content.Headers.ContentType?.MediaType.Should().Contain("javascript");
        (await viewportScriptResponse.Content.ReadAsStringAsync()).Should().NotStartWith("<!DOCTYPE html>", "dashboard module script should not fall back to an HTML error page");

        using var sessionScriptResponse = await client.GetAsync(sessionScriptPath);
        sessionScriptResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertStaticAssetCacheHeaders(sessionScriptResponse);
        var sessionScript = await sessionScriptResponse.Content.ReadAsStringAsync();
        sessionScript.Should().Contain("/account/session/refresh");
    }

    [Theory]
    [InlineData("/login")]
    [InlineData("/login?error=invalid&returnUrl=%2Fgraph")]
    public async Task Login_Page_Should_Use_Static_Rendering_And_Preserve_Post_Form(string path)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var response = await client.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(response);
        var html = await response.Content.ReadAsStringAsync();

        html.Should().Contain("action=\"/account/login\"");
        html.Should().Contain("name=\"__RequestVerificationToken\"");
        html.Should().NotMatchRegex("<!--Blazor:\\{[^>]*\\\"type\\\":\\\"server\\\"");
    }

    [Fact]
    public async Task Login_Should_Still_Issue_Cookie_And_Enter_Interactive_Graph()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);
        using var response = await client.GetAsync("/graph");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(response);
        var html = await response.Content.ReadAsStringAsync();
        html.Should().Contain("graph-workspace");
        html.Should().MatchRegex("<!--Blazor:\\{[^>]*\\\"type\\\":\\\"server\\\"");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid-antiforgery-token")]
    public async Task Static_Login_Post_Should_Reject_Missing_Or_Invalid_Antiforgery(string? verificationToken)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        using var loginPage = await client.GetAsync("/login");
        loginPage.StatusCode.Should().Be(HttpStatusCode.OK, "login redirect target was {0}", loginPage.Headers.Location);
        var values = new Dictionary<string, string>
        {
            ["Username"] = "admin",
            ["Password"] = "ContextHub!123",
            ["ReturnUrl"] = "/graph"
        };
        if (verificationToken is not null) values["__RequestVerificationToken"] = verificationToken;

        using var request = new HttpRequestMessage(HttpMethod.Post, "/account/login")
        {
            Content = new FormUrlEncodedContent(values)
        };
        request.Headers.Add("Cookie", BuildAntiforgeryCookie(loginPage.Headers));
        using var response = await client.SendAsync(request);
        var sessionIssued = response.Headers.TryGetValues("Set-Cookie", out var cookies) &&
                            cookies.Any(value => value.StartsWith("contexthub.dashboard=", StringComparison.Ordinal));
        sessionIssued.Should().BeFalse("an invalid antiforgery request must never establish a dashboard session");
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var graphResponse = await client.GetAsync("/graph");
        graphResponse.StatusCode.Should().Be(HttpStatusCode.Redirect);
        graphResponse.Headers.Location!.ToString().Should().StartWith("/login?returnUrl=");
    }

    [Fact]
    public async Task Anonymous_language_preference_changes_only_the_locale_cookie_with_a_valid_form_token()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        var path = DashboardLanguage.PreferencePath;
        using var loginPage = await client.GetAsync("/login");
        var token = ExtractAntiforgeryToken(await loginPage.Content.ReadAsStringAsync());
        var values = new Dictionary<string, string>
        {
            ["language"] = "en",
            ["returnUrl"] = "/login?returnUrl=%2Fmemories"
        };

        using var missingToken = await client.PostAsync(path, new FormUrlEncodedContent(values));
        missingToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingToken.Headers.Contains("Set-Cookie").Should().BeFalse();

        values["__RequestVerificationToken"] = token;
        using var valid = await client.PostAsync(path, new FormUrlEncodedContent(values));
        valid.StatusCode.Should().Be(HttpStatusCode.Redirect);
        valid.Headers.Location!.OriginalString.Should().Be(values["returnUrl"]);
        valid.Headers.GetValues("Set-Cookie").Should().ContainSingle()
            .Which.Should().StartWith(".AspNetCore.Culture=");

        using var protectedPage = await client.GetAsync("/memories");
        protectedPage.StatusCode.Should().Be(HttpStatusCode.Redirect);
        protectedPage.Headers.Location!.OriginalString.Should().StartWith("/login?returnUrl=");
        using var preferenceGet = await client.GetAsync(path);
        preferenceGet.StatusCode.Should().Be(HttpStatusCode.Redirect);
        preferenceGet.Headers.Location!.OriginalString.Should().StartWith("/login?returnUrl=");
        using var childPost = await client.PostAsync(path + "/child", new FormUrlEncodedContent(values));
        childPost.StatusCode.Should().Be(HttpStatusCode.Redirect);
        childPost.Headers.Location!.OriginalString.Should().StartWith("/login?returnUrl=");
    }

    [Fact]
    public void Dashboard_Api_Client_Should_Send_Service_Token_When_Configured()
    {
        using var client = new HttpClient();
        DashboardApiClientHttpClient.Configure(client, new DashboardOptions
        {
            BaseUrl = "http://fake-context-hub",
            ApiToken = " service-token "
        });

        client.BaseAddress.Should().Be(new Uri("http://fake-context-hub"));
        client.DefaultRequestHeaders.Authorization.Should().NotBeNull();
        client.DefaultRequestHeaders.Authorization!.Scheme.Should().Be("Bearer");
        client.DefaultRequestHeaders.Authorization.Parameter.Should().Be("service-token");
        client.DefaultRequestHeaders.GetValues(RequestTrafficConstants.DashboardRequestHeader)
            .Should()
            .ContainSingle(RequestTrafficConstants.DashboardRequestHeaderValue);
    }

    [Fact]
    public async Task Anonymous_User_Should_Be_Redirected_To_Login()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var response = await client.GetAsync("/");
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location.Should().NotBeNull();
        response.Headers.Location!.ToString().Should().StartWith("/login?returnUrl=");
    }

    [Fact]
    public async Task Authenticated_User_Can_Refresh_Session_Through_NoStore_Endpoint()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        using var response = await client.GetAsync("/account/session/refresh");
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        AssertNoStoreHeaders(response);
    }

    [Fact]
    public async Task Database_User_Login_Should_Issue_Configured_Twelve_Hour_Session()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);
    }

    [Fact]
    public async Task Overview_Should_Remain_Concise_And_Direct_To_Canonical_Operations()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        using var overviewResponse = await client.GetAsync("/");
        overviewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var overviewHtml = WebUtility.HtmlDecode(await overviewResponse.Content.ReadAsStringAsync());
        overviewHtml.Should().Contain("平台健康");
        overviewHtml.Should().Contain("風險與異常");
        overviewHtml.Should().Contain("檢查與審核");
        overviewHtml.Should().Contain("背景工作");
        overviewHtml.Should().Contain("href=\"/operations\"");
        overviewHtml.Should().NotContain("context-savings-strip");
        overviewHtml.Should().NotContain("資源狀態圖表");

        using var monitoringResponse = await client.GetAsync("/monitoring");
        monitoringResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertContextSavingsCallCounts(WebUtility.HtmlDecode(await monitoringResponse.Content.ReadAsStringAsync()));
    }

    [Theory]
    [InlineData("/files", "受管檔案", "檔案清單", "有效權限", "要求解除 quarantine")]
    [InlineData("/secrets", "Secrets 與 MFA", "憑證清冊", "Foundation 權限判定與來源", "伺服器會依操作另行核對 Secret 授權、驗證強度及執行租約")]
    public async Task Wave6B_Domain_Surfaces_Should_Render_Authority_Rights_And_Server_Assurance(
        string route,
        string heading,
        string inventoryLabel,
        string rightsLabel,
        string assuranceLabel)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        await LoginAsync(client);

        using var response = await client.GetAsync(route);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        html.Should().Contain(heading);
        html.Should().Contain(inventoryLabel);
        html.Should().Contain(rightsLabel);
        html.Should().Contain(assuranceLabel);
        html.Should().Contain("domain-surface-nav");
        AssertProviderOpaque(html);
    }

    [Fact]
    public void Wave6B_Canonical_Navigation_Should_Expose_Managed_Files_And_Secrets_Without_Duplicate_Operations()
    {
        var canonicalRoutes = DashboardNavigation.Groups.SelectMany(group => group.Items).Select(item => item.Href).ToArray();
        canonicalRoutes.Should().ContainSingle(route => route == "/files");
        canonicalRoutes.Should().ContainSingle(route => route == "/secrets");
        canonicalRoutes.Should().ContainSingle(route => route == "/operations");
        canonicalRoutes.Should().Contain(["/monitoring", "/runtime", "/jobs"]);
    }

    [Fact]
    public async Task Anonymous_Blazor_Transport_Should_Not_Be_Redirected_To_Login()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var response = await client.PostAsync("/_blazor/negotiate?negotiateVersion=1", content: null);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(response);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/json");
    }

    [Fact]
    public async Task Dashboard_Health_Should_Not_Be_Cached_By_Cloudflare()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        using var anonymousResponse = await client.GetAsync("/health/live");
        anonymousResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        AssertNoStoreHeaders(anonymousResponse);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", DashboardApiToken);
        using var response = await client.GetAsync("/health/live");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertNoStoreHeaders(response);
    }

    [Fact]
    public void Snapshot_Warning_Should_Not_Show_Generic_Stale_Message_When_Page_Is_Not_Stale()
    {
        var snapshot = new DashboardPageSnapshotStatusResult(
            DateTimeOffset.UtcNow.AddSeconds(-45),
            false,
            string.Empty,
            []);

        var warning = DashboardUiErrorFormatter.BuildSnapshotWarning(snapshot, "總覽");

        warning.Should().BeNull();
    }

    [Fact]
    public void Snapshot_Warning_Should_Show_Generic_Stale_Message_When_Page_Is_Stale()
    {
        var snapshot = new DashboardPageSnapshotStatusResult(
            DateTimeOffset.UtcNow.AddSeconds(-18),
            true,
            string.Empty,
            []);

        var warning = DashboardUiErrorFormatter.BuildSnapshotWarning(snapshot, "總覽");

        warning.Should().NotBeNull();
        warning.Should().Contain("資料延遲");
    }

    [Fact]
    public async Task ContextHubApiClient_Should_Retry_Transient_Get_Failure()
    {
        using var httpClient = new HttpClient(new SequencedHttpMessageHandler(
            _ => throw new HttpRequestException("Response ended prematurely."),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(CreateSystemStatusResult())
            }))
        {
            BaseAddress = new Uri("http://context-hub.test")
        };
        var apiClient = new ContextHubApiClient(httpClient);

        var status = await apiClient.GetStatusAsync(CancellationToken.None);

        status.Service.Should().Be("mcp-server");
    }

    [Fact]
    public async Task ContextHubApiClient_Should_Retry_Transient_Get_Status_Code()
    {
        using var httpClient = new HttpClient(new SequencedHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(CreateSystemStatusResult())
            }))
        {
            BaseAddress = new Uri("http://context-hub.test")
        };
        var apiClient = new ContextHubApiClient(httpClient);

        var status = await apiClient.GetStatusAsync(CancellationToken.None);

        status.Service.Should().Be("mcp-server");
    }

    [Theory]
    [InlineData("create")]
    [InlineData("edit")]
    [InlineData("revoke")]
    [InlineData("regenerate")]
    public async Task Personal_token_changes_keep_http_status_without_replaying_the_request(string operation)
    {
        using var httpClient = new HttpClient(new SequencedHttpMessageHandler(
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)))
        {
            BaseAddress = new Uri("http://context-hub.test")
        };
        var client = new ContextHubApiClient(httpClient);
        var tokenId = Guid.NewGuid();
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => operation switch
        {
            "create" => client.CreateMyApiTokenAsync(new(Guid.Empty, Guid.Empty, "Example", null, [], [], null), CancellationToken.None),
            "edit" => client.UpdateMyApiTokenAsync(tokenId, new("Example", null, [], [], null), CancellationToken.None),
            "revoke" => client.RevokeMyApiTokenAsync(tokenId, CancellationToken.None),
            "regenerate" => client.RegenerateMyApiTokenAsync(tokenId, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
    }

    [Theory]
    [InlineData("zh-Hant", "At least one scope is required.", "請至少選擇一個權限範圍。")]
    [InlineData("en", "At least one scope is required.", "Select at least one scope.")]
    [InlineData("zh-Hant", "Cannot delegate projects not allowed for the current actor: ops.release..", "無法委派目前帳號未獲授權的專案：ops.release.。")]
    [InlineData("en", "Cannot delegate scopes not held by the current actor: memory:write.", "You cannot grant scopes your account does not have: memory:write.")]
    public async Task Personal_token_changes_translate_recognized_validation_errors(string language, string message, string expected)
    {
        using var httpClient = new HttpClient(new SequencedHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { errors = new { token = new[] { message } } })
        }))
        {
            BaseAddress = new Uri("http://context-hub.test")
        };
        var client = new ContextHubApiClient(httpClient);
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var failure = await Assert.ThrowsAsync<SecurityCommandValidationException>(() =>
                client.UpdateMyApiTokenAsync(Guid.NewGuid(), new(Scopes: []), CancellationToken.None));
            Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
            Assert.Equal(expected, failure.Message);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Theory]
    [InlineData("tenant", "Tenant 'team-a' already exists.", "zh-Hant", "此租戶識別碼已存在。")]
    [InlineData("user", "User 'admin' already exists in this tenant.", "en", "This username already exists in the tenant.")]
    [InlineData("projectGrant", "Tenant is not active.", "zh-Hant", "此租戶未啟用。")]
    public async Task Security_commands_preserve_structured_directory_validation(string field, string message, string language, string expected)
    {
        using var httpClient = new HttpClient(new SequencedHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { errors = new Dictionary<string, string[]> { [field] = [message] } })
        }))
        {
            BaseAddress = new Uri("http://context-hub.test")
        };
        var client = new ContextHubApiClient(httpClient);
        var tenantId = Guid.NewGuid();
        var previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
            var failure = await Assert.ThrowsAsync<SecurityCommandValidationException>(() => field switch
            {
                "tenant" => client.CreateTenantAsync(new("team-a", "Team A"), CancellationToken.None),
                "user" => client.CreateTenantUserAsync(new(tenantId, "admin", "Admin", string.Empty, TenantUserRole.Member, string.Empty), CancellationToken.None),
                "projectGrant" => client.UpsertTenantProjectGrantAsync(new(tenantId, "project-a", true, false, false), CancellationToken.None),
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            });
            Assert.Equal(HttpStatusCode.BadRequest, failure.StatusCode);
            Assert.Equal(expected, failure.Message);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    [Fact]
    public async Task Successful_Login_Should_Render_Dashboard_Pages_With_Internal_Scroll_Hosts()
    {
        // Program consumes this before the factory's later configuration callback.
        // Keep page-render cookies/antiforgery isolated in this test's writable output.
        using var factory = new DashboardApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("Dashboard:DataProtectionPath", Path.Combine(AppContext.BaseDirectory, "work-item-page-keys", Guid.NewGuid().ToString("N"))));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        using var overviewResponse = await client.GetAsync("/");
        overviewResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var overviewHtml = WebUtility.HtmlDecode(await overviewResponse.Content.ReadAsStringAsync());
        overviewHtml.Should().Contain("掌握平台狀態、營運風險與待處理事項，快速進入工作流程。");
        overviewHtml.Should().Contain("全 Instance 記憶資料列");
        overviewHtml.Should().Contain("預設專案記憶");
        overviewHtml.Should().Contain("平台健康");
        overviewHtml.Should().Contain("風險與異常");
        overviewHtml.Should().Contain("檢查與審核");
        overviewHtml.Should().Contain("背景工作");
        overviewHtml.Should().Contain("工作總覽");
        overviewHtml.Should().Contain("檢視待辦");
        overviewHtml.Should().Contain("href=\"/operations\"");
        overviewHtml.Should().Contain("資料服務版本");
        overviewHtml.Should().Contain("2026.04.12-test");
        overviewHtml.Should().Contain("Overview page sample error 1");
        overviewHtml.Should().Contain("Overview page sample error 2");
        overviewHtml.Should().Contain("Overview page sample error 3");
        overviewHtml.Should().NotContain("Overview page sample error 4");
        overviewHtml.Should().NotContain("modelKey");
        overviewHtml.Should().NotContain("intfloat/");
        overviewHtml.Should().Contain("最後更新");
        overviewHtml.Should().Contain("資料快照");
        overviewHtml.Should().Contain("refresh-status-group");
        overviewHtml.Should().Contain("refresh-status-primary");
        overviewHtml.Should().Contain("refresh-status-live");
        overviewHtml.Should().NotContain("refresh-status-build");
        overviewHtml.Should().Contain("overview-page-body");
        overviewHtml.Should().NotContain("context-savings-strip");
        overviewHtml.Should().NotContain("資源狀態圖表");
        overviewHtml.IndexOf("sidebar-build", StringComparison.Ordinal).Should().BeGreaterThan(0);
        overviewHtml.Should().NotContain("sidebar-footer");
        overviewHtml.IndexOf("專案與協作", StringComparison.Ordinal).Should().BeLessThan(overviewHtml.IndexOf("知識與檔案", StringComparison.Ordinal));
        overviewHtml.IndexOf("知識與檔案", StringComparison.Ordinal).Should().BeLessThan(overviewHtml.IndexOf("Agent 自動化", StringComparison.Ordinal));
        overviewHtml.IndexOf("Agent 自動化", StringComparison.Ordinal).Should().BeLessThan(overviewHtml.IndexOf("治理與安全", StringComparison.Ordinal));
        overviewHtml.IndexOf("治理與安全", StringComparison.Ordinal).Should().BeLessThan(overviewHtml.IndexOf("營運與監控", StringComparison.Ordinal));
        overviewHtml.IndexOf("營運與監控", StringComparison.Ordinal).Should().BeLessThan(overviewHtml.IndexOf("設定與帳戶", StringComparison.Ordinal));

        using var operationsResponse = await client.GetAsync("/operations");
        operationsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var operationsHtml = WebUtility.HtmlDecode(await operationsResponse.Content.ReadAsStringAsync());
        operationsHtml.Should().Contain("正式資料");
        operationsHtml.Should().Contain("監控同步");
        operationsHtml.Should().Contain("監控資料不會覆寫此狀態");
        operationsHtml.Should().Contain("個別資源的權限與安全資訊請開啟詳情");
        operationsHtml.Should().Contain("操作保持停用");
        operationsHtml.Should().Contain("disabled");

        using var runtimeResponse = await client.GetAsync("/runtime");
        runtimeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var runtimeHtml = WebUtility.HtmlDecode(await runtimeResponse.Content.ReadAsStringAsync());
        runtimeHtml.Should().Contain("執行參數");
        runtimeHtml.Should().Contain("refresh-status-group");
        runtimeHtml.Should().Contain("資料快照");
        runtimeHtml.Should().Contain("refresh-status-live");
        runtimeHtml.Should().NotContain("refresh-status-build");
        runtimeHtml.Should().Contain("公開參數");
        runtimeHtml.Should().Contain("建置版本");
        runtimeHtml.Should().Contain("client-local-time");
        runtimeHtml.Should().Contain("data-local-iso");
        runtimeHtml.Should().Contain("2026.04.12-test");
        runtimeHtml.Should().Contain("runtime-page-stack");
        runtimeHtml.Should().Contain("向量執行環境");
        runtimeHtml.Should().NotContain("記憶資料匯入匯出");
        runtimeHtml.Should().NotContain("資料匯出 / 匯入");
        runtimeHtml.Should().NotContain("Docker 主機");
        runtimeHtml.Should().NotContain("依賴資源概況");
        runtimeHtml.Should().NotContain("依賴健康");

        using var monitoringResponse = await client.GetAsync("/monitoring");
        monitoringResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var monitoringHtml = WebUtility.HtmlDecode(await monitoringResponse.Content.ReadAsStringAsync());
        monitoringHtml.Should().Contain("狀態監控");
        monitoringHtml.Should().Contain("分層快取觀測");
        monitoringHtml.Should().Contain("期間快取統計未知");
        monitoringHtml.Should().Contain("刷新狀態未知");
        monitoringHtml.Should().Contain("refresh-status-group");
        monitoringHtml.Should().Contain("資料快照");
        monitoringHtml.Should().Contain("Redis");
        monitoringHtml.Should().Contain("PostgreSQL");
        monitoringHtml.Should().Contain("Token 節省量");
        monitoringHtml.Should().Contain("monitoring-context-savings-panel");
        monitoringHtml.Should().Contain("24H 節省量 / 快取命中率");
        monitoringHtml.Should().Contain("3D 節省量 / 快取命中率");
        monitoringHtml.Should().Contain("7D 節省量 / 快取命中率");
        monitoringHtml.Should().Contain("30D 節省量 / 快取命中率");
        monitoringHtml.Should().Contain("有效樣本：18 次");
        monitoringHtml.Should().Contain("有效樣本：54 次");
        monitoringHtml.Should().Contain("有效樣本：126 次");
        monitoringHtml.Should().Contain("有效樣本：540 次");
        monitoringHtml.Should().Contain("實際呼叫次數：96 次");
        monitoringHtml.Should().Contain("實際呼叫次數：280 次");
        monitoringHtml.Should().Contain("實際呼叫次數：640 次");
        monitoringHtml.Should().Contain("實際呼叫次數：2,500 次");
        monitoringHtml.Should().Contain("精準計數涵蓋率");
        monitoringHtml.Should().NotContain("24H 樣本");
        monitoringHtml.Should().Contain("來源覆蓋率");
        monitoringHtml.Should().Contain("Redis 命中率");
        monitoringHtml.Should().Contain("應用快取命中率");
        monitoringHtml.Should().Contain("Redis 命中 / 未命中");
        monitoringHtml.Should().Contain("快取略過 / 錯誤");
        monitoringHtml.Should().Contain("緩衝命中率");
        monitoringHtml.Should().Contain("次區塊存取");
        monitoringHtml.Should().Contain("流量趨勢");
        monitoringHtml.Should().NotContain("Agent MCP 延遲");
        monitoringHtml.Should().NotContain("Agent 最近");
        monitoringHtml.Should().NotContain("monitoring-containers-table");
        monitoringHtml.Should().NotContain("Docker 主機");
        monitoringHtml.Should().Contain("命令總量");
        monitoringHtml.Should().Contain("連線數");
        monitoringHtml.Should().Contain("交易已提交");
        monitoringHtml.Should().Contain("交易已回滾");
        monitoringHtml.Should().Contain("掃描列數");
        monitoringHtml.Should().Contain("顯示資料庫大小說明");
        monitoringHtml.Should().Contain("目前 ContextHub PostgreSQL 資料庫的實際資料大小");
        monitoringHtml.Should().Contain("顯示暫存檔說明");
        monitoringHtml.Should().Contain("查詢排序、hash join 或中間結果超出記憶體");
        monitoringHtml.Should().Contain("儲存目標");
        monitoringHtml.Should().Contain("容器磁碟 I/O");
        monitoringHtml.Should().Contain("monitoring-page-stack");
        monitoringHtml.Should().Contain("monitoring-telemetry-grid");
        monitoringHtml.Should().NotContain("未配置 Redis 專屬 volume");
        monitoringHtml.Should().NotContain("未偵測 PostgreSQL 專屬 volume");
        monitoringHtml.Should().NotContain("Docker volume 使用量不可用");
        monitoringHtml.Should().NotContain("儲存量暫以 Redis used_memory 顯示邏輯使用量");
        monitoringHtml.Should().NotContain("儲存量暫以目前資料庫大小顯示邏輯使用量");

        using var resourcesResponse = await client.GetAsync("/service-resources");
        resourcesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var resourcesHtml = WebUtility.HtmlDecode(await resourcesResponse.Content.ReadAsStringAsync());
        resourcesHtml.Should().Contain("Compose 服務資源").And.Contain("Docker 主機").And.Contain("資源趨勢");
        resourcesHtml.Should().NotContain("monitoring-context-savings-panel");

        using var jobsResponse = await client.GetAsync("/jobs");
        jobsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var jobsHtml = WebUtility.HtmlDecode(await jobsResponse.Content.ReadAsStringAsync());
        jobsHtml.Should().Contain("工作細節");
        jobsHtml.Should().Contain("複製 JSON");
        jobsHtml.Should().Contain("記憶整理");
        jobsHtml.Should().Contain("開啟記憶整理");
        jobsHtml.Should().Contain("快速產生清單");
        jobsHtml.Should().Contain("在記憶整理可篩選候選，並逐筆編輯決策與備註。");

        using var retentionResponse = await client.GetAsync("/retention");
        retentionResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var retentionHtml = WebUtility.HtmlDecode(await retentionResponse.Content.ReadAsStringAsync());
        retentionHtml.Should().Contain("記憶整理");
        retentionHtml.Should().Contain("記憶整理審核工作區");
        retentionHtml.Should().Contain("整理候選");
        retentionHtml.Should().Contain("Expired low signal memory");
        retentionHtml.Should().Contain("Important archived decision");
        retentionHtml.Should().Contain("審核備註");
        retentionHtml.Should().Contain("複製整理計畫");
        retentionHtml.Should().Contain("開啟記憶資料");

        using var projectTreeResponse = await client.GetAsync("/project-tree");
        projectTreeResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var projectTreeHtml = WebUtility.HtmlDecode(await projectTreeResponse.Content.ReadAsStringAsync());
        projectTreeHtml.Should().Contain("專案樹狀圖");
        projectTreeHtml.Should().Contain("project-tree-workspace");
        projectTreeHtml.Should().Contain("Dashboard test");
        projectTreeHtml.Should().Contain("dashboard-test-secondary");
        projectTreeHtml.Should().Contain("專案工作區");

        using var logsResponse = await client.GetAsync("/logs");
        logsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var logsHtml = WebUtility.HtmlDecode(await logsResponse.Content.ReadAsStringAsync());
        logsHtml.Should().Contain("日誌");
        logsHtml.Should().Contain("logs-filter-grid");
        logsHtml.Should().Contain("filter-multiselect");
        logsHtml.Should().Contain("全部服務");
        logsHtml.Should().Contain("全部層級");
        logsHtml.Should().Contain("追蹤 Id");
        logsHtml.Should().Contain("日誌細節");

        using var performanceResponse = await client.GetAsync("/performance");
        performanceResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var performanceHtml = WebUtility.HtmlDecode(await performanceResponse.Content.ReadAsStringAsync());
        performanceHtml.Should().Contain("效能");
        performanceHtml.Should().Contain("開始量測");
        performanceHtml.Should().Contain("performance-results-shell");
        performanceHtml.Should().Contain("page-scroll-host");
        performanceHtml.Should().Contain("尚未執行量測，填好條件後點選開始量測。");

        using var settingsResponse = await client.GetAsync("/settings");
        settingsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var settingsHtml = WebUtility.HtmlDecode(await settingsResponse.Content.ReadAsStringAsync());
        settingsHtml.Should().Contain("系統設定");
        settingsHtml.Should().Contain("Instance 基本資訊");
        settingsHtml.Should().Contain("應用行為設定");
        settingsHtml.Should().Contain("整理與 ingestion");
        settingsHtml.Should().Contain("預設查詢");
        settingsHtml.Should().Contain("Dashboard 登入設定");
        settingsHtml.Should().Contain("維運操作");
        settingsHtml.Should().Contain("settings-layout");
        settingsHtml.Should().Contain("settings-form-grid");
        settingsHtml.Should().Contain("快照更新間隔");
        settingsHtml.Should().Contain("核心狀態");
        settingsHtml.Should().Contain("圖表與即時資料");
        settingsHtml.Should().Contain("近期維運摘要");
        settingsHtml.Should().Contain("各頁重新整理間隔");
        settingsHtml.Should().Contain("資料匯出 / 匯入");
        settingsHtml.Should().Contain("匯出所選項目");
        settingsHtml.Should().Contain("預覽匯入");
        settingsHtml.Should().Contain("系統設定");
        settingsHtml.Should().Contain("記憶資料");
        settingsHtml.Should().Contain("使用者偏好");
        settingsHtml.Should().Contain("重啟 app 容器");

        using var agentExecutionsResponse = await client.GetAsync("/agent-executions");
        agentExecutionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var agentExecutionsHtml = WebUtility.HtmlDecode(await agentExecutionsResponse.Content.ReadAsStringAsync());
        agentExecutionsHtml.Should().Contain("Agent 執行");
        agentExecutionsHtml.Should().Contain("有效租約");
        agentExecutionsHtml.Should().Contain("執行完成後會記錄稽核證據");

        using var mcpToolsResponse = await client.GetAsync("/mcp-tools");
        mcpToolsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var mcpToolsHtml = WebUtility.HtmlDecode(await mcpToolsResponse.Content.ReadAsStringAsync());
        mcpToolsHtml.Should().Contain("功能與 MCP API");
        mcpToolsHtml.Should().Contain("知識協作能力");
        mcpToolsHtml.Should().Contain("專案知識");
        mcpToolsHtml.Should().Contain("共用知識");
        mcpToolsHtml.Should().Contain("使用者偏好");
        mcpToolsHtml.Should().Contain("跨專案討論");
        mcpToolsHtml.Should().Contain("專案待辦事項");
        mcpToolsHtml.Should().Contain("suggested_actions_list");
        mcpToolsHtml.Should().Contain("連線面總覽");
        mcpToolsHtml.Should().Contain("目前發布數量");
        var toolCatalog = McpPublishedToolCatalog.Describe();
        mcpToolsHtml.Should().Contain("Direct MCP");
        mcpToolsHtml.Should().Contain($"{toolCatalog.BackendToolCount}</strong> 支工具");
        mcpToolsHtml.Should().Contain("供 ChatGPT 應用程式使用");
        mcpToolsHtml.Should().Contain($"{toolCatalog.AppFacingToolCount}</strong> 支工具");
        mcpToolsHtml.Should().Contain("可能刪除");
        mcpToolsHtml.Should().Contain("3</strong> 支工具");
        mcpToolsHtml.Should().Contain("Direct MCP 工具");
        mcpToolsHtml.Should().Contain("ChatGPT Gateway 工具");
        mcpToolsHtml.Should().Contain("REST API 摘要");
        mcpToolsHtml.Should().Contain("project_cleanup_preview");
        mcpToolsHtml.Should().Contain("project_cleanup_apply");
        mcpToolsHtml.Should().Contain("discussion_threads_list / discussion_thread_get");
        mcpToolsHtml.Should().Contain("discussion_thread_create / discussion_thread_close / discussion_thread_archive / discussion_thread_restore / discussion_message_create");
        mcpToolsHtml.Should().Contain("agent_execution_prepare / agent_execution_claim_next / agent_execution_get");
        mcpToolsHtml.Should().Contain("project_work_item_create / project_work_item_update / project_work_item_checklist_update / project_work_item_archive / project_work_item_restore / project_work_items_list");
        mcpToolsHtml.Should().Contain("project_hierarchy_get_children / project_hierarchy_set_children");
        mcpToolsHtml.Should().Contain("/api/projects/hierarchy/*, /api/discussions/*");
        mcpToolsHtml.Should().Contain("memory_delete");
        mcpToolsHtml.Should().Contain("需核准");
        mcpToolsHtml.Should().Contain("mcp-tools-page-stack");
        mcpToolsHtml.Should().Contain("mcp-capability-grid");

        using var memoriesResponse = await client.GetAsync("/memories");
        memoriesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var memoriesHtml = WebUtility.HtmlDecode(await memoriesResponse.Content.ReadAsStringAsync());
        memoriesHtml.Should().Contain("記憶資料");
        memoriesHtml.Should().Contain("示範記憶");
        memoriesHtml.Should().Contain("全部範圍");
        memoriesHtml.Should().Contain("事實");
        memoriesHtml.Should().Contain("最後更新");
        memoriesHtml.Should().Contain("查看共用綜合層");
        memoriesHtml.Should().Contain("重建共用綜合層");
        memoriesHtml.Should().Contain("共用綜合層");
        memoriesHtml.Should().Contain("記憶內容");
        memoriesHtml.Should().Contain("專案與範圍");
        memoriesHtml.Should().Contain("類型與狀態");
        memoriesHtml.Should().Contain("來源與標籤");
        memoriesHtml.Should().Contain("memories-list-panel");
        memoriesHtml.Should().Contain("memories-detail-panel");
        memoriesHtml.Should().Contain("memories-table-scroll-shell");
        memoriesHtml.Should().Contain("查詢記憶條目，展開版本紀錄、內容片段與向量。");
        memoriesHtml.Should().Contain("點選左側記憶條目後顯示版本紀錄、內容片段與向量。");
        memoriesHtml.Should().NotContain("展開 revisions、chunks 與 vectors");
        memoriesHtml.Should().NotContain("點選左側 memory item 後顯示 revisions、chunks 與 vectors");

        using var projectInformationResponse = await client.GetAsync("/project-information");
        projectInformationResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var projectInformationHtml = WebUtility.HtmlDecode(await projectInformationResponse.Content.ReadAsStringAsync());
        projectInformationHtml.Should().Contain("project-studio");
        projectInformationHtml.Should().Contain("工作上下文來源");
        projectInformationHtml.Should().Contain("system:project-information");
        projectInformationHtml.Should().Contain("下屬專案");
        projectInformationHtml.Should().Contain("child-projects-picker");
        projectInformationHtml.Should().Contain("逐一勾選下屬專案");
        projectInformationHtml.Should().NotContain("<details");
        projectInformationHtml.Should().Contain("專案工作區");
        projectInformationHtml.Should().Contain("project-workspace-links");
        projectInformationHtml.Should().Contain("跨專案討論");
        projectInformationHtml.Should().Contain("專案與協作");
        projectInformationHtml.Should().Contain("知識與檔案");
        projectInformationHtml.Should().Contain("治理與安全");
        projectInformationHtml.Should().Contain("營運與監控");
        projectInformationHtml.Should().Contain("設定與帳戶");
        projectInformationHtml.Should().Contain("背景注入");
        projectInformationHtml.Should().Contain("顯示範圍");

        using var discussionsResponse = await client.GetAsync("/discussions");
        discussionsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var discussionsHtml = WebUtility.HtmlDecode(await discussionsResponse.Content.ReadAsStringAsync());
        discussionsHtml.Should().Contain("跨專案討論");
        discussionsHtml.Should().Contain("建立跨專案討論");
        discussionsHtml.Should().Contain("相關討論");
        discussionsHtml.Should().Contain("依標題、專案、參與者或狀態篩選");
        discussionsHtml.Should().Contain("讀取身分");
        discussionsHtml.Should().Contain("依標題或專案搜尋");
        discussionsHtml.Should().Contain("顯示");
        discussionsHtml.Should().Contain("顯示已封存");
        discussionsHtml.Should().Contain("參與專案");
        discussionsHtml.Should().Contain("discussions-workspace");

        using var projectWorkItemsResponse = await client.GetAsync("/project-work-items");
        projectWorkItemsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var projectWorkItemsHtml = WebUtility.HtmlDecode(await projectWorkItemsResponse.Content.ReadAsStringAsync());
        projectWorkItemsHtml.Should().Contain("相關待辦");
        projectWorkItemsHtml.Should().Contain("所有專案");
        projectWorkItemsHtml.Should().Contain("project-work-items-workspace");
        projectWorkItemsHtml.Should().Contain("project-work-items-list-column-labels");
        projectWorkItemsHtml.Should().Contain("檢核清單執行面板");
        projectWorkItemsHtml.Should().Contain("完成進度");
        projectWorkItemsHtml.Should().Contain("顯示已封存");
        projectWorkItemsHtml.Should().Contain("封存");
        projectWorkItemsHtml.Should().Contain("成熟度");
        projectWorkItemsHtml.Should().Contain("可開發");

        using var graphResponse = await client.GetAsync("/graph");
        graphResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var graphHtml = WebUtility.HtmlDecode(await graphResponse.Content.ReadAsStringAsync());
        graphHtml.Should().Contain("記憶圖譜");
        graphHtml.Should().Contain("記憶關聯");
        graphHtml.Should().Contain("展開鄰居");
        graphHtml.Should().Contain("回到種子");
        graphHtml.Should().Contain("關聯探索");
        graphHtml.Should().Contain("相鄰探索");
        graphHtml.Should().Contain("專案檢視");
        graphHtml.Should().Contain("全部專案整合視圖");
        graphHtml.Should().Contain("全螢幕");
        graphHtml.Should().Contain("graph-workspace");

        using var sourcesResponse = await client.GetAsync("/sources");
        sourcesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var sourcesHtml = WebUtility.HtmlDecode(await sourcesResponse.Content.ReadAsStringAsync());
        sourcesHtml.Should().Contain("資料來源");
        sourcesHtml.Should().Contain("來源設定");
        sourcesHtml.Should().Contain("來源清單");
        sourcesHtml.Should().Contain("來源細節");
        sourcesHtml.Should().Contain("SourceConnections");
        sourcesHtml.Should().Contain("建立來源後請執行一次同步");

        using var governanceResponse = await client.GetAsync("/governance");
        governanceResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var governanceHtml = WebUtility.HtmlDecode(await governanceResponse.Content.ReadAsStringAsync());
        governanceHtml.Should().Contain("治理檢查");
        governanceHtml.Should().Contain("治理清單");
        governanceHtml.Should().Contain("治理細節");
        governanceHtml.Should().Contain("執行治理分析");
        governanceHtml.Should().Contain("governance-workspace-section");
        governanceHtml.Should().Contain("需要重新索引：示範記憶");

        using var skillsResponse = await client.GetAsync("/skills");
        skillsResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var skillsHtml = WebUtility.HtmlDecode(await skillsResponse.Content.ReadAsStringAsync());
        skillsHtml.Should().Contain("Agent 技能");
        skillsHtml.Should().Contain("登錄簿、版本與綁定");
        skillsHtml.Should().Contain("重建並啟用索引");
        skillsHtml.Should().Contain("7／30／90 日 Funnel");
        skillsHtml.Should().Contain("可攜式技能匯入");
        skillsHtml.Should().Contain("搜尋索引版本");
        skillsHtml.Should().Contain("執行選用稽核");
        skillsHtml.Should().Contain("每日遙測趨勢");

        using var evaluationResponse = await client.GetAsync("/evaluation");
        evaluationResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var evaluationHtml = WebUtility.HtmlDecode(await evaluationResponse.Content.ReadAsStringAsync());
        evaluationHtml.Should().Contain("評估驗證");
        evaluationHtml.Should().Contain("建立最小評測集");
        evaluationHtml.Should().Contain("評測組清單");
        evaluationHtml.Should().Contain("評測細節");
        evaluationHtml.Should().Contain("預期外部鍵");
        evaluationHtml.Should().Contain("查詢字串會直接送進檢索");

        using var inboxResponse = await client.GetAsync("/inbox");
        inboxResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var inboxHtml = WebUtility.HtmlDecode(await inboxResponse.Content.ReadAsStringAsync());
        inboxHtml.Should().Contain("專案待辦");
        inboxHtml.Should().Contain("建議清單");
        inboxHtml.Should().Contain("建議細節");
        inboxHtml.Should().Contain("治理分析與評測結果");
        inboxHtml.Should().Contain("不會取代專案工作的進度與驗收");

        using var storageResponse = await client.GetAsync("/storage");
        storageResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var storageHtml = WebUtility.HtmlDecode(await storageResponse.Content.ReadAsStringAsync());
        storageHtml.Should().Contain("資料庫檢視");
        storageHtml.Should().Contain("memory_items");
        storageHtml.Should().Contain("關鍵字查詢");
        storageHtml.Should().Contain("所有可搜尋欄位");
        storageHtml.Should().Contain("可搜尋欄位");
        storageHtml.Should().Contain("頁碼跳轉");
        storageHtml.Should().Contain("第一頁");
        storageHtml.Should().Contain("最後頁");
        storageHtml.Should().Contain("storage-table-list");
        storageHtml.Should().Contain("storage-query-panel");
        storageHtml.Should().Contain("storage-info-panel");
        storageHtml.Should().Contain("storage-inspector-panel");
        storageHtml.Should().Contain("table-scroll-shell");
        storageHtml.Should().NotContain("尚未同步");
        storageHtml.Should().NotContain("同步失敗");

        using var securityResponse = await client.GetAsync("/security");
        securityResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var securityHtml = WebUtility.HtmlDecode(await securityResponse.Content.ReadAsStringAsync());
        securityHtml.Should().Contain("安全管理");
        securityHtml.Should().Contain("我的 Token");
        securityHtml.Should().Contain("租戶");
        securityHtml.Should().Contain("帳戶管理");
        securityHtml.Should().Contain("Project 授權");
        securityHtml.Should().Contain("Token 管理");
        securityHtml.Should().Contain("安全稽核");
        securityHtml.Should().Contain("Context Team");
        securityHtml.Should().Contain("MCP Client（記憶與偏好讀寫）");
        securityHtml.Should().Contain("全部");
        securityHtml.Should().Contain("最後使用");
        securityHtml.Should().Contain("更多 Token 操作");
        securityHtml.Should().Contain("重新產生");
        securityHtml.Should().Contain("ApiTokenAuthenticated");
        securityHtml.Should().Contain("<select");
        securityHtml.Should().Contain("只讀記憶");
        securityHtml.Should().Contain("Dashboard Service");
        securityHtml.Should().NotContain("尚未同步");
        securityHtml.Should().NotContain("同步失敗");

        using var accountTokensResponse = await client.GetAsync("/account/tokens");
        accountTokensResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var accountTokensHtml = WebUtility.HtmlDecode(await accountTokensResponse.Content.ReadAsStringAsync());
        accountTokensHtml.Should().Contain("我的存取權杖");
        accountTokensHtml.Should().Contain("<select");
        accountTokensHtml.Should().Contain("ContextHub");
        accountTokensHtml.Should().Contain("MCP Client（記憶與偏好讀寫）");
        accountTokensHtml.Should().Contain("全部");
        accountTokensHtml.Should().Contain("個人完整權限");
        accountTokensHtml.Should().Contain("編輯");
        accountTokensHtml.Should().Contain("更多存取權杖操作");
        accountTokensHtml.Should().Contain("重新產生");
        accountTokensHtml.Should().Contain("撤銷");
        accountTokensHtml.Should().NotContain("尚未同步");
        accountTokensHtml.Should().NotContain("同步失敗");

        using var preferencesResponse = await client.GetAsync("/preferences");
        preferencesResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var preferencesHtml = WebUtility.HtmlDecode(await preferencesResponse.Content.ReadAsStringAsync());
        preferencesHtml.Should().Contain("使用者偏好");
        preferencesHtml.Should().Contain("preferred-language");
        preferencesHtml.Should().Contain("回覆預設使用繁體中文。");
        preferencesHtml.Should().Contain("溝通風格 (1)");
        preferencesHtml.Should().Contain("stack-scroll-shell");
        preferencesHtml.Should().Contain("stack-item-split");
    }

    [Fact]
    public async Task Main_Navigation_Should_Use_Canonical_Information_Architecture()
    {
        // Program reads this setting before the factory's later configuration callback.
        using var factory = new DashboardApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("Dashboard:DataProtectionPath", Path.Combine(AppContext.BaseDirectory, "navigation-page-keys", Guid.NewGuid().ToString("N"))));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        using var response = await client.GetAsync("/");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        html.Should().Contain("專案與協作");
        html.Should().Contain("知識與檔案");
        html.Should().Contain("Agent 自動化");
        html.Should().Contain("治理與安全");
        html.Should().Contain("營運與監控");
        html.Should().Contain("設定與帳戶");
        html.Should().Contain("href=\"/operations\"");
        html.Should().Contain("href=\"/connectivity\"");
        html.Should().NotContain("Agent 延遲");

        var canonicalRoutes = DashboardNavigation.Groups.SelectMany(group => group.Items).Select(item => item.Href).ToArray();
        canonicalRoutes.Should().Contain("/operations");
        canonicalRoutes.Should().Contain("/monitoring");
        canonicalRoutes.Should().Contain("/runtime");
        canonicalRoutes.Should().Contain("/jobs");

        var nonAdminRoutes = DashboardNavigation.VisibleGroups(false).SelectMany(group => group.Items).Select(item => item.Href).ToArray();
        nonAdminRoutes.Should().Contain(["/project-information", "/project-work-items", "/files", "/discussions"]);
        nonAdminRoutes.Should().NotContain(["/project-tree", "/settings", "/security", "/secrets"]);
        nonAdminRoutes.Should().Contain("/memories");
        nonAdminRoutes.Should().NotContain("/");
        nonAdminRoutes.Should().NotContain("/operations");
        var member = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, TenantUserRole.Member.ToString())], "test"));
        nonAdminRoutes.Should().OnlyContain(route => DashboardRouteAuthorization.CanAccess(member, new PathString(route)));
    }

    [Fact]
    public void Empty_State_Ctas_Should_Target_Page_Specific_Fragments()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var sourcesPagePath = Path.Combine(repoRoot, "src", "Memory.Dashboard", "Components", "Pages", "Sources.razor");
        var evaluationPagePath = Path.Combine(repoRoot, "src", "Memory.Dashboard", "Components", "Pages", "Evaluation.razor");

        File.ReadAllText(sourcesPagePath).Should().Contain("href=\"/sources#source-config-panel\"");
        File.ReadAllText(evaluationPagePath).Should().Contain("href=\"/evaluation#evaluation-suite-form\"");
    }

    [Fact]
    public async Task Authenticated_Html_Pages_Should_Disable_Response_Caching()
    {
        using var isolatedFactory = new DashboardApplicationFactory();
        using var client = isolatedFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        using var response = await client.GetAsync("/");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.CacheControl.Should().NotBeNull();
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        response.Headers.CacheControl.NoCache.Should().BeTrue();
        response.Headers.TryGetValues("Pragma", out var pragmaValues).Should().BeTrue();
        pragmaValues.Should().Contain("no-cache");
    }

    [Fact]
    public async Task Memories_Page_Should_Not_Prefill_ProjectId_Filter_And_Should_Query_Without_Default_Project()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        using var response = await client.GetAsync("/memories");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        html.Should().Contain("目前專案 (Project Id，可模糊搜尋)");
        html.Should().NotContain($"value=\"{ProjectContext.DefaultProjectId}\"");

        var apiClient = _factory.Services.GetRequiredService<IContextHubApiClient>().Should().BeOfType<FakeContextHubApiClient>().Subject;
        apiClient.LastMemoryListRequest.Should().NotBeNull();
        apiClient.LastMemoryListRequest!.ProjectId.Should().BeNull();
    }

    [Fact]
    public async Task Graph_Page_Should_Default_To_AllProjects_Integrated_View()
    {
        using var isolatedFactory = new DashboardApplicationFactory();
        using var client = isolatedFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        using var response = await client.GetAsync("/graph");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var apiClient = isolatedFactory.Services.GetRequiredService<IContextHubApiClient>().Should().BeOfType<FakeContextHubApiClient>().Subject;
        apiClient.LastMemoryGraphRequest.Should().NotBeNull();
        apiClient.LastMemoryGraphRequest!.ProjectId.Should().BeNull();
        apiClient.LastMemoryGraphRequest.IncludedProjectIds.Should().BeNull();
        apiClient.LastMemoryGraphRequest.QueryMode.Should().Be(MemoryQueryMode.CurrentOnly);
        apiClient.LastMemoryGraphRequest.UseSummaryLayer.Should().BeFalse();
        apiClient.LastMemoryGraphRequest.IncludeSimilarity.Should().BeFalse();
        apiClient.LastMemoryGraphRequest.GraphMode.Should().Be(MemoryGraphMode.ProjectFull);
    }

    [Theory]
    [InlineData("dashboard-test")]
    [InlineData("dashboard-test-secondary")]
    public async Task Project_workspace_should_pass_selected_project_to_quality_panel(string projectId)
    {
        var errors = new PageRenderErrors();
        // UseSetting is available during Program startup, before the later app-configuration callback.
        // Keep this synthetic host's cookie keys inside its own test output, never the system default.
        using var factory = new DashboardApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Dashboard:DataProtectionPath", Path.Combine(AppContext.BaseDirectory, "quality-page-keys", Guid.NewGuid().ToString("N")));
            builder.ConfigureLogging(logging => logging.AddProvider(errors));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });
        var api = factory.Services.GetRequiredService<IContextHubApiClient>().Should().BeOfType<FakeContextHubApiClient>().Subject;
        api.CanonicalTagQualityRows =
        [
            new(Guid.Parse("d7cd8d50-7083-442f-a345-18abf3af3d83"), 30, 20, 0, 10, 0, 0, .5m, 0, 0, .5m, [], true)
        ];
        try { await LoginAsync(client); }
        catch when (errors.Error is not null) { throw new InvalidOperationException("Synthetic page host failed before quality rendering.", errors.Error); }

        using var response = await client.GetAsync($"/project-information?projectId={Uri.EscapeDataString(projectId)}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        api.LastCanonicalTagQualityProjectId.Should().Be(projectId);
        api.LastCanonicalTagQualityDays.Should().Be(30);
        html.Should().Contain("d7cd8d50-7083-442f-a345-18abf3af3d83");
        html.Should().MatchRegex($@"<caption(?:\s[^>]*)?>{Regex.Escape(projectId)}\s*· 最近 30 天");
    }

    [Fact]
    public void Current_Project_Resolver_Should_Fallback_To_ContextHub_When_Runtime_Default_Is_Default()
    {
        DashboardProjectSelection.ResolveCurrentProjectId(ProjectContext.DefaultProjectId)
            .Should()
            .Be(DashboardProjectSelection.CurrentRepositoryProjectId);

        DashboardProjectSelection.ResolveCurrentProjectId("  custom-project  ")
            .Should()
            .Be("custom-project");

        DashboardProjectSelection.ResolveCurrentProjectId(null)
            .Should()
            .Be(DashboardProjectSelection.CurrentRepositoryProjectId);
    }

    [Fact]
    public void LogClipboardFormatter_Should_Output_Indented_Json_With_Structured_Payload()
    {
        var log = new LogEntryResult(
            42,
            "mcp-server",
            "HealthChecks",
            "Error",
            "Embedding health check failed",
            "System.Net.Http.HttpRequestException: Connection refused",
            "trace-42",
            "request-42",
            "{\"host\":\"embedding-service\",\"port\":8081}",
            DateTimeOffset.Parse("2026-04-11T08:15:00+00:00"));

        var json = LogClipboardFormatter.Format(log);
        using var document = JsonDocument.Parse(json);

        json.Should().Contain(Environment.NewLine);
        document.RootElement.GetProperty("id").GetInt64().Should().Be(42);
        document.RootElement.GetProperty("serviceName").GetString().Should().Be("mcp-server");
        document.RootElement.GetProperty("exception").GetString().Should().Contain("Connection refused");
        document.RootElement.GetProperty("payload").GetProperty("host").GetString().Should().Be("embedding-service");
        document.RootElement.GetProperty("payload").GetProperty("port").GetInt32().Should().Be(8081);
    }

    [Fact]
    public async Task Settings_Api_Should_Return_Snapshot_And_Restart_Result()
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        await LoginAsync(client);

        var snapshot = await client.GetFromJsonAsync<InstanceSettingsSnapshot>("/api/settings/instance");
        snapshot.Should().NotBeNull();
        snapshot!.InstanceId.Should().Be("dashboard-test-instance");
        snapshot.DashboardAuth.AdminUsername.Should().Be("admin");
        snapshot.Behavior.DefaultProjectId.Should().Be(ProjectContext.DefaultProjectId);

        var request = new InstanceSettingsUpdateRequest(
            new InstanceBehaviorSettingsUpdateRequest(
                true,
                true,
                true,
                25,
                "Automatic",
                256,
                ProjectContext.DefaultProjectId,
                MemoryQueryMode.CurrentOnly,
                false,
                true,
                new DashboardSnapshotPollingSettingsUpdateRequest(
                    30,
                    30,
                    10,
                    30,
                    5,
                    5,
                    1),
                10,
                5,
                8,
                10,
                30),
            new InstanceDashboardAuthUpdateRequest(
                "ops-admin",
                null,
                null,
                600));

        using var invalidResponse = await client.PutAsJsonAsync("/api/settings/instance", request with
        {
            DashboardAuth = request.DashboardAuth with { SessionTimeoutMinutes = 29 }
        });
        invalidResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var invalid = await invalidResponse.Content.ReadFromJsonAsync<JsonElement>();
        invalid.GetProperty("errors").GetProperty("settings")[0].GetString()
            .Should().Be("SessionTimeoutMinutes must be between 30 and 1440.");

        using var updateResponse = await client.PutAsJsonAsync("/api/settings/instance", request);

        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var updated = await updateResponse.Content.ReadFromJsonAsync<InstanceSettingsSnapshot>();
        updated.Should().NotBeNull();
        updated!.DashboardAuth.AdminUsername.Should().Be("ops-admin");

        using var restartResponse = await client.PostAsJsonAsync("/api/settings/restart-app", new RestartAppContainersRequest());
        restartResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var restart = await restartResponse.Content.ReadFromJsonAsync<RestartAppContainersResult>();
        restart.Should().NotBeNull();
        restart!.RestartedServices.Should().Contain("dashboard");
        restart.RestartedServices.Should().NotContain("postgres");
    }

    [Fact]
    public async Task Instance_Transfer_Service_Should_Export_And_Preview_Selected_Sections()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IInstanceTransferService>();
        var account = DashboardExportAccount.Require(ExportPrincipal());
        await Assert.ThrowsAsync<InstanceTransferValidationException>(() => service.ExportAsync(
            new InstanceTransferExportRequest([InstanceTransferSection.SystemSettings]), account, CancellationToken.None));
        var export = await service.ExportAsync(new InstanceTransferExportRequest(Passphrase: "secret-passphrase"), account, CancellationToken.None);

        export.Encrypted.Should().BeTrue();
        export.Sections.Should().HaveCount(2);
        export.Sections.Select(section => section.Section).Should().BeEquivalentTo(
            [InstanceTransferSection.Memories, InstanceTransferSection.UserPreferences]);

        var preview = await service.PreviewImportAsync(
            new InstanceTransferImportRequest(
                export.PayloadBase64,
                Passphrase: "secret-passphrase"),
            CancellationToken.None);

        preview.Encrypted.Should().BeTrue();
        preview.Sections.Should().HaveCount(2);
        preview.Conflicts.Should().NotContain(conflict => conflict.Section == InstanceTransferSection.SystemSettings);
        preview.Conflicts.Should().Contain(conflict => conflict.Section == InstanceTransferSection.Memories);
        preview.Conflicts.Should().Contain(conflict => conflict.Section == InstanceTransferSection.UserPreferences);

        var malformedPackage = JsonNode.Parse(Convert.FromBase64String(export.PayloadBase64))!.AsObject();
        foreach (var invalidNonce in new[] { "not-base64", "AA==" })
        {
            malformedPackage["nonceBase64"] = invalidNonce;
            var invalid = new InstanceTransferImportRequest(
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(malformedPackage)),
                Passphrase: "secret-passphrase");
            await Assert.ThrowsAsync<InstanceTransferValidationException>(() => service.PreviewImportAsync(invalid, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Instance_Transfer_Service_Should_Preview_Legacy_System_Settings_Bundle()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IInstanceTransferService>();
        var bundle = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            @namespace = "legacy",
            exportedAtUtc = DateTimeOffset.UnixEpoch,
            sections = new[] { InstanceTransferSection.SystemSettings },
            systemSettings = new { behavior = new { }, dashboardAuth = new { adminUsername = "legacy", sessionTimeoutMinutes = 60 } }
        });
        var package = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            format = "contexthub-instance-transfer",
            encrypted = false,
            algorithm = "none",
            payloadBase64 = Convert.ToBase64String(bundle)
        });

        var preview = await service.PreviewImportAsync(new(Convert.ToBase64String(package)), CancellationToken.None);

        preview.Sections.Should().ContainSingle().Which.Section.Should().Be(InstanceTransferSection.SystemSettings);
    }

    private static ClaimsPrincipal ExportPrincipal() => new(new ClaimsIdentity(
        [new("contexthub:tenant_id", Guid.NewGuid().ToString("D")), new("contexthub:user_id", Guid.NewGuid().ToString("D"))], "Test"));

    private sealed class PageRenderErrors : ILoggerProvider, ILogger
    {
        public Exception? Error { get; private set; }
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Error;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (level >= LogLevel.Error && exception is not null) Error = exception;
        }
    }

    private static async Task LoginAsync(HttpClient client)
    {
        using var loginPage = await client.GetAsync("/login");
        loginPage.StatusCode.Should().Be(HttpStatusCode.OK, "login redirect target was {0}", loginPage.Headers.Location);
        var html = await loginPage.Content.ReadAsStringAsync();
        var token = ExtractAntiforgeryToken(html);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/account/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token,
                ["Username"] = "admin",
                ["Password"] = "ContextHub!123",
                ["ReturnUrl"] = "/"
            })
        };
        request.Headers.Add("Cookie", BuildAntiforgeryCookie(loginPage.Headers));

        using var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location.Should().NotBeNull();
        response.Headers.Location!.ToString().Should().Be("/");
        AssertDashboardSessionCookieLifetime(response.Headers);
    }

    private static void AssertDashboardSessionCookieLifetime(HttpResponseHeaders headers)
    {
        headers.TryGetValues("Set-Cookie", out var values).Should().BeTrue();
        var dashboardCookie = values!
            .Single(value => value.StartsWith("contexthub.dashboard=", StringComparison.Ordinal));
        var expiresMatch = Regex.Match(dashboardCookie, @"(?:^|;\s*)expires=([^;]+)", RegexOptions.IgnoreCase);
        expiresMatch.Success.Should().BeTrue("the persistent dashboard cookie should declare its expiration");

        var expiresAt = DateTimeOffset.Parse(
            expiresMatch.Groups[1].Value,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal);
        var remaining = expiresAt - DateTimeOffset.UtcNow;
        remaining.Should().BeGreaterThan(TimeSpan.FromHours(11.5));
        remaining.Should().BeLessThanOrEqualTo(TimeSpan.FromHours(12));
    }

    private static void AssertContextSavingsCallCounts(string html)
    {
        html.Should().Contain("有效樣本：18 次");
        html.Should().Contain("有效樣本：54 次");
        html.Should().Contain("有效樣本：126 次");
        html.Should().Contain("有效樣本：540 次");
        html.Should().Contain("實際呼叫次數：96 次");
        html.Should().Contain("實際呼叫次數：280 次");
        html.Should().Contain("實際呼叫次數：640 次");
        html.Should().Contain("實際呼叫次數：2,500 次");
    }

    private static string ExtractAntiforgeryToken(string html)
    {
        var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        match.Success.Should().BeTrue("login page should render an antiforgery token");
        return match.Groups[1].Value;
    }

    private static string ExtractAssetPath(string html, string pattern)
    {
        var match = Regex.Match(html, pattern);
        match.Success.Should().BeTrue($"expected asset path matching pattern '{pattern}'");
        return match.Groups[1].Value;
    }

    private static void AssertNoStoreHeaders(HttpResponseMessage response)
    {
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.CacheControl?.NoCache.Should().BeTrue();
        response.Headers.TryGetValues("Cloudflare-CDN-Cache-Control", out var cloudflareValues).Should().BeTrue();
        cloudflareValues.Should().ContainSingle("no-store");
        response.Headers.TryGetValues("CDN-Cache-Control", out var cdnValues).Should().BeTrue();
        cdnValues.Should().ContainSingle("no-store");
    }

    private static void AssertProviderOpaque(string payload)
    {
        var normalized = payload.ToLowerInvariant();
        normalized.Should().NotContain("amazonaws.com");
        normalized.Should().NotContain("blob.core.windows.net");
        normalized.Should().NotContain("storage.googleapis.com");
        normalized.Should().NotContain("cloudflarestorage.com");
        normalized.Should().NotContain("s3://");
        normalized.Should().NotContain("gs://");
        normalized.Should().NotContain("x-amz-");
        normalized.Should().NotContain("signature=");
        normalized.Should().NotContain("sig%3d");
    }

    private static void AssertStaticAssetCacheHeaders(HttpResponseMessage response)
    {
        response.Headers.CacheControl?.Public.Should().BeTrue();
        response.Headers.CacheControl?.MaxAge.Should().Be(TimeSpan.FromDays(365));
        response.Headers.CacheControl?.Extensions.Should().Contain(x => string.Equals(x.Name, "immutable", StringComparison.OrdinalIgnoreCase));
        response.Headers.TryGetValues("Cloudflare-CDN-Cache-Control", out var cloudflareValues).Should().BeTrue();
        cloudflareValues.Should().ContainSingle("public, max-age=31536000");
        response.Headers.TryGetValues("CDN-Cache-Control", out var cdnValues).Should().BeTrue();
        cdnValues.Should().ContainSingle("public, max-age=31536000");
    }

    private static SystemStatusResult CreateSystemStatusResult()
        => new(
            "mcp-server",
            ProjectContext.DefaultProjectId,
            "test",
            DateTimeOffset.Parse("2026-04-12T00:30:00+00:00"),
            "Http",
            "CPUExecutionProvider",
            "compact",
            "intfloat/multilingual-e5-small",
            384,
            512,
            6,
            8,
            true,
            1,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            30,
            false,
            string.Empty,
            string.Empty);

    private static string BuildAntiforgeryCookie(HttpResponseHeaders headers)
    {
        var setCookie = headers.TryGetValues("Set-Cookie", out var values)
            ? values.FirstOrDefault(x => x.Contains(".AspNetCore.Antiforgery", StringComparison.OrdinalIgnoreCase))
            : null;
        setCookie.Should().NotBeNull();
        return setCookie!.Split(';', 2)[0];
    }
}

internal sealed class SequencedHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses;

    public SequencedHttpMessageHandler(params Func<HttpRequestMessage, HttpResponseMessage>[] responses)
    {
        _responses = new Queue<Func<HttpRequestMessage, HttpResponseMessage>>(responses);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        _responses.Count.Should().BeGreaterThan(0);
        var response = _responses.Dequeue().Invoke(request);
        return Task.FromResult(response);
    }
}

public sealed class DashboardApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // Program reads the key directory before the app configuration callback runs.
        builder.UseSetting("Dashboard:DataProtectionPath", CreateRepoTestDataPath("dataprotection", Guid.NewGuid().ToString("N")));
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Dashboard:BaseUrl"] = "http://fake-context-hub",
                ["ContextHub:InstanceId"] = "dashboard-test-instance",
                ["Dashboard:AdminUsername"] = "admin",
                ["Dashboard:AdminPasswordHash"] = "AQAAAAIAAYagAAAAEIbguUQEApMQehlC51gjy+uGulsE4ahRI7UtbdAlSsGMynNrNM3J3KfsJL+3IuBUxQ==",
                ["Dashboard:ApiToken"] = DashboardUiTests.DashboardApiToken,
                ["Dashboard:SessionTimeoutMinutes"] = "720",
                ["Dashboard:ComposeProject"] = "contexthub",
                ["Memory:Namespace"] = "context-hub-test",
                ["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Port=5432;Database=contexthub;Username=contexthub;Password=ContextHub_TestFixture_Only"
            });
        });
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IContextHubApiClient>();
            services.RemoveAll<IDockerMetricsService>();
            services.RemoveAll<IInstanceSettingsService>();
            services.AddSingleton<IContextHubApiClient, FakeContextHubApiClient>();
            services.AddSingleton<IDockerMetricsService, FakeDockerMetricsService>();
            services.AddSingleton<IInstanceSettingsService, FakeInstanceSettingsService>();
        });
    }

    private static string CreateRepoTestDataPath(params string[] segments)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var pathSegments = new[] { repoRoot, ".agent", "local", "test-results", "dashboard-tests" }
            .Concat(segments)
            .ToArray();
        var path = Path.Combine(pathSegments);
        Directory.CreateDirectory(path);
        return path;
    }
}

internal sealed class FakeContextHubApiClient : IContextHubApiClient
{
    private readonly IReadOnlyList<UserPreferenceResult> _preferences =
    [
        new UserPreferenceResult(
            Guid.Parse("7f930e28-5bf3-4e1d-b851-ae9d28c3cc2f"),
            "preferred-language",
            UserPreferenceKind.CommunicationStyle,
            "偏好繁體中文",
            "回覆預設使用繁體中文。",
            "長期偏好",
            ["language", "style"],
            0.95m,
            0.95m,
            MemoryStatus.Active,
            DateTimeOffset.UtcNow.AddDays(-3),
            DateTimeOffset.UtcNow.AddHours(-5))
    ];

    private readonly MemoryDocument _memory = new(
        Guid.Parse("49e0d4e5-5189-4f33-85a9-bbef596e6f9d"),
        "demo-memory",
        MemoryScope.Project,
        MemoryType.Fact,
        "示範記憶",
        "這是一筆提供給 dashboard UI 測試的示範記憶內容。",
        "示範記憶摘要",
        "document",
        "tests",
        ["demo", "dashboard"],
        0.8m,
        0.9m,
        2,
        MemoryStatus.Active,
        "{\"kind\":\"demo\"}",
        DateTimeOffset.UtcNow.AddDays(-1),
        DateTimeOffset.UtcNow);

    public MemoryListRequest? LastMemoryListRequest { get; private set; }
    public MemoryGraphRequest? LastMemoryGraphRequest { get; private set; }
    public string? LastCanonicalTagQualityProjectId { get; private set; }
    public int LastCanonicalTagQualityDays { get; private set; }
    public IReadOnlyList<CanonicalTagQualityWindow>? CanonicalTagQualityRows { get; set; }

    public Task<IReadOnlyList<CanonicalTagQualityWindow>?> GetBoundCanonicalTagQualityAsync(string projectId, int days,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetCanonicalTagQualityAsync(projectId, days, cancellationToken);

    public Task<IReadOnlyList<CanonicalTagQualityWindow>?> GetCanonicalTagQualityAsync(string projectId, int days, CancellationToken cancellationToken)
    {
        LastCanonicalTagQualityProjectId = projectId;
        LastCanonicalTagQualityDays = days;
        return Task.FromResult(CanonicalTagQualityRows);
    }


    public Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetManagedFilesAsync(projectId, limit, cancellationToken);

    public Task<ManagedFileMetadataPage?> GetManagedFilePageAsync(string projectId, int limit, int offset, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileMetadataPage?>(null);

    public Task<ManagedFileInventoryResult?> GetManagedFileMetadataAsync(string projectId, Guid fileId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileInventoryResult?>(null);

    public Task<ManagedFileMetadataPage?> GetManagedFileVersionsAsync(string projectId, Guid fileId, int limit, int offset,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileMetadataPage?>(null);

    public Task<ManagedFileInventoryResult?> GetManagedFileVersionAsync(string projectId, Guid fileId, Guid versionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileInventoryResult?>(null);

    public Task<IReadOnlyList<ManagedFileInventoryResult>> GetManagedFilesAsync(string projectId, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ManagedFileInventoryResult>>
        ([
            new ManagedFileInventoryResult(
                Guid.Parse("aaaaaaaa-1000-0000-0000-000000000001"),
                Guid.Parse("aaaaaaaa-2000-0000-0000-000000000001"),
                "release-evidence.pdf",
                projectId,
                FileAssetState.Active,
                3,
                FileVersionLifecycle.Ready,
                FileClassification.Sensitive,
                7,
                false,
                DateTimeOffset.UtcNow.AddMinutes(-20),
                0,
                null,
                2,
                DateTimeOffset.UtcNow.AddMinutes(-18))
        ]);

    public Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSecretsAsync(projectId, cancellationToken);

    public Task<IReadOnlyList<SecretSummary>> GetSecretsAsync(string projectId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SecretSummary>>
        ([
            new SecretSummary(
                Guid.Parse("bbbbbbbb-1000-0000-0000-000000000001"),
                projectId,
                "deployment-credential",
                SecretKind.ApiToken,
                SecretState.Active,
                4,
                12,
                DateTimeOffset.UtcNow.AddMinutes(-30))
        ]);

    public Task<EffectiveRightsResult> GetEffectiveRightsAsync(
        string projectId,
        IReadOnlyList<string> rights,
        string? resourceType,
        string? resourceId,
        CancellationToken cancellationToken)
        => Task.FromResult(new EffectiveRightsResult(
            projectId,
            "dashboard-test-user",
            new SecurityRevisionVector(4, 7, 9, 3),
            rights.Select(right => new EffectiveRightDecision(
                right,
                !string.Equals(right, "secret.reveal", StringComparison.OrdinalIgnoreCase),
                resourceType is null ? "Project" : "Resource",
                [$"policy:{projectId}:{right}"],
                string.Equals(right, "secret.reveal", StringComparison.OrdinalIgnoreCase)
                    ? "Explicit deny keeps secret material non-observable."
                    : "The current project policy grants this right.")).ToArray()));

    public async Task<EffectiveRightsResult> GetEffectiveRightsAsync(string projectId, IReadOnlyList<string> rights, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken)
    {
        var result = await GetEffectiveRightsAsync(projectId, rights, resourceType, resourceId, cancellationToken);
        return result with { PrincipalId = account.UserId.ToString("D") };
    }

    public Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(
        StepUpOperationClass operation,
        string purpose,
        string? resourceType,
        string? resourceId,
        CancellationToken cancellationToken)
        => Task.FromResult(StepUpRiskPolicy.Describe(operation));

    public Task<StepUpAuthorizationResult> GetStepUpRequirementAsync(StepUpOperationClass operation, string purpose, string? resourceType, string? resourceId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetStepUpRequirementAsync(operation, purpose, resourceType, resourceId, cancellationToken);

    public Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(ProjectWorkItemListRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ProjectWorkItemResult>>
        ([
            new ProjectWorkItemResult(
                Guid.Parse("e367c784-a8f8-4a17-a94b-8f6f09e2653a"),
                request.ProjectId,
                "驗證專案工作區",
                "確認專案待辦清單與檢核面板皆可使用。",
                ["Dashboard", "QA"],
                [
                    new ProjectWorkItemChecklistItemResult(Guid.Parse("6f593ffd-d345-48d2-b8b1-f7dddff8687b"), "完成清單樣式檢視", true, 0),
                    new ProjectWorkItemChecklistItemResult(Guid.Parse("b2f65089-5444-4fbe-a456-c90d2d698ff2"), "確認完成按鈕狀態", false, 1)
                ],
                ProjectWorkItemStatus.InProgress,
                0,
                null,
                DateTimeOffset.UtcNow.AddHours(-2),
                DateTimeOffset.UtcNow,
                null)
        ]);

    public async Task<ProjectWorkItemResult?> GetWorkItemForEditAsync(string projectId, Guid workItemId, CancellationToken cancellationToken)
        => (await GetProjectWorkItemsAsync(new(projectId, IncludeArchived: true), cancellationToken)).FirstOrDefault(item => item.Id == workItemId);
    public Task<ProjectWorkItemResult?> GetWorkItemForEditAsync(string projectId, Guid workItemId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetWorkItemForEditAsync(projectId, workItemId, cancellationToken);
    public Task<IReadOnlyList<ProjectWorkItemResult>> GetProjectWorkItemsAsync(
        ProjectWorkItemListRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectWorkItemsAsync(request, cancellationToken);
    public Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(ProjectWorkItemCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectWorkItemResult(Guid.NewGuid(), request.ProjectId, request.Title, request.Description ?? string.Empty, request.Tags ?? [], [], ProjectWorkItemStatus.Pending, request.Priority, request.DueAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
    public Task<ProjectWorkItemResult> CreateProjectWorkItemAsync(
        ProjectWorkItemCreateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => CreateProjectWorkItemAsync(request, cancellationToken);
    public Task<ProjectWorkItemResult> UpdateProjectWorkItemAsync(ProjectWorkItemUpdateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectWorkItemResult(request.Id, "ContextHub", request.Title ?? string.Empty, request.Description ?? string.Empty, request.Tags ?? [], [], request.Status ?? ProjectWorkItemStatus.Pending, request.Priority ?? 0, request.DueAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));

    public Task<IReadOnlyList<ChatGptProposalResult>> GetChatGptProposalsAsync(ChatGptProposalListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var now = DateTimeOffset.UtcNow;
        var projectId = string.IsNullOrWhiteSpace(request.ProjectId) ? "ContextHub" : request.ProjectId;
        IReadOnlyList<ChatGptProposalResult> proposals =
        [
            new ChatGptProposalResult(
                Guid.Parse("a4e69c1e-74a3-47a2-8c76-a823a8ff7e8d"),
                "memory_upsert",
                ChatGptProposalStatus.Pending,
                projectId,
                projectId,
                "ChatGPT proposal",
                "Pending ChatGPT memory proposal.",
                "{\"title\":\"ChatGPT proposal\"}",
                "chatgpt-test-user",
                "chatgpt@example.test",
                "ChatGPT Test User",
                null,
                string.Empty,
                now.AddMinutes(-10),
                now)
        ];

        return Task.FromResult(proposals);
    }

    public Task<ChatGptProposalResult> ApproveChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult(BuildDecidedChatGptProposal(id, ChatGptProposalStatus.Applied));

    public Task<ChatGptProposalResult> RejectChatGptProposalAsync(Guid id, string note, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult(BuildDecidedChatGptProposal(id, ChatGptProposalStatus.Rejected));

    public Task<SystemStatusResult> GetStatusAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new SystemStatusResult(
            "mcp-server",
            "test",
            "2026.04.12-test",
            DateTimeOffset.Parse("2026-04-12T00:30:00+00:00"),
            "Http",
            "CPUExecutionProvider",
            "compact",
            "intfloat/multilingual-e5-small",
            384,
            512,
            6,
            8,
            true,
            12,
            now,
            now.AddSeconds(-1),
            3,
            false,
            string.Empty,
            string.Empty));
    }

    private static ChatGptProposalResult BuildDecidedChatGptProposal(Guid id, ChatGptProposalStatus status)
    {
        var now = DateTimeOffset.UtcNow;
        return new ChatGptProposalResult(
            id,
            "memory_upsert",
            status,
            "ContextHub",
            "ContextHub",
            "ChatGPT proposal",
            "Reviewed ChatGPT memory proposal.",
            "{\"title\":\"ChatGPT proposal\"}",
            "chatgpt-test-user",
            "chatgpt@example.test",
            "ChatGPT Test User",
            status == ChatGptProposalStatus.Applied ? Guid.Parse("9ad7235d-6b10-4a2e-b06e-3291d73e878d") : null,
            string.Empty,
            now.AddMinutes(-10),
            now);
    }

    public Task<DashboardOverviewResult> GetOverviewAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var now = DateTimeOffset.UtcNow;
        var traffic = BuildTrafficSamples();
        return Task.FromResult(new DashboardOverviewResult(
            "test",
            "2026.04.12-test",
            DateTimeOffset.Parse("2026-04-12T00:30:00+00:00"),
            "compact",
            "intfloat/multilingual-e5-small",
            384,
            512,
            12,
            [
                new DashboardServiceHealthResult("postgres", "Healthy", ""),
                new DashboardServiceHealthResult("redis", "Healthy", ""),
                new DashboardServiceHealthResult("embeddings", "Healthy", "")
            ],
            [
                new DashboardOverviewMetricResult("memoryItems", "全 Instance 記憶資料列", 24, "rows", "InstanceInventory"),
                new DashboardOverviewMetricResult("defaultProjectMemoryItems", "預設專案記憶", 4, "items"),
                new DashboardOverviewMetricResult("userPreferences", "使用者偏好", 3, "items"),
                new DashboardOverviewMetricResult("activeJobs", "背景工作", 4, "jobs"),
                new DashboardOverviewMetricResult("errorLogs", "近 24 小時錯誤", 4, "logs")
            ],
            traffic,
            BuildOverviewJobs(),
            BuildOverviewErrors(),
            now,
            BuildPageSnapshotStatus(now),
            BuildDockerHost(now),
            BuildDependencyResources(),
            BuildResourceSamples(traffic),
            new DashboardEvaluationSummaryResult(
                Guid.Parse("7a000000-0000-0000-0000-000000000001"),
                Guid.Parse("7a000000-0000-0000-0000-000000000002"),
                "Dashboard regression",
                EvaluationRunStatus.Failed,
                0.5m,
                0.6m,
                0.4m,
                42d,
                now.AddMinutes(-10),
                now.AddMinutes(-9)),
            ContextSavings: BuildContextSavings(now)));
    }

    private static DashboardContextSavingsResult BuildContextSavings(DateTimeOffset now)
    {
        var trend = Enumerable.Range(0, 12)
            .Select(index => new DashboardContextSavingsTrendPointResult(
                now.AddMinutes(-55 + (index * 5)),
                2_800 + (index * 40),
                620 + (index * 8),
                2_180 + (index * 32),
                77.86d + (index * 0.18d)))
            .ToArray();
        var windows = new[]
        {
            new DashboardContextSavingsWindowResult("24h", "24H", true, 18, 52_400, 11_680, 40_720, 77.71d, ContextSavingsEstimator.HighConfidence, 88.9d, 55.6d, now.AddHours(-24), now, now.AddMinutes(-3), 88.9d, TokenCountingModes.Exact, 96),
            new DashboardContextSavingsWindowResult("3d", "3D", true, 54, 157_200, 35_040, 122_160, 77.71d, ContextSavingsEstimator.HighConfidence, 88.9d, 55.6d, now.AddDays(-3), now, now.AddMinutes(-3), 88.9d, TokenCountingModes.Exact, 280),
            new DashboardContextSavingsWindowResult("7d", "7D", true, 126, 366_800, 81_760, 285_040, 77.71d, ContextSavingsEstimator.HighConfidence, 88.9d, 55.6d, now.AddDays(-7), now, now.AddMinutes(-3), 88.9d, TokenCountingModes.Exact, 640),
            new DashboardContextSavingsWindowResult("30d", "30D", true, 540, 1_572_000, 350_400, 1_221_600, 77.71d, ContextSavingsEstimator.HighConfidence, 88.9d, 55.6d, now.AddDays(-30), now, now.AddMinutes(-3), 88.9d, TokenCountingModes.Exact, 2_500)
        };

        return new DashboardContextSavingsResult(
            true,
            18,
            52_400,
            11_680,
            40_720,
            77.71d,
            ContextSavingsEstimator.HighConfidence,
            88.9d,
            55.6d,
            now.AddHours(-24),
            now,
            trend,
            true,
            now.AddMinutes(-3),
            "24H",
            windows,
            88.9d,
            TokenCountingModes.Exact);
    }

    private static IReadOnlyList<RequestTrafficSampleResult> BuildTrafficSamples()
        => Enumerable.Range(0, 15)
            .Select(index => new RequestTrafficSampleResult(
                DateTimeOffset.UtcNow.AddSeconds(index - 14),
                index % 4 + 1,
                index % 3 + 1))
            .ToArray();

    private static IReadOnlyList<JobListItemResult> BuildOverviewJobs()
        => Enumerable.Range(1, 4)
            .Select(index => new JobListItemResult(
                Guid.Parse($"00000000-0000-0000-0000-{index:000000000000}"),
                MemoryJobType.Reindex,
                index % 2 == 0 ? MemoryJobStatus.Running : MemoryJobStatus.Pending,
                $$"""{"job":"reindex-{{index}}","modelKey":"intfloat/multilingual-e5-small"}""",
                string.Empty,
                DateTimeOffset.UtcNow.AddMinutes(-10 + index),
                DateTimeOffset.UtcNow.AddMinutes(-9 + index),
                null))
            .ToArray();

    private static IReadOnlyList<LogEntryResult> BuildOverviewErrors()
        => Enumerable.Range(1, 4)
            .Select(index => new LogEntryResult(
                index,
                "mcp-server",
                "Tests",
                "Error",
                $"Overview page sample error {index}",
                string.Empty,
                $"trace-{index}",
                $"request-{index}",
                "{}",
                DateTimeOffset.UtcNow.AddMinutes(-10 + index)))
            .ToArray();

    public Task<DashboardRuntimeResult> GetRuntimeAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new DashboardRuntimeResult(
            "test",
            "2026.04.12-test",
            DateTimeOffset.Parse("2026-04-12T00:30:00+00:00"),
            "Http",
            "CPUExecutionProvider",
            "compact",
            "intfloat/multilingual-e5-small",
            384,
            512,
            6,
            8,
            true,
            [
                new DashboardServiceHealthResult("postgres", "Healthy", ""),
                new DashboardServiceHealthResult("redis", "Healthy", ""),
                new DashboardServiceHealthResult("embeddings", "Healthy", "")
            ],
            [
                new DashboardRuntimeParameterResult("Embeddings", "Profile", "compact", false),
                new DashboardRuntimeParameterResult("Embeddings", "Dimensions", "384", false),
                new DashboardRuntimeParameterResult("Embeddings", "Execution Provider", "CPUExecutionProvider", false),
                new DashboardRuntimeParameterResult("Embeddings", "Batch Size", "8", false),
                new DashboardRuntimeParameterResult("Embeddings", "Batching Enabled", "true", false)
            ],
            now,
            BuildPageSnapshotStatus(now),
            BuildDockerHost(now),
            BuildDependencyResources()));
    }

    public Task<DashboardMonitoringResult> GetMonitoringAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        var now = DateTimeOffset.UtcNow;
        var traffic = BuildTrafficSamples();
        return Task.FromResult(new DashboardMonitoringResult(
            "test",
            "2026.04.12-test",
            DateTimeOffset.Parse("2026-04-12T00:30:00+00:00"),
            [
                new DashboardServiceHealthResult("postgres", "Healthy", ""),
                new DashboardServiceHealthResult("redis", "Healthy", ""),
                new DashboardServiceHealthResult("embeddings", "Healthy", "")
            ],
            now,
            BuildRedisTelemetry(),
            BuildPostgresTelemetry(),
            BuildPageSnapshotStatus(now),
            BuildDockerHost(now),
            BuildDependencyResources(),
            BuildResourceSamples(traffic),
            BuildContextSavings(now)));
    }

    public Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetOperationsAsync(projectId, cancellationToken);

    public Task<DashboardOperationsResult> GetOperationsAsync(string? projectId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new DashboardOperationsResult(
            "test",
            "2026.09.26-test",
            now.AddHours(-2),
            projectId ?? ProjectContext.AllProjectIdsSentinel,
            ["ContextHub"],
            [
                new DashboardServiceHealthResult("api", "Healthy", "API ready"),
                new DashboardServiceHealthResult("worker", "Degraded", "Retry observed")
            ],
            new DashboardAuthorityStateResult(128, 128, 7, now.AddMinutes(-1)),
            [new DashboardProjectionStateResult("ContextHub", 12, 128, 126, 2, now.AddMinutes(-2), now.AddMinutes(13), true)],
            [new DashboardBackgroundRunResult(Guid.NewGuid(), "ContextHub", "activity-v1", PlatformBackgroundMode.Incremental,
                PlatformBackgroundRunStatus.Completed, 12, 128, 128, 3, 3, true, 0, 0, 0, 0, 0, 1, 5, now, now, string.Empty)],
            [new DashboardBackgroundRunResult(Guid.NewGuid(), "ContextHub", "activity-v1", PlatformBackgroundMode.Full,
                PlatformBackgroundRunStatus.Completed, 12, 128, 128, 128, 128, true, 2, 1, 1, 126, 0, 1, 5, now, now, string.Empty)],
            new DashboardAgentExecutionQueueResult(4, 1, 2, 1, 1, 0, 32, 0),
            new DashboardLogicalStorageHealthResult(42, 8_388_608, 39, 1, 1, 1, 0, 2, 18, 1),
            now,
            BuildPageSnapshotStatus(now)));
    }

    public Task<ManagedFileDlpSummary?> GetManagedFileDlpSummaryAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => Task.FromResult<ManagedFileDlpSummary?>(null);

    public Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetManagedFileAssessmentMonitorAsync(projectId, cancellationToken);

    public Task<ManagedFileAssessmentMonitorResult> GetManagedFileAssessmentMonitorAsync(string projectId, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new ManagedFileAssessmentMonitorResult(now.AddHours(-24), now, 0, 0, 0));
    }

    private static DashboardPageSnapshotStatusResult BuildPageSnapshotStatus(DateTimeOffset snapshotAtUtc)
        => new(
            snapshotAtUtc,
            false,
            string.Empty,
            [
                new DashboardSnapshotSectionStatusResult("statusCore", "核心狀態", snapshotAtUtc, 30, false, string.Empty, string.Empty),
                new DashboardSnapshotSectionStatusResult("dependencyResources", "Compose 服務資源", snapshotAtUtc, 5, false, string.Empty, string.Empty)
            ]);

    private static DashboardDockerHostResult BuildDockerHost(DateTimeOffset capturedAtUtc)
        => new(
            "Healthy",
            string.Empty,
            new Memory.Application.DockerHostSummaryResult(
                "docker-host",
                "28.1",
                "Docker Desktop",
                "linux",
                8,
                8L * 1024 * 1024 * 1024,
                5L * 1024 * 1024 * 1024,
                5,
                3,
                2,
                capturedAtUtc));

    private static DashboardDependencyResourcesResult BuildDependencyResources()
        => new(
            "Healthy",
            string.Empty,
            [
                new Memory.Application.DockerContainerMetricResult("contexthub-postgres-1", "postgres", "pgvector/pgvector:pg17", "running", "healthy", 0, 0.8, 1536L * 1024 * 1024, 4096L * 1024 * 1024, 24_000, 22_000, 18_000, 12_000),
                new Memory.Application.DockerContainerMetricResult("contexthub-redis-1", "redis", "redis:7.4-alpine", "running", "healthy", 1, 0.3, 192L * 1024 * 1024, 1024L * 1024 * 1024, 9_000, 8_500, 1_200, 900),
                new Memory.Application.DockerContainerMetricResult("contexthub-embedding-service-1", "embedding-service", "context-hub/embedding-service:local", "running", "healthy", 0, 3.2, 1024L * 1024 * 1024, 4096L * 1024 * 1024, 15_000, 13_500, 6_000, 4_800),
                new Memory.Application.DockerContainerMetricResult("contexthub-mcp-server-1", "mcp-server", "context-hub/mcp", "running", "healthy", 0, 1.2, 512L * 1024 * 1024, 1024L * 1024 * 1024, 12_000, 16_000, 4_000, 3_500)
            ],
            [
                new Memory.Application.DockerVolumeSummaryResult("contexthub_postgres-data", "local", 1024L * 1024 * 1024, "/var/lib/docker/volumes/contexthub_postgres-data"),
                new Memory.Application.DockerVolumeSummaryResult("contexthub_redis-data", "local", 256L * 1024 * 1024, "/var/lib/docker/volumes/contexthub_redis-data")
            ]);

    private static IReadOnlyList<DashboardResourceSampleResult> BuildResourceSamples(IReadOnlyList<RequestTrafficSampleResult> trafficSamples)
        => trafficSamples
            .Select((sample, index) => new DashboardResourceSampleResult(
                sample.TimestampUtc,
                24 + (index % 4 * 6),
                32 + (index % 3 * 9),
                (640L + (index * 32L)) * 1024 * 1024,
                30_000 + (index * 900),
                26_000 + (index * 800),
                8_000 + (index * 220),
                7_000 + (index * 180),
                sample.InboundRequests,
                sample.OutboundRequests))
            .ToArray();

    private static DashboardRedisTelemetryResult BuildRedisTelemetry()
        => new(
            "Healthy",
            string.Empty,
            196L * 1024 * 1024,
            256L * 1024 * 1024,
            96,
            42_000,
            16L * 1024 * 1024,
            14L * 1024 * 1024,
            8.6,
            7.4,
            12,
            0,
            9_000,
            8_500,
            1_200,
            900,
            256L * 1024 * 1024,
            "contexthub_redis-data",
            7_200,
            800,
            1_200,
            42,
            3,
            96_000,
            4_000,
            100_000,
            96.0,
            8_000,
            90.0);

    private static DashboardPostgresTelemetryResult BuildPostgresTelemetry()
        => new(
            "Healthy",
            string.Empty,
            4,
            42_000,
            2,
            24_000,
            420_000,
            180_000,
            24_000,
            640,
            320,
            42,
            42L * 1024 * 1024,
            0,
            24_000,
            22_000,
            18_000,
            12_000,
            0,
            1024L * 1024 * 1024,
            "contexthub_postgres-data",
            96L * 1024 * 1024,
            444_000,
            94.59);

    public Task<PagedResult<MemoryListItemResult>> GetMemoriesAsync(MemoryListRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
    {
        LastMemoryListRequest = request;
        return Task.FromResult(new PagedResult<MemoryListItemResult>(
        [
            new MemoryListItemResult(_memory.Id, _memory.ProjectId, _memory.ExternalKey, _memory.Scope, _memory.MemoryType, _memory.Title, _memory.Summary, _memory.SourceType, _memory.SourceRef, _memory.Tags, _memory.Importance, _memory.Confidence, _memory.Version, _memory.Status, _memory.UpdatedAt, _memory.IsReadOnly)
        ],
        1,
        25,
        1));
    }

    public Task<IReadOnlyList<ConversationCheckpointSearchResult>> SearchConversationCheckpointsAsync(ConversationCheckpointSearchRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult<IReadOnlyList<ConversationCheckpointSearchResult>>([]);

    public Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMemoryGraphAsync(request, cancellationToken);

    public Task<MemoryGraphResult> GetMemoryGraphAsync(MemoryGraphRequest request, CancellationToken cancellationToken)
    {
        LastMemoryGraphRequest = request;
        return Task.FromResult(new MemoryGraphResult(
        [
            new MemoryGraphNodeResult(
                _memory.Id,
                _memory.Title,
                _memory.Summary,
                _memory.ProjectId,
                _memory.MemoryType,
                _memory.Scope,
                _memory.Status,
                _memory.Tags,
                _memory.SourceType,
                _memory.SourceRef,
                _memory.UpdatedAt,
                _memory.Importance,
                _memory.Confidence,
                _memory.IsReadOnly,
                null,
                "https://example.com/favicon.ico",
                _memory.SourceType,
                1,
                request.IncludeSimilarity ? 1 : 0)
        ],
        [],
        new MemoryGraphStatsResult(1, 1, 0, false)));
    }

    public Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(string? query, int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMemoryProjectsAsync(query, limit, cancellationToken);

    public Task<IReadOnlyList<ProjectSuggestionResult>> GetMemoryProjectsAsync(string? query, int limit, CancellationToken cancellationToken)
    {
        IReadOnlyList<ProjectSuggestionResult> projects =
        [
            new ProjectSuggestionResult("ContextHub", 12),
            new ProjectSuggestionResult("Vital_AirMeet_Document", 8),
            new ProjectSuggestionResult("Other_Project", 3)
        ];

        if (!string.IsNullOrWhiteSpace(query))
        {
            projects = projects.Where(project => project.ProjectId.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        }

        return Task.FromResult<IReadOnlyList<ProjectSuggestionResult>>(projects.Take(limit).ToArray());
    }

    public Task<PagedResult<MemoryRevisionResult>?> GetMemoryRevisionsAsync(
        string projectId, Guid memoryId, int page, int pageSize, CancellationToken cancellationToken)
        => Task.FromResult<PagedResult<MemoryRevisionResult>?>(null);

    public Task<MemoryRevisionBodyResult?> GetMemoryRevisionAsync(
        string projectId, Guid memoryId, Guid revisionId, CancellationToken cancellationToken)
        => Task.FromResult<MemoryRevisionBodyResult?>(null);

    public Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetMemoryDetailsAsync(id, cancellationToken);

    public Task<MemoryDetailsResult?> GetMemoryDetailsAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult<MemoryDetailsResult?>(new MemoryDetailsResult(
            _memory,
            [
                new MemoryRevisionResult(Guid.NewGuid(), 2, "示範記憶", "示範記憶摘要", "update", DateTimeOffset.UtcNow.AddHours(-4))
            ],
            [
                new MemoryChunkResult(Guid.NewGuid(), ChunkKind.Document, 0, "這是一個示範 chunk。", "{}", DateTimeOffset.UtcNow.AddHours(-4), [
                    new MemoryVectorResult(Guid.NewGuid(), "intfloat/multilingual-e5-small", 384, "Active", DateTimeOffset.UtcNow.AddHours(-4))
                ])
            ],
            [
                new MemoryLinkResult(Guid.Parse("b1000000-0000-0000-0000-000000000001"), _memory.Id, _memory.Id, "related", DateTimeOffset.UtcNow.AddHours(-2))
            ],
            null,
            new MemorySourceContextResult(
                Guid.Parse("a1000000-0000-0000-0000-000000000001"),
                "Fake Dashboard Source",
                "cursor",
                "v1",
                "https://example.com/docs/context-hub",
                DateTimeOffset.UtcNow.AddMinutes(-30),
                DateTimeOffset.UtcNow.AddMinutes(-20),
                ["dashboard-ui-tests"])));

    public Task<MemoryTransferDownloadResult> ExportMemoriesAsync(MemoryExportRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => Task.FromResult(new MemoryTransferDownloadResult("demo-export.json", "application/json", Convert.ToBase64String("{}"u8.ToArray()), 1, !string.IsNullOrWhiteSpace(request.Passphrase)));

    public Task<IReadOnlyList<UserPreferenceResult>> ExportPreferencesAsync(int limit, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetPreferencesAsync(null, includeArchived: true, limit, cancellationToken);

    public Task<MemoryImportPreviewResult> PreviewMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new MemoryImportPreviewResult("test", 1, 0, 1, false, false, [
            new MemoryImportConflictResult(_memory.ProjectId, "demo-memory", _memory.Id, _memory.Title, _memory.Title, _memory.UpdatedAt)
        ]));

    public Task<MemoryImportApplyResult> ApplyMemoryImportAsync(MemoryImportRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new MemoryImportApplyResult(1, request.ForceOverwrite ? 1 : 0, [_memory.Id]));

    public Task<IReadOnlyList<UserPreferenceResult>> GetPreferencesAsync(UserPreferenceKind? kind, bool includeArchived, int limit, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
        => Task.FromResult<IReadOnlyList<UserPreferenceResult>>(_preferences);

    public Task<UserPreferenceResult> UpsertPreferenceAsync(UserPreferenceUpsertRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
        => Task.FromResult(_preferences[0]);

    public Task<UserPreferenceResult> ArchivePreferenceAsync(Guid id, bool archived, CancellationToken cancellationToken, DashboardExportAccount? account = null, bool preserveFailureStatusCode = false)
        => Task.FromResult(_preferences[0] with { Status = archived ? MemoryStatus.Archived : MemoryStatus.Active });

    public Task<IReadOnlyList<LogEntryResult>> SearchLogsAsync(LogQueryRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult<IReadOnlyList<LogEntryResult>>(
        [
            new LogEntryResult(10, "mcp-server", "Tests", "Error", "示範 log", "System.Exception: demo", "trace-1", "request-1", "{\"kind\":\"demo\"}", DateTimeOffset.UtcNow.AddMinutes(-2))
        ]);

    public Task<LogEntryResult?> GetLogAsync(long id, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult<LogEntryResult?>(new LogEntryResult(id, "mcp-server", "Tests", "Error", "示範 log", "System.Exception: demo", "trace-1", "request-1", "{\"kind\":\"demo\"}", DateTimeOffset.UtcNow.AddMinutes(-2)));

    public Task<PagedResult<JobListItemResult>> GetJobsAsync(JobListRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new PagedResult<JobListItemResult>(
            [
                new JobListItemResult(Guid.NewGuid(), MemoryJobType.Reindex, MemoryJobStatus.Running, "{\"modelKey\":\"intfloat/multilingual-e5-small\"}", "", DateTimeOffset.UtcNow.AddMinutes(-4), DateTimeOffset.UtcNow.AddMinutes(-3), null)
            ],
            1,
            25,
            1));

    public Task<EnqueueReindexResult> EnqueueReindexAsync(EnqueueReindexRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new EnqueueReindexResult(Guid.NewGuid(), MemoryJobStatus.Pending));

    public Task<JobResult> GetJobAsync(Guid id, DashboardExportAccount? account, CancellationToken cancellationToken)
        => Task.FromResult(new JobResult(id, MemoryJobType.Reindex, MemoryJobStatus.Pending, "{}", string.Empty,
            DateTimeOffset.UtcNow, null, null));

    public Task<EnqueueSummaryRefreshResult> EnqueueSummaryRefreshAsync(EnqueueSummaryRefreshRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult(new EnqueueSummaryRefreshResult(Guid.NewGuid(), MemoryJobStatus.Pending));

    public Task<MaintenanceStatusResult> GetMaintenanceStatusAsync(CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus());

    public Task<MaintenanceStatusResult> ScheduleMaintenanceAsync(MaintenanceWindowRequest request, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with
        {
            Phase = MaintenancePhase.Scheduled,
            Reason = request.Reason ?? "Maintenance",
            Message = request.Message ?? "Scheduled maintenance",
            RunId = Guid.NewGuid()
        });

    public Task<MaintenanceStatusResult> StartMaintenanceDrainAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Draining, RunId = runId ?? Guid.NewGuid() });

    public Task<MaintenanceStatusResult> StartMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Running, Active = true, RunId = runId ?? Guid.NewGuid() });

    public Task<MaintenanceStatusResult> CompleteMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Completed, RunId = runId });

    public Task<MaintenanceStatusResult> CancelMaintenanceAsync(Guid? runId, CancellationToken cancellationToken)
        => Task.FromResult(BuildInactiveMaintenanceStatus() with { Phase = MaintenancePhase.Cancelled, RunId = runId });

    public Task<IReadOnlyList<MaintenanceRunResult>> GetMaintenanceRunsAsync(int limit, CancellationToken cancellationToken)
    {
        var result = BuildRetentionResult(MemoryDataRetentionRunMode.Classify);
        return Task.FromResult<IReadOnlyList<MaintenanceRunResult>>(
        [
            new MaintenanceRunResult(
                result.RunId,
                MaintenanceRunType.MemoryDataRetention,
                MaintenanceRunStatus.Completed,
                result.StartedAtUtc,
                result.CompletedAtUtc,
                "dashboard-test",
                """{"mode":"Classify"}""",
                result.ResultJson,
                string.Empty)
        ]);
    }

    public Task<ProjectInformationResult?> GetProjectInformationAsync(
        string projectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectInformationAsync(projectId, cancellationToken);

    public Task<ProjectInformationResult?> GetProjectInformationAsync(string projectId, CancellationToken cancellationToken)
        => Task.FromResult<ProjectInformationResult?>(new ProjectInformationResult(
            Guid.Parse("cccccccc-0000-0000-0000-000000000001"),
            projectId,
            projectId,
              "Dashboard UI test project information.",
              DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(
        bool includeInactive, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectInformationProjectsAsync(includeInactive, cancellationToken);

    public Task<IReadOnlyList<ProjectInformationListItem>> GetProjectInformationProjectsAsync(bool includeInactive, CancellationToken cancellationToken)
    {
        IReadOnlyList<ProjectInformationListItem> projects =
        [
            new(new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000001"), "dashboard-test", "Dashboard test", "Dashboard UI test project information.", DateTimeOffset.UtcNow), 3),
            new(new ProjectInformationResult(Guid.Parse("cccccccc-0000-0000-0000-000000000002"), "dashboard-test-secondary", "Dashboard test secondary", "Secondary Dashboard UI test project information.", DateTimeOffset.UtcNow), 2)
        ];
        return Task.FromResult(projects);
    }

    public Task<ProjectInformationResult> UpsertProjectInformationAsync(
        ProjectInformationUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => UpsertProjectInformationAsync(request, cancellationToken);

    public Task<ProjectInformationResult> UpsertProjectInformationAsync(ProjectInformationUpdateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectInformationResult(
            Guid.Parse("cccccccc-0000-0000-0000-000000000001"),
            request.ProjectId,
            string.IsNullOrWhiteSpace(request.DisplayName) ? request.ProjectId : request.DisplayName.Trim(),
              request.Description,
              DateTimeOffset.UtcNow));

    public Task<ProjectInformationResult> UpdateProjectLifecycleAsync(
        ProjectLifecycleUpdateRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => UpdateProjectLifecycleAsync(request, cancellationToken);

    public Task<ProjectInformationResult> UpdateProjectLifecycleAsync(ProjectLifecycleUpdateRequest request, CancellationToken cancellationToken)
    {
        DateTimeOffset? archivedAt = request.Action == ProjectLifecycleAction.Archive ? DateTimeOffset.UtcNow : null;
        return Task.FromResult(new ProjectInformationResult(
            Guid.Parse("cccccccc-0000-0000-0000-000000000001"),
            request.ProjectId,
            request.ProjectId,
            "Dashboard UI test project information.",
            DateTimeOffset.UtcNow,
            request.Action == ProjectLifecycleAction.Hide,
            archivedAt,
            archivedAt?.AddDays(7)));
    }

    public Task<ProjectHierarchyResult> GetProjectChildrenAsync(
        string parentProjectId, DashboardExportAccount account, CancellationToken cancellationToken)
        => GetProjectChildrenAsync(parentProjectId, cancellationToken);

    public Task<ProjectHierarchyResult> GetProjectChildrenAsync(string parentProjectId, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectHierarchyResult(
            parentProjectId,
            string.Equals(parentProjectId, "dashboard-test", StringComparison.OrdinalIgnoreCase)
                ? ["dashboard-test-secondary"]
                : [],
            DateTimeOffset.UtcNow));

    public Task<ProjectHierarchyResult> SetProjectChildrenAsync(
        ProjectHierarchySetChildrenRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => SetProjectChildrenAsync(request, cancellationToken);

    public Task<ProjectHierarchyResult> SetProjectChildrenAsync(ProjectHierarchySetChildrenRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ProjectHierarchyResult(request.ParentProjectId, request.ChildProjectIds, DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<DiscussionThreadResult>> GetDiscussionThreadsAsync(DiscussionThreadListRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<DiscussionThreadResult>>([]);

    public Task<DiscussionThreadDetailResult?> GetDiscussionThreadAsync(Guid threadId, string readerProjectId, CancellationToken cancellationToken)
        => Task.FromResult<DiscussionThreadDetailResult?>(null);

    public Task<DiscussionThreadResult?> CloseDiscussionThreadAsync(Guid threadId, CancellationToken cancellationToken)
        => Task.FromResult<DiscussionThreadResult?>(null);

    public Task<DiscussionThreadResult?> SetDiscussionThreadArchivedAsync(Guid threadId, bool archived, CancellationToken cancellationToken)
        => Task.FromResult<DiscussionThreadResult?>(null);

    public Task<DiscussionThreadResult?> AdvanceDiscussionThreadReadCursorAsync(Guid threadId, string readerProjectId, Guid lastReadMessageId, CancellationToken cancellationToken)
        => Task.FromResult<DiscussionThreadResult?>(null);

    public Task<DiscussionThreadDetailResult> CreateDiscussionThreadAsync(DiscussionThreadCreateRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<DiscussionMessageResult> CreateDiscussionMessageAsync(DiscussionMessageCreateRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<MemoryDataRetentionRunResult> RunMemoryDataRetentionAsync(MemoryDataRetentionRunRequest request, CancellationToken cancellationToken)
        => Task.FromResult(BuildRetentionResult(request.Mode));

    public Task<IReadOnlyList<SourceConnectionResult>> GetSourcesAsync(SourceListRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SourceConnectionResult>>(
        [
            new SourceConnectionResult(Guid.NewGuid(), request.ProjectId, "Local Repo", SourceKind.LocalRepo, true, """{"rootPath":"C:/Repositories/Example/ContextHub"}""", false, string.Empty, DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow)
        ]);

    private static MaintenanceStatusResult BuildInactiveMaintenanceStatus()
        => new(
            MaintenancePhase.Inactive,
            false,
            string.Empty,
            string.Empty,
            null,
            null,
            null,
            null,
            string.Empty,
            15,
            0,
            []);

    private static MemoryDataRetentionRunResult BuildRetentionResult(MemoryDataRetentionRunMode mode)
    {
        var now = DateTimeOffset.UtcNow;
        var thresholds = new MemoryDataRetentionPolicyThresholds(365, 180, 0, 0, 0.55m, 0.70m, 50, 90, 20, 5000);
        var autoDeleteCandidates = new[]
        {
            new MemoryDataRetentionCandidateResult(
                Guid.Parse("62000000-0000-0000-0000-000000000001"),
                ProjectContext.DefaultProjectId,
                "Expired low signal memory",
                MemoryType.Episode,
                MemoryStatus.Archived,
                0.20m,
                0.40m,
                now.AddDays(-400),
                0,
                0,
                MemoryRetentionRecommendedAction.Delete,
                ["archivedRetentionExpired", "lowImportance", "lowConfidence"],
                [])
        };
        var reviewCandidates = new[]
        {
            new MemoryDataRetentionCandidateResult(
                Guid.Parse("62000000-0000-0000-0000-000000000002"),
                ProjectContext.DefaultProjectId,
                "Important archived decision",
                MemoryType.Decision,
                MemoryStatus.Archived,
                0.95m,
                0.90m,
                now.AddDays(-500),
                1,
                2,
                MemoryRetentionRecommendedAction.Keep,
                ["archivedRetentionExpired"],
                ["protectedType", "linkedMemory"])
        };
        var deletedItems = mode == MemoryDataRetentionRunMode.ApplyAutoDelete ? 1 : 0;
        var resultJson = System.Text.Json.JsonSerializer.Serialize(new
        {
            mode,
            autoDeleteCandidateCount = autoDeleteCandidates.Length,
            reviewCandidateCount = reviewCandidates.Length,
            autoDeleteCandidates,
            reviewCandidates,
            deletedItems,
            blockedReasons = new[] { "protectedType", "linkedMemory" },
            policyThresholds = thresholds
        }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        return new MemoryDataRetentionRunResult(
            Guid.NewGuid(),
            now.AddDays(-365),
            deletedItems,
            deletedItems,
            deletedItems,
            deletedItems,
            deletedItems,
            [ProjectContext.DefaultProjectId],
            mode == MemoryDataRetentionRunMode.PreviewDelete,
            mode,
            thresholds,
            autoDeleteCandidates.Length,
            reviewCandidates.Length,
            autoDeleteCandidates,
            reviewCandidates,
            ["archivedRetentionExpired", "lowImportance", "lowConfidence"],
            ["protectedType", "linkedMemory"],
            now.AddSeconds(-2),
            now,
            resultJson);
    }

    public Task<SourceConnectionResult> CreateSourceAsync(SourceConnectionCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SourceConnectionResult(Guid.NewGuid(), request.ProjectId, request.Name, request.SourceKind, request.Enabled, request.ConfigJson, !string.IsNullOrWhiteSpace(request.SecretJson), string.Empty, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Task<SourceConnectionResult> UpdateSourceAsync(SourceConnectionUpdateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SourceConnectionResult(request.Id, request.ProjectId ?? ProjectContext.DefaultProjectId, request.Name ?? "Updated Source", SourceKind.LocalRepo, request.Enabled ?? true, request.ConfigJson ?? "{}", !string.IsNullOrWhiteSpace(request.SecretJson), string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow));

    public Task<EnqueueSourceSyncResult> SyncSourceAsync(Guid id, SourceSyncRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new EnqueueSourceSyncResult(Guid.NewGuid(), MemoryJobStatus.Pending));

    public Task<IReadOnlyList<SourceSyncRunResult>> GetSourceRunsAsync(Guid id, string? projectId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SourceSyncRunResult>>(
        [
            new SourceSyncRunResult(Guid.NewGuid(), id, projectId ?? ProjectContext.DefaultProjectId, SourceSyncTrigger.Manual, SourceSyncStatus.Completed, 8, 4, 1, 0, "before", "after", string.Empty, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(-4))
        ]);

    public Task<IReadOnlyList<GovernanceFindingResult>> GetGovernanceFindingsAsync(GovernanceFindingListRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<GovernanceFindingResult>>(
        [
            new GovernanceFindingResult(Guid.NewGuid(), request.ProjectId, null, Guid.NewGuid(), null, GovernanceFindingType.ReindexRequired, GovernanceFindingStatus.Open, "需要重新索引：示範記憶", "目前向量資料未對齊。", "{}", "demo", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow)
        ]);

    public Task<GovernanceAnalyzeResult> AnalyzeGovernanceAsync(GovernanceAnalyzeRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new GovernanceAnalyzeResult(request.ProjectId, 1, 1, DateTimeOffset.UtcNow));

    public Task<GovernanceFindingResult> AcceptGovernanceFindingAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult(new GovernanceFindingResult(id, ProjectContext.DefaultProjectId, null, Guid.NewGuid(), null, GovernanceFindingType.ReindexRequired, GovernanceFindingStatus.Accepted, "接受 finding", "accepted", "{}", "demo", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));

    public Task<GovernanceFindingResult> DismissGovernanceFindingAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult(new GovernanceFindingResult(id, ProjectContext.DefaultProjectId, null, Guid.NewGuid(), null, GovernanceFindingType.ReindexRequired, GovernanceFindingStatus.Dismissed, "忽略 finding", "dismissed", "{}", "demo", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<EvaluationSuiteResult>> GetEvaluationSuitesAsync(string projectId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<EvaluationSuiteResult>>(
        [
            new EvaluationSuiteResult(Guid.NewGuid(), projectId, "Dashboard Test Suite", "Demo suite", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow, [new EvaluationCaseResult(Guid.NewGuid(), Guid.NewGuid(), projectId, "Scenario", "demo query", [], ["demo-memory"], DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow)])
        ]);

    public Task<EvaluationSuiteResult> CreateEvaluationSuiteAsync(EvaluationSuiteCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new EvaluationSuiteResult(Guid.NewGuid(), request.ProjectId, request.Name, request.Description, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []));

    public Task<EvaluationRunResult> RunEvaluationAsync(EvaluationRunRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new EvaluationRunResult(Guid.NewGuid(), request.SuiteId, ProjectContext.DefaultProjectId, EvaluationRunStatus.Completed, "compact", request.QueryMode, request.UseSummaryLayer, request.TopK, 1m, 1m, 1m, 10d, string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []));

    public Task<EvaluationRunResult?> GetEvaluationRunAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult<EvaluationRunResult?>(new EvaluationRunResult(id, Guid.NewGuid(), ProjectContext.DefaultProjectId, EvaluationRunStatus.Completed, "compact", MemoryQueryMode.CurrentOnly, false, 5, 1m, 1m, 1m, 10d, string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, []));

    public Task<IReadOnlyList<SuggestedActionResult>> GetSuggestedActionsAsync(SuggestedActionListRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SuggestedActionResult>>(
        [
            new SuggestedActionResult(Guid.NewGuid(), request.ProjectId, SuggestedActionType.ReindexProject, SuggestedActionStatus.Pending, "重新索引專案", "評測品質回退。", "{}", string.Empty, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, null)
        ]);

    public Task<SuggestedActionMutationResult> AcceptSuggestedActionAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult(new SuggestedActionMutationResult(new SuggestedActionResult(id, ProjectContext.DefaultProjectId, SuggestedActionType.ReindexProject, SuggestedActionStatus.Executed, "重新索引專案", "已執行。", "{}", string.Empty, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow), Guid.NewGuid()));

    public Task<SuggestedActionResult> DismissSuggestedActionAsync(Guid id, CancellationToken cancellationToken)
        => Task.FromResult(new SuggestedActionResult(id, ProjectContext.DefaultProjectId, SuggestedActionType.ReindexProject, SuggestedActionStatus.Dismissed, "重新索引專案", "已忽略。", "{}", string.Empty, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, null));

    public Task<IReadOnlyList<TenantResult>> GetTenantsAsync(bool includeArchived, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TenantResult>>(
        [
            DemoTenant()
        ]);

    public Task<TenantResult> CreateTenantAsync(TenantCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new TenantResult(Guid.NewGuid(), request.Slug, request.DisplayName, TenantStatus.Active, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<TenantUserResult>> GetTenantUsersAsync(Guid tenantId, bool includeArchived, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TenantUserResult>>(
        [
            DemoUser(tenantId)
        ]);

    public Task<TenantUserResult> CreateTenantUserAsync(TenantUserCreateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new TenantUserResult(Guid.NewGuid(), request.TenantId, request.Username, request.DisplayName, request.Email, request.Role, TenantUserStatus.Active, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<TenantProjectGrantResult>> GetTenantProjectGrantsAsync(Guid tenantId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<TenantProjectGrantResult>>(
        [
            new TenantProjectGrantResult(Guid.Parse("74000000-0000-0000-0000-000000000001"), tenantId, "ContextHub", true, true, true, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow)
        ]);

    public Task<TenantProjectGrantResult> UpsertTenantProjectGrantAsync(TenantProjectGrantUpsertRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new TenantProjectGrantResult(Guid.NewGuid(), request.TenantId, request.ProjectId, request.CanRead, request.CanWrite, request.CanManageTokens, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

    public Task<IReadOnlyList<ApiTokenResult>> GetApiTokensAsync(Guid tenantId, bool includeRevoked, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<ApiTokenResult>>(
        [
            new ApiTokenResult(Guid.Parse("75000000-0000-0000-0000-000000000001"), tenantId, DemoUser(tenantId).Id, "Codex MCP", "外部連線", "ctxh_demo", "9F0A", ["memory:read"], ["ContextHub"], null, null, DateTimeOffset.UtcNow.AddMinutes(-10), "203.0.113.42", "codex-mcp-client/1.0", DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow)
        ]);

    public Task<ApiTokenCreatedResult> CreateApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken)
    {
        var token = new ApiTokenResult(Guid.NewGuid(), request.TenantId, request.OwnerUserId, request.Name, request.Notes ?? string.Empty, "ctxh_demo", "9F0A", request.Scopes ?? ["memory:read"], request.AllowedProjectIds ?? [], request.ExpiresAt, null, null, string.Empty, string.Empty, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        return Task.FromResult(new ApiTokenCreatedResult(token, "ctxh_demo_plain_token_9F0A"));
    }

    public Task<ApiTokenResult> UpdateApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new ApiTokenResult(tokenId, DemoTenant().Id, DemoUser(DemoTenant().Id).Id, request.Name ?? "Updated Token", request.Notes ?? string.Empty, "ctxh_demo", "9F0A", request.Scopes ?? ["memory:read"], request.AllowedProjectIds ?? [], request.ExpiresAt, null, null, string.Empty, string.Empty, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));

    public Task<ApiTokenResult> RevokeApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
        => Task.FromResult(new ApiTokenResult(tokenId, DemoTenant().Id, DemoUser(DemoTenant().Id).Id, "Revoked Token", "已撤銷", "ctxh_demo", "9F0A", ["memory:read"], ["ContextHub"], null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(-10), "203.0.113.42", "codex-mcp-client/1.0", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow));

    public Task<ApiTokenCreatedResult> RegenerateApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        var token = new ApiTokenResult(tokenId, DemoTenant().Id, DemoUser(DemoTenant().Id).Id, "Regenerated Token", string.Empty, "ctxh_new", "1A2B", ["memory:read"], ["ContextHub"], null, null, null, string.Empty, string.Empty, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);
        return Task.FromResult(new ApiTokenCreatedResult(token, "ctxh_new_plain_token_1A2B"));
    }

    public Task<CurrentUserResult> GetCurrentUserAsync(CancellationToken cancellationToken)
    {
        var tenant = DemoTenant();
        var user = DemoUser(tenant.Id);
        return Task.FromResult(new CurrentUserResult(tenant.Id, user.Id, user.Username, user.DisplayName, user.Email, user.Role));
    }

    public Task<IReadOnlyList<ApiTokenResult>> GetMyApiTokensAsync(bool includeRevoked, CancellationToken cancellationToken)
        => GetApiTokensAsync(DemoTenant().Id, includeRevoked, cancellationToken);

    public Task<ApiTokenCreatedResult> CreateMyApiTokenAsync(ApiTokenCreateRequest request, CancellationToken cancellationToken)
        => CreateApiTokenAsync(request, cancellationToken);

    public Task<ApiTokenResult> UpdateMyApiTokenAsync(Guid tokenId, ApiTokenUpdateRequest request, CancellationToken cancellationToken)
        => UpdateApiTokenAsync(tokenId, request, cancellationToken);

    public Task<ApiTokenCreatedResult> RegenerateMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
        => RegenerateApiTokenAsync(tokenId, cancellationToken);

    public Task<ApiTokenResult> RevokeMyApiTokenAsync(Guid tokenId, CancellationToken cancellationToken)
        => RevokeApiTokenAsync(tokenId, cancellationToken);

    public Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSkillsAsync(projectId, includeArchived, cancellationToken);

    public Task<IReadOnlyList<SkillSummaryResult>> GetSkillsAsync(string? projectId, bool includeArchived, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillSummaryResult>>([]);

    public Task<AgentExecutionDashboardResult> GetAgentExecutionDashboardAsync(string projectId, CancellationToken cancellationToken)
        => Task.FromResult(new AgentExecutionDashboardResult(projectId, Enum.GetValues<AgentExecutionStatus>().ToDictionary(x => x, _ => 0), 0, 0, 0, []));

    public Task<IReadOnlyList<AgentExecutionResult>> GetAgentExecutionsAsync(AgentExecutionListRequest request, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<AgentExecutionResult>>([]);

    public Task<AgentExecutionResult?> GetAgentExecutionAsync(Guid executionId, CancellationToken cancellationToken)
        => Task.FromResult<AgentExecutionResult?>(null);

    public Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillTelemetryAggregateResult>>([]);

    public Task<IReadOnlyList<SkillTelemetryAggregateResult>> GetSkillAnalyticsAsync(string? projectId, int windowDays, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillAnalyticsAsync(projectId, windowDays, cancellationToken);

    public Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillTelemetryTrendPointResult>>([]);

    public Task<IReadOnlyList<SkillTelemetryTrendPointResult>> GetSkillAnalyticsTrendAsync(string? projectId, int windowDays, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillAnalyticsTrendAsync(projectId, windowDays, cancellationToken);

    public Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(CancellationToken cancellationToken)
        => Task.FromResult(new SkillMetadataGovernanceReviewResult(0, 0, 0, 0, 0, true, false, []));

    public Task<SkillMetadataGovernanceReviewResult> GetSkillGovernanceAsync(DashboardExportAccount account, CancellationToken cancellationToken)
        => GetSkillGovernanceAsync(cancellationToken);

    public Task<SkillReindexResult> ReindexSkillsAsync(SkillReindexRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SkillReindexResult(Guid.NewGuid(), SkillSearchGenerationStatus.Active, 0, "{}", true, false));

    public Task<IReadOnlyList<SkillSearchGenerationResult>> GetSkillSearchGenerationsAsync(CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillSearchGenerationResult>>([]);

    public Task<SkillReindexResult> ActivateSkillSearchGenerationAsync(SkillSearchGenerationActivateRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SkillReindexResult(request.GenerationId, SkillSearchGenerationStatus.Active, 0, "{}", true, false));

    public Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => ReconcileSkillTelemetryAsync(request, cancellationToken);

    public Task<SkillTelemetryReconciliationResult> ReconcileSkillTelemetryAsync(SkillTelemetryReconciliationRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new SkillTelemetryReconciliationResult(Guid.NewGuid(), 0, 0, 0, 0, 0, request.RawEventRetentionDays, request.AggregateRetentionDays, DateTimeOffset.UtcNow, false));

    public Task<SkillImportPreviewResult> PreviewSkillImportAsync(SkillImportPreviewRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillImportResult> ImportSkillAsync(SkillImportRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillVersionSummaryResult> PublishSkillVersionAsync(SkillPublishRequest request, DashboardExportAccount account, CancellationToken cancellationToken)
        => PublishSkillVersionAsync(request, cancellationToken);

    public Task<SkillVersionSummaryResult> ChangeSkillVersionLifecycleAsync(SkillLifecycleRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillSummaryResult> SetSkillDefaultVersionAsync(SkillDefaultVersionRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => UpsertSkillBindingAsync(request, cancellationToken);

    public Task<SkillBindingResult> UpsertSkillBindingAsync(SkillBindingUpsertRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<PortableSkillBundle> ExportSkillVersionAsync(Guid skillVersionId, DashboardExportAccount account, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<SkillVersionDiffResult> DiffSkillVersionsAsync(Guid skillId, Guid leftVersionId, Guid rightVersionId,
        DashboardExportAccount account, CancellationToken cancellationToken)
        => DiffSkillVersionsAsync(skillId, leftVersionId, rightVersionId, cancellationToken);

    public Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillSourceObservationsAsync(skillId, cancellationToken);

    public Task<IReadOnlyList<SkillSourceObservationResult>> GetSkillSourceObservationsAsync(Guid skillId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillSourceObservationResult>>([]);

    public Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request, DashboardExportAccount account,
        CancellationToken cancellationToken) => RecordSkillSourceObservationAsync(request, cancellationToken);

    public Task<SkillSourceObservationResult> RecordSkillSourceObservationAsync(SkillSourceObservationRequest request, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SkillResolutionDetailResult>>([]);

    public Task<IReadOnlyList<SkillResolutionDetailResult>> GetSkillResolutionsAsync(string? projectId, int limit, DashboardExportAccount account,
        CancellationToken cancellationToken)
        => GetSkillResolutionsAsync(projectId, limit, cancellationToken);

    public Task<IReadOnlyList<SecurityAuditEventResult>> GetSecurityAuditEventsAsync(Guid? tenantId, int limit, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<SecurityAuditEventResult>>(
        [
            new SecurityAuditEventResult(Guid.NewGuid(), tenantId ?? DemoTenant().Id, DemoUser(tenantId ?? DemoTenant().Id).Id, Guid.Parse("75000000-0000-0000-0000-000000000001"), SecurityAuditEventType.ApiTokenAuthenticated, "Succeeded", "203.0.113.42", "codex-mcp-client/1.0", """{"name":"Codex MCP"}""", DateTimeOffset.UtcNow.AddMinutes(-10))
        ]);

    private static TenantResult DemoTenant()
        => new(Guid.Parse("72000000-0000-0000-0000-000000000001"), "context-team", "Context Team", TenantStatus.Active, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow);

    private static TenantUserResult DemoUser(Guid tenantId)
        => new(Guid.Parse("73000000-0000-0000-0000-000000000001"), tenantId, "admin", "Admin User", "admin@example.com", TenantUserRole.Owner, TenantUserStatus.Active, DateTimeOffset.UtcNow.AddMinutes(-10), DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow);

    public Task<IReadOnlyList<StorageTableSummaryResult>> GetStorageTablesAsync(CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult<IReadOnlyList<StorageTableSummaryResult>>(
        [
            new StorageTableSummaryResult("memory_items", "記憶主體與 metadata", 24, ["id", "title", "content", "summary"]),
            new StorageTableSummaryResult("runtime_log_entries", "DB-first runtime logs", 4, ["id", "service_name", "message"])
        ]);

    public Task<StorageTableRowsResult> GetStorageRowsAsync(StorageRowsRequest request, CancellationToken cancellationToken, DashboardExportAccount? account = null)
        => Task.FromResult(new StorageTableRowsResult(
            request.Table,
            "記憶主體與 metadata",
            ["id", "title", "content", "summary"],
            ["title", "content", "summary"],
            request.Query,
            request.Column,
            new PagedResult<StorageRowResult>(
                [
                    new StorageRowResult(new Dictionary<string, string?>
                    {
                        ["id"] = _memory.Id.ToString(),
                        ["title"] = _memory.Title,
                        ["content"] = _memory.Content,
                        ["summary"] = _memory.Summary
                    })
                ],
                request.Page,
                request.PageSize,
                1)));

    public Task<PerformanceMeasureResult> MeasurePerformanceAsync(PerformanceMeasureRequest request, CancellationToken cancellationToken,
        DashboardExportAccount? account = null)
        => Task.FromResult(new PerformanceMeasureResult(
            "Http",
            "compact",
            "intfloat/multilingual-e5-small",
            384,
            request.SearchLimit,
            request.IncludeArchived,
            request.WarmupIterations,
            request.MeasurementIterations,
            2,
            42,
            1,
            1,
            1,
            request.MeasurementMode,
            request.MeasurementDurationSeconds,
            request.MaxMeasurementIterations,
            request.MeasurementMode == PerformanceMeasurementMode.Duration
                ? request.MeasurementDurationSeconds * 1000
                : request.MeasurementIterations * 6,
            new PerformanceMetricResult("ms", request.MeasurementIterations, 1, 1, 1, 1, 1),
            new PerformanceMetricResult("ms", request.MeasurementIterations, 2, 2, 2, 2, 1),
            new PerformanceMetricResult("ms", request.MeasurementIterations, 3, 3, 3, 3, 1),
            new PerformanceMetricResult("ms", request.MeasurementIterations, 4, 4, 4, 4, 1),
            new PerformanceMetricResult("ms", request.MeasurementIterations, 5, 5, 5, 5, 1),
            new PerformanceMetricResult("ms", request.MeasurementIterations, 6, 6, 6, 6, 1),
            DateTimeOffset.UtcNow));

    public Task<AgentConnectivitySettingsResult> GetAgentConnectivitySettingsAsync(CancellationToken cancellationToken)
        => Task.FromResult(new AgentConnectivitySettingsResult(true, AgentConnectivityTelemetryProfile.Balanced, 0.2, 1.0, 60, 15, 100, 60, 7, 14));

    public Task<AgentConnectivityStatusResult> GetAgentConnectivityStatusAsync(string? projectId, CancellationToken cancellationToken)
        => Task.FromResult(new AgentConnectivityStatusResult(
            string.IsNullOrWhiteSpace(projectId) ? "ContextHub" : projectId,
            AgentConnectivityStatus.Healthy,
            DateTimeOffset.UtcNow.AddSeconds(-15),
            24,
            1,
            0.04,
            180,
            "Recent agent connectivity telemetry is healthy."));

    public Task<IReadOnlyList<AgentConnectivitySummaryResult>> GetAgentConnectivitySummariesAsync(
        AgentConnectivitySummaryQuery request,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        IReadOnlyList<AgentConnectivitySummaryResult> rows =
        [
            new(
                now.AddMinutes(-1),
                1,
                string.IsNullOrWhiteSpace(request.ProjectId) ? "ContextHub" : request.ProjectId,
                "stdio-bridge",
                "context-hub.local",
                "mcp-streamable-http",
                "tools/call",
                "memory_search",
                12,
                11,
                1,
                0,
                0,
                1,
                120,
                180,
                260,
                now.AddSeconds(-20),
                AgentConnectivityStatus.Degraded)
        ];
        return Task.FromResult(rows);
    }

    public Task<IReadOnlyList<AgentConnectivityRecentObservationResult>> GetRecentAgentConnectivityObservationsAsync(
        string? projectId,
        string? agentId,
        int limit,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentConnectivityRecentObservationResult> rows =
        [
            new(
                Guid.Parse("aaaaaaaa-1111-2222-3333-000000000001"),
                string.IsNullOrWhiteSpace(projectId) ? "ContextHub" : projectId,
                string.IsNullOrWhiteSpace(agentId) ? "stdio-bridge" : agentId,
                "context-hub.local",
                "tools/call",
                "memory_search",
                true,
                null,
                string.Empty,
                132,
                false,
                "dashboard-test",
                DateTimeOffset.UtcNow.AddSeconds(-30))
        ];
        return Task.FromResult(rows);
    }
}

internal sealed class FakeDockerMetricsService : IDockerMetricsService
{
    public Task<DockerStackSnapshotResult> GetSnapshotAsync(CancellationToken cancellationToken)
        => Task.FromResult(new DockerStackSnapshotResult(
            "Healthy",
            string.Empty,
            new Memory.Dashboard.Services.DockerHostSummaryResult("docker-host", "28.1", "Docker Desktop", "linux", 8, 8L * 1024 * 1024 * 1024, 5L * 1024 * 1024 * 1024, 5, 3, 2, DateTimeOffset.UtcNow),
            [
                new Memory.Dashboard.Services.DockerContainerMetricResult("contexthub-postgres-1", "postgres", "pgvector/pgvector:pg17", "running", "healthy", 0, 0.8, 1536L * 1024 * 1024, 4096L * 1024 * 1024, 24_000, 22_000, 18_000, 12_000),
                new Memory.Dashboard.Services.DockerContainerMetricResult("contexthub-redis-1", "redis", "redis:7.4-alpine", "running", "healthy", 1, 0.3, 192L * 1024 * 1024, 1024L * 1024 * 1024, 9_000, 8_500, 1_200, 900),
                new Memory.Dashboard.Services.DockerContainerMetricResult("contexthub-embedding-service-1", "embedding-service", "context-hub/embedding-service:local", "running", "healthy", 0, 3.2, 1024L * 1024 * 1024, 4096L * 1024 * 1024, 15_000, 13_500, 6_000, 4_800),
                new Memory.Dashboard.Services.DockerContainerMetricResult("contexthub-mcp-server-1", "mcp-server", "context-hub/mcp", "running", "healthy", 0, 1.2, 512L * 1024 * 1024, 1024L * 1024 * 1024, 12_000, 16_000, 4_000, 3_500)
            ],
            [
                new DockerImageSummaryResult("image-1", "context-hub/mcp:local", 512L * 1024 * 1024, 1)
            ],
            [
                new Memory.Dashboard.Services.DockerVolumeSummaryResult("contexthub_postgres-data", "local", 1024L * 1024 * 1024, "/var/lib/docker/volumes/contexthub_postgres-data"),
                new Memory.Dashboard.Services.DockerVolumeSummaryResult("contexthub_redis-data", "local", 256L * 1024 * 1024, "/var/lib/docker/volumes/contexthub_redis-data")
            ]));

    public Task<RestartAppContainersResult> RestartAppContainersAsync(RestartAppContainersRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new RestartAppContainersResult(
            "dashboard-test-instance",
            "contexthub",
            ["dashboard", "mcp-server", "worker", "embedding-service"],
            [],
            DateTimeOffset.UtcNow));
}

internal sealed class FakeInstanceSettingsService(IOptions<DashboardOptions> dashboardOptionsAccessor) : IInstanceSettingsService
{
    private InstanceSettingsSnapshot _snapshot = CreateSnapshot(dashboardOptionsAccessor.Value, "admin");

    public Task<InstanceSettingsSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
        => Task.FromResult(_snapshot);

    public Task<InstanceSettingsSnapshot> UpdateAsync(InstanceSettingsUpdateRequest request, string updatedBy, CancellationToken cancellationToken)
    {
        DashboardInstanceSettingsService.Validate(request);
        _snapshot = _snapshot with
        {
            SettingsRevision = _snapshot.SettingsRevision + 1,
            SettingsUpdatedAtUtc = DateTimeOffset.UtcNow,
            Behavior = new InstanceBehaviorSettingsResult(
                request.Behavior.ConversationAutomationEnabled,
                request.Behavior.HostEventIngestionEnabled,
                request.Behavior.AgentSupplementalIngestionEnabled,
                request.Behavior.IdleThresholdMinutes,
                request.Behavior.PromotionMode,
                request.Behavior.ExcerptMaxLength,
                request.Behavior.DefaultProjectId,
                request.Behavior.DefaultQueryMode,
                request.Behavior.DefaultUseSummaryLayer,
                request.Behavior.SharedSummaryAutoRefreshEnabled,
                new DashboardSnapshotPollingSettingsResult(
                    request.Behavior.SnapshotPolling.StatusCoreSeconds,
                    request.Behavior.SnapshotPolling.EmbeddingRuntimeSeconds,
                    request.Behavior.SnapshotPolling.DependenciesHealthSeconds,
                    request.Behavior.SnapshotPolling.DockerHostSeconds,
                    request.Behavior.SnapshotPolling.DependencyResourcesSeconds,
                    request.Behavior.SnapshotPolling.RecentOperationsSeconds,
                    request.Behavior.SnapshotPolling.ResourceChartSeconds),
                request.Behavior.OverviewPollingSeconds,
                request.Behavior.MetricsPollingSeconds,
                request.Behavior.JobsPollingSeconds,
                request.Behavior.LogsPollingSeconds,
                request.Behavior.PerformancePollingSeconds),
            DashboardAuth = new InstanceDashboardAuthSettingsResult(
                request.DashboardAuth.AdminUsername,
                request.DashboardAuth.SessionTimeoutMinutes)
        };

        _ = updatedBy;
        return Task.FromResult(_snapshot);
    }

    public Task<InstanceSettingsSnapshot> ResetAsync(string updatedBy, CancellationToken cancellationToken)
    {
        _snapshot = _snapshot with
        {
            SettingsRevision = 0,
            SettingsUpdatedAtUtc = null,
            DashboardAuth = new InstanceDashboardAuthSettingsResult(
                "admin",
                dashboardOptionsAccessor.Value.SessionTimeoutMinutes)
        };

        _ = updatedBy;
        return Task.FromResult(_snapshot);
    }

    public Task<DashboardAuthenticationSettings> GetDashboardAuthenticationSettingsAsync(CancellationToken cancellationToken)
        => Task.FromResult(new DashboardAuthenticationSettings(
            _snapshot.DashboardAuth.AdminUsername,
            "AQAAAAIAAYagAAAAEIbguUQEApMQehlC51gjy+uGulsE4ahRI7UtbdAlSsGMynNrNM3J3KfsJL+3IuBUxQ==",
            _snapshot.DashboardAuth.SessionTimeoutMinutes));

    private static InstanceSettingsSnapshot CreateSnapshot(DashboardOptions options, string username)
        => new(
            options.InstanceId,
            "context-hub-test",
            options.ComposeProject,
            "2026.04.12-test",
            DateTimeOffset.Parse("2026-04-12T00:30:00+00:00"),
            2,
            DateTimeOffset.UtcNow.AddMinutes(-15),
            new InstanceBehaviorSettingsResult(
                false,
                true,
                true,
                20,
                "Automatic",
                240,
                ProjectContext.DefaultProjectId,
                MemoryQueryMode.CurrentOnly,
                false,
                true,
                new DashboardSnapshotPollingSettingsResult(
                    5,
                    5,
                    5,
                    5,
                    5,
                    5,
                    5),
                options.Polling.OverviewSeconds,
                options.Polling.MetricsSeconds,
                options.Polling.JobsSeconds,
                options.Polling.LogsSeconds,
                options.Polling.PerformanceSeconds),
            new InstanceDashboardAuthSettingsResult(username, options.SessionTimeoutMinutes),
            new ConversationAutomationStatusResult(0, 0, 0, string.Empty));
}
