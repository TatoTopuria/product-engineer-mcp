# Squad Roster & Routing Snippets (`github/squad`)

Copy the snippets below into your target repository's `.squad/team.md` and `.squad/routing.md` to add a **Product Engineer** specialist powered by `ProductEngineer.Mcp`.

---

## 1. Snippet for `.squad/team.md`

```markdown
### Product Engineer
- **Role:** Staff Product Engineer & Architecture Auditor
- **MCP Server:** `product-engineer` (see `.mcp.json` and `.squad/skills/product-engineer/SKILL.md`)
- **Responsibilities:**
  - Generate compressed codebase & symbol maps (`audit_architecture`) before major initiatives.
  - Synthesize high-ROI upgrade PRDs using BMAD Analyst, Product Owner, and Architect rubrics (`ideate_product_upgrades`).
  - Run external research and dependency-ordered backlog planning (`research_and_plan_backlog`).
  - Perform pre-PR architectural & quality reviews of local changes (`review_local_changes`).
- **Artifact Policy:** Writes full audit outputs to `.product-audit/` by default; forwards only distilled architectural/product decisions to `.squad/decisions/inbox/` when requested.
```

---

## 2. Snippet for `.squad/routing.md`

```markdown
| Trigger / Intent | Route To | Recommended Tool Sequence |
| :--- | :--- | :--- |
| "Audit architecture", "map codebase", "tech debt review" | Product Engineer | `audit_architecture` -> read `audit://artifacts/architecture_map.md` |
| "Ideate upgrades", "write upgrade PRD", "product review" | Product Engineer | `audit_architecture` -> `ideate_product_upgrades` |
| "Research best practices", "plan upgrade roadmap" | Product Engineer | `research_and_plan_backlog` |
| "Review local diff", "pre-PR check" | Product Engineer | `review_local_changes` |
| "Check MCP health", "verify Serena/Repomix/Task Master" | Product Engineer | `check_health(probeDownstreamMcps: true)` |
```
