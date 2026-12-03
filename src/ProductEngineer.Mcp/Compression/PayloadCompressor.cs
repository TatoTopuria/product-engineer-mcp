using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Compression;

/// <summary>
/// Result of the two-stage payload compression pipeline.
/// </summary>
public sealed record CompressionResult(
    string Content,
    int RawChars,
    int CompactedChars,
    bool UsedHeadroom,
    string? HeadroomRefId,
    bool Truncated);

/// <summary>
/// Layer 5: Two-stage reversible context compressor.
/// Delegates large payloads to optional Headroom MCP (<c>headroom_compress</c>) when enabled,
/// and always runs a deterministic native C# whitespace/deduplication/truncation compactor.
/// </summary>
public sealed class PayloadCompressor
{
    private readonly CoordinatorOptions _options;
    private readonly IDownstreamMcpManager _downstreamManager;
    private readonly ILogger<PayloadCompressor> _logger;

    public PayloadCompressor(
        CoordinatorOptions options,
        IDownstreamMcpManager downstreamManager,
        ILogger<PayloadCompressor> logger)
    {
        _options = options;
        _downstreamManager = downstreamManager;
        _logger = logger;
    }

    public async Task<CompressionResult> CompressAsync(
        string rawPayload,
        string targetRepoRoot,
        string artifactName,
        int? maxInlineChars = null,
        CancellationToken cancellationToken = default)
    {
        var rawChars = rawPayload.Length;
        var working = rawPayload;
        var usedHeadroom = false;
        string? headroomRefId = null;

        if (_options.EnableHeadroomCompression
            && _options.EnableDownstreamMcps
            && !string.IsNullOrWhiteSpace(_options.HeadroomMcpCommand)
            && rawChars > _options.HeadroomMinChars)
        {
            var headroomResult = await _downstreamManager.CallToolAsync(
                DownstreamServerKind.Headroom,
                targetRepoRoot,
                ["headroom_compress", "compress"],
                new Dictionary<string, object?>
                {
                    ["content"] = rawPayload,
                    ["text"] = rawPayload
                },
                cancellationToken).ConfigureAwait(false);

            if (headroomResult.Success && !string.IsNullOrWhiteSpace(headroomResult.Output))
            {
                usedHeadroom = true;
                headroomRefId = ExtractHeadroomRefId(headroomResult.Output);
                working = headroomResult.Output;
            }
            else if (!string.IsNullOrWhiteSpace(headroomResult.Warning))
            {
                _logger.LogWarning("Headroom compression unavailable ({Warning}); using native C# compactor.", headroomResult.Warning);
            }
        }

        var compacted = CompactNative(working);
        var limit = maxInlineChars ?? (_options.MaxInlineResponseChars > 0
            ? _options.MaxInlineResponseChars
            : CoordinatorOptions.DefaultMaxInlineResponseChars);

        var truncated = false;
        if (compacted.Length > limit)
        {
            truncated = true;
            var refNote = string.IsNullOrWhiteSpace(headroomRefId)
                ? string.Empty
                : $" Headroom ref: `{headroomRefId}`.";
            var suffix = $"\n\n---\n_[Response truncated at {limit:N0} chars. Read complete output via `audit://artifacts/{artifactName}`.{refNote}]_";
            var sliceLength = Math.Max(0, limit - suffix.Length);
            compacted = compacted[..sliceLength] + suffix;
        }

        return new CompressionResult(
            compacted,
            rawChars,
            compacted.Length,
            usedHeadroom,
            headroomRefId,
            truncated);
    }

    /// <summary>
    /// Deterministic native C# compactor that trims trailing line whitespace, collapses excess blank lines,
    /// and deduplicates repeated consecutive identical lines (e.g. noisy stack frames or build/test logs).
    /// </summary>
    public static string CompactNative(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var lines = input.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder(input.Length);

        string? previousLine = null;
        var repeatCount = 0;
        var consecutiveBlanks = 0;

        void FlushRepeats()
        {
            if (repeatCount > 2)
            {
                sb.AppendLine($"  ... _(previous line repeated {repeatCount - 1} more times)_");
            }
            else if (repeatCount == 2 && previousLine is not null)
            {
                sb.AppendLine(previousLine);
            }

            repeatCount = 0;
        }

        foreach (var raw in lines)
        {
            var trimmedEnd = raw.TrimEnd();
            if (trimmedEnd.Length == 0)
            {
                FlushRepeats();
                previousLine = null;
                consecutiveBlanks++;
                if (consecutiveBlanks <= 1)
                {
                    sb.AppendLine();
                }

                continue;
            }

            consecutiveBlanks = 0;

            if (string.Equals(trimmedEnd, previousLine, StringComparison.Ordinal))
            {
                repeatCount++;
                continue;
            }

            FlushRepeats();
            sb.AppendLine(trimmedEnd);
            previousLine = trimmedEnd;
            repeatCount = 1;
        }

        FlushRepeats();
        return sb.ToString().TrimEnd();
    }

    private static string? ExtractHeadroomRefId(string output)
    {
        var markerIndex = output.IndexOf("ccr_", StringComparison.OrdinalIgnoreCase);
        if (markerIndex >= 0)
        {
            var end = markerIndex;
            while (end < output.Length && (char.IsLetterOrDigit(output[end]) || output[end] is '_' or '-'))
            {
                end++;
            }

            return output[markerIndex..end];
        }

        if (output.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(output);
                if (doc.RootElement.TryGetProperty("ref_id", out var refProp) && refProp.ValueKind == JsonValueKind.String)
                {
                    return refProp.GetString();
                }

                if (doc.RootElement.TryGetProperty("reference_id", out var refProp2) && refProp2.ValueKind == JsonValueKind.String)
                {
                    return refProp2.GetString();
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON outputs.
            }
        }

        return null;
    }
}
