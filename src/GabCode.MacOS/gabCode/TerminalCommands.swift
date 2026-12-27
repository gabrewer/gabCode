import Combine
import SwiftUI

@MainActor
final class TerminalCommandRouter: ObservableObject {
    static let shared = TerminalCommandRouter()

    @Published private(set) var isAvailable = false
    private var mutationLockCancellable: AnyCancellable?
    private var focusedPresentationCancellable: AnyCancellable?
    private weak var fallbackPresentation: TerminalWorkspacePresentation?

    private init() {
        focusedPresentationCancellable = WindowWorkspaceRegistry.shared.$focusedPresentation
            .sink { [weak self] presentation in
                self?.observeAvailability(for: presentation)
            }
    }

    func connect(_ presentation: TerminalWorkspacePresentation) {
        fallbackPresentation = presentation
        observeAvailability(for: WindowWorkspaceRegistry.shared.currentFocusedPresentation() ?? presentation)
    }

    private func observeAvailability(for presentation: TerminalWorkspacePresentation?) {
        mutationLockCancellable?.cancel()
        guard let presentation else {
            isAvailable = false
            return
        }
        mutationLockCancellable = presentation.$isMutationLocked
            .map { !$0 }
            .removeDuplicates()
            .sink { [weak self] isAvailable in self?.isAvailable = isAvailable }
    }

    func disconnect(_ presentation: TerminalWorkspacePresentation) {
        guard fallbackPresentation === presentation else {
            return
        }
        fallbackPresentation = nil
        mutationLockCancellable?.cancel()
        mutationLockCancellable = nil
        isAvailable = false
    }

    private var targetPresentation: TerminalWorkspacePresentation? {
        WindowWorkspaceRegistry.shared.currentFocusedPresentation() ?? fallbackPresentation
    }

    func swapTerminals() { targetPresentation?.swapTerminals() }
    func focusTerminal1() { targetPresentation?.focus(.terminal1) }
    func focusTerminal2() { targetPresentation?.focus(.terminal2) }
}

private enum WorkspacePickerKey: FocusedValueKey {
    typealias Value = () -> Void
}

extension FocusedValues {
    var showWorkspacePicker: (() -> Void)? {
        get { self[WorkspacePickerKey.self] }
        set { self[WorkspacePickerKey.self] = newValue }
    }
}

struct TerminalWorkspaceCommands: Commands {
    @FocusedValue(\.showWorkspacePicker) private var showWorkspacePicker
    @Environment(\.openWindow) private var openWindow
    @ObservedObject private var router = TerminalCommandRouter.shared

    var body: some Commands {
        CommandGroup(replacing: .newItem) {
            Button("New Window") { openWindow(id: "main") }
                .keyboardShortcut("n", modifiers: .command)
        }

        CommandGroup(after: .newItem) {
            Button("Open Workspace…") {
                if let showWorkspacePicker {
                    showWorkspacePicker()
                } else {
                    WorkspaceWindowIntentStore.shared.enqueue(.open)
                    openWindow(id: "main")
                }
            }
            .keyboardShortcut("o", modifiers: .command)
            Button("Create Workspace from Project Folder…") {
                route(.create)
            }
        }

        CommandGroup(after: .newItem) {
            Button("MCP Setup…") { openWindow(id: "mcp-setup") }
            Button("Refresh Worktrees") {
                guard let keyWindow = NSApp.keyWindow else { return }
                let windowNumber = (keyWindow.parent ?? keyWindow).windowNumber
                NotificationCenter.default.post(name: .gabCodeRefreshWorktrees, object: nil, userInfo: ["windowNumber": windowNumber])
            }
            .keyboardShortcut("r", modifiers: .command)
        }

        CommandMenu("Terminal") {
            Button("Swap Terminals") { router.swapTerminals() }
                .keyboardShortcut("t", modifiers: [.command, .shift])
                .disabled(!router.isAvailable)
            Divider()
            Button("Focus Terminal 1") { router.focusTerminal1() }
                .keyboardShortcut("1", modifiers: .command)
                .disabled(!router.isAvailable)
            Button("Focus Terminal 2") { router.focusTerminal2() }
                .keyboardShortcut("2", modifiers: .command)
                .disabled(!router.isAvailable)
        }
    }

    private func route(_ action: WorkspaceWindowIntentStore.Action) {
        guard WorkspaceWindowRouting.opensSeparateWindow(
            hasActiveProject: WindowWorkspaceRegistry.shared.currentFocusedPresentation() != nil
        ) else {
            guard let keyWindow = NSApp.keyWindow else {
                WorkspaceWindowIntentStore.shared.enqueue(action)
                openWindow(id: "main")
                return
            }
            let windowNumber = (keyWindow.parent ?? keyWindow).windowNumber
            let notification: Notification.Name = action == .open
                ? .gabCodeOpenWorkspace
                : .gabCodeCreateWorkspace
            NotificationCenter.default.post(
                name: notification,
                object: nil,
                userInfo: ["windowNumber": windowNumber]
            )
            return
        }

        WorkspaceWindowIntentStore.shared.enqueue(action)
        openWindow(id: "main")
    }
}
