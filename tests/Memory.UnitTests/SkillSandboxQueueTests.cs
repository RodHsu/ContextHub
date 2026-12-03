using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace Memory.UnitTests;

public sealed class SkillSandboxQueueTests
{
    [Fact]
    public async Task Queue_runner_should_accept_only_a_hash_bound_signed_receipt()
    {
        var root = Path.Combine(Path.GetTempPath(), "ContextHubTests", Guid.NewGuid().ToString("N"));
        var key = new string('k', 40);
        try
        {
            var options = Options.Create(new SkillSandboxOptions
            {
                Enabled = true,
                QueueRoot = root,
                ReceiptKey = key,
                MaximumWaitSeconds = 5,
                PollIntervalMilliseconds = 25
            });
            var bundle = Bundle();
            var hash = PortableSkillBundleValidator.ComputeContentHash(bundle);
            var runner = new FileQueueSkillSandboxSelfTestRunner(options);
            var run = runner.RunAsync(new(hash, bundle, new("scripts/check.sh", [], 1)), CancellationToken.None);

            var requestPath = await WaitForSingleFileAsync(Path.Combine(root, "requests"));
            var request = JsonSerializer.Deserialize<SkillSandboxQueueRequest>(await File.ReadAllTextAsync(requestPath), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            SkillSandboxQueueProtocol.Verify(request, key).Should().BeTrue();
            var receipt = new SkillSandboxQueueReceipt(request.JobId, hash, true, true, string.Empty, "PASS", 12, DateTimeOffset.UtcNow);
            receipt = receipt with { Signature = SkillSandboxQueueProtocol.Sign(receipt, key) };
            await SkillSandboxQueueProtocol.WriteAtomicAsync(Path.Combine(root, "results", $"{request.JobId}.json"), receipt, CancellationToken.None);

            var result = await run;
            result.Executed.Should().BeTrue();
            result.Passed.Should().BeTrue();
            result.ReceiptId.Should().Be(request.JobId);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Queue_runner_should_fail_closed_for_tampered_receipt()
    {
        var root = Path.Combine(Path.GetTempPath(), "ContextHubTests", Guid.NewGuid().ToString("N"));
        var key = new string('r', 40);
        try
        {
            var runner = new FileQueueSkillSandboxSelfTestRunner(Options.Create(new SkillSandboxOptions
            {
                Enabled = true,
                QueueRoot = root,
                ReceiptKey = key,
                MaximumWaitSeconds = 5,
                PollIntervalMilliseconds = 25
            }));
            var bundle = Bundle();
            var hash = PortableSkillBundleValidator.ComputeContentHash(bundle);
            var run = runner.RunAsync(new(hash, bundle, new("scripts/check.sh", [], 1)), CancellationToken.None);
            var requestPath = await WaitForSingleFileAsync(Path.Combine(root, "requests"));
            var jobId = Path.GetFileNameWithoutExtension(requestPath);
            var receipt = new SkillSandboxQueueReceipt(jobId, hash, true, true, string.Empty, "forged", 1, DateTimeOffset.UtcNow, Signature: new string('0', 64));
            await SkillSandboxQueueProtocol.WriteAtomicAsync(Path.Combine(root, "results", $"{jobId}.json"), receipt, CancellationToken.None);

            var result = await run;
            result.Executed.Should().BeFalse();
            result.FailureCode.Should().Be("ReceiptInvalid");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [WindowsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Queue_runner_should_verify_the_receipt_while_the_rename_handle_remains_open(bool validSignature)
    {
        const uint deleteAccess = 0x00010000;
        var root = Path.Combine(Path.GetTempPath(), "ContextHubTests", Guid.NewGuid().ToString("N"));
        var key = new string('r', 40);
        using var cancel = new CancellationTokenSource();
        Task<SkillSandboxSelfTestResult>? run = null;
        try
        {
            var runner = new FileQueueSkillSandboxSelfTestRunner(Options.Create(new SkillSandboxOptions
            {
                Enabled = true,
                QueueRoot = root,
                ReceiptKey = key,
                MaximumWaitSeconds = 5,
                PollIntervalMilliseconds = 25
            }));
            var bundle = Bundle();
            var hash = PortableSkillBundleValidator.ComputeContentHash(bundle);
            run = runner.RunAsync(new(hash, bundle, new("scripts/check.sh", [], 1)), cancel.Token);
            var requestPath = await WaitForSingleFileAsync(Path.Combine(root, "requests"));
            var jobId = Path.GetFileNameWithoutExtension(requestPath);
            var receipt = new SkillSandboxQueueReceipt(jobId, hash, true, true, string.Empty, "PASS", 12, DateTimeOffset.UtcNow);
            var signature = validSignature ? SkillSandboxQueueProtocol.Sign(receipt, key) : new string('0', 64);
            var resultPath = Path.Combine(root, "results", $"{jobId}.json");
            var stagedPath = resultPath + ".pending";
            await SkillSandboxQueueProtocol.WriteAtomicAsync(stagedPath, receipt with { Signature = signature }, cancel.Token);

            // NTFS publishes the new name before a rename operation closes its DELETE handle.
            // Keep equivalent access open across the read so the race does not depend on thread timing.
            using var renameHandle = OpenFile(stagedPath, deleteAccess, FileShare.Read | FileShare.Delete,
                0, FileMode.Open, 0, 0);
            if (renameHandle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            File.Move(stagedPath, resultPath);

            var result = await run;
            result.ReceiptId.Should().Be(jobId);
            result.Executed.Should().Be(validSignature);
            result.Passed.Should().Be(validSignature);
            result.FailureCode.Should().Be(validSignature ? string.Empty : "ReceiptInvalid");
        }
        finally
        {
            await cancel.CancelAsync();
            if (run is not null)
            {
                await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            }
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFile(string path, uint access, FileShare share, nint securityAttributes,
        FileMode creationDisposition, uint flags, nint templateFile);

    private sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Windows file sharing is required.";
        }
    }

    private static async Task<string> WaitForSingleFileAsync(string directory)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.json").FirstOrDefault() is { } path) return path;
            await Task.Delay(25);
        }
        throw new TimeoutException("Sandbox request was not materialized.");
    }

    private static PortableSkillBundle Bundle() => new([
        new("SKILL.md", Convert.ToBase64String(Encoding.UTF8.GetBytes("---\nname: Queue\ndescription: Queue test\n---\n"))),
        new("scripts/check.sh", Convert.ToBase64String(Encoding.UTF8.GetBytes("exit 0")), true)
    ]);
}
