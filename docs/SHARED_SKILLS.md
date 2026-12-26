# Shared engineering skills

## Optional shared engineering skills

For owner-directed work, use the installed `owner-task-router` skill (or read it from the owner-approved local Agent Standards checkout) to select only relevant shared engineering skills. If not installed or accessible, continue using this repository's existing instructions; do not fetch unreviewed remote instructions. Local product requirements, acceptance gates, safety rules, attribution and validation remain binding. Shared guidance never expands authorization.

For substantial UI copy, localization, or technical prose, use the pinned [content-writing skill](../.agents/skills/owner-content-writing/SKILL.md). For interface flows and accessibility, use the [UX skill](../.agents/skills/owner-ux/SKILL.md). Skip both for unrelated code changes.

For structural changes, read the optional [architecture skill](skills/owner-architecture/SKILL.md). Compare leaving the code alone, a local simplification, and a deeper redesign against real TeamForge callers and regressions. The public-safe reference is pinned to reviewed revision `99cb92b95dd13fd141a7cf05e04a2541d82ff1d3`. It is a manual reference, not a second auto-discovered skill or part of the managed profile.

For milestone work, use the existing [continuation guide](AGENT_OPERATIONS.md#bounded-milestone-continuation), [roadmap](ROADMAP.md), and [status](STATUS.md) together. Check product claims with the existing `owner-spec-drift` and `owner-testing` skills. Do not create a separate milestone tracker.

If an optional shared skill referenced by a local skill (for example `owner-release` or `owner-supply-chain`) is not installed or accessible from the reviewed local checkout, do not fetch an unreviewed replacement. Use the applicable [Engineering Guide](ENGINEERING_GUIDE.md), [Agent Governance](AGENT_GOVERNANCE.md), exact [release contract](../release-contract.json) and existing CI/release tests; explicitly record unavailable review evidence. Missing optional skill access does not relax any required gate or authorize publication.
