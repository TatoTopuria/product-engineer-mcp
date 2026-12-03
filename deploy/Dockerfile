# Multi-stage Dockerfile for ProductEngineer.Mcp (Streamable HTTP Daemon)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy solution and project files first for layer caching
COPY ProductEngineer.Mcp.sln ./
COPY src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj src/ProductEngineer.Mcp/
COPY tests/ProductEngineer.Mcp.Tests/ProductEngineer.Mcp.Tests.csproj tests/ProductEngineer.Mcp.Tests/
RUN dotnet restore src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj

# Copy source, bundled prompts, and AST rules
COPY src/ src/
COPY prompts/ prompts/
COPY rules/ rules/
COPY README.md ./

RUN dotnet publish src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj \
    -c Release \
    -o /app/publish \
    --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Core CLI prerequisite (git) + healthcheck utility (curl)
RUN apt-get update \
    && apt-get install -y --no-install-recommends git curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*

# ---------------------------------------------------------------------------
# Optional Optimization Layers (uncomment what you want baked into the image)
# ---------------------------------------------------------------------------
# 1. Node.js / npx (for Repomix, Task Master, Context7)
# RUN apt-get update && apt-get install -y --no-install-recommends nodejs npm && rm -rf /var/lib/apt/lists/*
#
# 2. Python + uv / uvx + semgrep (for Serena, ast-grep-mcp, Semgrep)
# RUN apt-get update && apt-get install -y --no-install-recommends python3 python3-pip \
#     && pip3 install --no-cache-dir --break-system-packages uv semgrep \
#     && rm -rf /var/lib/apt/lists/*
#
# 3. ast-grep CLI
# RUN npm install -g @ast-grep/cli
#
# 4. RTK (Rust Token Killer) & codebase-memory-mcp
# COPY --from=ghcr.io/rtk-ai/rtk:latest /usr/local/bin/rtk /usr/local/bin/rtk
# COPY --from=ghcr.io/DeusData/codebase-memory-mcp:latest /usr/local/bin/codebase-memory-mcp /usr/local/bin/codebase-memory-mcp
# ---------------------------------------------------------------------------

RUN mkdir -p /cache
ENV PRODUCT_AUDIT_CACHE_DIR=/cache \
    MCP_TRANSPORT=http \
    MCP_HTTP_HOST=0.0.0.0 \
    MCP_HTTP_PORT=5150 \
    MCP_HTTP_PATH=/mcp

COPY --from=build /app/publish ./

EXPOSE 5150

HEALTHCHECK --interval=15s --timeout=5s --retries=5 \
    CMD curl -fsS http://127.0.0.1:5150/healthz || exit 1

ENTRYPOINT ["dotnet", "ProductEngineer.Mcp.dll", "--transport", "http", "--host", "0.0.0.0", "--port", "5150"]
