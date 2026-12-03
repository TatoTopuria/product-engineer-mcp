using System.Collections;
using System.Text;

namespace ProductEngineer.Mcp.Configuration;

/// <summary>
/// Parses optional <c>.env</c> files and constructs merged environment maps
/// without overwriting already-set process environment variables.
/// </summary>
public static class EnvFileLoader
{
    public static StringComparer EnvironmentKeyComparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Parses a <c>.env</c> file into key/value pairs. Returns an empty dictionary when the file does not exist.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseFile(string filePath)
    {
        var result = new Dictionary<string, string>(EnvironmentKeyComparer);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return result;
        }

        foreach (var rawLine in File.ReadLines(filePath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith("export ", StringComparison.Ordinal))
            {
                line = line["export ".Length..].TrimStart();
            }

            var equalsIndex = line.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = line[..equalsIndex].Trim();
            if (key.Length == 0)
            {
                continue;
            }

            var rawValue = line[(equalsIndex + 1)..].Trim();
            result[key] = ParseValue(rawValue);
        }

        return result;
    }

    /// <summary>
    /// Returns the default user-level global <c>.env</c> path (<c>~/.config/product-engineer-mcp/.env</c>).
    /// </summary>
    public static string GetDefaultUserEnvPath(Func<string>? getUserProfile = null)
    {
        var userProfile = getUserProfile is not null
            ? getUserProfile()
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        if (string.IsNullOrWhiteSpace(userProfile))
        {
            return string.Empty;
        }

        return Path.Combine(userProfile, ".config", "product-engineer-mcp", ".env");
    }

    /// <summary>
    /// Populates missing process environment variables from <c>~/.config/product-engineer-mcp/.env</c>
    /// followed by <c>&lt;serverBaseDir&gt;/.env</c>, never overwriting existing process environment variables.
    /// </summary>
    public static void ApplyDefaultEnvFilesToProcess(string serverBaseDir, string? userEnvPath = null)
    {
        var effectiveUserEnvPath = userEnvPath ?? GetDefaultUserEnvPath();
        ApplyFileToProcessIfUnset(effectiveUserEnvPath);

        if (!string.IsNullOrWhiteSpace(serverBaseDir))
        {
            ApplyFileToProcessIfUnset(Path.Combine(serverBaseDir, ".env"));
        }
    }

    /// <summary>
    /// Builds a merged environment dictionary in precedence order (without overwriting already-set keys):
    /// 1. Existing process environment variables
    /// 2. User-level global <c>.env</c> (<c>~/.config/product-engineer-mcp/.env</c>)
    /// 3. <c>&lt;serverBaseDir&gt;/.env</c>
    /// Target repositories are never read for <c>.env</c> files to keep shared keys global and zero-footprint.
    /// </summary>
    public static Dictionary<string, string> BuildMergedEnvironment(
        string serverBaseDir,
        string? targetRepoRoot = null,
        IReadOnlyDictionary<string, string>? baseProcessEnv = null,
        string? userEnvPath = null)
    {
        var merged = new Dictionary<string, string>(EnvironmentKeyComparer);

        if (baseProcessEnv is not null)
        {
            foreach (var kvp in baseProcessEnv)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key))
                {
                    merged[kvp.Key] = kvp.Value;
                }
            }
        }
        else
        {
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && !string.IsNullOrWhiteSpace(key) && entry.Value is string value)
                {
                    merged[key] = value;
                }
            }
        }

        var effectiveUserEnvPath = userEnvPath ?? GetDefaultUserEnvPath();
        if (!string.IsNullOrWhiteSpace(effectiveUserEnvPath))
        {
            MergeWithoutOverwrite(merged, ParseFile(effectiveUserEnvPath));
        }

        if (!string.IsNullOrWhiteSpace(serverBaseDir))
        {
            var serverEnvPath = Path.Combine(serverBaseDir, ".env");
            MergeWithoutOverwrite(merged, ParseFile(serverEnvPath));
        }

        return merged;
    }

    private static void ApplyFileToProcessIfUnset(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return;
        }

        foreach (var kvp in ParseFile(filePath))
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(kvp.Key)))
            {
                Environment.SetEnvironmentVariable(kvp.Key, kvp.Value);
            }
        }
    }

    private static void MergeWithoutOverwrite(
        Dictionary<string, string> destination,
        IReadOnlyDictionary<string, string> source)
    {
        foreach (var kvp in source)
        {
            destination.TryAdd(kvp.Key, kvp.Value);
        }
    }

    private static string ParseValue(string rawValue)
    {
        if (rawValue.Length == 0)
        {
            return string.Empty;
        }

        if (rawValue.StartsWith('"'))
        {
            return ParseDoubleQuoted(rawValue);
        }

        if (rawValue.StartsWith('\''))
        {
            var endQuote = rawValue.IndexOf('\'', 1);
            return endQuote > 0 ? rawValue[1..endQuote] : rawValue[1..];
        }

        // Unquoted value: strip inline comment when preceded by whitespace (e.g. `FOO=bar # comment`)
        for (var i = 0; i < rawValue.Length; i++)
        {
            if (rawValue[i] == '#' && i > 0 && char.IsWhiteSpace(rawValue[i - 1]))
            {
                return rawValue[..i].TrimEnd();
            }
        }

        return rawValue.TrimEnd();
    }

    private static string ParseDoubleQuoted(string rawValue)
    {
        var sb = new StringBuilder(rawValue.Length);
        for (var i = 1; i < rawValue.Length; i++)
        {
            var ch = rawValue[i];
            if (ch == '"')
            {
                break;
            }

            if (ch == '\\' && i + 1 < rawValue.Length)
            {
                var next = rawValue[++i];
                sb.Append(next switch
                {
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    '"' => '"',
                    '\\' => '\\',
                    _ => next
                });
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }
}
