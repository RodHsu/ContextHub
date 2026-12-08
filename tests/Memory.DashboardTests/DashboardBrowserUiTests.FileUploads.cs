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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task File_Upload_Should_Recheck_An_Unconfirmed_Admission_With_The_Original_Request(bool consumed, bool appendVersion)
    {
        const string projectId = "dashboard-test";
        const string ticket = "fixture-rechecked-upload-ticket";
        const string existingFileId = "aaaaaaaa-1000-0000-0000-000000000001";
        const string existingVersionId = "aaaaaaaa-2000-0000-0000-000000000001";
        const string appendedVersionId = "aaaaaaaa-2000-0000-0000-000000000021";
        var bytes = new byte[] { 41, 83, 117 };
        var requests = new List<ObservedUploadRequest>();
        var admissionCount = 0;

        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-upload-admission-recheck", 1366, 768));
        var origin = _fixture.BaseUri.GetLeftPart(UriPartial.Authority);
        await context.RouteAsync("**/*", route =>
            new Uri(route.Request.Url).GetLeftPart(UriPartial.Authority) == origin ? route.ContinueAsync() : route.AbortAsync());
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, appendVersion ? "/files?fileDownloadFixture=true" : "/files?fileUploadFixture=true");
        await page.RouteAsync($"{origin}/files/uploads/**", async route =>
        {
            var request = route.Request;
            var path = new Uri(request.Url).AbsolutePath;
            requests.Add(new(path, request.Method, request.Headers, request.PostDataBuffer));
            switch (path)
            {
                case "/files/uploads/admit" when ++admissionCount == 1:
                    if (appendVersion)
                        await route.FulfillAsync(new() { Status = 200, ContentType = "application/json", Body = "{" });
                    else
                        await route.AbortAsync();
                    break;
                case "/files/uploads/admit" when consumed:
                    await ReplyAsync(route, new { code = "UploadAdmissionConsumed" }, 409);
                    break;
                case "/files/uploads/admit":
                    await ReplyAsync(route, new
                    {
                        outcome = "UploadRequired",
                        ticket,
                        chunkBytes = 65536,
                        maxBytesPerSecond = 1048576,
                        revision = 1
                    });
                    break;
                case "/files/uploads/chunks/0":
                    await ReplyAsync(route, new { revision = 2, bytesTransferred = bytes.Length });
                    break;
                case "/files/uploads/complete":
                    await ReplyAsync(route, appendVersion
                        ? new { outcome = "Created", fileId = existingFileId, fileVersionId = appendedVersionId }
                        : (object)new { outcome = "Created" });
                    break;
                default:
                    await route.FulfillAsync(new() { Status = 404 });
                    break;
            }
        });

        var project = page.Locator(".dashboard-scope-bar select");
        await project.SelectOptionAsync(projectId);
        var form = page.Locator("#managed-file-upload");
        if (appendVersion)
        {
            var file = page.GetByRole(AriaRole.Button, new() { Name = "release-evidence.pdf", Exact = true });
            var intent = form.Locator("select[name=Intent]");
            var append = intent.Locator("option[value=CreateNewVersion]");
            await Expect(form).ToHaveAttributeAsync("data-project-id", projectId);
            await Expect(append).ToHaveCountAsync(0);
            await file.ClickAsync();
            await Expect(form).ToHaveAttributeAsync("data-append-file-id", existingFileId);
            await Expect(append).ToHaveTextAsync("新增版本至 release-evidence.pdf");

            await project.SelectOptionAsync("dashboard-test-secondary");
            await Expect(form).ToHaveAttributeAsync("data-project-id", "dashboard-test-secondary");
            await Expect(file).ToHaveCountAsync(0);
            await Expect(append).ToHaveCountAsync(0);

            await project.SelectOptionAsync(projectId);
            await file.ClickAsync();
            await intent.SelectOptionAsync("CreateNewVersion");
        }
        await form.Locator("input[name=UploadFile]").SetInputFilesAsync(
            new FilePayload { Name = "admission-recheck.dat", MimeType = "application/octet-stream", Buffer = bytes });
        await form.Locator("input[name=Purpose]").FillAsync("核對原上傳請求");
        await form.GetByRole(AriaRole.Button, new() { Name = "開始上傳", Exact = true }).ClickAsync();

        var status = form.GetByRole(AriaRole.Status);
        await Expect(status).ToContainTextAsync("尚未確認是否已開始上傳");
        if (appendVersion)
        {
            await page.GetByRole(AriaRole.Button, new() { NameRegex = new("^檢視 v1 ") }).ClickAsync();
            await Expect(page.GetByText("v1 （固定版本）", new() { Exact = true })).ToBeVisibleAsync();
            await Expect(status).ToContainTextAsync("尚未確認是否已開始上傳");
        }
        var recheck = form.GetByRole(AriaRole.Button, new() { Name = "核對上傳請求", Exact = true });
        await Expect(recheck).ToBeVisibleAsync();
        var completion = appendVersion ? page.WaitForResponseAsync($"{origin}/files/uploads/complete") : null;
        await recheck.ClickAsync();

        if (consumed)
        {
            await Expect(status).ToContainTextAsync("伺服器已受理這筆請求，票證無法恢復");
            await Expect(recheck).ToBeHiddenAsync();
            await Expect(form.GetByRole(AriaRole.Button, new() { Name = "開始上傳" })).ToBeDisabledAsync();
            await Expect(form.GetByRole(AriaRole.Button, new() { Name = "清除本機紀錄" })).ToBeEnabledAsync();
            Assert.Equal(new[] { "/files/uploads/admit", "/files/uploads/admit" }, requests.Select(request => request.Path));
        }
        else
        {
            await Expect(status).ToHaveAttributeAsync("data-upload-outcome", "Created");
            Assert.Equal(new[] { "/files/uploads/admit", "/files/uploads/admit", "/files/uploads/chunks/0", "/files/uploads/complete" },
                requests.Select(request => request.Path));
            Assert.Equal(ticket, requests[2].Headers["x-upload-ticket"]);
        }

        var first = Assert.IsType<byte[]>(requests[0].Body);
        Assert.Equal(first, Assert.IsType<byte[]>(requests[1].Body));
        using var sent = JsonDocument.Parse(first);
        var original = sent.RootElement;
        Assert.False(string.IsNullOrWhiteSpace(original.GetProperty("requestId").GetString()));
        Assert.Equal(projectId, original.GetProperty("projectId").GetString());
        Assert.Equal(appendVersion ? "CreateNewVersion" : "CreateNewFile", original.GetProperty("intent").GetString());
        if (completion is not null)
        {
            Assert.Equal(existingFileId, original.GetProperty("existingFileId").GetString());
            Assert.Equal(ticket, requests[^1].Headers["x-upload-ticket"]);
            var receipt = Assert.IsType<JsonElement>(await (await completion).JsonAsync());
            Assert.Equal(existingFileId, receipt.GetProperty("fileId").GetString());
            var recordedVersion = receipt.GetProperty("fileVersionId").GetString();
            Assert.Equal(appendedVersionId, recordedVersion);
            Assert.NotEqual(existingVersionId, recordedVersion);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(202)]
    [InlineData(404)]
    [InlineData(409)]
    public async Task File_Upload_Cancel_Should_Retry_Recover_Or_Release_An_Unavailable_Ticket(int firstCancelStatus)
    {
        const string projectId = "dashboard-test";
        const string ticket = "opaque-cancellation-fixture";
        const string fileName = "取消上傳驗證.txt";
        const string purpose = "驗證上傳取消";
        var content = "managed upload cancellation fixture"u8.ToArray();
        var posted = new List<ObservedUploadRequest>();
        var firstCancelSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sendFirstCancelResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelRequests = 0;

        await _fixture.EnsureDashboardRunningAsync();
        await using var context = await _fixture.CreateContextAsync(new("file-upload-cancel", 1366, 768));
        var page = await context.NewPageAsync();
        await LoginAndOpenAsync(page, "/files?fileUploadFixture=true");
        var origin = new Uri(page.Url).GetLeftPart(UriPartial.Authority);
        await page.RouteAsync($"{origin}/files/uploads/**", async route =>
        {
            var request = route.Request;
            var path = new Uri(request.Url).AbsolutePath;
            posted.Add(new(path, request.Method, request.Headers, request.PostDataBuffer));

            switch (path)
            {
                case "/files/uploads/admit":
                    await ReplyAsync(route, new
                    {
                        outcome = "UploadRequired",
                        ticket,
                        chunkBytes = 64 * 1024,
                        maxBytesPerSecond = 32 * 1024 * 1024,
                        revision = 4
                    });
                    break;
                case "/files/uploads/chunks/0":
                    await route.AbortAsync();
                    break;
                case "/files/uploads/cancel":
                    if (++cancelRequests == 1)
                    {
                        firstCancelSeen.SetResult();
                        await sendFirstCancelResponse.Task.WaitAsync(TimeSpan.FromSeconds(10));
                        if (firstCancelStatus == 0)
                            await route.AbortAsync();
                        else if (firstCancelStatus == 404)
                            await ReplyAsync(route, new { code = "UploadUnavailable" }, firstCancelStatus);
                        else
                            await ReplyAsync(route, new { state = "Revoked" }, firstCancelStatus);
                    }
                    else
                        await ReplyAsync(route, new { state = "Revoked" });
                    break;
                case "/files/uploads/status":
                    await ReplyAsync(route, new { state = "Completed", revision = 6, usedBytes = content.Length, totalBytes = content.Length });
                    break;
                case "/files/uploads/complete":
                    await ReplyAsync(route, new { outcome = "Created" });
                    break;
                default:
                    await route.FulfillAsync(new() { Status = 404 });
                    break;
            }
        });

        await page.Locator(".dashboard-scope-bar select").SelectOptionAsync(projectId);
        var form = page.Locator("#managed-file-upload");
        var input = form.Locator("input[name=UploadFile]");
        var purposeInput = form.Locator("input[name=Purpose]");
        var start = form.GetByRole(AriaRole.Button, new() { Name = "開始上傳", Exact = true });
        var resume = form.GetByRole(AriaRole.Button, new() { Name = "繼續上傳", Exact = true });
        var cancel = form.GetByRole(AriaRole.Button, new() { Name = "取消上傳", Exact = true });
        var status = form.GetByRole(AriaRole.Status);
        await input.SetInputFilesAsync(new FilePayload { Name = fileName, MimeType = "text/plain", Buffer = content });
        await purposeInput.FillAsync(purpose);
        await start.ClickAsync();
        await Expect(cancel).ToBeVisibleAsync();
        await cancel.ClickAsync();
        try
        {
            await firstCancelSeen.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Expect(status).ToContainTextAsync("正在取消上傳");
            await Expect(form.Locator("[data-upload-pause]")).ToBeHiddenAsync();
            await Expect(start).ToBeDisabledAsync();
        }
        finally
        {
            sendFirstCancelResponse.TrySetResult();
        }

        var isCompleted = firstCancelStatus == 409;
        var isUnavailable = firstCancelStatus == 404;
        if (isUnavailable)
        {
            await Expect(status).ToHaveTextAsync("這筆上傳目前無法取消或恢復。遠端狀態未確認，可重新選檔開始另一筆上傳。");
            await Expect(cancel).ToBeHiddenAsync();
            await Expect(resume).ToBeHiddenAsync();
            await Expect(start).ToBeEnabledAsync();
            await Expect(input).ToHaveValueAsync("");
            await Expect(purposeInput).ToHaveValueAsync("");
        }
        else
        {
            await Expect(status).ToContainTextAsync(isCompleted ? "請選擇「繼續上傳」" : "尚未確認是否已取消");
            Assert.Equal(fileName, await input.EvaluateAsync<string>("element => element.files[0]?.name"));
            await Expect(purposeInput).ToHaveValueAsync(purpose);
            await Expect(start).ToBeDisabledAsync();
            if (isCompleted)
            {
                await resume.ClickAsync();
                await Expect(status).ToHaveAttributeAsync("data-upload-outcome", "Created");
            }
            else
            {
                await cancel.ClickAsync();
                await Expect(status).ToHaveTextAsync("已取消上傳。");
                await Expect(start).ToBeEnabledAsync();
                await Expect(input).ToHaveValueAsync("");
                await Expect(purposeInput).ToHaveValueAsync("");
            }
        }

        string[] expectedPaths = firstCancelStatus switch
        {
            404 => ["/files/uploads/admit", "/files/uploads/chunks/0", "/files/uploads/cancel"],
            409 => ["/files/uploads/admit", "/files/uploads/chunks/0", "/files/uploads/cancel", "/files/uploads/status", "/files/uploads/complete"],
            _ => ["/files/uploads/admit", "/files/uploads/chunks/0", "/files/uploads/cancel", "/files/uploads/cancel"]
        };
        Assert.Equal(expectedPaths, posted.Select(request => request.Path));
        foreach (var request in posted.Where(request => request.Path == "/files/uploads/cancel"))
        {
            Assert.Equal("POST", request.Method);
            Assert.Equal(ticket, request.Headers["x-upload-ticket"]);
            Assert.Equal(posted[0].Headers["requestverificationtoken"], request.Headers["requestverificationtoken"]);
            Assert.False(request.Headers.ContainsKey("x-contexthub-capability"));
            Assert.False(request.Headers.ContainsKey("x-upload-revision"));
        }
    }

    private static Task ReplyAsync(IRoute route, object payload, int status = 200) => route.FulfillAsync(new()
    {
        Status = status,
        ContentType = "application/json",
        Body = JsonSerializer.Serialize(payload)
    });

    private sealed record ObservedUploadRequest(string Path, string Method, IReadOnlyDictionary<string, string> Headers, byte[]? Body);
}
