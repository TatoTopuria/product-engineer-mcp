using Microsoft.Extensions.DependencyInjection;
using ProductEngineer.Mcp.Analyzers;
using ProductEngineer.Mcp.Caching;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Compression;
using ProductEngineer.Mcp.Configuration;
using ProductEngineer.Mcp.Prompts;
using ProductEngineer.Mcp.Resources;
using ProductEngineer.Mcp.Services;
using ProductEngineer.Mcp.Tools;

namespace ProductEngineer.Mcp.DependencyInjection;

/// <summary>
/// Shared dependency injection registration for both <c>stdio</c> and Streamable <c>http</c> hosts.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddProductEngineerServices(
        this IServiceCollection services,
        CoordinatorOptions coordinatorOptions,
        TransportOptions transportOptions)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(coordinatorOptions);
        ArgumentNullException.ThrowIfNull(transportOptions);

        services.AddSingleton(coordinatorOptions);
        services.AddSingleton(transportOptions);
        services.AddSingleton<WorkspaceResolver>();
        services.AddSingleton<GatewayRoutingConfigurator>();
        services.AddSingleton<ICliProcessRunner, CliProcessRunner>();
        services.AddSingleton<RtkCommandWrapper>();
        services.AddSingleton<GitFingerprintService>();
        services.AddSingleton<AuditStateStore>();
        services.AddSingleton<IDownstreamMcpManager, DownstreamMcpManager>();
        services.AddSingleton<DeterministicAuditService>();
        services.AddSingleton<PayloadCompressor>();
        services.AddSingleton<BmadPrompts>();
        services.AddSingleton<AuditArtifactResources>();
        services.AddSingleton<ProductEngineerTools>();
        services.AddHostedService<DownstreamPrewarmService>();

        return services;
    }
}
