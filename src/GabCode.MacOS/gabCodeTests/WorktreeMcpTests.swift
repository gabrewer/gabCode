import Foundation
@testable import gabCode
import XCTest

@MainActor
final class WorktreeMcpTests: XCTestCase {
    func testTypedResultsRespectBindingAndRejectSelectorsAndRevocation() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("gabCode MCP \(UUID())", isDirectory: true).resolvingSymlinksInPath()
        defer { try? FileManager.default.removeItem(at: root) }
        let a = root.appendingPathComponent("worktree A", isDirectory: true)
        let b = root.appendingPathComponent("worktree B", isDirectory: true)
        let name = "notes ü.md"
        for tree in [a, b] {
            try FileManager.default.createDirectory(at: tree, withIntermediateDirectories: true)
            try Data("# fixture".utf8).write(to: tree.appendingPathComponent(name))
        }
        let suite = "gabCode.mcp-test.\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let workspace = root.appendingPathComponent("project.gabcode-workspace")
        let store = WorktreeReferenceStore(defaults: defaults, storageFileURL: root.appendingPathComponent("store.json"))
        var aBinding: WorktreeMcpContext? = WorktreeMcpContext(workspaceURL: workspace, worktreeURL: a)
        let server = WorktreeMcpServer(store: store, resolveContext: { aBinding })
        let other = WorktreeMcpServer(store: store, resolveContext: { WorktreeMcpContext(workspaceURL: workspace, worktreeURL: b) })
        let unbound = WorktreeMcpServer(store: store, resolveContext: { nil })
        for instance in [server, other, unbound] {
            let initialized = try result(instance, method: "initialize", params: [
                "protocolVersion": "2025-06-18", "capabilities": [:], "clientInfo": ["name": "swift-test", "version": "1"]
            ])
            XCTAssertEqual(initialized["protocolVersion"] as? String, "2025-06-18")
            XCTAssertNil(instance.response(to: Data(#"{"jsonrpc":"2.0","method":"notifications/initialized"}"#.utf8)))
        }
        let tools = try result(server, method: "tools/list")
        XCTAssertEqual(Set(try XCTUnwrap(tools["tools"] as? [[String: Any]]).compactMap { $0["name"] as? String }),
                       ["add_reference", "list_references", "remove_reference"])
        let added = try checkedPayload(call(server, "add_reference", ["kind": "markdown", "value": name]))
        XCTAssertEqual(added["status"] as? String, "added")
        XCTAssertEqual((added["reference"] as? [String: String])?["value"], a.appendingPathComponent(name).path)
        let otherList = try checkedPayload(call(other, "list_references"))
        XCTAssertEqual(otherList["references"] as? [[String: String]], [])
        let selector = try call(server, "remove_reference", ["kind": "markdown", "value": name, "worktree": b.path])
        XCTAssertEqual(selector["isError"] as? Bool, true)
        XCTAssertEqual(try checkedPayload(selector)["code"] as? String, "invalid_argument")
        let missing = try call(unbound, "list_references")
        XCTAssertEqual(missing["isError"] as? Bool, true)
        XCTAssertEqual(try checkedPayload(missing)["code"] as? String, "unavailable_context")
        aBinding = nil
        let stale = try call(server, "remove_reference", ["kind": "markdown", "value": name])
        XCTAssertEqual(stale["isError"] as? Bool, true)
        XCTAssertEqual(try checkedPayload(stale)["code"] as? String, "unavailable_context")
        XCTAssertEqual(try store.strictReferences(for: workspace, worktreeURL: a).markdownURLs.count, 1)
        XCTAssertTrue(try store.strictReferences(for: workspace, worktreeURL: b).markdownURLs.isEmpty)
    }

    func testRevocationAtSaveBoundaryReturnsUnavailableAndPreservesFile() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("gabCode MCP race \(UUID())", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let context = WorktreeMcpContext(workspaceURL: root.appendingPathComponent("workspace"), worktreeURL: root)
        var live = true
        let suite = "gabCode.mcp-test.\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let file = root.appendingPathComponent("references.json")
        let normal = WorktreeReferenceStore(defaults: defaults, storageFileURL: file)
        _ = try normal.addReference(kind: .issue, value: "https://github.com/acme/repo/issues/1", for: context.workspaceURL, worktreeURL: root)
        let original = try Data(contentsOf: file)
        let racing = WorktreeReferenceStore(defaults: defaults, storageFileURL: file, beforePersist: { live = false })
        let server = WorktreeMcpServer(store: racing, resolveContext: { live ? context : nil })
        _ = try result(server, method: "initialize", params: [
            "protocolVersion": "2025-06-18", "capabilities": [:], "clientInfo": ["name": "swift-test", "version": "1"]
        ])
        _ = server.response(to: Data(#"{"jsonrpc":"2.0","method":"notifications/initialized"}"#.utf8))
        let outcome = try call(server, "add_reference", ["kind": "issue", "value": "https://github.com/acme/repo/issues/2"])
        XCTAssertEqual(outcome["isError"] as? Bool, true)
        XCTAssertEqual(try checkedPayload(outcome)["code"] as? String, "unavailable_context")
        XCTAssertEqual(try Data(contentsOf: file), original)
    }

    private func call(_ server: WorktreeMcpServer, _ name: String, _ arguments: [String: Any] = [:]) throws -> [String: Any] {
        try result(server, method: "tools/call", params: ["name": name, "arguments": arguments])
    }

    private func result(_ server: WorktreeMcpServer, method: String, params: [String: Any] = [:]) throws -> [String: Any] {
        let request = try JSONSerialization.data(withJSONObject: ["jsonrpc": "2.0", "id": 42, "method": method, "params": params])
        let bytes = try XCTUnwrap(server.response(to: request))
        let response = try XCTUnwrap(try JSONSerialization.jsonObject(with: bytes) as? [String: Any])
        XCTAssertEqual(response["jsonrpc"] as? String, "2.0")
        XCTAssertEqual(response["id"] as? Int, 42)
        return try XCTUnwrap(response["result"] as? [String: Any])
    }

    private func checkedPayload(_ result: [String: Any]) throws -> [String: Any] {
        let structured = try XCTUnwrap(result["structuredContent"] as? [String: Any])
        let text = try XCTUnwrap((result["content"] as? [[String: String]])?.first?["text"])
        let fromText = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(text.utf8)) as? [String: Any])
        XCTAssertEqual(fromText as NSDictionary, structured as NSDictionary)
        return structured
    }
}
