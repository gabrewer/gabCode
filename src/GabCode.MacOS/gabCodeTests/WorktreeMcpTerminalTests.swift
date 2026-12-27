import Foundation
@testable import gabCode
import XCTest

/// Runs the built application via real stdio from retained SwiftTerm PTYs. The
/// disposable client controls wire calls deterministically without a model or account.
@MainActor
final class WorktreeMcpTerminalTests: XCTestCase {
    func testStdioTracksOriginalRegisteredWorktreeUntilClose() async throws {
        #if !DEBUG
        throw XCTSkip("File and binding isolation are available in the Debug test host only")
        #else
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("gabCode-MCP-\(UUID())", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }
        let repository = root.appendingPathComponent("repo", isDirectory: true)
        let a = root.appendingPathComponent("tree A", isDirectory: true)
        let b = root.appendingPathComponent("tree B", isDirectory: true)
        let workspace = root.appendingPathComponent("test.gabcode-workspace")
        let binary = try XCTUnwrap(Bundle.main.executableURL)
        try git(["init", "-q", repository.path], in: root)
        try git(["-c", "user.name=Test", "-c", "user.email=test@example.invalid", "commit", "-q", "--allow-empty", "-m", "base"], in: repository)
        try git(["worktree", "add", "-q", "-b", "a", a.path], in: repository)
        try git(["worktree", "add", "-q", "-b", "b", b.path], in: repository)
        for path in [a, b] { try Data("# unchanged".utf8).write(to: path.appendingPathComponent("a.md")) }
        let driver = root.appendingPathComponent("driver.py")
        try Self.driver.write(to: driver, atomically: true, encoding: .utf8)
        let env = ["SHELL": "/bin/sh", "GABCODE_UI_TEST_MCP_DIRECTORY": root.path]
        let registry = WorkspaceTerminalRegistry(environment: env)
        do {
            let startedA = await registry.ensureStarted(for: a, bindingWorkspace: workspace)
            let aPresentation = try XCTUnwrap(startedA)
            let aTerminal = aPresentation.workspace.terminal1
            let aPeer = try await launch("A", from: aTerminal, driver: driver, executable: binary, root: root)
            let aList = try await aPeer.call("list_references")
            XCTAssertEqual(aList["references"] as? [[String: String]], [])
            let bPresentation = await registry.ensureStarted(for: b, bindingWorkspace: workspace)
            let bTerminal = try XCTUnwrap(bPresentation?.workspace.terminal1)
            let bPeer = try await launch("B", from: bTerminal, driver: driver, executable: binary, root: root)
            let cd = root.appendingPathComponent("changed-directory")
            try aTerminal.send("cd \(quote(b.path)) && [ . -ef \(quote(b.path)) ] && printf B > \(quote(cd.path))\n")
            try await waitForFile(cd)
            XCTAssertEqual(try String(contentsOf: cd, encoding: .utf8), "B")

            let aAdd = try await aPeer.call("add_reference", ["kind": "markdown", "value": "a.md"])
            XCTAssertEqual(aAdd["status"] as? String, "added")
            XCTAssertEqual((aAdd["reference"] as? [String: String])?["value"], a.appendingPathComponent("a.md").path)
            let bList = try await bPeer.call("list_references")
            XCTAssertEqual(bList["references"] as? [[String: String]], [])
            let bAdd = try await bPeer.call("add_reference", ["kind": "markdown", "value": "a.md"])
            XCTAssertEqual(bAdd["status"] as? String, "added")
            XCTAssertEqual((bAdd["reference"] as? [String: String])?["value"], b.appendingPathComponent("a.md").path)
            let bRemove = try await bPeer.call("remove_reference", ["kind": "markdown", "value": "a.md"])
            XCTAssertEqual(bRemove["status"] as? String, "removed")

            let freshA = try await launch("A-fresh", from: aTerminal, driver: driver, executable: binary, root: root)
            let freshList = try await freshA.call("list_references")
            XCTAssertEqual((freshList["references"] as? [[String: String]])?.map { $0["value"] }, [a.appendingPathComponent("a.md").path])
            let missing = try await launch("unbound", from: aTerminal, driver: driver, executable: binary, root: root,
                                           prefix: "(unset \(WorktreeMcpBinding.environmentKey); ")
            let missingResult = try await missing.call("add_reference", ["kind": "markdown", "value": "a.md"], error: true)
            XCTAssertEqual(missingResult["code"] as? String, "unavailable_context")
            let copied = root.appendingPathComponent("A/token")
            let foreign = try await launch("foreign", from: bTerminal, driver: driver, executable: binary, root: root,
                                           prefix: "(read -r \(WorktreeMcpBinding.environmentKey) < \(quote(copied.path)); export \(WorktreeMcpBinding.environmentKey); ")
            let foreignResult = try await foreign.call("list_references", error: true)
            XCTAssertEqual(foreignResult["code"] as? String, "unavailable_context")
            let aRemove = try await aPeer.call("remove_reference", ["kind": "markdown", "value": "a.md"])
            XCTAssertEqual(aRemove["status"] as? String, "removed")
            try git(["worktree", "remove", "--force", a.path], in: repository)
            try git(["worktree", "add", "-q", a.path, "a"], in: repository)
            try Data("# replacement".utf8).write(to: a.appendingPathComponent("a.md"))
            XCTAssertNotEqual(try aPeer.pid(), try freshA.pid())
            XCTAssertEqual(kill(try aPeer.pid(), 0), 0, "Original server must still be alive for the stale test")
            let stale = try await aPeer.call("add_reference", ["kind": "markdown", "value": "a.md"], error: true)
            XCTAssertEqual(stale["code"] as? String, "unavailable_context")
            let staleRead = try await freshA.call("list_references", error: true)
            XCTAssertEqual(staleRead["code"] as? String, "unavailable_context")
            let final = try await bPeer.call("list_references")
            XCTAssertEqual(final["references"] as? [[String: String]], [])
            let store = WorktreeReferenceStore(defaults: try XCTUnwrap(UserDefaults(suiteName: "gabCode.McpTest.\(root.lastPathComponent)")), storageFileURL: root.appendingPathComponent("references.json"))
            XCTAssertEqual(try store.strictReferences(for: workspace, worktreeURL: a), .empty)
            XCTAssertEqual(try store.strictReferences(for: workspace, worktreeURL: b), .empty)
            XCTAssertEqual(try Data(contentsOf: b.appendingPathComponent("a.md")), Data("# unchanged".utf8))
            let oldPIDs = try [aPeer, bPeer, freshA, missing, foreign].map { try $0.pid() }
            await registry.stopAll(gracePeriod: .seconds(1))
            for pid in oldPIDs {
                for _ in 0..<100 {
                    if kill(pid, 0) == -1 { break }
                    try await Task.sleep(for: .milliseconds(20))
                }
                XCTAssertEqual(kill(pid, 0), -1, "Server survived its terminal close")
            }
            let receiptNames = try FileManager.default.contentsOfDirectory(atPath: root.appendingPathComponent("bindings").path)
            XCTAssertTrue(receiptNames.isEmpty, "Terminal close retained receipts")
            let new = TerminalSession(workingDirectory: a, bindingWorkspace: workspace, environment: env)
            do {
                try await new.start()
                let restarted = try await launch("restart", from: new, driver: driver, executable: binary, root: root)
                let newList = try await restarted.call("list_references")
                XCTAssertEqual(newList["references"] as? [[String: String]], [])
                let token = try String(contentsOf: root.appendingPathComponent("restart/token"), encoding: .utf8)
                    .trimmingCharacters(in: .newlines)
                XCTAssertNotNil(UUID(uuidString: token))
                try FileManager.default.removeItem(at: root.appendingPathComponent("bindings/\(token).json"))
                let revoked = try await restarted.call("add_reference", ["kind": "markdown", "value": "a.md"], error: true)
                XCTAssertEqual(revoked["code"] as? String, "unavailable_context")
                XCTAssertEqual(try store.strictReferences(for: workspace, worktreeURL: a), .empty)
            } catch {
                _ = await new.stop(gracePeriod: .seconds(1))
                throw error
            }
            _ = await new.stop(gracePeriod: .seconds(1))
        } catch {
            await registry.stopAll(gracePeriod: .seconds(1))
            throw error
        }
        #endif
    }

    private func launch(_ name: String, from terminal: TerminalSession, driver: URL, executable: URL, root: URL, prefix: String = "(") async throws -> Peer {
        let dir = root.appendingPathComponent(name, isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let command = "\(prefix)/usr/bin/python3 \(quote(driver.path)) \(quote(executable.path)) \(quote(dir.path))) > \(quote(dir.appendingPathComponent("diagnostic").path)) 2>&1 &\n"
        try terminal.send(command)
        try await waitForFile(dir.appendingPathComponent("pid"))
        return Peer(directory: dir)
    }

    private func git(_ args: [String], in root: URL) throws {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/git")
        p.arguments = ["-c", "core.hooksPath=/dev/null"] + args
        p.currentDirectoryURL = root
        p.environment = ["PATH": "/usr/bin:/bin", "HOME": root.path, "GIT_CONFIG_NOSYSTEM": "1"]
        try p.run()
        p.waitUntilExit()
        XCTAssertEqual(p.terminationStatus, 0, "git \(args)")
        if p.terminationStatus != 0 { throw CocoaError(.fileReadUnknown) }
    }

    private func quote(_ path: String) -> String { "'" + path.replacingOccurrences(of: "'", with: "'\\''") + "'" }

    private func waitForFile(_ url: URL) async throws {
        try await Peer.waitForFile(url)
    }

    private final class Peer {
        let directory: URL
        var sequence = 0
        init(directory: URL) { self.directory = directory }
        func call(_ name: String, _ args: [String: String] = [:], error: Bool = false) async throws -> [String: Any] {
            sequence += 1
            let request = directory.appendingPathComponent("in-\(sequence)")
            try JSONSerialization.data(withJSONObject: ["name": name, "arguments": args]).write(to: request, options: .atomic)
            let output = directory.appendingPathComponent("out-\(sequence)")
            try await Self.waitForFile(output)
            let response = try XCTUnwrap(try JSONSerialization.jsonObject(with: Data(contentsOf: output)) as? [String: Any])
            let result = try XCTUnwrap(response["result"] as? [String: Any], "\(response)")
            XCTAssertEqual(result["isError"] as? Bool ?? false, error, "\(response)")
            return try XCTUnwrap(result["structuredContent"] as? [String: Any])
        }
        func pid() throws -> pid_t {
            try XCTUnwrap(pid_t(String(contentsOf: directory.appendingPathComponent("pid"), encoding: .utf8)))
        }
        static func waitForFile(_ url: URL) async throws {
            for _ in 0..<250 {
                if FileManager.default.fileExists(atPath: url.path) { return }
                try await Task.sleep(for: .milliseconds(40))
            }
            let log = (try? String(contentsOf: url.deletingLastPathComponent().appendingPathComponent("diagnostic"), encoding: .utf8)) ?? ""
            throw NSError(domain: "Timed out waiting for \(url.lastPathComponent): \(log)", code: 1)
        }
    }

    private static let driver = #"""
import json, os, pathlib, subprocess, sys, time
binary, directory = sys.argv[1:]
root = pathlib.Path(directory)
server = subprocess.Popen([binary, '--mcp-worktree-references'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, start_new_session=True)
def send(obj):
    print(json.dumps({'jsonrpc':'2.0', **obj}), file=server.stdin, flush=True)
def receive():
    return json.loads(server.stdout.readline())
def save(name, value):
    temp = root / 'write.tmp'
    temp.write_text(value)
    temp.replace(root / name)
try:
    send({'id':0,'method':'initialize','params':{'protocolVersion':'2025-06-18','capabilities':{},'clientInfo':{'name':'xctest','version':'1'}}})
    assert receive()['result']['protocolVersion']=='2025-06-18'
    send({'method':'notifications/initialized'})
    save('token', os.environ.get('GABCODE_WORKTREE_MCP_BINDING','')+'\n')
    save('pid', str(server.pid))
    deadline = time.monotonic() + 30
    i = 1
    while time.monotonic() < deadline:
        next_request = root / ('in-'+str(i))
        if not next_request.is_file():
            time.sleep(.02)
            continue
        send({'id':i,'method':'tools/call','params':json.loads(next_request.read_text())})
        save('out-'+str(i), json.dumps(receive()))
        i += 1
finally:
    server.stdin.close()
    try: server.wait(timeout=2)
    except subprocess.TimeoutExpired: server.kill(); server.wait()
"""#
}
