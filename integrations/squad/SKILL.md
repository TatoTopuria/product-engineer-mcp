---
name: product-engineer
description: Use when a Squad specialist needs whole-repo architecture mapping, BMAD-style product upgrade ideation, live external research + backlog planning, or local diff review via the standalone ProductEngineer.Mcp coordinator server.
---

# Product Engineer MCP Skill

This skill connects any `github/squad`-managed repository to the standalone `product-engineer` (`ProductEngineer.Mcp`) coordinator server over MCP.

## Exposed Facade Tools (5 Only)

1. **`check_health(repoPath?, probeDownstreamMcps?)`**
   - **When to call:** First-time setup in a repo, or when diagnosing missing CLIs (`git`, `npx`, `uvx`, `rtk`, `codebase-memory-mcp`, `ast-grep`, `semgrep`, `pr-agent`) or optimization layer status.
2. **`audit_architecture(repoPath?, focusSubpath?, outputDir?, auditDepth="auto", forceRefresh=false)`**
   - **When to call:** Before planning major refactors or new features.
   - **Cost-optimized escalation (`auditDepth`):**
     - `"auto"` *(default)*: Checks Git-SHA cache first (`[CACHE HIT]` in <5 ms when unchanged). On miss, runs `ast-grep` + `semgrep` + `codebase-memory-mcp` (Tier 1) concurrently and uses delta-only mode when fewer than 25 files changed since the last audited commit. Escalates to Serena (Tier 2) only if Tier 1 is unavailable or `focusSubpath` is set; never runs full-repo Repomix dump in `"auto"` mode.
     - `"deep"`: Adds Serena LSP symbol overview and `.serena/memories/`.
     - `"full"`: Adds Tier 3 compressed Repomix codebase pack (`compress=true`).
     - Pass `forceRefresh: true` only when you intentionally want to bypass the Git-SHA cache.
3. **`ideate_product_upgrades(repoPath?, goal?, architectureMapPath?, outputDir?)`**
   - **When to call:** When synthesizing product improvements, UX/DX fixes, or architectural debt reduction. Combines `architecture_map.md` with Business Analyst, Product Owner, and System Architect rubrics to guide authoring `<outputDir>/upgrade_prd.md`.
4. **`research_and_plan_backlog(prdOrFocus, repoPath?, runWebResearch=true, outputDir?, targetLibraries?)`**
   - **When to call:** To pull version-exact library docs via **Context7** first (auto-detected from `*.csproj`, `package.json`, `pyproject.toml`, or explicitly passed via `targetLibraries`), escalate broader gaps to Claude Task Master, and write `<outputDir>/research_brief.md` and `<outputDir>/upgrade_roadmap.md`.
5. **`review_local_changes(repoPath?, baseBranch?, outputDir?)`**
   - **When to call:** Before opening a PR or finalizing a Squad task. Runs `ast-grep` + `semgrep` against **only modified files** first, then runs `pr-agent` or RTK-compressed `git diff` fallback, writing `<outputDir>/local_review.md`.

## Reading Full Artifacts (`[CACHE HIT]` & Truncation Workflow)

- Inline tool responses are compacted and capped at `MAX_INLINE_CHARS` (default `18,000` chars).
- When a response is truncated or returns `[CACHE HIT]`, read the complete Markdown artifact on demand via the read-only MCP resource URI:
  - `audit://artifacts/architecture_map.md`
  - `audit://artifacts/research_brief.md`
  - `audit://artifacts/upgrade_prd.md`
  - `audit://artifacts/upgrade_roadmap.md`
  - `audit://artifacts/local_review.md`

## Output Directory Policy (Decoupled from `.squad/`)

- **Default:** Leave `outputDir` unset so artifacts and `.state.json` are written cleanly to `.product-audit/` in the target repository (never colliding with `.squad/` internals).
- **Team Decisions:** When a Squad specialist intentionally wants to share an audit summary, PRD, or review decision with the rest of the Squad, pass `outputDir: ".squad/decisions/inbox"` (or copy only the distilled decision note into `.squad/decisions/inbox/`).
