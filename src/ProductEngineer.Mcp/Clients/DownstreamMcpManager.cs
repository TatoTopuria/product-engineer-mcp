using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Clients;

/// <summary>
/// Persistent, thread-safe manager for internal downstream MCP servers running over stdio
/// without exposing their raw tool catalogs to the IDE host.
/// </summary>
public sealed class DownstreamMcpManager : IDownstreamMcpManager
{
    private static readonly HashSet<string> OptionalHintArguments = new(StringComparer.Ordinal)
    {
        "compress",
        "output_format",
        "max_results"
    };

    private readonly CoordinatorOptions _options;
    private readonly GatewayRoutingConfigurator _gatewayRouting;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<DownstreamMcpManager> _logger;

    private readonly ConcurrentDictionary<string, WarmClientSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionLocks = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public DownstreamMcpManager(
        CoordinatorOptions options,
        GatewayRoutingConfigurator gatewayRouting,
        ILoggerFactory loggerFactory,
        ILogger<DownstreamMcpManager> logger)
    {
        _options = options;
        _gatewayRouting = gatewayRouting;
        _loggerFactory = loggerFactory;
        _logger = logger;
    }

    public async Task<DownstreamProbeResult> ProbeServerAsync(
        DownstreamServerKind server,
        string targetRepoRoot,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_options.EnableDownstreamMcps)
        {
            return new DownstreamProbeResult(
                server,
                false,
                0,
                [],
                "Downstream MCPs disabled (ENABLE_DOWNSTREAM_MCPS=false).");
        }

        if (!IsServerConfigured(server, out var unconfiguredReason))
        {
            return new DownstreamProbeResult(server, false, 0, [], unconfiguredReason);
        }

        using var timeoutCts = CreateTimeoutCts(cancellationToken);
        try
        {
            var session = await GetOrCreateSessionAsync(server, targetRepoRoot, timeoutCts.Token).ConfigureAwait(false);
            var toolNames = session.Tools.Select(t => t.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
            return new DownstreamProbeResult(server, true, toolNames.Length, toolNames);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed probing downstream MCP server {Server} for repo {Repo}", server, targetRepoRoot);
            return new DownstreamProbeResult(server, false, 0, [], ex.Message);
        }
    }

    public async Task<DownstreamToolCallResult> CallToolAsync(
        DownstreamServerKind server,
        string targetRepoRoot,
        IReadOnlyList<string> candidateToolNames,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_options.EnableDownstreamMcps)
        {
            return new DownstreamToolCallResult(
                false,
                string.Empty,
                Warning: $"Downstream server '{server}' skipped (ENABLE_DOWNSTREAM_MCPS=false).");
        }

        if (!IsServerConfigured(server, out var unconfiguredReason))
        {
            return new DownstreamToolCallResult(false, string.Empty, Warning: unconfiguredReason);
        }

        var sessionKey = GetSessionKey(server, targetRepoRoot);
        using var timeoutCts = CreateTimeoutCts(cancellationToken);

        WarmClientSession session;
        try
        {
            session = await GetOrCreateSessionAsync(server, targetRepoRoot, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Downstream MCP server {Server} failed to start", server);
            return new DownstreamToolCallResult(
                false,
                string.Empty,
                Warning: $"Downstream server '{server}' could not start: {ex.Message}");
        }

        var matchedTool = ResolveTool(session.Tools, candidateToolNames);
        if (matchedTool is null)
        {
            var available = session.Tools.Count == 0
                ? "(none)"
                : string.Join(", ", session.Tools.Select(t => t.Name));
            var warning =
                $"Downstream server '{server}' does not expose any expected tool [{string.Join(", ", candidateToolNames)}]. Discovered tools: {available}.";
            _logger.LogWarning("{Warning}", warning);
            return new DownstreamToolCallResult(false, string.Empty, Warning: warning);
        }

        var effectiveArgs = FilterOptionalSchemaArguments(matchedTool, arguments);

        try
        {
            var result = await session.Client.CallToolAsync(
                matchedTool.Name,
                effectiveArgs,
                cancellationToken: timeoutCts.Token).ConfigureAwait(false);

            var text = ExtractTextContent(result);
            if (result.IsError == true)
            {
                var errorDetail = string.IsNullOrWhiteSpace(text) ? "Downstream tool returned IsError=true." : text;
                _logger.LogWarning("Downstream tool {Server}.{Tool} returned error: {Detail}", server, matchedTool.Name, errorDetail);
                return new DownstreamToolCallResult(false, text, Warning: errorDetail, ResolvedToolName: matchedTool.Name);
            }

            return new DownstreamToolCallResult(true, text, ResolvedToolName: matchedTool.Name);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            var warning = $"Downstream tool '{server}.{matchedTool.Name}' timed out after {_options.TimeoutSeconds}s.";
            _logger.LogWarning("{Warning}", warning);
            await EvictSessionAsync(sessionKey).ConfigureAwait(false);
            return new DownstreamToolCallResult(false, string.Empty, Warning: warning, ResolvedToolName: matchedTool.Name);
        }
        catch (Exception ex)
        {
            var warning = $"Downstream tool '{server}.{matchedTool.Name}' failed: {ex.Message}";
            _logger.LogWarning(ex, "Downstream tool {Server}.{Tool} failed", server, matchedTool.Name);
            await EvictSessionAsync(sessionKey).ConfigureAwait(false);
            return new DownstreamToolCallResult(false, string.Empty, Warning: warning, ResolvedToolName: matchedTool.Name);
        }
    }

    private async Task<WarmClientSession> GetOrCreateSessionAsync(
        DownstreamServerKind server,
        string targetRepoRoot,
        CancellationToken cancellationToken)
    {
        var sessionKey = GetSessionKey(server, targetRepoRoot);
        if (_sessions.TryGetValue(sessionKey, out var existing))
        {
            return existing;
        }

        var gate = _sessionLocks.GetOrAdd(sessionKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_sessions.TryGetValue(sessionKey, out existing))
            {
                return existing;
            }

            ObjectDisposedException.ThrowIf(_disposed, this);

            var (command, arguments) = BuildCommandSpec(server, targetRepoRoot);
            var mergedEnv = EnvFileLoader.BuildMergedEnvironment(_options.ServerBaseDirectory);
            var routedEnv = _gatewayRouting.ApplyGatewayRouting(mergedEnv, targetRepoRoot);
            var isGlobalServer = IsGlobalDownstreamServer(server);
            var workingDir = isGlobalServer && Directory.Exists(_options.ServerBaseDirectory)
                ? _options.ServerBaseDirectory
                : targetRepoRoot;

            var transportOptions = new StdioClientTransportOptions
            {
                Name = isGlobalServer ? server.ToString() : $"{server}-{Path.GetFileName(targetRepoRoot)}",
                Command = command,
                Arguments = arguments,
                WorkingDirectory = workingDir,
                InheritEnvironmentVariables = false,
                EnvironmentVariables = routedEnv.ToDictionary(kvp => kvp.Key, string? (kvp) => kvp.Value, EnvFileLoader.EnvironmentKeyComparer),
                ShutdownTimeout = TimeSpan.FromSeconds(5),
                StandardErrorLines = line =>
                {
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        _logger.LogDebug("[{Server} stderr] {Line}", server, line);
                    }
                }
            };

            _logger.LogInformation("Launching downstream MCP server {Server} ({Command} {Args}) for {Repo}",
                server, command, string.Join(' ', arguments), targetRepoRoot);

            var transport = new StdioClientTransport(transportOptions, _loggerFactory);
            var client = await McpClient.CreateAsync(transport, loggerFactory: _loggerFactory, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var tools = await client.ListToolsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
                var toolList = tools.ToList();

                if (server == DownstreamServerKind.Serena)
                {
                    await TryActivateSerenaProjectAsync(client, toolList, targetRepoRoot, cancellationToken).ConfigureAwait(false);
                }

                var created = new WarmClientSession(client, toolList);
                _sessions[sessionKey] = created;
                return created;
            }
            catch
            {
                await client.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task TryActivateSerenaProjectAsync(
        McpClient client,
        IReadOnlyList<McpClientTool> tools,
        string targetRepoRoot,
        CancellationToken cancellationToken)
    {
        var activateTool = ResolveTool(tools, ["activate_project"]);
        if (activateTool is null)
        {
            return;
        }

        try
        {
            await client.CallToolAsync(
                activateTool.Name,
                new Dictionary<string, object?> { ["project"] = targetRepoRoot },
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Optional Serena activate_project call failed for {Repo}", targetRepoRoot);
        }
    }

    private bool IsServerConfigured(DownstreamServerKind server, out string reason)
    {
        switch (server)
        {
            case DownstreamServerKind.Semgrep when string.IsNullOrWhiteSpace(_options.SemgrepMcpCommand):
                reason = "Semgrep MCP disabled (SEMGREP_MCP_CMD not configured; local semgrep CLI fallback used).";
                return false;
            case DownstreamServerKind.Headroom when !_options.EnableHeadroomCompression || string.IsNullOrWhiteSpace(_options.HeadroomMcpCommand):
                reason = "Headroom MCP disabled (HEADROOM_MCP_CMD not configured; native C# compactor active).";
                return false;
            default:
                reason = string.Empty;
                return true;
        }
    }

    private (string Command, string[] Arguments) BuildCommandSpec(DownstreamServerKind server, string targetRepoRoot)
    {
        return server switch
        {
            DownstreamServerKind.CodebaseMemory => (
                _options.CodebaseMemoryCommand,
                _options.CodebaseMemoryArguments),
            DownstreamServerKind.Serena => (
                _options.SerenaCommand,
                [.. _options.SerenaArguments, "--project", targetRepoRoot]),
            DownstreamServerKind.Repomix => (
                _options.RepomixCommand,
                _options.RepomixArguments),
            DownstreamServerKind.TaskMaster => (
                _options.TaskMasterCommand,
                _options.TaskMasterArguments),
            DownstreamServerKind.AstGrep => (
                _options.AstGrepMcpCommand,
                _options.AstGrepMcpArguments),
            DownstreamServerKind.Semgrep => (
                _options.SemgrepMcpCommand ?? _options.SemgrepCommand,
                _options.SemgrepMcpArguments),
            DownstreamServerKind.Context7 => (
                _options.Context7Command,
                _options.Context7Arguments),
            DownstreamServerKind.Headroom => (
                _options.HeadroomMcpCommand ?? "headroom",
                _options.HeadroomMcpArguments),
            _ => throw new ArgumentOutOfRangeException(nameof(server), server, null)
        };
    }

    private static bool IsGlobalDownstreamServer(DownstreamServerKind server) =>
        server is DownstreamServerKind.Context7 or DownstreamServerKind.Headroom;

    private static string GetSessionKey(DownstreamServerKind server, string targetRepoRoot)
    {
        if (IsGlobalDownstreamServer(server))
        {
            return server.ToString().ToLowerInvariant();
        }

        var normalizedRepo = CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(targetRepoRoot));
        return $"{server}::{normalizedRepo}";
    }

    private static IReadOnlyDictionary<string, object?> FilterOptionalSchemaArguments(
        McpClientTool matchedTool,
        IReadOnlyDictionary<string, object?> arguments)
    {
        if (arguments.Count == 0
            || matchedTool.JsonSchema.ValueKind != JsonValueKind.Object
            || !matchedTool.JsonSchema.TryGetProperty("properties", out var propsElement)
            || propsElement.ValueKind != JsonValueKind.Object)
        {
            return arguments;
        }

        var declaredProps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in propsElement.EnumerateObject())
        {
            declaredProps.Add(prop.Name);
        }

        if (declaredProps.Count == 0)
        {
            return arguments;
        }

        Dictionary<string, object?>? filtered = null;
        foreach (var kvp in arguments)
        {
            if (OptionalHintArguments.Contains(kvp.Key) && !declaredProps.Contains(kvp.Key))
            {
                filtered ??= new Dictionary<string, object?>(arguments, StringComparer.Ordinal);
                filtered.Remove(kvp.Key);
            }
        }

        return filtered ?? arguments;
    }

    private static McpClientTool? ResolveTool(
        IReadOnlyList<McpClientTool> tools,
        IReadOnlyList<string> candidateNames)
    {
        foreach (var candidate in candidateNames)
        {
            var exact = tools.FirstOrDefault(t => string.Equals(t.Name, candidate, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        foreach (var candidate in candidateNames)
        {
            var suffixMatches = tools
                .Where(t => t.Name.EndsWith("_" + candidate, StringComparison.OrdinalIgnoreCase)
                            || t.Name.EndsWith("." + candidate, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (suffixMatches.Count == 1)
            {
                return suffixMatches[0];
            }
        }

        return null;
    }

    private static string ExtractTextContent(CallToolResult result)
    {
        if (result.Content is null || result.Content.Count == 0)
        {
            return result.StructuredContent?.GetRawText() ?? string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock textBlock && !string.IsNullOrEmpty(textBlock.Text))
            {
                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                sb.Append(textBlock.Text);
            }
            else if (block is not null)
            {
                var fallback = block.ToString();
                if (!string.IsNullOrWhiteSpace(fallback))
                {
                    if (sb.Length > 0)
                    {
                        sb.AppendLine();
                    }

                    sb.Append(fallback);
                }
            }
        }

        return sb.ToString();
    }

    private CancellationTokenSource CreateTimeoutCts(CancellationToken callerToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var seconds = _options.TimeoutSeconds > 0 ? _options.TimeoutSeconds : CoordinatorOptions.DefaultTimeoutSeconds;
        cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        return cts;
    }

    private async Task EvictSessionAsync(string sessionKey)
    {
        if (_sessions.TryRemove(sessionKey, out var evicted))
        {
            try
            {
                await evicted.Client.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disposing evicted downstream MCP session {Key}", sessionKey);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var kvp in _sessions)
        {
            if (_sessions.TryRemove(kvp.Key, out var session))
            {
                try
                {
                    await session.Client.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Error disposing downstream MCP session {Key}", kvp.Key);
                }
            }
        }

        foreach (var kvp in _sessionLocks)
        {
            if (_sessionLocks.TryRemove(kvp.Key, out var gate))
            {
                gate.Dispose();
            }
        }
    }

    private sealed record WarmClientSession(McpClient Client, IReadOnlyList<McpClientTool> Tools);
}
