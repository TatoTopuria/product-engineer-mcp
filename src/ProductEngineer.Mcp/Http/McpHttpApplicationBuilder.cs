using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ProductEngineer.Mcp.Configuration;
using ProductEngineer.Mcp.DependencyInjection;
using ProductEngineer.Mcp.Prompts;
using ProductEngineer.Mcp.Resources;
using ProductEngineer.Mcp.Tools;

namespace ProductEngineer.Mcp.Http;

/// <summary>
/// Builds the Streamable HTTP <see cref="WebApplication"/> hosting the MCP endpoint and <c>/healthz</c>.
/// </summary>
public static class McpHttpApplicationBuilder
{
    public static WebApplication Build(
        string[] filteredArgs,
        CoordinatorOptions coordinatorOptions,
        TransportOptions transportOptions,
        Action<WebApplicationBuilder>? configureBuilder = null)
    {
        ArgumentNullException.ThrowIfNull(filteredArgs);
        ArgumentNullException.ThrowIfNull(coordinatorOptions);
        ArgumentNullException.ThrowIfNull(transportOptions);

        var builder = WebApplication.CreateBuilder(filteredArgs);
        builder.WebHost.UseUrls(transportOptions.ListenUrl);

        builder.Services.AddProductEngineerServices(coordinatorOptions, transportOptions);

        builder.Services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation
                {
                    Name = "ProductEngineer.Mcp",
                    Version = "1.0.0"
                };
            })
            .WithHttpTransport(httpOptions =>
            {
                httpOptions.SessionMode = HttpServerSessionMode.StatefulForInitializeClients;
                // Keep session eviction in lockstep with WorkspaceResolver's bounded MemoryCache.
#pragma warning disable MCP9006
                httpOptions.IdleTimeout = WorkspaceResolver.DefaultSessionIdleTimeout;
                httpOptions.MaxIdleSessionCount = WorkspaceResolver.DefaultMaxTrackedSessions;
#pragma warning restore MCP9006
            })
            .WithToolsFromAssembly(typeof(ProductEngineerTools).Assembly)
            .WithPromptsFromAssembly(typeof(BmadPrompts).Assembly)
            .WithResourcesFromAssembly(typeof(AuditArtifactResources).Assembly);

        configureBuilder?.Invoke(builder);

        var app = builder.Build();
        var startedAt = DateTimeOffset.UtcNow;

        app.UseMiddleware<McpHttpSecurityMiddleware>();

        app.MapGet("/healthz", () => Results.Ok(new
        {
            status = "ok",
            transport = "http",
            uptimeSeconds = Math.Round((DateTimeOffset.UtcNow - startedAt).TotalSeconds, 2)
        }));

        app.MapMcp(transportOptions.Path);

        return app;
    }
}
