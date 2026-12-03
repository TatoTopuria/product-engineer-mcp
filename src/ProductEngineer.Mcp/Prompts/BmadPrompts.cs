using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Prompts;

/// <summary>
/// Loaded BMAD persona metadata and content.
/// </summary>
public sealed record PersonaLoadResult(string Content, string SourcePath, bool IsRepoOverride);

/// <summary>
/// Standalone BMAD-METHOD prompts that resolve <c>&lt;targetRepoRoot&gt;/.bmad/</c> overrides first
/// and fall back to the bundled <c>prompts/</c> personas shipped with this server.
/// </summary>
[McpServerPromptType]
public sealed class BmadPrompts
{
    private readonly CoordinatorOptions _options;
    private readonly WorkspaceResolver? _workspaceResolver;

    public BmadPrompts(CoordinatorOptions options, WorkspaceResolver? workspaceResolver = null)
    {
        _options = options;
        _workspaceResolver = workspaceResolver;
    }

    /// <summary>
    /// Resolves a persona markdown file from <c>&lt;targetRepoRoot&gt;/.bmad/</c> (if present)
    /// or falls back to <c>&lt;serverBaseDir&gt;/prompts/</c>.
    /// </summary>
    public PersonaLoadResult LoadPersona(string personaFileName, string? repoPath = null, string? sessionId = null)
    {
        var candidateRepoRoot = TryResolveRepoRoot(repoPath, sessionId);
        return LoadPersonaFromCandidateRepo(personaFileName, candidateRepoRoot);
    }

    /// <summary>
    /// Asynchronously resolves a persona markdown file for the active MCP session (via explicit
    /// <paramref name="repoPath"/>, session-tracked workspace, or <c>roots/list</c>) and falls back
    /// to the bundled <c>prompts/</c> personas.
    /// </summary>
    public async Task<PersonaLoadResult> LoadPersonaAsync(
        string personaFileName,
        string? repoPath = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var candidateRepoRoot = await TryResolveRepoRootAsync(repoPath, mcpServer, cancellationToken)
            .ConfigureAwait(false);
        return LoadPersonaFromCandidateRepo(personaFileName, candidateRepoRoot);
    }

    private PersonaLoadResult LoadPersonaFromCandidateRepo(string personaFileName, string? candidateRepoRoot)
    {
        if (!string.IsNullOrWhiteSpace(candidateRepoRoot))
        {
            var directOverride = Path.Combine(candidateRepoRoot, ".bmad", personaFileName);
            if (File.Exists(directOverride))
            {
                return new PersonaLoadResult(File.ReadAllText(directOverride), directOverride, true);
            }

            var nestedOverride = Path.Combine(candidateRepoRoot, ".bmad", "prompts", personaFileName);
            if (File.Exists(nestedOverride))
            {
                return new PersonaLoadResult(File.ReadAllText(nestedOverride), nestedOverride, true);
            }
        }

        var bundledPath = Path.Combine(_options.ServerBaseDirectory, "prompts", personaFileName);
        if (File.Exists(bundledPath))
        {
            return new PersonaLoadResult(File.ReadAllText(bundledPath), bundledPath, false);
        }

        throw new FileNotFoundException(
            $"BMAD persona file '{personaFileName}' was not found in '.bmad/' or bundled prompts at '{bundledPath}'.",
            bundledPath);
    }

    [McpServerPrompt(Name = "bmad_analyst_audit")]
    [Description("BMAD Business Analyst prompt for existing-codebase gap analysis, tech debt audit, bottlenecks, and user friction discovery.")]
    public async Task<string> BmadAnalystAudit(
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("Optional subdirectory inside the target repository to focus on.")] string? focusSubpath = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var analyst = await LoadPersonaAsync("analyst.md", repoPath, mcpServer, cancellationToken).ConfigureAwait(false);
        var scopeLine = string.IsNullOrWhiteSpace(focusSubpath)
            ? "Entire repository"
            : $"Focused subpath: `{focusSubpath}`";

        var sb = new StringBuilder();
        sb.AppendLine("# BMAD Business Analyst Audit Instructions");
        sb.AppendLine();
        sb.AppendLine($"- **Target Scope:** {scopeLine}");
        sb.AppendLine($"- **Persona Source:** `{analyst.SourcePath}` ({(analyst.IsRepoOverride ? "repo .bmad override" : "bundled default")})");
        sb.AppendLine();
        sb.AppendLine("## Execution Steps");
        sb.AppendLine("1. Call `audit_architecture` with `repoPath` and `focusSubpath` (if provided) to generate `<outputDir>/architecture_map.md`.");
        sb.AppendLine("2. Inspect the generated architecture map, symbol overview, `.serena/memories/` context, and recent git history.");
        sb.AppendLine("3. Produce an evidence-backed analysis strictly following the persona rubric below.");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(analyst.Content);
        return sb.ToString();
    }

    [McpServerPrompt(Name = "bmad_product_owner_prd")]
    [Description("BMAD Product Owner prompt for impact-vs-effort prioritization, acceptance criteria, NFRs, and upgrade PRD authoring.")]
    public async Task<string> BmadProductOwnerPrd(
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("Optional product goal or focus area for the upgrade PRD.")] string? goal = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var po = await LoadPersonaAsync("product_owner.md", repoPath, mcpServer, cancellationToken).ConfigureAwait(false);
        var effectiveGoal = string.IsNullOrWhiteSpace(goal)
            ? "Identify and prioritize the highest-ROI product, reliability, and developer-experience upgrades."
            : goal;

        var sb = new StringBuilder();
        sb.AppendLine("# BMAD Product Owner PRD Authoring Instructions");
        sb.AppendLine();
        sb.AppendLine($"- **Product Goal:** {effectiveGoal}");
        sb.AppendLine($"- **Persona Source:** `{po.SourcePath}` ({(po.IsRepoOverride ? "repo .bmad override" : "bundled default")})");
        sb.AppendLine();
        sb.AppendLine("## Execution Steps");
        sb.AppendLine("1. Call `ideate_product_upgrades` with `repoPath` and `goal` to assemble codebase context and evaluation criteria.");
        sb.AppendLine("2. Author `<outputDir>/upgrade_prd.md` using the rubric and strict PRD template below.");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(po.Content);
        return sb.ToString();
    }

    [McpServerPrompt(Name = "bmad_architect_review")]
    [Description("BMAD System Architect prompt for feasibility, failure modes, migration strategy, observability, and trade-off validation.")]
    public async Task<string> BmadArchitectReview(
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("Optional path to an existing upgrade PRD or focus document.")] string? prdPath = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var architect = await LoadPersonaAsync("architect.md", repoPath, mcpServer, cancellationToken).ConfigureAwait(false);
        var prdNote = string.IsNullOrWhiteSpace(prdPath)
            ? "`<outputDir>/upgrade_prd.md` (or `audit://artifacts/upgrade_prd.md`)"
            : $"`{prdPath}`";

        var sb = new StringBuilder();
        sb.AppendLine("# BMAD System Architect Review Instructions");
        sb.AppendLine();
        sb.AppendLine($"- **PRD / Design Target:** {prdNote}");
        sb.AppendLine($"- **Persona Source:** `{architect.SourcePath}` ({(architect.IsRepoOverride ? "repo .bmad override" : "bundled default")})");
        sb.AppendLine();
        sb.AppendLine("## Execution Steps");
        sb.AppendLine("1. Read `<outputDir>/architecture_map.md` and the upgrade PRD.");
        sb.AppendLine("2. Validate feasibility, failure modes, path/security boundaries, and incremental migration slices using the rubric below.");
        sb.AppendLine("3. Once validated, pass the approved PRD/focus into `research_and_plan_backlog` to generate the dependency-ordered roadmap.");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();
        sb.AppendLine(architect.Content);
        return sb.ToString();
    }

    [McpServerPrompt(Name = "run_full_product_audit")]
    [Description("End-to-end BMAD product engineering workflow chaining audit_architecture -> ideate_product_upgrades -> research_and_plan_backlog -> review_local_changes.")]
    public async Task<string> RunFullProductAudit(
        [Description("Optional target repository root path.")] string? repoPath = null,
        [Description("Optional product or architectural upgrade goal.")] string? goal = null,
        [Description("Optional subdirectory inside the target repository to focus on.")] string? focusSubpath = null,
        [Description("Optional base git branch for local change review.")] string? baseBranch = null,
        [Description("Optional output directory relative to target repository root. Omit to use external user cache (zero repo footprint).")] string? outputDir = null,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var analyst = await LoadPersonaAsync("analyst.md", repoPath, mcpServer, cancellationToken).ConfigureAwait(false);
        var po = await LoadPersonaAsync("product_owner.md", repoPath, mcpServer, cancellationToken).ConfigureAwait(false);
        var architect = await LoadPersonaAsync("architect.md", repoPath, mcpServer, cancellationToken).ConfigureAwait(false);

        var effectiveGoal = string.IsNullOrWhiteSpace(goal)
            ? "Perform a full codebase, product, and architectural audit to produce a prioritized upgrade roadmap."
            : goal;

        var sb = new StringBuilder();
        sb.AppendLine("# Full Product Engineering Audit Workflow");
        sb.AppendLine();
        sb.AppendLine($"- **Goal:** {effectiveGoal}");
        if (!string.IsNullOrWhiteSpace(repoPath))
        {
            sb.AppendLine($"- **Target Repo:** `{repoPath}`");
        }

        if (!string.IsNullOrWhiteSpace(focusSubpath))
        {
            sb.AppendLine($"- **Focus Subpath:** `{focusSubpath}`");
        }

        if (!string.IsNullOrWhiteSpace(baseBranch))
        {
            sb.AppendLine($"- **Base Branch:** `{baseBranch}`");
        }

        if (!string.IsNullOrWhiteSpace(outputDir))
        {
            sb.AppendLine($"- **Output Directory:** `{outputDir}`");
        }

        sb.AppendLine();
        sb.AppendLine("## Required Tool Sequence (Execute Strictly in Order)");
        sb.AppendLine("1. **Step 1 — Architecture Audit:** Call `audit_architecture` (`repoPath`, `focusSubpath`, `outputDir`) -> writes `<outputDir>/architecture_map.md`.");
        sb.AppendLine("2. **Step 2 — Product Upgrade Ideation:** Call `ideate_product_upgrades` (`repoPath`, `goal`, `outputDir`) -> synthesizes findings using Business Analyst, Product Owner, and System Architect rubrics and authors `<outputDir>/upgrade_prd.md`.");
        sb.AppendLine("3. **Step 3 — External Research & Backlog Planning:** Call `research_and_plan_backlog` with the authored PRD/focus (`repoPath`, `runWebResearch: true`, `outputDir`) -> writes `<outputDir>/research_brief.md` and `<outputDir>/upgrade_roadmap.md`.");
        sb.AppendLine("4. **Step 4 — Local Change Review:** Call `review_local_changes` (`repoPath`, `baseBranch`, `outputDir`) -> writes `<outputDir>/local_review.md`.");
        sb.AppendLine("5. **Step 5 — Executive Report:** Summarize key findings, top-ROI PRD items, roadmap milestones, any partial warnings, and the generated `audit://artifacts/*` URIs.");
        sb.AppendLine();
        sb.AppendLine("## Active BMAD Rubrics");
        sb.AppendLine($"- Analyst: `{analyst.SourcePath}`");
        sb.AppendLine($"- Product Owner: `{po.SourcePath}`");
        sb.AppendLine($"- Architect: `{architect.SourcePath}`");
        return sb.ToString();
    }

    private string? TryResolveRepoRoot(string? repoPath, string? sessionId = null)
    {
        if (!string.IsNullOrWhiteSpace(repoPath))
        {
            return _options.ResolveTargetRepoRoot(repoPath);
        }

        var tracked = _workspaceResolver?.GetTrackedWorkspace(sessionId);
        if (tracked is not null)
        {
            return tracked.TargetRepoRoot;
        }

        try
        {
            return _options.ResolveTargetRepoRoot(null);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }

    private async Task<string?> TryResolveRepoRootAsync(
        string? repoPath,
        McpServer? mcpServer,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(repoPath))
        {
            return _options.ResolveTargetRepoRoot(repoPath);
        }

        if (_workspaceResolver is not null)
        {
            var tracked = _workspaceResolver.GetTrackedWorkspace(mcpServer?.SessionId);
            if (tracked is not null)
            {
                return tracked.TargetRepoRoot;
            }

            try
            {
                var resolved = await _workspaceResolver.ResolveAsync(mcpServer: mcpServer, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                return resolved.TargetRepoRoot;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or InvalidOperationException)
            {
                return null;
            }
        }

        return TryResolveRepoRoot(null);
    }
}
