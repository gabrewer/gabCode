import Foundation
@testable import gabCode
import XCTest

// Anticipated Task 1 API (not a fixture implementation):
// WorktreeReferenceStore.addReference(kind:value:for:worktreeURL:) and
// removeReference(...) throw on validation/storage errors and return a status
// (.added, .alreadyAttached, .removed, .notAttached). Values are absolute
// Markdown paths or issue URLs. references(...) returns markdownURLs and issues.
// Use the native file transaction with an isolated location. The throwing
// hook injects a failure immediately before the atomic replacement.
@MainActor
final class McpWorktreeReferenceStoreConformanceTests: XCTestCase {
    private struct Fixture: Decodable {
        let version: Int
        let cases: [Scenario]
    }
    private struct Scenario: Decodable {
        let id: String
        let steps: [Step]
        let expected: Expected
    }
    private struct Step: Decodable {
        let op: String
        let worktree: String?
        let kind: String?
        let value: String?
        let values: [String]?
        let markdown: String?
        let issue: String?
    }
    private struct Expected: Decodable {
        let status: String?
        let error: String?
        let A: [String]?
        let B: [String]?
    }

    func testApplicableSharedStoreScenarios() async throws {
        let fixtureURL = URL(fileURLWithPath: #filePath)
            .deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().appendingPathComponent("tests/fixtures/mcp-worktree-references/cases.json")
        let fixture = try JSONDecoder().decode(Fixture.self, from: Data(contentsOf: fixtureURL))
        XCTAssertEqual(fixture.version, 1)
        // Binding and selection are not store semantics; exercise them in Task 2.
        let deferred: Set<String> = ["terminal-not-selection-or-cwd", "unbound-rejected", "stale-rejected"]
        let applicable: Set<String> = ["multiple-add-list", "duplicate-canonical-issue", "migration-restart",
            "detach-missing-preserves-others", "duplicate-normalized-markdown", "detach-issue-leaves-other-references",
            "invalid-preserves-state", "concurrent-add-no-loss", "remove-absent", "storage-failure"]
        XCTAssertEqual(Set(fixture.cases.map(\.id)), applicable.union(deferred))
        for scenario in fixture.cases where applicable.contains(scenario.id) {
            try await run(scenario)
        }
    }

    func testIssueNumericIdentityAndAbsentRemovalPreserveOtherWorktree() throws {
        let suite = "gabCode.issue.identity.\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("issue tests ü \(UUID())", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let workspace = root.appendingPathComponent("project")
        let a = root.appendingPathComponent("A"), b = root.appendingPathComponent("B")
        let store = WorktreeReferenceStore(defaults: defaults)
        let original = "https://github.com/acme/repo/issues/1"
        XCTAssertEqual(try store.addReference(kind: .issue, value: original, for: workspace, worktreeURL: a), .added)
        XCTAssertEqual(try store.addReference(kind: .issue, value: "https://github.com/ACME/REPO/issues/001?x=1#c", for: workspace, worktreeURL: a), .alreadyAttached)
        XCTAssertEqual(try store.addReference(kind: .issue, value: original, for: workspace, worktreeURL: b), .added)
        XCTAssertEqual(try store.removeReference(kind: .issue, value: "https://github.com/acme/repo/issues/2", for: workspace, worktreeURL: a), .notAttached)
        XCTAssertEqual(try store.removeReference(kind: .issue, value: original, for: workspace, worktreeURL: a), .removed)
        let restarted = WorktreeReferenceStore(defaults: defaults)
        XCTAssertTrue(restarted.references(for: workspace, worktreeURL: a).issues.isEmpty)
        XCTAssertEqual(restarted.references(for: workspace, worktreeURL: b).issues.map { $0.url.absoluteString }, [original])
    }

    private func run(_ scenario: Scenario) async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("reference fixtures ü \(UUID())", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let a = root.appendingPathComponent("A", isDirectory: true)
        let b = root.appendingPathComponent("B", isDirectory: true)
        for directory in [a, b] {
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
            for name in ["a.md", "b.md"] {
                try Data("# untouched".utf8).write(to: directory.appendingPathComponent(name))
            }
        }
        let workspace = root.appendingPathComponent("project.gabcode-workspace")
        let suite = "gabCode.fixture.\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        var failNext = false
        let storage = root.appendingPathComponent("preferences/references.json")
        func makeStore() -> WorktreeReferenceStore {
            WorktreeReferenceStore(defaults: defaults, storageFileURL: storage, beforePersist: {
                if failNext { failNext = false; throw CocoaError(.fileWriteNoPermission) }
            })
        }
        var store = makeStore()
        var finalStatus: String?
        var finalError: String?
        func path(_ value: String, in tree: URL) -> String {
            if value.hasPrefix("https://") { return value }
            if value.hasPrefix("A/") { return a.appendingPathComponent(String(value.dropFirst(2))).standardizedFileURL.path }
            return tree.appendingPathComponent(value).standardizedFileURL.path
        }
        func contents(_ tree: URL) -> Set<String> {
            let references = store.references(for: workspace, worktreeURL: tree)
            return Set(references.markdownURLs.map { $0.standardizedFileURL.path } + references.issues.map { $0.url.absoluteString })
        }
        for step in scenario.steps {
            let tree = step.worktree == "B" ? b : a
            switch step.op {
            case "add", "remove":
                let value = path(try XCTUnwrap(step.value), in: tree)
                let kind: WorktreeReferenceKind = step.kind == "issue" ? .issue : .markdown
                do {
                    let result = try step.op == "add"
                        ? store.addReference(kind: kind, value: value, for: workspace, worktreeURL: tree)
                        : store.removeReference(kind: kind, value: value, for: workspace, worktreeURL: tree)
                    switch result {
                    case .added: finalStatus = "added"
                    case .alreadyAttached: finalStatus = "already_attached"
                    case .removed: finalStatus = "removed"
                    case .notAttached: finalStatus = "not_attached"
                    }
                    finalError = nil
                } catch WorktreeReferenceStoreError.invalidReference {
                    finalStatus = nil
                    finalError = "invalid_reference"
                } catch WorktreeReferenceStoreError.storageFailure {
                    finalStatus = nil
                    finalError = "storage_failure"
                } catch {
                    XCTFail("\(scenario.id): unexpected error \(error)")
                }
            case "list":
                finalStatus = nil
                // Assert the list at the operation, not just after the scenario.
                if let expected = scenario.expected.A {
                    XCTAssertEqual(contents(tree), Set(expected.map { path($0, in: tree) }), scenario.id)
                }
            case "migrate":
                let records = [["workspacePath": workspace.path, "worktreePath": tree.path,
                                "markdownPath": path(try XCTUnwrap(step.markdown), in: tree),
                                "issueURL": try XCTUnwrap(step.issue)]]
                defaults.set(try JSONSerialization.data(withJSONObject: records), forKey: WorktreeReferenceStore.storageKey)
                store = makeStore()
            case "restart":
                finalStatus = nil
                store = makeStore()
            case "delete_file": try FileManager.default.removeItem(atPath: path(try XCTUnwrap(step.value), in: tree))
            case "fail_storage": failNext = true
            case "concurrent_add":
                let values = try XCTUnwrap(step.values).map { path($0, in: tree) }
                // Independent store instances model separate callers sharing the same backing domain.
                let first = makeStore(), second = makeStore()
                async let one = first.addReference(kind: .markdown, value: values[0], for: workspace, worktreeURL: tree)
                async let two = second.addReference(kind: .markdown, value: values[1], for: workspace, worktreeURL: tree)
                let (firstResult, secondResult) = try await (one, two)
                XCTAssertEqual(firstResult, .added, scenario.id)
                XCTAssertEqual(secondResult, .added, scenario.id)
            default: XCTFail("\(scenario.id): unknown operation \(step.op)")
            }
        }
        XCTAssertEqual(finalStatus, scenario.expected.status, scenario.id)
        XCTAssertEqual(finalError, scenario.expected.error, scenario.id)
        if let expected = scenario.expected.A {
            XCTAssertEqual(contents(a), Set(expected.map { path($0, in: a) }), scenario.id)
        }
        if let expected = scenario.expected.B {
            XCTAssertEqual(contents(b), Set(expected.map { path($0, in: b) }), scenario.id)
        }
        // Reopen to ensure successful and failed operations agree with persistence.
        store = makeStore()
        if let expected = scenario.expected.A {
            XCTAssertEqual(contents(a), Set(expected.map { path($0, in: a) }), "\(scenario.id) restart")
        }
        if let expected = scenario.expected.B {
            XCTAssertEqual(contents(b), Set(expected.map { path($0, in: b) }), "\(scenario.id) restart")
        }
        for tree in [a, b] {
            for name in ["a.md", "b.md"] {
                let file = tree.appendingPathComponent(name)
                if FileManager.default.fileExists(atPath: file.path) {
                    XCTAssertEqual(try Data(contentsOf: file), Data("# untouched".utf8), scenario.id)
                }
            }
        }
    }
}
