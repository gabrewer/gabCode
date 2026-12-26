# gabCode — Agent-managed worktree references via MCP

| Field | Value |
|---|---|
| Date | 2026-12-25 |
| Status | Product design; not yet implemented |
| Platforms | Windows and macOS |
| Extends | [Worktree References](2026-09-20-worktree-references-prd.md): replaces the one-file/one-issue limit and adds an explicit agent action. Existing viewer and worktree lifecycle rules otherwise stand. |

## Product name & one-liner

**Agent-managed worktree references** lets a developer tell any configured MCP-capable agent in a gabCode terminal to attach or detach Markdown files and GitHub sprint issues for that terminal’s worktree.

## Problem & audience

A developer has just worked out a PRD with an agent. The agent knows the file it wrote and the sprint issue it created, but the developer has to find the file and paste the URL into gabCode. Tomorrow there may be a test plan and two platform issues as well. Attaching those should not displace the original PRD or parent sprint.

**First use:** In worktree A, say “Add the PRD and sprint issue to gabCode.” The agent uses the known path and URL and reports which items it attached to A. Nothing opens. Later, “Remove the sprint issue from gabCode” detaches just that link. The issue remains open on GitHub.

## Core features

1. **List, add, remove — must-have.** Expose three MCP tools for the calling terminal’s worktree. List returns reference kinds and exact identities (Markdown path or canonical issue URL), not document or issue contents. Add and remove address individual references; the agent can make multiple calls for one request. Results distinguish added, already attached, removed, not attached, and failure so the agent can report partial success accurately. If “the PRD” could mean either of two files, the agent can list them and ask; the tool never guesses by title or basename.
2. **Multiple references of both kinds — must-have.** Append without replacing, preserve existing attachments across restart, and import the previous single path and issue without requiring reassignment. Adding the same normalized path or issue identity twice leaves one entry. Removing a reference changes only that association, even if another worktree references the same item.
3. **Bind to the launching terminal — must-have.** Switching the visible window or worktree, or running `cd` in the shell, does not change the target. Resolve worktree-relative Markdown paths against that bound worktree; also accept absolute local Markdown paths under existing selection rules. If the binding is absent, stale, or the worktree is gone, return an actionable error without reading or changing another worktree’s references.
4. **One-time client setup — must-have.** Provide copyable local MCP configuration and a way to verify setup by listing references from a gabCode terminal. No model-specific prompt, Pi integration, repository configuration, or per-worktree registration is required. Do not silently edit agent preferences. An unconfigured client leaves the manual workflow available.
5. **One collection in the native UI — must-have.** The references bar and keyboard-accessible worktree actions use the same collection as MCP. Users can add, distinguish, open, and remove individual items. Show enough path or repository detail to distinguish identical filenames or issue numbers. Refresh without opening a viewer, selecting another worktree, stealing terminal focus, or discarding unsaved edits. A missing file remains identifiable and removable.

## Non-goals

- No creation, editing, deletion, or uploading of Markdown files; no creation, commenting, closing, or other GitHub writes through these tools. The agent continues to use its own tools to produce those artifacts.
- No automatic discovery from terminal text, branch names, or agent history. No session inspection, cross-worktree browsing, remote MCP endpoint, or general gabCode automation API.
- No changes to which repositories an issue may reference, no background issue polling, and no new multi-document editor.

## Technical considerations

Keep the filesystem and GitHub authoritative for content. Add requires an existing `.md` or `.markdown` file or a valid GitHub issue URL; attaching a URL does not require `gh` authentication or a network lookup. Remove must still work if the target is inaccessible. An invalid item or failed save must leave existing references intact.

MCP is an external tool interface, not a new shared application core. Extend the native association stores (`WorktreeReferenceStore.cs` on Windows; `WorktreeReferenceStore.swift` on macOS). The UI and tool calls must agree on identity, validation, and persistence. Concurrent adds from two terminals or from the UI must not lose either update. Share behavioral requirements and fixtures; keep runtime ownership native on each platform.

## Milestones

1. **Land the shared contract and conformance cases.** The [tool contract and fixtures](../../tests/fixtures/mcp-worktree-references/README.md) specify inputs, outcomes, and migration cases. Terminal-binding proofs of concept are feasibility evidence tracked in [#159](https://github.com/gabrewer/gabCode/issues/159), not implementation tasks or production acceptance.
2. **Deliver the Windows increment.** Implement migration, native reference actions, setup, and MCP tools. On Windows, attach two files and two issues from A while viewing B; verify A alone changes, keyboard focus stays put, and Narrator can distinguish the entries.
3. **Deliver the macOS increment.** Deliver the same workflow using native macOS storage and UI. Repeat the two-worktree scenario on macOS with keyboard and VoiceOver; Windows evidence is not a substitute.
4. **Verify the handoff.** On each platform, exercise duplicate adds, ambiguous filenames, concurrent adds, missing targets, and stale terminal context. Restart, detach one of each kind, and verify the remaining references, original files, and GitHub issues are unchanged. Demonstrate the workflow with two distinct MCP clients to check that it does not depend on a particular agent.

## Open questions

- What native packaging, binding validation, and revocation mechanisms will each platform use for production? The feasibility probes do not establish production trust or lifecycle behavior, and the shared contract does not prescribe a runtime or SDK.
- Which two MCP clients should supply the first tested setup examples? Those examples are interoperability checks, not a client allowlist.
