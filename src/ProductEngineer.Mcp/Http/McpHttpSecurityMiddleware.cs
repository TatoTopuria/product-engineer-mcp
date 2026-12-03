using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ProductEngineer.Mcp.Configuration;

namespace ProductEngineer.Mcp.Http;

/// <summary>
/// Enforces localhost/IDE <c>Origin</c> DNS-rebinding protection and optional <c>MCP_AUTH_TOKEN</c>
/// Bearer authentication on the MCP HTTP endpoint while leaving <c>/healthz</c> accessible locally.
/// </summary>
public sealed class McpHttpSecurityMiddleware
{
    private readonly RequestDelegate _next;
    private readonly TransportOptions _transportOptions;
    private readonly ILogger<McpHttpSecurityMiddleware> _logger;

    public McpHttpSecurityMiddleware(
        RequestDelegate next,
        TransportOptions transportOptions,
        ILogger<McpHttpSecurityMiddleware> logger)
    {
        _next = next;
        _transportOptions = transportOptions;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Headers.TryGetValue("Origin", out var originValues))
        {
            var origin = originValues.ToString().Trim();
            if (!string.IsNullOrEmpty(origin) && !IsAllowedOrigin(origin))
            {
                _logger.LogWarning("Rejected MCP HTTP request from disallowed Origin '{Origin}'.", origin);
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"error\":\"Forbidden origin\"}", context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(_transportOptions.AuthToken) && IsProtectedMcpPath(context.Request.Path))
        {
            var authorization = context.Request.Headers.Authorization.ToString();
            if (!TryValidateBearerToken(authorization, _transportOptions.AuthToken))
            {
                _logger.LogWarning("Rejected unauthenticated MCP HTTP request to '{Path}'.", context.Request.Path);
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"error\":\"Unauthorized\"}", context.RequestAborted)
                    .ConfigureAwait(false);
                return;
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    public static bool IsAllowedOrigin(string origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }

        var trimmed = origin.Trim();
        if (trimmed.StartsWith("vscode-webview://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("cursor://", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var host = uri.Host;
        return string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(host, "[::1]", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsProtectedMcpPath(PathString requestPath)
    {
        if (string.Equals(_transportOptions.Path, "/", StringComparison.Ordinal))
        {
            return !requestPath.Equals("/healthz", StringComparison.OrdinalIgnoreCase);
        }

        return requestPath.StartsWithSegments(_transportOptions.Path, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryValidateBearerToken(string? authorizationHeader, string expectedToken)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return false;
        }

        const string bearerPrefix = "Bearer ";
        if (!authorizationHeader.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var providedToken = authorizationHeader[bearerPrefix.Length..].Trim();
        if (providedToken.Length == 0)
        {
            return false;
        }

        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedToken));
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedToken));
        return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
    }
}
