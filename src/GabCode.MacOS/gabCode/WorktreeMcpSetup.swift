import AppKit
import SwiftUI

enum WorktreeMcpSetup {
    enum Client { case pi, copilotCLI, claude }

    static func command(for client: Client, executableURL: URL) -> String {
        let executable = "'" + executableURL.path.replacingOccurrences(of: "'", with: "'\\''") + "'"
        switch client {
        case .pi: return "pi mcp add gabcode -- \(executable) --mcp-worktree-references"
        case .copilotCLI: return "copilot mcp add gabcode -- \(executable) --mcp-worktree-references"
        case .claude: return "claude mcp add --scope user --transport stdio gabcode -- \(executable) --mcp-worktree-references"
        }
    }
}

@MainActor
struct WorktreeMcpSetupView: View {
    @Environment(\.dismiss) private var dismiss
    private let executable = Bundle.main.executableURL

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("MCP Setup").font(.title2)
            Text("Run a command once to configure your client. Start the client in the gabCode worktree terminal you want to use, then call list_references to verify. The terminal binding is supplied at launch and is not saved in configuration.")
                .fixedSize(horizontal: false, vertical: true)
            if let executable {
                command("Pi", .pi, executable)
                Text("After an external configuration change, use /reload; /mcp shows connections.").font(.caption)
                command("GitHub Copilot CLI", .copilotCLI, executable)
                command("Claude Code", .claude, executable)
                Text("Copilot CLI command syntax must match your installed version. No client configuration is changed by this window.").font(.caption)
            } else {
                Text("The application executable could not be located.").foregroundStyle(.red)
            }
            HStack { Spacer(); Button("Done") { dismiss() }.keyboardShortcut(.defaultAction) }
        }
        .padding(22)
        .frame(minWidth: 620, idealWidth: 720)
    }

    private func command(_ name: String, _ client: WorktreeMcpSetup.Client, _ executable: URL) -> some View {
        let value = WorktreeMcpSetup.command(for: client, executableURL: executable)
        return VStack(alignment: .leading, spacing: 4) {
            Text(name).font(.headline)
            HStack {
                Text(value).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                    .frame(maxWidth: .infinity, alignment: .leading)
                Button("Copy") {
                    NSPasteboard.general.clearContents()
                    NSPasteboard.general.setString(value, forType: .string)
                }.accessibilityLabel("Copy \(name) MCP setup command")
            }
        }
    }
}
