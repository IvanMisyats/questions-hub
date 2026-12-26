# AGENTS.md — Questions Hub

Instructions for Codex and other agents that read `AGENTS.md`. Claude Code reads `CLAUDE.md`.

- **Project conventions:** read `CLAUDE.md` first — it is the canonical guide (stack, layout, domain model, code conventions, git rules, key docs table). It applies to you too, except where this file is stricter.
- **Feature in progress:** none. A new feature gets a plan doc in `docs/` (its decisions and phase checklist), referenced here while it is being built.
- **Build & test:** `dotnet build` and `dotnet test` from the repo root (Windows, .NET 10). What a service does in the database is tested on PostgreSQL in `QuestionsHub.IntegrationTests` (needs Docker); which test goes where: `docs/PROJECT_CONTEXT.md` → "Tests".
- **Do not** commit, push, create branches or run migrations against any database unless the prompt explicitly asks (stricter than `CLAUDE.md`, which lets Claude Code commit). Never touch `.env`, `keys/`, `postgres_data/`, `uploads/`.
- Files are UTF-8 **without BOM**. UI strings are Ukrainian (uk-UA). No `Async` suffix on method names.
- **When reviewing:** report findings as a list ranked by severity, each with `file:line`, what is wrong, a concrete failure scenario, and a suggested fix. Distinguish real bugs from style nits. Say explicitly when you found nothing significant.
