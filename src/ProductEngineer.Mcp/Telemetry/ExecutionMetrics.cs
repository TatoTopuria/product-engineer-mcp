using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace ProductEngineer.Mcp.Telemetry;

/// <summary>
/// Layer 6: Structured cost, timing, and efficiency telemetry per tool invocation.
/// Logs single-line summaries exclusively to <c>stderr</c> via <see cref="ILogger"/>
/// and formats Markdown footers for saved audit artifacts.
/// </summary>
public sealed class ExecutionMetrics
{
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    public ExecutionMetrics(string toolName)
    {
        ToolName = toolName;
    }

    public string ToolName { get; }
    public bool CacheHit { get; set; }
    public string ActiveTier { get; set; } = "standard";
    public int RawChars { get; set; }
    public int CompactedChars { get; set; }
    public bool RtkUsed { get; set; }
    public bool RtkFallback { get; set; }
    public bool HeadroomUsed { get; set; }
    public string? HeadroomRefId { get; set; }
    public Dictionary<string, long> ToolTimingsMs { get; } = new(StringComparer.Ordinal);
    public List<string> Fallbacks { get; } = [];

    public long ElapsedMs
    {
        get
        {
            _stopwatch.Stop();
            return _stopwatch.ElapsedMilliseconds;
        }
    }

    public int EstimatedRawTokens => (RawChars + 3) / 4;

    public int EstimatedCompactedTokens => (CompactedChars + 3) / 4;

    public double SavingsPercent => RawChars > 0
        ? Math.Max(0.0, (1.0 - (double)CompactedChars / RawChars) * 100.0)
        : 0.0;

    public void RecordPhase(string phaseName, long durationMs) => ToolTimingsMs[phaseName] = durationMs;

    public void RecordFallback(string description)
    {
        if (!string.IsNullOrWhiteSpace(description))
        {
            Fallbacks.Add(description);
        }
    }

    public void LogSummary(ILogger logger)
    {
        var elapsed = _stopwatch.ElapsedMilliseconds;
        logger.LogInformation(
            "[metrics] tool={Tool} durationMs={DurationMs} cacheHit={CacheHit} tier={Tier} rawChars={RawChars} compactedChars={CompactedChars} estTokens={RawTokens}->{CompactedTokens} savingsPct={SavingsPct:0.0} rtkUsed={RtkUsed} rtkFallback={RtkFallback} headroomUsed={HeadroomUsed} fallbacks={FallbackCount}",
            ToolName,
            elapsed,
            CacheHit,
            ActiveTier,
            RawChars,
            CompactedChars,
            EstimatedRawTokens,
            EstimatedCompactedTokens,
            SavingsPercent,
            RtkUsed,
            RtkFallback,
            HeadroomUsed,
            Fallbacks.Count);
    }

    public string FormatMarkdownFooter()
    {
        var elapsed = _stopwatch.ElapsedMilliseconds;
        var sb = new StringBuilder();
        sb.AppendLine("## Execution & Efficiency Metrics");
        sb.AppendLine($"- **Tool:** `{ToolName}`");
        sb.AppendLine($"- **Duration:** `{elapsed} ms`");
        sb.AppendLine($"- **Cache Hit:** `{CacheHit}`");
        sb.AppendLine($"- **Active Tier:** `{ActiveTier}`");
        sb.AppendLine($"- **Payload Size:** `{RawChars:N0}` raw chars (~`{EstimatedRawTokens:N0}` tokens) -> `{CompactedChars:N0}` inline chars (~`{EstimatedCompactedTokens:N0}` tokens, `{SavingsPercent:0.0}%` reduction)");
        sb.AppendLine($"- **RTK Compression:** `used={RtkUsed}, fallback={RtkFallback}`");
        sb.AppendLine($"- **Headroom Compression:** `used={HeadroomUsed}`" + (string.IsNullOrWhiteSpace(HeadroomRefId) ? string.Empty : $" (`ref={HeadroomRefId}`)"));
        if (ToolTimingsMs.Count > 0)
        {
            var timings = string.Join(", ", ToolTimingsMs.Select(kvp => $"`{kvp.Key}={kvp.Value}ms`"));
            sb.AppendLine($"- **Phase Timings:** {timings}");
        }

        if (Fallbacks.Count > 0)
        {
            sb.AppendLine($"- **Fallbacks:** {string.Join("; ", Fallbacks)}");
        }

        return sb.ToString();
    }
}
