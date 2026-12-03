using System.Diagnostics.Metrics;
using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Memory.UnitTests;

public sealed class ManagedObjectReconciliationHostedServiceTests
{
    [Fact]
    public async Task Reconciliation_reports_failure_and_recovery_without_provider_details()
    {
        using var measurements = new StorageMeasurements();
        var queue = new DatabaseLogQueue();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(new DatabaseLoggerProvider(queue, Options.Create(new DatabaseLoggingOptions
        {
            MinimumLevel = LogLevel.Information
        }))));
        var attempt = 0;
        services.AddScoped<IManagedObjectReconciliationService>(_ => new ReconciliationProbe(++attempt));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var worker = new ManagedObjectReconciliationHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new ManagedTransferOptions()),
            provider.GetRequiredService<ILogger<ManagedObjectReconciliationHostedService>>());

        await worker.ReconcileOnceAsync(CancellationToken.None);
        queue.TryRead(out var failure).Should().BeTrue();
        failure.Level.Should().Be("Error");
        failure.Message.Should().Be("Managed object reconciliation failed closed. Outcome: Failed.");
        failure.Exception.Should().BeEmpty();
        queue.TryRead(out _).Should().BeFalse();

        await worker.ReconcileOnceAsync(CancellationToken.None);
        queue.TryRead(out var success).Should().BeTrue();
        success.Level.Should().Be("Information");
        success.Message.Should().Be("Managed object reconciliation checked 4; orphaned 1; missing 2. Outcome: Succeeded.");
        success.Exception.Should().BeEmpty();
        success.CreatedAt.Should().BeOnOrAfter(failure.CreatedAt);

        var stop = () => worker.ReconcileOnceAsync(new CancellationToken(canceled: true));
        await stop.Should().ThrowAsync<OperationCanceledException>();
        attempt.Should().Be(3);
        queue.TryRead(out _).Should().BeFalse();

        measurements.Attempts.Should().Equal(
            new MetricSample("attempts", 1, "check=presence,outcome=failed"),
            new MetricSample("attempts", 1, "check=presence,outcome=succeeded"));
        measurements.AssertDurationsMatchAttempts();
        measurements.Completed.Should().Equal(
            new MetricSample("completed.objects", 4, "check=presence,kind=checked"),
            new MetricSample("completed.objects", 1, "check=presence,kind=orphaned"),
            new MetricSample("completed.objects", 2, "check=presence,kind=missing"));
    }

    [Fact]
    public async Task Presence_reconciliation_keeps_outcome_logs_and_continues_after_metrics_listener_errors()
    {
        var attemptedMeasurements = 0;
        using var measurements = new StorageMeasurements(() =>
        {
            if (++attemptedMeasurements <= 2) throw new IOException("synthetic-private-listener-exception");
        });
        var queue = new DatabaseLogQueue();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(new DatabaseLoggerProvider(queue, Options.Create(new DatabaseLoggingOptions
        {
            MinimumLevel = LogLevel.Information
        }))));
        var attempt = 0;
        services.AddScoped<IManagedObjectReconciliationService>(_ => new ReconciliationProbe(++attempt));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var worker = new ManagedObjectReconciliationHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new ManagedTransferOptions()),
            provider.GetRequiredService<ILogger<ManagedObjectReconciliationHostedService>>());

        await worker.ReconcileOnceAsync(CancellationToken.None);
        queue.TryRead(out var failure).Should().BeTrue();
        failure.Level.Should().Be("Error");
        failure.Message.Should().Be("Managed object reconciliation failed closed. Outcome: Failed.");
        failure.Exception.Should().BeEmpty();

        for (var index = 0; index < 2; index++)
        {
            await worker.ReconcileOnceAsync(CancellationToken.None);
            queue.TryRead(out var success).Should().BeTrue();
            success.Level.Should().Be("Information");
            success.Message.Should().Be("Managed object reconciliation checked 4; orphaned 1; missing 2. Outcome: Succeeded.");
            success.Exception.Should().BeEmpty();
        }

        attempt.Should().Be(3);
        queue.TryRead(out _).Should().BeFalse();
        measurements.Attempts.Should().Equal(
            new MetricSample("attempts", 1, "check=presence,outcome=failed"),
            new MetricSample("attempts", 1, "check=presence,outcome=succeeded"),
            new MetricSample("attempts", 1, "check=presence,outcome=succeeded"));
        measurements.Completed.Should().Equal(
            new MetricSample("completed.objects", 4, "check=presence,kind=checked"),
            new MetricSample("completed.objects", 1, "check=presence,kind=orphaned"),
            new MetricSample("completed.objects", 2, "check=presence,kind=missing"));
    }

    [Fact]
    public async Task Ciphertext_audit_emits_completion_totals_only_for_a_finished_pass()
    {
        using var measurements = new StorageMeasurements();
        var totals = new ManagedCiphertextAuditTotals(10, 2, 3, 4, 5, 1024);
        var ticks = new Queue<ManagedCiphertextAuditTickResult?>(
        [
            null,
            new(ManagedCiphertextAuditTickStatus.Idle),
            new(ManagedCiphertextAuditTickStatus.Progressed, totals),
            new(ManagedCiphertextAuditTickStatus.TimeBudgetReached, totals),
            new(ManagedCiphertextAuditTickStatus.StorageUnavailable, totals),
            new(ManagedCiphertextAuditTickStatus.LeaseLost),
            new(ManagedCiphertextAuditTickStatus.PassFinished, totals)
        ]);
        var services = new ServiceCollection();
        services.AddScoped<IManagedCiphertextAuditService>(_ => new CiphertextProbe(ticks));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var worker = new ManagedCiphertextAuditHostedService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ManagedTransferOptions()), Options.Create(new ManagedObjectStorageOptions()),
            NullLogger<ManagedCiphertextAuditHostedService>.Instance);

        while (ticks.Count > 1)
            await worker.AuditOnceAsync(CancellationToken.None);

        measurements.Completed.Should().BeEmpty();
        await worker.AuditOnceAsync(CancellationToken.None);
        var stop = () => worker.AuditOnceAsync(new CancellationToken(canceled: true));
        await stop.Should().ThrowAsync<OperationCanceledException>();

        measurements.Attempts.Should().Equal(
            new MetricSample("attempts", 1, "check=ciphertext,outcome=failed"),
            new MetricSample("attempts", 1, "check=ciphertext,outcome=progressed"),
            new MetricSample("attempts", 1, "check=ciphertext,outcome=time_budget_reached"),
            new MetricSample("attempts", 1, "check=ciphertext,outcome=storage_unavailable"),
            new MetricSample("attempts", 1, "check=ciphertext,outcome=lease_lost"),
            new MetricSample("attempts", 1, "check=ciphertext,outcome=pass_finished"));
        measurements.AssertDurationsMatchAttempts();
        measurements.Completed.Should().Equal(
            new MetricSample("completed.chunks", 10, "check=ciphertext,kind=verified"),
            new MetricSample("completed.chunks", 2, "check=ciphertext,kind=missing"),
            new MetricSample("completed.chunks", 3, "check=ciphertext,kind=integrity_failure"),
            new MetricSample("completed.objects", 4, "check=ciphertext,kind=invalid_manifest"),
            new MetricSample("completed.objects", 5, "check=ciphertext,kind=deferred"),
            new MetricSample("completed.bytes", 1024, "check=ciphertext"));
    }

    [Fact]
    public async Task Ciphertext_audit_continues_after_a_metrics_listener_throws()
    {
        var attemptedMeasurements = 0;
        using var measurements = new StorageMeasurements(() =>
        {
            if (++attemptedMeasurements == 1) throw new IOException("synthetic-private-listener-exception");
        });
        var queue = new DatabaseLogQueue();
        var ticks = new Queue<ManagedCiphertextAuditTickResult?>(
        [
            new(ManagedCiphertextAuditTickStatus.Progressed),
            new(ManagedCiphertextAuditTickStatus.PassFinished, new ManagedCiphertextAuditTotals(VerifiedChunks: 7))
        ]);
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(new DatabaseLoggerProvider(queue, Options.Create(new DatabaseLoggingOptions
        {
            MinimumLevel = LogLevel.Warning
        }))));
        services.AddScoped<IManagedCiphertextAuditService>(_ => new CiphertextProbe(ticks));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var worker = new ManagedCiphertextAuditHostedService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ManagedTransferOptions()), Options.Create(new ManagedObjectStorageOptions()),
            provider.GetRequiredService<ILogger<ManagedCiphertextAuditHostedService>>());

        await worker.AuditOnceAsync(CancellationToken.None);
        queue.TryRead(out var warning).Should().BeTrue();
        warning.Message.Should().Be("Managed ciphertext audit could not record progress.");
        warning.Exception.Should().BeEmpty();

        await worker.AuditOnceAsync(CancellationToken.None);
        ticks.Should().BeEmpty();
        queue.TryRead(out _).Should().BeFalse();
        measurements.Attempts.Should().Equal(
            new MetricSample("attempts", 1, "check=ciphertext,outcome=progressed"),
            new MetricSample("attempts", 1, "check=ciphertext,outcome=pass_finished"));
        measurements.Completed.Should().ContainSingle(sample =>
            sample == new MetricSample("completed.chunks", 7, "check=ciphertext,kind=verified"));
    }

    private sealed class CiphertextProbe(Queue<ManagedCiphertextAuditTickResult?> ticks) : IManagedCiphertextAuditService
    {
        public Task<ManagedCiphertextAuditTickResult> RunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ticks.Dequeue() is { } result
                ? Task.FromResult(result)
                : Task.FromException<ManagedCiphertextAuditTickResult>(new IOException("synthetic-private-provider-location"));
        }
    }

    private sealed record MetricSample(string Name, double Value, string Tags);

    private sealed class StorageMeasurements : IDisposable
    {
        private const string Prefix = "contexthub.storage.reconciliation.";
        private readonly List<MetricSample> _samples = [];
        private readonly MeterListener _listener = new();
        private readonly Action? _afterMeasurement;

        public StorageMeasurements(Action? afterMeasurement = null)
        {
            _afterMeasurement = afterMeasurement;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == ManagedStorageReconciliationMetrics.MeterName)
                    listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.Start();
        }

        public IEnumerable<MetricSample> Attempts => _samples.Where(sample => sample.Name == "attempts");
        public IEnumerable<MetricSample> Completed => _samples.Where(sample => sample.Name.StartsWith("completed.", StringComparison.Ordinal));

        public void AssertDurationsMatchAttempts()
        {
            var durations = _samples.Where(sample => sample.Name == "attempt.duration").ToArray();
            durations.Select(sample => sample.Tags).Should().Equal(Attempts.Select(sample => sample.Tags));
            durations.Should().OnlyContain(sample => sample.Value >= 0 && double.IsFinite(sample.Value));
            _samples.Should().HaveCount(Attempts.Count() + durations.Length + Completed.Count());
        }

        public void Dispose() => _listener.Dispose();

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var dimensions = string.Join(',', tags.ToArray().Select(tag => $"{tag.Key}={tag.Value}"));
            _samples.Add(new MetricSample(instrument.Name[Prefix.Length..], value, dimensions));
            _afterMeasurement?.Invoke();
        }
    }

    private sealed class ReconciliationProbe(int attempt) : IManagedObjectReconciliationService
    {
        public Task<ManagedObjectReconciliationResult> RunAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return attempt == 1
                ? Task.FromException<ManagedObjectReconciliationResult>(new IOException("synthetic-private-provider-location"))
                : Task.FromResult(new ManagedObjectReconciliationResult(1, 2, 4));
        }
    }
}
