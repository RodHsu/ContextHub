using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Memory.DashboardTests;

public sealed partial class DashboardBrowserUiTests
{
    [Theory]
    [InlineData(false, false, 1366, 768)]
    [InlineData(true, false, 390, 844)]
    [InlineData(false, true, 1366, 768)]
    public async Task File_Upload_Should_Check_Identity_Before_Sending_Same_Origin_Chunks(bool isDuplicate, bool interrupted, int width, int height)
    {
        const int chunkBytes = 64 * 1024;
        const string fileName = "檔案驗證.txt";
        const string purpose = "查驗歷史資料";
        const string projectId = "dashboard-test";
        const string ticket = "opaque-dashboard-fixture-ticket";
        const string fileId = "aaaaaaaa-1000-0000-0000-000000000001";
        const string versionId = "aaaaaaaa-2000-0000-0000-000000000001";
        var content = Enumerable.Range(0, 2 * chunkBytes + 13).Select(index => (byte)((index * 31 + index / 257) % 251)).ToArray();
        var expectedDigest = Convert.ToHexStringLower(SHA256.HashData(content));
        var posted = new List<ObservedUploadRequest>();

        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-upload", width, height));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/files?fileUploadFixture=true");
        var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
        await page.RouteAsync($"{origin}/files/uploads/**", async route =>
        {
            var request = route.Request;
            var path = new Uri(request.Url).AbsolutePath;
            posted.Add(new(path, request.Method, request.Headers, request.PostDataBuffer));

            if (path == "/files/uploads/admit")
            {
                if (isDuplicate)
                    await ReplyAsync(route, new { outcome = "ExactDuplicate", fileId, fileVersionId = versionId });
                else
                    await ReplyAsync(route, new
                    {
                        outcome = "UploadRequired",
                        ticket,
                        chunkBytes,
                        maxBytesPerSecond = 32 * 1024 * 1024,
                        revision = 4,
                        expiresAt = DateTimeOffset.UtcNow.AddMinutes(5)
                    });
                return;
            }

            if (path.StartsWith("/files/uploads/chunks/", StringComparison.Ordinal) &&
                int.TryParse(path["/files/uploads/chunks/".Length..], CultureInfo.InvariantCulture, out var index))
            {
                if (interrupted && index == 0)
                {
                    await route.AbortAsync();
                    return;
                }

                await ReplyAsync(route, new { revision = 5 + index, bytesTransferred = request.PostDataBuffer?.Length ?? 0 });
                return;
            }

            if (interrupted && path == "/files/uploads/status")
            {
                await ReplyAsync(route, new { state = "Active", revision = 5, usedBytes = chunkBytes, totalBytes = content.Length });
                return;
            }

            if (path == "/files/uploads/complete")
            {
                await ReplyAsync(route, new { outcome = "Created", fileId, fileVersionId = versionId });
                return;
            }

            await route.FulfillAsync(new() { Status = 404 });
        });

        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync(projectId);
        var form = page.Locator("#managed-file-upload");
        var fileInput = form.Locator("input[name=UploadFile]");
        var purposeInput = form.Locator("input[name=Purpose]");
        await Expect(fileInput).ToBeVisibleAsync();
        await fileInput.SetInputFilesAsync(new FilePayload { Name = fileName, MimeType = "text/plain", Buffer = content });
        await purposeInput.FillAsync(purpose);
        await form.GetByRole(AriaRole.Button, new() { Name = "開始上傳", Exact = true }).ClickAsync();
        if (interrupted)
        {
            var resume = form.GetByRole(AriaRole.Button, new() { Name = "繼續上傳", Exact = true });
            await Expect(resume).ToBeEnabledAsync();
            await resume.ClickAsync();
        }

        var status = form.GetByRole(AriaRole.Status);
        await Expect(status).ToHaveAttributeAsync("data-upload-outcome", isDuplicate ? "ExactDuplicate" : "Created");
        await Expect(status).ToContainTextAsync(isDuplicate ? "已存在相同檔案" : "上傳完成");

        var expectedPaths = new List<string> { "/files/uploads/admit" };
        if (!isDuplicate)
        {
            expectedPaths.Add("/files/uploads/chunks/0");
            if (interrupted) expectedPaths.Add("/files/uploads/status");
            expectedPaths.AddRange(["/files/uploads/chunks/1", "/files/uploads/chunks/2", "/files/uploads/complete"]);
        }
        Assert.Equal(expectedPaths, posted.Select(request => request.Path));
        var admission = posted[0];
        Assert.Equal("POST", admission.Method);
        using var admissionJson = JsonDocument.Parse(Assert.IsType<byte[]>(admission.Body));
        var requestBody = admissionJson.RootElement;
        Assert.Equal(projectId, requestBody.GetProperty("projectId").GetString());
        Assert.Equal(fileName, requestBody.GetProperty("fileName").GetString());
        Assert.Equal("text/plain", requestBody.GetProperty("contentType").GetString());
        Assert.Equal(purpose, requestBody.GetProperty("purpose").GetString());
        Assert.Equal(expectedDigest, requestBody.GetProperty("plaintextSha256").GetString());
        Assert.Equal(content.Length, requestBody.GetProperty("plaintextLength").GetInt64());
        Assert.Equal("CreateNewFile", requestBody.GetProperty("intent").GetString());
        Assert.False(string.IsNullOrWhiteSpace(requestBody.GetProperty("requestId").GetString()));

        foreach (var request in posted)
        {
            Assert.False(string.IsNullOrWhiteSpace(request.Headers["requestverificationtoken"]));
            Assert.False(request.Headers.ContainsKey("x-contexthub-capability"));
            Assert.False(request.Headers.ContainsKey("x-transfer-revision"));
        }

        if (isDuplicate) return;

        if (interrupted)
        {
            var statusRequest = Assert.Single(posted, request => request.Path == "/files/uploads/status");
            Assert.Equal("POST", statusRequest.Method);
            Assert.Equal(ticket, statusRequest.Headers["x-upload-ticket"]);
        }

        var reconstructed = new List<byte>(content.Length);
        var chunks = posted.Where(request => request.Path.StartsWith("/files/uploads/chunks/", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, chunks.Length);
        for (var index = 0; index < chunks.Length; index++)
        {
            var chunk = chunks[index];
            var bytes = Assert.IsType<byte[]>(chunk.Body);
            Assert.Equal("PUT", chunk.Method);
            Assert.Equal(index < 2 ? chunkBytes : 13, bytes.Length);
            Assert.Equal(ticket, chunk.Headers["x-upload-ticket"]);
            Assert.Equal((4 + index).ToString(CultureInfo.InvariantCulture), chunk.Headers["x-upload-revision"]);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), chunk.Headers["x-content-sha256"]);
            reconstructed.AddRange(bytes);
        }
        Assert.Equal(content, reconstructed);
        Assert.Equal("POST", posted[^1].Method);
        Assert.Equal(ticket, posted[^1].Headers["x-upload-ticket"]);
        Assert.Equal("7", posted[^1].Headers["x-upload-revision"]);
    }

    private static Task ReplyAsync(IRoute route, object payload) => route.FulfillAsync(new()
    {
        Status = 200,
        ContentType = "application/json",
        Body = JsonSerializer.Serialize(payload)
    });

    private sealed record ObservedUploadRequest(string Path, string Method, IReadOnlyDictionary<string, string> Headers, byte[]? Body);
}
