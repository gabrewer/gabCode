import Foundation
import CoreFoundation
import Darwin

struct WorktreeMcpContext: Equatable {
    let workspaceURL: URL
    let worktreeURL: URL
}

@MainActor
final class WorktreeMcpServer {
    private let store: WorktreeReferenceStore
    private let resolveContext: () -> WorktreeMcpContext?
    private static let maxMessageBytes = 1_048_576
    private var negotiated = false
    private var initialized = false

    init(store: WorktreeReferenceStore, resolveContext: @escaping () -> WorktreeMcpContext?) {
        self.store = store
        self.resolveContext = resolveContext
    }

    /// Read bounded lines from the client. Discard an oversized frame through its newline
    /// without buffering it, and keep stdout exclusively for protocol responses.
    func runStdio(terminalIsLive: () -> Bool = { true }) -> Int32 {
        _ = signal(SIGPIPE, SIG_IGN)
        let flags = fcntl(STDOUT_FILENO, F_GETFL)
        guard flags >= 0, fcntl(STDOUT_FILENO, F_SETFL, flags | O_NONBLOCK) == 0 else { return 1 }
        defer { _ = fcntl(STDOUT_FILENO, F_SETFL, flags) }
        var bytes = [UInt8](repeating: 0, count: 4096)
        var record = Data()
        var oversized = false
        while terminalIsLive() {
            // A client may launch its server in a separate process group. Check the
            // owning terminal even while idle rather than depending on its signals.
            var input = pollfd(fd: STDIN_FILENO, events: Int16(POLLIN), revents: 0)
            let ready = poll(&input, 1, 250)
            if ready == 0 || (ready < 0 && errno == EINTR) { continue }
            guard ready > 0 else { return 1 }
            let count = bytes.withUnsafeMutableBytes { read(STDIN_FILENO, $0.baseAddress, $0.count) }
            if count == 0 { return 0 }
            if count < 0 {
                if errno == EINTR { continue }
                return 1
            }
            for byte in bytes.prefix(count) {
                if byte == 10 {
                    let answer = oversized ? Data(#"{"jsonrpc":"2.0","id":null,"error":{"code":-32600,"message":"Message too large"}}"#.utf8) : response(to: record)
                    if var answer {
                        answer.append(10)
                        guard Self.writeResponse(answer, terminalIsLive: terminalIsLive) else { return 1 }
                    }
                    record.removeAll(keepingCapacity: true)
                    oversized = false
                } else if !oversized {
                    if record.count == Self.maxMessageBytes { oversized = true }
                    else { record.append(byte) }
                }
            }
        }
        return 0
    }

    private static func writeResponse(_ data: Data, terminalIsLive: () -> Bool) -> Bool {
        let deadline = DispatchTime.now() + .seconds(2)
        return data.withUnsafeBytes { buffer in
            guard let base = buffer.baseAddress else { return true }
            var offset = 0
            while offset < buffer.count {
                guard terminalIsLive(), DispatchTime.now() < deadline else { return false }
                let count = write(STDOUT_FILENO, base.advanced(by: offset), buffer.count - offset)
                if count > 0 { offset += count; continue }
                if count < 0 && errno == EINTR { continue }
                guard count < 0, errno == EAGAIN || errno == EWOULDBLOCK else { return false }
                var output = pollfd(fd: STDOUT_FILENO, events: Int16(POLLOUT), revents: 0)
                let ready = poll(&output, 1, 100)
                if ready < 0 && errno != EINTR { return false }
            }
            return true
        }
    }

    // One bounded NDJSON record (without or with its terminating newline).
    func response(to data: Data) -> Data? {
        func encode(_ object: [String: Any]) -> Data? {
            try? JSONSerialization.data(withJSONObject: object, options: [.sortedKeys])
        }
        func error(_ id: Any, _ code: Int, _ message: String) -> Data? {
            encode(["jsonrpc": "2.0", "id": id, "error": ["code": code, "message": message]])
        }
        guard data.count <= Self.maxMessageBytes else { return error(NSNull(), -32600, "Message too large") }
        guard let object = try? JSONSerialization.jsonObject(with: data), let request = object as? [String: Any] else {
            return error(NSNull(), -32700, "Parse error")
        }
        let id = request["id"]
        guard request["jsonrpc"] as? String == "2.0", let method = request["method"] as? String,
              id == nil || id is NSNull || id is String || (id is NSNumber && CFGetTypeID(id as CFTypeRef) != CFBooleanGetTypeID()) else {
            return error(NSNull(), -32600, "Invalid request")
        }
        guard let id else {
            if method == "notifications/initialized", negotiated { initialized = true }
            return nil
        }
        guard request["params"] == nil || request["params"] is [String: Any] else { return error(id, -32602, "Invalid params") }
        let params = request["params"] as? [String: Any] ?? [:]
        let result: [String: Any]
        switch method {
        case "initialize":
            guard !negotiated, let requested = params["protocolVersion"] as? String, !requested.isEmpty,
                  params["capabilities"] is [String: Any], let client = params["clientInfo"] as? [String: Any],
                  client["name"] is String, client["version"] is String else { return error(id, -32602, "Invalid initialization") }
            let supported = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"]
            negotiated = true
            result = ["protocolVersion": supported.contains(requested) ? requested : supported[0],
                      "capabilities": ["tools": [:]], "serverInfo": ["name": "gabCode", "version": Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "1.0"]]
        case "ping":
            result = [:]
        case "tools/list":
            guard initialized else { return error(id, -32002, "Initialize the MCP session first") }
            let empty: [String: Any] = ["type": "object", "properties": [:], "additionalProperties": false]
            let mutation: [String: Any] = ["type": "object", "properties": ["kind": ["type": "string", "enum": ["markdown", "issue"]], "value": ["type": "string", "minLength": 1]], "required": ["kind", "value"], "additionalProperties": false]
            result = ["tools": [["name": "list_references", "description": "List references for this terminal's worktree.", "inputSchema": empty], ["name": "add_reference", "description": "Attach a reference.", "inputSchema": mutation], ["name": "remove_reference", "description": "Detach a reference.", "inputSchema": mutation]]]
        case "tools/call":
            guard initialized else { return error(id, -32002, "Initialize the MCP session first") }
            guard let name = params["name"] as? String else { return error(id, -32602, "Missing tool name") }
            guard ["list_references", "add_reference", "remove_reference"].contains(name) else { return error(id, -32602, "Unknown tool") }
            let payload: [String: Any]
            let args = params["arguments"] as? [String: Any]
            if params["arguments"] != nil && args == nil {
                payload = failure("invalid_argument", "Arguments must be an object.")
            } else {
                payload = handle(name, args ?? [:])
            }
            guard let textData = encode(payload), let text = String(data: textData, encoding: .utf8) else { return error(id, -32603, "Internal error") }
            var toolResult: [String: Any] = ["structuredContent": payload, "content": [["type": "text", "text": text]]]
            if payload["code"] != nil { toolResult["isError"] = true }
            result = toolResult
        default:
            return error(id, -32601, "Method not found")
        }
        return encode(["jsonrpc": "2.0", "id": id, "result": result])
    }

    private func failure(_ code: String, _ message: String) -> [String: Any] {
        ["code": code, "message": message]
    }

    private func handle(_ name: String, _ args: [String: Any]) -> [String: Any] {
        let keys = Set(args.keys)
        guard (name == "list_references" && keys.isEmpty) || (name != "list_references" && keys == Set(["kind", "value"]) && (args["kind"] as? String).map { ["markdown", "issue"].contains($0) } == true && (args["value"] as? String).map { !$0.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty } == true) else {
            return failure("invalid_argument", "Provide only the required kind and nonempty value; worktree selectors are not accepted.")
        }
        guard let context = resolveContext(), context.workspaceURL.isFileURL, context.worktreeURL.isFileURL,
              (try? context.worktreeURL.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true else {
            return failure("unavailable_context", "Start the client in an active gabCode worktree terminal.")
        }
        let contextStillValid = { self.resolveContext() == context }
        do {
            if name == "list_references" {
                let refs = try store.strictReferences(for: context.workspaceURL, worktreeURL: context.worktreeURL, isContextValid: contextStillValid)
                return ["references": refs.markdownURLs.map { ["kind": "markdown", "value": $0.path] } + refs.issues.map { ["kind": "issue", "value": $0.url.absoluteString] }]
            }
            let kindString = args["kind"] as! String
            let kind: WorktreeReferenceKind = kindString == "markdown" ? .markdown : .issue
            let raw = args["value"] as! String
            guard !raw.utf8.contains(0) else { return failure("invalid_reference", "Reference values cannot contain NUL characters.") }
            let value: String
            if kindString == "markdown" {
                value = raw.hasPrefix("/") ? URL(fileURLWithPath: raw).standardizedFileURL.path : context.worktreeURL.appendingPathComponent(raw).standardizedFileURL.path
            } else {
                value = raw
            }
            let status = try name == "add_reference"
                ? store.addReference(kind: kind, value: value, for: context.workspaceURL, worktreeURL: context.worktreeURL, isContextValid: contextStillValid)
                : store.removeReference(kind: kind, value: value, for: context.workspaceURL, worktreeURL: context.worktreeURL, isContextValid: contextStillValid)
            let statusString: String
            switch status {
            case .added: statusString = "added"
            case .alreadyAttached: statusString = "already_attached"
            case .removed: statusString = "removed"
            case .notAttached: statusString = "not_attached"
            }
            let normalized = kindString == "issue" ? (GitHubIssueReference(urlString: value)?.url.absoluteString ?? value) : value
            return ["status": statusString, "reference": ["kind": kindString, "value": normalized]]
        } catch WorktreeReferenceStoreError.unavailableContext {
            return failure("unavailable_context", "The terminal or its Git worktree is no longer available. Open a new gabCode terminal.")
        } catch WorktreeReferenceStoreError.invalidReference {
            return failure("invalid_reference", "Provide an existing Markdown file or a valid GitHub issue URL.")
        } catch {
            return failure("storage_failure", "Unable to read or save references; check local storage permissions.")
        }
    }
}
