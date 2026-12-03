using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Analyzers;

/// <summary>
/// A normalized static analysis or AST pattern finding.
/// </summary>
public sealed record StaticFinding(
    string FilePath,
    int Line,
    string Severity,
    string RuleId,
    string Message,
    string Engine);

/// <summary>
/// Consolidated output from deterministic pre-auditors (<c>ast-grep</c> and <c>semgrep</c>).
/// </summary>
public sealed record DeterministicAuditReport(
    IReadOnlyList<StaticFinding> Findings,
    string AstGrepStatus,
    string SemgrepStatus,
    IReadOnlyList<string> AstGrepTextOutputs,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Layer 4: Zero-cost deterministic pre-auditors using <c>ast-grep</c> (with bundled C# rules)
/// and <c>semgrep</c>, gracefully degrading when binaries or MCP servers are absent.
/// </summary>
public sealed class DeterministicAuditService
{
    private readonly CoordinatorOptions _options;
    private readonly IDownstreamMcpManager _downstreamManager;
    private readonly ICliProcessRunner _cliRunner;
    private readonly ILogger<DeterministicAuditService> _logger;

    public DeterministicAuditService(
        CoordinatorOptions options,
        IDownstreamMcpManager downstreamManager,
        ICliProcessRunner cliRunner,
        ILogger<DeterministicAuditService> logger)
    {
        _options = options;
        _downstreamManager = downstreamManager;
        _cliRunner = cliRunner;
        _logger = logger;
    }

    public int CountBundledAstGrepRules() => GetBundledRuleFiles().Count;

    public async Task<DeterministicAuditReport> ScanAsync(
        string targetRepoRoot,
        IReadOnlyList<string>? scopedRelativeFiles = null,
        string? focusSubpath = null,
        CancellationToken cancellationToken = default)
    {
        if (scopedRelativeFiles is { Count: 0 })
        {
            return new DeterministicAuditReport(
                [],
                "Skipped (no modified files in scope)",
                "Skipped (no modified files in scope)",
                [],
                []);
        }

        var validatedTargets = ResolveScanTargets(targetRepoRoot, scopedRelativeFiles, focusSubpath);
        if (scopedRelativeFiles is not null && validatedTargets.Count == 0)
        {
            return new DeterministicAuditReport(
                [],
                "Skipped (no existing target files in delta)",
                "Skipped (no existing target files in delta)",
                [],
                []);
        }

        var astGrepTask = RunAstGrepAsync(targetRepoRoot, validatedTargets, cancellationToken);
        var semgrepTask = RunSemgrepAsync(targetRepoRoot, validatedTargets, cancellationToken);

        await Task.WhenAll(astGrepTask, semgrepTask).ConfigureAwait(false);

        var (astFindings, astTexts, astStatus, astWarnings) = astGrepTask.Result;
        var (semgrepFindings, semgrepStatus, semgrepWarnings) = semgrepTask.Result;

        var allFindings = astFindings
            .Concat(semgrepFindings)
            .OrderBy(f => SeverityRank(f.Severity))
            .ThenBy(f => f.FilePath, StringComparer.Ordinal)
            .ThenBy(f => f.Line)
            .ToList();

        var allWarnings = astWarnings.Concat(semgrepWarnings).ToList();
        return new DeterministicAuditReport(allFindings, astStatus, semgrepStatus, astTexts, allWarnings);
    }

    public static IReadOnlyList<StaticFinding> ParseSemgrepJson(string json, string targetRepoRoot)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var findings = new List<StaticFinding>();
            foreach (var item in results.EnumerateArray())
            {
                var rawPath = item.TryGetProperty("path", out var pathProp) ? pathProp.GetString() ?? string.Empty : string.Empty;
                var relPath = NormalizeFindingPath(rawPath, targetRepoRoot);

                var line = 0;
                if (item.TryGetProperty("start", out var startProp)
                    && startProp.TryGetProperty("line", out var lineProp)
                    && lineProp.TryGetInt32(out var parsedLine))
                {
                    line = parsedLine;
                }

                var ruleId = item.TryGetProperty("check_id", out var ruleProp)
                    ? ruleProp.GetString() ?? "semgrep-rule"
                    : "semgrep-rule";

                var severity = "WARNING";
                var message = string.Empty;
                if (item.TryGetProperty("extra", out var extraProp))
                {
                    if (extraProp.TryGetProperty("severity", out var sevProp) && !string.IsNullOrWhiteSpace(sevProp.GetString()))
                    {
                        severity = sevProp.GetString()!.ToUpperInvariant();
                    }

                    if (extraProp.TryGetProperty("message", out var msgProp))
                    {
                        message = msgProp.GetString() ?? string.Empty;
                    }
                }

                findings.Add(new StaticFinding(relPath, line, severity, ruleId, message, "semgrep"));
            }

            return findings
                .OrderBy(f => SeverityRank(f.Severity))
                .ThenBy(f => f.FilePath, StringComparer.Ordinal)
                .ThenBy(f => f.Line)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string FormatMarkdown(DeterministicAuditReport report, int maxFindings = 50)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"- **`ast-grep`:** {report.AstGrepStatus}");
        sb.AppendLine($"- **`semgrep`:** {report.SemgrepStatus}");
        sb.AppendLine($"- **Total Findings:** `{report.Findings.Count}`");

        if (report.Warnings.Count > 0)
        {
            sb.AppendLine();
            foreach (var warning in report.Warnings)
            {
                sb.AppendLine($"- _Warning:_ {warning}");
            }
        }

        if (report.Findings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("| File:Line | Severity | Rule | Message |");
            sb.AppendLine("| :--- | :--- | :--- | :--- |");

            var capped = report.Findings.Take(maxFindings);
            foreach (var finding in capped)
            {
                var location = finding.Line > 0 ? $"{finding.FilePath}:{finding.Line}" : finding.FilePath;
                sb.AppendLine(
                    $"| `{EscapeCell(location)}` | `{EscapeCell(finding.Severity)}` | `{EscapeCell(finding.RuleId)}` | {EscapeCell(finding.Message)} |");
            }

            if (report.Findings.Count > maxFindings)
            {
                sb.AppendLine();
                sb.AppendLine($"_Showing top {maxFindings} of {report.Findings.Count} findings ordered by severity._");
            }
        }
        else if (report.AstGrepTextOutputs.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("_No deterministic static or AST findings reported._");
        }

        if (report.AstGrepTextOutputs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### AST-Grep Match Output (`output_format=text`)");
            sb.AppendLine("```text");
            foreach (var snippet in report.AstGrepTextOutputs.Take(10))
            {
                sb.AppendLine(snippet.TrimEnd());
            }
            sb.AppendLine("```");
        }

        return sb.ToString();
    }

    private async Task<(List<StaticFinding> Findings, List<string> TextOutputs, string Status, List<string> Warnings)> RunAstGrepAsync(
        string targetRepoRoot,
        IReadOnlyList<string> scanTargets,
        CancellationToken cancellationToken)
    {
        var ruleFiles = GetBundledRuleFiles();
        var findings = new List<StaticFinding>();
        var texts = new List<string>();
        var warnings = new List<string>();

        if (ruleFiles.Count == 0)
        {
            return (findings, texts, "Skipped (no YAML rules found in rules/ast-grep)", warnings);
        }

        // 1. Prefer ast-grep-mcp with output_format="text" when configured & executable exists
        var mcpAvailable = _options.EnableDownstreamMcps
                           && _cliRunner.ResolveExecutableOnPath(_options.AstGrepMcpCommand) is not null;
        if (mcpAvailable)
        {
            var mcpSucceededAny = false;
            var targetDir = scanTargets.Count == 1 ? scanTargets[0] : targetRepoRoot;

            foreach (var rulePath in ruleFiles)
            {
                var yaml = await File.ReadAllTextAsync(rulePath, cancellationToken).ConfigureAwait(false);
                var result = await _downstreamManager.CallToolAsync(
                    DownstreamServerKind.AstGrep,
                    targetRepoRoot,
                    ["find_code_by_rule", "find_code"],
                    new Dictionary<string, object?>
                    {
                        ["yaml"] = yaml,
                        ["rule"] = yaml,
                        ["directory"] = targetDir,
                        ["project_folder"] = targetDir,
                        ["output_format"] = "text",
                        ["max_results"] = 25
                    },
                    cancellationToken).ConfigureAwait(false);

                if (result.Success)
                {
                    mcpSucceededAny = true;
                    if (!string.IsNullOrWhiteSpace(result.Output)
                        && !result.Output.Contains("No matches", StringComparison.OrdinalIgnoreCase))
                    {
                        texts.Add($"[{Path.GetFileName(rulePath)}]\n{result.Output.Trim()}");
                    }
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(result.Warning))
                    {
                        _logger.LogWarning("ast-grep-mcp failed ({Warning}); checking local ast-grep CLI fallback.", result.Warning);
                    }
                    break;
                }
            }

            if (mcpSucceededAny)
            {
                return (findings, texts, $"OK via ast-grep-mcp ({ruleFiles.Count} rules)", warnings);
            }
        }

        // 2. Fallback to local ast-grep / sg CLI
        var cliExe = _cliRunner.ResolveExecutableOnPath(_options.AstGrepCliCommand)
                     ?? _cliRunner.ResolveExecutableOnPath("sg");
        if (cliExe is null)
        {
            _logger.LogWarning("Neither ast-grep-mcp nor local ast-grep/sg CLI is available; skipping AST rules.");
            return (findings, texts, "Unavailable (ast-grep-mcp & ast-grep/sg CLI not found — skipped cleanly)", warnings);
        }

        var timeout = TimeSpan.FromSeconds(Math.Min(_options.TimeoutSeconds, 45));
        var mergedEnv = EnvFileLoader.BuildMergedEnvironment(_options.ServerBaseDirectory);

        foreach (var rulePath in ruleFiles)
        {
            var args = new List<string> { "scan", "--rule", rulePath, "--json=compact" };
            args.AddRange(scanTargets);

            var cliResult = await _cliRunner.RunAsync(
                cliExe,
                args,
                targetRepoRoot,
                mergedEnv,
                timeout,
                cancellationToken).ConfigureAwait(false);

            if (cliResult.Success && !string.IsNullOrWhiteSpace(cliResult.StandardOutput))
            {
                ParseAstGrepCliJson(cliResult.StandardOutput, Path.GetFileNameWithoutExtension(rulePath), targetRepoRoot, findings);
            }
            else if (!cliResult.Success && !string.IsNullOrWhiteSpace(cliResult.StandardError))
            {
                warnings.Add($"ast-grep CLI ({Path.GetFileName(rulePath)}): {cliResult.StandardError.Trim()}");
            }
        }

        return (findings, texts, $"OK via local CLI ({ruleFiles.Count} rules)", warnings);
    }

    private async Task<(List<StaticFinding> Findings, string Status, List<string> Warnings)> RunSemgrepAsync(
        string targetRepoRoot,
        IReadOnlyList<string> scanTargets,
        CancellationToken cancellationToken)
    {
        var findings = new List<StaticFinding>();
        var warnings = new List<string>();

        if (!string.IsNullOrWhiteSpace(_options.SemgrepMcpCommand) && _options.EnableDownstreamMcps)
        {
            var mcpResult = await _downstreamManager.CallToolAsync(
                DownstreamServerKind.Semgrep,
                targetRepoRoot,
                ["semgrep_scan", "scan"],
                new Dictionary<string, object?>
                {
                    ["code_files"] = scanTargets.Select(t => new Dictionary<string, object?> { ["path"] = t }).ToArray(),
                    ["config"] = "auto"
                },
                cancellationToken).ConfigureAwait(false);

            if (mcpResult.Success)
            {
                var parsed = ParseSemgrepJson(mcpResult.Output, targetRepoRoot);
                findings.AddRange(parsed);
                return (findings, $"OK via semgrep-mcp ({parsed.Count} findings)", warnings);
            }

            if (!string.IsNullOrWhiteSpace(mcpResult.Warning))
            {
                _logger.LogWarning("semgrep-mcp failed ({Warning}); falling back to local semgrep CLI.", mcpResult.Warning);
            }
        }

        var semgrepExe = _cliRunner.ResolveExecutableOnPath(_options.SemgrepCommand);
        if (semgrepExe is null)
        {
            _logger.LogWarning("semgrep binary not found on PATH; skipping Semgrep static scan.");
            return (findings, "Unavailable (semgrep CLI not found — skipped cleanly)", warnings);
        }

        var args = new List<string> { "scan", "--config", "auto", "--quiet", "--json" };
        args.AddRange(scanTargets);

        var timeout = TimeSpan.FromSeconds(Math.Min(_options.TimeoutSeconds, 60));
        var mergedEnv = EnvFileLoader.BuildMergedEnvironment(_options.ServerBaseDirectory);

        // Run raw (no RTK wrapper) because we parse strict JSON output.
        var cliResult = await _cliRunner.RunAsync(
            semgrepExe,
            args,
            targetRepoRoot,
            mergedEnv,
            timeout,
            cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(cliResult.StandardOutput))
        {
            var parsed = ParseSemgrepJson(cliResult.StandardOutput, targetRepoRoot);
            findings.AddRange(parsed);
            return (findings, $"OK via local CLI ({parsed.Count} findings)", warnings);
        }

        if (!cliResult.Success)
        {
            var detail = string.IsNullOrWhiteSpace(cliResult.StandardError)
                ? $"semgrep exited with code {cliResult.ExitCode}."
                : cliResult.StandardError.Trim();
            warnings.Add($"Semgrep skipped: {detail}");
            _logger.LogWarning("Semgrep execution failed: {Detail}", detail);
            return (findings, "Warning (semgrep scan failed — skipped cleanly)", warnings);
        }

        return (findings, "OK via local CLI (0 findings)", warnings);
    }

    private IReadOnlyList<string> GetBundledRuleFiles()
    {
        var rulesDir = Path.Combine(_options.ServerBaseDirectory, "rules", "ast-grep");
        if (!Directory.Exists(rulesDir))
        {
            return [];
        }

        return Directory.EnumerateFiles(rulesDir, "*.y*ml", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<string> ResolveScanTargets(
        string targetRepoRoot,
        IReadOnlyList<string>? scopedRelativeFiles,
        string? focusSubpath)
    {
        if (scopedRelativeFiles is not null)
        {
            var targets = new List<string>();
            foreach (var rel in scopedRelativeFiles)
            {
                try
                {
                    var full = CoordinatorOptions.ResolveSafeSubpath(targetRepoRoot, rel, nameof(scopedRelativeFiles));
                    if (File.Exists(full))
                    {
                        targets.Add(full);
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip unsafe path entries defensively.
                }
            }

            return targets;
        }

        if (!string.IsNullOrWhiteSpace(focusSubpath))
        {
            var safeFocus = CoordinatorOptions.ResolveSafeSubpath(targetRepoRoot, focusSubpath, nameof(focusSubpath));
            if (Directory.Exists(safeFocus) || File.Exists(safeFocus))
            {
                return [safeFocus];
            }
        }

        return [targetRepoRoot];
    }

    private static void ParseAstGrepCliJson(
        string json,
        string fallbackRuleId,
        string targetRepoRoot,
        List<StaticFinding> destination)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var file = item.TryGetProperty("file", out var fProp) ? fProp.GetString() ?? string.Empty : string.Empty;
                var ruleId = item.TryGetProperty("ruleId", out var rProp) ? rProp.GetString() ?? fallbackRuleId : fallbackRuleId;
                var severity = item.TryGetProperty("severity", out var sProp) ? (sProp.GetString() ?? "WARNING").ToUpperInvariant() : "WARNING";
                var message = item.TryGetProperty("message", out var mProp) ? mProp.GetString() ?? string.Empty : string.Empty;

                var line = 0;
                if (item.TryGetProperty("range", out var range)
                    && range.TryGetProperty("start", out var start)
                    && start.TryGetProperty("line", out var lineProp)
                    && lineProp.TryGetInt32(out var zeroBased))
                {
                    line = zeroBased + 1;
                }

                destination.Add(new StaticFinding(
                    NormalizeFindingPath(file, targetRepoRoot),
                    line,
                    severity,
                    ruleId,
                    message,
                    "ast-grep"));
            }
        }
        catch (JsonException)
        {
            // Ignore malformed CLI output.
        }
    }

    private static string NormalizeFindingPath(string rawPath, string targetRepoRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return "(unknown)";
        }

        if (Path.IsPathRooted(rawPath))
        {
            try
            {
                return CoordinatorOptions.GetRelativeUnixPath(targetRepoRoot, rawPath);
            }
            catch
            {
                return rawPath;
            }
        }

        return rawPath.Replace('\\', '/');
    }

    private static int SeverityRank(string severity) => severity.ToUpperInvariant() switch
    {
        "ERROR" or "CRITICAL" or "HIGH" => 0,
        "WARNING" or "MEDIUM" => 1,
        "INFO" or "LOW" => 2,
        _ => 3
    };

    private static string EscapeCell(string text) =>
        text.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
}
