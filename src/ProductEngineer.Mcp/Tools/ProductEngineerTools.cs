using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using ProductEngineer.Mcp.Analyzers;
using ProductEngineer.Mcp.Caching;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Compression;
using ProductEngineer.Mcp.Configuration;
using ProductEngineer.Mcp.Prompts;
using ProductEngineer.Mcp.Telemetry;

namespace ProductEngineer.Mcp.Tools;

/// <summary>
/// High-level 5-tool MCP facade coordinating Git-SHA caching, RTK CLI compression,
/// tiered code intelligence (codebase-memory-mcp -> Serena -> Repomix), deterministic pre-auditors
/// (ast-grep + Semgrep), Context7 + Task Master planning, Headroom compression, and Bifrost routing.
/// </summary>
[McpServerToolType]
public sealed class ProductEngineerTools
{
    private static readonly string[] CodebaseMemoryAliases = ["get_architecture", "get_graph", "index_repository", "list_projects"];
    private static readonly string[] RepomixPackToolAliases = ["pack_codebase", "pack_local_codebase"];
    private static readonly string[] SerenaSymbolAliases = ["get_symbols_overview", "list_dir"];
    private static readonly string[] SerenaDirAliases = ["list_dir"];
    private static readonly string[] Context7ResolveAliases = ["resolve-library-id", "resolve_library_id"];
    private static readonly string[] Context7DocsAliases = ["query-docs", "get-library-docs", "query_docs"];
    private static readonly string[] TaskMasterResearchAliases = ["research"];
    private static readonly string[] TaskMasterParsePrdAliases = ["parse_prd"];
    private static readonly string[] TaskMasterComplexityAliases = ["analyze_project_complexity"];

    private static readonly string[] BroadGapKeywords =
    [
        "architecture", "strategy", "roadmap", "competitor", "migration",
        "scalability", "security", "compliance", "benchmark", "workflow"
    ];

    private readonly CoordinatorOptions _options;
    private readonly TransportOptions _transportOptions;
    private readonly WorkspaceResolver _workspaceResolver;
    private readonly IDownstreamMcpManager _downstreamManager;
    private readonly ICliProcessRunner _cliRunner;
    private readonly RtkCommandWrapper _rtkWrapper;
    private readonly GitFingerprintService _fingerprintService;
    private readonly AuditStateStore _stateStore;
    private readonly DeterministicAuditService _deterministicAudit;
    private readonly PayloadCompressor _payloadCompressor;
    private readonly GatewayRoutingConfigurator _gatewayRouting;
    private readonly BmadPrompts _bmadPrompts;
    private readonly ILogger<ProductEngineerTools> _logger;

    public ProductEngineerTools(
        CoordinatorOptions options,
        TransportOptions transportOptions,
        WorkspaceResolver workspaceResolver,
        IDownstreamMcpManager downstreamManager,
        ICliProcessRunner cliRunner,
        RtkCommandWrapper rtkWrapper,
        GitFingerprintService fingerprintService,
        AuditStateStore stateStore,
        DeterministicAuditService deterministicAudit,
        PayloadCompressor payloadCompressor,
        GatewayRoutingConfigurator gatewayRouting,
        BmadPrompts bmadPrompts,
        ILogger<ProductEngineerTools> logger)
    {
        _options = options;
        _transportOptions = transportOptions;
        _workspaceResolver = workspaceResolver;
        _downstreamManager = downstreamManager;
        _cliRunner = cliRunner;
        _rtkWrapper = rtkWrapper;
        _fingerprintService = fingerprintService;
        _stateStore = stateStore;
        _deterministicAudit = deterministicAudit;
        _payloadCompressor = payloadCompressor;
        _gatewayRouting = gatewayRouting;
        _bmadPrompts = bmadPrompts;
        _logger = logger;
    }

    [McpServerTool(Name = "check_health")]
    [Description("Checks local CLI prerequisites, active transport, workspace/external-cache paths, optimization layer availability (Git-SHA cache, RTK, codebase-memory-mcp, ast-grep, semgrep, Context7, Headroom, Bifrost), and optionally probes downstream MCP servers.")]
    public async Task<string> CheckHealthAsync(
        [Description("Optional target repository root path. Defaults to MCP roots/list, TARGET_REPO_ROOT, or current working directory.")] string? repoPath = null,
        [Description("When true, initializes downstream MCP servers to verify discovered tools.")] bool probeDownstreamMcps = false,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var metrics = new ExecutionMetrics("check_health") { ActiveTier = "diagnostics" };

        var workspace = await _workspaceResolver.ResolveAsync(repoPath, outputDir: null, mcpServer, cancellationToken)
            .ConfigureAwait(false);
        var targetRepoRoot = workspace.TargetRepoRoot;
        var outputDir = workspace.EffectiveOutputDir;

        var gitPath = _cliRunner.ResolveExecutableOnPath("git");
        var npxPath = _cliRunner.ResolveExecutableOnPath("npx");
        var uvxPath = _cliRunner.ResolveExecutableOnPath("uvx");
        var prAgentPath = _cliRunner.ResolveExecutableOnPath(_options.PrAgentCommand);
        var codebaseMemPath = _cliRunner.ResolveExecutableOnPath(_options.CodebaseMemoryCommand);
        var astGrepCliPath = _cliRunner.ResolveExecutableOnPath(_options.AstGrepCliCommand)
                             ?? _cliRunner.ResolveExecutableOnPath("sg");
        var astGrepMcpPath = _cliRunner.ResolveExecutableOnPath(_options.AstGrepMcpCommand);
        var semgrepCliPath = _cliRunner.ResolveExecutableOnPath(_options.SemgrepCommand);
        var context7Path = _cliRunner.ResolveExecutableOnPath(_options.Context7Command);
        var bundledRuleCount = _deterministicAudit.CountBundledAstGrepRules();

        var hasBmad = Directory.Exists(Path.Combine(targetRepoRoot, ".bmad"));
        var hasSquad = Directory.Exists(Path.Combine(targetRepoRoot, ".squad"));
        var hasSerenaMemories = Directory.Exists(Path.Combine(targetRepoRoot, ".serena", "memories"));
        var hasServerEnv = File.Exists(Path.Combine(_options.ServerBaseDirectory, ".env"));
        var userEnvPath = EnvFileLoader.GetDefaultUserEnvPath();
        var hasUserEnv = !string.IsNullOrWhiteSpace(userEnvPath) && File.Exists(userEnvPath);
        var hasStateCache = File.Exists(Path.Combine(outputDir, AuditStateStore.StateFileName));

        var sb = new StringBuilder();
        sb.AppendLine("# ProductEngineer.Mcp Health Report");
        sb.AppendLine();
        sb.AppendLine("## Target & Configuration");
        sb.AppendLine($"- **Transport:** `{_transportOptions.TransportName}`" +
                      (_transportOptions.Mode == McpTransportMode.Http
                          ? $" (`{_transportOptions.ListenUrl}{_transportOptions.Path}`)"
                          : string.Empty));
        sb.AppendLine($"- **Target Repo Root:** `{targetRepoRoot}` (source: `{workspace.ResolutionSource}`)");
        sb.AppendLine($"- **Workspace Hash:** `{workspace.WorkspaceHash}`");
        sb.AppendLine($"- **External Cache Directory:** `{workspace.ExternalCacheDir}`");
        sb.AppendLine($"- **Active Artifact Directory:** `{outputDir}`");
        sb.AppendLine($"- **Timeout (seconds):** `{_options.TimeoutSeconds}`");
        sb.AppendLine($"- **Max Inline Chars:** `{_options.MaxInlineResponseChars:N0}`");
        sb.AppendLine($"- **`.bmad/` Present:** `{hasBmad}`");
        sb.AppendLine($"- **`.squad/` Present:** `{hasSquad}`");
        sb.AppendLine($"- **`.serena/memories/` Present:** `{hasSerenaMemories}`");
        sb.AppendLine($"- **`.state.json` Cache Present:** `{hasStateCache}`");
        sb.AppendLine($"- **User Config `.env` Present:** `{hasUserEnv}`");
        sb.AppendLine($"- **Server `.env` Present:** `{hasServerEnv}`");
        sb.AppendLine();
        sb.AppendLine("## Local CLI Prerequisites");
        sb.AppendLine("| Binary | Status | Resolved Path | Role |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");
        sb.AppendLine($"| `git` | {(gitPath is not null ? "OK" : "MISSING")} | `{gitPath ?? "not found"}` | Git SHA cache, log, diff & fallback review |");
        sb.AppendLine($"| `npx` | {(npxPath is not null ? "OK" : "MISSING")} | `{npxPath ?? "not found"}` | Repomix, Task Master & Context7 MCP |");
        sb.AppendLine($"| `uvx` | {(uvxPath is not null ? "OK" : "MISSING")} | `{uvxPath ?? "not found"}` | Serena & ast-grep MCP |");
        sb.AppendLine($"| `{_options.PrAgentCommand}` | {(prAgentPath is not null ? "OK" : "OPTIONAL (MISSING)")} | `{prAgentPath ?? "not found — git diff rubric fallback active"}` | Local PR review |");
        sb.AppendLine();
        sb.AppendLine("## Optimization Layers Status");
        sb.AppendLine("| Layer | Component | Status | Configuration / Fallback |");
        sb.AppendLine("| :--- | :--- | :--- | :--- |");
        sb.AppendLine($"| Layer 1 | Git-SHA Cache & Delta Engine | ACTIVE | Delta threshold `{_options.IncrementalDeltaFileThreshold}` files; state `{AuditStateStore.StateFileName}` |");
        sb.AppendLine($"| Layer 2 | RTK CLI Compression (`rtk`) | {(_options.EnableRtkCompression ? (_rtkWrapper.IsAvailable ? "ACTIVE" : "FALLBACK (RAW)") : "DISABLED")} | `{_rtkWrapper.ResolvedBinaryPath ?? "rtk not found — raw CLI active"}` |");
        sb.AppendLine($"| Layer 3 | Tier 1 Graph (`{_options.CodebaseMemoryCommand}`) | {(codebaseMemPath is not null ? "AVAILABLE" : "FALLBACK (TIER 2)")} | `{codebaseMemPath ?? "not found — escalates to Serena"}` |");
        sb.AppendLine($"| Layer 3 | Background Pre-Warm | {(_options.EnableBackgroundPrewarm ? "ENABLED" : "DISABLED")} | `ENABLE_BACKGROUND_PREWARM={_options.EnableBackgroundPrewarm}` |");
        sb.AppendLine($"| Layer 4 | AST Pre-Auditor (`ast-grep`) | {(astGrepMcpPath is not null || astGrepCliPath is not null ? "AVAILABLE" : "FALLBACK (SKIP)")} | MCP=`{astGrepMcpPath ?? "none"}`, CLI=`{astGrepCliPath ?? "none"}`, bundled rules=`{bundledRuleCount}` |");
        sb.AppendLine($"| Layer 4 | Static Pre-Auditor (`semgrep`) | {(semgrepCliPath is not null || !string.IsNullOrWhiteSpace(_options.SemgrepMcpCommand) ? "AVAILABLE" : "FALLBACK (SKIP)")} | CLI=`{semgrepCliPath ?? "none"}`, MCP=`{_options.SemgrepMcpCommand ?? "none"}` |");
        sb.AppendLine($"| Layer 5 | Fast-Path Docs (`Context7`) | {(context7Path is not null ? "AVAILABLE" : "FALLBACK (TASKMASTER)")} | `{context7Path ?? "not found"}` (`{_options.Context7Command}`) |");
        sb.AppendLine($"| Layer 5 | Payload Compression (`Headroom`) | {(_options.EnableHeadroomCompression && !string.IsNullOrWhiteSpace(_options.HeadroomMcpCommand) ? "ACTIVE + NATIVE" : "NATIVE FALLBACK")} | Threshold `{_options.HeadroomMinChars:N0}` chars; cap `{_options.MaxInlineResponseChars:N0}` chars |");
        sb.AppendLine($"| Layer 6 | AI Gateway (`Bifrost`) | {(!string.IsNullOrWhiteSpace(_options.BifrostGatewayUrl) ? "CONFIGURED" : "DIRECT")} | `{_options.BifrostGatewayUrl ?? "not set"}` (Headroom proxy=`{_options.HeadroomProxyUrl ?? "not set"}`) |");

        if (probeDownstreamMcps)
        {
            sb.AppendLine();
            sb.AppendLine("## Downstream MCP Probes");
            var probes = await Task.WhenAll(
                _downstreamManager.ProbeServerAsync(DownstreamServerKind.CodebaseMemory, targetRepoRoot, cancellationToken),
                _downstreamManager.ProbeServerAsync(DownstreamServerKind.Serena, targetRepoRoot, cancellationToken),
                _downstreamManager.ProbeServerAsync(DownstreamServerKind.Repomix, targetRepoRoot, cancellationToken),
                _downstreamManager.ProbeServerAsync(DownstreamServerKind.TaskMaster, targetRepoRoot, cancellationToken),
                _downstreamManager.ProbeServerAsync(DownstreamServerKind.AstGrep, targetRepoRoot, cancellationToken),
                _downstreamManager.ProbeServerAsync(DownstreamServerKind.Context7, targetRepoRoot, cancellationToken)
            ).ConfigureAwait(false);

            sb.AppendLine("| Server | Status | Tool Count | Details |");
            sb.AppendLine("| :--- | :--- | :--- | :--- |");
            foreach (var probe in probes)
            {
                var status = probe.Available ? "OK" : "UNAVAILABLE";
                var detail = probe.Available
                    ? string.Join(", ", probe.ToolNames.Take(8)) + (probe.ToolNames.Count > 8 ? ", ..." : string.Empty)
                    : probe.Error ?? "Unknown error";
                sb.AppendLine($"| `{probe.Server}` | {status} | {probe.ToolCount} | {EscapeMarkdownCell(detail)} |");
            }
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("_Downstream MCP probes skipped (`probeDownstreamMcps=false`). Pass `probeDownstreamMcps: true` to test live MCP startup._");
        }

        var output = sb.ToString();
        metrics.RawChars = output.Length;
        metrics.CompactedChars = output.Length;
        metrics.LogSummary(_logger);
        return output;
    }

    [McpServerTool(Name = "audit_architecture")]
    [Description("Runs Git-SHA cache check, deterministic pre-auditors (ast-grep + semgrep), and tiered code intelligence (codebase-memory-mcp -> Serena -> Repomix); writes architecture_map.md to external workspace cache by default (or explicit outputDir).")]
    public async Task<string> AuditArchitectureAsync(
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("Optional subdirectory inside target repository to scope the audit.")] string? focusSubpath = null,
        [Description("Optional output directory relative to target repository root. Omit to use external user cache (zero repo footprint).")] string? outputDir = null,
        [Description("Escalation depth: 'auto' (Tier 1 graph + delta), 'deep' (adds Serena LSP), or 'full' (adds Repomix compressed pack).")] string auditDepth = "auto",
        [Description("When true, bypasses the Git-SHA cache and recomputes the architecture map.")] bool forceRefresh = false,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var metrics = new ExecutionMetrics("audit_architecture");
        var normalizedDepth = NormalizeAuditDepth(auditDepth);

        var workspace = await _workspaceResolver.ResolveAsync(repoPath, outputDir, mcpServer, cancellationToken)
            .ConfigureAwait(false);
        var targetRepoRoot = workspace.TargetRepoRoot;
        var resolvedOutputDir = workspace.EffectiveOutputDir;

        var scanDirectory = CoordinatorOptions.ResolveSafeSubpath(targetRepoRoot, focusSubpath, nameof(focusSubpath));
        if (!Directory.Exists(scanDirectory) && !File.Exists(scanDirectory))
        {
            throw new DirectoryNotFoundException($"Focus subpath does not exist inside target repository: '{scanDirectory}'.");
        }

        var relativeFocus = CoordinatorOptions.GetRelativeUnixPath(targetRepoRoot, scanDirectory);
        var relativeOutputDir = workspace.IsExternalCache
            ? null
            : CoordinatorOptions.GetRelativeUnixPath(targetRepoRoot, resolvedOutputDir);
        var artifactPath = Path.Combine(resolvedOutputDir, "architecture_map.md");

        await _workspaceResolver.WriteWorkspaceMetadataAsync(workspace, cancellationToken).ConfigureAwait(false);

        var wsLock = _workspaceResolver.GetWorkspaceLock(workspace.WorkspaceHash);
        await wsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Layer 1: Fingerprint check + fast-path cache short-circuit
            var fpSw = Stopwatch.StartNew();
            var configHash = _options.ComputeAnalyzerConfigHash();
            var fingerprint = await _fingerprintService.ComputeAsync(
                targetRepoRoot,
                relativeFocus,
                normalizedDepth,
                configHash,
                relativeOutputDir,
                cancellationToken).ConfigureAwait(false);
            var priorState = await _stateStore.LoadAsync(resolvedOutputDir, cancellationToken).ConfigureAwait(false);
            fpSw.Stop();
            metrics.RecordPhase("fingerprint", fpSw.ElapsedMilliseconds);

            if (!forceRefresh
                && priorState is not null
                && string.Equals(priorState.LastFingerprint, fingerprint.Fingerprint, StringComparison.Ordinal)
                && File.Exists(artifactPath)
                && !string.IsNullOrWhiteSpace(priorState.CachedExecutiveSummary))
            {
                metrics.CacheHit = true;
                metrics.ActiveTier = string.IsNullOrWhiteSpace(priorState.ActiveTier) ? "cache" : priorState.ActiveTier;
                var hitText =
                    $"[CACHE HIT] Architecture map is up to date (commit `{fingerprint.ShortCommitSha}`, fingerprint `{fingerprint.Fingerprint[..12]}`, cached at `{priorState.LastAuditUtc:yyyy-MM-dd HH:mm:ss}Z`).\n\n{priorState.CachedExecutiveSummary}";
                metrics.RawChars = hitText.Length;
                metrics.CompactedChars = hitText.Length;
                metrics.LogSummary(_logger);
                return hitText;
            }

            // Delta calculation when HEAD moved since last audit
            var deltaFiles = await _fingerprintService.ComputeDeltaFilesAsync(
                targetRepoRoot,
                priorState?.LastAuditedCommitSha,
                fingerprint.CommitSha,
                fingerprint.UncommittedFiles,
                relativeOutputDir,
                cancellationToken).ConfigureAwait(false);

            var isDeltaMode = normalizedDepth == "auto"
                              && priorState is not null
                              && !string.IsNullOrWhiteSpace(priorState.LastAuditedCommitSha)
                              && !string.Equals(priorState.LastAuditedCommitSha, fingerprint.CommitSha, StringComparison.OrdinalIgnoreCase)
                              && deltaFiles.Count > 0
                              && deltaFiles.Count < _options.IncrementalDeltaFileThreshold;

            // Layer 3 (Tier 1) + Layer 4 (Deterministic scanners) + Git context concurrently
            var tier1Sw = Stopwatch.StartNew();
            var tier1Task = _downstreamManager.CallToolAsync(
                DownstreamServerKind.CodebaseMemory,
                targetRepoRoot,
                CodebaseMemoryAliases,
                new Dictionary<string, object?>
                {
                    ["repo_path"] = targetRepoRoot,
                    ["path"] = targetRepoRoot,
                    ["directory"] = scanDirectory
                },
                cancellationToken);

            var staticSw = Stopwatch.StartNew();
            var staticTask = _deterministicAudit.ScanAsync(
                targetRepoRoot,
                isDeltaMode ? deltaFiles : null,
                isDeltaMode ? null : focusSubpath,
                cancellationToken);

            var gitTask = CollectGitContextAsync(targetRepoRoot, relativeFocus, metrics, cancellationToken);

            await Task.WhenAll(tier1Task, staticTask, gitTask).ConfigureAwait(false);
            tier1Sw.Stop();
            staticSw.Stop();

            var tier1 = tier1Task.Result;
            var staticReport = staticTask.Result;
            var gitContext = gitTask.Result;
            metrics.RecordPhase("tier1_and_static", Math.Max(tier1Sw.ElapsedMilliseconds, staticSw.ElapsedMilliseconds));

            // Layer 3 (Tier 2): Serena LSP when deep/full, focusSubpath provided, or Tier 1 failed/unavailable
            var hasExplicitFocus = !string.IsNullOrWhiteSpace(focusSubpath);
            var runTier2 = normalizedDepth is "deep" or "full" || hasExplicitFocus || !tier1.Success;

            DownstreamToolCallResult? serena = null;
            if (runTier2)
            {
                var tier2Sw = Stopwatch.StartNew();
                var serenaTarget = isDeltaMode && deltaFiles.Count == 1 ? deltaFiles[0] : relativeFocus;
                serena = await CollectSerenaOverviewAsync(targetRepoRoot, serenaTarget, cancellationToken).ConfigureAwait(false);
                tier2Sw.Stop();
                metrics.RecordPhase("serena", tier2Sw.ElapsedMilliseconds);
                if (!serena.Success && !string.IsNullOrWhiteSpace(serena.Warning))
                {
                    metrics.RecordFallback($"Serena: {serena.Warning}");
                }
            }

            // Layer 3 (Tier 3): Repomix ONLY when auditDepth == "full" OR focusSubpath is explicitly provided
            var runTier3 = normalizedDepth == "full" || hasExplicitFocus;
            DownstreamToolCallResult? repomix = null;
            if (runTier3)
            {
                var tier3Sw = Stopwatch.StartNew();
                repomix = await _downstreamManager.CallToolAsync(
                    DownstreamServerKind.Repomix,
                    targetRepoRoot,
                    RepomixPackToolAliases,
                    new Dictionary<string, object?>
                    {
                        ["directory"] = scanDirectory,
                        ["compress"] = true
                    },
                    cancellationToken).ConfigureAwait(false);
                tier3Sw.Stop();
                metrics.RecordPhase("repomix", tier3Sw.ElapsedMilliseconds);
                if (!repomix.Success && !string.IsNullOrWhiteSpace(repomix.Warning))
                {
                    metrics.RecordFallback($"Repomix: {repomix.Warning}");
                }
            }

            if (!tier1.Success && !string.IsNullOrWhiteSpace(tier1.Warning))
            {
                metrics.RecordFallback($"CodebaseMemory: {tier1.Warning}");
            }

            metrics.ActiveTier = DetermineActiveTier(tier1, serena, repomix, isDeltaMode);

            var memories = ReadSerenaMemories(targetRepoRoot);
            var warnings = new List<string>();
            if (!tier1.Success && !string.IsNullOrWhiteSpace(tier1.Warning))
            {
                warnings.Add($"Tier 1 (codebase-memory-mcp): {tier1.Warning}");
            }

            if (serena is { Success: false } && !string.IsNullOrWhiteSpace(serena.Warning))
            {
                warnings.Add($"Tier 2 (Serena): {serena.Warning}");
            }

            if (repomix is { Success: false } && !string.IsNullOrWhiteSpace(repomix.Warning))
            {
                warnings.Add($"Tier 3 (Repomix): {repomix.Warning}");
            }

            var report = new StringBuilder();
            report.AppendLine("# Architecture & Codebase Map");
            report.AppendLine();
            report.AppendLine($"- **Generated (UTC):** `{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z`");
            report.AppendLine($"- **Target Repository:** `{targetRepoRoot}`");
            report.AppendLine($"- **Workspace Hash:** `{workspace.WorkspaceHash}`");
            report.AppendLine($"- **Commit SHA:** `{fingerprint.ShortCommitSha}` (`{fingerprint.CommitSha}`)");
            report.AppendLine($"- **Focus Subpath:** `{relativeFocus}`");
            report.AppendLine($"- **Audit Depth / Active Tier:** `{normalizedDepth}` -> `{metrics.ActiveTier}`");
            report.AppendLine();

            if (warnings.Count > 0)
            {
                report.AppendLine("## Warnings (Partial-Failure Resilience)");
                foreach (var warning in warnings)
                {
                    report.AppendLine($"- {warning}");
                }
                report.AppendLine();
            }

            if (deltaFiles.Count > 0 && priorState is not null && !string.IsNullOrWhiteSpace(priorState.LastAuditedCommitSha))
            {
                var priorShort = priorState.LastAuditedCommitSha.Length >= 7
                    ? priorState.LastAuditedCommitSha[..7]
                    : priorState.LastAuditedCommitSha;
                report.AppendLine($"## Incremental Delta Since `{priorShort}`");
                report.AppendLine($"- **Delta Mode Active:** `{isDeltaMode}` (`{deltaFiles.Count}` changed file(s), threshold `{_options.IncrementalDeltaFileThreshold}`)");
                foreach (var df in deltaFiles.Take(50))
                {
                    report.AppendLine($"- `{df}`");
                }
                report.AppendLine();
            }

            report.AppendLine("## Recent Git Context & File Stats");
            report.AppendLine(gitContext);
            report.AppendLine();

            report.AppendLine("## Zero-Cost Static & AST Findings");
            report.AppendLine(DeterministicAuditService.FormatMarkdown(staticReport));
            report.AppendLine();

            report.AppendLine("## Tier 1: Codebase Graph Intelligence (`codebase-memory-mcp`)");
            if (tier1.Success)
            {
                report.AppendLine($"_Resolved tool: `{tier1.ResolvedToolName}`_");
                report.AppendLine();
                report.AppendLine(tier1.Output);
            }
            else
            {
                report.AppendLine($"_Unavailable: {tier1.Warning}_");
            }
            report.AppendLine();

            if (runTier2)
            {
                report.AppendLine("## Tier 2: Serena Symbol & Structure Overview");
                if (serena is { Success: true })
                {
                    report.AppendLine($"_Resolved tool: `{serena.ResolvedToolName}`_");
                    report.AppendLine();
                    report.AppendLine(serena.Output);
                }
                else
                {
                    report.AppendLine($"_Unavailable: {serena?.Warning ?? "Serena skipped"}_");
                }
                report.AppendLine();
            }

            if (!string.IsNullOrWhiteSpace(memories))
            {
                report.AppendLine("## Serena Project Memories (`.serena/memories/`)");
                report.AppendLine(memories);
                report.AppendLine();
            }

            if (runTier3)
            {
                report.AppendLine("## Tier 3: Repomix Compressed Codebase Map");
                if (repomix is { Success: true })
                {
                    report.AppendLine($"_Resolved tool: `{repomix.ResolvedToolName}`_");
                    report.AppendLine();
                    report.AppendLine(repomix.Output);
                }
                else
                {
                    report.AppendLine($"_Unavailable: {repomix?.Warning ?? "Repomix skipped"}_");
                }
                report.AppendLine();
            }

            var summary = new StringBuilder();
            summary.AppendLine("# Architecture Audit Complete");
            summary.AppendLine();
            summary.AppendLine($"- **Saved Artifact:** `{artifactPath}` (resources: `audit://artifacts/architecture_map.md`, `audit://workspaces/{workspace.WorkspaceHash}/artifacts/architecture_map.md`)");
            summary.AppendLine($"- **Commit / Fingerprint:** `{fingerprint.ShortCommitSha}` / `{fingerprint.Fingerprint[..12]}`");
            summary.AppendLine($"- **Active Tier:** `{metrics.ActiveTier}` (`auditDepth={normalizedDepth}`, `deltaMode={isDeltaMode}`)");
            summary.AppendLine($"- **Tier 1 (`codebase-memory-mcp`):** {(tier1.Success ? $"OK (`{tier1.ResolvedToolName}`, {tier1.Output.Length:N0} chars)" : $"Skipped/Fallback ({tier1.Warning})")}");
            summary.AppendLine($"- **Tier 2 (`Serena`):** {(!runTier2 ? "Skipped (Tier 1 sufficient)" : serena is { Success: true } ? $"OK (`{serena.ResolvedToolName}`, {serena.Output.Length:N0} chars)" : $"Warning ({serena?.Warning})")}");
            summary.AppendLine($"- **Tier 3 (`Repomix`):** {(!runTier3 ? "Skipped (auto mode avoids full dump)" : repomix is { Success: true } ? $"OK (`{repomix.ResolvedToolName}`, {repomix.Output.Length:N0} chars)" : $"Warning ({repomix?.Warning})")}");
            summary.AppendLine($"- **Static Findings:** `{staticReport.Findings.Count}` (`ast-grep`: {staticReport.AstGrepStatus}; `semgrep`: {staticReport.SemgrepStatus})");
            summary.AppendLine($"- **Serena Memories:** {(string.IsNullOrWhiteSpace(memories) ? "None found" : "Included")}");
            summary.AppendLine();
            summary.AppendLine("## Consolidated Snapshot");
            summary.AppendLine(report.ToString());

            var compressed = await _payloadCompressor.CompressAsync(
                summary.ToString(),
                targetRepoRoot,
                "architecture_map.md",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            metrics.RawChars = compressed.RawChars;
            metrics.CompactedChars = compressed.CompactedChars;
            metrics.HeadroomUsed = compressed.UsedHeadroom;
            metrics.HeadroomRefId = compressed.HeadroomRefId;

            report.AppendLine(metrics.FormatMarkdownFooter());

            Directory.CreateDirectory(resolvedOutputDir);
            await File.WriteAllTextAsync(artifactPath, report.ToString(), cancellationToken).ConfigureAwait(false);

            var newState = new AuditState
            {
                LastFingerprint = fingerprint.Fingerprint,
                LastAuditedCommitSha = fingerprint.CommitSha,
                LastAuditUtc = DateTimeOffset.UtcNow,
                SavedArtifactPath = artifactPath,
                CachedExecutiveSummary = compressed.Content,
                AuditDepth = normalizedDepth,
                ActiveTier = metrics.ActiveTier,
                ToolTimingsMs = new Dictionary<string, long>(metrics.ToolTimingsMs, StringComparer.Ordinal)
            };
            await _stateStore.SaveAsync(resolvedOutputDir, newState, cancellationToken).ConfigureAwait(false);

            metrics.LogSummary(_logger);
            return compressed.Content;
        }
        finally
        {
            wsLock.Release();
        }
    }

    [McpServerTool(Name = "ideate_product_upgrades")]
    [Description("Loads architecture_map.md (or lightweight fallback) plus BMAD Analyst, Product Owner, and System Architect rubrics to return a structured upgrade PRD synthesis package targeting upgrade_prd.md.")]
    public async Task<string> IdeateProductUpgradesAsync(
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("Optional product or architectural improvement goal.")] string? goal = null,
        [Description("Optional path to an existing architecture_map.md inside the target repository or cache.")] string? architectureMapPath = null,
        [Description("Optional output directory relative to target repository root. Omit to use external user cache (zero repo footprint).")] string? outputDir = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var metrics = new ExecutionMetrics("ideate_product_upgrades") { ActiveTier = "bmad-synthesis" };

        var workspace = await _workspaceResolver.ResolveAsync(repoPath, outputDir, mcpServer, cancellationToken)
            .ConfigureAwait(false);
        var targetRepoRoot = workspace.TargetRepoRoot;
        var resolvedOutputDir = workspace.EffectiveOutputDir;
        var targetPrdPath = Path.Combine(resolvedOutputDir, "upgrade_prd.md");

        var resolvedArchMapPath = !string.IsNullOrWhiteSpace(architectureMapPath)
            ? ResolveExistingArtifactPath(targetRepoRoot, resolvedOutputDir, architectureMapPath, nameof(architectureMapPath))
            : Path.Combine(resolvedOutputDir, "architecture_map.md");

        string codebaseContext;
        string contextSource;
        if (File.Exists(resolvedArchMapPath))
        {
            codebaseContext = await File.ReadAllTextAsync(resolvedArchMapPath, cancellationToken).ConfigureAwait(false);
            contextSource = resolvedArchMapPath;
        }
        else
        {
            codebaseContext = await BuildLightweightFallbackContextAsync(targetRepoRoot, metrics, cancellationToken).ConfigureAwait(false);
            contextSource = "Lightweight fallback (architecture_map.md not yet generated)";
        }

        var analyst = _bmadPrompts.LoadPersona("analyst.md", targetRepoRoot);
        var productOwner = _bmadPrompts.LoadPersona("product_owner.md", targetRepoRoot);
        var architect = _bmadPrompts.LoadPersona("architect.md", targetRepoRoot);

        var effectiveGoal = string.IsNullOrWhiteSpace(goal)
            ? "Identify high-ROI product upgrades, architectural bottlenecks, and reliability/security improvements."
            : goal.Trim();

        var sb = new StringBuilder();
        sb.AppendLine("# Product Upgrade Ideation Synthesis Package");
        sb.AppendLine();
        sb.AppendLine($"- **Target Repository:** `{targetRepoRoot}`");
        sb.AppendLine($"- **Workspace Hash:** `{workspace.WorkspaceHash}`");
        sb.AppendLine($"- **Goal:** {effectiveGoal}");
        sb.AppendLine($"- **Codebase Context Source:** `{contextSource}`");
        sb.AppendLine($"- **Target PRD Output Path:** `{targetPrdPath}` (resources: `audit://artifacts/upgrade_prd.md`, `audit://workspaces/{workspace.WorkspaceHash}/artifacts/upgrade_prd.md`)");
        sb.AppendLine();
        sb.AppendLine("## Evaluation Criteria");
        sb.AppendLine("1. **UX & Product Gaps:** Missing workflows, high-friction setup/onboarding, unclear error surfaces.");
        sb.AppendLine("2. **Architectural Bottlenecks:** Tight coupling, synchronous blocking, unbounded payloads, missing caching or lifecycle cleanup.");
        sb.AppendLine("3. **Scalability & Security Risks:** Path traversal, injection vectors, secret leakage, concurrency races, missing timeouts.");
        sb.AppendLine("4. **High-ROI Features (Impact vs. Effort):** Quick wins and strategic multipliers backed by concrete code evidence.");
        sb.AppendLine();
        sb.AppendLine("## Strict Target PRD Template (`upgrade_prd.md`)");
        sb.AppendLine("Write the resulting PRD to `" + targetPrdPath + "` with these required sections:");
        sb.AppendLine("1. Problem Statement & Evidence");
        sb.AppendLine("2. Target Users & Success Metrics");
        sb.AppendLine("3. Prioritized Scope (Impact vs. Effort Table)");
        sb.AppendLine("4. Functional Requirements & Given/When/Then Acceptance Criteria");
        sb.AppendLine("5. Non-Functional Requirements (Security, Timeouts, Reliability, Testability)");
        sb.AppendLine("6. Explicit Non-Goals (Out of Scope)");
        sb.AppendLine("7. Rollout & Verification Plan");
        sb.AppendLine();
        sb.AppendLine("## Persona Rubric: Business Analyst");
        sb.AppendLine($"_Source: `{analyst.SourcePath}`_");
        sb.AppendLine();
        sb.AppendLine(analyst.Content);
        sb.AppendLine();
        sb.AppendLine("## Persona Rubric: Product Owner");
        sb.AppendLine($"_Source: `{productOwner.SourcePath}`_");
        sb.AppendLine();
        sb.AppendLine(productOwner.Content);
        sb.AppendLine();
        sb.AppendLine("## Persona Rubric: System Architect");
        sb.AppendLine($"_Source: `{architect.SourcePath}`_");
        sb.AppendLine();
        sb.AppendLine(architect.Content);
        sb.AppendLine();
        sb.AppendLine("## Current Codebase Context");
        sb.AppendLine(codebaseContext);

        var compressed = await _payloadCompressor.CompressAsync(
            sb.ToString(),
            targetRepoRoot,
            "architecture_map.md",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        metrics.RawChars = compressed.RawChars;
        metrics.CompactedChars = compressed.CompactedChars;
        metrics.HeadroomUsed = compressed.UsedHeadroom;
        metrics.HeadroomRefId = compressed.HeadroomRefId;
        metrics.LogSummary(_logger);

        return compressed.Content;
    }

    [McpServerTool(Name = "research_and_plan_backlog")]
    [Description("Queries Context7 for version-exact library docs first, then uses Claude Task Master (scoped to targetRepoRoot) for broader gaps and dependency-ordered backlog planning; writes research_brief.md and upgrade_roadmap.md to external workspace cache by default (or explicit outputDir).")]
    public async Task<string> ResearchAndPlanBacklogAsync(
        [Description("PRD text, focus goal, or path (inside targetRepoRoot or workspace cache) to an existing PRD markdown file.")] string prdOrFocus,
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("When true, queries Context7 library docs and invokes Task Master research for broader gaps.")] bool runWebResearch = true,
        [Description("Optional output directory relative to target repository root. Omit to use external user cache (zero repo footprint).")] string? outputDir = null,
        [Description("Optional library/package names to resolve via Context7; auto-detected from .csproj/package.json/pyproject.toml when omitted.")] string[]? targetLibraries = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(prdOrFocus))
        {
            throw new ArgumentException("prdOrFocus cannot be empty.", nameof(prdOrFocus));
        }

        var metrics = new ExecutionMetrics("research_and_plan_backlog");

        var workspace = await _workspaceResolver.ResolveAsync(repoPath, outputDir, mcpServer, cancellationToken)
            .ConfigureAwait(false);
        var targetRepoRoot = workspace.TargetRepoRoot;
        var resolvedOutputDir = workspace.EffectiveOutputDir;

        await _workspaceResolver.WriteWorkspaceMetadataAsync(workspace, cancellationToken).ConfigureAwait(false);

        var wsLock = _workspaceResolver.GetWorkspaceLock(workspace.WorkspaceHash);
        await wsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(resolvedOutputDir);

            var (prdText, prdFilePath) = await ResolveOrStagePrdAsync(
                targetRepoRoot,
                resolvedOutputDir,
                prdOrFocus.Trim(),
                cancellationToken).ConfigureAwait(false);

            var libraries = targetLibraries is { Length: > 0 }
                ? targetLibraries.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray()
                : DetectProjectDependencies(targetRepoRoot, prdText, maxCount: 5);

            var researchBriefPath = Path.Combine(resolvedOutputDir, "research_brief.md");
            var roadmapPath = Path.Combine(resolvedOutputDir, "upgrade_roadmap.md");

            var context7Docs = new List<(string Library, string Docs)>();
            var context7Warnings = new List<string>();

            if (runWebResearch && libraries.Count > 0)
            {
                var c7Sw = Stopwatch.StartNew();
                var docQuery = BuildLibraryDocQuery(prdText);

                foreach (var lib in libraries)
                {
                    var resolved = await _downstreamManager.CallToolAsync(
                        DownstreamServerKind.Context7,
                        targetRepoRoot,
                        Context7ResolveAliases,
                        new Dictionary<string, object?>
                        {
                            ["libraryName"] = lib,
                            ["query"] = docQuery
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (!resolved.Success || string.IsNullOrWhiteSpace(resolved.Output))
                    {
                        if (!string.IsNullOrWhiteSpace(resolved.Warning))
                        {
                            context7Warnings.Add($"{lib}: {resolved.Warning}");
                        }
                        break;
                    }

                    var libraryId = ExtractContext7LibraryId(resolved.Output);
                    if (string.IsNullOrWhiteSpace(libraryId))
                    {
                        context7Docs.Add((lib, resolved.Output));
                        continue;
                    }

                    var docsResult = await _downstreamManager.CallToolAsync(
                        DownstreamServerKind.Context7,
                        targetRepoRoot,
                        Context7DocsAliases,
                        new Dictionary<string, object?>
                        {
                            ["libraryId"] = libraryId,
                            ["query"] = docQuery
                        },
                        cancellationToken).ConfigureAwait(false);

                    if (docsResult.Success && !string.IsNullOrWhiteSpace(docsResult.Output))
                    {
                        context7Docs.Add(($"{lib} (`{libraryId}`)", docsResult.Output));
                    }
                    else if (!string.IsNullOrWhiteSpace(docsResult.Warning))
                    {
                        context7Warnings.Add($"{lib}: {docsResult.Warning}");
                    }
                }

                c7Sw.Stop();
                metrics.RecordPhase("context7", c7Sw.ElapsedMilliseconds);
            }

            var context7Covered = context7Docs.Count > 0;
            var hasBroadGaps = !context7Covered || HasBroadArchitecturalGaps(prdText);

            DownstreamToolCallResult? researchResult = null;
            if (runWebResearch && hasBroadGaps)
            {
                var tmResSw = Stopwatch.StartNew();
                var researchQuery = BuildResearchQuery(prdText, context7Docs);
                researchResult = await _downstreamManager.CallToolAsync(
                    DownstreamServerKind.TaskMaster,
                    targetRepoRoot,
                    TaskMasterResearchAliases,
                    new Dictionary<string, object?>
                    {
                        ["query"] = researchQuery,
                        ["projectRoot"] = targetRepoRoot
                    },
                    cancellationToken).ConfigureAwait(false);
                tmResSw.Stop();
                metrics.RecordPhase("taskmaster_research", tmResSw.ElapsedMilliseconds);
            }

            metrics.ActiveTier = context7Covered
                ? (researchResult is { Success: true } ? "context7+taskmaster" : "context7-fastpath")
                : "taskmaster";

            var briefContent = new StringBuilder();
            briefContent.AppendLine("# External Research Brief");
            briefContent.AppendLine();
            briefContent.AppendLine($"- **Generated (UTC):** `{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z`");
            briefContent.AppendLine($"- **Target Repository:** `{targetRepoRoot}`");
            briefContent.AppendLine($"- **Workspace Hash:** `{workspace.WorkspaceHash}`");
            briefContent.AppendLine($"- **Source PRD:** `{prdFilePath}`");
            briefContent.AppendLine($"- **Detected/Target Libraries:** {(libraries.Count == 0 ? "(none)" : string.Join(", ", libraries.Select(l => $"`{l}`")))}");
            briefContent.AppendLine();

            if (!runWebResearch)
            {
                briefContent.AppendLine("_External research was skipped (`runWebResearch=false`)._");
            }
            else
            {
                briefContent.AppendLine("## Fast-Path Version-Exact Library Docs (`Context7`)");
                if (context7Docs.Count > 0)
                {
                    foreach (var (lib, docs) in context7Docs)
                    {
                        briefContent.AppendLine($"### {lib}");
                        briefContent.AppendLine(docs);
                        briefContent.AppendLine();
                    }
                }
                else
                {
                    briefContent.AppendLine(context7Warnings.Count > 0
                        ? $"_Context7 unavailable or returned no matches ({string.Join("; ", context7Warnings)})._"
                        : "_No target libraries matched or Context7 skipped._");
                    briefContent.AppendLine();
                }

                briefContent.AppendLine("## Broader Architectural & Product Research (`Task Master`)");
                if (!hasBroadGaps)
                {
                    briefContent.AppendLine("_Skipped Task Master live web search because Context7 satisfied library-scoped docs._");
                }
                else if (researchResult is { Success: true })
                {
                    briefContent.AppendLine(researchResult.Output);
                }
                else
                {
                    briefContent.AppendLine($"_Research warning: {researchResult?.Warning ?? "Task Master research unavailable."}_");
                }
            }

            var tmPlanSw = Stopwatch.StartNew();
            var parseArgs = new Dictionary<string, object?>
            {
                ["input"] = prdFilePath,
                ["projectRoot"] = targetRepoRoot
            };
            if (context7Docs.Count > 0)
            {
                parseArgs["researchContext"] = string.Join("\n\n", context7Docs.Select(d => $"[{d.Library}]\n{d.Docs}"));
            }

            var parsePrdResult = await _downstreamManager.CallToolAsync(
                DownstreamServerKind.TaskMaster,
                targetRepoRoot,
                TaskMasterParsePrdAliases,
                parseArgs,
                cancellationToken).ConfigureAwait(false);

            var complexityResult = await _downstreamManager.CallToolAsync(
                DownstreamServerKind.TaskMaster,
                targetRepoRoot,
                TaskMasterComplexityAliases,
                new Dictionary<string, object?>
                {
                    ["projectRoot"] = targetRepoRoot
                },
                cancellationToken).ConfigureAwait(false);
            tmPlanSw.Stop();
            metrics.RecordPhase("taskmaster_plan", tmPlanSw.ElapsedMilliseconds);

            var roadmapContent = new StringBuilder();
            roadmapContent.AppendLine("# Upgrade Roadmap & Prioritized Backlog");
            roadmapContent.AppendLine();
            roadmapContent.AppendLine($"- **Generated (UTC):** `{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z`");
            roadmapContent.AppendLine($"- **Target Repository:** `{targetRepoRoot}`");
            roadmapContent.AppendLine($"- **Workspace Hash:** `{workspace.WorkspaceHash}`");
            roadmapContent.AppendLine($"- **Input PRD:** `{prdFilePath}`");
            roadmapContent.AppendLine();

            roadmapContent.AppendLine("## Parsed Dependency-Ordered Backlog (`parse_prd`)");
            if (parsePrdResult.Success)
            {
                roadmapContent.AppendLine(parsePrdResult.Output);
            }
            else
            {
                roadmapContent.AppendLine($"_Task Master `parse_prd` warning: {parsePrdResult.Warning}_");
                roadmapContent.AppendLine();
                roadmapContent.AppendLine("### PRD Source Excerpt (Fallback)");
                roadmapContent.AppendLine(prdText);
            }

            roadmapContent.AppendLine();
            roadmapContent.AppendLine("## Complexity Analysis (`analyze_project_complexity`)");
            if (complexityResult.Success)
            {
                roadmapContent.AppendLine(complexityResult.Output);
            }
            else
            {
                roadmapContent.AppendLine($"_Task Master `analyze_project_complexity` warning: {complexityResult.Warning}_");
            }

            var summary = new StringBuilder();
            summary.AppendLine("# Research & Backlog Planning Complete");
            summary.AppendLine();
            summary.AppendLine($"- **Research Brief:** `{researchBriefPath}` (resources: `audit://artifacts/research_brief.md`, `audit://workspaces/{workspace.WorkspaceHash}/artifacts/research_brief.md`)");
            summary.AppendLine($"- **Upgrade Roadmap:** `{roadmapPath}` (resources: `audit://artifacts/upgrade_roadmap.md`, `audit://workspaces/{workspace.WorkspaceHash}/artifacts/upgrade_roadmap.md`)");
            summary.AppendLine($"- **Context7 Library Docs:** {(runWebResearch ? (context7Docs.Count > 0 ? $"OK ({context7Docs.Count} library doc set(s))" : "Fallback to Task Master") : "Skipped")}");
            summary.AppendLine($"- **Web Research:** {(!runWebResearch ? "Skipped" : !hasBroadGaps ? "Skipped (Context7 covered docs)" : researchResult?.Success == true ? "OK" : $"Warning ({researchResult?.Warning})")}");
            summary.AppendLine($"- **PRD Parse:** {(parsePrdResult.Success ? "OK" : $"Warning ({parsePrdResult.Warning})")}");
            summary.AppendLine($"- **Complexity Analysis:** {(complexityResult.Success ? "OK" : $"Warning ({complexityResult.Warning})")}");
            summary.AppendLine();
            summary.AppendLine(roadmapContent.ToString());

            var compressed = await _payloadCompressor.CompressAsync(
                summary.ToString(),
                targetRepoRoot,
                "upgrade_roadmap.md",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            metrics.RawChars = compressed.RawChars;
            metrics.CompactedChars = compressed.CompactedChars;
            metrics.HeadroomUsed = compressed.UsedHeadroom;
            metrics.HeadroomRefId = compressed.HeadroomRefId;

            var footer = metrics.FormatMarkdownFooter();
            briefContent.AppendLine();
            briefContent.AppendLine(footer);
            roadmapContent.AppendLine();
            roadmapContent.AppendLine(footer);

            await File.WriteAllTextAsync(researchBriefPath, briefContent.ToString(), cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(roadmapPath, roadmapContent.ToString(), cancellationToken).ConfigureAwait(false);

            metrics.LogSummary(_logger);
            return compressed.Content;
        }
        finally
        {
            wsLock.Release();
        }
    }

    [McpServerTool(Name = "review_local_changes")]
    [Description("Runs zero-cost deterministic scanners (ast-grep + semgrep) on modified files, then invokes pr-agent or RTK-compressed git diff fallback; writes local_review.md to external workspace cache by default (or explicit outputDir).")]
    public async Task<string> ReviewLocalChangesAsync(
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("Optional base git branch or commit ref (e.g. main). Defaults to HEAD/working tree.")] string? baseBranch = null,
        [Description("Optional output directory relative to target repository root. Omit to use external user cache (zero repo footprint).")] string? outputDir = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var metrics = new ExecutionMetrics("review_local_changes") { ActiveTier = "deterministic+review" };

        var workspace = await _workspaceResolver.ResolveAsync(repoPath, outputDir, mcpServer, cancellationToken)
            .ConfigureAwait(false);
        var targetRepoRoot = workspace.TargetRepoRoot;
        var resolvedOutputDir = workspace.EffectiveOutputDir;

        string? validatedBaseBranch = null;
        if (!string.IsNullOrWhiteSpace(baseBranch))
        {
            validatedBaseBranch = baseBranch.Trim();
            if (validatedBaseBranch.StartsWith('-') || validatedBaseBranch.Any(char.IsWhiteSpace))
            {
                throw new ArgumentException("baseBranch cannot start with '-' or contain whitespace.", nameof(baseBranch));
            }
        }

        await _workspaceResolver.WriteWorkspaceMetadataAsync(workspace, cancellationToken).ConfigureAwait(false);

        var wsLock = _workspaceResolver.GetWorkspaceLock(workspace.WorkspaceHash);
        await wsLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(resolvedOutputDir);

            var timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds > 0 ? _options.TimeoutSeconds : CoordinatorOptions.DefaultTimeoutSeconds);
            var baseEnv = EnvFileLoader.BuildMergedEnvironment(_options.ServerBaseDirectory);
            var relativeOutputDir = workspace.IsExternalCache
                ? null
                : CoordinatorOptions.GetRelativeUnixPath(targetRepoRoot, resolvedOutputDir);

            // Identify modified files via raw git (never RTK-wrapped) so deterministic scanners run only on modified files.
            var modifiedFiles = await CollectModifiedRelativeFilesAsync(targetRepoRoot, validatedBaseBranch, relativeOutputDir, timeout, cancellationToken).ConfigureAwait(false);

            var staticSw = Stopwatch.StartNew();
            var staticReport = await _deterministicAudit.ScanAsync(
                targetRepoRoot,
                modifiedFiles,
                focusSubpath: null,
                cancellationToken).ConfigureAwait(false);
            staticSw.Stop();
            metrics.RecordPhase("deterministic_static", staticSw.ElapsedMilliseconds);

            var routedEnv = _gatewayRouting.ApplyGatewayRouting(baseEnv, targetRepoRoot);
            var prAgentExecutable = _cliRunner.ResolveExecutableOnPath(_options.PrAgentCommand);

            var reviewReport = new StringBuilder();
            reviewReport.AppendLine("# Local Changes Review");
            reviewReport.AppendLine();
            reviewReport.AppendLine($"- **Generated (UTC):** `{DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z`");
            reviewReport.AppendLine($"- **Target Repository:** `{targetRepoRoot}`");
            reviewReport.AppendLine($"- **Workspace Hash:** `{workspace.WorkspaceHash}`");
            reviewReport.AppendLine($"- **Base Ref:** `{validatedBaseBranch ?? "HEAD (working tree)"}`");
            reviewReport.AppendLine($"- **Modified Files Scanned:** `{modifiedFiles.Count}`");

            var usedPrAgent = false;
            string? prAgentWarning = null;

            if (prAgentExecutable is not null)
            {
                var prAgentArgs = validatedBaseBranch is not null
                    ? new[] { "--pr_url", ".", "review", $"--base={validatedBaseBranch}" }
                    : new[] { "--pr_url", ".", "review" };

                var prAgentResult = await _cliRunner.RunAsync(
                    prAgentExecutable,
                    prAgentArgs,
                    targetRepoRoot,
                    routedEnv,
                    timeout,
                    cancellationToken).ConfigureAwait(false);

                if (prAgentResult.Success && !string.IsNullOrWhiteSpace(prAgentResult.StandardOutput))
                {
                    usedPrAgent = true;
                    reviewReport.AppendLine($"- **Engine:** `pr-agent` (`{prAgentExecutable}`)");
                    reviewReport.AppendLine();
                    reviewReport.AppendLine("## Zero-Cost Static & AST Findings (Modified Files)");
                    reviewReport.AppendLine(DeterministicAuditService.FormatMarkdown(staticReport));
                    reviewReport.AppendLine();
                    reviewReport.AppendLine("## PR-Agent Output");
                    reviewReport.AppendLine(prAgentResult.StandardOutput);
                }
                else
                {
                    prAgentWarning = string.IsNullOrWhiteSpace(prAgentResult.StandardError)
                        ? $"pr-agent exited with code {prAgentResult.ExitCode}."
                        : prAgentResult.StandardError.Trim();
                    _logger.LogInformation("pr-agent did not complete ({Warning}); falling back to git diff review rubric.", prAgentWarning);
                    metrics.RecordFallback($"pr-agent fallback: {prAgentWarning}");
                }
            }

            if (!usedPrAgent)
            {
                reviewReport.AppendLine("- **Engine:** `git` fallback review rubric" +
                                        (prAgentExecutable is null ? " (`pr-agent` not found on PATH)" : $" (`pr-agent` fallback: {prAgentWarning})"));
                reviewReport.AppendLine();

                var statusResult = await _rtkWrapper.RunAsync(
                    "git",
                    ["status", "--short"],
                    targetRepoRoot,
                    baseEnv,
                    timeout,
                    allowRtkCompression: true,
                    cancellationToken).ConfigureAwait(false);

                var diffArgs = validatedBaseBranch is not null
                    ? new[] { "diff", "--stat", $"{validatedBaseBranch}...HEAD" }
                    : new[] { "diff", "--stat", "HEAD" };

                var diffStatResult = await _rtkWrapper.RunAsync(
                    "git",
                    diffArgs,
                    targetRepoRoot,
                    baseEnv,
                    timeout,
                    allowRtkCompression: true,
                    cancellationToken).ConfigureAwait(false);

                var fullDiffArgs = validatedBaseBranch is not null
                    ? new[] { "diff", $"{validatedBaseBranch}...HEAD" }
                    : new[] { "diff", "HEAD" };

                var diffResult = await _rtkWrapper.RunAsync(
                    "git",
                    fullDiffArgs,
                    targetRepoRoot,
                    baseEnv,
                    timeout,
                    allowRtkCompression: true,
                    cancellationToken).ConfigureAwait(false);

                if (diffResult.Success && string.IsNullOrWhiteSpace(diffResult.StandardOutput) && validatedBaseBranch is null)
                {
                    diffResult = await _rtkWrapper.RunAsync(
                        "git",
                        ["diff"],
                        targetRepoRoot,
                        baseEnv,
                        timeout,
                        allowRtkCompression: true,
                        cancellationToken).ConfigureAwait(false);
                }

                TrackRtkMetrics(metrics, statusResult, diffStatResult, diffResult);

                reviewReport.AppendLine("## Zero-Cost Static & AST Findings (Modified Files)");
                reviewReport.AppendLine(DeterministicAuditService.FormatMarkdown(staticReport));
                reviewReport.AppendLine();

                reviewReport.AppendLine("## Architectural & Quality Review Rubric");
                reviewReport.AppendLine("- **Correctness & Edge Cases:** Verify boundary checks, nullability, empty/missing inputs, and error propagation.");
                reviewReport.AppendLine("- **Security & Path Safety:** Verify canonical path containment, parameterized CLI arguments, and secret hygiene.");
                reviewReport.AppendLine("- **Concurrency & Resource Lifecycle:** Verify locking (`SemaphoreSlim`), timeouts, cancellation propagation, and disposal.");
                reviewReport.AppendLine("- **Test Coverage & Observability:** Confirm new behavior has unit tests and diagnostics go strictly to `stderr`/`ILogger`.");
                reviewReport.AppendLine();

                reviewReport.AppendLine("## Working Tree Status (`git status --short`)");
                reviewReport.AppendLine("```text");
                reviewReport.AppendLine(statusResult.Success
                    ? (string.IsNullOrWhiteSpace(statusResult.StandardOutput) ? "(clean working tree)" : statusResult.StandardOutput.TrimEnd())
                    : $"(git status unavailable: {statusResult.StandardError.Trim()})");
                reviewReport.AppendLine("```");
                reviewReport.AppendLine();

                if (diffStatResult.Success && !string.IsNullOrWhiteSpace(diffStatResult.StandardOutput))
                {
                    reviewReport.AppendLine("## Diff Summary (`git diff --stat`)");
                    reviewReport.AppendLine("```text");
                    reviewReport.AppendLine(diffStatResult.StandardOutput.TrimEnd());
                    reviewReport.AppendLine("```");
                    reviewReport.AppendLine();
                }

                reviewReport.AppendLine("## Unified Diff");
                reviewReport.AppendLine("```diff");
                reviewReport.AppendLine(diffResult.Success
                    ? (string.IsNullOrWhiteSpace(diffResult.StandardOutput) ? "(no tracked diff)" : diffResult.StandardOutput.TrimEnd())
                    : $"(git diff unavailable: {diffResult.StandardError.Trim()})");
                reviewReport.AppendLine("```");
            }

            var artifactPath = Path.Combine(resolvedOutputDir, "local_review.md");

            var response = new StringBuilder();
            response.AppendLine("# Local Change Review Complete");
            response.AppendLine();
            response.AppendLine($"- **Saved Artifact:** `{artifactPath}` (resources: `audit://artifacts/local_review.md`, `audit://workspaces/{workspace.WorkspaceHash}/artifacts/local_review.md`)");
            response.AppendLine($"- **Review Engine:** {(usedPrAgent ? "pr-agent" : "git fallback rubric")}");
            response.AppendLine($"- **Static Findings (Modified Files):** `{staticReport.Findings.Count}` (`ast-grep`: {staticReport.AstGrepStatus}; `semgrep`: {staticReport.SemgrepStatus})");
            response.AppendLine();
            response.AppendLine(reviewReport.ToString());

            var compressed = await _payloadCompressor.CompressAsync(
                response.ToString(),
                targetRepoRoot,
                "local_review.md",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            metrics.RawChars = compressed.RawChars;
            metrics.CompactedChars = compressed.CompactedChars;
            metrics.HeadroomUsed = compressed.UsedHeadroom;
            metrics.HeadroomRefId = compressed.HeadroomRefId;

            reviewReport.AppendLine();
            reviewReport.AppendLine(metrics.FormatMarkdownFooter());
            await File.WriteAllTextAsync(artifactPath, reviewReport.ToString(), cancellationToken).ConfigureAwait(false);

            metrics.LogSummary(_logger);
            return compressed.Content;
        }
        finally
        {
            wsLock.Release();
        }
    }

    /// <summary>
    /// Auto-detects key dependencies from <c>*.csproj</c>, <c>package.json</c>, and <c>pyproject.toml</c>,
    /// prioritizing dependencies referenced in <paramref name="prdText"/>.
    /// </summary>
    public static IReadOnlyList<string> DetectProjectDependencies(
        string targetRepoRoot,
        string prdText,
        int maxCount = 5)
    {
        var discovered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? name)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                var trimmed = name.Trim();
                if (seen.Add(trimmed))
                {
                    discovered.Add(trimmed);
                }
            }
        }

        // 1. *.csproj <PackageReference Include="..." />
        foreach (var csproj in EnumerateSafeProjectFiles(targetRepoRoot, "*.csproj"))
        {
            try
            {
                var doc = XDocument.Load(csproj);
                foreach (var pkg in doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
                {
                    AddCandidate(pkg.Attribute("Include")?.Value);
                }
            }
            catch
            {
                // Ignore malformed project files.
            }
        }

        // 2. package.json dependencies / devDependencies
        foreach (var pkgJson in EnumerateSafeProjectFiles(targetRepoRoot, "package.json"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(pkgJson));
                foreach (var section in new[] { "dependencies", "devDependencies" })
                {
                    if (doc.RootElement.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in deps.EnumerateObject())
                        {
                            AddCandidate(prop.Name);
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed package.json files.
            }
        }

        // 3. pyproject.toml dependencies
        var pyproject = Path.Combine(targetRepoRoot, "pyproject.toml");
        if (File.Exists(pyproject))
        {
            foreach (var rawLine in File.ReadLines(pyproject))
            {
                var trimmed = rawLine.Trim().Trim(',', '"', '\'');
                if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('['))
                {
                    continue;
                }

                if (rawLine.Contains('>') || rawLine.Contains('<') || rawLine.Contains("==") || rawLine.Contains("~="))
                {
                    var pkgName = trimmed.Split(['>', '<', '=', '~', '[', ';', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    AddCandidate(pkgName);
                }
            }
        }

        return discovered
            .OrderByDescending(name => prdText.Contains(name, StringComparison.OrdinalIgnoreCase))
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToArray();
    }

    private async Task<IReadOnlyList<string>> CollectModifiedRelativeFilesAsync(
        string targetRepoRoot,
        string? validatedBaseBranch,
        string? relativeOutputDir,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var modified = new SortedSet<string>(StringComparer.Ordinal);
        var normalizedOutPrefix = string.IsNullOrWhiteSpace(relativeOutputDir) || relativeOutputDir == "."
            ? null
            : relativeOutputDir.TrimEnd('/');

        var status = await _cliRunner.RunAsync(
            "git",
            ["status", "--porcelain"],
            targetRepoRoot,
            timeout: timeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (status.Success)
        {
            foreach (var line in status.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length < 4)
                {
                    continue;
                }

                var path = line[3..].Trim();
                var renameIdx = path.IndexOf(" -> ", StringComparison.Ordinal);
                if (renameIdx >= 0)
                {
                    path = path[(renameIdx + 4)..].Trim();
                }

                path = path.Trim('"').Replace('\\', '/');
                if (normalizedOutPrefix is null || (!path.Equals(normalizedOutPrefix, StringComparison.Ordinal) && !path.StartsWith(normalizedOutPrefix + "/", StringComparison.Ordinal)))
                {
                    modified.Add(path);
                }
            }
        }

        if (validatedBaseBranch is not null)
        {
            var diffNames = await _cliRunner.RunAsync(
                "git",
                ["diff", "--name-only", $"{validatedBaseBranch}...HEAD"],
                targetRepoRoot,
                timeout: timeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (diffNames.Success)
            {
                foreach (var line in diffNames.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var path = line.Replace('\\', '/');
                    if (normalizedOutPrefix is null || (!path.Equals(normalizedOutPrefix, StringComparison.Ordinal) && !path.StartsWith(normalizedOutPrefix + "/", StringComparison.Ordinal)))
                    {
                        modified.Add(path);
                    }
                }
            }
        }

        return [.. modified];
    }

    private async Task<DownstreamToolCallResult> CollectSerenaOverviewAsync(
        string targetRepoRoot,
        string relativeFocus,
        CancellationToken cancellationToken)
    {
        var primary = await _downstreamManager.CallToolAsync(
            DownstreamServerKind.Serena,
            targetRepoRoot,
            SerenaSymbolAliases,
            new Dictionary<string, object?> { ["relative_path"] = relativeFocus },
            cancellationToken).ConfigureAwait(false);

        if (primary.Success || string.Equals(primary.ResolvedToolName, "list_dir", StringComparison.OrdinalIgnoreCase))
        {
            return primary;
        }

        var fallback = await _downstreamManager.CallToolAsync(
            DownstreamServerKind.Serena,
            targetRepoRoot,
            SerenaDirAliases,
            new Dictionary<string, object?>
            {
                ["relative_path"] = relativeFocus,
                ["recursive"] = true
            },
            cancellationToken).ConfigureAwait(false);

        return fallback.Success ? fallback : primary;
    }

    private async Task<string> CollectGitContextAsync(
        string targetRepoRoot,
        string relativeFocus,
        ExecutionMetrics metrics,
        CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromSeconds(Math.Min(_options.TimeoutSeconds, 30));
        var mergedEnv = EnvFileLoader.BuildMergedEnvironment(_options.ServerBaseDirectory);

        var logTask = _rtkWrapper.RunAsync(
            "git",
            ["log", "-n", "15", "--oneline"],
            targetRepoRoot,
            mergedEnv,
            timeout,
            allowRtkCompression: true,
            cancellationToken);

        var filesTask = _cliRunner.RunAsync(
            "git",
            relativeFocus == "." ? ["ls-files"] : ["ls-files", "--", relativeFocus],
            targetRepoRoot,
            mergedEnv,
            timeout,
            cancellationToken);

        await Task.WhenAll(logTask, filesTask).ConfigureAwait(false);
        TrackRtkMetrics(metrics, logTask.Result);

        var sb = new StringBuilder();
        sb.AppendLine("### Recent Commits (`git log -n 15 --oneline`)");
        sb.AppendLine("```text");
        if (logTask.Result.Success && !string.IsNullOrWhiteSpace(logTask.Result.StandardOutput))
        {
            sb.AppendLine(logTask.Result.StandardOutput.TrimEnd());
        }
        else
        {
            sb.AppendLine($"(git log unavailable: {logTask.Result.StandardError.Trim()})");
        }
        sb.AppendLine("```");
        sb.AppendLine();

        sb.AppendLine("### Tracked File Stats");
        if (filesTask.Result.Success && !string.IsNullOrWhiteSpace(filesTask.Result.StandardOutput))
        {
            var files = filesTask.Result.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var byExtension = files
                .GroupBy(f =>
                {
                    var ext = Path.GetExtension(f);
                    return string.IsNullOrEmpty(ext) ? "(no ext)" : ext.ToLowerInvariant();
                })
                .OrderByDescending(g => g.Count())
                .Take(10)
                .Select(g => $"`{g.Key}` ({g.Count()})");

            sb.AppendLine($"- **Tracked Files:** `{files.Length}`");
            sb.AppendLine($"- **Top Extensions:** {string.Join(", ", byExtension)}");
        }
        else
        {
            var fsCount = Directory.EnumerateFiles(targetRepoRoot, "*", SearchOption.AllDirectories)
                .Count(p => !p.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
            sb.AppendLine($"- **Filesystem Files (non-git fallback):** `{fsCount}`");
        }

        return sb.ToString();
    }

    private async Task<string> BuildLightweightFallbackContextAsync(
        string targetRepoRoot,
        ExecutionMetrics metrics,
        CancellationToken cancellationToken)
    {
        var gitSummary = await CollectGitContextAsync(targetRepoRoot, ".", metrics, cancellationToken).ConfigureAwait(false);
        var entries = Directory.EnumerateFileSystemEntries(targetRepoRoot)
            .Select(Path.GetFileName)
            .Where(name => !string.IsNullOrEmpty(name) && !string.Equals(name, ".git", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Take(50);

        var sb = new StringBuilder();
        sb.AppendLine("### Top-Level Entries");
        foreach (var entry in entries)
        {
            sb.AppendLine($"- `{entry}`");
        }
        sb.AppendLine();
        sb.AppendLine(gitSummary);
        return sb.ToString();
    }

    private static string ResolveExistingArtifactPath(
        string targetRepoRoot,
        string resolvedOutputDir,
        string candidatePath,
        string parameterName)
    {
        try
        {
            var repoCandidate = CoordinatorOptions.ResolveSafeSubpath(targetRepoRoot, candidatePath, parameterName);
            if (File.Exists(repoCandidate))
            {
                return repoCandidate;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // Fall through to check whether the caller passed a path within the external cache directory.
        }

        return CoordinatorOptions.ResolveSafeSubpath(resolvedOutputDir, candidatePath, parameterName);
    }

    private async Task<(string PrdText, string PrdFilePath)> ResolveOrStagePrdAsync(
        string targetRepoRoot,
        string resolvedOutputDir,
        string prdOrFocus,
        CancellationToken cancellationToken)
    {
        if (!prdOrFocus.Contains('\n') && prdOrFocus.Length <= 260)
        {
            UnauthorizedAccessException? traversalException = null;

            foreach (var root in new[] { targetRepoRoot, resolvedOutputDir }.Distinct(StringComparer.Ordinal))
            {
                try
                {
                    var candidatePath = CoordinatorOptions.ResolveSafeSubpath(root, prdOrFocus, nameof(prdOrFocus));
                    if (File.Exists(candidatePath))
                    {
                        var text = await File.ReadAllTextAsync(candidatePath, cancellationToken).ConfigureAwait(false);
                        return (text, candidatePath);
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    traversalException = ex;
                }
            }

            if (traversalException is not null
                && (prdOrFocus.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(prdOrFocus)))
            {
                throw traversalException;
            }
        }

        var defaultPrdPath = Path.Combine(resolvedOutputDir, "upgrade_prd.md");
        var stagedPath = File.Exists(defaultPrdPath)
            ? Path.Combine(resolvedOutputDir, ".prd_input.md")
            : defaultPrdPath;

        await File.WriteAllTextAsync(stagedPath, prdOrFocus, cancellationToken).ConfigureAwait(false);
        return (prdOrFocus, stagedPath);
    }

    private static IEnumerable<string> EnumerateSafeProjectFiles(string targetRepoRoot, string pattern)
    {
        return Directory.EnumerateFiles(targetRepoRoot, pattern, SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && !p.Contains($"{Path.DirectorySeparatorChar}.git{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(10);
    }

    private static string NormalizeAuditDepth(string? auditDepth)
    {
        if (string.IsNullOrWhiteSpace(auditDepth))
        {
            return "auto";
        }

        var normalized = auditDepth.Trim().ToLowerInvariant();
        return normalized switch
        {
            "auto" or "deep" or "full" => normalized,
            _ => throw new ArgumentException(
                $"Invalid auditDepth '{auditDepth}'. Allowed values: auto, deep, full.",
                nameof(auditDepth))
        };
    }

    private static string DetermineActiveTier(
        DownstreamToolCallResult tier1,
        DownstreamToolCallResult? serena,
        DownstreamToolCallResult? repomix,
        bool isDeltaMode)
    {
        var suffix = isDeltaMode ? "+delta" : string.Empty;
        if (repomix is { Success: true })
        {
            return "tier3:repomix" + suffix;
        }

        if (serena is { Success: true })
        {
            return "tier2:serena" + suffix;
        }

        if (tier1.Success)
        {
            return "tier1:codebase-memory" + suffix;
        }

        return "tier0:git+static" + suffix;
    }

    private static bool HasBroadArchitecturalGaps(string prdText) =>
        BroadGapKeywords.Any(kw => prdText.Contains(kw, StringComparison.OrdinalIgnoreCase));

    private static string BuildLibraryDocQuery(string prdText)
    {
        var singleLine = string.Join(
            ' ',
            prdText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return singleLine.Length > 250 ? singleLine[..250] : singleLine;
    }

    private static string BuildResearchQuery(string prdText, IReadOnlyList<(string Library, string Docs)> context7Docs)
    {
        var singleLine = string.Join(
            ' ',
            prdText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        const int maxQueryChars = 500;
        var excerpt = singleLine.Length > maxQueryChars
            ? singleLine[..maxQueryChars]
            : singleLine;

        if (context7Docs.Count == 0)
        {
            return $"Best practices, architecture patterns, and security/reliability considerations for: {excerpt}";
        }

        var covered = string.Join(", ", context7Docs.Select(d => d.Library));
        return $"Focus only on broader architectural/product gaps not already covered by library docs ({covered}) for: {excerpt}";
    }

    private static string? ExtractContext7LibraryId(string output)
    {
        foreach (var raw in output.Split(['\n', '\r', ' ', '`', '"', '\'', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.StartsWith('/') && raw.Count(c => c == '/') >= 2 && raw.Length >= 4)
            {
                return raw.TrimEnd('.', ')', ']');
            }
        }

        return null;
    }

    private static string ReadSerenaMemories(string targetRepoRoot)
    {
        var memoriesDir = Path.Combine(targetRepoRoot, ".serena", "memories");
        if (!Directory.Exists(memoriesDir))
        {
            return string.Empty;
        }

        var files = Directory.EnumerateFiles(memoriesDir, "*.md", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        if (files.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var file in files)
        {
            var rel = CoordinatorOptions.GetRelativeUnixPath(memoriesDir, file);
            sb.AppendLine($"### `{rel}`");
            sb.AppendLine(File.ReadAllText(file).Trim());
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void TrackRtkMetrics(ExecutionMetrics metrics, params CliProcessResult[] results)
    {
        foreach (var res in results)
        {
            if (res.RtkWrapped)
            {
                metrics.RtkUsed = true;
            }

            if (res.RtkFallback)
            {
                metrics.RtkFallback = true;
            }
        }
    }

    private static string EscapeMarkdownCell(string text) =>
        text.Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
}
