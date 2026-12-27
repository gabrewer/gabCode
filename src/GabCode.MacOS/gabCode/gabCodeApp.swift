//
//  gabCodeApp.swift
//  gabCode
//
//  Created by Gregory Brewer on 7/28/26.
//

import SwiftUI

@main
struct GabCodeMain {
    @MainActor static func main() {
        if CommandLine.arguments.dropFirst().first == "--mcp-worktree-references" {
            guard CommandLine.arguments.count == 2 else { exit(64) }
            let environment = ProcessInfo.processInfo.environment
            let store: WorktreeReferenceStore
            if let root = WorktreeMcpBinding.testRoot(environment),
               let defaults = UserDefaults(suiteName: "gabCode.McpTest.\(root.lastPathComponent)") {
                store = WorktreeReferenceStore(defaults: defaults, storageFileURL: root.appendingPathComponent("references.json"))
            } else {
                store = WorktreeReferenceStore()
            }
            let binding = WorktreeMcpBinding.connection(environment: environment)
            let server = WorktreeMcpServer(store: store, resolveContext: binding.resolve)
            exit(server.runStdio(terminalIsLive: binding.live))
        }
        gabCodeApp.main()
    }
}

struct gabCodeApp: App {
    @NSApplicationDelegateAdaptor(GabCodeAppDelegate.self) private var appDelegate
    @StateObject private var fontPreference: TerminalFontPreferenceStore

    init() {
        // Acquire the process-lifetime presence before any window or launch intent is routed.
        _ = MacOSInstancePresence.shared
        _fontPreference = StateObject(
            wrappedValue: TerminalFontPreferenceStore(defaults: Self.fontPreferenceDefaults())
        )
    }

    var body: some Scene {
        WindowGroup("gabCode", id: "main") {
            ContentView()
                .environmentObject(fontPreference)
        }
        .defaultSize(width: WorkspaceWindowLayout.defaultWidth, height: WorkspaceWindowLayout.defaultHeight)
        .commands {
            TerminalWorkspaceCommands()
        }

        Window("MCP Setup", id: "mcp-setup") {
            WorktreeMcpSetupView()
        }

        Settings {
            TerminalSettingsView()
                .environmentObject(fontPreference)
        }
    }

    private static func fontPreferenceDefaults(
        environment: [String: String] = ProcessInfo.processInfo.environment
    ) -> UserDefaults {
        #if DEBUG
        if
            let suiteName = environment["GABCODE_UI_TEST_PREFERENCE_SUITE"],
            !suiteName.isEmpty,
            let isolatedDefaults = UserDefaults(suiteName: suiteName)
        {
            return isolatedDefaults
        }
        #endif
        return .standard
    }
}
