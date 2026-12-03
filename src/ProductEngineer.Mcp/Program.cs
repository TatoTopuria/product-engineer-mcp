using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ProductEngineer.Mcp.Configuration;
using ProductEngineer.Mcp.DependencyInjection;
using ProductEngineer.Mcp.Http;
using ProductEngineer.Mcp.Prompts;
using ProductEngineer.Mcp.Resources;
using ProductEngineer.Mcp.Tools;

EnvFileLoader.ApplyDefaultEnvFilesToProcess(AppContext.BaseDirectory);

var transportOptions = TransportOptions.Parse(args);
var coordinatorOptions = CoordinatorOptions.FromEnvironment();
var filteredArgs = TransportOptions.FilterHostArgs(args);

if (transportOptions.Mode == McpTransportMode.Http)
{
    var app = McpHttpApplicationBuilder.Build(filteredArgs, coordinatorOptions, transportOptions);
    await app.RunAsync().ConfigureAwait(false);
    return;
}

var builder = Host.CreateApplicationBuilder(filteredArgs);

// Strict stdio JSON-RPC purity: route all logging exclusively to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options =>
{
    options.LogToStandardErrorThreshold = LogLevel.Trace;
});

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
    .WithStdioServerTransport()
    .WithToolsFromAssembly(typeof(ProductEngineerTools).Assembly)
    .WithPromptsFromAssembly(typeof(BmadPrompts).Assembly)
    .WithResourcesFromAssembly(typeof(AuditArtifactResources).Assembly);

var host = builder.Build();
await host.RunAsync().ConfigureAwait(false);
