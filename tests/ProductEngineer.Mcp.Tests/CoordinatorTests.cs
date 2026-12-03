using Microsoft.Extensions.Logging.Abstractions;
using ProductEngineer.Mcp.Analyzers;
using ProductEngineer.Mcp.Caching;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Compression;
using ProductEngineer.Mcp.Configuration;
using ProductEngineer.Mcp.Prompts;
using ProductEngineer.Mcp.Resources;
using ProductEngineer.Mcp.Tools;
using Xunit;

namespace ProductEngineer.Mcp.Tests;

public sealed class CoordinatorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _repoDir;
    private readonly string _serverBaseDir;
    private readonly string _cacheRootDir;

    public CoordinatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pe-mcp-tests-{Guid.NewGuid():N}");
        _repoDir = Path.Combine(_tempRoot, "target-repo");
        _serverBaseDir = Path.Combine(_tempRoot, "server-bin");
        _cacheRootDir = Path.Combine(_tempRoot, "ext-cache");

        Directory.CreateDirectory(_repoDir);
        Directory.CreateDirectory(Path.Combine(_serverBaseDir, "prompts"));
        Directory.CreateDirectory(Path.Combine(_serverBaseDir, "rules", "ast-grep"));
        Directory.CreateDirectory(_cacheRootDir);

        File.WriteAllText(Path.Combine(_serverBaseDir, "prompts", "analyst.md"), "DEFAULT_ANALYST_PERSONA");
        File.WriteAllText(Path.Combine(_serverBaseDir, "prompts", "product_owner.md"), "DEFAULT_PO_PERSONA");
        File.WriteAllText(Path.Combine(_serverBaseDir, "prompts", "architect.md"), "DEFAULT_ARCHITECT_PERSONA");
        File.WriteAllText(Path.Combine(_serverBaseDir, "rules", "ast-grep", "sample.yml"), "id: sample\nlanguage: csharp\nrule:\n  pattern: catch ($E) {}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directory.
        }
    }

    [Fact]
    public void EnvFileLoader_ParsesCommentsQuotesAndHandlesMissingFiles()
    {
        var missing = EnvFileLoader.ParseFile(Path.Combine(_tempRoot, "does-not-exist.env"));
        Assert.Empty(missing);

        var envFile = Path.Combine(_tempRoot, "sample.env");
        File.WriteAllText(envFile, """
            # Full-line comment

            PLAIN_KEY=plain_value
            INLINE_COMMENT=hello # trailing comment
            DOUBLE_QUOTED="line1\nline2\t\"quoted\""
            SINGLE_QUOTED='literal # not comment'
            export EXPORTED_KEY=exported_val
            """);

        var parsed = EnvFileLoader.ParseFile(envFile);
        Assert.Equal("plain_value", parsed["PLAIN_KEY"]);
        Assert.Equal("hello", parsed["INLINE_COMMENT"]);
        Assert.Equal("line1\nline2\t\"quoted\"", parsed["DOUBLE_QUOTED"]);
        Assert.Equal("literal # not comment", parsed["SINGLE_QUOTED"]);
        Assert.Equal("exported_val", parsed["EXPORTED_KEY"]);
    }

    [Fact]
    public void EnvFileLoader_RespectsProcessPrecedenceThenUserEnvThenServerEnvWithoutReadingRepo()
    {
        var userEnvPath = Path.Combine(_tempRoot, "user-config", ".env");
        Directory.CreateDirectory(Path.GetDirectoryName(userEnvPath)!);
        File.WriteAllText(userEnvPath, """
            SHARED_KEY=from_user_env
            USER_ONLY=user_val
            PROCESS_WINS=from_user_env
            """);

        File.WriteAllText(Path.Combine(_serverBaseDir, ".env"), """
            SHARED_KEY=from_server_env
            SERVER_ONLY=server_val
            PROCESS_WINS=from_server_env
            """);

        File.WriteAllText(Path.Combine(_repoDir, ".env"), """
            REPO_ONLY=should_not_be_loaded
            """);

        var processEnv = new Dictionary<string, string>(EnvFileLoader.EnvironmentKeyComparer)
        {
            ["PROCESS_WINS"] = "from_process"
        };

        var merged = EnvFileLoader.BuildMergedEnvironment(_serverBaseDir, _repoDir, processEnv, userEnvPath);

        Assert.Equal("from_process", merged["PROCESS_WINS"]);
        Assert.Equal("from_user_env", merged["SHARED_KEY"]);
        Assert.Equal("user_val", merged["USER_ONLY"]);
        Assert.Equal("server_val", merged["SERVER_ONLY"]);
        Assert.False(merged.ContainsKey("REPO_ONLY"));
    }

    [Fact]
    public async Task PathResolution_UsesExternalCacheByDefaultAllowsOptInOutputDirAndBlocksTraversal()
    {
        var subdir = Path.Combine(_repoDir, "src", "api");
        Directory.CreateDirectory(subdir);

        var siblingEvil = Path.Combine(_tempRoot, "target-repo-evil");
        Directory.CreateDirectory(siblingEvil);

        var options = CreateOptions();
        var resolver = CreateWorkspaceResolver(options);

        var defaultResolved = await resolver.ResolveAsync();
        Assert.Equal(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(_repoDir)), defaultResolved.TargetRepoRoot);
        Assert.True(defaultResolved.IsExternalCache);
        Assert.StartsWith(_cacheRootDir, defaultResolved.EffectiveOutputDir, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_repoDir, ".product-audit")));

        var explicitSubdir = await resolver.ResolveAsync(repoPath: subdir);
        Assert.Equal(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(subdir)), explicitSubdir.TargetRepoRoot);

        var customOut = await resolver.ResolveAsync(outputDir: ".squad/decisions/inbox");
        Assert.False(customOut.IsExternalCache);
        Assert.Equal(Path.Combine(_repoDir, ".squad", "decisions", "inbox"), customOut.EffectiveOutputDir);

        var validFocus = CoordinatorOptions.ResolveSafeSubpath(_repoDir, "src/api", "focusSubpath");
        Assert.Equal(subdir, validFocus);

        Assert.Throws<UnauthorizedAccessException>(() =>
            CoordinatorOptions.ResolveSafeSubpath(_repoDir, "../outside", "focusSubpath"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            CoordinatorOptions.ResolveSafeSubpath(_repoDir, "src/../../outside", "focusSubpath"));
        Assert.Throws<UnauthorizedAccessException>(() =>
            CoordinatorOptions.ResolveSafeSubpath(_repoDir, siblingEvil, "focusSubpath"));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            resolver.ResolveAsync(outputDir: "../../escape"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            resolver.ResolveAsync(outputDir: siblingEvil));
    }

    [Fact]
    public async Task BmadPrompts_PrefersRepoBmadOverrideAndFallsBackToBundledPrompts()
    {
        var options = CreateOptions();
        var prompts = new BmadPrompts(options);

        var fallback = prompts.LoadPersona("analyst.md", _repoDir);
        Assert.False(fallback.IsRepoOverride);
        Assert.Equal("DEFAULT_ANALYST_PERSONA", fallback.Content);

        Directory.CreateDirectory(Path.Combine(_repoDir, ".bmad"));
        File.WriteAllText(Path.Combine(_repoDir, ".bmad", "analyst.md"), "REPO_BMAD_ANALYST_OVERRIDE");

        var overridden = prompts.LoadPersona("analyst.md", _repoDir);
        Assert.True(overridden.IsRepoOverride);
        Assert.Equal("REPO_BMAD_ANALYST_OVERRIDE", overridden.Content);

        var fullWorkflow = await prompts.RunFullProductAudit(_repoDir, "Improve latency");
        Assert.Contains("audit_architecture", fullWorkflow, StringComparison.Ordinal);
        Assert.Contains("ideate_product_upgrades", fullWorkflow, StringComparison.Ordinal);
        Assert.Contains("research_and_plan_backlog", fullWorkflow, StringComparison.Ordinal);
        Assert.Contains("review_local_changes", fullWorkflow, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckHealth_ReportsPathsFlagsOptimizationLayersAndDownstreamProbes()
    {
        Directory.CreateDirectory(Path.Combine(_repoDir, ".bmad"));
        Directory.CreateDirectory(Path.Combine(_repoDir, ".squad"));

        var options = CreateOptions();
        options.BifrostGatewayUrl = "http://127.0.0.1:8080";
        var downstream = new FakeDownstreamMcpManager();
        var cli = new FakeCliProcessRunner(new Dictionary<string, string?>
        {
            ["git"] = "/usr/bin/git",
            ["npx"] = "/opt/homebrew/bin/npx",
            ["uvx"] = "/opt/homebrew/bin/uvx",
            ["rtk"] = "/opt/homebrew/bin/rtk",
            ["pr-agent"] = null
        });

        var tools = CreateTools(options, downstream, cli);
        var result = await tools.CheckHealthAsync(_repoDir, probeDownstreamMcps: true);

        Assert.Contains(_repoDir, result, StringComparison.Ordinal);
        Assert.Contains("**Transport:** `stdio`", result, StringComparison.Ordinal);
        Assert.Contains("**External Cache Directory:**", result, StringComparison.Ordinal);
        Assert.Contains(_cacheRootDir, result, StringComparison.Ordinal);
        Assert.Contains("`.bmad/` Present:** `True`", result, StringComparison.Ordinal);
        Assert.Contains("`.squad/` Present:** `True`", result, StringComparison.Ordinal);
        Assert.Contains("OPTIONAL (MISSING)", result, StringComparison.Ordinal);
        Assert.Contains("## Optimization Layers Status", result, StringComparison.Ordinal);
        Assert.Contains("RTK CLI Compression (`rtk`) | ACTIVE", result, StringComparison.Ordinal);
        Assert.Contains("AI Gateway (`Bifrost`) | CONFIGURED", result, StringComparison.Ordinal);
        Assert.Contains("`CodebaseMemory` | OK | 2 | get_architecture, get_graph", result, StringComparison.Ordinal);
        Assert.Contains("`Repomix` | OK | 1 | pack_codebase", result, StringComparison.Ordinal);
        Assert.Contains("`Serena` | OK | 2 | get_symbols_overview, list_dir", result, StringComparison.Ordinal);
        Assert.Contains("`TaskMaster` | OK | 3 | research, parse_prd, analyze_project_complexity", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuditArchitecture_FullDepthWritesCustomOutputDirAndSurvivesPartialFailure()
    {
        Directory.CreateDirectory(Path.Combine(_repoDir, ".serena", "memories"));
        File.WriteAllText(Path.Combine(_repoDir, ".serena", "memories", "arch.md"), "Serena memory note.");

        var options = CreateOptions();
        options.MaxInlineResponseChars = 1500;

        var downstream = new FakeDownstreamMcpManager
        {
            RepomixCallHandler = (_, _) => new DownstreamToolCallResult(
                false,
                string.Empty,
                Warning: "Repomix process exited unexpectedly."),
            SerenaCallHandler = (_, _) => new DownstreamToolCallResult(
                true,
                new string('S', 2200),
                ResolvedToolName: "get_symbols_overview")
        };

        var cli = new FakeCliProcessRunner(new Dictionary<string, string?> { ["git"] = "/usr/bin/git" })
        {
            RunHandler = (_, args, _) =>
            {
                if (args.Contains("log"))
                {
                    return new CliProcessResult(true, 0, "abc1234 Initial commit", string.Empty);
                }

                if (args.Contains("ls-files"))
                {
                    return new CliProcessResult(true, 0, "src/Program.cs\nREADME.md", string.Empty);
                }

                return new CliProcessResult(false, 128, string.Empty, "not a git repo");
            }
        };

        var tools = CreateTools(options, downstream, cli);

        var response = await tools.AuditArchitectureAsync(_repoDir, outputDir: "custom-audit", auditDepth: "full");

        var artifactPath = Path.Combine(_repoDir, "custom-audit", "architecture_map.md");
        Assert.True(File.Exists(artifactPath));

        var saved = await File.ReadAllTextAsync(artifactPath);
        Assert.Contains("Warnings (Partial-Failure Resilience)", saved, StringComparison.Ordinal);
        Assert.Contains("Repomix process exited unexpectedly.", saved, StringComparison.Ordinal);
        Assert.Contains("Serena memory note.", saved, StringComparison.Ordinal);
        Assert.Contains("abc1234 Initial commit", saved, StringComparison.Ordinal);
        Assert.Contains("## Execution & Efficiency Metrics", saved, StringComparison.Ordinal);
        Assert.Contains(new string('S', 2200), saved, StringComparison.Ordinal);

        Assert.True(response.Length <= options.MaxInlineResponseChars);
        Assert.Contains("Response truncated", response, StringComparison.Ordinal);
        Assert.Contains("audit://artifacts/architecture_map.md", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GitFingerprintAndCache_HitsOnUnchangedRepoInvalidatesOnChangeAndDetectsDelta()
    {
        var realCli = new CliProcessRunner();
        await InitTempGitRepoAsync(realCli, _repoDir);

        var options = CreateOptions();
        options.SemgrepCommand = string.Empty;
        var downstream = new FakeDownstreamMcpManager();
        var tools = CreateTools(options, downstream, realCli);
        var expectedHash = WorkspaceResolver.ComputeWorkspaceHash(_repoDir);
        var expectedCacheDir = Path.Combine(_cacheRootDir, "workspaces", expectedHash);

        // 1. First audit -> cache miss, invokes Tier 1 and writes .state.json in external cache (zero repo footprint)
        var first = await tools.AuditArchitectureAsync(_repoDir);
        Assert.DoesNotContain("[CACHE HIT]", first, StringComparison.Ordinal);
        Assert.Equal(1, downstream.CodebaseMemoryCalls);
        Assert.True(File.Exists(Path.Combine(expectedCacheDir, ".state.json")));
        Assert.True(File.Exists(Path.Combine(expectedCacheDir, "architecture_map.md")));
        Assert.True(File.Exists(Path.Combine(expectedCacheDir, "workspace.json")));
        Assert.False(Directory.Exists(Path.Combine(_repoDir, ".product-audit")));

        var gitStatusAfterFirst = await realCli.RunAsync("git", ["status", "--porcelain"], _repoDir);
        Assert.True(gitStatusAfterFirst.Success);
        Assert.True(string.IsNullOrWhiteSpace(gitStatusAfterFirst.StandardOutput));

        // 2. Second audit with no changes -> fast [CACHE HIT] with zero downstream calls
        var second = await tools.AuditArchitectureAsync(_repoDir);
        Assert.StartsWith("[CACHE HIT]", second, StringComparison.Ordinal);
        Assert.Equal(1, downstream.CodebaseMemoryCalls);

        // 3. forceRefresh=true -> bypasses cache
        var forced = await tools.AuditArchitectureAsync(_repoDir, forceRefresh: true);
        Assert.DoesNotContain("[CACHE HIT]", forced, StringComparison.Ordinal);
        Assert.Equal(2, downstream.CodebaseMemoryCalls);

        // 4. Modify and commit a file -> invalidates cache and triggers delta mode
        File.WriteAllText(Path.Combine(_repoDir, "changed.cs"), "public class Changed {}");
        await RunGitAsync(realCli, _repoDir, "add", "changed.cs");
        await RunGitAsync(realCli, _repoDir, "commit", "-m", "Add changed.cs");

        var afterCommit = await tools.AuditArchitectureAsync(_repoDir);
        Assert.DoesNotContain("[CACHE HIT]", afterCommit, StringComparison.Ordinal);
        Assert.Equal(3, downstream.CodebaseMemoryCalls);
        Assert.Contains("Incremental Delta Since", afterCommit, StringComparison.Ordinal);
        Assert.Contains("changed.cs", afterCommit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuditArchitecture_TieredEscalation_UsesCodebaseMemoryInAutoWithoutRepomix()
    {
        var options = CreateOptions();
        var downstream = new FakeDownstreamMcpManager();
        var cli = new FakeCliProcessRunner(new Dictionary<string, string?> { ["git"] = "/usr/bin/git" });
        var tools = CreateTools(options, downstream, cli);

        // "auto" with Tier 1 healthy -> skips Serena and Repomix
        var autoResult = await tools.AuditArchitectureAsync(_repoDir, auditDepth: "auto");
        Assert.Equal(1, downstream.CodebaseMemoryCalls);
        Assert.Equal(0, downstream.SerenaCalls);
        Assert.Equal(0, downstream.RepomixCalls);
        Assert.Contains("tier1:codebase-memory", autoResult, StringComparison.Ordinal);

        // "deep" -> calls Serena, still skips Repomix
        var deepResult = await tools.AuditArchitectureAsync(_repoDir, auditDepth: "deep", forceRefresh: true);
        Assert.Equal(1, downstream.SerenaCalls);
        Assert.Equal(0, downstream.RepomixCalls);
        Assert.Contains("tier2:serena", deepResult, StringComparison.Ordinal);

        // "full" -> calls Repomix with compress=true
        var fullResult = await tools.AuditArchitectureAsync(_repoDir, auditDepth: "full", forceRefresh: true);
        Assert.Equal(1, downstream.RepomixCalls);
        Assert.True(downstream.LastRepomixCompressFlag);
        Assert.Contains("tier3:repomix", fullResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RtkCommandWrapper_WrapsEligibleCommandsSkipsFingerprintCommandsAndFallsBack()
    {
        var options = CreateOptions();
        var calls = new List<(string FileName, string[] Args)>();
        var failRtk = false;

        var cli = new FakeCliProcessRunner(new Dictionary<string, string?>
        {
            ["git"] = "/usr/bin/git",
            ["rtk"] = "/opt/homebrew/bin/rtk"
        })
        {
            RunHandler = (file, args, _) =>
            {
                calls.Add((file, [.. args]));
                if (file == "/opt/homebrew/bin/rtk" && failRtk)
                {
                    return new CliProcessResult(false, 1, string.Empty, "rtk wrapper error");
                }

                return new CliProcessResult(true, 0, "ok-output", string.Empty);
            }
        };

        var wrapper = new RtkCommandWrapper(cli, options, NullLogger<RtkCommandWrapper>.Instance);
        Assert.True(wrapper.IsAvailable);

        // Machine-parsed git commands must NOT be wrapped
        Assert.False(wrapper.ShouldWrap("git", ["rev-parse", "HEAD"]));
        Assert.False(wrapper.ShouldWrap("git", ["status", "--porcelain"]));
        Assert.False(wrapper.ShouldWrap("git", ["diff", "--name-only", "a..b"]));
        Assert.False(wrapper.ShouldWrap("semgrep", ["scan", "--json"]));

        // Eligible commands ARE wrapped
        Assert.True(wrapper.ShouldWrap("git", ["log", "-n", "15", "--oneline"]));
        Assert.True(wrapper.ShouldWrap("git", ["diff", "HEAD"]));
        Assert.True(wrapper.ShouldWrap("dotnet", ["test"]));

        var wrappedRes = await wrapper.RunAsync("git", ["log", "-n", "5"], _repoDir);
        Assert.True(wrappedRes.Success);
        Assert.True(wrappedRes.RtkWrapped);
        Assert.False(wrappedRes.RtkFallback);
        Assert.Equal("/opt/homebrew/bin/rtk", calls[^1].FileName);

        // On RTK failure -> transparent fallback to raw command
        failRtk = true;
        var fallbackRes = await wrapper.RunAsync("git", ["diff", "HEAD"], _repoDir);
        Assert.True(fallbackRes.Success);
        Assert.False(fallbackRes.RtkWrapped);
        Assert.True(fallbackRes.RtkFallback);
        Assert.Equal("git", calls[^1].FileName);
    }

    [Fact]
    public void DeterministicAuditService_ParsesSemgrepJsonAndCapsMarkdownTableAt50()
    {
        var resultsArray = Enumerable.Range(1, 55).Select(i => new
        {
            check_id = $"rule-{i}",
            path = Path.Combine(_repoDir, "src", $"File{i}.cs"),
            start = new { line = i },
            extra = new
            {
                severity = i <= 5 ? "INFO" : (i == 55 ? "ERROR" : "WARNING"),
                message = $"Finding {i}"
            }
        });

        var json = System.Text.Json.JsonSerializer.Serialize(new { results = resultsArray });
        var parsed = DeterministicAuditService.ParseSemgrepJson(json, _repoDir);

        Assert.Equal(55, parsed.Count);
        Assert.Equal("ERROR", parsed[0].Severity);
        Assert.Equal("src/File55.cs", parsed[0].FilePath);

        var report = new DeterministicAuditReport(parsed, "Unavailable", "OK via local CLI (55 findings)", [], []);
        var markdown = DeterministicAuditService.FormatMarkdown(report, maxFindings: 50);

        Assert.Contains("Showing top 50 of 55 findings", markdown, StringComparison.Ordinal);
        Assert.Contains("rule-55", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdeateAndResearch_AutoDetectsDependenciesUsesContext7AndFallsBackToTaskMaster()
    {
        File.WriteAllText(Path.Combine(_repoDir, "App.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="ModelContextProtocol" Version="2.4.0" />
                <PackageReference Include="Serilog" Version="4.0.0" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(_repoDir, "package.json"), """
            {
              "dependencies": {
                "repomix": "^1.0.0"
              }
            }
            """);

        var detected = ProductEngineerTools.DetectProjectDependencies(_repoDir, "Upgrade ModelContextProtocol server");
        Assert.Equal("ModelContextProtocol", detected[0]);
        Assert.Contains("repomix", detected);

        var options = CreateOptions();
        var downstream = new FakeDownstreamMcpManager
        {
            Context7CallHandler = (tool, args) => tool.Contains("resolve", StringComparison.OrdinalIgnoreCase)
                ? new DownstreamToolCallResult(true, "/modelcontextprotocol/csharp-sdk", ResolvedToolName: "resolve-library-id")
                : new DownstreamToolCallResult(true, "Use McpServerTool attributes in v2.4.0.", ResolvedToolName: "query-docs"),
            TaskMasterCallHandler = (tool, _) => tool switch
            {
                "research" => new DownstreamToolCallResult(true, "External architecture findings.", ResolvedToolName: "research"),
                "parse_prd" => new DownstreamToolCallResult(true, "1. Implement X\n2. Test X", ResolvedToolName: "parse_prd"),
                "analyze_project_complexity" => new DownstreamToolCallResult(false, string.Empty, Warning: "Complexity timed out"),
                _ => new DownstreamToolCallResult(false, string.Empty, Warning: "Unknown")
            }
        };
        var cli = new FakeCliProcessRunner(new Dictionary<string, string?> { ["git"] = "/usr/bin/git" });
        var tools = CreateTools(options, downstream, cli);

        var ideation = await tools.IdeateProductUpgradesAsync(_repoDir, goal: "Add health checks");
        Assert.Contains("Lightweight fallback", ideation, StringComparison.Ordinal);
        Assert.Contains("DEFAULT_ANALYST_PERSONA", ideation, StringComparison.Ordinal);

        // Library-focused PRD covered by Context7 -> skips redundant Task Master research
        await tools.ResearchAndPlanBacklogAsync(
            "Update ModelContextProtocol tool attribute usage",
            _repoDir,
            runWebResearch: true,
            outputDir: "c7-only",
            targetLibraries: ["ModelContextProtocol"]);
        Assert.Equal(0, downstream.TaskMasterResearchCalls);
        var c7Brief = await File.ReadAllTextAsync(Path.Combine(_repoDir, "c7-only", "research_brief.md"));
        Assert.Contains("Use McpServerTool attributes in v2.4.0.", c7Brief, StringComparison.Ordinal);

        // Broad architecture PRD -> invokes Task Master research after Context7
        var planSummary = await tools.ResearchAndPlanBacklogAsync(
            "Upgrade architecture and scalability roadmap for ModelContextProtocol",
            _repoDir,
            runWebResearch: true,
            outputDir: "custom-audit");
        Assert.Equal(1, downstream.TaskMasterResearchCalls);

        var roadmapPath = Path.Combine(_repoDir, "custom-audit", "upgrade_roadmap.md");
        Assert.True(File.Exists(roadmapPath));
        var roadmap = await File.ReadAllTextAsync(roadmapPath);
        Assert.Contains("1. Implement X", roadmap, StringComparison.Ordinal);
        Assert.Contains("Complexity timed out", roadmap, StringComparison.Ordinal);
        Assert.Contains("## Execution & Efficiency Metrics", roadmap, StringComparison.Ordinal);
        Assert.Contains("Research & Backlog Planning Complete", planSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReviewLocalChanges_ScansModifiedFilesWithStaticToolsFallsBackToGitAndReadsResource()
    {
        File.WriteAllText(Path.Combine(_repoDir, "Program.cs"), "Console.Error.WriteLine(\"ok\");");

        var options = CreateOptions();
        var downstream = new FakeDownstreamMcpManager();
        var cli = new FakeCliProcessRunner(new Dictionary<string, string?>
        {
            ["git"] = "/usr/bin/git",
            ["pr-agent"] = null
        })
        {
            RunHandler = (_, args, _) =>
            {
                if (args.Contains("--porcelain"))
                {
                    return new CliProcessResult(true, 0, " M Program.cs", string.Empty);
                }

                if (args.Contains("status"))
                {
                    return new CliProcessResult(true, 0, " M Program.cs", string.Empty);
                }

                if (args.Contains("--stat"))
                {
                    return new CliProcessResult(true, 0, " Program.cs | 2 +-", string.Empty);
                }

                return new CliProcessResult(true, 0, "+Console.Error.WriteLine(\"ok\");", string.Empty);
            }
        };

        var resolver = CreateWorkspaceResolver(options);
        var tools = CreateTools(options, downstream, cli, resolver);

        var summary = await tools.ReviewLocalChangesAsync(_repoDir, baseBranch: "main");
        var expectedHash = WorkspaceResolver.ComputeWorkspaceHash(_repoDir);
        var reviewPath = Path.Combine(_cacheRootDir, "workspaces", expectedHash, "local_review.md");
        Assert.True(File.Exists(reviewPath));
        Assert.False(Directory.Exists(Path.Combine(_repoDir, ".product-audit")));

        var savedReview = await File.ReadAllTextAsync(reviewPath);
        Assert.Contains("Zero-Cost Static & AST Findings (Modified Files)", savedReview, StringComparison.Ordinal);
        Assert.Contains("git` fallback review rubric", savedReview, StringComparison.Ordinal);
        Assert.Contains("M Program.cs", savedReview, StringComparison.Ordinal);
        Assert.Contains("## Execution & Efficiency Metrics", savedReview, StringComparison.Ordinal);
        Assert.Contains("Local Change Review Complete", summary, StringComparison.Ordinal);

        var resources = new AuditArtifactResources(resolver);
        var resourceContent = await resources.ReadArtifactAsync("local_review.md");
        Assert.Contains("M Program.cs", resourceContent, StringComparison.Ordinal);

        var workspaceScoped = await resources.ReadWorkspaceArtifactAsync(expectedHash, "local_review.md");
        Assert.Contains("M Program.cs", workspaceScoped, StringComparison.Ordinal);

        await Assert.ThrowsAsync<ArgumentException>(() => resources.ReadArtifactAsync("../secrets.txt"));
        await Assert.ThrowsAsync<ArgumentException>(() => resources.ReadArtifactAsync("unknown.md"));
        await Assert.ThrowsAsync<ArgumentException>(() => resources.ReadWorkspaceArtifactAsync("invalid-hash", "local_review.md"));
    }

    [Fact]
    public async Task PayloadCompressorAndGatewayRouting_CompactDeduplicateTruncateAndInjectWithoutClobbering()
    {
        var options = CreateOptions();
        options.EnableHeadroomCompression = true;
        options.HeadroomMcpCommand = "headroom";
        options.HeadroomMinChars = 50;
        options.BifrostGatewayUrl = "http://127.0.0.1:8080/";

        var downstream = new FakeDownstreamMcpManager
        {
            HeadroomCallHandler = (_, _) => new DownstreamToolCallResult(
                true,
                "Compressed summary [CCR Ref: ccr_abc123]\nlineA\nlineA\nlineA\nlineA",
                ResolvedToolName: "headroom_compress")
        };

        var compressor = new PayloadCompressor(options, downstream, NullLogger<PayloadCompressor>.Instance);
        var largeInput = new string('X', 400);
        var res = await compressor.CompressAsync(largeInput, _repoDir, "architecture_map.md", maxInlineChars: 160);

        Assert.True(res.UsedHeadroom);
        Assert.Equal("ccr_abc123", res.HeadroomRefId);
        Assert.Contains("repeated 3 more times", res.Content, StringComparison.Ordinal);

        var longNative = string.Join("\n", Enumerable.Range(1, 50).Select(i => $"Line {i} " + new string('Z', 30)));
        options.EnableHeadroomCompression = false;
        var truncated = await compressor.CompressAsync(longNative, _repoDir, "upgrade_roadmap.md", maxInlineChars: 220);
        Assert.True(truncated.Truncated);
        Assert.True(truncated.Content.Length <= 220);
        Assert.Contains("audit://artifacts/upgrade_roadmap.md", truncated.Content, StringComparison.Ordinal);

        // GatewayRoutingConfigurator: injects unset vars, preserves explicit user overrides
        var configurator = new GatewayRoutingConfigurator(options);
        var baseEnv = new Dictionary<string, string>(EnvFileLoader.EnvironmentKeyComparer)
        {
            ["OPENAI_BASE_URL"] = "https://custom.openai.example/v1"
        };

        var routed = configurator.ApplyGatewayRouting(baseEnv, _repoDir, "a1b2c3d");
        Assert.Equal("https://custom.openai.example/v1", routed["OPENAI_BASE_URL"]);
        Assert.Equal("http://127.0.0.1:8080", routed["ANTHROPIC_BASE_URL"]);
        Assert.Equal("target-repo:a1b2c3d", routed["BIFROST_CACHE_NAMESPACE"]);
    }

    private CoordinatorOptions CreateOptions() => new()
    {
        DefaultTargetRepoRoot = _repoDir,
        DefaultOutputDir = ".product-audit",
        CacheRootDir = _cacheRootDir,
        ServerBaseDirectory = _serverBaseDir,
        TimeoutSeconds = 30
    };

    private static WorkspaceResolver CreateWorkspaceResolver(
        CoordinatorOptions options,
        TransportOptions? transportOptions = null) =>
        new(
            options,
            transportOptions ?? new TransportOptions(),
            NullLogger<WorkspaceResolver>.Instance);

    private static ProductEngineerTools CreateTools(
        CoordinatorOptions options,
        IDownstreamMcpManager downstream,
        ICliProcessRunner cli,
        WorkspaceResolver? workspaceResolver = null)
    {
        var transportOptions = new TransportOptions();
        var resolver = workspaceResolver ?? CreateWorkspaceResolver(options, transportOptions);
        var rtk = new RtkCommandWrapper(cli, options, NullLogger<RtkCommandWrapper>.Instance);
        var fingerprint = new GitFingerprintService(cli, options);
        var stateStore = new AuditStateStore(NullLogger<AuditStateStore>.Instance);
        var deterministic = new DeterministicAuditService(options, downstream, cli, NullLogger<DeterministicAuditService>.Instance);
        var compressor = new PayloadCompressor(options, downstream, NullLogger<PayloadCompressor>.Instance);
        var gateway = new GatewayRoutingConfigurator(options);
        var prompts = new BmadPrompts(options, resolver);

        return new ProductEngineerTools(
            options,
            transportOptions,
            resolver,
            downstream,
            cli,
            rtk,
            fingerprint,
            stateStore,
            deterministic,
            compressor,
            gateway,
            prompts,
            NullLogger<ProductEngineerTools>.Instance);
    }

    private static async Task InitTempGitRepoAsync(CliProcessRunner cli, string repoDir)
    {
        await RunGitAsync(cli, repoDir, "init");
        await RunGitAsync(cli, repoDir, "config", "user.email", "test@example.com");
        await RunGitAsync(cli, repoDir, "config", "user.name", "Test User");
        await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "# Test Repo\n");
        await RunGitAsync(cli, repoDir, "add", "README.md");
        await RunGitAsync(cli, repoDir, "commit", "-m", "Initial commit");
    }

    private static async Task RunGitAsync(CliProcessRunner cli, string repoDir, params string[] args)
    {
        var res = await cli.RunAsync("git", args, repoDir, timeout: TimeSpan.FromSeconds(10));
        Assert.True(res.Success, $"git {string.Join(' ', args)} failed: {res.StandardError}");
    }

    private sealed class FakeDownstreamMcpManager : IDownstreamMcpManager
    {
        public int CodebaseMemoryCalls { get; private set; }
        public int SerenaCalls { get; private set; }
        public int RepomixCalls { get; private set; }
        public int TaskMasterResearchCalls { get; private set; }
        public bool LastRepomixCompressFlag { get; private set; }

        public Func<IReadOnlyList<string>, IReadOnlyDictionary<string, object?>, DownstreamToolCallResult>? CodebaseMemoryCallHandler { get; set; }
        public Func<IReadOnlyList<string>, IReadOnlyDictionary<string, object?>, DownstreamToolCallResult>? RepomixCallHandler { get; set; }
        public Func<IReadOnlyList<string>, IReadOnlyDictionary<string, object?>, DownstreamToolCallResult>? SerenaCallHandler { get; set; }
        public Func<string, IReadOnlyDictionary<string, object?>, DownstreamToolCallResult>? Context7CallHandler { get; set; }
        public Func<string, IReadOnlyDictionary<string, object?>, DownstreamToolCallResult>? TaskMasterCallHandler { get; set; }
        public Func<string, IReadOnlyDictionary<string, object?>, DownstreamToolCallResult>? HeadroomCallHandler { get; set; }

        public Task<DownstreamProbeResult> ProbeServerAsync(
            DownstreamServerKind server,
            string targetRepoRoot,
            CancellationToken cancellationToken = default)
        {
            var tools = server switch
            {
                DownstreamServerKind.CodebaseMemory => new[] { "get_architecture", "get_graph" },
                DownstreamServerKind.Repomix => new[] { "pack_codebase" },
                DownstreamServerKind.Serena => new[] { "get_symbols_overview", "list_dir" },
                DownstreamServerKind.TaskMaster => new[] { "research", "parse_prd", "analyze_project_complexity" },
                DownstreamServerKind.Context7 => new[] { "resolve-library-id", "query-docs" },
                DownstreamServerKind.AstGrep => new[] { "find_code_by_rule" },
                _ => Array.Empty<string>()
            };

            return Task.FromResult(new DownstreamProbeResult(server, true, tools.Length, tools));
        }

        public Task<DownstreamToolCallResult> CallToolAsync(
            DownstreamServerKind server,
            string targetRepoRoot,
            IReadOnlyList<string> candidateToolNames,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default)
        {
            switch (server)
            {
                case DownstreamServerKind.CodebaseMemory:
                    CodebaseMemoryCalls++;
                    return Task.FromResult(CodebaseMemoryCallHandler is not null
                        ? CodebaseMemoryCallHandler(candidateToolNames, arguments)
                        : new DownstreamToolCallResult(true, "Graph architecture nodes=42, edges=98", ResolvedToolName: "get_architecture"));

                case DownstreamServerKind.Serena:
                    SerenaCalls++;
                    return Task.FromResult(SerenaCallHandler is not null
                        ? SerenaCallHandler(candidateToolNames, arguments)
                        : new DownstreamToolCallResult(true, "Serena symbols overview", ResolvedToolName: "get_symbols_overview"));

                case DownstreamServerKind.Repomix:
                    RepomixCalls++;
                    LastRepomixCompressFlag = arguments.TryGetValue("compress", out var c) && c is true;
                    return Task.FromResult(RepomixCallHandler is not null
                        ? RepomixCallHandler(candidateToolNames, arguments)
                        : new DownstreamToolCallResult(true, "Repomix compressed pack", ResolvedToolName: "pack_codebase"));

                case DownstreamServerKind.Context7:
                    return Task.FromResult(Context7CallHandler is not null
                        ? Context7CallHandler(candidateToolNames.FirstOrDefault() ?? string.Empty, arguments)
                        : new DownstreamToolCallResult(false, string.Empty, Warning: "Context7 unavailable"));

                case DownstreamServerKind.TaskMaster:
                    var tmTool = candidateToolNames.FirstOrDefault() ?? string.Empty;
                    if (tmTool == "research")
                    {
                        TaskMasterResearchCalls++;
                    }

                    return Task.FromResult(TaskMasterCallHandler is not null
                        ? TaskMasterCallHandler(tmTool, arguments)
                        : new DownstreamToolCallResult(true, $"Fake output for {server}", ResolvedToolName: tmTool));

                case DownstreamServerKind.Headroom:
                    return Task.FromResult(HeadroomCallHandler is not null
                        ? HeadroomCallHandler(candidateToolNames.FirstOrDefault() ?? string.Empty, arguments)
                        : new DownstreamToolCallResult(false, string.Empty, Warning: "Headroom disabled"));

                default:
                    return Task.FromResult(new DownstreamToolCallResult(true, $"Fake output for {server}", ResolvedToolName: candidateToolNames.FirstOrDefault()));
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeCliProcessRunner : ICliProcessRunner
    {
        private readonly IReadOnlyDictionary<string, string?> _paths;

        public FakeCliProcessRunner(IReadOnlyDictionary<string, string?> paths)
        {
            _paths = paths;
        }

        public Func<string, IReadOnlyList<string>, string, CliProcessResult>? RunHandler { get; set; }

        public Task<CliProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string>? environmentVariables = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (RunHandler is not null)
            {
                return Task.FromResult(RunHandler(fileName, arguments, workingDirectory));
            }

            return Task.FromResult(new CliProcessResult(true, 0, string.Empty, string.Empty));
        }

        public string? ResolveExecutableOnPath(string executableName) =>
            _paths.TryGetValue(executableName, out var path) ? path : null;
    }
}
