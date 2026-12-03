using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace ProductEngineer.Mcp.Configuration;

/// <summary>
/// Result of resolving a target repository and its external (or explicit opt-in) artifact storage directory.
/// </summary>
public sealed record ResolvedWorkspace(
    string TargetRepoRoot,
    string WorkspaceHash,
    string ExternalCacheDir,
    string EffectiveOutputDir,
    bool IsExternalCache,
    string ResolutionSource);

/// <summary>
/// Persisted metadata stored at <c>&lt;cacheRoot&gt;/workspaces/&lt;hash&gt;/workspace.json</c>.
/// </summary>
public sealed class WorkspaceMetadata
{
    public string RepoPath { get; set; } = string.Empty;
    public string WorkspaceHash { get; set; } = string.Empty;
    public DateTimeOffset LastAccessedUtc { get; set; }
}

/// <summary>
/// Thread-safe, zero-target-repo-footprint workspace discovery and external cache manager.
/// Resolves target repositories in strict priority order:
/// 1. Explicit <c>repoPath</c> parameter
/// 2. MCP <c>roots/list</c> capability query
/// 3. <c>TARGET_REPO_ROOT</c> -&gt; <c>CLAUDE_PROJECT_DIR</c> -&gt; <c>VSCODE_CWD</c>
/// 4. Current working directory (with HTTP daemon <c>/</c> and <c>$HOME</c> guardrail)
/// </summary>
public sealed class WorkspaceResolver : IDisposable
{
    public const string WorkspaceMetadataFileName = "workspace.json";
    public static readonly TimeSpan DefaultSessionIdleTimeout = TimeSpan.FromHours(2);
    public const int DefaultMaxTrackedSessions = 10_000;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly CoordinatorOptions _options;
    private readonly TransportOptions _transportOptions;
    private readonly ILogger<WorkspaceResolver> _logger;
    private readonly Func<string, string?> _getEnv;
    private readonly Func<string> _getCurrentDirectory;
    private readonly Func<string> _getUserProfile;
    private readonly TimeSpan _sessionIdleTimeout;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _workspaceLocks = new(StringComparer.Ordinal);
    private readonly MemoryCache _sessionWorkspaces;
    private volatile ResolvedWorkspace? _lastResolvedWorkspace;

    public WorkspaceResolver(
        CoordinatorOptions options,
        TransportOptions transportOptions,
        ILogger<WorkspaceResolver> logger,
        Func<string, string?>? getEnv = null,
        Func<string>? getCurrentDirectory = null,
        Func<string>? getUserProfile = null,
        TimeSpan? sessionIdleTimeout = null,
        int maxTrackedSessions = DefaultMaxTrackedSessions)
    {
        _options = options;
        _transportOptions = transportOptions;
        _logger = logger;
        _getEnv = getEnv ?? Environment.GetEnvironmentVariable;
        _getCurrentDirectory = getCurrentDirectory ?? Directory.GetCurrentDirectory;
        _getUserProfile = getUserProfile ?? (() => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _sessionIdleTimeout = sessionIdleTimeout ?? DefaultSessionIdleTimeout;
        _sessionWorkspaces = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = Math.Max(1, maxTrackedSessions)
        });
    }

    public static string ComputeWorkspaceHash(string canonicalRepoRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(canonicalRepoRoot);
        var normalized = CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(canonicalRepoRoot));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexStringLower(hash)[..16];
    }

    public static bool IsValidWorkspaceHash(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || hash.Length != 16)
        {
            return false;
        }

        foreach (var ch in hash)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    public SemaphoreSlim GetWorkspaceLock(string workspaceHash) =>
        _workspaceLocks.GetOrAdd(workspaceHash, _ => new SemaphoreSlim(1, 1));

    public ResolvedWorkspace? GetTrackedWorkspace(string? sessionId = null)
    {
        if (_transportOptions.Mode == McpTransportMode.Http)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                return null;
            }

            return _sessionWorkspaces.TryGetValue(sessionId, out ResolvedWorkspace? sessionWs)
                ? sessionWs
                : null;
        }

        return _lastResolvedWorkspace;
    }

    internal int TrackedSessionCount => _sessionWorkspaces.Count;

    internal void TrackSessionWorkspace(string sessionId, ResolvedWorkspace workspace)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(workspace);

        _sessionWorkspaces.Set(
            sessionId,
            workspace,
            new MemoryCacheEntryOptions
            {
                Size = 1,
                SlidingExpiration = _sessionIdleTimeout
            });
    }

    internal void CompactTrackedSessions(double percentage = 1.0) =>
        _sessionWorkspaces.Compact(percentage);

    public string GetCacheRootDir() =>
        _options.ResolveCacheRootDir(_getUserProfile, _getEnv);

    public string GetWorkspaceCacheDirByHash(string workspaceHash)
    {
        if (!IsValidWorkspaceHash(workspaceHash))
        {
            throw new ArgumentException($"Invalid workspace hash '{workspaceHash}'. Expected 16 hex characters.", nameof(workspaceHash));
        }

        return Path.Combine(GetCacheRootDir(), "workspaces", workspaceHash.ToLowerInvariant());
    }

    public async Task<ResolvedWorkspace> ResolveAsync(
        string? repoPath = null,
        string? outputDir = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var (candidatePath, source) = await SelectCandidateRepoPathAsync(repoPath, mcpServer, cancellationToken)
            .ConfigureAwait(false);

        if (candidatePath.Contains('\0'))
        {
            throw new ArgumentException("Repository path contains invalid null character.", nameof(repoPath));
        }

        var canonicalRepo = CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(candidatePath));

        if (string.Equals(source, "cwd", StringComparison.Ordinal)
            && _transportOptions.Mode == McpTransportMode.Http
            && IsUnsafeDaemonFallbackCwd(canonicalRepo))
        {
            throw new InvalidOperationException(
                $"Refusing to audit working directory '{canonicalRepo}' in HTTP daemon mode because it is not a repository root. " +
                "Pass an explicit 'repoPath' parameter, enable MCP client 'roots/list', or set TARGET_REPO_ROOT.");
        }

        if (!Directory.Exists(canonicalRepo))
        {
            throw new DirectoryNotFoundException($"Target repository root does not exist: '{canonicalRepo}'.");
        }

        var workspaceHash = ComputeWorkspaceHash(canonicalRepo);
        var externalCacheDir = Path.Combine(GetCacheRootDir(), "workspaces", workspaceHash);

        var isExternal = string.IsNullOrWhiteSpace(outputDir);
        var effectiveOutputDir = isExternal
            ? externalCacheDir
            : CoordinatorOptions.ResolveSafeSubpath(canonicalRepo, outputDir, nameof(outputDir));

        var resolved = new ResolvedWorkspace(
            canonicalRepo,
            workspaceHash,
            externalCacheDir,
            effectiveOutputDir,
            isExternal,
            source);

        if (_transportOptions.Mode == McpTransportMode.Stdio)
        {
            _lastResolvedWorkspace = resolved;
        }
        else if (!string.IsNullOrWhiteSpace(mcpServer?.SessionId))
        {
            TrackSessionWorkspace(mcpServer.SessionId, resolved);
        }

        return resolved;
    }

    public async Task WriteWorkspaceMetadataAsync(ResolvedWorkspace workspace, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(workspace);

        var gate = GetWorkspaceLock(workspace.WorkspaceHash);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(workspace.ExternalCacheDir);
            var metadataPath = Path.Combine(workspace.ExternalCacheDir, WorkspaceMetadataFileName);
            var tempPath = Path.Combine(workspace.ExternalCacheDir, $".workspace.{Guid.NewGuid():N}.tmp");

            var metadata = new WorkspaceMetadata
            {
                RepoPath = workspace.TargetRepoRoot,
                WorkspaceHash = workspace.WorkspaceHash,
                LastAccessedUtc = DateTimeOffset.UtcNow
            };

            var json = JsonSerializer.Serialize(metadata, SerializerOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, metadataPath, overwrite: true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(string Path, string Source)> SelectCandidateRepoPathAsync(
        string? explicitRepoPath,
        McpServer? mcpServer,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitRepoPath))
        {
            return (explicitRepoPath.Trim(), "parameter:repoPath");
        }

        var rootFromClient = await TryResolveFromMcpRootsAsync(mcpServer, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(rootFromClient))
        {
            return (rootFromClient, "mcp:roots/list");
        }

        var targetRepoEnv = !string.IsNullOrWhiteSpace(_options.DefaultTargetRepoRoot)
            ? _options.DefaultTargetRepoRoot.Trim()
            : ReadTrimmedEnv("TARGET_REPO_ROOT");
        if (!string.IsNullOrWhiteSpace(targetRepoEnv))
        {
            return (targetRepoEnv, "env:TARGET_REPO_ROOT");
        }

        var claudeProjectDir = ReadTrimmedEnv("CLAUDE_PROJECT_DIR");
        if (!string.IsNullOrWhiteSpace(claudeProjectDir))
        {
            return (claudeProjectDir, "env:CLAUDE_PROJECT_DIR");
        }

        var vscodeCwd = ReadTrimmedEnv("VSCODE_CWD");
        if (!string.IsNullOrWhiteSpace(vscodeCwd))
        {
            return (vscodeCwd, "env:VSCODE_CWD");
        }

        return (_getCurrentDirectory(), "cwd");
    }

    private async Task<string?> TryResolveFromMcpRootsAsync(McpServer? mcpServer, CancellationToken cancellationToken)
    {
        // MCP 2.4 marks Roots APIs with MCP9005 (deprecated in spec 2026-07-28),
        // but current IDEs (VS Code, Claude Code, Cursor) expose workspace folders via roots/list.
#pragma warning disable MCP9005
        if (mcpServer?.ClientCapabilities?.Roots is null)
        {
            return null;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var result = await mcpServer.RequestRootsAsync(new ListRootsRequestParams(), timeoutCts.Token)
                .ConfigureAwait(false);
#pragma warning restore MCP9005

            if (result.Roots is null || result.Roots.Count == 0)
            {
                return null;
            }

            foreach (var root in result.Roots)
            {
                if (string.IsNullOrWhiteSpace(root.Uri))
                {
                    continue;
                }

                if (Uri.TryCreate(root.Uri, UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    var localPath = uri.LocalPath;
                    if (!string.IsNullOrWhiteSpace(localPath) && Directory.Exists(localPath))
                    {
                        return localPath;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MCP roots/list request failed or timed out; falling back to environment/CWD.");
        }

        return null;
    }

    private bool IsUnsafeDaemonFallbackCwd(string canonicalCwd)
    {
        if (Directory.Exists(Path.Combine(canonicalCwd, ".git")))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var rootPath = Path.GetPathRoot(canonicalCwd);
        if (!string.IsNullOrWhiteSpace(rootPath)
            && string.Equals(canonicalCwd, CoordinatorOptions.NormalizeDirectoryPath(rootPath), comparison))
        {
            return true;
        }

        var userProfile = _getUserProfile();
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var canonicalHome = CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(userProfile));
            if (string.Equals(canonicalCwd, canonicalHome, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private string? ReadTrimmedEnv(string key)
    {
        var value = _getEnv(key);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public void Dispose()
    {
        _sessionWorkspaces.Dispose();

        foreach (var kvp in _workspaceLocks)
        {
            kvp.Value.Dispose();
        }

        _workspaceLocks.Clear();
    }
}
