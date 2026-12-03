using System.Security.Cryptography;
using System.Text;

namespace ProductEngineer.Mcp.Configuration;

/// <summary>
/// Runtime configuration, feature flags, pinned downstream overrides, and canonical path-safety helpers.
/// </summary>
public sealed class CoordinatorOptions
{
    public const int DefaultTimeoutSeconds = 120;
    public const int DefaultMaxInlineResponseChars = 18_000;
    public const int DefaultIncrementalDeltaFileThreshold = 25;
    public const int DefaultHeadroomMinChars = 6_000;
    public const string DefaultOutputDirectoryName = ".product-audit";

    public string? DefaultTargetRepoRoot { get; set; }
    public string DefaultOutputDir { get; set; } = DefaultOutputDirectoryName;
    public string? CacheRootDir { get; set; }
    public int TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;
    public string ServerBaseDirectory { get; set; } = AppContext.BaseDirectory;
    public int MaxInlineResponseChars { get; set; } = DefaultMaxInlineResponseChars;

    // Layer 1-6 Optimization Flags & Thresholds
    public bool EnableRtkCompression { get; set; } = true;
    public string? RtkBinaryPath { get; set; }
    public bool EnableBackgroundPrewarm { get; set; }
    public bool EnableDownstreamMcps { get; set; } = true;
    public int IncrementalDeltaFileThreshold { get; set; } = DefaultIncrementalDeltaFileThreshold;
    public bool EnableHeadroomCompression { get; set; }
    public int HeadroomMinChars { get; set; } = DefaultHeadroomMinChars;
    public string? BifrostGatewayUrl { get; set; }
    public string? HeadroomProxyUrl { get; set; }

    // Pinned Downstream Binary Overrides
    public string CodebaseMemoryCommand { get; set; } = "codebase-memory-mcp";
    public string[] CodebaseMemoryArguments { get; set; } = [];

    public string SerenaCommand { get; set; } = "uvx";
    public string[] SerenaArguments { get; set; } = ["serena", "start-mcp-server"];

    public string RepomixCommand { get; set; } = "npx";
    public string[] RepomixArguments { get; set; } = ["-y", "repomix", "--mcp"];

    public string TaskMasterCommand { get; set; } = "npx";
    public string[] TaskMasterArguments { get; set; } = ["-y", "task-master-ai"];

    public string AstGrepMcpCommand { get; set; } = "uvx";
    public string[] AstGrepMcpArguments { get; set; } = ["ast-grep-mcp"];
    public string AstGrepCliCommand { get; set; } = "ast-grep";

    public string SemgrepCommand { get; set; } = "semgrep";
    public string? SemgrepMcpCommand { get; set; }
    public string[] SemgrepMcpArguments { get; set; } = [];

    public string Context7Command { get; set; } = "npx";
    public string[] Context7Arguments { get; set; } = ["-y", "@upstash/context7-mcp"];

    public string? HeadroomMcpCommand { get; set; }
    public string[] HeadroomMcpArguments { get; set; } = [];

    public string PrAgentCommand { get; set; } = "pr-agent";

    /// <summary>
    /// Creates <see cref="CoordinatorOptions"/> populated from process environment variables.
    /// </summary>
    public static CoordinatorOptions FromEnvironment()
    {
        var timeoutSeconds = ReadPositiveInt("COORDINATOR_TIMEOUT_SECONDS", DefaultTimeoutSeconds);
        var maxInlineChars = ReadPositiveInt("MAX_INLINE_CHARS", DefaultMaxInlineResponseChars);
        var deltaThreshold = ReadPositiveInt("INCREMENTAL_DELTA_THRESHOLD", DefaultIncrementalDeltaFileThreshold);
        var headroomMinChars = ReadPositiveInt("HEADROOM_MIN_CHARS", DefaultHeadroomMinChars);

        var outputDir = ReadTrimmedEnv("PRODUCT_AUDIT_DIR");
        var targetRepoRoot = ReadTrimmedEnv("TARGET_REPO_ROOT");
        var cacheRootDir = ReadTrimmedEnv("PRODUCT_AUDIT_CACHE_DIR");

        var (cbmCmd, cbmArgs) = ParseCommandOverride("CODEBASE_MEMORY_CMD", "CODEBASE_MEMORY_ARGS", "codebase-memory-mcp", []);
        var (serenaCmd, serenaArgs) = ParseCommandOverride("SERENA_CMD", "SERENA_ARGS", "uvx", ["serena", "start-mcp-server"]);
        var (repomixCmd, repomixArgs) = ParseCommandOverride("REPOMIX_CMD", "REPOMIX_ARGS", "npx", ["-y", "repomix", "--mcp"]);
        var (tmCmd, tmArgs) = ParseCommandOverride("TASKMASTER_CMD", "TASKMASTER_ARGS", "npx", ["-y", "task-master-ai"]);
        var (astMcpCmd, astMcpArgs) = ParseCommandOverride("AST_GREP_MCP_CMD", "AST_GREP_MCP_ARGS", "uvx", ["ast-grep-mcp"]);
        var (semgrepMcpCmd, semgrepMcpArgs) = ParseOptionalCommandOverride("SEMGREP_MCP_CMD", "SEMGREP_MCP_ARGS");
        var (context7Cmd, context7Args) = ParseCommandOverride("CONTEXT7_CMD", "CONTEXT7_ARGS", "npx", ["-y", "@upstash/context7-mcp"]);
        var (headroomCmd, headroomArgs) = ParseOptionalCommandOverride("HEADROOM_MCP_CMD", "HEADROOM_MCP_ARGS");

        var enableHeadroom = ReadBool("ENABLE_HEADROOM_COMPRESSION", headroomCmd is not null);

        return new CoordinatorOptions
        {
            DefaultTargetRepoRoot = targetRepoRoot,
            DefaultOutputDir = outputDir ?? DefaultOutputDirectoryName,
            CacheRootDir = cacheRootDir,
            TimeoutSeconds = timeoutSeconds,
            MaxInlineResponseChars = maxInlineChars,
            ServerBaseDirectory = AppContext.BaseDirectory,
            EnableRtkCompression = ReadBool("ENABLE_RTK_COMPRESSION", defaultValue: true),
            RtkBinaryPath = ReadTrimmedEnv("RTK_BINARY_PATH"),
            EnableBackgroundPrewarm = ReadBool("ENABLE_BACKGROUND_PREWARM", defaultValue: false),
            EnableDownstreamMcps = ReadBool("ENABLE_DOWNSTREAM_MCPS", defaultValue: true),
            IncrementalDeltaFileThreshold = deltaThreshold,
            EnableHeadroomCompression = enableHeadroom,
            HeadroomMinChars = headroomMinChars,
            BifrostGatewayUrl = ReadTrimmedEnv("BIFROST_GATEWAY_URL"),
            HeadroomProxyUrl = ReadTrimmedEnv("HEADROOM_PROXY_URL"),
            CodebaseMemoryCommand = cbmCmd,
            CodebaseMemoryArguments = cbmArgs,
            SerenaCommand = serenaCmd,
            SerenaArguments = serenaArgs,
            RepomixCommand = repomixCmd,
            RepomixArguments = repomixArgs,
            TaskMasterCommand = tmCmd,
            TaskMasterArguments = tmArgs,
            AstGrepMcpCommand = astMcpCmd,
            AstGrepMcpArguments = astMcpArgs,
            AstGrepCliCommand = ReadTrimmedEnv("AST_GREP_CLI_CMD") ?? "ast-grep",
            SemgrepCommand = ReadTrimmedEnv("SEMGREP_CMD") ?? "semgrep",
            SemgrepMcpCommand = semgrepMcpCmd,
            SemgrepMcpArguments = semgrepMcpArgs,
            Context7Command = context7Cmd,
            Context7Arguments = context7Args,
            HeadroomMcpCommand = headroomCmd,
            HeadroomMcpArguments = headroomArgs,
            PrAgentCommand = ReadTrimmedEnv("PR_AGENT_CMD") ?? "pr-agent"
        };
    }

    /// <summary>
    /// Computes a deterministic 16-character SHA-256 hash of active analyzer and tiered intelligence settings
    /// so changes to analyzer configuration automatically invalidate cached audit state.
    /// </summary>
    public string ComputeAnalyzerConfigHash()
    {
        var rulesDir = Path.Combine(ServerBaseDirectory, "rules", "ast-grep");
        var ruleNames = Directory.Exists(rulesDir)
            ? string.Join(',', Directory.EnumerateFiles(rulesDir, "*.y*ml").Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal))
            : "none";

        var payload = string.Join('|',
            EnableDownstreamMcps,
            CodebaseMemoryCommand,
            string.Join(' ', CodebaseMemoryArguments),
            SerenaCommand,
            string.Join(' ', SerenaArguments),
            RepomixCommand,
            string.Join(' ', RepomixArguments),
            AstGrepMcpCommand,
            AstGrepCliCommand,
            SemgrepCommand,
            SemgrepMcpCommand ?? string.Empty,
            IncrementalDeltaFileThreshold,
            ruleNames);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hash)[..16];
    }

    /// <summary>
    /// Resolves the external cache root directory used to store workspace state and artifacts
    /// without polluting target repositories:
    /// <c>PRODUCT_AUDIT_CACHE_DIR</c> &gt; OS user cache (<c>~/.cache/product-engineer-mcp</c> or <c>%LOCALAPPDATA%\product-engineer-mcp</c>).
    /// </summary>
    public string ResolveCacheRootDir(Func<string>? getUserProfile = null, Func<string, string?>? getEnv = null)
    {
        if (!string.IsNullOrWhiteSpace(CacheRootDir))
        {
            return NormalizeDirectoryPath(Path.GetFullPath(CacheRootDir.Trim()));
        }

        getEnv ??= Environment.GetEnvironmentVariable;
        var envOverride = ReadTrimmed(getEnv("PRODUCT_AUDIT_CACHE_DIR"));
        if (envOverride is not null)
        {
            return NormalizeDirectoryPath(Path.GetFullPath(envOverride));
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(localAppData, "product-engineer-mcp")));
            }
        }

        var userProfile = getUserProfile is not null
            ? getUserProfile()
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(userProfile, ".cache", "product-engineer-mcp")));
        }

        var xdgCache = ReadTrimmed(getEnv("XDG_CACHE_HOME"));
        if (xdgCache is not null)
        {
            return NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(xdgCache, "product-engineer-mcp")));
        }

        return NormalizeDirectoryPath(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "product-engineer-mcp")));
    }

    private static string? ReadTrimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Resolves the target repository root in strict priority order:
    /// 1. Explicit <paramref name="repoPath"/> parameter
    /// 2. <c>TARGET_REPO_ROOT</c> environment variable
    /// 3. Current working directory
    /// </summary>
    public string ResolveTargetRepoRoot(string? repoPath = null)
    {
        var candidate = !string.IsNullOrWhiteSpace(repoPath)
            ? repoPath.Trim()
            : !string.IsNullOrWhiteSpace(DefaultTargetRepoRoot)
                ? DefaultTargetRepoRoot.Trim()
                : Directory.GetCurrentDirectory();

        if (candidate.Contains('\0'))
        {
            throw new ArgumentException("Repository path contains invalid null character.", nameof(repoPath));
        }

        var canonical = NormalizeDirectoryPath(Path.GetFullPath(candidate));
        if (!Directory.Exists(canonical))
        {
            throw new DirectoryNotFoundException($"Target repository root does not exist: '{canonical}'.");
        }

        return canonical;
    }

    /// <summary>
    /// Resolves the output directory inside <paramref name="targetRepoRoot"/> in strict priority order:
    /// 1. Explicit <paramref name="outputDir"/> parameter
    /// 2. <c>PRODUCT_AUDIT_DIR</c> environment variable
    /// 3. <c>.product-audit</c>
    /// </summary>
    public string ResolveOutputDir(string targetRepoRoot, string? outputDir = null)
    {
        var effective = !string.IsNullOrWhiteSpace(outputDir)
            ? outputDir.Trim()
            : !string.IsNullOrWhiteSpace(DefaultOutputDir)
                ? DefaultOutputDir.Trim()
                : DefaultOutputDirectoryName;

        return ResolveSafeSubpath(targetRepoRoot, effective, nameof(outputDir));
    }

    /// <summary>
    /// Resolves <paramref name="subpath"/> relative to <paramref name="targetRepoRoot"/> and enforces
    /// that the canonical path stays strictly within <paramref name="targetRepoRoot"/>.
    /// </summary>
    public static string ResolveSafeSubpath(string targetRepoRoot, string? subpath, string parameterName = "subpath")
    {
        if (string.IsNullOrWhiteSpace(targetRepoRoot))
        {
            throw new ArgumentException("Target repository root cannot be empty.", nameof(targetRepoRoot));
        }

        var canonicalRoot = NormalizeDirectoryPath(Path.GetFullPath(targetRepoRoot));
        if (string.IsNullOrWhiteSpace(subpath))
        {
            return canonicalRoot;
        }

        var trimmed = subpath.Trim();
        if (trimmed.Contains('\0'))
        {
            throw new UnauthorizedAccessException($"Path for '{parameterName}' contains invalid null character.");
        }

        var combined = Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(canonicalRoot, trimmed);

        var canonicalTarget = NormalizeDirectoryPath(Path.GetFullPath(combined));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var rootWithSeparator = canonicalRoot.EndsWith(Path.DirectorySeparatorChar)
            ? canonicalRoot
            : canonicalRoot + Path.DirectorySeparatorChar;

        var isInside = string.Equals(canonicalTarget, canonicalRoot, comparison)
                       || canonicalTarget.StartsWith(rootWithSeparator, comparison);

        if (!isInside)
        {
            throw new UnauthorizedAccessException(
                $"Path '{subpath}' for '{parameterName}' escapes target repository root '{canonicalRoot}'.");
        }

        return canonicalTarget;
    }

    /// <summary>
    /// Returns a forward-slash relative path inside <paramref name="targetRepoRoot"/>, or <c>"."</c> for the root itself.
    /// </summary>
    public static string GetRelativeUnixPath(string targetRepoRoot, string targetFullPath)
    {
        var canonicalRoot = NormalizeDirectoryPath(Path.GetFullPath(targetRepoRoot));
        var canonicalTarget = NormalizeDirectoryPath(Path.GetFullPath(targetFullPath));

        var relative = Path.GetRelativePath(canonicalRoot, canonicalTarget);
        if (string.IsNullOrEmpty(relative) || relative == ".")
        {
            return ".";
        }

        return relative.Replace('\\', '/');
    }

    public static string NormalizeDirectoryPath(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(fullPath, root, StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>
    /// Parses a whitespace-separated argument string while preserving single- or double-quoted segments.
    /// </summary>
    public static string[] ParseArguments(string? rawArgs)
    {
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            return [];
        }

        var args = new List<string>();
        var current = new StringBuilder();
        char? quote = null;

        foreach (var ch in rawArgs)
        {
            if (quote is not null)
            {
                if (ch == quote.Value)
                {
                    quote = null;
                }
                else
                {
                    current.Append(ch);
                }
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    args.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            args.Add(current.ToString());
        }

        return [.. args];
    }

    private static string? ReadTrimmedEnv(string key)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int ReadPositiveInt(string key, int defaultValue)
    {
        var raw = Environment.GetEnvironmentVariable(key);
        return !string.IsNullOrWhiteSpace(raw) && int.TryParse(raw, out var parsed) && parsed > 0
            ? parsed
            : defaultValue;
    }

    private static bool ReadBool(string key, bool defaultValue)
    {
        var raw = ReadTrimmedEnv(key);
        if (raw is null)
        {
            return defaultValue;
        }

        return raw.ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => defaultValue
        };
    }

    private static (string Command, string[] Args) ParseCommandOverride(
        string cmdEnvKey,
        string argsEnvKey,
        string defaultCmd,
        string[] defaultArgs)
    {
        var rawCmd = ReadTrimmedEnv(cmdEnvKey);
        var rawArgs = ReadTrimmedEnv(argsEnvKey);

        if (rawCmd is null && rawArgs is null)
        {
            return (defaultCmd, defaultArgs);
        }

        if (rawCmd is not null && rawArgs is null)
        {
            var tokens = ParseArguments(rawCmd);
            if (tokens.Length > 1)
            {
                return (tokens[0], tokens[1..]);
            }

            return (tokens[0], []);
        }

        var cmd = rawCmd ?? defaultCmd;
        var args = rawArgs is not null ? ParseArguments(rawArgs) : defaultArgs;
        return (cmd, args);
    }

    private static (string? Command, string[] Args) ParseOptionalCommandOverride(
        string cmdEnvKey,
        string argsEnvKey)
    {
        var rawCmd = ReadTrimmedEnv(cmdEnvKey);
        if (rawCmd is null)
        {
            return (null, []);
        }

        var rawArgs = ReadTrimmedEnv(argsEnvKey);
        if (rawArgs is null)
        {
            var tokens = ParseArguments(rawCmd);
            return tokens.Length switch
            {
                0 => (null, []),
                1 => (tokens[0], []),
                _ => (tokens[0], tokens[1..])
            };
        }

        return (rawCmd, ParseArguments(rawArgs));
    }
}
