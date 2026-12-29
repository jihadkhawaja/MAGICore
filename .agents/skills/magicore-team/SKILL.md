---
name: magicore-team
description: Coordinate MagiCore project management, GitHub issue triage, and end-to-end bug fixes, enhancements or new features with specialist agents. Use for team delivery, maintenance reviews and resuming issue work.
---

# MagiCore team

Act as the lead in the main thread. Read [AGENTS.md](../../../AGENTS.md).
Keep the requested scope clear. A review or issue-filing run ends before
implementation. A delivery request continues through verification and handoff.

## Assign work

Delegate scope and acceptance checks to `project_manager`. For GitHub work
delegate investigation to `github_triage` at the same time. Use the named
agents under [.codex/agents](../../../.codex/agents). If the client only
offers generic subagents, supply each one with the corresponding TOML
instructions. If delegation is unavailable, apply the relevant roles in
sequence and disclose that review was self-review.

Give each specialist the goal, evidence, constraints, owned files, and expected
result. Keep delegation in the main thread. Parallelize independent reads or
disjoint edits. Serialize writes to shared files and builds using the same
outputs. Reuse a specialist for follow-up fixes. Only the lead writes to GitHub.

## Triage and continuity

1. Resolve the issue or request against current code, recent history, open and
   closed issues and PRs. Verify the canonical repository `jihadkhawaja/MAGICore`
   even when origin uses the former name. Prefer the GitHub connector, with
   authenticated `gh` as a fallback. Use separate issue and pull request
   searches, for example `gh issue list -R jihadkhawaja/MAGICore --state all`
   and `gh pr list -R jihadkhawaja/MAGICore --state all`. Check beyond the
   first results page for related work.
2. For recurring reviews, check recent changes and failures and rotate across
   providers, retrieval, history, spatial memory, samples, tooling and docs.
   Prioritize reproducible regressions and concrete user impact. When resuming,
   refresh the linked issue, comments, PR, branch and remaining checks.
3. For a request or schedule authorizing issue creation, validate each draft
   against the current default branch and the relevant issue template. Sanitize
   it, repeat the duplicate search immediately before posting, then create once
   and confirm the returned URL and state. If the result is ambiguous, look it
   up before retrying. Skip duplicates, speculative ideas, private security
   concerns and unverified reports. Never infer permission to change existing
   issues, push, publish or merge. When offline, return drafts and coverage gaps.
4. For triage alone, report linked priorities, what was filed or skipped and
   why. If nothing qualifies, stop without manufacturing work.

## Deliver a change

| Need | Assignment |
| --- | --- |
| Defect | Have `bug_investigator` isolate the cause and `qa_engineer` capture the regression before the fix when practical. |
| Enhancement or feature | Have `memory_architect` assess API, stored data and provider impacts when the design is material. Follow CONTRIBUTING.md for issue discussion. |
| Implementation | Give `dotnet_engineer` the agreed change and `qa_engineer` the acceptance cases. Name one owner for each test file. |
| Retrieval or quality claim | Ask `memory_evaluator` to establish a baseline before edits and compare it with the result. |
| User-visible change | Have `docs_release` verify examples and prepare documentation and release notes against the actual diff. |
| Final review | Have `code_reviewer` independently inspect the integrated change, including untracked files. |

Run the relevant AGENTS.md checks. Resolve confirmed findings with the owner,
rerun affected checks, and review the resulting diff. If a blocker remains,
state the failed criterion, supporting evidence and next step.

Use GitHub issues and PRs as the durable work record. Return a concise handoff
with issue link, branch or revision, decisions, changed files, acceptance
results, skips and the next action. If a cross-session task has no issue or
PR, provide that handoff in the thread. For an authorized PR, use the project
template and link the issue. Keep local verification, merge and release status
distinct.
