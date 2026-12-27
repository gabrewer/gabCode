import Combine
import Foundation
@testable import gabCode
import XCTest

// Anticipated Task 3 seam (not implemented by this test):
// WorktreeReferencesPresentation(references:) exposes markdownItems and issueItems,
// each with identity, label, isMissing, openCommand and detachCommand. Commands
// are WorktreeReferenceCommand.openMarkdown(URL), .detachMarkdown(URL),
// .openIssue(URL), .detachIssue(URL); a missing file has no open command.
// WorktreeMcpSetup.command(for:executableURL:) returns a shell command for a
// .pi, .copilotCLI or .claude client, using the supplied app executable.
// WorktreeReferencesObserver(store:workspaceURL:worktreeURL:) publishes references
// and observes replacements of the store's backing file until stop() is called.
@MainActor
final class WorktreeReferencesPresentationTests: XCTestCase {
    func testDuplicateLabelsAndPerItemCommandsPreserveExactIdentities() throws {
        let a = URL(fileURLWithPath: "/tmp/design one/plan.md")
        let b = URL(fileURLWithPath: "/tmp/design 二/plan.md")
        let missing = URL(fileURLWithPath: "/tmp/missing/plan.md")
        let one = try XCTUnwrap(GitHubIssueReference(urlString: "https://github.com/alpha/repo/issues/42"))
        let two = try XCTUnwrap(GitHubIssueReference(urlString: "https://github.com/beta/repo/issues/42"))
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let existingA = root.appendingPathComponent(a.path.dropFirst().description)
        let existingB = root.appendingPathComponent(b.path.dropFirst().description)
        for url in [existingA, existingB] {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try Data("original".utf8).write(to: url)
        }
        let model = WorktreeReferencesPresentation(references: WorktreeReferences(markdownURLs: [existingA, existingB, missing], issues: [one, two]))
        XCTAssertEqual(model.markdownItems.count, 3)
        XCTAssertEqual(Set(model.markdownItems.map(\.label)).count, 3)
        XCTAssertTrue(model.markdownItems.allSatisfy { $0.label.contains("plan.md") })
        XCTAssertEqual(model.markdownItems.map(\.identity), [existingA, existingB, missing])
        XCTAssertEqual(model.markdownItems.map(\.isMissing), [false, false, true])
        XCTAssertEqual(model.markdownItems[0].openCommand, .openMarkdown(existingA))
        XCTAssertEqual(model.markdownItems[1].openCommand, .openMarkdown(existingB))
        XCTAssertNil(model.markdownItems[2].openCommand)
        XCTAssertEqual(model.markdownItems.map(\.detachCommand), [.detachMarkdown(existingA), .detachMarkdown(existingB), .detachMarkdown(missing)])
        XCTAssertEqual(model.issueItems.map(\.label), ["alpha/repo#42", "beta/repo#42"])
        XCTAssertEqual(model.issueItems.map(\.openCommand), [.openIssue(one.url), .openIssue(two.url)])
        XCTAssertEqual(model.issueItems.map(\.detachCommand), [.detachIssue(one.url), .detachIssue(two.url)])
        XCTAssertEqual(try Data(contentsOf: existingA), Data("original".utf8))
    }

    func testSetupCommandsQuoteExecutableWithoutPersistingBinding() throws {
        let executable = URL(fileURLWithPath: "/Applications/gab Code's ü.app/Contents/MacOS/gabCode")
        for client in [WorktreeMcpSetup.Client.pi, .copilotCLI, .claude] {
            let command = WorktreeMcpSetup.command(for: client, executableURL: executable)
            XCTAssertFalse(command.contains("GABCODE_WORKTREE_MCP_BINDING"), "Never copy a live binding into client configuration")
            XCTAssertFalse(command.localizedCaseInsensitiveContains("vscode"))
            XCTAssertTrue(command.contains("--mcp-worktree-references"))
            // Shell syntax alone is insufficient: use shell word parsing to confirm
            // the executable remains exactly one argument even with spaces/apostrophes.
            let process = Process()
            process.executableURL = URL(fileURLWithPath: "/bin/sh")
            process.arguments = ["-c", "set -- \(command); printf '%s\\n' \"$@\""]
            let output = Pipe()
            process.standardOutput = output
            try process.run()
            process.waitUntilExit()
            XCTAssertEqual(process.terminationStatus, 0)
            let words = String(decoding: output.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self).split(separator: "\n").map(String.init)
            XCTAssertTrue(words.contains(executable.path), "Executable must be one exact shell argument: \(words)")
            XCTAssertTrue(words.contains("--mcp-worktree-references"))
        }
    }

    func testFileBackedExternalUpdatePublishesWithoutReplacingOtherWorktree() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("references ü \(UUID())", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let suite = "gabCode.PresentationTests.\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let file = root.appendingPathComponent("references.json")
        let workspace = root.appendingPathComponent("workspace")
        let tree = root.appendingPathComponent("tree")
        let other = root.appendingPathComponent("other")
        let reader = WorktreeReferenceStore(defaults: defaults, storageFileURL: file)
        let writer = WorktreeReferenceStore(defaults: defaults, storageFileURL: file)
        let observer = WorktreeReferencesObserver(store: reader, workspaceURL: workspace, worktreeURL: tree)
        defer { observer.stop() }
        XCTAssertTrue(observer.start())
        let updated = expectation(description: "external atomic file replacement is published")
        let issue = "https://github.com/alpha/repo/issues/42"
        let subscription = observer.$references.dropFirst().sink { refs in
            if refs.issues.first?.url.absoluteString == issue { updated.fulfill() }
        }
        defer { subscription.cancel() }
        XCTAssertEqual(try writer.addReference(kind: .issue, value: "https://github.com/other/repo/issues/7", for: workspace, worktreeURL: other), .added)
        XCTAssertEqual(try writer.addReference(kind: .issue, value: issue, for: workspace, worktreeURL: tree), .added)
        await fulfillment(of: [updated], timeout: 5)
        XCTAssertEqual(observer.references.issues.map(\.url.absoluteString), [issue])
        XCTAssertEqual(try writer.strictReferences(for: workspace, worktreeURL: other).issues.count, 1)
    }
}
