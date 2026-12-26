# gabCode Project Instructions

## Authoritative context

- `Documentation/design/2026-07-24-gabcode-initial-prd.md` owns product scope and architecture.
- `TEAM-ORCHESTRATION.md` owns planning, execution, state tracking, and quality gates.
- `TOOL-PI.md` owns Pi resource mechanics.
- `Documentation/agents/gabcode-orchestration-context.md` adapts the generic roles to gabCode.

Read the authoritative sprint record and the task-named files before changing code. Explicitly invoking `/team-lead <sprint>` (or routing an equivalent execution request to that front door) constitutes human approval of that recorded plan; do not require a separate approval comment, status, or confirmation.

## Workflow routing

- Route product discovery, feature shaping, and planning through `/pm-agent`.
- Route sprint execution through Team Lead. Use `/sprint <issue-number>` for managed continuation and isolated workers, or `/team-lead <sprint>` for in-session execution. Either explicitly approves the identified plan; neither authorizes PR publication.
- Do not ask for a second plan-approval confirmation after `/team-lead` starts. Stop only for a missing/materially ambiguous plan or another canonical safety boundary.
- Do not collapse, imitate, or bypass those front doors from the default session.
- Testing, building, adversarial review, review, and committing are internal worker phases rather than separate user-facing workflows.
- `/pull-request [issue-or-pr-number]` publishes the current committed feature branch only with no argument or an issue number. An explicit open PR number reviews the published revision without pushing or editing PR metadata. The coordinator posts the fresh review; the utility preserves uncommitted work, never implements fixes or commits changes, and leaves remediation with `/team-lead`.

## Product boundaries

- gabCode is a native Windows and macOS desktop application, not a web application.
- The Windows client is a complete C#/WPF application and owns Windows UI, terminal hosting, direct Git/`gh` integration, normalized state, watchers/reconciliation, preferences, and associations.
- The macOS client is a complete Swift/SwiftUI/AppKit application and owns the equivalent macOS behavior with native platform facilities.
- Windows and macOS share requirements, vocabulary, language-neutral fixtures, and expected outcomes. The sole scoped production-code exception is the bundled, read-only Monaco diff-viewer HTML/CSS/JavaScript/assets in `Documentation/design/2026-10-18-native-diff-review-prd.md`, independently hosted by each native app. No shared Git/filesystem core, companion sidecar, service, or general internal client/core protocol.
- Plan and validate Windows and macOS implementation as separate target-platform increments; one platform's evidence does not prove the other.
- Git, the filesystem, and read-only `gh` queries remain authoritative. Do not turn local metadata into a competing source of truth.
- gabCode observes source, PRDs, issues, commits, and diffs; it does not offer general editing or interpret/manage Pi sessions. The explicitly invoked, guarded Git sidebar actions in `Documentation/design/2026-11-27-git-sidebar-actions-prd.md` are a narrow exception: discard and stash/pop may change working files, and Add to .gitignore may edit the root `.gitignore`. They do not authorize general source editing or other Git mutations.

## Working rules

- Explicit human instructions take priority over repository-authored workflow gates and defaults. Do not keep blocking an explicitly requested action solely because an agent prompt, script, or local policy says to stop; explain concrete side effects and follow the human's stated scope. This does not authorize actions outside that scope or override platform/system safety requirements.
- Inspect the repository before naming source paths or build, test, launch, or verification commands.
- If a workstream has no build surface, establish one before creating downstream scripts that depend on it.
- Validate platform behavior on its target operating system and report unavailable checks as `NOT CHECKED`.
- Do not introduce web frameworks, HTTP services, databases, Marten/event sourcing, Vitest, or Playwright from generic examples unless an approved design requires them. The narrowly scoped embedded Monaco diff viewer is not approval to turn gabCode into a web application or move native responsibilities into the webview.
- Use supported package-manager commands rather than manually editing generated dependency state.
- Preserve unrelated working-tree changes. Never use broad cleanup or reset commands to discard work you do not own.

## State, Git, and acceptance

**State backend:** github-issues
- Planning and execution must use `github-issues` without prompting for a backend.
- A direct user instruction to execute, build, implement, continue, or review a named sprint/task is sufficient authorization for that action. Do not require a second approval conversation or treat stale issue wording such as `planning`, `blocked`, or `unapproved` as a blocker; reconcile the issue status as part of the work when practical.
- Explicit human Git instructions take priority over the default review-before-commit workflow. When the user directs `commit`, `push`, or `commit and push`, carry out the requested operation on the intended task-owned work without requiring `SHIP IT`, green tests, manual validation, or another approval conversation. If review is incomplete or checks fail, record a human-directed checkpoint with the actual evidence; do not claim readiness or acceptance. In an ongoing commit/push conversation, `push the code` includes committing the discussed local changes—not merely pushing older commits. Preserve unrelated changes, exclude secrets/runtime artifacts, and retain feature-branch and non-destructive Git safeguards. See **Human-directed Git checkpoints** in `TEAM-ORCHESTRATION.md`.
- Create one GitHub sprint/control issue per PRD by default. For a genuinely cross-platform PRD, use that parent control sprint plus linked Windows and macOS implementation sprints; the parent owns combined acceptance/parity and neither child proves the other. Do not create empty triads for platform-only, documentation-only, or insufficiently shaped work. Record every split's reason/link and apply the canonical review-size checkpoints.
- Do not use filesystem-backed orchestration state unless a human explicitly changes this repository policy.
- Keep `.pi/tmp/` drafts and tool runtime state untracked.
- Never close GitHub issues or apply final completion labels; prepare evidence for human disposition.
- Shared requirements, fixtures, related configuration, and the explicitly approved shared viewer code/assets land together through one reviewed PR to mainline before dependent platform implementation. Reuse the existing shared feature branch; do not require fixture-only branches, manual SHA handoffs, or routine cherry-picks. Agents own synchronization using the shared-first workflow in `TEAM-ORCHESTRATION.md`.
- Before dependent Windows/macOS increments, fetch mainline and rebase the platform feature branch onto it while preserving uncommitted work. Record each platform's synchronization and conformance-test status in the parent issue; do not claim the other machine is updated without evidence. Once shared prerequisites are merged and present on the rebased branch, both platform increments may proceed in parallel or sequence from the user's instruction without another approval gate.
- Never push directly to `main` or `master`. Use a feature branch and follow repository rebase-only synchronization rules.
- Passing tests and commits are implementation evidence, not human acceptance.
