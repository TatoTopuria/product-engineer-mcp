using System.ComponentModel;
using System.Diagnostics;

namespace ProductEngineer.Mcp.Clients;

/// <summary>
/// Result of executing an external CLI subprocess.
/// </summary>
public sealed record CliProcessResult(
    bool Success,
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false,
    bool ExecutableNotFound = false,
    bool RtkWrapped = false,
    bool RtkFallback = false);

/// <summary>
/// Abstraction for running local CLI tools (e.g., <c>git</c>, <c>pr-agent</c>) and resolving executables on <c>PATH</c>.
/// </summary>
public interface ICliProcessRunner
{
    Task<CliProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    string? ResolveExecutableOnPath(string executableName);
}

/// <summary>
/// Thread-safe subprocess runner that uses argument lists (no shell interpolation) and enforces timeouts.
/// </summary>
public sealed class CliProcessRunner : ICliProcessRunner
{
    public async Task<CliProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environmentVariables = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (environmentVariables is not null)
        {
            foreach (var kvp in environmentVariables)
            {
                startInfo.Environment[kvp.Key] = kvp.Value;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new CliProcessResult(false, -1, string.Empty, $"Failed to start '{fileName}'.");
            }
        }
        catch (Win32Exception ex)
        {
            return new CliProcessResult(false, -1, string.Empty, ex.Message, ExecutableNotFound: true);
        }
        catch (FileNotFoundException ex)
        {
            return new CliProcessResult(false, -1, string.Empty, ex.Message, ExecutableNotFound: true);
        }

        process.StandardInput.Close();

        using var timeoutCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : null;
        if (timeoutCts is not null)
        {
            timeoutCts.CancelAfter(timeout!.Value);
        }

        var effectiveToken = timeoutCts?.Token ?? cancellationToken;

        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(effectiveToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeoutCts is not null && timeoutCts.IsCancellationRequested)
        {
            timedOut = true;
            TryKillProcessTree(process);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (timedOut)
        {
            return new CliProcessResult(
                false,
                -1,
                stdout,
                string.IsNullOrWhiteSpace(stderr)
                    ? $"Process '{fileName}' timed out after {timeout?.TotalSeconds:0}s."
                    : stderr,
                TimedOut: true);
        }

        return new CliProcessResult(
            process.ExitCode == 0,
            process.ExitCode,
            stdout,
            stderr);
    }

    public string? ResolveExecutableOnPath(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return null;
        }

        if (Path.IsPathRooted(executableName) && File.Exists(executableName))
        {
            return executableName;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT")
                .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [string.Empty];

        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var ext in extensions)
            {
                var fileName = !string.IsNullOrEmpty(ext) && !executableName.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                    ? executableName + ext
                    : executableName;
                var candidate = Path.Combine(dir, fileName);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        var mode = File.GetUnixFileMode(candidate);
                        var isExecutable = (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
                        if (!isExecutable)
                        {
                            continue;
                        }
                    }
                    catch
                    {
                        // Ignore permission metadata errors and accept existing file.
                    }
                }

                return candidate;
            }
        }

        return null;
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort process cleanup.
        }
    }
}
