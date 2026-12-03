using System.Threading.Channels;
using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.UnitTests;

public sealed class ManagedFileAndCanonicalTagReconciliationHostedServiceTests
{
    private const string PrivateDetail = "synthetic internal storage location";

    [Fact]
    public async Task Tag_ticks_run_while_files_are_blocked_and_both_schedules_recover_in_fresh_scopes()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var fileClock = new ManualTimeProvider();
        var tagClock = new ManualTimeProvider();
        var fileLog = new CaptureLogger<ManagedFileReconciliationHostedService>();
        var tagLog = new CaptureLogger<CanonicalTagReconciliationHostedService>();
        var calls = Channel.CreateUnbounded<Invocation>();
        var disposed = Channel.CreateUnbounded<int>();
        var blockedFile = new TaskCompletionSource<ManagedFileProjectionReconciliationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stoppingFile = new TaskCompletionSource<ManagedFileProjectionReconciliationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileAttempts = 0;
        var tagAttempts = 0;
        var scopeCount = 0;

        var services = new ServiceCollection();
        services.AddScoped(_ => new ScopeMarker(Interlocked.Increment(ref scopeCount), disposed.Writer));
        services.AddScoped<IManagedFileProjectionReconciler>(provider => new ProjectionProbe(
            provider.GetRequiredService<ScopeMarker>(), calls.Writer, cancellationToken =>
            {
                return Interlocked.Increment(ref fileAttempts) switch
                {
                    1 => blockedFile.Task.WaitAsync(cancellationToken),
                    2 => Task.FromResult(new ManagedFileProjectionReconciliationResult(2, 1, 1)),
                    3 => Task.FromResult(new ManagedFileProjectionReconciliationResult(4, 0, 0)),
                    _ => stoppingFile.Task.WaitAsync(cancellationToken)
                };
            }));
        services.AddScoped<IManagedFileDeletionReconciler>(provider => new DeletionProbe(
            provider.GetRequiredService<ScopeMarker>(), calls.Writer));
        services.AddScoped<ICanonicalTagBackgroundReconciler>(provider => new TagProbe(
            provider.GetRequiredService<ScopeMarker>(), calls.Writer, () =>
                Interlocked.Increment(ref tagAttempts) == 2
                    ? Task.FromException<int>(new InvalidOperationException(PrivateDetail))
                    : Task.FromResult(3)));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
        var options = Options.Create(new ManagedTransferOptions { ReconciliationIntervalMinutes = 7 });
        using var files = new ManagedFileReconciliationHostedService(scopeFactory, options, fileLog, fileClock);
        using var tags = new CanonicalTagReconciliationHostedService(scopeFactory, options, tagLog, tagClock);

        await files.StartAsync(deadline.Token);
        await tags.StartAsync(deadline.Token);
        ManualTimer fileTimer;
        ManualTimer tagTimer;
        try
        {
            fileTimer = await fileClock.Created.Task.WaitAsync(deadline.Token);
            tagTimer = await tagClock.Created.Task.WaitAsync(deadline.Token);
            fileTimer.DueTime.Should().Be(TimeSpan.FromMinutes(7));
            tagTimer.DueTime.Should().Be(fileTimer.DueTime);
            fileTimer.Period.Should().Be(fileTimer.DueTime);
            tagTimer.Period.Should().Be(tagTimer.DueTime);
            calls.Reader.TryRead(out _).Should().BeFalse();

            fileTimer.Tick();
            var firstFile = await ReadCallAsync("projection");
            tagTimer.Tick();
            var firstTag = await ReadCallAsync("tag");
            firstTag.ScopeId.Should().NotBe(firstFile.ScopeId);
            (await tagLog.Entries.Reader.ReadAsync(deadline.Token)).Level.Should().Be(LogLevel.Information);
            (await disposed.Reader.ReadAsync(deadline.Token)).Should().Be(firstTag.ScopeId);
            fileLog.Entries.Reader.TryRead(out _).Should().BeFalse();
            blockedFile.Task.IsCompleted.Should().BeFalse();

            blockedFile.SetException(new IOException(PrivateDetail));
            AssertSanitizedFailure(await fileLog.Entries.Reader.ReadAsync(deadline.Token));
            (await disposed.Reader.ReadAsync(deadline.Token)).Should().Be(firstFile.ScopeId);
            calls.Reader.TryRead(out _).Should().BeFalse("a failed projection must skip legacy cleanup for that tick");

            fileTimer.Tick();
            var secondFile = await ReadCallAsync("projection");
            secondFile.ScopeId.Should().NotBe(firstFile.ScopeId);
            var incomplete = await fileLog.Entries.Reader.ReadAsync(deadline.Token);
            incomplete.Level.Should().Be(LogLevel.Warning);
            incomplete.Message.Should().Contain("repaired 2").And.Contain("deferred 1").And.Contain("failed 1");
            incomplete.Exception.Should().BeNull();
            (await disposed.Reader.ReadAsync(deadline.Token)).Should().Be(secondFile.ScopeId);
            calls.Reader.TryRead(out _).Should().BeFalse("deferred and failed rows must skip legacy cleanup");

            fileTimer.Tick();
            var thirdFile = await ReadCallAsync("projection");
            thirdFile.ScopeId.Should().NotBe(secondFile.ScopeId);
            (await ReadCallAsync("cleanup")).ScopeId.Should().Be(thirdFile.ScopeId);
            (await fileLog.Entries.Reader.ReadAsync(deadline.Token)).Level.Should().Be(LogLevel.Information);
            (await disposed.Reader.ReadAsync(deadline.Token)).Should().Be(thirdFile.ScopeId);

            tagTimer.Tick();
            var secondTag = await ReadCallAsync("tag");
            secondTag.ScopeId.Should().NotBe(firstTag.ScopeId);
            AssertSanitizedFailure(await tagLog.Entries.Reader.ReadAsync(deadline.Token));
            (await disposed.Reader.ReadAsync(deadline.Token)).Should().Be(secondTag.ScopeId);

            tagTimer.Tick();
            var thirdTag = await ReadCallAsync("tag");
            thirdTag.ScopeId.Should().NotBe(secondTag.ScopeId);
            (await tagLog.Entries.Reader.ReadAsync(deadline.Token)).Level.Should().Be(LogLevel.Information);
            (await disposed.Reader.ReadAsync(deadline.Token)).Should().Be(thirdTag.ScopeId);

            fileTimer.Tick();
            var finalFile = await ReadCallAsync("projection");
            await files.StopAsync(deadline.Token);
            (await disposed.Reader.ReadAsync(deadline.Token)).Should().Be(finalFile.ScopeId);
            calls.Reader.TryRead(out _).Should().BeFalse("cancellation must prevent legacy cleanup");
            fileLog.Entries.Reader.TryRead(out _).Should().BeFalse("shutdown cancellation is not a job failure");
        }
        finally
        {
            await Task.WhenAll(files.StopAsync(CancellationToken.None), tags.StopAsync(CancellationToken.None))
                .WaitAsync(TimeSpan.FromSeconds(5));
        }

        files.ExecuteTask!.IsCompleted.Should().BeTrue();
        tags.ExecuteTask!.IsCompleted.Should().BeTrue();
        fileTimer.IsDisposed.Should().BeTrue();
        tagTimer.IsDisposed.Should().BeTrue();

        async Task<Invocation> ReadCallAsync(string phase)
        {
            var invocation = await calls.Reader.ReadAsync(deadline.Token);
            invocation.Phase.Should().Be(phase);
            return invocation;
        }
    }

    private static void AssertSanitizedFailure(LogEntry log)
    {
        log.Level.Should().Be(LogLevel.Error);
        log.Exception.Should().BeNull();
        log.Message.Should().NotContain(PrivateDetail);
    }

    private sealed record Invocation(string Phase, int ScopeId);

    private sealed class ScopeMarker(int id, ChannelWriter<int> disposed) : IAsyncDisposable
    {
        public int Id { get; } = id;

        public ValueTask DisposeAsync()
        {
            disposed.TryWrite(Id);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ProjectionProbe(ScopeMarker scope, ChannelWriter<Invocation> calls, Func<CancellationToken, Task<ManagedFileProjectionReconciliationResult>> run)
        : IManagedFileProjectionReconciler
    {
        public Task<ManagedFileProjectionReconciliationResult> RunAsync(CancellationToken cancellationToken)
        {
            calls.TryWrite(new Invocation("projection", scope.Id));
            return run(cancellationToken);
        }
    }

    private sealed class DeletionProbe(ScopeMarker scope, ChannelWriter<Invocation> calls) : IManagedFileDeletionReconciler
    {
        public Task<int> RunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            calls.TryWrite(new Invocation("cleanup", scope.Id));
            return Task.FromResult(2);
        }
    }

    private sealed class TagProbe(ScopeMarker scope, ChannelWriter<Invocation> calls, Func<Task<int>> run) : ICanonicalTagBackgroundReconciler
    {
        public Task<int> RunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            calls.TryWrite(new Invocation("tag", scope.Id));
            return run();
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public Channel<LogEntry> Entries { get; } = Channel.CreateUnbounded<LogEntry>();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Writer.TryWrite(new LogEntry(logLevel, formatter(state, exception), exception));
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        public TaskCompletionSource<ManualTimer> Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, dueTime, period);
            Created.SetResult(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) : ITimer
    {
        private int _disposed;

        public TimeSpan DueTime { get; } = dueTime;
        public TimeSpan Period { get; } = period;
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Tick() => callback(state);
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
