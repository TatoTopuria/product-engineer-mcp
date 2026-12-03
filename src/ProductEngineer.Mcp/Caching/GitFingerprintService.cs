using System.Security.Cryptography;
using System.Text;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Caching;

/// <summary>
/// Deterministic repository state fingerprint for cache validation and delta detection.
/// </summary>
public sealed record GitFingerprint(
    string Fingerprint,
    string CommitSha,
    string ShortCommitSha,
    bool IsGitRepo,
    string WorkingTreeHash,
    IReadOnlyList<string> UncommittedFiles,
    string NormalizedFocusSubpath,
    string AuditDepth,
    string AnalyzerConfigHash);

/// <summary>
/// Computes deterministic git/filesystem fingerprints and incremental changed-file deltas
/// using raw <see cref="ICliProcessRunner"/> invocations (never RTK-wrapped).
/// </summary>
public sealed class GitFingerprintService
{
    private readonly ICliProcessRunner _cliRunner;
    private readonly CoordinatorOptions _options;

    public GitFingerprintService(ICliProcessRunner cliRunner, CoordinatorOptions options)
    {
        _cliRunner = cliRunner;
        _options = options;
    }

    public async Task<GitFingerprint> ComputeAsync(
        string targetRepoRoot,
        string normalizedFocusSubpath,
        string auditDepth,
        string analyzerConfigHash,
        string? relativeOutputDir = null,
        CancellationToken cancellationToken = default)
    {
        var timeout = TimeSpan.FromSeconds(Math.Min(_options.TimeoutSeconds, 30));
        var normalizedOutPrefix = NormalizeOutputPrefix(relativeOutputDir);

        var revParse = await _cliRunner.RunAsync(
            "git",
            ["rev-parse", "HEAD"],
            targetRepoRoot,
            timeout: timeout,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var isGitRepo = revParse.Success && IsValidGitSha(revParse.StandardOutput.Trim());
        var commitSha = isGitRepo ? revParse.StandardOutput.Trim() : "no-git";
        var shortSha = isGitRepo && commitSha.Length >= 7 ? commitSha[..7] : commitSha;

        string workingTreeHash;
        IReadOnlyList<string> uncommittedFiles;

        if (isGitRepo)
        {
            var statusTask = _cliRunner.RunAsync(
                "git",
                ["status", "--porcelain"],
                targetRepoRoot,
                timeout: timeout,
                cancellationToken: cancellationToken);

            var unstagedDiffTask = _cliRunner.RunAsync(
                "git",
                ["diff"],
                targetRepoRoot,
                timeout: timeout,
                cancellationToken: cancellationToken);

            var stagedDiffTask = _cliRunner.RunAsync(
                "git",
                ["diff", "--cached"],
                targetRepoRoot,
                timeout: timeout,
                cancellationToken: cancellationToken);

            await Task.WhenAll(statusTask, unstagedDiffTask, stagedDiffTask).ConfigureAwait(false);

            var filteredStatusLines = new List<string>();
            var uncommitted = new SortedSet<string>(StringComparer.Ordinal);

            if (statusTask.Result.Success)
            {
                foreach (var rawLine in statusTask.Result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = rawLine.TrimEnd('\r');
                    if (line.Length < 4)
                    {
                        continue;
                    }

                    var pathPart = ExtractPorcelainPath(line);
                    if (IsInsideOutputDir(pathPart, normalizedOutPrefix))
                    {
                        continue;
                    }

                    filteredStatusLines.Add(line);
                    if (!string.IsNullOrWhiteSpace(pathPart))
                    {
                        uncommitted.Add(pathPart);
                    }
                }
            }

            // Include untracked file size/mtime metadata so editing an untracked file also invalidates the cache.
            var untrackedMetadata = new StringBuilder();
            foreach (var relPath in uncommitted)
            {
                var fullPath = Path.Combine(targetRepoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(fullPath))
                {
                    var info = new FileInfo(fullPath);
                    untrackedMetadata.Append(relPath).Append(':').Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
                }
            }

            var treePayload = new StringBuilder();
            treePayload.Append(string.Join('\n', filteredStatusLines)).Append("\n---UNTRACKED---\n");
            treePayload.Append(untrackedMetadata).Append("\n---DIFF---\n");
            treePayload.Append(unstagedDiffTask.Result.StandardOutput).Append("\n---CACHED---\n");
            treePayload.Append(stagedDiffTask.Result.StandardOutput);

            workingTreeHash = Sha256Hex(treePayload.ToString());
            uncommittedFiles = [.. uncommitted];
        }
        else
        {
            workingTreeHash = ComputeNonGitTreeHash(targetRepoRoot, normalizedOutPrefix);
            uncommittedFiles = [];
        }

        var combined = string.Join('|',
            commitSha,
            workingTreeHash,
            normalizedFocusSubpath,
            auditDepth,
            analyzerConfigHash);

        var fingerprint = Sha256Hex(combined);
        return new GitFingerprint(
            fingerprint,
            commitSha,
            shortSha,
            isGitRepo,
            workingTreeHash,
            uncommittedFiles,
            normalizedFocusSubpath,
            auditDepth,
            analyzerConfigHash);
    }

    public async Task<IReadOnlyList<string>> ComputeDeltaFilesAsync(
        string targetRepoRoot,
        string? lastAuditedCommitSha,
        string currentCommitSha,
        IReadOnlyList<string> uncommittedFiles,
        string? relativeOutputDir = null,
        CancellationToken cancellationToken = default)
    {
        var delta = new SortedSet<string>(StringComparer.Ordinal);
        var normalizedOutPrefix = NormalizeOutputPrefix(relativeOutputDir);

        foreach (var file in uncommittedFiles)
        {
            var unix = file.Replace('\\', '/');
            if (!IsInsideOutputDir(unix, normalizedOutPrefix))
            {
                delta.Add(unix);
            }
        }

        if (!string.IsNullOrWhiteSpace(lastAuditedCommitSha)
            && IsValidGitSha(lastAuditedCommitSha)
            && IsValidGitSha(currentCommitSha)
            && !string.Equals(lastAuditedCommitSha, currentCommitSha, StringComparison.OrdinalIgnoreCase))
        {
            var timeout = TimeSpan.FromSeconds(Math.Min(_options.TimeoutSeconds, 30));
            var diffNames = await _cliRunner.RunAsync(
                "git",
                ["diff", "--name-only", $"{lastAuditedCommitSha}..{currentCommitSha}"],
                targetRepoRoot,
                timeout: timeout,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (diffNames.Success)
            {
                foreach (var line in diffNames.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var unix = line.Replace('\\', '/');
                    if (!IsInsideOutputDir(unix, normalizedOutPrefix))
                    {
                        delta.Add(unix);
                    }
                }
            }
        }

        return [.. delta];
    }

    public static bool IsValidGitSha(string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate) || candidate.Length is < 7 or > 40)
        {
            return false;
        }

        foreach (var ch in candidate)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string ComputeNonGitTreeHash(string targetRepoRoot, string? normalizedOutPrefix)
    {
        var sb = new StringBuilder();
        var files = Directory.EnumerateFiles(targetRepoRoot, "*", SearchOption.AllDirectories)
            .Select(full => new
            {
                Full = full,
                Relative = CoordinatorOptions.GetRelativeUnixPath(targetRepoRoot, full)
            })
            .Where(x => !IsIgnoredNonGitPath(x.Relative, normalizedOutPrefix))
            .OrderBy(x => x.Relative, StringComparer.Ordinal);

        foreach (var entry in files)
        {
            var info = new FileInfo(entry.Full);
            sb.Append(entry.Relative)
              .Append('|')
              .Append(info.Length)
              .Append('|')
              .Append(info.LastWriteTimeUtc.Ticks)
              .Append('\n');
        }

        return Sha256Hex(sb.ToString());
    }

    private static bool IsIgnoredNonGitPath(string relativeUnixPath, string? normalizedOutPrefix)
    {
        if (IsInsideOutputDir(relativeUnixPath, normalizedOutPrefix))
        {
            return true;
        }

        return relativeUnixPath.StartsWith(".git/", StringComparison.Ordinal)
               || relativeUnixPath.StartsWith("bin/", StringComparison.Ordinal)
               || relativeUnixPath.StartsWith("obj/", StringComparison.Ordinal)
               || relativeUnixPath.Contains("/bin/", StringComparison.Ordinal)
               || relativeUnixPath.Contains("/obj/", StringComparison.Ordinal);
    }

    private static string? NormalizeOutputPrefix(string? relativeOutputDir)
    {
        if (string.IsNullOrWhiteSpace(relativeOutputDir) || relativeOutputDir == ".")
        {
            return null;
        }

        return relativeOutputDir.Trim().Replace('\\', '/').TrimEnd('/');
    }

    private static bool IsInsideOutputDir(string relativeUnixPath, string? normalizedOutPrefix)
    {
        if (string.IsNullOrEmpty(normalizedOutPrefix))
        {
            return false;
        }

        return string.Equals(relativeUnixPath, normalizedOutPrefix, StringComparison.Ordinal)
               || relativeUnixPath.StartsWith(normalizedOutPrefix + "/", StringComparison.Ordinal);
    }

    private static string ExtractPorcelainPath(string porcelainLine)
    {
        var pathSegment = porcelainLine[3..].Trim();
        var renameArrow = pathSegment.IndexOf(" -> ", StringComparison.Ordinal);
        if (renameArrow >= 0)
        {
            pathSegment = pathSegment[(renameArrow + 4)..].Trim();
        }

        return pathSegment.Trim('"').Replace('\\', '/').TrimEnd('/');
    }

    private static string Sha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(bytes);
    }
}
