using Microsoft.Extensions.Logging;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Clients;

/// <summary>
/// Layer 2: Transparent CLI token compressor backed by <c>rtk</c> (Rust Token Killer).
/// Proxies eligible read-only CLI commands while never wrapping machine-parsed fingerprint commands.
/// </summary>
public sealed class RtkCommandWrapper
{
    private static readonly HashSet<string> EligibleGitSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "status",
        "diff",
        "log"
    };

    private static readonly HashSet<string> EligibleDotnetSubcommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "test",
        "build"
    };

    private readonly ICliProcessRunner _cliRunner;
    private readonly CoordinatorOptions _options;
    private readonly ILogger<RtkCommandWrapper> _logger;

    public RtkCommandWrapper(
        ICliProcessRunner cliRunner,
        CoordinatorOptions options,
        ILogger<RtkCommandWrapper> logger)
    {
        _cliRunner = cliRunner;
        _options = options;
        _logger = logger;

        ResolvedBinaryPath = ResolveRtkBinary();
    }

    public string? ResolvedBinaryPath { get; }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(ResolvedBinaryPath);

    /// <summary>
    /// Determines whether a command should be proxied through <c>rtk</c>.
    /// Machine-parsed commands (<c>rev-parse</c>, <c>--porcelain</c>, <c>--name-only</c>, <c>--json</c>, <c>ls-files</c>)
    /// are never wrapped.
    /// </summary>
    public bool ShouldWrap(string fileName, IReadOnlyList<string> arguments, bool allowRtkCompression = true)
    {
        if (!_options.EnableRtkCompression || !allowRtkCompression || !IsAvailable)
        {
            return false;
        }

        if (arguments.Count == 0)
        {
            return false;
        }

        foreach (var arg in arguments)
        {
            if (string.Equals(arg, "--porcelain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--name-only", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "--json", StringComparison.OrdinalIgnoreCase)
                || string.Equals(arg, "-z", StringComparison.Ordinal))
            {
                return false;
            }
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var subcommand = arguments[0];

        if (string.Equals(stem, "git", StringComparison.OrdinalIgnoreCase))
        {
            return EligibleGitSubcommands.Contains(subcommand);
        }

        if (string.Equals(stem, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return EligibleDotnetSubcommands.Contains(subcommand);
        }

        return false;
    }

    public async Task<CliProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        TimeSpan? timeout = null,
        bool allowRtkCompression = true,
        CancellationToken cancellationToken = default)
    {
        if (!ShouldWrap(fileName, arguments, allowRtkCompression))
        {
            return await _cliRunner.RunAsync(
                fileName,
                arguments,
                workingDirectory,
                environmentVariables,
                timeout,
                cancellationToken).ConfigureAwait(false);
        }

        var rtkArgs = new string[arguments.Count + 1];
        rtkArgs[0] = fileName;
        for (var i = 0; i < arguments.Count; i++)
        {
            rtkArgs[i + 1] = arguments[i];
        }

        var rtkResult = await _cliRunner.RunAsync(
            ResolvedBinaryPath!,
            rtkArgs,
            workingDirectory,
            environmentVariables,
            timeout,
            cancellationToken).ConfigureAwait(false);

        if (rtkResult.Success)
        {
            return rtkResult with { RtkWrapped = true, RtkFallback = false };
        }

        _logger.LogWarning(
            "RTK wrapper failed for '{Command} {Args}' (exit {ExitCode}: {Stderr}); falling back to raw command.",
            fileName,
            string.Join(' ', arguments),
            rtkResult.ExitCode,
            rtkResult.StandardError.Trim());

        var rawResult = await _cliRunner.RunAsync(
            fileName,
            arguments,
            workingDirectory,
            environmentVariables,
            timeout,
            cancellationToken).ConfigureAwait(false);

        return rawResult with { RtkWrapped = false, RtkFallback = true };
    }

    private string? ResolveRtkBinary()
    {
        if (!string.IsNullOrWhiteSpace(_options.RtkBinaryPath))
        {
            return _cliRunner.ResolveExecutableOnPath(_options.RtkBinaryPath);
        }

        return _cliRunner.ResolveExecutableOnPath("rtk");
    }
}
