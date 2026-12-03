namespace ProductEngineer.Mcp.Configuration;

/// <summary>
/// Supported MCP transport modes for the coordinator server.
/// </summary>
public enum McpTransportMode
{
    Stdio,
    Http
}

/// <summary>
/// Parsed CLI and environment transport configuration for <c>stdio</c> and Streamable <c>http</c> modes.
/// </summary>
public sealed class TransportOptions
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 5150;
    public const string DefaultPath = "/mcp";

    public McpTransportMode Mode { get; init; } = McpTransportMode.Stdio;
    public string Host { get; init; } = DefaultHost;
    public int Port { get; init; } = DefaultPort;
    public string Path { get; init; } = DefaultPath;
    public string? AuthToken { get; init; }

    public string TransportName => Mode == McpTransportMode.Http ? "http" : "stdio";
    public string ListenUrl => $"http://{Host}:{Port}";

    /// <summary>
    /// Parses CLI flags (<c>--transport</c>, <c>--host</c>, <c>--port</c>, <c>--path</c>)
    /// in both <c>--flag value</c> and <c>--flag=value</c> forms, falling back to environment variables.
    /// </summary>
    public static TransportOptions Parse(string[] args, Func<string, string?>? getEnv = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        getEnv ??= Environment.GetEnvironmentVariable;

        var rawTransport = ReadTrimmed(getEnv("MCP_TRANSPORT")) ?? "stdio";
        var rawHost = ReadTrimmed(getEnv("MCP_HTTP_HOST")) ?? DefaultHost;
        var rawPort = ReadTrimmed(getEnv("MCP_HTTP_PORT"));
        var rawPath = ReadTrimmed(getEnv("MCP_HTTP_PATH")) ?? DefaultPath;
        var authToken = ReadTrimmed(getEnv("MCP_AUTH_TOKEN"));

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (TryReadFlagValue(args, ref i, arg, "--transport", out var transportVal))
            {
                rawTransport = transportVal;
                continue;
            }

            if (TryReadFlagValue(args, ref i, arg, "--host", out var hostVal))
            {
                rawHost = hostVal;
                continue;
            }

            if (TryReadFlagValue(args, ref i, arg, "--port", out var portVal))
            {
                rawPort = portVal;
                continue;
            }

            if (TryReadFlagValue(args, ref i, arg, "--path", out var pathVal))
            {
                rawPath = pathVal;
            }
        }

        var mode = ParseTransportMode(rawTransport);
        var host = string.IsNullOrWhiteSpace(rawHost)
            ? throw new ArgumentException("HTTP host cannot be empty.", nameof(args))
            : rawHost.Trim();

        var port = DefaultPort;
        if (!string.IsNullOrWhiteSpace(rawPort))
        {
            if (!int.TryParse(rawPort.Trim(), out port) || port is < 1 or > 65535)
            {
                throw new ArgumentException($"Invalid HTTP port '{rawPort}'. Must be an integer between 1 and 65535.", nameof(args));
            }
        }

        var path = NormalizeRoutePath(rawPath);

        return new TransportOptions
        {
            Mode = mode,
            Host = host,
            Port = port,
            Path = path,
            AuthToken = authToken
        };
    }

    /// <summary>
    /// Removes coordinator-specific transport CLI flags before passing remaining arguments to the .NET host builder.
    /// </summary>
    public static string[] FilterHostArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var filtered = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (IsKnownTransportFlag(arg, out var hasInlineEquals))
            {
                if (!hasInlineEquals && i + 1 < args.Length)
                {
                    i++;
                }
                continue;
            }

            filtered.Add(arg);
        }

        return [.. filtered];
    }

    private static McpTransportMode ParseTransportMode(string? rawTransport)
    {
        var normalized = rawTransport?.Trim().ToLowerInvariant() ?? "stdio";
        return normalized switch
        {
            "stdio" => McpTransportMode.Stdio,
            "http" => McpTransportMode.Http,
            _ => throw new ArgumentException($"Invalid transport '{rawTransport}'. Allowed values: stdio, http.", nameof(rawTransport))
        };
    }

    private static string NormalizeRoutePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return DefaultPath;
        }

        var trimmed = rawPath.Trim();
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static bool TryReadFlagValue(string[] args, ref int index, string current, string flagName, out string value)
    {
        if (string.Equals(current, flagName, StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
            {
                throw new ArgumentException($"Missing value for CLI flag '{flagName}'.", nameof(args));
            }

            value = args[++index].Trim();
            return true;
        }

        var prefix = flagName + "=";
        if (current.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var inline = current[prefix.Length..].Trim();
            if (inline.Length == 0)
            {
                throw new ArgumentException($"Missing value for CLI flag '{flagName}'.", nameof(args));
            }

            value = inline;
            return true;
        }

        value = string.Empty;
        return false;
    }

    private static bool IsKnownTransportFlag(string arg, out bool hasInlineEquals)
    {
        foreach (var flag in new[] { "--transport", "--host", "--port", "--path" })
        {
            if (string.Equals(arg, flag, StringComparison.OrdinalIgnoreCase))
            {
                hasInlineEquals = false;
                return true;
            }

            if (arg.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase))
            {
                hasInlineEquals = true;
                return true;
            }
        }

        hasInlineEquals = false;
        return false;
    }

    private static string? ReadTrimmed(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
