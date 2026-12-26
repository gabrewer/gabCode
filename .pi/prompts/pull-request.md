---
description: Publish the current branch's PR and review it, or review a supplied PR without publishing
argument-hint: "[issue-or-pr-number]"
---

With no argument or an issue number, publish the current committed feature branch and create or refresh its PR. With an open PR number, review it as already published. In either case hand off full review to a fresh Pi session.

Arguments supplied to this command: `$@`

## Ownership and authorization

This is a bounded PR publication/review utility, not a replacement for `/pm-agent` planning or `/team-lead` execution. Review workers remain internal phases; remediation belongs to `/team-lead`.

Only the no-argument and issue-number paths authorize pushing committed branch HEAD and creating/updating its PR. An explicit PR number does **not** authorize push, upstream tracking changes, PR creation, or PR metadata edits, even if local HEAD is ahead. Both paths authorize a review comment and recording actionable findings in verified related sprint issues. Do not ask again about authorized publication or handling a dirty working tree. Neither path authorizes committing, editing source/tests, merging, enabling auto-merge, closing PRs/issues, or applying final labels. Failed or unavailable checks affect the verdict, not authorization to publish on the publish path.

## Read first

1. `AGENTS.md`
2. `TEAM-ORCHESTRATION.md`, especially quality gates, issue reporting, and Pull Request Size Checkpoint
3. `TOOL-PI.md`
4. `Documentation/agents/gabcode-orchestration-context.md`
5. `.github/pull_request_template.md` on the publish path only
6. The available `gh` skill before GitHub CLI operations
7. The existing PR, related sprint issue bodies/comments, original acceptance criteria, applicable PRDs (including `Documentation/design/2026-07-24-gabcode-initial-prd.md` for product changes), and task-named files

Use `github-issues` for durable orchestration state. Compose PR/review/issue bodies under ignored `.pi/tmp/` and never commit them. Do not create a sprint issue merely to publish a documentation, release, or configuration PR without one.

When model routing is available, activate `pull-request` for coordination, route any coordinator-side adversarial checks to `destroyer`, then restore `pull-request`. Do not activate `review-agent` in the coordinator; the handoff pins its configured route in the fresh session.

## 1. Resolve the branch and target

- Run `git status --short` and show its output. Leave all staged, unstaged, and untracked changes untouched. Do not stage, commit, stash, reset, clean, or switch the user's working tree.
- Inspect branch, local HEAD, remotes, upstream, and GitHub repository identity. Stop on detached HEAD, `main`/`master`, ambiguous repository/remote, or missing authentication. Never push to mainline.
- Accept no argument or exactly one positive integer. Resolve a supplied number from provider metadata in the verified repository before writing; don't infer that a failed PR lookup means an issue. Reject invalid, unresolved, or ambiguous targets.
- **Explicit open PR → review only.** Require the PR head branch and repository to match the current branch and verified remote branch identity. Stop on a closed, merged, or mismatched PR; do not reinterpret it as an issue. Skip section 2 entirely. Local HEAD need not match the published head; review the published SHA, not local-only commits.
- **No argument or verified issue → publish.** Require the PR template. Find matching open PRs by current head branch and repository. Reuse one match, create only when none exists, and stop if ambiguous.
- Use the existing PR's actual base or the verified default/conventional base for a new PR. Fetch relevant refs as needed without editing the checkout; inspect the applicable merge-base diff. Do not rebase or merge. Report the canonical `BELOW`/`ADVISORY`/`STRONG` size checkpoint for the relevant commit range, not unpublished local commits on the review-only path.

## 2. Publish committed HEAD and create/update the PR

Skip this section for an explicit PR number and on return from review.

- Inspect the committed scope for secrets/runtime artifacts before pushing. Stop for an actual safety problem, not unfinished quality gates.
- Ensure the committed HEAD is pushed to the verified feature branch on `origin`, setting upstream tracking when needed. Never use a blind force push. On a non-fast-forward rejection, inspect remote history; use `--force-with-lease` only for a known, authorized rebase without discarding remote-only work. Otherwise stop and report the divergence.
- Fill `.github/pull_request_template.md` from the actual committed changes and evidence. Retain applicable sections and remove only sections the template permits removing. Do not check unverified checklist items or platform boxes. Record missing checks as `NOT CHECKED` with reasons.
- Include a supplied issue reference and verified existing related work. Do not invent an issue/PRD reference when none is supplied or established by PR metadata/body. Use non-closing references such as `Related to #123`; do not add `Closes`, `Fixes`, or `Resolves` despite the template's suggestion. Do not silently rewrite human-authored acceptance decisions; flag existing automatic-closure directives for human disposition.
- Use a concise, accurate title without asking approval. Preserve an existing title unless it no longer describes the changes. Preserve useful human-authored body content, links, and decisions when refreshing template sections.
- Immediately before creation, search again for an open PR matching the head branch/repository. If one appeared, reuse it. If creation reports a duplicate, resolve and reuse that PR rather than retrying blindly.
- Create with `gh pr create` using the verified repository, head, base, and body file; update an existing PR with `gh pr edit` when needed. An unchanged existing PR still requires pushing the intended HEAD and the full review below. Do not change an existing PR's base or draft state without explicit direction.
- Confirm the PR's remote head SHA equals the intended committed HEAD before reviewing. If push/create/update fails, report the exact blocker and any partial result; never claim publication succeeded.

## 3. Hand off the exact published revision

1. Read the canonical PR URL, open state, and full `baseRefOid` and `headRefOid` from GitHub. Review the merge-base-to-head diff for that pair, not local HEAD. Map it to approved scope or, for an unlinked PR, its stated intent.
2. Establish the coordinator's verification evidence at that exact revision. Discover actual commands and use the narrowest relevant checks. If local HEAD or working files differ from the published revision, run executable checks only against a separate clean snapshot of that revision or mark them `NOT CHECKED`. Record commands, results, OS, and tested SHA. Windows and macOS evidence remain separate; docs/fixture-only or single-platform work does not inherit out-of-scope runtime gates.
3. Preserve the existing adversarial gate. When applicable prerequisites pass, apply `.agents/skills/destroyer/SKILL.md` and relevant gabCode capabilities to the published diff without editing tracked files. Record failed, skipped, or unavailable checks honestly. This is coordinator evidence, not the independent verdict. Restore the `pull-request` model route.
4. Call `start_pr_review` with `prUrl`, `baseSha`, `headSha`, `reviewerSkill: .agents/skills/review-agent/SKILL.md`, and `references` containing only neutral pointers to approved scope, acceptance criteria, decisions, or applicable standards. Do not pass the transcript, adversarial findings, or verdicts. Wait for the fresh review. If the handoff, saved session, or required model is unavailable, report `INCOMPLETE` with the reason and any publication already completed. Do not substitute same-session review or publish a clean verdict.

The fresh reviewer reads committed objects or revision-addressed provider evidence, applies the [review coverage contract](../../.agents/skills/review-agent/SKILL.md#review-coverage), and returns the full report using `finish_pr_review`. It does not publish, switch checkouts, create worktrees, or edit files.

## 4. Post review and sprint findings

### Scope-specific verdict (mandatory)

Review and verdict apply to the exact committed PR diff, not the entire feature, parent sprint, release train, or unmerged sibling work. First classify the PR slice (shared prerequisite, docs/fixtures, one native platform, or combined implementation) and judge it against its own stated intent and approved task acceptance. `SHIP IT` means this PR slice is ready for human review; it is not a merge, product-completion, or release-approval claim.

Use `NO SHIP` for an established in-scope blocker, such as an evidence-backed critical/high defect or a material failure of accepted criteria. If a material path was not inspected or required in-scope evidence is missing and prevents a verdict, report `INCOMPLETE` with the exact gap and what would resolve it. If a blocker is already established, report `NO SHIP` and disclose the incomplete coverage separately. Neither condition permits `SHIP IT`.

Do not use out-of-scope Windows/macOS work, unrequired parity, unfinished child sprints, or unrelated suite failures as blockers for a self-contained PR. Record them as `NOT CHECKED`, deferred, or non-blocking, with scope and impact. Use `SHIP IT — Ready for Human Review` only when the PR's own material scope was reviewed and no in-scope blocker remains, even if later platform slices are still planned.

On the authorized return to this originating workflow, resume here, not at publication. Restore the `pull-request` model route. Verify the returned URL and SHAs match the handoff. Preserve the independent verdict and populated `## Review coverage` section, and reconcile the coordinator's evidence and applicable prior findings without inventing coverage or overruling an established blocker. Keep finding IDs stable and carry scoped deferrals forward.

- Before any review or issue posting, re-read the open PR and both remote SHAs. If either SHA changed, the PR closed, or the identity cannot be verified, stop without posting and report the result as stale/incomplete. To retry, invoke `/pull-request <PR-number>` against the newly published revision.
- Draft the review under `.pi/tmp/`. Include reviewed base/head SHAs, scope, coverage, findings (say none established if incomplete), exact checks and gaps, and human verification. Use the scope-specific verdict above. Post to `repos/OWNER/REPO/pulls/NUMBER/reviews` with `gh api --method POST --input <json-file>` and explicit `event: COMMENT`, `commit_id: <reviewed-head-sha>`, and `body`. Verify the returned `commit_id` and `html_url`; disclose any concurrent change and never report the review as covering a different SHA. This is not a GitHub approval or human acceptance.
- Identify related sprint/control issues from the supplied issue or verified PR metadata/body and read their existing task IDs/comments. For each actionable finding, add a remediation task in a comment using the canonical task-board format and required task fields from `TEAM-ORCHESTRATION.md`. Include finding ID/severity, task-owned file/line, assigned owner, required change, dependencies, acceptance criteria, and expected verification. Reuse an existing finding/task ID on repeated reviews instead of creating duplicate work. Put platform-specific findings in the owning child sprint when present and link the result from the parent as appropriate.
- Post applicable canonical `## 🔥 Destroy Report: ...`, `## 👀 Review Report: ...`, and `## 🧪 Test Report: ...` evidence in the related issue with the next actual round number. Explicitly mark skipped/failed gates. With no related issue, keep the evidence on the PR; do not invent one. Do not mark tasks complete, close issues, or apply final labels.
- If posting a review or issue comment fails, preserve the draft under `.pi/tmp/`, report what succeeded and what failed, and provide a retry action. Never silently replace the required posted review with a chat summary.

## Final report

Report branch, base, reviewed commit range/head SHA, canonical size checkpoint, PR title/URL, `SHIP IT`, `NO SHIP`, or `INCOMPLETE` verdict, blocking findings and evidence gaps, PR review comment URL, and any sprint-issue report/task comment URLs (or explicitly none). Passing tests/review is implementation evidence only, not human acceptance. Do not merge, close, remediate, or start another sprint task.
