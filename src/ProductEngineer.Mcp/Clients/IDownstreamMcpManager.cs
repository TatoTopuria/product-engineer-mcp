namespace ProductEngineer.Mcp.Clients;

/// <summary>
/// Downstream MCP servers coordinated internally by this facade.
/// </summary>
public enum DownstreamServerKind
{
    CodebaseMemory,
    Serena,
    Repomix,
    TaskMaster,
    AstGrep,
    Semgrep,
    Context7,
    Headroom
}

/// <summary>
/// Normalized result of invoking a downstream MCP tool.
/// </summary>
public sealed record DownstreamToolCallResult(
    bool Success,
    string Output,
    string? Warning = null,
    string? ResolvedToolName = null);

/// <summary>
/// Diagnostic probe summary for a downstream MCP server.
/// </summary>
public sealed record DownstreamProbeResult(
    DownstreamServerKind Server,
    bool Available,
    int ToolCount,
    IReadOnlyList<string> ToolNames,
    string? Error = null);

/// <summary>
/// Manages persistent, lazy-initialized downstream MCP client sessions over stdio.
/// </summary>
public interface IDownstreamMcpManager : IAsyncDisposable
{
    Task<DownstreamProbeResult> ProbeServerAsync(
        DownstreamServerKind server,
        string targetRepoRoot,
        CancellationToken cancellationToken = default);

    Task<DownstreamToolCallResult> CallToolAsync(
        DownstreamServerKind server,
        string targetRepoRoot,
        IReadOnlyList<string> candidateToolNames,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken = default);
}
