# Running the MagiCore team

Open this checkout in Codex and start a new thread. Choose a goal and adapt
one of these prompts. The [team skill](../.agents/skills/magicore-team/SKILL.md)
selects specialists for each job. [AGENTS.md](../AGENTS.md) lists the project
rules and checks.

| Goal | Example prompt |
| --- | --- |
| Plan | `$magicore-team Use subagents to rank the open issues by user impact. Recommend the next fix and explain the dependencies. No changes.` |
| Triage | `$magicore-team Check GitHub and recent changes with subagents. Open at most two verified, nonduplicate issues. Leave the code alone.` |
| Fix | `$magicore-team Use subagents to fix issue #6 locally. Verify the documented commands and prepare a PR description.` |
| Enhance | `$magicore-team Use subagents to measure retrieval latency, improve it without losing recall, and compare against the baseline.` |
| Design | `$magicore-team Have subagents design an opt-in memory feature for the use case below and draft an issue before coding.` |
| Resume | `$magicore-team Resume the linked issue with subagents. Recheck the latest PR and finish the outstanding acceptance checks.` |
| Release | `$magicore-team Have subagents review changes since the last reachable release, verify compatibility, and draft release notes. Do not publish.` |

## Who owns what

The main thread integrates the work and handles authorized GitHub actions.
The [agent definitions](agents/) split responsibility across nine roles.

- **Planning and triage** — `project_manager` prioritizes work and defines
  completion. `github_triage` checks upstream evidence and duplicates.
- **Investigation and design** — `bug_investigator` reduces failures to a
  reproducible case. `memory_architect` assesses contracts and compatibility.
- **Delivery** — `dotnet_engineer` implements the change. `qa_engineer` owns
  regression coverage. `memory_evaluator` measures memory quality and cost.
- **Review and handoff** — `code_reviewer` checks the integrated diff.
  `docs_release` prepares examples, changelog entries and release drafts.

## Continue across sessions

Use the [issue tracker](https://github.com/jihadkhawaja/MAGICore/issues) and
[pull requests](https://github.com/jihadkhawaja/MAGICore/pulls) for current
status. Give a new thread the issue or PR link and any local branch or
uncommitted work. Ask for a handoff before switching machines. Include the
revision, remaining acceptance checks, decisions and next action.

Issue creation needs a connected GitHub account with repository access.
Without it, the team can still work locally and draft issues. Keep security
reports private under [SECURITY.md](../SECURITY.md).

Scheduled reviews are managed separately in Codex on the device that created
them. Cloning this repository does not schedule jobs or grant permission to
post. A triage run can open issues when authorized. Request implementation
separately to start work on an issue.
