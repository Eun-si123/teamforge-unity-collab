# Shared engineering skills

## Optional shared engineering skills

For substantial owner-directed work, read the pinned [implementation](../.agents/skills/owner-implement/SKILL.md) or [review](../.agents/skills/owner-review/SKILL.md) skill as appropriate. Use an installed `owner-task-router` only when available and useful to select other relevant skills; it is not part of this project's local deployment. If shared skills are inaccessible, continue with the local contract, without fetching unreviewed remote instructions. Product requirements, acceptance gates, safety rules, attribution and validation remain binding. Shared guidance never expands authorization.

For substantial UI copy, localization, or technical prose, use the pinned [content-writing skill](../.agents/skills/owner-content-writing/SKILL.md). For interface flows and accessibility, use the [UX skill](../.agents/skills/owner-ux/SKILL.md). Skip both for unrelated code changes.

For structural changes, read the pinned [architecture skill](../.agents/skills/owner-architecture/SKILL.md). Compare leaving the code alone, a local simplification, and a deeper redesign against real TeamForge callers and regressions.

For milestone work, use the existing [continuation guide](AGENT_OPERATIONS.md#bounded-milestone-continuation), [roadmap](ROADMAP.md), and [status](STATUS.md) together. Check product claims with the existing `owner-spec-drift` and `owner-testing` skills. Do not create a separate milestone tracker.

If an optional shared skill referenced by a local skill (for example `owner-release` or `owner-supply-chain`) is not installed or accessible from the reviewed local checkout, do not fetch an unreviewed replacement. Use the applicable [Engineering Guide](ENGINEERING_GUIDE.md), [Agent Governance](AGENT_GOVERNANCE.md), exact [release contract](../release-contract.json) and existing CI/release tests; explicitly record unavailable review evidence. Missing optional skill access does not relax any required gate or authorize publication.
