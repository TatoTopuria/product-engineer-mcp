# ProductEngineer.Mcp

**[English](#english) | [ქართული (Georgian)](#georgian)**

A dual-transport (**`stdio`** + **Streamable HTTP**), zero-target-repository-footprint **Coordinator MCP Server in C# (.NET 10)** that orchestrates **codebase-memory-mcp**, **Serena**, **Repomix**, **Claude Task Master**, **Context7**, **ast-grep**, **Semgrep**, **RTK**, **Headroom**, **Bifrost**, **PR-Agent** (with automatic `git diff` fallback), and **BMAD-METHOD** personas behind a compact 5-tool MCP facade.

---

<a id="english"></a>

## English Documentation

### Overview & Key Capabilities

- **Single Codebase, Dual Transport (`--transport stdio|http`):**
  - **`stdio` (default):** Lightweight host (`Host.CreateApplicationBuilder`) with strict `stdout` JSON-RPC purity (all diagnostics routed to `stderr`), ideal for zero-daemon `dnx ProductEngineer.Mcp --yes` invocations.
  - **`http` (Streamable HTTP):** Shared warm daemon (`WebApplication`) exposing `/mcp` and `GET /healthz` on `http://127.0.0.1:5150` by default via `ModelContextProtocol.AspNetCore`, attachable globally across Claude Code, GitHub Copilot / VS Code, Cursor, and Antigravity.
- **Zero Target-Repository Footprint:**
  - Auditing any repository **never** creates `.product-audit/`, `.mcp.json`, `SKILL.md`, or `.gitignore` edits inside the target repository by default.
  - All `.state.json` caches, `workspace.json` metadata, and generated Markdown artifacts live in an external user-level cache directory and are exposed cleanly via MCP Resources.
- **Thread-Safe Multi-Repo Daemon Concurrency:**
  - Per-workspace `SemaphoreSlim` locks serialize cache and artifact writes per repository.
  - Repo-scoped downstream MCP sessions (`codebase-memory-mcp`, `Serena`, `Repomix`, `TaskMaster`, `ast-grep`, `Semgrep`) are keyed by canonical repository path so multiple IDEs can audit different repositories concurrently against one HTTP daemon.
- **`dnx` .NET MCP Tool Packaging:**
  - Packaged with `PackAsTool=true`, `PackageType=McpServer`, `ToolCommandName=product-engineer-mcp`, `.mcp/server.json`, bundled `prompts/`, and `rules/ast-grep/`.

---

### Zero Target-Repository Footprint & Workspace Discovery

#### 1. External Cache Storage
By default, state and generated Markdown artifacts are written to:
- **macOS / Linux:** `~/.cache/product-engineer-mcp/workspaces/<16-char-sha256-hash>/`
- **Windows:** `%LOCALAPPDATA%\product-engineer-mcp\workspaces\<16-char-sha256-hash>\`
- **Custom Override:** Set `PRODUCT_AUDIT_CACHE_DIR` to relocate the cache root.
- **Explicit Repo-Local Opt-In:** Pass `outputDir` explicitly on a tool call (validated against path traversal via canonical containment inside `targetRepoRoot`) only if you intentionally want files written inside the repository.

Each workspace cache directory stores:
- `.state.json` — Git-SHA fingerprint, active tier, timings, and cached executive summary
- `workspace.json` — Canonical `repoPath`, `workspaceHash`, and `lastAccessedUtc`
- Generated artifacts: `architecture_map.md`, `upgrade_prd.md`, `research_brief.md`, `upgrade_roadmap.md`, `local_review.md`

#### 2. Workspace Resolution Priority
Target repositories are discovered automatically in strict priority order:
1. Explicit `repoPath` parameter passed to the tool
2. MCP client **`roots/list`** capability (`file://` root URI)
3. `TARGET_REPO_ROOT` environment variable
4. `CLAUDE_PROJECT_DIR` environment variable
5. `VSCODE_CWD` environment variable
6. Current working directory *(in `http` daemon mode, a guardrail rejects `/` or `$HOME` when not a git repository so the daemon never audits your home directory by accident)*

#### 3. Global `.env` Precedence
Shared API keys and gateway settings are loaded without touching target repositories:
1. Existing process environment variables (highest priority, never overwritten)
2. User global config: `~/.config/product-engineer-mcp/.env`
3. Server binary directory: `<AppContext.BaseDirectory>/.env`

---

### Connection Modes (Global IDE / CLI Configs)

#### Mode A: `dnx` Stdio (Zero Daemons, On-Demand)

Test locally from the packed NuGet output before publishing to NuGet.org or GitHub Packages:
```bash
dotnet pack src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj -c Release -o ./artifacts
dnx ProductEngineer.Mcp --yes --source ./artifacts
```

Or configure a GitHub Packages NuGet source:
```bash
dotnet nuget add source https://nuget.pkg.github.com/<OWNER>/index.json --name github --username <USER> --password <TOKEN>
dnx ProductEngineer.Mcp --yes --source github
```

<details open>
<summary><strong>Copy-Paste Global Configs — Mode A (<code>dnx</code> Stdio)</strong></summary>

**Claude Code (`~/.claude.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

**GitHub Copilot / VS Code (User `mcp.json`):**
```json
{
  "servers": {
    "product-engineer": {
      "type": "stdio",
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

**Cursor (`~/.cursor/mcp.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

**Antigravity (`~/.gemini/antigravity/mcp_config.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

*(For local unpacked testing, append `"--source", "/absolute/path/to/product-engineer-mcp/artifacts"` to `args`, or set `"command": "/absolute/path/to/product-engineer-mcp/publish/ProductEngineer.Mcp"` with `"args": []`.)*

</details>

---

#### Mode B: Shared Warm HTTP Daemon (`http://127.0.0.1:5150/mcp`)

Run one warm background process across all IDEs and repositories.

**CLI Flags & Env Fallbacks:**
- `--transport stdio|http` (`MCP_TRANSPORT`, default `stdio`)
- `--host <ip>` (`MCP_HTTP_HOST`, default `127.0.0.1`)
- `--port <port>` (`MCP_HTTP_PORT`, default `5150`)
- `--path <route>` (`MCP_HTTP_PATH`, default `/mcp`)

**Start Options:**
- **Direct CLI:**
  ```bash
  ./publish/ProductEngineer.Mcp --transport http --host 127.0.0.1 --port 5150 --path /mcp
  ```
- **macOS `launchd` (auto-start on login):**
  ```bash
  # Edit /ABSOLUTE/PATH/TO/publish/ProductEngineer.Mcp in deploy/launchd/com.product-engineer.mcp.plist
  cp deploy/launchd/com.product-engineer.mcp.plist ~/Library/LaunchAgents/
  launchctl load -w ~/Library/LaunchAgents/com.product-engineer.mcp.plist
  ```
- **Linux `systemd` user unit:**
  ```bash
  # Edit ExecStart path in deploy/systemd/product-engineer-mcp.service
  mkdir -p ~/.config/systemd/user
  cp deploy/systemd/product-engineer-mcp.service ~/.config/systemd/user/
  systemctl --user daemon-reload && systemctl --user enable --now product-engineer-mcp.service
  ```
- **Docker Compose (persistent cache volume + `/healthz` healthcheck):**
  ```bash
  docker compose -f deploy/docker-compose.yml up -d --build
  # Optional Redis + Bifrost + Headroom optimization stack:
  docker compose -f deploy/docker-compose.yml --profile optimize up -d --build
  ```

**HTTP Security & Health:**
- **DNS Rebinding Protection:** Rejects requests with a non-localhost/non-IDE `Origin` header (`403 Forbidden`); allows missing `Origin`, `localhost`, `127.0.0.1`, `[::1]`, `vscode-webview://`, and `cursor://`.
- **Optional Bearer Auth:** Set `MCP_AUTH_TOKEN` to enforce `Authorization: Bearer <token>` on `/mcp` using constant-time SHA-256 comparison (`401 Unauthorized` on mismatch).
- **Local Healthcheck:** `GET /healthz` returns `200 OK` JSON `{ "status": "ok", "transport": "http", "uptimeSeconds": ... }`.

<details open>
<summary><strong>Copy-Paste Global Configs — Mode B (Streamable HTTP URL)</strong></summary>

**Claude Code (`~/.claude.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "type": "http",
      "url": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

**GitHub Copilot / VS Code (User `mcp.json`):**
```json
{
  "servers": {
    "product-engineer": {
      "type": "http",
      "url": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

**Cursor (`~/.cursor/mcp.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "url": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

**Antigravity (`~/.gemini/antigravity/mcp_config.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "serverUrl": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

*(If `MCP_AUTH_TOKEN` is configured, add `"headers": { "Authorization": "Bearer <your-token>" }`.)*

</details>

---

### 6-Layer Cost-Reduction & Performance Architecture

1. **Layer 1 — Native Git-SHA Cache & Delta Engine (`Caching/`):**
   Computes a deterministic SHA-256 fingerprint (`git rev-parse HEAD` + `git status --porcelain` + `git diff` + `focusSubpath` + `auditDepth` + analyzer config hash) stored externally in `.state.json`. Unchanged repos return `[CACHE HIT]` in <5 ms at \$0 downstream tokens; small commit deltas (`< INCREMENTAL_DELTA_THRESHOLD`, default `25` files) scan only modified files.
2. **Layer 2 — Transparent CLI Token Compression (`Clients/RtkCommandWrapper.cs`):**
   Proxies eligible read-only CLI commands (`git status`, `git diff`, `git log`, `dotnet test`, `dotnet build`) through [`rtk`](https://github.com/rtk-ai/rtk) when available (`ENABLE_RTK_COMPRESSION=true`), while keeping machine-parsed fingerprint commands (`rev-parse`, `--porcelain`, `--name-only`, `--json`) raw and falling back cleanly on error.
3. **Layer 3 — Tiered Code Intelligence + Background Pre-Warm (`Clients/DownstreamMcpManager.cs`, `Services/DownstreamPrewarmService.cs`):**
   - **Tier 1 (`auto`):** `codebase-memory-mcp` graph/architecture summary (avoids full-repo Repomix dumps).
   - **Tier 2 (`deep`, `focusSubpath`, or Tier 1 fallback):** Serena LSP symbols + `.serena/memories/`.
   - **Tier 3 (`full` or `focusSubpath`):** Repomix compressed codebase pack (`compress=true`).
   - Supports pinned binary overrides (`*_CMD` / `*_ARGS`) and optional non-blocking startup pre-warming (`ENABLE_BACKGROUND_PREWARM=true`).
4. **Layer 4 — Zero-Cost Deterministic Pre-Auditors (`Analyzers/DeterministicAuditService.cs`):**
   Runs `ast-grep` (with bundled C# rules in `rules/ast-grep/`) and `semgrep` concurrently against the repo or modified files *before* LLM review, formatting up to 50 severity-sorted findings into compact Markdown tables.
5. **Layer 5 — Fast-Path Docs (`Context7`) & Reversible Compression (`Compression/PayloadCompressor.cs`):**
   `research_and_plan_backlog` auto-detects packages from `*.csproj`, `package.json`, and `pyproject.toml`, queries `@upstash/context7-mcp` (`resolve-library-id` -> `query-docs`) first, and only triggers Task Master `research` for broader gaps or fallback. Verbose responses pass through optional Headroom MCP (`headroom_compress`) + native C# deduplication/truncation (`MAX_INLINE_CHARS=18000`) linking `audit://artifacts/{name}`.
6. **Layer 6 — Bifrost AI Gateway Routing & Telemetry (`Configuration/GatewayRoutingConfigurator.cs`, `Telemetry/ExecutionMetrics.cs`):**
   When `BIFROST_GATEWAY_URL` is set, injects `OPENAI_BASE_URL`, `ANTHROPIC_BASE_URL`, and `BIFROST_CACHE_NAMESPACE=<repo>:<shortSha>` into child processes without overwriting explicit user overrides. Emits single-line `[metrics]` telemetry to `stderr` and appends `## Execution & Efficiency Metrics` to artifacts.

#### 3-Phase Adoption Guide
- **Phase 1 (Zero Containers):** Publish or pack once; optionally install `rtk` and `codebase-memory-mcp` on `PATH` and keep `auditDepth="auto"`.
- **Phase 2 (Deterministic Scanners + Fast Docs):** Install `ast-grep` / `semgrep` and ensure `npx` is on `PATH` for Context7.
- **Phase 3 (Compression & Gateway Stack):** Start `docker compose -f deploy/docker-compose.yml --profile optimize up -d` and configure `BIFROST_GATEWAY_URL=http://127.0.0.1:8080` (using `deploy/bifrost.config.example.json`).

---

### Exposed MCP Surface

#### Tools (5 Facade Tools)

| Tool | Purpose | Parameters (All Optional Unless Noted) |
| :--- | :--- | :--- |
| `check_health` | Verifies active transport, resolved repo, external cache dir, local CLI prerequisites, all 6 optimization layers, and optional downstream MCP probes. | `repoPath`, `probeDownstreamMcps` (`false`) |
| `audit_architecture` | Runs Git-SHA cache check, deterministic pre-auditors (`ast-grep` + `semgrep`), and tiered intelligence; writes `architecture_map.md`. | `repoPath`, `focusSubpath`, `outputDir`, `auditDepth` (`"auto"` \| `"deep"` \| `"full"`), `forceRefresh` (`false`) |
| `ideate_product_upgrades` | Loads `architecture_map.md` (or lightweight fallback) + BMAD Analyst/PO/Architect rubrics to produce a structured upgrade PRD synthesis package targeting `upgrade_prd.md`. | `repoPath`, `goal`, `architectureMapPath`, `outputDir` |
| `research_and_plan_backlog` | Queries Context7 library docs first, then Task Master for broad architectural gaps & dependency-ordered planning; writes `research_brief.md` and `upgrade_roadmap.md`. | `prdOrFocus` *(required)*, `repoPath`, `runWebResearch` (`true`), `outputDir`, `targetLibraries` |
| `review_local_changes` | Runs `ast-grep` + `semgrep` on modified files, then invokes `pr-agent` or RTK-compressed `git diff` rubric fallback; writes `local_review.md`. | `repoPath`, `baseBranch`, `outputDir` |

#### Prompts (4 BMAD Personas)
Each prompt checks `<targetRepoRoot>/.bmad/` overrides first and falls back to bundled `prompts/*.md`:
- `bmad_analyst_audit` (`repoPath`, `focusSubpath`)
- `bmad_product_owner_prd` (`repoPath`, `goal`)
- `bmad_architect_review` (`repoPath`, `prdPath`)
- `run_full_product_audit` (`repoPath`, `goal`, `focusSubpath`, `baseBranch`, `outputDir`)

#### Resources (Read-Only)
- `audit://artifacts/{name}` — Reads `architecture_map.md`, `research_brief.md`, `upgrade_prd.md`, `upgrade_roadmap.md`, or `local_review.md` from the active session/workspace cache.
- `audit://workspaces/{workspaceHash}/artifacts/{name}` — Reads artifacts by explicit 16-char workspace hash for concurrent multi-repo HTTP clients.

---

### Prerequisites, Build, Test, Pack & Publish

- **.NET SDK 10.0+** (`dotnet --version`)
- **`git`** on `PATH`
- **Node.js / `npx`** on `PATH` *(Repomix, Task Master, Context7)*
- **Python `uv` / `uvx`** on `PATH` *(Serena, ast-grep-mcp)*
- **Optional optimization binaries (gracefully degradable):** `rtk`, `codebase-memory-mcp`, `ast-grep`, `semgrep`, `pr-agent`

```bash
# Build Release (0 warnings / 0 errors)
dotnet build ProductEngineer.Mcp.sln -c Release

# Run unit & integration tests
dotnet test ProductEngineer.Mcp.sln -c Release

# Pack discoverable McpServer .NET tool (.nupkg with .mcp/server.json, prompts/, rules/)
dotnet pack src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj -c Release -o ./artifacts

# Publish standalone executable + ./publish/prompts/ + ./publish/rules/ast-grep/
dotnet publish src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj -c Release -o ./publish
```

### Key Environment Variables
See [`.env.example`](.env.example) for the complete reference:

| Variable | Default | Description |
| :--- | :--- | :--- |
| `MCP_TRANSPORT` | `stdio` | Transport mode (`stdio` or `http`). |
| `MCP_HTTP_HOST` | `127.0.0.1` | Bind host in `http` mode. |
| `MCP_HTTP_PORT` | `5150` | Bind port in `http` mode. |
| `MCP_HTTP_PATH` | `/mcp` | Streamable HTTP route path. |
| `MCP_AUTH_TOKEN` | *(unset)* | Optional Bearer token required on `MCP_HTTP_PATH` (leaves `/healthz` open locally). |
| `PRODUCT_AUDIT_CACHE_DIR` | `~/.cache/product-engineer-mcp` (`%LOCALAPPDATA%\product-engineer-mcp` on Windows) | External cache root for `.state.json`, `workspace.json`, and artifacts. |
| `TARGET_REPO_ROOT` | *(unset)* | Fallback target repository path when `repoPath` and MCP `roots/list` are unavailable. |
| `ENABLE_RTK_COMPRESSION` | `true` | Enables `rtk` CLI compression with transparent raw fallback. |
| `ENABLE_DOWNSTREAM_MCPS` | `true` | Enables internal downstream MCP orchestration. |
| `MAX_INLINE_CHARS` | `18000` | Inline tool response cap before truncating with resource link. |
| `BIFROST_GATEWAY_URL` | *(unset)* | Optional Bifrost AI gateway URL forwarded to child processes. |

### Troubleshooting
- **`Refusing to audit working directory ... in HTTP daemon mode`:** Pass an explicit `repoPath` argument to the tool, enable MCP client `roots/list`, or set `TARGET_REPO_ROOT`.
- **`403 Forbidden` on `/mcp`:** The request `Origin` header is outside `localhost`, `127.0.0.1`, `[::1]`, `vscode-webview://`, and `cursor://`.
- **`401 Unauthorized` on `/mcp`:** `MCP_AUTH_TOKEN` is configured; supply `Authorization: Bearer <token>`.
- **Optional: `github/squad` Integration:** Copy [`integrations/squad/SKILL.md`](integrations/squad/SKILL.md) into `.squad/skills/product-engineer/SKILL.md`, register Mode A or Mode B in `.mcp.json`, and optionally merge [`integrations/squad/squad-roster-snippet.md`](integrations/squad/squad-roster-snippet.md).

---

<a id="georgian"></a>

## ქართული დოკუმენტაცია (Georgian Documentation)

### მიმოხილვა და ძირითადი შესაძლებლობები

**ProductEngineer.Mcp** არის C# (.NET 10)-ზე შექმნილი, ორმაგი ტრანსპორტის (**`stdio`** + **Streamable HTTP**) კოორდინატორი MCP სერვერი **ნულოვანი კვალით სამიზნე რეპოზიტორიში** (*Zero Target-Repository Footprint*). იგი აერთიანებს **codebase-memory-mcp**, **Serena**, **Repomix**, **Claude Task Master**, **Context7**, **ast-grep**, **Semgrep**, **RTK**, **Headroom**, **Bifrost**, **PR-Agent** (`git diff`-ზე ავტომატური გადართვით) და **BMAD-METHOD** პერსონებს ერთ კომპაქტურ 5-ინსტრუმენტიან MCP ფასადში.

- **ერთი კოდი, ორი ტრანსპორტი (`--transport stdio|http`):**
  - **`stdio` (ნაგულისხმევი):** მსუბუქი ჰოსტი (`Host.CreateApplicationBuilder`), სადაც `stdout` სრულად დაცულია სუფთა JSON-RPC შეტყობინებებისთვის (ყველა ლოგი იწერება `stderr`-ზე) — იდეალურია დემონის გარეშე `dnx ProductEngineer.Mcp --yes` გაშვებისთვის.
  - **`http` (Streamable HTTP):** საერთო ფონური დემონი (`WebApplication`), რომელიც `ModelContextProtocol.AspNetCore`-ის საშუალებით ნაგულისხმევად უსმენს `http://127.0.0.1:5150/mcp`-ს და გააჩნია `GET /healthz` ენდპოინტი. ერთი გაშვებული დემონის მიბმა შესაძლებელია გლობალურად URL-ით **Claude Code**, **GitHub Copilot / VS Code**, **Cursor** და **Antigravity**-ში.
- **ნულოვანი კვალი სამიზნე რეპოზიტორიში:**
  - ნებისმიერი რეპოზიტორიის აუდიტისას ნაგულისხმევად **არ იქმნება** `.product-audit/`, `.mcp.json`, `SKILL.md` ან `.gitignore`-ის ცვლილებები სამიზნე რეპოზიტორიის შიგნით.
  - `.state.json` ქეში, `workspace.json` მეტადატა და გენერირებული Markdown არტეფაქტები ინახება მომხმარებლის გარე ქეშის დირექტორიაში და იკითხება MCP რესურსების (`audit://...`) საშუალებით.
- **მრავალ-რეპოზიტორიანი კონკურენტულობა და Thread-Safety:**
  - თითოეული სამუშაო სივრცისთვის გამოიყენება `SemaphoreSlim` ბლოკირება ქეშისა და ფაილების უსაფრთხო ჩაწერისთვის.
  - რეპოზიტორიაზე მიბმული შვილობილი MCP სესიები (`codebase-memory-mcp`, `Serena`, `Repomix`, `TaskMaster`, `ast-grep`, `Semgrep`) იდენტიფიცირდება კანონიკური რეპოზიტორიის გზით, რაც გამორიცხავს კონფლიქტებს ერთდროული HTTP მოთხოვნებისას.
- **`dnx` .NET MCP Tool შეფუთვა:**
  - შეფუთულია როგორც `McpServer` .NET ინსტრუმენტი (`PackAsTool=true`, `PackageType=McpServer`, `ToolCommandName=product-engineer-mcp`), `.mcp/server.json` მანიფესტით, ჩაშენებული `prompts/` და `rules/ast-grep/` ფაილებით.

---

### ნულოვანი კვალი რეპოზიტორიში და სამუშაო სივრცის აღმოჩენა

#### 1. გარე ქეშის საცავი
ნაგულისხმევად მდგომარეობა და არტეფაქტები ინახება გარე დირექტორიაში:
- **macOS / Linux:** `~/.cache/product-engineer-mcp/workspaces/<16-სიმბოლოიანი-sha256-ჰეში>/`
- **Windows:** `%LOCALAPPDATA%\product-engineer-mcp\workspaces\<16-სიმბოლოიანი-sha256-ჰეში>\`
- **საკუთარი დირექტორია:** გადაფარეთ `PRODUCT_AUDIT_CACHE_DIR` ცვლადით.
- **რეპოზიტორიში ჩაწერა (სურვილისამებრ):** თუ გსურთ არტეფაქტების სამიზნე რეპოზიტორიში ჩაწერა, ინსტრუმენტის გამოძახებისას მიუთითეთ `outputDir` პარამეტრი (მოწმდება path traversal-ზე).

თითოეულ სამუშაო სივრცის ქეშში ინახება:
- `.state.json` — Git-SHA ანაბეჭდი (fingerprint), აქტიური დონე, დროები და ქეშირებული შეჯამება
- `workspace.json` — კანონიკური `repoPath`, `workspaceHash` და `lastAccessedUtc`
- გენერირებული არტეფაქტები: `architecture_map.md`, `upgrade_prd.md`, `research_brief.md`, `upgrade_roadmap.md`, `local_review.md`

#### 2. რეპოზიტორიის გზის პრიორიტეტები
სამიზნე რეპოზიტორიის განსაზღვრა ხდება მკაცრი პრიორიტეტით:
1. ინსტრუმენტზე გადაცემული `repoPath` პარამეტრი
2. MCP კლიენტის **`roots/list`** შესაძლებლობა (`file://` URI)
3. `TARGET_REPO_ROOT` გარემოს ცვლადი
4. `CLAUDE_PROJECT_DIR` გარემოს ცვლადი
5. `VSCODE_CWD` გარემოს ცვლადი
6. მიმდინარე სამუშაო დირექტორია (`CWD`) — *`http` დემონის რეჟიმში დაცვა ბლოკავს `/` ან `$HOME` დირექტორიის აუდიტს, თუ ის არ არის Git რეპოზიტორი*

#### 3. გლობალური `.env` პრიორიტეტი
საზიარო API გასაღებები იტვირთება სამიზნე რეპოზიტორიის შეუცვლელად და წაკითხვის გარეშე:
1. პროცესის არსებული გარემოს ცვლადები (უმაღლესი პრიორიტეტი, არ გადაიწერება)
2. მომხმარებლის გლობალური კონფიგურაცია: `~/.config/product-engineer-mcp/.env`
3. სერვერის ბინარული ფაილის დირექტორია: `<AppContext.BaseDirectory>/.env`

---

### კავშირის რეჟიმები (გლობალური კონფიგურაციები)

#### რეჟიმი A: `dnx` Stdio (ფონური დემონის გარეშე)

ლოკალური პაკეტის შესამოწმებლად NuGet.org-ზე ან GitHub Packages-ზე ატვირთვამდე:
```bash
dotnet pack src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj -c Release -o ./artifacts
dnx ProductEngineer.Mcp --yes --source ./artifacts
```

GitHub Packages-ის NuGet წყაროს დამატება:
```bash
dotnet nuget add source https://nuget.pkg.github.com/<OWNER>/index.json --name github --username <USER> --password <TOKEN>
dnx ProductEngineer.Mcp --yes --source github
```

<details open>
<summary><strong>გლობალური კონფიგურაციები — რეჟიმი A (<code>dnx</code> Stdio)</strong></summary>

**Claude Code (`~/.claude.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

**GitHub Copilot / VS Code (User `mcp.json`):**
```json
{
  "servers": {
    "product-engineer": {
      "type": "stdio",
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

**Cursor (`~/.cursor/mcp.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

**Antigravity (`~/.gemini/antigravity/mcp_config.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "command": "dnx",
      "args": ["ProductEngineer.Mcp", "--yes"]
    }
  }
}
```

*(ლოკალური ტესტირებისთვის `args`-ში დაამატეთ `"--source", "/აბსოლუტური/გზა/artifacts"`, ან `"command"`-ში მიუთითეთ `/აბსოლუტური/გზა/publish/ProductEngineer.Mcp`.)*

</details>

---

#### რეჟიმი B: საერთო თბილი HTTP დემონი (`http://127.0.0.1:5150/mcp`)

გაუშვით ერთი ფონური სერვერი ყველა IDE-სა და რეპოზიტორიისთვის.

**CLI ფლაგები და გარემოს ცვლადები:**
- `--transport stdio|http` (`MCP_TRANSPORT`, ნაგულისხმევი `stdio`)
- `--host <ip>` (`MCP_HTTP_HOST`, ნაგულისხმევი `127.0.0.1`)
- `--port <port>` (`MCP_HTTP_PORT`, ნაგულისხმევი `5150`)
- `--path <route>` (`MCP_HTTP_PATH`, ნაგულისხმევი `/mcp`)

**გაშვების გზები:**
- **პირდაპირ CLI-დან:**
  ```bash
  ./publish/ProductEngineer.Mcp --transport http --host 127.0.0.1 --port 5150 --path /mcp
  ```
- **macOS `launchd` (სისტემაში შესვლისას ავტომატური გაშვება):**
  ```bash
  # შეცვალეთ /ABSOLUTE/PATH/TO/publish/ProductEngineer.Mcp ფაილში deploy/launchd/com.product-engineer.mcp.plist
  cp deploy/launchd/com.product-engineer.mcp.plist ~/Library/LaunchAgents/
  launchctl load -w ~/Library/LaunchAgents/com.product-engineer.mcp.plist
  ```
- **Linux `systemd` მომხმარებლის სერვისი:**
  ```bash
  # შეცვალეთ ExecStart გზა ფაილში deploy/systemd/product-engineer-mcp.service
  mkdir -p ~/.config/systemd/user
  cp deploy/systemd/product-engineer-mcp.service ~/.config/systemd/user/
  systemctl --user daemon-reload && systemctl --user enable --now product-engineer-mcp.service
  ```
- **Docker Compose (მუდმივი ქეშის volume + `/healthz` შემოწმება):**
  ```bash
  docker compose -f deploy/docker-compose.yml up -d --build
  # სურვილისამებრ Redis + Bifrost + Headroom ოპტიმიზაციის სტეკთან ერთად:
  docker compose -f deploy/docker-compose.yml --profile optimize up -d --build
  ```

**HTTP უსაფრთხოება და ჯანმრთელობის შემოწმება:**
- **DNS Rebinding-ისგან დაცვა:** უარყოფს (`403 Forbidden`) უცხო `Origin` ჰედერს; დაშვებულია `Origin`-ის გარეშე მოთხოვნები, `localhost`, `127.0.0.1`, `[::1]`, `vscode-webview://` და `cursor://`.
- **არასავალდებულო Bearer ავტორიზაცია:** `MCP_AUTH_TOKEN`-ის დაყენებისას `/mcp` ენდპოინტზე მოითხოვება `Authorization: Bearer <token>` (მუდმივ-დროიანი SHA-256 შედარებით, შეუსაბამობისას ბრუნდება `401 Unauthorized`).
- **ლოკალური შემოწმება:** `GET /healthz` აბრუნებს `200 OK` JSON პასუხს `{ "status": "ok", "transport": "http", "uptimeSeconds": ... }`.

<details open>
<summary><strong>გლობალური კონფიგურაციები — რეჟიმი B (Streamable HTTP URL)</strong></summary>

**Claude Code (`~/.claude.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "type": "http",
      "url": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

**GitHub Copilot / VS Code (User `mcp.json`):**
```json
{
  "servers": {
    "product-engineer": {
      "type": "http",
      "url": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

**Cursor (`~/.cursor/mcp.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "url": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

**Antigravity (`~/.gemini/antigravity/mcp_config.json`):**
```json
{
  "mcpServers": {
    "product-engineer": {
      "serverUrl": "http://127.0.0.1:5150/mcp"
    }
  }
}
```

*(თუ `MCP_AUTH_TOKEN` ჩართულია, დაამატეთ `"headers": { "Authorization": "Bearer <your-token>" }`.)*

</details>

---

### 6-შრიანი ხარჯების შემცირებისა და წარმადობის არქიტექტურა

1. **შრე 1 — Git-SHA ქეში და დელტა ძრავი (`Caching/`):**
   ითვლის დეტერმინისტულ SHA-256 ანაბეჭდს (`git rev-parse HEAD` + `git status --porcelain` + `git diff` + `focusSubpath` + `auditDepth` + ანალიზატორის კონფიგურაციის ჰეში) და ინახავს `.state.json`-ში. უცვლელი რეპოზიტორიები აბრუნებენ `[CACHE HIT]`-ს <5 მწ-ში \$0 დამატებითი ტოკენით; მცირე ცვლილებები (`< INCREMENTAL_DELTA_THRESHOLD`, ნაგულისხმევი `25` ფაილი) ასკანერებს მხოლოდ შეცვლილ ფაილებს.
2. **შრე 2 — გამჭვირვალე CLI ტოკენების კომპრესია (`Clients/RtkCommandWrapper.cs`):**
   ამუშავებს `git status`, `git diff`, `git log`, `dotnet test`, `dotnet build` ბრძანებებს `rtk`-ის გავლით (`ENABLE_RTK_COMPRESSION=true`), ხოლო მანქანურად პარსირებად ბრძანებებს (`rev-parse`, `--porcelain`, `--name-only`, `--json`) ტოვებს სუფთად და შეცდომისას ავტომატურად ბრუნდება სტანდარტულ CLI-ზე.
3. **შრე 3 — იერარქიული კოდის ინტელექტი + ფონური წინასწარი გათბობა (`DownstreamMcpManager.cs`, `DownstreamPrewarmService.cs`):**
   - **დონე 1 (`auto`):** `codebase-memory-mcp` გრაფის/არქიტექტურის შეჯამება (Repomix-ის სრული დუმპის გარეშე).
   - **დონე 2 (`deep`, `focusSubpath` ან დონე 1-ის fallback):** Serena LSP სიმბოლოები + `.serena/memories/`.
   - **დონე 3 (`full` ან `focusSubpath`):** Repomix კომპრესირებული პაკეტი (`compress=true`).
4. **შრე 4 — ნულოვანი ხარჯის დეტერმინისტული წინასწარი აუდიტორები (`DeterministicAuditService.cs`):**
   პარალელურად უშვებს `ast-grep`-ს (ჩაშენებული C# წესებით `rules/ast-grep/`-დან) და `semgrep`-ს LLM ანალიზამდე და ალაგებს ტოპ 50 მიგნებას სიმძიმის მიხედვით Markdown ცხრილში.
5. **შრე 5 — სწრაფი დოკუმენტაცია (`Context7`) და შექცევადი კომპრესია (`PayloadCompressor.cs`):**
   `research_and_plan_backlog` ავტომატურად კითხულობს დამოკიდებულებებს `*.csproj`, `package.json` და `pyproject.toml`-დან, მიმართავს `@upstash/context7-mcp`-ს ზუსტი დოკუმენტაციისთვის და მხოლოდ ფართო არქიტექტურული ხარვეზებისას რთავს Task Master `research`-ს. გრძელი პასუხები კომპრესირდება Headroom-ით ან ჩაშენებული C# კომპაქტორით (`MAX_INLINE_CHARS=18000`) და უკავშირდება `audit://artifacts/{name}` რესურსს.
6. **შრე 6 — Bifrost AI Gateway მარშრუტიზაცია და ტელემეტრია (`GatewayRoutingConfigurator.cs`, `ExecutionMetrics.cs`):**
   `BIFROST_GATEWAY_URL`-ის მითითებისას შვილობილ პროცესებს გადაეცემა `OPENAI_BASE_URL`, `ANTHROPIC_BASE_URL` და `BIFROST_CACHE_NAMESPACE=<repo>:<shortSha>`. თითოეული გამოძახების `[metrics]` ტელემეტრია იწერება `stderr`-ზე.

---

### ხელმისაწვდომი MCP ინტერფეისი

#### ინსტრუმენტები (5 ფასადური Tool)

| ინსტრუმენტი | დანიშნულება | პარამეტრები |
| :--- | :--- | :--- |
| `check_health` | ამოწმებს ტრანსპორტს, სამიზნე რეპოზიტორიას, გარე ქეშის გზას, CLI ინსტრუმენტებს, 6-ვე შრეს და სურვილისამებრ ამოწმებს შვილობილ MCP-ებს. | `repoPath`, `probeDownstreamMcps` (`false`) |
| `audit_architecture` | ამოწმებს Git-SHA ქეშს, უშვებს `ast-grep`/`semgrep`-ს და იერარქიულ კოდის ანალიზს; ინახავს `architecture_map.md`-ს. | `repoPath`, `focusSubpath`, `outputDir`, `auditDepth` (`"auto"` \| `"deep"` \| `"full"`), `forceRefresh` (`false`) |
| `ideate_product_upgrades` | ტვირთავს `architecture_map.md`-ს (ან მსუბუქ fallback-ს) + BMAD ანალიტიკოსის/PO/არქიტექტორის რუბრიკებს `upgrade_prd.md`-ს შესაქმნელად. | `repoPath`, `goal`, `architectureMapPath`, `outputDir` |
| `research_and_plan_backlog` | ჯერ ითხოვს Context7-ის ვერსიულ დოკუმენტაციას, შემდეგ Task Master-ით აგებს დამოკიდებულებებით დალაგებულ გეგმას; ქმნის `research_brief.md` და `upgrade_roadmap.md`-ს. | `prdOrFocus` *(სავალდებულო)*, `repoPath`, `runWebResearch` (`true`), `outputDir`, `targetLibraries` |
| `review_local_changes` | ასკანერებს შეცვლილ ფაილებს `ast-grep` + `semgrep`-ით, შემდეგ უშვებს `pr-agent`-ს ან RTK `git diff` შეფასებას; ინახავს `local_review.md`-ს. | `repoPath`, `baseBranch`, `outputDir` |

#### პრომპტები (4 BMAD პერსონა)
თითოეული პრომპტი ჯერ ეძებს `<targetRepoRoot>/.bmad/` გადაფარვას, შემდეგ იყენებს ჩაშენებულ `prompts/*.md` ფაილებს:
- `bmad_analyst_audit` (`repoPath`, `focusSubpath`)
- `bmad_product_owner_prd` (`repoPath`, `goal`)
- `bmad_architect_review` (`repoPath`, `prdPath`)
- `run_full_product_audit` (`repoPath`, `goal`, `focusSubpath`, `baseBranch`, `outputDir`)

#### რესურსები (მხოლოდ წაკითხვისთვის)
- `audit://artifacts/{name}` — კითხულობს `architecture_map.md`, `research_brief.md`, `upgrade_prd.md`, `upgrade_roadmap.md` ან `local_review.md` ფაილს მიმდინარე სესიის/სამუშაო სივრცის ქეშიდან.
- `audit://workspaces/{workspaceHash}/artifacts/{name}` — კითხულობს არტეფაქტს კონკრეტული 16-სიმბოლოიანი `workspaceHash`-ით (მრავალ-რეპოზიტორიანი HTTP კლიენტებისთვის).

---

### წინაპირობები, აწყობა, ტესტირება და პაკეტირება

- **.NET SDK 10.0+** (`dotnet --version`)
- **`git`**, **Node.js / `npx`**, **Python `uv` / `uvx`** `PATH`-ზე
- **არასავალდებულო ოპტიმიზაციის ინსტრუმენტები:** `rtk`, `codebase-memory-mcp`, `ast-grep`, `semgrep`, `pr-agent`

```bash
# Release აწყობა (0 warning / 0 error)
dotnet build ProductEngineer.Mcp.sln -c Release

# Unit და ინტეგრაციული ტესტების გაშვება
dotnet test ProductEngineer.Mcp.sln -c Release

# dnx McpServer პაკეტის შექმნა (.nupkg)
dotnet pack src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj -c Release -o ./artifacts

# დამოუკიდებელი ბინარული ფაილის გამოქვეყნება ./publish-ში
dotnet publish src/ProductEngineer.Mcp/ProductEngineer.Mcp.csproj -c Release -o ./publish
```

### ძირითადი გარემოს ცვლადები
სრული სია იხილეთ ფაილში [`.env.example`](.env.example):

| ცვლადი | ნაგულისხმევი | აღწერა |
| :--- | :--- | :--- |
| `MCP_TRANSPORT` | `stdio` | ტრანსპორტის რეჟიმი (`stdio` ან `http`). |
| `MCP_HTTP_HOST` | `127.0.0.1` | მოსმენის IP მისამართი `http` რეჟიმში. |
| `MCP_HTTP_PORT` | `5150` | პორტი `http` რეჟიმში. |
| `MCP_HTTP_PATH` | `/mcp` | Streamable HTTP მარშრუტი. |
| `MCP_AUTH_TOKEN` | *(არ არის)* | სურვილისამებრ Bearer ტოკენი `/mcp`-ის დასაცავად (`/healthz` რჩება ხელმისაწვდომი ლოკალურად). |
| `PRODUCT_AUDIT_CACHE_DIR` | `~/.cache/product-engineer-mcp` | გარე ქეშის მთავარი დირექტორია. |
| `TARGET_REPO_ROOT` | *(არ არის)* | სათადარიგო რეპოზიტორიის გზა, თუ `repoPath` და `roots/list` არ არის გადმოცემული. |
| `ENABLE_RTK_COMPRESSION` | `true` | რთავს `rtk` კომპრესიას. |
| `ENABLE_DOWNSTREAM_MCPS` | `true` | რთავს შვილობილი MCP სერვერების ორკესტრაციას. |
| `MAX_INLINE_CHARS` | `18000` | პასუხის მაქსიმალური სიგრძე რესურსზე გადამისამართებამდე. |
| `BIFROST_GATEWAY_URL` | *(არ არის)* | Bifrost AI Gateway-ის მისამართი. |

### ხშირი პრობლემები და დიაგნოსტიკა
- **`Refusing to audit working directory ... in HTTP daemon mode`:** გადაეცით `repoPath` პარამეტრი, ჩართეთ MCP `roots/list` კლიენტში ან დააყენეთ `TARGET_REPO_ROOT`.
- **`403 Forbidden` `/mcp`-ზე:** მოთხოვნის `Origin` არ ეკუთვნის `localhost`, `127.0.0.1`, `[::1]`, `vscode-webview://` ან `cursor://`-ს.
- **`401 Unauthorized` `/mcp`-ზე:** ჩართულია `MCP_AUTH_TOKEN` — გადაეცით `Authorization: Bearer <token>` ჰედერი.
- **არასავალდებულო `github/squad` ინტეგრაცია:** დააკოპირეთ [`integrations/squad/SKILL.md`](integrations/squad/SKILL.md) `.squad/skills/product-engineer/SKILL.md`-ში, დაამატეთ რეჟიმი A ან B `.mcp.json`-ში და სურვილისამებრ გამოიყენეთ [`integrations/squad/squad-roster-snippet.md`](integrations/squad/squad-roster-snippet.md).
