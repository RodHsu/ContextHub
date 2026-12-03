using System.Threading.Channels;
using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.UnitTests;

public sealed class SecretReconciliationHostedServiceTests
{
    [Fact]
    public async Task Scheduled_ticks_use_fresh_scopes_and_report_exhausted_lease_repairs_after_a_failure()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var clock = new ManualTimeProvider();
        var log = new CaptureLogger();
        var disposedScopes = Channel.CreateUnbounded<int>();
        var createdScopes = 0;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(Options.Create(new SecretManagementOptions()));
        services.AddSingleton<ILogger<SecretReconciliationHostedService>>(log);
        services.AddScoped<ISecretReconciliationService>(_ => new ReconciliationProbe(
            Interlocked.Increment(ref createdScopes), disposedScopes.Writer));
        services.AddHostedService<SecretReconciliationHostedService>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var worker = (SecretReconciliationHostedService)provider.GetRequiredService<IHostedService>();
        await worker.StartAsync(deadline.Token);
        ManualTimer timer;
        try
        {
            timer = await clock.Created.Task.WaitAsync(deadline.Token);
            timer.DueTime.Should().Be(TimeSpan.FromMinutes(15));
            timer.Period.Should().Be(timer.DueTime);
            Volatile.Read(ref createdScopes).Should().Be(0);

            timer.Tick();
            var failure = await log.Entries.Reader.ReadAsync(deadline.Token);
            failure.Level.Should().Be(LogLevel.Error);
            failure.Exception.Should().BeNull();
            failure.Message.Should().Be("Secret reconciliation failed closed.");
            failure.Fields.Should().ContainSingle().Which.Key.Should().Be("{OriginalFormat}");
            (await disposedScopes.Reader.ReadAsync(deadline.Token)).Should().Be(1);

            timer.Tick();
            var restored = await log.Entries.Reader.ReadAsync(deadline.Token);
            restored.Level.Should().Be(LogLevel.Information);
            restored.Exception.Should().BeNull();
            restored.Fields["ExpiredLeaseCount"].Should().Be(0);
            restored.Fields["ClearedExhaustedLeaseCount"].Should().Be(3);
            restored.Fields["DeferredRowCount"].Should().Be(1);
            (await disposedScopes.Reader.ReadAsync(deadline.Token)).Should().Be(2);
            Volatile.Read(ref createdScopes).Should().Be(2);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }

        worker.ExecuteTask!.IsCompleted.Should().BeTrue();
        timer.IsDisposed.Should().BeTrue();
        log.Entries.Reader.TryRead(out _).Should().BeFalse();
    }

    private sealed class ReconciliationProbe(int scope, ChannelWriter<int> disposedScopes) : ISecretReconciliationService, IAsyncDisposable
    {
        public Task<SecretReconciliationResult> RunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return scope == 1
                ? Task.FromException<SecretReconciliationResult>(new InvalidOperationException("Synthetic reconciliation failure."))
                : Task.FromResult(new SecretReconciliationResult(0, 0, 0, 0)
                {
                    ClearedExhaustedLeases = 3,
                    DeferredRows = 1
                });
        }

        public ValueTask DisposeAsync()
        {
            disposedScopes.TryWrite(scope);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CaptureLogger : ILogger<SecretReconciliationHostedService>
    {
        public Channel<LogEntry> Entries { get; } = Channel.CreateUnbounded<LogEntry>();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = (IReadOnlyList<KeyValuePair<string, object?>>)(object)state!;
            Entries.Writer.TryWrite(new LogEntry(logLevel, exception, formatter(state, exception),
                fields.ToDictionary(field => field.Key, field => field.Value)));
        }
    }

    private sealed record LogEntry(LogLevel Level, Exception? Exception, string Message, Dictionary<string, object?> Fields);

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
