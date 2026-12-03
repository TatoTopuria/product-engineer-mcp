using System.Text;

namespace ProductEngineer.Mcp.Configuration;

/// <summary>
/// Injects Bifrost AI Gateway and Headroom proxy routing environment variables into downstream child processes
/// without clobbering explicit user overrides.
/// </summary>
public sealed class GatewayRoutingConfigurator
{
    private readonly CoordinatorOptions _options;

    public GatewayRoutingConfigurator(CoordinatorOptions options)
    {
        _options = options;
    }

    public Dictionary<string, string> ApplyGatewayRouting(
        IReadOnlyDictionary<string, string> baseEnv,
        string targetRepoRoot,
        string? shortCommitSha = null)
    {
        var routed = new Dictionary<string, string>(baseEnv, EnvFileLoader.EnvironmentKeyComparer);

        var gatewayUrl = !string.IsNullOrWhiteSpace(_options.BifrostGatewayUrl)
            ? _options.BifrostGatewayUrl.Trim()
            : TryGetNonEmpty(routed, "BIFROST_GATEWAY_URL");

        if (!string.IsNullOrWhiteSpace(gatewayUrl))
        {
            var normalizedGateway = gatewayUrl.TrimEnd('/');
            var openAiUrl = normalizedGateway.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? normalizedGateway
                : $"{normalizedGateway}/v1";

            SetIfUnset(routed, "BIFROST_GATEWAY_URL", normalizedGateway);
            SetIfUnset(routed, "OPENAI_BASE_URL", openAiUrl);
            SetIfUnset(routed, "ANTHROPIC_BASE_URL", normalizedGateway);

            var repoName = SanitizeNamespaceSegment(Path.GetFileName(CoordinatorOptions.NormalizeDirectoryPath(targetRepoRoot)));
            var shaPart = string.IsNullOrWhiteSpace(shortCommitSha) ? "no-git" : SanitizeNamespaceSegment(shortCommitSha);
            SetIfUnset(routed, "BIFROST_CACHE_NAMESPACE", $"{repoName}:{shaPart}");
        }

        var headroomProxy = !string.IsNullOrWhiteSpace(_options.HeadroomProxyUrl)
            ? _options.HeadroomProxyUrl.Trim()
            : TryGetNonEmpty(routed, "HEADROOM_PROXY_URL");

        if (!string.IsNullOrWhiteSpace(headroomProxy))
        {
            SetIfUnset(routed, "HEADROOM_PROXY_URL", headroomProxy.TrimEnd('/'));
        }

        return routed;
    }

    private static string? TryGetNonEmpty(IReadOnlyDictionary<string, string> env, string key) =>
        env.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val) ? val.Trim() : null;

    private static void SetIfUnset(Dictionary<string, string> env, string key, string value)
    {
        if (!env.TryGetValue(key, out var existing) || string.IsNullOrWhiteSpace(existing))
        {
            env[key] = value;
        }
    }

    private static string SanitizeNamespaceSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "repo";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '-');
        }

        return sb.ToString().Trim('-');
    }
}
