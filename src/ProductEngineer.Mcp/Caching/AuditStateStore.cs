using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Caching;

/// <summary>
/// Persisted audit state stored in <c>&lt;cacheOrOutputDir&gt;/.state.json</c>.
/// </summary>
public sealed class AuditState
{
    public string LastFingerprint { get; set; } = string.Empty;
    public string LastAuditedCommitSha { get; set; } = string.Empty;
    public DateTimeOffset LastAuditUtc { get; set; }
    public string SavedArtifactPath { get; set; } = string.Empty;
    public string CachedExecutiveSummary { get; set; } = string.Empty;
    public string AuditDepth { get; set; } = "auto";
    public string ActiveTier { get; set; } = string.Empty;
    public Dictionary<string, long> ToolTimingsMs { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Thread-safe reader and atomic writer for <see cref="AuditState"/> under <c>&lt;outputDir&gt;/.state.json</c>.
/// Uses per-directory <see cref="SemaphoreSlim"/> locks so concurrent HTTP requests never race on state files.
/// </summary>
public sealed class AuditStateStore : IDisposable
{
    public const string StateFileName = ".state.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly StringComparer DirectoryKeyComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _directoryLocks = new(DirectoryKeyComparer);
    private readonly ILogger<AuditStateStore> _logger;

    public AuditStateStore(ILogger<AuditStateStore> logger)
    {
        _logger = logger;
    }

    public async Task<AuditState?> LoadAsync(string resolvedOutputDir, CancellationToken cancellationToken = default)
    {
        var canonicalDir = CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(resolvedOutputDir));
        var statePath = Path.Combine(canonicalDir, StateFileName);
        if (!File.Exists(statePath))
        {
            return null;
        }

        var gate = _directoryLocks.GetOrAdd(canonicalDir, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(statePath))
            {
                return null;
            }

            var json = await File.ReadAllTextAsync(statePath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<AuditState>(json, SerializerOptions);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed reading cached audit state at {StatePath}; treating as cache miss.", statePath);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveAsync(string resolvedOutputDir, AuditState state, CancellationToken cancellationToken = default)
    {
        var canonicalDir = CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(resolvedOutputDir));
        var gate = _directoryLocks.GetOrAdd(canonicalDir, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(canonicalDir);
            var statePath = Path.Combine(canonicalDir, StateFileName);
            var tempPath = Path.Combine(canonicalDir, $".state.{Guid.NewGuid():N}.tmp");

            var json = JsonSerializer.Serialize(state, SerializerOptions);
            await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, statePath, overwrite: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose()
    {
        foreach (var kvp in _directoryLocks)
        {
            kvp.Value.Dispose();
        }

        _directoryLocks.Clear();
    }
}
