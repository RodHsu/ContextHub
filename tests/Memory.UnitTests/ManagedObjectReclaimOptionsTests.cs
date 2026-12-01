using FluentAssertions;
using Memory.Application;
using Memory.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Memory.UnitTests;

public sealed class ManagedObjectReclaimOptionsTests
{
    [Theory]
    [InlineData(null, null, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public void Worker_registers_one_scheduler_and_rejects_overlapping_reclaim_modes(
        bool? legacy, bool? durable, bool allowed)
    {
        var services = new ServiceCollection();
        services.AddMemoryInfrastructure(CreateConfiguration(legacy, durable), "worker");
        services.Count(service => service.ServiceType == typeof(IHostedService) &&
            service.ImplementationType == typeof(ManagedObjectReclaimHostedService)).Should().Be(1);

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<ManagedTransferOptions>>();
        if (!allowed)
        {
            FluentActions.Invoking(() => options.Value).Should().Throw<OptionsValidationException>();
            return;
        }
        options.Value.LegacyPhysicalReclamationEnabled.Should().Be(legacy ?? true);
        options.Value.DurablePhysicalReclamationEnabled.Should().Be(durable ?? false);
    }

    [Fact]
    public void Non_worker_services_do_not_register_the_reclaim_scheduler()
    {
        var services = new ServiceCollection();
        services.AddMemoryInfrastructure(CreateConfiguration(false, true), "mcp-server");
        services.Should().NotContain(service => service.ImplementationType == typeof(ManagedObjectReclaimHostedService));
    }

    private static IConfiguration CreateConfiguration(bool? legacy, bool? durable)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = "Host=localhost;Database=fixture;Username=fixture",
            ["ConnectionStrings:Redis"] = "localhost:6379"
        };
        if (legacy.HasValue)
            configuration["ManagedTransfers:LegacyPhysicalReclamationEnabled"] = legacy.Value.ToString();
        if (durable.HasValue)
            configuration["ManagedTransfers:DurablePhysicalReclamationEnabled"] = durable.Value.ToString();
        return new ConfigurationBuilder().AddInMemoryCollection(configuration).Build();
    }
}
