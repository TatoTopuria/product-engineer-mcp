using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Services;

/// <summary>
/// Optional background hosted service (controlled by <c>ENABLE_BACKGROUND_PREWARM</c>)
/// that warms Tier-1 downstream MCP sessions after host startup without blocking stdio initialization.
/// </summary>
public sealed class DownstreamPrewarmService : IHostedService
{
    private readonly CoordinatorOptions _options;
    private readonly WorkspaceResolver _workspaceResolver;
    private readonly IDownstreamMcpManager _downstreamManager;
    private readonly ICliProcessRunner _cliRunner;
    private readonly ILogger<DownstreamPrewarmService> _logger;

    private CancellationTokenSource? _cts;
    private Task? _backgroundTask;

    public DownstreamPrewarmService(
        CoordinatorOptions options,
        WorkspaceResolver workspaceResolver,
        IDownstreamMcpManager downstreamManager,
        ICliProcessRunner cliRunner,
        ILogger<DownstreamPrewarmService> logger)
    {
        _options = options;
        _workspaceResolver = workspaceResolver;
        _downstreamManager = downstreamManager;
        _cliRunner = cliRunner;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.EnableBackgroundPrewarm || !_options.EnableDownstreamMcps)
        {
            return Task.CompletedTask;
        }

        _cts = new CancellationTokenSource();
        _backgroundTask = Task.Run(() => PrewarmAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_cts is null)
        {
            return;
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        if (_backgroundTask is not null)
        {
            try
            {
                await _backgroundTask.WaitAsync(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cancellation on shutdown.
            }
        }

        _cts.Dispose();
    }

    private async Task PrewarmAsync(CancellationToken cancellationToken)
    {
        try
        {
            string? targetRepoRoot = null;
            try
            {
                var workspace = await _workspaceResolver.ResolveAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                targetRepoRoot = workspace.TargetRepoRoot;
            }
            catch (Exception ex) when (ex is InvalidOperationException or DirectoryNotFoundException)
            {
                _logger.LogDebug(ex, "Skipping repo-scoped pre-warm because no default workspace is active yet.");
            }

            var tasks = new List<Task>();

            if (targetRepoRoot is not null && _cliRunner.ResolveExecutableOnPath(_options.CodebaseMemoryCommand) is not null)
            {
                tasks.Add(_downstreamManager.ProbeServerAsync(DownstreamServerKind.CodebaseMemory, targetRepoRoot, cancellationToken));
            }

            if (_cliRunner.ResolveExecutableOnPath(_options.Context7Command) is not null)
            {
                var context7Dir = targetRepoRoot ?? _options.ServerBaseDirectory;
                tasks.Add(_downstreamManager.ProbeServerAsync(DownstreamServerKind.Context7, context7Dir, cancellationToken));
            }

            if (tasks.Count > 0)
            {
                _logger.LogInformation("Background pre-warming {Count} downstream MCP session(s).", tasks.Count);
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal host shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background downstream pre-warming encountered a non-fatal error.");
        }
    }
}
