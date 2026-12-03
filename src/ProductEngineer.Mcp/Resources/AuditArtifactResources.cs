using System.ComponentModel;
using ModelContextProtocol.Server;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Resources;

/// <summary>
/// Exposes generated product audit markdown artifacts as read-only MCP resources
/// from the external user-level cache directory (or explicit opt-in output directory).
/// </summary>
[McpServerResourceType]
public sealed class AuditArtifactResources
{
    public static readonly IReadOnlyDictionary<string, string> KnownArtifacts =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["architecture_map.md"] = "audit_architecture",
            ["research_brief.md"] = "research_and_plan_backlog",
            ["upgrade_prd.md"] = "ideate_product_upgrades",
            ["upgrade_roadmap.md"] = "research_and_plan_backlog",
            ["local_review.md"] = "review_local_changes"
        };

    private readonly WorkspaceResolver _workspaceResolver;

    public AuditArtifactResources(WorkspaceResolver workspaceResolver)
    {
        _workspaceResolver = workspaceResolver;
    }

    [McpServerResource(
        UriTemplate = "audit://artifacts/{name}",
        Name = "audit_artifact",
        Title = "Product Audit Artifact",
        MimeType = "text/markdown")]
    [Description("Reads one of the generated product-audit artifacts (architecture_map.md, research_brief.md, upgrade_prd.md, upgrade_roadmap.md, local_review.md) from the active workspace cache.")]
    public async Task<string> ReadArtifactAsync(
        [Description("Artifact file name: architecture_map.md, research_brief.md, upgrade_prd.md, upgrade_roadmap.md, or local_review.md.")] string name,
        McpServer? mcpServer = null,
        CancellationToken cancellationToken = default)
    {
        var (normalizedName, producerTool) = ValidateArtifactName(name);

        var tracked = _workspaceResolver.GetTrackedWorkspace(mcpServer?.SessionId);
        if (tracked is null)
        {
            try
            {
                tracked = await _workspaceResolver.ResolveAsync(mcpServer: mcpServer, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                throw new InvalidOperationException(
                    $"{ex.Message} Alternatively, read via 'audit://workspaces/{{workspaceHash}}/artifacts/{normalizedName}'.",
                    ex);
            }
        }

        return await ReadFromDirectoryAsync(tracked.EffectiveOutputDir, normalizedName, producerTool, cancellationToken)
            .ConfigureAwait(false);
    }

    [McpServerResource(
        UriTemplate = "audit://workspaces/{workspaceHash}/artifacts/{name}",
        Name = "workspace_audit_artifact",
        Title = "Workspace-Scoped Product Audit Artifact",
        MimeType = "text/markdown")]
    [Description("Reads a generated product-audit artifact from a specific workspace external cache directory identified by its 16-char workspace hash.")]
    public async Task<string> ReadWorkspaceArtifactAsync(
        [Description("16-character SHA-256 workspace hash reported by check_health or audit tools.")] string workspaceHash,
        [Description("Artifact file name: architecture_map.md, research_brief.md, upgrade_prd.md, upgrade_roadmap.md, or local_review.md.")] string name,
        CancellationToken cancellationToken = default)
    {
        var (normalizedName, producerTool) = ValidateArtifactName(name);
        var cacheDir = _workspaceResolver.GetWorkspaceCacheDirByHash(workspaceHash);
        return await ReadFromDirectoryAsync(cacheDir, normalizedName, producerTool, cancellationToken)
            .ConfigureAwait(false);
    }

    private static (string NormalizedName, string ProducerTool) ValidateArtifactName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)
            || name.Contains('/')
            || name.Contains('\\')
            || name.Contains("..", StringComparison.Ordinal)
            || !KnownArtifacts.TryGetValue(name.Trim(), out var producerTool))
        {
            var allowed = string.Join(", ", KnownArtifacts.Keys);
            throw new ArgumentException($"Unknown or invalid audit artifact '{name}'. Allowed artifacts: {allowed}.", nameof(name));
        }

        return (name.Trim(), producerTool);
    }

    private static async Task<string> ReadFromDirectoryAsync(
        string directory,
        string normalizedName,
        string producerTool,
        CancellationToken cancellationToken)
    {
        var artifactPath = CoordinatorOptions.ResolveSafeSubpath(directory, normalizedName, nameof(normalizedName));

        if (!File.Exists(artifactPath))
        {
            return $"""
                    # Artifact Not Yet Generated: `{normalizedName}`

                    - **Expected Path:** `{artifactPath}`
                    - **How to Generate:** Run `{producerTool}` to create this artifact.
                    """;
        }

        return await File.ReadAllTextAsync(artifactPath, cancellationToken).ConfigureAwait(false);
    }
}
