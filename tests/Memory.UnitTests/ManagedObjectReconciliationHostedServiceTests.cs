using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Memory.UnitTests;

public sealed class ManagedObjectReconciliationHostedServiceTests
{
    [Fact]
    public async Task Reconciliation_reports_failure_and_recovery_without_provider_details()
    {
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
