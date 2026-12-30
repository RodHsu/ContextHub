using Memory.Application;
using Memory.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using StackExchange.Redis;

namespace Memory.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddMemoryInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        string serviceName)
    {
        services.Configure<MemoryOptions>(configuration.GetSection(MemoryOptions.SectionName));
        services.Configure<RequestArrivalObservationOptions>(configuration.GetSection(RequestArrivalObservationOptions.SectionName));
        services.AddSingleton<IRequestArrivalClock, LinuxRequestArrivalClock>();
        services.AddSingleton<RequestArrivalObservations>();
        if (string.Equals(serviceName, "mcp-server", StringComparison.Ordinal) ||
            string.Equals(serviceName, "chatgpt-gateway", StringComparison.Ordinal))
        {
            services.AddSingleton<RequestArrivalObservationStore>();
        }
        services.AddOptions<ContextHubOptions>()
            .Bind(configuration.GetSection(ContextHubOptions.SectionName))
            .PostConfigure(options =>
            {
                if (string.IsNullOrWhiteSpace(options.InstanceId))
                {
                    options.InstanceId =
                        configuration["ContextHub:InstanceId"]
                        ?? configuration["Dashboard:InstanceId"]
                        ?? ProjectContext.DefaultProjectId;
                }

                options.InstanceId = options.InstanceId.Trim();
            });
        services.Configure<EmbeddingOptions>(configuration.GetSection(EmbeddingOptions.SectionName));
        services.PostConfigure<EmbeddingOptions>(EmbeddingProfileResolver.ApplyResolvedDefaults);
        services.Configure<DatabaseLoggingOptions>(configuration.GetSection(DatabaseLoggingOptions.SectionName));
        services.PostConfigure<DatabaseLoggingOptions>(options => options.ServiceName = serviceName);
        services.Configure<TelemetryRetentionOptions>(configuration.GetSection(TelemetryRetentionOptions.SectionName));
        services.Configure<AgentConnectivityTelemetryOptions>(configuration.GetSection(AgentConnectivityTelemetryOptions.SectionName));
        services.Configure<MemoryDataRetentionOptions>(configuration.GetSection(MemoryDataRetentionOptions.SectionName));
        services.Configure<AutonomousGovernanceOptions>(configuration.GetSection(AutonomousGovernanceOptions.SectionName));
        services.Configure<ManagedObjectStorageOptions>(configuration.GetSection(ManagedObjectStorageOptions.SectionName));
        services.Configure<ManagedFileKeyAuthorityOptions>(configuration.GetSection(ManagedFileKeyAuthorityOptions.SectionName));
        services.AddOptions<ManagedTransferOptions>()
            .Bind(configuration.GetSection(ManagedTransferOptions.SectionName))
            .Validate(options => options.MaxActiveUploadBytesPerOwnerProject >= 0, "The active upload quota cannot be negative.")
            .ValidateOnStart();
        services.AddOptions<ManagedFileScanPolicyOptions>()
            .Bind(configuration.GetSection(ManagedFileScanPolicyOptions.SectionName))
            .Validate(options => options.IsValid(), "An enabled file scan policy requires both version identifiers and a batch size of 1–256.")
            .ValidateOnStart();
        services.Configure<SecretManagementOptions>(configuration.GetSection(SecretManagementOptions.SectionName));
        services.Configure<StepUpAuthenticationOptions>(configuration.GetSection(StepUpAuthenticationOptions.SectionName));
        services.Configure<SecretKeyAuthorityOptions>(configuration.GetSection(SecretKeyAuthorityOptions.SectionName));
        services.Configure<SkillRuntimeOptions>(configuration.GetSection(SkillRuntimeOptions.SectionName));
        services.Configure<SkillSandboxOptions>(configuration.GetSection(SkillSandboxOptions.SectionName));
        services.AddOptions<DockerRuntimeOptions>()
            .Configure(options =>
            {
                options.ComposeProject = configuration["Dashboard:ComposeProject"]?.Trim() is { Length: > 0 } composeProject
                    ? composeProject
                    : "contexthub";
                options.DockerEndpoint = configuration["Dashboard:DockerEndpoint"]?.Trim() is { Length: > 0 } dockerEndpoint
                    ? dockerEndpoint
                    : "unix:///var/run/docker.sock";
            });

        var postgresConnectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");
        var redisConnectionString = configuration.GetConnectionString("Redis")
            ?? throw new InvalidOperationException("ConnectionStrings:Redis is required.");

        services.AddSingleton<NpgsqlDataSource>(_ =>
        {
            var builder = new NpgsqlDataSourceBuilder(postgresConnectionString);
            builder.UseVector();
            return builder.Build();
        });

        services.AddDbContextFactory<MemoryDbContext>((sp, options) =>
        {
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.UseVector());
        });

        services.AddDbContext<MemoryDbContext>((sp, options) =>
        {
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.UseVector());
        });

        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<MemoryDbContext>());
        services.AddScoped<IManagedFileUsageStore>(sp => sp.GetRequiredService<MemoryDbContext>());
        services.AddScoped<IManagedFileAssessmentMonitorStore, NpgsqlManagedFileAssessmentMonitorStore>();
        services.AddScoped<MemoryEditStore>();
        services.AddScoped<IMemoryEditStore>(sp => sp.GetRequiredService<MemoryEditStore>());
        services.AddScoped<IMemoryEditProposalWorkflow, MemoryEditProposalWorkflow>();
        services.AddScoped<IWorkItemEditStore, WorkItemEditStore>();
        services.AddScoped<IWorkItemProposalStore, WorkItemProposalStore>();
        services.AddScoped<IHybridSearchStore, NpgsqlSearchStore>();
        services.AddScoped<IVectorStore, NpgsqlSearchStore>();
        services.AddScoped<IStorageExplorerStore, NpgsqlStorageExplorerStore>();
        services.AddScoped<IRetrievalTelemetryService, DatabaseRetrievalTelemetryService>();
        services.AddScoped<IMcpToolCallTelemetryService, DatabaseMcpToolCallTelemetryService>();
        services.AddScoped<IAgentConnectivityService, AgentConnectivityService>();
        services.AddSingleton<IEmbeddingUsageTelemetry, DatabaseEmbeddingUsageTelemetry>();
        services.AddSingleton<IManagedObjectStore, FileSystemManagedObjectStore>();
        services.AddSingleton<IManagedFileKeyAuthority, AesGcmManagedFileKeyAuthority>();
        services.AddSingleton<ISecretEnvelopeKeyAuthority, SecureFileSecretEnvelopeKeyAuthority>();
        services.AddSingleton<IPasswordHasher<object>, PasswordHasher<object>>();
        services.AddSingleton<IPasswordCredentialVerifier, IdentityPasswordCredentialVerifier>();
        services.AddSingleton<ISshBoundSigner, RsaSshBoundSigner>();
        if (string.Equals(serviceName, "worker", StringComparison.OrdinalIgnoreCase))
        {
            services.AddOptions<ManagedTransferOptions>()
                .Validate(options => !options.LegacyPhysicalReclamationEnabled || !options.DurablePhysicalReclamationEnabled,
                    "Legacy and durable managed object reclamation cannot run together.")
                .ValidateOnStart();
            services.AddHostedService<ManagedObjectReclaimHostedService>();
            services.AddHostedService<ManagedObjectReconciliationHostedService>();
            services.AddManagedCiphertextAudit();
            services.AddSingleton<IManagedCiphertextAuditStateStore, ManagedCiphertextAuditStateStore>();
            services.AddHostedService<ManagedCiphertextAuditHostedService>();
            services.AddHostedService<ManagedFileReconciliationHostedService>();
            services.AddHostedService<ManagedFileScanPolicyHostedService>();
            services.AddHostedService<CanonicalTagReconciliationHostedService>();
            services.AddHostedService<SecretReconciliationHostedService>();
        }
        services.AddSingleton<ISkillMaterializationStore, FileSystemSkillMaterializationStore>();
        services.AddSingleton<ISkillSandboxSelfTestRunner, FileQueueSkillSandboxSelfTestRunner>();
        services.AddScoped<ITokenCountingService, TokenCountingService>();
        services.AddScoped<IRetrievalTelemetryRetentionService, RetrievalTelemetryRetentionService>();
        services.AddScoped<IMemoryDataRetentionService, MemoryDataRetentionService>();
        services.AddScoped<IAutonomousRetentionService, AutonomousRetentionService>();
        services.AddScoped<IGovernanceRunReceiptService, GovernanceRunReceiptService>();
        services.AddScoped<NaturalOriginEvidenceStore>();
        services.AddScoped<INaturalOriginEvidenceStore>(sp => sp.GetRequiredService<NaturalOriginEvidenceStore>());
        services.AddScoped<IScheduledGovernanceAuthorityEpochLedger, ScheduledGovernanceAuthorityEpochLedger>();
        services.AddScoped<IScheduledGovernanceReliabilityEvidenceProvider, ScheduledGovernanceReliabilityEvidenceProvider>();
        services.AddScoped<IScheduledGovernanceServerSafetyEvidenceProvider, ScheduledGovernanceServerSafetyEvidenceProvider>();
        services.AddSingleton<IScheduledGovernanceNaturalOriginAuthorityProvider,
            ConfigurationScheduledGovernanceNaturalOriginAuthorityProvider>();
        services.AddSingleton<IInternalMaturedDeleteExecutor, InternalMaturedDeleteExecutor>();
        services.AddScoped<IVacuumFullReclaimService, VacuumFullReclaimService>();
        services.AddScoped<IDomainOwnerRepairService, DomainOwnerRepairService>();
        services.AddScoped<IMaintenanceRunQueryService, MaintenanceRunQueryService>();
        services.AddSingleton<ISecretProtector, AesSecretProtector>();
        services.AddScoped<IPersonalAiProvider, PersonalAiProvider>();
        services.AddScoped<IPersonalAiKnowledge, PersonalAiKnowledge>();
        services.AddScoped<PersonalAiService>();

        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisConnectionString));
        services.AddSingleton<RedisCacheTelemetry>();
        services.AddSingleton<IRedisCacheTelemetry>(sp => sp.GetRequiredService<RedisCacheTelemetry>());
        services.AddSingleton<IRedisCachePolicy, RedisCachePolicy>();
        services.AddSingleton<IRedisObjectCache, RedisObjectCache>();
        services.AddSingleton<ICacheVersionStore, RedisCacheVersionStore>();
        services.AddSingleton<DurableCacheRevisionStore>();
        services.AddSingleton<RedisMaintenanceModeStore>();
        services.AddSingleton<IMaintenanceModeStore>(sp => sp.GetRequiredService<RedisMaintenanceModeStore>());
        services.AddSingleton<IMaintenanceCoordinator>(sp => sp.GetRequiredService<RedisMaintenanceModeStore>());
        services.AddSingleton<RedisDashboardSnapshotStore>();
        services.AddSingleton<IDashboardGraphRefreshCoordinator, NpgsqlDashboardGraphRefreshCoordinator>();
        services.AddSingleton<IDashboardSnapshotStore, CoordinatedDashboardSnapshotStore>();
        services.AddSingleton<DockerRuntimeMetricsService>();
        services.AddSingleton(TimeProvider.System);

        services.AddSingleton<DatabaseLogQueue>();
        services.AddSingleton<ILoggerProvider, DatabaseLoggerProvider>();
        services.AddHostedService<DatabaseMigrationHostedService>();
        if (serviceName is "mcp-server" or "chatgpt-gateway" or "worker")
            services.AddHostedService<EffectiveRightsReconciliationHostedService>();
        if (string.Equals(serviceName, "mcp-server", StringComparison.Ordinal) ||
            string.Equals(serviceName, "chatgpt-gateway", StringComparison.Ordinal))
            services.AddHostedService<RequestArrivalObservationFlushService>();
        services.AddCacheMetrics();
        services.AddHostedService<SecurityBootstrapHostedService>();
        services.AddHostedService<DatabaseLogWriterService>();
        if (string.Equals(serviceName, "worker", StringComparison.OrdinalIgnoreCase))
            services.AddHostedService<PlatformProjectionHostedService>();
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
            return EmbeddingProfileResolver.Resolve(options);
        });
        services.AddSingleton<RequestTrafficMetricsCollector>();
        services.AddSingleton<IRequestTrafficSnapshotAccessor>(sp => sp.GetRequiredService<RequestTrafficMetricsCollector>());
        services.AddTransient<RequestTrafficDelegatingHandler>();
        services.AddSingleton<IResolvedEmbeddingProfileAccessor, ResolvedEmbeddingProfileAccessor>();
        services.AddSingleton<IRuntimeConfigurationAccessor, RuntimeConfigurationAccessor>();
        services.AddScoped<IServiceHealthAccessor, ServiceHealthAccessor>();
        services.AddHttpClient(HttpEmbeddingProviderClient.Name, (sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                client.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
            }

            client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        })
        .AddHttpMessageHandler<RequestTrafficDelegatingHandler>();
        services.AddSingleton<IEmbeddingProvider>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
            if (options.Provider.Equals("Http", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpEmbeddingProvider(
                    sp.GetRequiredService<IHttpClientFactory>(),
                    sp.GetRequiredService<IOptions<EmbeddingOptions>>(),
                    sp.GetRequiredService<IEmbeddingUsageTelemetry>(),
                    sp.GetRequiredService<ILogger<HttpEmbeddingProvider>>());
            }

            if (options.Provider.Equals("Onnx", StringComparison.OrdinalIgnoreCase))
            {
                return new LocalOnnxEmbeddingProvider(sp.GetRequiredService<IOptions<EmbeddingOptions>>());
            }

            return new DeterministicEmbeddingProvider(sp.GetRequiredService<IOptions<EmbeddingOptions>>());
        });

        services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: ["live"])
            .AddCheck<PostgresHealthCheck>("postgres", tags: ["ready"])
            .AddCheck<RedisHealthCheck>("redis", tags: ["ready"])
            .AddCheck<EmbeddingProviderHealthCheck>("embeddings", tags: ["ready"]);

        return services;
    }
}
