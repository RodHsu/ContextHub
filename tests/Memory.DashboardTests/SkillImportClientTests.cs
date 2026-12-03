using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Memory.Application;
using Memory.Dashboard.Services;
using Memory.Domain;

namespace Memory.DashboardTests;

public sealed class SkillImportClientTests
{
    private static readonly SkillImportPreviewRequest Draft = new(
        "fixture-import", "Synthetic skill", "Synthetic description", "Use only in tests.", "1.0.0",
        new([new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "---\nname: Synthetic skill\ndescription: Synthetic description\n---\n# Test\nSynthetic text only.")))]),
        SkillSourceKind.LocalUpload, "fixture:import", "manual", "MIT");

    [Fact]
    public async Task Preview_and_import_use_the_same_account_and_send_the_reviewed_digest()
    {
        var account = DashboardExportAccount.Require(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new("contexthub:tenant_id", Guid.NewGuid().ToString("D")),
            new("contexthub:user_id", Guid.NewGuid().ToString("D"))
        ], "Synthetic")));
        var preview = PortableSkillBundleValidator.Validate(Draft);
        Assert.True(preview.CanImport);
        var paths = new List<string>();
        using var handler = new ImportHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.True(request.Options.TryGetValue(DashboardExportAccount.RequestOption, out var bound));
            Assert.Equal(account, bound);
            paths.Add(request.RequestUri!.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (paths.Count == 1)
            {
                Assert.Equal(Draft.StableKey, body.RootElement.GetProperty("stableKey").GetString());
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(preview) };
            }

            Assert.Equal(preview.ContentHash, body.RootElement.GetProperty("expectedContentHash").GetString());
            Assert.Equal("synthetic-fixed-intent", body.RootElement.GetProperty("idempotencyKey").GetString());
            Assert.Equal(Draft.StableKey, body.RootElement.GetProperty("skill").GetProperty("stableKey").GetString());
            return new(HttpStatusCode.Conflict);
        });
        using var http = new HttpClient(handler) { BaseAddress = new("https://dashboard.test") };
        var client = new ContextHubApiClient(http);
        var reviewed = await client.PreviewSkillImportAsync(Draft, account, CancellationToken.None);
        Assert.Equal(preview.ContentHash, reviewed.ContentHash);
        var submission = new SkillImportRequest(Draft, "synthetic-fixed-intent", reviewed.ContentHash);
        var rejection = await Assert.ThrowsAsync<HttpRequestException>(() => client.ImportSkillAsync(submission, account, CancellationToken.None));
        Assert.Equal(HttpStatusCode.Conflict, rejection.StatusCode);
        Assert.Equal(["/api/skills/import/preview", "/api/skills/import"], paths);
    }

    private sealed class ImportHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
