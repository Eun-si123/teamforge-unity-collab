# TeamForge instructions for Claude-based coding agents

@AGENTS.md

`AGENTS.md` is the repository-wide agent entry point and canonical TeamForge policy. The import above makes that policy part of Claude Code's project context instead of relying on a follow-up file read.

Do not create a separate TeamForge policy here.

Specialist policy remains in `docs/AGENT_GOVERNANCE.md`, `docs/ENGINEERING_GUIDE.md`, `docs/DOCUMENTATION_GUIDE.md`, and `docs/CONTRIBUTOR_TASK_GUIDE.md` as routed by `AGENTS.md`.

If this adapter conflicts with repository policy, fix the adapter drift; do not use the conflict as permission to bypass the repository rule.

If your client does not discover `.agents/skills/`, read only the relevant local `SKILL.md` there explicitly; skip unavailable optional skills.
