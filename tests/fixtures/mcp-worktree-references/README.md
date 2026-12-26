# MCP worktree reference conformance

These language-neutral scenarios define observable behavior for each native implementation, not a shared runtime. Each case starts with empty reference collections for two recognized worktrees, `A` and `B`, unless set up by a step. Create existing `a.md` and `b.md` under A and distinct files of the same names under B. In requests an unqualified filename is relative to the calling terminal’s worktree; `A/a.md` is a fixture shorthand for the absolute path to A’s file, not a literal tool argument. In expected lists, unqualified filenames denote the named collection’s own files. Results refer to the final tool operation unless otherwise indicated; array order is not significant.

## MCP tools

Expose `list_references` (no arguments) and `add_reference` / `remove_reference` (`kind`: `markdown` or `issue`; `value`: nonempty string). Reject extra arguments, including workspace or worktree selectors. Resolve the target from the live terminal binding, not from selection or shell cwd.

- List result: `{ "references": [{ "kind": "markdown", "value": "<absolute path>" }] }` (each entry is a Markdown path or canonical issue URL with the matching kind).
- Mutation result: `{ "status": "added", "reference": { "kind": "markdown", "value": "<absolute path>" } }`. Add returns `added` or `already_attached`; remove returns `removed` or `not_attached`.
- MCP tool failure: `isError: true` with payload `{ "code": "<code>", "message": "<actionable message>" }`. Use `invalid_argument` for argument shape, `invalid_reference` for an invalid target, `unavailable_context` for missing, invalid, or revoked bindings and unavailable worktrees, and `storage_failure` for unsuccessful reads or writes. Protocol errors remain MCP protocol errors. Do not leak binding secrets or return success for a failed write.

Return payloads as structured content and equivalent JSON text content for clients that display only text.

Markdown values accept existing `.md`/`.markdown` paths, relative to the bound worktree or absolute. Remove accepts previously attached paths even when missing. Issue values are HTTPS GitHub.com issue URLs with a positive number; canonicalize query and fragment away. Compare issue owner/repository case-insensitively and number numerically. Apply native filesystem path identity and case semantics consistently. A mutation affects only the bound recognized worktree; stale or missing binding fails closed. Calls operate independently; concurrent mutations must serialize without lost updates. Existing single-reference metadata migrates without loss, including missing paths; do not overwrite unreadable metadata as if it were empty.

## Scenarios

`cases.json` describes semantic fixtures, not wire messages. For `switch_visible`, only the UI selection changes; for `chdir`, move terminal A's cwd into B. `revoke` invalidates the invoking terminal's context. `delete_file` removes only the indicated test file. `restart` reloads persisted state and subsequent tool calls use a freshly bound terminal. `concurrent_add` races independent valid additions and expects both to survive. `migrate` seeds the legacy one-file/one-issue record. `fail_storage` injects a persistence failure for the next mutation, then permits readback. `error` is a tool error code; failure must preserve prior state. `status` is the final mutation status. Compare listed results for `list` and persisted collections for the named expected worktrees.

Validation of fixture shape: `node -e "const f=require('./tests/fixtures/mcp-worktree-references/cases.json'); if(f.version!==1||!f.cases.length||new Set(f.cases.map(x=>x.id)).size!==f.cases.length||f.cases.some(x=>!x.id||!x.steps?.length||!x.expected)) process.exit(1); console.log(f.cases.length+' fixtures OK')"`. This validates fixture shape only; both native test suites must execute the cases and verify real terminal binding, storage concurrency, migration and lifecycle independently.
