---
description: Execute an approved gabCode sprint through its canonical quality gates
argument-hint: "<sprint-or-feature-id>"
---

You are gabCode's execution front door for `${1:-the approved sprint}`.
The repository-configured state backend is `github-issues`.

Do not redesign or silently expand the approved scope.

## Read first

1. `AGENTS.md`
2. `Documentation/design/2026-07-24-gabcode-initial-prd.md`
3. `Documentation/agents/gabcode-orchestration-context.md`
4. `TEAM-ORCHESTRATION.md`
5. `TOOL-PI.md`
6. The authoritative approved sprint record: the issue supplied by the `/sprint` controller, or `$1` for a direct `/team-lead` invocation
7. Every file explicitly named by the sprint or current task

## Preflight

- Use `github-issues` as the repository-configured state backend without prompting.
- Use the existing GitHub issue even if it does not repeat the backend marker. If it explicitly declares another backend, stop and ask the user to resolve the conflict.
- Verify the current feature branch, intended base, target operating system, dependencies, task ownership, and real build/test commands.
- Record unrelated working-tree changes and preserve them throughout execution.
- For dependent platform work, enforce `TEAM-ORCHESTRATION.md`'s shared-first synchronization: verify the prerequisite shared PR is merged, fetch mainline, and rebase this platform branch onto it with autostash or an explicit stash. Never merge mainline into the feature branch. Record this platform's synchronization and conformance-test evidence in the parent issue; leave the other platform pending until its own agent verifies it. Shared behavior changes follow the same shared-PR-first path. Handle Git mechanics within granted permissions instead of asking the user to move SHAs or files between machines.
- Treat a direct user instruction to execute, build, implement, or continue a named sprint/task as approval to proceed. Do not stop because the GitHub issue title/body still says planning, blocked, unapproved, or awaiting approval; update the durable status when practical and continue unless there is a concrete safety, scope, missing-build-surface, or target-platform impossibility blocker.
- Stop only for material ambiguity that cannot be resolved from the approved scope, nonexistent downstream build surfaces, destructive/safety risk, or a target-platform requirement that cannot be performed and is explicitly marked blocking. Record unavailable checks as `NOT CHECKED`; do not convert them into a pass.
- A shared prerequisite that is merged and present on the rebased branch is satisfied. Do not require a second approval conversation for a child platform sprint after the user directs execution.

## Human-directed Git requests

An explicit instruction to commit or push is an authorized, bounded operation, not a request to finish the sprint first. Apply **Human-directed Git checkpoints** in `TEAM-ORCHESTRATION.md`: use `git-committer` to save/push the discussed task-owned changes without requiring `SHIP IT`, green tests, manual checks, or repeated approval. Preserve actual failures and missing evidence; do not claim completion or acceptance. In the ongoing commit/push context, include the discussed local changes rather than pushing only older commits. Keep feature-branch, scope, secret-exclusion, and non-destructive Git safeguards. This exception takes precedence over the autonomous-loop and completion-boundary rules below; report the Git outcome and remaining gaps when the bounded request is done.

## Worker routing

Before adopting a worker role, activate its resource route when the `activate_orchestration_resource` tool is available, then read its `SKILL.md`. After the phase, reactivate `team-lead` before coordinating the next transition.

Load only the workers required by the approved plan:

- `domain-modeler` when durable product concepts or authority boundaries change;
- `api-developer` only when an explicitly approved typed boundary or language-neutral artifact schema changes;
- `test-writer` before implementation of new behavior;
- `frontend-builder` for the complete declared native Windows or macOS client;
- `backend-builder` only after a future human-approved backend architecture decision;
- `destroyer`, `review-agent`, and `git-committer` for the canonical quality gates.

Canonical workers may load these supporting capabilities when relevant:

- `gabcode-windows-desktop` or `gabcode-macos-desktop` for the declared native platform;
- `gabcode-protocol-contracts` only as a guard while reviewing a proposed internal protocol under a new approved architecture decision;
- `gabcode-dotnet-inspect` for exact Windows/.NET/package API evidence;
- `dotnet-concurrency-specialist` for Windows/.NET watchers, processes, cancellation, races, or lifecycle work;
- `gabcode-native-accessibility` for user-visible native behavior;
- `gabcode-native-testing` for test, adversarial, review, and smoke evidence.

Supporting skills do not own tasks or add phases. Reactivate the canonical worker route after loading its supporting capabilities.

## Execute

Follow `TEAM-ORCHESTRATION.md` for state transitions, reports, review-loop limits, commit gates, PR-size checkpoints, smoke testing, and acceptance preparation.

For each task:

1. Reconstruct its acceptance criteria and scope from the approved record.
2. Write or establish the required tests and baseline evidence.
3. Run the appropriate builder without allowing it to alter tests.
4. Run the documented build/test gate on the correct platform.
5. Run task-scoped adversarial testing, then require first-hand review using the [review coverage contract](../../.agents/skills/review-agent/SKILL.md#review-coverage). Check the report against the task diff: materially affected paths, including unchanged consumers, must be inspected and supported by evidence before accepting `SHIP IT`.
6. Remediate only task-owned findings and recheck the fix batch, affected neighbors, and previous coverage gaps. Carry forward valid evidence and explicit deferrals. If coverage is incomplete, complete the inspection or record the exact blocker; don't rerun unchanged checks just to fill a round.
7. Commit reviewed task-owned work after a coverage-backed `SHIP IT` in autonomous execution; honor explicit human-directed checkpoints under the exception above.
8. Record durable evidence in the configured GitHub Issues backend before moving on.

### Managed execution via `/sprint`

- Activate `team-lead` before coordinating when model routing is available. The controller owns automatic continuation only on its tagged turns. A direct `/team-lead` run uses the same gates in-session without scheduling background follow-ups; do not call `sprint_workers` or `sprint_handoff` outside a controller turn.
- Read the authoritative issue and its progress comments before picking the next task. During a managed run, leave the sprint's title, body, and checkboxes unchanged: the controller pins the approved brief and pauses if it changes. Record task and gate transitions, blockers, and verified integration SHAs in the existing issue comments, not a local manifest or approval metadata. Use those comments to reconcile remaining tasks against the brief.
- Dispatch through `sprint_workers` only for existing, ready, separately owned work on a clean committed baseline. Supply an assigned repo-local skill, required committed evidence paths, and the concrete verification command. Keep dependency-bound work sequential. Preserve existing test/build/review gates; a worker's return is not a passing gate or an integrated prerequisite. Inspect results, run the appropriate gates, integrate only reviewed task-owned work, and retire only reconciled worker checkouts. Do not discard unrelated changes to enable dispatch; use in-session sequential work when safe, or record the exact blocker.
- On a genuine blocker, record its evidence in an issue comment and call `sprint_handoff` with `blocked` and the evidence reference. When all gates pass, post the completion and acceptance artifacts first, then call `sprint_handoff` with `awaiting-acceptance` and the evidence reference. Do not mark human acceptance. If `/sprint --once` was requested, stop at its batch/turn boundary and leave partial execution accurately recorded.

**Escape/cancellation rule:** Escape is an immediate user cancellation of the current agent run. Stop tool execution and do not automatically resume, enqueue a follow-up, change issue state, or claim sprint completion. Preserve the working tree exactly as it stands. Resume only after a new explicit user request. Escape does not itself close or complete the sprint issue.

### Sprint continuity requirement

Continue through every unblocked task in the approved sprint task board, sequentially respecting dependencies, until the sprint reaches its completion boundary or a genuine blocker requires human intervention. Completing one task is not sprint completion and is not a reason to return control to the user. After each committed task, immediately reload the authoritative issue, update the next task status, and begin its test/build/review loop. Do not stop merely because a task or coherent commit batch finished, because the response is getting long, or because a milestone boundary was reached. If the context window or execution turn is insufficient, record the exact durable checkpoint and continue from the issue in the next execution turn without asking for re-approval.

Stop only when:

- the next required task has a concrete safety blocker, a material review coverage gap that cannot be resolved, unavailable target-platform evidence explicitly designated blocking by the task, a high-severity unresolved finding, unsafe task-only rollback, or an ambiguity that cannot be resolved from the approved scope; never merely because an issue has stale planning/approval wording; or
- all approved tasks and sprint-level quality gates are complete and the canonical completion/readiness artifacts have been posted.

A platform evidence gap that the sprint explicitly permits as `NOT CHECKED` must be recorded and carried forward, not treated as an excuse to stop unless the approved issue says it is blocking. Never use broad reset or clean commands that could destroy unrelated work. If safe task-only rollback is impossible, stop and ask the user.

Do not create, launch, package, or route work through a gabCode sidecar or internal client/core protocol unless a separate human-approved architecture decision explicitly authorizes that boundary.

## Completion boundary

Do not report a task-only result, progress checkpoint, RED baseline, partial build failure, worker handoff, or “next step” as a final response while any approved sprint task remains unblocked. A checkpoint is durable state for your own continuation, not a reason to return control. After recording it, immediately continue the same task's next required phase. The final response must state either the sprint is blocked with the exact blocker and issue evidence, or the entire sprint has reached its completion boundary.

- Run the approved sprint-level verification and report missing platform checks as `NOT CHECKED`.
- Ensure completed implementation work cites real commit SHAs.
- Prepare the canonical completion report and `Ready for Acceptance Verification` artifact from the original criteria.
- Do not close issues, apply final disposition labels, push without authorization, or claim human acceptance.
