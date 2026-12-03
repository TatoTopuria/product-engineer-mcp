using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ProductEngineer.Mcp.Analyzers;
using ProductEngineer.Mcp.Caching;
using ProductEngineer.Mcp.Clients;
using ProductEngineer.Mcp.Compression;
using ProductEngineer.Mcp.Configuration;
using ProductEngineer.Mcp.Http;
using ProductEngineer.Mcp.Prompts;
using ProductEngineer.Mcp.Resources;
using ProductEngineer.Mcp.Tools;
using Xunit;

namespace ProductEngineer.Mcp.Tests;

public sealed class DualTransportAndWorkspaceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _cacheRoot;
    private readonly string _serverBaseDir;

    public DualTransportAndWorkspaceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"pe-dual-tests-{Guid.NewGuid():N}");
        _cacheRoot = Path.Combine(_tempRoot, "cache");
        _serverBaseDir = Path.Combine(_tempRoot, "server-bin");

        Directory.CreateDirectory(_cacheRoot);
        Directory.CreateDirectory(Path.Combine(_serverBaseDir, "prompts"));
        Directory.CreateDirectory(Path.Combine(_serverBaseDir, "rules", "ast-grep"));

        File.WriteAllText(Path.Combine(_serverBaseDir, "prompts", "analyst.md"), "ANALYST");
        File.WriteAllText(Path.Combine(_serverBaseDir, "prompts", "product_owner.md"), "PO");
        File.WriteAllText(Path.Combine(_serverBaseDir, "prompts", "architect.md"), "ARCH");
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
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void TransportOptions_ParsesCliFlagsAndEnvironmentFallbacks()
    {
        var defaults = TransportOptions.Parse([], _ => null);
        Assert.Equal(McpTransportMode.Stdio, defaults.Mode);
        Assert.Equal("127.0.0.1", defaults.Host);
        Assert.Equal(5150, defaults.Port);
        Assert.Equal("/mcp", defaults.Path);
        Assert.Null(defaults.AuthToken);

        var env = new Dictionary<string, string?>
        {
            ["MCP_TRANSPORT"] = "http",
            ["MCP_HTTP_HOST"] = "0.0.0.0",
            ["MCP_HTTP_PORT"] = "6060",
            ["MCP_HTTP_PATH"] = "custom-mcp/",
            ["MCP_AUTH_TOKEN"] = "secret-token"
        };

        var fromEnv = TransportOptions.Parse([], k => env.GetValueOrDefault(k));
        Assert.Equal(McpTransportMode.Http, fromEnv.Mode);
        Assert.Equal("0.0.0.0", fromEnv.Host);
        Assert.Equal(6060, fromEnv.Port);
        Assert.Equal("/custom-mcp", fromEnv.Path);
        Assert.Equal("secret-token", fromEnv.AuthToken);

        // CLI args override env vars in both "--flag value" and "--flag=value" formats
        var fromCliSpace = TransportOptions.Parse(
            ["--transport", "http", "--host", "127.0.0.1", "--port", "5159", "--path", "/api/mcp"],
            _ => null);
        Assert.Equal(McpTransportMode.Http, fromCliSpace.Mode);
        Assert.Equal("127.0.0.1", fromCliSpace.Host);
        Assert.Equal(5159, fromCliSpace.Port);
        Assert.Equal("/api/mcp", fromCliSpace.Path);

        var fromCliEquals = TransportOptions.Parse(
            ["--transport=stdio", "--host=127.0.0.1", "--port=7777", "--path=/v2/mcp/"],
            k => env.GetValueOrDefault(k));
        Assert.Equal(McpTransportMode.Stdio, fromCliEquals.Mode);
        Assert.Equal(7777, fromCliEquals.Port);
        Assert.Equal("/v2/mcp", fromCliEquals.Path);

        var filtered = TransportOptions.FilterHostArgs(["--transport", "http", "--port=5150", "--urls", "http://127.0.0.1:5150"]);
        Assert.Equal(["--urls", "http://127.0.0.1:5150"], filtered);

        Assert.Throws<ArgumentException>(() => TransportOptions.Parse(["--transport", "websocket"], _ => null));
        Assert.Throws<ArgumentException>(() => TransportOptions.Parse(["--port", "99999"], _ => null));
        Assert.Throws<ArgumentException>(() => TransportOptions.Parse(["--port", "not-a-number"], _ => null));
    }

    [Fact]
    public async Task WorkspaceResolver_EnforcesHashDeterminismPriorityOrderAndHttpHomeGuard()
    {
        var repoA = Path.Combine(_tempRoot, "repo-a");
        var repoB = Path.Combine(_tempRoot, "repo-b");
        var repoC = Path.Combine(_tempRoot, "repo-c");
        var repoD = Path.Combine(_tempRoot, "repo-d");
        var fakeHome = Path.Combine(_tempRoot, "fake-home");

        Directory.CreateDirectory(repoA);
        Directory.CreateDirectory(repoB);
        Directory.CreateDirectory(repoC);
        Directory.CreateDirectory(repoD);
        Directory.CreateDirectory(fakeHome);

        // Hash determinism invariant to trailing separators
        var hash1 = WorkspaceResolver.ComputeWorkspaceHash(repoA);
        var hash2 = WorkspaceResolver.ComputeWorkspaceHash(repoA + Path.DirectorySeparatorChar);
        Assert.Equal(16, hash1.Length);
        Assert.Equal(hash1, hash2);
        Assert.True(WorkspaceResolver.IsValidWorkspaceHash(hash1));

        var envMap = new Dictionary<string, string?>
        {
            ["TARGET_REPO_ROOT"] = repoB,
            ["CLAUDE_PROJECT_DIR"] = repoC,
            ["VSCODE_CWD"] = repoD
        };

        var options = new CoordinatorOptions
        {
            CacheRootDir = _cacheRoot,
            ServerBaseDirectory = _serverBaseDir
        };

        var httpTransport = new TransportOptions { Mode = McpTransportMode.Http };
        var resolver = new WorkspaceResolver(
            options,
            httpTransport,
            NullLogger<WorkspaceResolver>.Instance,
            getEnv: k => envMap.GetValueOrDefault(k),
            getCurrentDirectory: () => fakeHome,
            getUserProfile: () => fakeHome);

        // 1. Explicit repoPath wins over env vars
        var fromParam = await resolver.ResolveAsync(repoPath: repoA);
        Assert.Equal(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(repoA)), fromParam.TargetRepoRoot);
        Assert.Equal("parameter:repoPath", fromParam.ResolutionSource);
        Assert.True(fromParam.IsExternalCache);
        Assert.Empty(Directory.GetFileSystemEntries(repoA));

        // 2. TARGET_REPO_ROOT wins over CLAUDE_PROJECT_DIR and VSCODE_CWD
        var fromTargetEnv = await resolver.ResolveAsync();
        Assert.Equal(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(repoB)), fromTargetEnv.TargetRepoRoot);
        Assert.Equal("env:TARGET_REPO_ROOT", fromTargetEnv.ResolutionSource);

        // 3. CLAUDE_PROJECT_DIR wins over VSCODE_CWD
        envMap.Remove("TARGET_REPO_ROOT");
        var fromClaudeEnv = await resolver.ResolveAsync();
        Assert.Equal(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(repoC)), fromClaudeEnv.TargetRepoRoot);
        Assert.Equal("env:CLAUDE_PROJECT_DIR", fromClaudeEnv.ResolutionSource);

        // 4. VSCODE_CWD wins over CWD
        envMap.Remove("CLAUDE_PROJECT_DIR");
        var fromVscodeEnv = await resolver.ResolveAsync();
        Assert.Equal(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(repoD)), fromVscodeEnv.TargetRepoRoot);
        Assert.Equal("env:VSCODE_CWD", fromVscodeEnv.ResolutionSource);

        // 5. HTTP daemon guardrail rejects $HOME or "/" when not a git repo
        envMap.Remove("VSCODE_CWD");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => resolver.ResolveAsync());
        Assert.Contains("HTTP daemon mode", ex.Message, StringComparison.Ordinal);

        var rootPath = Path.GetPathRoot(_tempRoot)!;
        var rootCwdResolver = new WorkspaceResolver(
            options,
            httpTransport,
            NullLogger<WorkspaceResolver>.Instance,
            getEnv: _ => null,
            getCurrentDirectory: () => rootPath,
            getUserProfile: () => fakeHome);
        await Assert.ThrowsAsync<InvalidOperationException>(() => rootCwdResolver.ResolveAsync());
    }

    [Fact]
    public async Task HttpTransport_EnforcesOriginCheckOptionalBearerAuthHealthzAndInitialize()
    {
        Assert.True(McpHttpSecurityMiddleware.IsAllowedOrigin("http://localhost:3000"));
        Assert.True(McpHttpSecurityMiddleware.IsAllowedOrigin("http://127.0.0.1:5150"));
        Assert.True(McpHttpSecurityMiddleware.IsAllowedOrigin("http://[::1]:5150"));
        Assert.True(McpHttpSecurityMiddleware.IsAllowedOrigin("vscode-webview://1234"));
        Assert.True(McpHttpSecurityMiddleware.IsAllowedOrigin("cursor://anysphere"));
        Assert.False(McpHttpSecurityMiddleware.IsAllowedOrigin("https://evil.example"));
        Assert.False(McpHttpSecurityMiddleware.IsAllowedOrigin("http://localhost.evil.example"));

        var coordinatorOptions = new CoordinatorOptions
        {
            CacheRootDir = _cacheRoot,
            ServerBaseDirectory = _serverBaseDir,
            EnableDownstreamMcps = false
        };
        var transportOptions = new TransportOptions
        {
            Mode = McpTransportMode.Http,
            Host = "127.0.0.1",
            Port = 5150,
            Path = "/mcp",
            AuthToken = "test-bearer-secret"
        };

        await using var app = McpHttpApplicationBuilder.Build(
            [],
            coordinatorOptions,
            transportOptions,
            builder =>
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Logging.ClearProviders();
            });

        await app.StartAsync();
        try
        {
            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            using var client = new HttpClient { BaseAddress = new Uri(address) };

            // 1. /healthz is accessible without Bearer auth and returns 200 OK JSON
            var healthResp = await client.GetAsync("/healthz");
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            var healthBody = await healthResp.Content.ReadAsStringAsync();
            Assert.Contains("\"status\":\"ok\"", healthBody, StringComparison.Ordinal);
            Assert.Contains("\"transport\":\"http\"", healthBody, StringComparison.Ordinal);

            const string initializeJson = """
                {
                  "jsonrpc": "2.0",
                  "id": 1,
                  "method": "initialize",
                  "params": {
                    "protocolVersion": "2025-11-25",
                    "capabilities": {},
                    "clientInfo": { "name": "test-client", "version": "1.0.0" }
                  }
                }
                """;

            HttpRequestMessage BuildMcpRequest(string? origin = null, string? bearer = null)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
                {
                    Content = new StringContent(initializeJson, Encoding.UTF8, "application/json")
                };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (origin is not null)
                {
                    req.Headers.Add("Origin", origin);
                }
                if (bearer is not null)
                {
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                }
                return req;
            }

            // 2. Forged external Origin is rejected with 403 Forbidden
            using var evilOriginReq = BuildMcpRequest(origin: "https://evil.example", bearer: "test-bearer-secret");
            var evilOriginResp = await client.SendAsync(evilOriginReq);
            Assert.Equal(HttpStatusCode.Forbidden, evilOriginResp.StatusCode);

            // 3. Missing or wrong Bearer token returns 401 Unauthorized
            using var missingTokenReq = BuildMcpRequest(origin: "http://127.0.0.1:5150");
            var missingTokenResp = await client.SendAsync(missingTokenReq);
            Assert.Equal(HttpStatusCode.Unauthorized, missingTokenResp.StatusCode);

            using var wrongTokenReq = BuildMcpRequest(origin: "http://127.0.0.1:5150", bearer: "wrong-token");
            var wrongTokenResp = await client.SendAsync(wrongTokenReq);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongTokenResp.StatusCode);

            // 4. Valid localhost Origin + valid Bearer token completes MCP initialize with 200 OK
            using var validReq = BuildMcpRequest(origin: "http://127.0.0.1:5150", bearer: "test-bearer-secret");
            var validResp = await client.SendAsync(validReq);
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
            var validBody = await validResp.Content.ReadAsStringAsync();
            Assert.Contains("ProductEngineer.Mcp", validBody, StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task ConcurrentMultiWorkspaceAudits_IsolateExternalCachesWithZeroRepoFootprint()
    {
        var repoOne = Path.Combine(_tempRoot, "concurrent-one");
        var repoTwo = Path.Combine(_tempRoot, "concurrent-two");
        Directory.CreateDirectory(repoOne);
        Directory.CreateDirectory(repoTwo);

        var realCli = new CliProcessRunner();
        await InitGitRepoAsync(realCli, repoOne, "FirstRepo.cs");
        await InitGitRepoAsync(realCli, repoTwo, "SecondRepo.cs");

        var options = new CoordinatorOptions
        {
            CacheRootDir = _cacheRoot,
            ServerBaseDirectory = _serverBaseDir,
            TimeoutSeconds = 30,
            SemgrepCommand = string.Empty
        };
        var transport = new TransportOptions { Mode = McpTransportMode.Http };
        var resolver = new WorkspaceResolver(options, transport, NullLogger<WorkspaceResolver>.Instance);
        var downstream = new StubDownstreamMcpManager();
        var rtk = new RtkCommandWrapper(realCli, options, NullLogger<RtkCommandWrapper>.Instance);
        var fingerprint = new GitFingerprintService(realCli, options);
        var stateStore = new AuditStateStore(NullLogger<AuditStateStore>.Instance);
        var deterministic = new DeterministicAuditService(options, downstream, realCli, NullLogger<DeterministicAuditService>.Instance);
        var compressor = new PayloadCompressor(options, downstream, NullLogger<PayloadCompressor>.Instance);
        var gateway = new GatewayRoutingConfigurator(options);
        var prompts = new BmadPrompts(options, resolver);

        var tools = new ProductEngineerTools(
            options,
            transport,
            resolver,
            downstream,
            realCli,
            rtk,
            fingerprint,
            stateStore,
            deterministic,
            compressor,
            gateway,
            prompts,
            NullLogger<ProductEngineerTools>.Instance);

        var taskOne = tools.AuditArchitectureAsync(repoOne);
        var taskTwo = tools.AuditArchitectureAsync(repoTwo);
        await Task.WhenAll(taskOne, taskTwo);

        var hashOne = WorkspaceResolver.ComputeWorkspaceHash(repoOne);
        var hashTwo = WorkspaceResolver.ComputeWorkspaceHash(repoTwo);
        Assert.NotEqual(hashOne, hashTwo);

        Assert.False(Directory.Exists(Path.Combine(repoOne, ".product-audit")));
        Assert.False(Directory.Exists(Path.Combine(repoTwo, ".product-audit")));

        var resources = new AuditArtifactResources(resolver);
        var artifactOne = await resources.ReadWorkspaceArtifactAsync(hashOne, "architecture_map.md");
        var artifactTwo = await resources.ReadWorkspaceArtifactAsync(hashTwo, "architecture_map.md");

        Assert.Contains(repoOne, artifactOne, StringComparison.Ordinal);
        Assert.DoesNotContain(repoTwo, artifactOne, StringComparison.Ordinal);
        Assert.Contains(repoTwo, artifactTwo, StringComparison.Ordinal);
        Assert.DoesNotContain(repoOne, artifactTwo, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WorkspaceResolver_McpRootsList_BeatsEnvVarsDecodesPercentEncodedFileUrisAndSkipsInvalidRoots()
    {
        var spacedRepo = Path.Combine(_tempRoot, "repo with spaces");
        var envRepo = Path.Combine(_tempRoot, "env-fallback-repo");
        var missingRepo = Path.Combine(_tempRoot, "does-not-exist");
        Directory.CreateDirectory(spacedRepo);
        Directory.CreateDirectory(envRepo);

        var options = new CoordinatorOptions
        {
            CacheRootDir = _cacheRoot,
            ServerBaseDirectory = _serverBaseDir,
            DefaultTargetRepoRoot = envRepo
        };
        var transport = new TransportOptions { Mode = McpTransportMode.Stdio };
        var resolver = new WorkspaceResolver(
            options,
            transport,
            NullLogger<WorkspaceResolver>.Instance,
            getEnv: k => k == "TARGET_REPO_ROOT" ? envRepo : null);

        var tools = CreateToolsInstance(options, transport, resolver);

        var spacedFileUri = new Uri(spacedRepo).AbsoluteUri;
        Assert.Contains("%20", spacedFileUri, StringComparison.Ordinal);

#pragma warning disable MCP9005
        var rootsHandler = new Func<ListRootsRequestParams?, CancellationToken, ValueTask<ListRootsResult>>((_, _) =>
            ValueTask.FromResult(new ListRootsResult
            {
                Roots =
                [
                    new Root { Uri = "https://example.com/not-a-local-root", Name = "web" },
                    new Root { Uri = new Uri(missingRepo).AbsoluteUri, Name = "missing" },
                    new Root { Uri = spacedFileUri, Name = "spaced-local" }
                ]
            }));
#pragma warning restore MCP9005

        await RunWithConnectedInMemoryMcpPairAsync(tools, rootsHandler, async client =>
        {
            // 1. No repoPath -> roots/list beats TARGET_REPO_ROOT, skips non-file/missing URIs, decodes %20
            var healthFromRoots = await client.CallToolAsync(
                "check_health",
                new Dictionary<string, object?> { ["probeDownstreamMcps"] = false });
            var textFromRoots = ExtractText(healthFromRoots);

            Assert.Contains(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(spacedRepo)), textFromRoots, StringComparison.Ordinal);
            Assert.Contains("source: `mcp:roots/list`", textFromRoots, StringComparison.Ordinal);

            // 2. Explicit repoPath parameter still wins over roots/list
            var healthFromParam = await client.CallToolAsync(
                "check_health",
                new Dictionary<string, object?>
                {
                    ["repoPath"] = envRepo,
                    ["probeDownstreamMcps"] = false
                });
            var textFromParam = ExtractText(healthFromParam);

            Assert.Contains(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(envRepo)), textFromParam, StringComparison.Ordinal);
            Assert.Contains("source: `parameter:repoPath`", textFromParam, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task WorkspaceResolver_McpRootsList_FallsBackGracefullyOnClientErrorOrEmptyRoots()
    {
        var envRepo = Path.Combine(_tempRoot, "env-fallback-repo");
        Directory.CreateDirectory(envRepo);

        var options = new CoordinatorOptions
        {
            CacheRootDir = _cacheRoot,
            ServerBaseDirectory = _serverBaseDir,
            DefaultTargetRepoRoot = envRepo
        };
        var transport = new TransportOptions { Mode = McpTransportMode.Stdio };
        var resolver = new WorkspaceResolver(
            options,
            transport,
            NullLogger<WorkspaceResolver>.Instance,
            getEnv: k => k == "TARGET_REPO_ROOT" ? envRepo : null);

        var tools = CreateToolsInstance(options, transport, resolver);

        // 1. RootsHandler throws -> falls back cleanly to env:TARGET_REPO_ROOT
#pragma warning disable MCP9005
        var throwingHandler = new Func<ListRootsRequestParams?, CancellationToken, ValueTask<ListRootsResult>>((_, _) =>
            throw new InvalidOperationException("Client roots lookup failed"));
#pragma warning restore MCP9005

        await RunWithConnectedInMemoryMcpPairAsync(tools, throwingHandler, async client =>
        {
            var result = await client.CallToolAsync(
                "check_health",
                new Dictionary<string, object?> { ["probeDownstreamMcps"] = false });
            var text = ExtractText(result);

            Assert.Contains(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(envRepo)), text, StringComparison.Ordinal);
            Assert.Contains("source: `env:TARGET_REPO_ROOT`", text, StringComparison.Ordinal);
        });

        // 2. RootsHandler returns empty list -> falls back cleanly to env:TARGET_REPO_ROOT
#pragma warning disable MCP9005
        var emptyHandler = new Func<ListRootsRequestParams?, CancellationToken, ValueTask<ListRootsResult>>((_, _) =>
            ValueTask.FromResult(new ListRootsResult { Roots = [] }));
#pragma warning restore MCP9005

        await RunWithConnectedInMemoryMcpPairAsync(tools, emptyHandler, async client =>
        {
            var result = await client.CallToolAsync(
                "check_health",
                new Dictionary<string, object?> { ["probeDownstreamMcps"] = false });
            var text = ExtractText(result);

            Assert.Contains(CoordinatorOptions.NormalizeDirectoryPath(Path.GetFullPath(envRepo)), text, StringComparison.Ordinal);
            Assert.Contains("source: `env:TARGET_REPO_ROOT`", text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task HttpMode_SessionIsolation_PreventsCrossClientWorkspaceAndPromptBleedAndExpiresIdleSessions()
    {
        var repoA = Path.Combine(_tempRoot, "session-repo-a");
        var repoB = Path.Combine(_tempRoot, "session-repo-b");
        var fakeHome = Path.Combine(_tempRoot, "daemon-home");
        Directory.CreateDirectory(repoA);
        Directory.CreateDirectory(repoB);
        Directory.CreateDirectory(fakeHome);

        var realCli = new CliProcessRunner();
        await InitGitRepoAsync(realCli, repoA, "Alpha.cs");
        await InitGitRepoAsync(realCli, repoB, "Beta.cs");

        Directory.CreateDirectory(Path.Combine(repoA, ".bmad"));
        File.WriteAllText(Path.Combine(repoA, ".bmad", "analyst.md"), "REPO_A_BMAD_OVERRIDE");

        // 1. Unit-level verification of HTTP session isolation, TTL expiration, and bounded MemoryCache eviction
        var unitOptions = new CoordinatorOptions
        {
            CacheRootDir = _cacheRoot,
            ServerBaseDirectory = _serverBaseDir
        };
        var httpTransport = new TransportOptions { Mode = McpTransportMode.Http };
        using (var unitResolver = new WorkspaceResolver(
                   unitOptions,
                   httpTransport,
                   NullLogger<WorkspaceResolver>.Instance,
                   getEnv: _ => null,
                   getCurrentDirectory: () => fakeHome,
                   getUserProfile: () => fakeHome,
                   sessionIdleTimeout: TimeSpan.FromMilliseconds(150),
                   maxTrackedSessions: 2))
        {
            var wsA = await unitResolver.ResolveAsync(repoPath: repoA);
            var wsB = await unitResolver.ResolveAsync(repoPath: repoB);

            // ResolveAsync without sessionId in HTTP mode never populates global fallback
            Assert.Null(unitResolver.GetTrackedWorkspace(sessionId: null));
            Assert.Null(unitResolver.GetTrackedWorkspace("session-B"));

            unitResolver.TrackSessionWorkspace("session-A", wsA);
            Assert.Equal(wsA.TargetRepoRoot, unitResolver.GetTrackedWorkspace("session-A")?.TargetRepoRoot);
            Assert.Null(unitResolver.GetTrackedWorkspace("session-B"));
            Assert.Null(unitResolver.GetTrackedWorkspace(null));

            // Sliding TTL expires idle session-A
            await Task.Delay(250);
            Assert.Null(unitResolver.GetTrackedWorkspace("session-A"));

            // SizeLimit=2 bounds tracked session entries when more than 2 sessions are added
            unitResolver.TrackSessionWorkspace("s1", wsA);
            unitResolver.TrackSessionWorkspace("s2", wsB);
            unitResolver.TrackSessionWorkspace("s3", wsA);
            unitResolver.CompactTrackedSessions(1.0);
            Assert.True(unitResolver.TrackedSessionCount <= 2);
        }

        // 2. Live 2-session HTTP integration test over real Streamable HTTP transport
        var coordinatorOptions = new CoordinatorOptions
        {
            CacheRootDir = _cacheRoot,
            ServerBaseDirectory = _serverBaseDir,
            EnableDownstreamMcps = false,
            SemgrepCommand = string.Empty
        };
        var transportOptions = new TransportOptions
        {
            Mode = McpTransportMode.Http,
            Host = "127.0.0.1",
            Port = 5150,
            Path = "/mcp"
        };

        await using var app = McpHttpApplicationBuilder.Build(
            [],
            coordinatorOptions,
            transportOptions,
            builder =>
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.Logging.ClearProviders();
                builder.Services.AddSingleton(sp => new WorkspaceResolver(
                    sp.GetRequiredService<CoordinatorOptions>(),
                    sp.GetRequiredService<TransportOptions>(),
                    sp.GetRequiredService<ILogger<WorkspaceResolver>>(),
                    getEnv: _ => null,
                    getCurrentDirectory: () => fakeHome,
                    getUserProfile: () => fakeHome));
            });

        await app.StartAsync();
        try
        {
            var address = app.Services
                .GetRequiredService<IServer>()
                .Features
                .Get<IServerAddressesFeature>()!
                .Addresses
                .First();

            var mcpEndpoint = new Uri($"{address}/mcp");

            await using var clientA = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = mcpEndpoint,
                    TransportMode = HttpTransportMode.StreamableHttp
                }, NullLoggerFactory.Instance),
                new McpClientOptions
                {
                    ProtocolVersion = "2025-11-25",
                    ClientInfo = new Implementation { Name = "client-a", Version = "1.0.0" }
                });

            await using var clientB = await McpClient.CreateAsync(
                new HttpClientTransport(new HttpClientTransportOptions
                {
                    Endpoint = mcpEndpoint,
                    TransportMode = HttpTransportMode.StreamableHttp
                }, NullLoggerFactory.Instance),
                new McpClientOptions
                {
                    ProtocolVersion = "2025-11-25",
                    ClientInfo = new Implementation { Name = "client-b", Version = "1.0.0" }
                });

            Assert.NotNull(clientA.SessionId);
            Assert.NotNull(clientB.SessionId);
            Assert.NotEqual(clientA.SessionId, clientB.SessionId);

            // Session A audits repoA (with .bmad/analyst.md override)
            var auditAResult = await clientA.CallToolAsync(
                "audit_architecture",
                new Dictionary<string, object?> { ["repoPath"] = repoA });
            Assert.Contains("Architecture Audit Complete", ExtractText(auditAResult), StringComparison.Ordinal);

            // Session B (before calling any tool) reads audit://artifacts/architecture_map.md -> must NOT see repoA
            var earlyReadBException = await Assert.ThrowsAnyAsync<Exception>(() =>
                clientB.ReadResourceAsync("audit://artifacts/architecture_map.md").AsTask());
            Assert.NotNull(earlyReadBException);

            // Session B requests bmad_analyst_audit prompt without repoPath -> must NOT get REPO_A_BMAD_OVERRIDE
            var promptB = await clientB.GetPromptAsync("bmad_analyst_audit");
            var promptBText = string.Join("\n", promptB.Messages.Select(m => m.Content is TextContentBlock tb ? tb.Text : string.Empty));
            Assert.DoesNotContain("REPO_A_BMAD_OVERRIDE", promptBText, StringComparison.Ordinal);
            Assert.Contains("ANALYST", promptBText, StringComparison.Ordinal);

            // Session B now audits repoB; each session reads only its own workspace artifact
            var auditBResult = await clientB.CallToolAsync(
                "audit_architecture",
                new Dictionary<string, object?> { ["repoPath"] = repoB });
            Assert.Contains("Architecture Audit Complete", ExtractText(auditBResult), StringComparison.Ordinal);

            var readA = await clientA.ReadResourceAsync("audit://artifacts/architecture_map.md");
            var readB = await clientB.ReadResourceAsync("audit://artifacts/architecture_map.md");
            var textA = string.Join("\n", readA.Contents.OfType<TextResourceContents>().Select(c => c.Text));
            var textB = string.Join("\n", readB.Contents.OfType<TextResourceContents>().Select(c => c.Text));

            Assert.Contains(repoA, textA, StringComparison.Ordinal);
            Assert.DoesNotContain(repoB, textA, StringComparison.Ordinal);
            Assert.Contains(repoB, textB, StringComparison.Ordinal);
            Assert.DoesNotContain(repoA, textB, StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private ProductEngineerTools CreateToolsInstance(
        CoordinatorOptions options,
        TransportOptions transport,
        WorkspaceResolver resolver)
    {
        var cli = new CliProcessRunner();
        var downstream = new StubDownstreamMcpManager();
        var rtk = new RtkCommandWrapper(cli, options, NullLogger<RtkCommandWrapper>.Instance);
        var fingerprint = new GitFingerprintService(cli, options);
        var stateStore = new AuditStateStore(NullLogger<AuditStateStore>.Instance);
        var deterministic = new DeterministicAuditService(options, downstream, cli, NullLogger<DeterministicAuditService>.Instance);
        var compressor = new PayloadCompressor(options, downstream, NullLogger<PayloadCompressor>.Instance);
        var gateway = new GatewayRoutingConfigurator(options);
        var prompts = new BmadPrompts(options, resolver);

        return new ProductEngineerTools(
            options,
            transport,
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

#pragma warning disable MCP9005
    private static async Task RunWithConnectedInMemoryMcpPairAsync(
        ProductEngineerTools tools,
        Func<ListRootsRequestParams?, CancellationToken, ValueTask<ListRootsResult>> rootsHandler,
        Func<McpClient, Task> testAction)
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();

        await using var serverTransport = new StreamServerTransport(
            clientToServer.Reader.AsStream(),
            serverToClient.Writer.AsStream(),
            "in-memory-test-server",
            NullLoggerFactory.Instance);

        var checkHealthMethod = typeof(ProductEngineerTools).GetMethod(nameof(ProductEngineerTools.CheckHealthAsync))!;
        var checkHealthTool = McpServerTool.Create(
            checkHealthMethod,
            tools,
            new McpServerToolCreateOptions { Name = "check_health" });

        var serverOptions = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "ProductEngineer.Mcp.Test", Version = "1.0.0" },
            ToolCollection = [checkHealthTool]
        };

        await using var server = McpServer.Create(serverTransport, serverOptions, NullLoggerFactory.Instance);
        using var serverCts = new CancellationTokenSource();
        var serverRunTask = server.RunAsync(serverCts.Token);

        var clientTransport = new StreamClientTransport(
            clientToServer.Writer.AsStream(),
            serverToClient.Reader.AsStream(),
            NullLoggerFactory.Instance);

        await using var client = await McpClient.CreateAsync(
            clientTransport,
            new McpClientOptions
            {
                ProtocolVersion = "2025-11-25",
                ClientInfo = new Implementation { Name = "in-memory-test-client", Version = "1.0.0" },
                Handlers = new McpClientHandlers
                {
                    RootsHandler = rootsHandler
                }
            });

        try
        {
            await testAction(client);
        }
        finally
        {
            await clientToServer.Writer.CompleteAsync();
            await serverCts.CancelAsync();
            try
            {
                await serverRunTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                // Normal test shutdown.
            }
            await serverToClient.Writer.CompleteAsync();
            await clientToServer.Reader.CompleteAsync();
            await serverToClient.Reader.CompleteAsync();
        }
    }
#pragma warning restore MCP9005

    private static string ExtractText(CallToolResult result) =>
        string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));

    private static async Task InitGitRepoAsync(CliProcessRunner cli, string repoDir, string fileName)
    {
        await RunGitAsync(cli, repoDir, "init");
        await RunGitAsync(cli, repoDir, "config", "user.email", "test@example.com");
        await RunGitAsync(cli, repoDir, "config", "user.name", "Test User");
        await File.WriteAllTextAsync(Path.Combine(repoDir, fileName), "// sample\n");
        await RunGitAsync(cli, repoDir, "add", fileName);
        await RunGitAsync(cli, repoDir, "commit", "-m", $"Add {fileName}");
    }

    private static async Task RunGitAsync(CliProcessRunner cli, string repoDir, params string[] args)
    {
        var res = await cli.RunAsync("git", args, repoDir, timeout: TimeSpan.FromSeconds(10));
        Assert.True(res.Success, $"git {string.Join(' ', args)} failed: {res.StandardError}");
    }

    private sealed class StubDownstreamMcpManager : IDownstreamMcpManager
    {
        public Task<DownstreamProbeResult> ProbeServerAsync(
            DownstreamServerKind server,
            string targetRepoRoot,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DownstreamProbeResult(server, true, 1, ["get_architecture"]));

        public Task<DownstreamToolCallResult> CallToolAsync(
            DownstreamServerKind server,
            string targetRepoRoot,
            IReadOnlyList<string> candidateToolNames,
            IReadOnlyDictionary<string, object?> arguments,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DownstreamToolCallResult(
                true,
                $"Stub graph for {Path.GetFileName(targetRepoRoot)}",
                ResolvedToolName: candidateToolNames.FirstOrDefault() ?? "get_architecture"));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
