import AppKit
import SwiftUI

extension Notification.Name {
    static let gabCodeOpenWorkspace = Notification.Name("gabCode.openWorkspace")
    static let gabCodeCreateWorkspace = Notification.Name("gabCode.createWorkspace")
    static let gabCodeRefreshWorktrees = Notification.Name("gabCode.refreshWorktrees")
    static let gabCodeReferencesChanged = Notification.Name("gabCode.referencesChanged")
}

@MainActor
final class WorkspaceWindowIntentStore {
    enum Action { case open, create }
    enum Intent { case openPanel, open(URL), create }

    static let shared = WorkspaceWindowIntentStore()
    private var pendingIntents: [Intent] = []

    func enqueue(_ action: Action) {
        switch action {
        case .open: pendingIntents.append(.openPanel)
        case .create: pendingIntents.append(.create)
        }
    }

    func enqueueOpen(_ url: URL) {
        pendingIntents.append(.open(url.standardizedFileURL))
    }

    func take() -> Intent? {
        guard !pendingIntents.isEmpty else { return nil }
        return pendingIntents.removeFirst()
    }
}

@MainActor
struct WorkspaceProjectView: View {
    @ObservedObject var controller: WorkspaceProjectController
    @EnvironmentObject private var fontPreference: TerminalFontPreferenceStore
    @Environment(\.openWindow) private var openWindow
    @State private var hasExplicitOpen = false
    @State private var isPresentingPanel = false
    @State private var windowNumber: Int?
    @State private var selectedWorktreePath: URL?
    @State private var closedWorktreePaths: Set<URL> = []
    @State private var deletingWorktreePaths: Set<URL> = []
    private struct IssueAssignmentPresentation: Identifiable {
        let workspace: URL
        let path: URL
        var id: String { "\(workspace.standardizedFileURL.path)|\(path.standardizedFileURL.path)" }
    }

    @State private var issueAssignmentPresentation: IssueAssignmentPresentation?
    @State private var referenceRevision = 0
    private struct WorktreeCreationPresentation: Identifiable {
        let id = UUID()
        let base: WorktreeCreationBase
        let selectedBranch: String?
    }

    @State private var creationPresentation: WorktreeCreationPresentation?
    @StateObject private var terminalRegistry = WorkspaceTerminalRegistry()
    @StateObject private var review = WorktreeChangeReviewCoordinator()
    @StateObject private var docking = DockPanelHost()

    var body: some View {
        Group {
            if controller.state == .ready, let descriptor = controller.activeDescriptor {
                GeometryReader { geometry in
                VStack(spacing: 0) {
                    HStack(spacing: 0) {
                    dockEdge(.left, availableWidth: geometry.size.width)
                    VStack(spacing: 0) {
                        if let fallbackNotice = controller.fallbackNotice {
                            Text(fallbackNotice)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding(8)
                                .background(.blue.opacity(0.12))
                                .accessibilityLabel(fallbackNotice)
                                .accessibilityAddTraits(.isStaticText)
                                .accessibilityIdentifier("workspace-fallback-notice")
                                .background(FallbackAnnouncementBridge(notice: fallbackNotice))
                        }
                        if let selectedWorktreePath, controller.orphanedWorktreePaths.contains(selectedWorktreePath.standardizedFileURL) {
                            Text("Orphaned terminal — Git worktree unavailable")
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding(8)
                                .background(.yellow.opacity(0.2))
                                .accessibilityLabel("Orphaned terminal. Git worktree unavailable.")
                        }
                        let activePath = selectedWorktreePath ?? descriptor.resolvedFolder
                        if isRecognizedWorktree(activePath), let workspace = controller.activeDescriptorURL {
                            ObservedWorktreeReferencesBar(
                                store: referenceStore, workspace: workspace, worktree: activePath,
                                onChooseMarkdown: { chooseMarkdown(for: activePath, workspace: workspace) },
                                onAddIssue: { presentIssueAssignment(for: activePath, workspace: workspace) },
                                onCommand: { performReferenceCommand($0, for: activePath, workspace: workspace) }
                            )
                            .id([workspace, activePath])
                        } else {
                            Text("References unavailable — Git no longer recognizes this worktree.")
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding(10)
                                .accessibilityLabel("References unavailable. Git no longer recognizes this worktree.")
                        }
                        if closedWorktreePaths.contains(activePath.standardizedFileURL) {
                            closedWorkspaceSurface(for: activePath)
                        } else {
                            WorkspaceTerminalStackView(
                                registry: terminalRegistry,
                                selectedPath: activePath,
                                bindingWorkspace: isRecognizedWorktree(activePath) ? controller.activeDescriptorURL : nil
                            )
                        }
                    }
                    dockEdge(.right, availableWidth: geometry.size.width)
                    }
                    dockEdge(.bottom, availableWidth: geometry.size.width)
                }
                }
                .background { floatingDockPanels }
                .overlay { dockPreview }
                .onReceive(NotificationCenter.default.publisher(for: NSApplication.didResignActiveNotification)) { _ in
                    docking.cancelDrag()
                }
                .onAppear {
                    if let number = windowNumber, let owner = NSApp.window(withWindowNumber: number),
                       let workspace = controller.activeDescriptorURL {
                        docking.configure(owner: owner, workspace: workspace, defaults: controller.preference.defaults)
                    }
                    selectedWorktreePath = descriptor.resolvedFolder
                    configureReview(for: descriptor.resolvedFolder)
                }
                .onChange(of: selectedWorktreePath) { previousPath, path in
                    if let previousPath,
                       previousPath.standardizedFileURL != path?.standardizedFileURL {
                        closedWorktreePaths.remove(previousPath.standardizedFileURL)
                        terminalRegistry.existingPresentation(for: previousPath)?.closeReviewDocument(restoreFocus: false)
                    }
                    if let path {
                        configureReview(for: path)
                        controller.persistSelectedWorktree(path: path)
                        if !closedWorktreePaths.contains(path.standardizedFileURL) {
                            presentation(for: path).focusMainTerminal()
                        }
                    }
                }
                .onChange(of: controller.requestedSelectionPath) { _, path in
                    if let path { selectedWorktreePath = path }
                }
                .onChange(of: controller.activeDescriptor) { _, next in
                    review.deactivate()
                    if let next {
                        selectedWorktreePath = next.resolvedFolder
                        configureReview(for: next.resolvedFolder)
                    }
                }
                .onDisappear { review.deactivate() }
                .background(WindowTitleBridge(title: selectedWorktreePath.map { "\(controller.activeDescriptor?.name ?? "gabCode") — \($0.lastPathComponent) — gabCode" } ?? controller.windowTitle))
                .background(WindowCloseInterceptor(
                    registry: terminalRegistry,
                    selectedPath: selectedWorktreePath
                ))
            } else {
                emptyOrRecoverySurface
            }
        }
        .sheet(item: $issueAssignmentPresentation) { presentation in
            GitHubIssueEntrySheet { issue in
                guard isActiveRecognizedWorktree(workspace: presentation.workspace, path: presentation.path) else { return false }
                do {
                    _ = try referenceStore.addReference(kind: .issue, value: issue.url.absoluteString, for: presentation.workspace, worktreeURL: presentation.path)
                    referencesDidChange()
                    return true
                } catch { return false }
            }
        }
        .sheet(item: $creationPresentation) { presentation in
            WorktreeCreationSheet(
                controller: controller,
                base: presentation.base,
                selectedWorktreeBranch: presentation.selectedBranch,
                isPresented: Binding(
                    get: { creationPresentation != nil },
                    set: { if !$0 { creationPresentation = nil } }
                )
            )
        }
        .frame(
            minWidth: WorkspaceWindowLayout.minimumWidth,
            minHeight: WorkspaceWindowLayout.minimumHeight
        )
        .background(WindowMinimumSizeBridge())
        .background(WindowIdentityReader { number in
            windowNumber = number
        })
        .focusedSceneValue(\.showWorkspacePicker, chooseWorkspace)
        .onOpenURL { url in
            guard url.isFileURL, url.pathExtension.caseInsensitiveCompare("gabcode-workspace") == .orderedSame else { return }
            routeExternalWorkspace(url)
        }
        .onReceive(NotificationCenter.default.publisher(for: .gabCodeOpenWorkspace)) { notification in
            guard handles(notification) else { return }
            if let url = notification.userInfo?["workspaceURL"] as? URL {
                routeExternalWorkspace(url)
            } else {
                chooseWorkspace()
            }
        }
        .onReceive(NotificationCenter.default.publisher(for: .gabCodeCreateWorkspace)) { notification in
            guard handles(notification) else { return }
            chooseProjectFolderAndCreateWorkspace()
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.willCloseNotification)) { notification in
            guard let window = notification.object as? NSWindow, window.windowNumber == windowNumber else { return }
            docking.ownerClosed()
            controller.cancelOwnedWorkForWindowClose()
            review.deactivate()
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in
            docking.ownerClosed()
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didChangeScreenParametersNotification)) { _ in
            docking.screensChanged()
        }
        .onReceive(NotificationCenter.default.publisher(for: NSWindow.didBecomeKeyNotification)) { notification in
            guard let window = notification.object as? NSWindow, window.windowNumber == windowNumber else { return }
            review.requestRefresh()
        }
        .onReceive(NotificationCenter.default.publisher(for: .gabCodeRefreshWorktrees)) { notification in
            guard handles(notification), !hasConflictingWorkspaceOperation else { return }
            Task { await refreshWorktreesAndCleanupReferences() }
        }
        .onChange(of: windowNumber, initial: true) { previous, number in
            if let number, let owner = NSApp.window(withWindowNumber: number),
               controller.state == .ready, let workspace = controller.activeDescriptorURL {
                docking.configure(owner: owner, workspace: workspace, defaults: controller.preference.defaults)
            }
            guard previous == nil, number != nil else { return }
            let isFirstWindow = ProcessWindowStartupClaims.shared.claimFirstWindow()
            if let intent = WorkspaceWindowIntentStore.shared.take() {
                switch intent {
                case .openPanel: chooseWorkspace()
                case let .open(url): Task { _ = await controller.openWorkspace(at: url) }
                case .create: chooseProjectFolderAndCreateWorkspace()
                }
                return
            }
            guard controller.state == .empty, controller.activeDescriptor == nil else { return }
            switch MacOSInstancePresence.shared {
            case let .success(presence) where InstanceStartupPolicy.action(
                hasExplicitWorkspace: false,
                ownsPresence: presence.ownsPresence,
                isFirstWindow: isFirstWindow
            ) == .restoreRemembered:
                Task {
                    guard !hasExplicitOpen else { return }
                    _ = await controller.reopenRememberedWorkspace()
                }
            case let .failure(error):
                controller.showStartupRecovery(.instancePresenceUnavailable(error.localizedDescription))
            default:
                break
            }
        }
    }

    @ViewBuilder
    private func dockEdge(_ edge: DockPanelEdge, availableWidth: CGFloat) -> some View {
        let panels = DockPanelID.allCases.filter { docking.state($0).edge == edge }
        if !panels.isEmpty {
            let size = CGFloat(panels.map { edge == .bottom ? (docking.state($0).bottomSize ?? docking.state($0).size) : docking.state($0).size }.max() ?? 240)
            if edge == .bottom {
                HStack(spacing: 1) {
                    ForEach(panels, id: \.self) { dockedPanelOrTab($0) }
                }.frame(height: panels.contains(where: { docking.isPanelVisible($0) }) ? min(175, max(155, size * 0.65)) : 30)
            } else {
                let opposite: DockPanelEdge = edge == .left ? .right : .left
                let others = DockPanelID.allCases.filter { docking.state($0).edge == opposite }
                let otherVisible = others.contains { docking.isPanelVisible($0) }
                let otherWidth = others.isEmpty ? CGFloat(0) : otherVisible ? max(others.map(\.minimumWidth).max() ?? 0, CGFloat(others.map { docking.state($0).size }.max() ?? 0)) + 6 : 150
                let minOwn = panels.map(\.minimumWidth).max() ?? 190
                let visible = panels.contains { docking.isPanelVisible($0) }
                let otherMin = others.isEmpty ? CGFloat(0) : otherVisible ? (others.map(\.minimumWidth).max() ?? 0) : 150
                let allocated = WorkspaceWindowLayout.sideColumnWidths(leftRequested: size, rightRequested: max(0, otherWidth - (otherVisible ? 6 : 0)), leftMinimum: minOwn, rightMinimum: otherMin, availableWidth: availableWidth)
                let actual = allocated.left
                let maximum = WorkspaceWindowLayout.sideColumnWidth(requested: .greatestFiniteMagnitude, ownMinimum: minOwn, otherWidth: allocated.right + (otherVisible ? 6 : 0), availableWidth: availableWidth - 6)
                let resizeWidth: (DockPanelID, CGFloat) -> Void = { panel, delta in
                    docking.resize(panel, by: delta, renderedWidth: actual, maximum: maximum, oppositeWidth: otherVisible ? allocated.right : nil)
                }
                HStack(spacing: 0) {
                    if edge == .right && visible { sideDivider(edge, width: actual, minimum: minOwn, maximum: maximum, opposite: otherVisible ? allocated.right : 0) }
                    if panels.count == 2 {
                        sideStack(top: panels[0], bottom: panels[1], resizeWidth: resizeWidth)
                            .frame(width: visible ? actual : 150).clipped()
                    } else {
                        VStack(spacing: 1) {
                            ForEach(panels, id: \.self) { panel in
                                dockedPanelOrTab(panel, resize: { resizeWidth(panel, $0) })
                            }
                        }.frame(width: visible ? actual : 150).clipped()
                    }
                    if edge == .left && visible { sideDivider(edge, width: actual, minimum: minOwn, maximum: maximum, opposite: otherVisible ? allocated.right : 0) }
                }
            }
        }
    }

    private func sideDivider(_ edge: DockPanelEdge, width: CGFloat, minimum: CGFloat, maximum: CGFloat, opposite: CGFloat) -> some View {
        DockSideDivider(manager: docking, edge: edge, width: width, minimum: minimum, maximum: maximum, oppositeWidth: opposite)
            .frame(width: 6)
            .background(Color(nsColor: .separatorColor).opacity(0.15))
    }

    private func sideStack(top: DockPanelID, bottom: DockPanelID, resizeWidth: @escaping (DockPanelID, CGFloat) -> Void) -> some View {
        GeometryReader { geometry in
            let topVisible = docking.isPanelVisible(top)
            let bottomVisible = docking.isPanelVisible(bottom)
            let both = topVisible && bottomVisible
            let dividerHeight: CGFloat = 6
            let available = max(0, geometry.size.height - (both ? dividerHeight : 0))
            let minimum = min(120, available / 2)
            let tab = min(28, available / 2)
            let upper = both ? min(available - minimum, max(minimum, available * CGFloat(docking.layout.stackRatio ?? 0.5))) : (topVisible ? available - tab : tab)
            let lower = both || bottomVisible ? available - upper : tab
            let adjust: ((CGFloat) -> Void)? = both && available > minimum * 2 ? { delta in
                docking.resizeStack(to: min(available - minimum, max(minimum, upper + delta)) / available)
            } : nil
            VStack(spacing: 0) {
                dockedPanelOrTab(top, resize: { resizeWidth(top, $0) }, adjustStackHeight: adjust).frame(height: upper).clipped()
                if both {
                    DockStackDivider(manager: docking, height: available, upper: upper, minimum: minimum)
                        .frame(height: dividerHeight)
                }
                dockedPanelOrTab(bottom, resize: { resizeWidth(bottom, $0) }, adjustStackHeight: adjust).frame(height: lower).clipped()
            }
        }
    }

    @ViewBuilder
    private func dockedPanelOrTab(_ panel: DockPanelID, resize: ((CGFloat) -> Void)? = nil, adjustStackHeight: ((CGFloat) -> Void)? = nil) -> some View {
        if docking.state(panel).pinned {
            dockPanel(panel, resize: resize, adjustStackHeight: adjustStackHeight)
        } else {
            VStack(spacing: 0) {
                DockEdgeControl(manager: docking, panel: panel).frame(height: 28)
                if docking.isPanelVisible(panel) {
                    dockPanel(panel, resize: resize, adjustStackHeight: adjustStackHeight)
                }
            }
        }
    }

    private var floatingDockPanels: some View {
        ForEach(DockPanelID.allCases.filter { docking.state($0).edge == .floating }, id: \.self) { panel in
            dockPanel(panel, floating: true).frame(width: 0, height: 0)
        }
    }

    private func dockPanel(_ panel: DockPanelID, floating: Bool = false, resize: ((CGFloat) -> Void)? = nil, adjustStackHeight: ((CGFloat) -> Void)? = nil) -> some View {
        DockRetainedPanel(manager: docking, panel: panel, content: AnyView(
            VStack(spacing: 0) {
                HStack(spacing: 4) {
                    Text(panel.title).font(.headline).lineLimit(1)
                        .frame(maxWidth: .infinity, alignment: .leading)
                        .overlay { DockPanelDragRegion(manager: docking, panel: panel).accessibilityHidden(true) }
                    if panel == .navigation {
                        worktreeRefreshControls
                    } else {
                        reviewRefreshControls
                    }
                    Menu {
                        Button("Dock Left") { docking.dock(panel, edge: .left) }
                        Button("Dock Right") { docking.dock(panel, edge: .right) }
                        Button("Dock Bottom") { docking.dock(panel, edge: .bottom) }
                        Button("Float") { docking.float(panel) }
                        if docking.state(panel).edge != .floating {
                            Button(docking.state(panel).pinned ? "Unpin" : "Pin") {
                                docking.setPinned(!docking.state(panel).pinned, panel: panel)
                            }
                            if !docking.state(panel).pinned {
                                Button("Dismiss") { docking.dismiss(panel, restoreFocus: true) }
                            }
                        }
                        Divider()
                        if let adjustStackHeight {
                            let direction: CGFloat = panel == .navigation ? 1 : -1
                            Button("Increase Panel Height") { adjustStackHeight(24 * direction) }
                            Button("Decrease Panel Height") { adjustStackHeight(-24 * direction) }
                        }
                        Button("Increase Size") { if let resize { resize(24) } else { docking.resize(panel, by: 24) } }
                        Button("Decrease Size") { if let resize { resize(-24) } else { docking.resize(panel, by: -24) } }
                        Button("Reset Layout") { docking.resetLayout() }
                    } label: { Image(systemName: "rectangle.3.group") }
                    .menuStyle(.borderlessButton)
                    .fixedSize()
                    .accessibilityLabel("\(panel.title) placement and size")
                    .accessibilityValue(docking.state(panel).edge.rawValue.capitalized)
                    .accessibilityIdentifier("\(panel.identifier)-dock-menu")
                }.padding(.horizontal, 8).padding(.vertical, 4)
                Divider()
                if panel == .navigation { worktreeSidebar } else { reviewSidebar }
            }
            .background(Color(nsColor: .windowBackgroundColor))
        ), floating: floating)
    }

    @ViewBuilder
    private var dockPreview: some View {
        if let edge = docking.preview, edge != .floating {
            let alignment: Alignment = edge == .left ? .topLeading : edge == .right ? .topTrailing : .bottom
            GeometryReader { geometry in
                let bottomHeight = min(DockPanelHost.bottomDropHeight, geometry.size.height)
                let width = edge == .bottom ? geometry.size.width : min(DockPanelHost.sideDropWidth, geometry.size.width)
                let height = edge == .bottom ? bottomHeight : geometry.size.height - bottomHeight
                let labelAlignment: Alignment = edge == .left ? .leading : edge == .right ? .trailing : .center
                Rectangle().fill(Color.accentColor.opacity(0.22))
                    .frame(width: width, height: height)
                    .overlay { Rectangle().strokeBorder(Color.accentColor, lineWidth: 2) }
                    .overlay(alignment: labelAlignment) {
                        Text("Dock \(edge.rawValue.capitalized)")
                            .font(.headline).fixedSize().padding(8)
                            .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 8))
                            .padding(8)
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: alignment)
            }.allowsHitTesting(false).accessibilityHidden(true)
        }
    }

    @ViewBuilder
    private var emptyOrRecoverySurface: some View {
        VStack(spacing: 18) {
            ContentUnavailableView {
                Label(recoveryHeading, systemImage: "folder")
            } description: {
                Text(recoveryDescription)
            }
            HStack(spacing: 12) {
                Button("Open Workspace…") { route(.open) }
                    .keyboardShortcut("o", modifiers: .command)
                    .accessibilityLabel("Open Workspace")
                    .accessibilityIdentifier("open-workspace")
                Button("Create Workspace from Project Folder…") { route(.create) }
                    .accessibilityLabel("Create Workspace from Project Folder")
                    .accessibilityIdentifier("create-workspace")
                if let recoveryURL = controller.recoveryDescriptorURL {
                    Button("Retry") { Task { _ = await controller.openWorkspace(at: recoveryURL) } }
                        .accessibilityIdentifier("retry-workspace")
                }
            }
            if case let .recovery(error) = controller.state {
                Text(error.message)
                    .font(.callout)
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                    .accessibilityLabel("Workspace recovery message")
                    .accessibilityValue(error.message)
                    .accessibilityIdentifier("workspace-recovery-message")
            }
        }
        .padding(32)
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("workspace-empty-surface")
    }

    @ViewBuilder
    private var worktreeRefreshControls: some View {
        if controller.isRefreshing {
            ProgressView().controlSize(.small).accessibilityLabel("Refreshing worktrees")
            Button(controller.refreshCleanupFailed ? "Cleanup failed" : controller.isCancellingRefresh ? "Cancelling…" : "Cancel") { controller.cancelRefresh() }
                .controlSize(.small)
                .disabled(controller.isCancellingRefresh || controller.refreshCleanupFailed)
                .accessibilityLabel(controller.refreshCleanupFailed ? "Worktree refresh cleanup failed" : controller.isCancellingRefresh ? "Cancelling worktree refresh" : "Cancel worktree refresh")
                .accessibilityIdentifier("cancel-refresh-worktrees")
        } else {
            Button { Task { await refreshWorktreesAndCleanupReferences() } } label: { Image(systemName: "arrow.clockwise") }
                .disabled(terminalRegistry.isClosing || !deletingWorktreePaths.isEmpty)
                .accessibilityLabel("Refresh Worktrees")
                .accessibilityIdentifier("refresh-worktrees")
        }
    }

    private var reviewRefreshControls: some View {
        HStack(spacing: 4) {
            if review.isLoading { ProgressView().controlSize(.small).accessibilityLabel("Refreshing change review") }
            Button { review.requestRefresh(explicit: true) } label: { Image(systemName: "arrow.clockwise") }
                .accessibilityLabel("Refresh Changes and History")
                .accessibilityIdentifier("refresh-change-review")
                .disabled(review.selectedWorktree == nil)
        }
    }

    @ViewBuilder
    private var worktreeSidebar: some View {
        VStack(spacing: 0) {
            if let refreshError = controller.refreshError {
                Text(refreshError.message)
                    .font(.caption)
                    .foregroundStyle(.red)
                    .padding(.horizontal, 10)
                    .padding(.bottom, 6)
                    .accessibilityLabel("Refresh worktrees failed")
                    .accessibilityValue(refreshError.message)
                    .accessibilityIdentifier("refresh-worktrees-error")
            }
            List(selection: $selectedWorktreePath) {
                Section {
                    ForEach(controller.worktrees, id: \.path) { worktree in
                        VStack(alignment: .leading) {
                            HStack(spacing: 6) {
                                Text(worktree.path.lastPathComponent)
                                if terminalRegistry.existingPresentation(for: worktree.path)?.activeTerminalCount ?? 0 > 0 {
                                    Image(systemName: "bolt.horizontal.circle.fill")
                                        .foregroundStyle(.secondary)
                                        .accessibilityHidden(true)
                                }
                            }
                            Text(worktree.branch).font(.caption).foregroundStyle(.secondary)
                            if worktree.availability == .unavailable { Text("Unavailable").font(.caption2) }
                        }
                        .accessibilityLabel("\(worktree.path.lastPathComponent), \(worktree.branch)\(selectedWorktreePath?.standardizedFileURL == worktree.path.standardizedFileURL ? ", selected" : "")\((terminalRegistry.existingPresentation(for: worktree.path)?.activeTerminalCount ?? 0) > 0 ? ", running terminals" : "")\(worktree.availability == .unavailable ? ", unavailable" : "")")
                        .tag(worktree.path)
                        .contextMenu {
                            Button("Close Workspace…") { requestCloseWorkspace(worktree) }
                                .disabled(hasConflictingWorkspaceOperation || terminalRegistry.existingPresentation(for: worktree.path)?.isMutationLocked == true)
                                .accessibilityLabel("Close Workspace for \(worktree.path.lastPathComponent), \(worktree.branch), \(worktree.path.path)")
                            Button("Open in VS Code") { openInVSCode(worktree.path) }
                            Button("Reveal in Finder") { NSWorkspace.shared.activateFileViewerSelecting([worktree.path]) }
                            Divider()
                            Button("Create Worktree from \(controller.descriptorBranch ?? "Unknown")") {
                                presentCreation(.workspaceSelectedBranch, selectedBranch: nil)
                            }
                            Button("Create Worktree from \(worktree.branch)") {
                                presentCreation(.selectedWorktreeBranch, selectedBranch: worktree.branch)
                            }
                            Button("Create Worktree from Existing Branch…") {
                                presentCreation(.existingLocalBranch(""), selectedBranch: nil)
                            }
                            Divider()
                            referenceContextActions(for: worktree.path)
                            if !worktree.isPrimary {
                                Divider()
                                Button("Delete Worktree ‘\(worktree.branch)’…", role: .destructive) {
                                    requestDeletion(worktree)
                                }
                                .disabled(hasConflictingWorkspaceOperation || terminalRegistry.existingPresentation(for: worktree.path)?.isMutationLocked == true)
                            }
                        }
                    }
                }
                if !controller.orphanedWorktreePaths.isEmpty {
                    Section("Orphaned terminals") {
                        ForEach(controller.orphanedWorktreePaths, id: \.self) { path in
                            HStack {
                                Text(path.lastPathComponent)
                                Spacer()
                                Button("Close Terminals") { closeOrphan(path) }
                                    .controlSize(.small)
                            }
                            .tag(path)
                            .accessibilityLabel("\(path.lastPathComponent), orphaned terminal")
                        }
                    }
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .accessibilityIdentifier("worktree-sidebar")
    }

    private func presentCreation(_ base: WorktreeCreationBase, selectedBranch: String?) {
        creationPresentation = WorktreeCreationPresentation(base: base, selectedBranch: selectedBranch)
    }

    private var hasConflictingWorkspaceOperation: Bool {
        terminalRegistry.isClosing || !deletingWorktreePaths.isEmpty || controller.isRefreshing
    }

    private func requestDeletion(_ worktree: WorktreeNavigationEntry) {
        let presentation = terminalRegistry.existingPresentation(for: worktree.path)
        guard !worktree.isPrimary,
              !hasConflictingWorkspaceOperation,
              presentation?.isMutationLocked != true
        else { return }

        let path = worktree.path.standardizedFileURL
        deletingWorktreePaths.insert(path)
        presentation?.setMutationLocked(true)
        Task { @MainActor in
            guard let isDirty = await controller.worktreeIsDirty(path: worktree.path) else {
                finishDeletion(path: path, presentation: presentation)
                return
            }
            confirmDeletion(worktree, isDirty: isDirty, presentation: presentation)
        }
    }

    private func confirmDeletion(
        _ worktree: WorktreeNavigationEntry,
        isDirty: Bool,
        presentation: TerminalWorkspacePresentation?
    ) {
        let path = worktree.path.standardizedFileURL
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else {
            finishDeletion(path: path, presentation: presentation)
            return
        }
        let activeCount = presentation?.activeTerminalCount ?? 0
        let alert = NSAlert()
        alert.messageText = "Delete worktree \(worktree.path.lastPathComponent)?"
        alert.informativeText = "Branch: \(worktree.branch)\nPath: \(worktree.path.path)\n\(isDirty ? "This worktree has uncommitted or untracked files. Git will first attempt safe removal." : "Git will attempt safe removal first.")\(activeCount > 0 ? "\nDeleting requires stopping \(activeCount) gabCode-owned terminal processes." : "")"
        alert.alertStyle = .warning
        let branchCheckbox = NSButton(checkboxWithTitle: "Also delete local branch", target: nil, action: nil)
        branchCheckbox.setAccessibilityLabel("Also delete local branch")
        alert.accessoryView = branchCheckbox
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: activeCount > 0 ? "Stop Terminals and Delete" : "Delete")
        alert.beginSheetModal(for: window) { [self] response in
            guard response == .alertSecondButtonReturn else {
                finishDeletion(path: path, presentation: presentation)
                return
            }
            Task { @MainActor in
                if let presentation, presentation.activeTerminalCount > 0 {
                    let results = await presentation.workspace.stopResults(gracePeriod: .milliseconds(500))
                    guard results.allSatisfy({ $0 != .failed }) else {
                        showAlert(title: "Terminal cleanup did not complete", message: "The worktree was not deleted because an owned process could not be verified as stopped.")
                        finishDeletion(path: path, presentation: presentation)
                        return
                    }
                }
                let deleted = await controller.removeWorktree(
                    path: worktree.path,
                    force: false,
                    deleteLocalBranch: branchCheckbox.state == .on,
                    retainedPaths: terminalRegistry.retainedPaths
                )
                if !deleted {
                    if case let .localBranchDeletionFailed(branch, _) = controller.worktreeActionError {
                        terminalRegistry.remove(worktree.path)
                        removeReferences(for: worktree.path)
                        confirmForceBranchDeletion(branch, path: path, presentation: presentation)
                    } else if isDirty {
                        confirmForceDeletion(
                            worktree,
                            deleteLocalBranch: branchCheckbox.state == .on,
                            presentation: presentation
                        )
                    } else {
                        showAlert(title: "Worktree was not deleted", message: "Git rejected safe removal. Resolve the reported blocker and try again.")
                        finishDeletion(path: path, presentation: presentation)
                    }
                } else {
                    terminalRegistry.remove(worktree.path)
                    removeReferences(for: worktree.path)
                    finishDeletion(path: path, presentation: presentation)
                }
            }
        }
    }

    private func confirmForceBranchDeletion(
        _ branch: String,
        path: URL,
        presentation: TerminalWorkspacePresentation?
    ) {
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else {
            finishDeletion(path: path, presentation: presentation)
            return
        }
        let alert = NSAlert()
        alert.messageText = "Force delete unmerged branch \(branch)?"
        alert.informativeText = "The worktree was removed, but Git reported that the local branch is unmerged. Force deletion permanently discards the branch reference."
        alert.alertStyle = .critical
        alert.addButton(withTitle: "Keep Branch")
        alert.addButton(withTitle: "Force Delete Branch")
        alert.beginSheetModal(for: window) { [self] response in
            guard response == .alertSecondButtonReturn else {
                finishDeletion(path: path, presentation: presentation)
                return
            }
            Task { @MainActor in
                if !(await controller.deleteLocalBranch(branch, force: true)) {
                    showAlert(title: "Branch was not deleted", message: "Git rejected force deletion of the local branch.")
                }
                finishDeletion(path: path, presentation: presentation)
            }
        }
    }

    private func confirmForceDeletion(
        _ worktree: WorktreeNavigationEntry,
        deleteLocalBranch: Bool,
        presentation: TerminalWorkspacePresentation?
    ) {
        let path = worktree.path.standardizedFileURL
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else {
            finishDeletion(path: path, presentation: presentation)
            return
        }
        let alert = NSAlert()
        alert.messageText = "Force delete this worktree?"
        alert.informativeText = "Safe removal was blocked. Force deletion may permanently lose uncommitted or untracked files. This cannot be undone."
        alert.alertStyle = .critical
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Force Delete")
        alert.beginSheetModal(for: window) { [self] response in
            guard response == .alertSecondButtonReturn else {
                finishDeletion(path: path, presentation: presentation)
                return
            }
            Task { @MainActor in
                let deleted = await controller.removeWorktree(
                    path: worktree.path,
                    force: true,
                    deleteLocalBranch: deleteLocalBranch,
                    retainedPaths: terminalRegistry.retainedPaths
                )
                if !deleted {
                    if case let .localBranchDeletionFailed(branch, _) = controller.worktreeActionError {
                        terminalRegistry.remove(worktree.path)
                        removeReferences(for: worktree.path)
                        confirmForceBranchDeletion(branch, path: path, presentation: presentation)
                    } else {
                        showAlert(title: "Worktree was not deleted", message: "Git rejected force removal. Resolve the reported blocker and try again.")
                        finishDeletion(path: path, presentation: presentation)
                    }
                } else {
                    terminalRegistry.remove(worktree.path)
                    removeReferences(for: worktree.path)
                    if selectedWorktreePath == path { selectedWorktreePath = controller.worktrees.first?.path }
                    finishDeletion(path: path, presentation: presentation)
                }
            }
        }
    }

    private func finishDeletion(path: URL, presentation: TerminalWorkspacePresentation?) {
        presentation?.setMutationLocked(false)
        deletingWorktreePaths.remove(path.standardizedFileURL)
    }

    @ViewBuilder
    private func closedWorkspaceSurface(for path: URL) -> some View {
        VStack(spacing: 14) {
            ContentUnavailableView {
                Label("Workspace closed", systemImage: "terminal")
            } description: {
                Text("gabCode terminals for \(path.lastPathComponent) are closed. Git files and this worktree remain unchanged.")
            }
            Button("Open Workspace") {
                closedWorktreePaths.remove(path.standardizedFileURL)
                configureReview(for: path)
            }
            .accessibilityLabel("Open Workspace")
            .accessibilityIdentifier("open-closed-workspace")
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .accessibilityIdentifier("workspace-closed-surface")
    }

    private func requestCloseWorkspace(_ worktree: WorktreeNavigationEntry) {
        let capturedPresentation = terminalRegistry.existingPresentation(for: worktree.path)
        guard !hasConflictingWorkspaceOperation,
              capturedPresentation?.isMutationLocked != true,
              let window = NSApp.keyWindow ?? NSApp.windows.first
        else { return }
        let activeCount = capturedPresentation?.activeTerminalCount ?? 0
        let alert = NSAlert()
        alert.messageText = "Close workspace \(worktree.path.lastPathComponent)?"
        alert.informativeText = "Branch: \(worktree.branch)\nPath: \(worktree.path.path)\nOnly gabCode-owned terminals for this worktree will close. Git files, branch, and folder remain unchanged.\(activeCount > 0 ? "\n\(activeCount) active terminal process\(activeCount == 1 ? "" : "es") will be interrupted." : "")"
        alert.alertStyle = .warning
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Close Workspace")
        alert.beginSheetModal(for: window) { [self] response in
            guard response == .alertSecondButtonReturn else { return }
            Task { @MainActor in
                guard !controller.isRefreshing, deletingWorktreePaths.isEmpty else { return }
                let closed = await terminalRegistry.close(
                    path: worktree.path,
                    expectedPresentation: capturedPresentation,
                    gracePeriod: .milliseconds(500)
                )
                guard closed else {
                    showAlert(title: "Terminal cleanup did not complete", message: "The workspace remains open because an owned terminal process could not be verified as stopped.")
                    return
                }
                if selectedWorktreePath?.standardizedFileURL == worktree.path.standardizedFileURL {
                    closedWorktreePaths.insert(worktree.path.standardizedFileURL)
                    review.deactivate()
                }
            }
        }
    }

    private func openInVSCode(_ path: URL) {
        guard let application = NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.microsoft.VSCode") else {
            showAlert(title: "VS Code Unavailable", message: "Visual Studio Code could not be found.")
            return
        }
        NSWorkspace.shared.open([path], withApplicationAt: application, configuration: NSWorkspace.OpenConfiguration())
    }

    private func closeOrphan(_ path: URL) {
        let presentation = terminalRegistry.presentation(for: path)
        guard let window = NSApp.keyWindow else { return }
        let alert = NSAlert()
        alert.messageText = "Close orphaned terminals?"
        alert.informativeText = "This stops the retained terminal processes for \(path.lastPathComponent)."
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Close Terminals")
        alert.beginSheetModal(for: window) { response in
            guard response == .alertSecondButtonReturn else { return }
            Task { @MainActor in
                let results = await presentation.workspace.stopResults(gracePeriod: .milliseconds(500))
                guard results.allSatisfy({ $0 != .failed }) else { return }
                terminalRegistry.remove(path)
                controller.forgetOrphan(path: path)
                if selectedWorktreePath == path.standardizedFileURL { selectedWorktreePath = nil }
            }
        }
    }

    private var referenceStore: WorktreeReferenceStore {
        let isolatedFile = WorktreeMcpBinding.testRoot(ProcessInfo.processInfo.environment)?.appendingPathComponent("references.json")
        return WorktreeReferenceStore(defaults: controller.preference.defaults, storageFileURL: isolatedFile)
    }

    private func currentReferences(for path: URL, workspace: URL) -> WorktreeReferences {
        _ = referenceRevision
        return referenceStore.references(for: workspace, worktreeURL: path)
    }

    private func referencesDidChange() {
        referenceRevision += 1
        NotificationCenter.default.post(name: .gabCodeReferencesChanged, object: nil)
    }

    @ViewBuilder
    private func referenceContextActions(for path: URL) -> some View {
        if let workspace = controller.activeDescriptorURL {
            referenceContextActions(for: path, workspace: workspace)
        }
    }

    @ViewBuilder
    private func referenceContextActions(for path: URL, workspace: URL) -> some View {
        let presentation = WorktreeReferencesPresentation(references: currentReferences(for: path, workspace: workspace))
        Menu("Markdown references") {
            ForEach(presentation.markdownItems, id: \.identity) { item in
                Button(item.isMissing ? "\(item.label) — Missing" : item.label) {
                    if let command = item.openCommand { performReferenceCommand(command, for: path, workspace: workspace) }
                }.disabled(item.isMissing)
            }
            Button("Add Markdown…") { chooseMarkdown(for: path, workspace: workspace) }
            if !presentation.markdownItems.isEmpty {
                Menu("Detach Markdown") {
                    ForEach(presentation.markdownItems, id: \.identity) { item in
                        Button(item.label) { performReferenceCommand(item.detachCommand, for: path, workspace: workspace) }
                    }
                }
            }
        }
        Menu("GitHub issue references") {
            ForEach(presentation.issueItems, id: \.identity) { item in
                Button(item.label) { if let command = item.openCommand { performReferenceCommand(command, for: path, workspace: workspace) } }
            }
            Button("Add issue…") { presentIssueAssignment(for: path, workspace: workspace) }
            if !presentation.issueItems.isEmpty {
                Menu("Detach issue") {
                    ForEach(presentation.issueItems, id: \.identity) { item in
                        Button(item.label) { performReferenceCommand(item.detachCommand, for: path, workspace: workspace) }
                    }
                }
            }
        }
    }

    private func chooseMarkdown(for path: URL, workspace: URL) {
        guard isActiveRecognizedWorktree(workspace: workspace, path: path),
              let window = NSApp.keyWindow ?? NSApp.windows.first else { return }
        let panel = NSOpenPanel()
        panel.title = "Choose Markdown File"
        panel.prompt = "Choose Markdown"
        panel.allowedFileTypes = ["md", "markdown"]
        panel.allowsMultipleSelection = false
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.beginSheetModal(for: window) { [self] response in
            guard response == .OK, let url = panel.url else { return }
            guard isActiveRecognizedWorktree(workspace: workspace, path: path) else {
                showAlert(title: "Worktree Unavailable", message: "Git no longer recognizes this worktree. The Markdown reference was not saved.")
                return
            }
            do {
                _ = try referenceStore.addReference(kind: .markdown, value: url.path, for: workspace, worktreeURL: path)
                referencesDidChange()
            } catch {
                showAlert(title: "Cannot Add Markdown", message: "Choose an existing Markdown file and check reference storage permissions.")
            }
        }
    }

    private func presentIssueAssignment(for path: URL, workspace: URL) {
        guard isActiveRecognizedWorktree(workspace: workspace, path: path) else { return }
        issueAssignmentPresentation = IssueAssignmentPresentation(workspace: workspace, path: path.standardizedFileURL)
    }

    private func isRecognizedWorktree(_ path: URL) -> Bool {
        controller.worktrees.contains { $0.path.standardizedFileURL == path.standardizedFileURL }
    }

    private func isActiveRecognizedWorktree(workspace: URL, path: URL) -> Bool {
        controller.activeDescriptorURL?.standardizedFileURL == workspace.standardizedFileURL
            && isRecognizedWorktree(path)
    }

    private func performReferenceCommand(_ command: WorktreeReferenceCommand, for path: URL, workspace: URL) {
        guard isActiveRecognizedWorktree(workspace: workspace, path: path) else { return }
        switch command {
        case let .openMarkdown(url):
            WorktreeReferenceLauncher.system.openMarkdown(url) { error in
                guard let error else { return }
                Task { @MainActor in showAlert(title: "Cannot Open Markdown", message: error) }
            }
        case let .openIssue(url):
            guard let issue = GitHubIssueReference(urlString: url.absoluteString) else { return }
            if let error = WorktreeReferenceLauncher.system.openIssue(issue) { showAlert(title: "Cannot Open Issue", message: error) }
        case let .detachMarkdown(url), let .detachIssue(url):
            let kind: WorktreeReferenceKind
            switch command { case .detachMarkdown: kind = .markdown; default: kind = .issue }
            do {
                _ = try referenceStore.removeReference(kind: kind, value: kind == .markdown ? url.path : url.absoluteString, for: workspace, worktreeURL: path)
                referencesDidChange()
            } catch { showAlert(title: "Cannot Detach Reference", message: "The reference could not be saved. Check storage permissions and retry.") }
        }
    }

    private func configureReview(for path: URL) {
        guard let descriptor = controller.activeDescriptor, isRecognizedWorktree(path),
              !controller.orphanedWorktreePaths.contains(path.standardizedFileURL),
              !closedWorktreePaths.contains(path.standardizedFileURL) else {
            review.deactivate()
            return
        }
        presentation(for: path).reviewMainBranch = descriptor.mainBranch
        review.activate(worktree: path, mainBranch: descriptor.mainBranch)
        review.observeSelectedWorktree()
        review.requestRefresh()
    }

    private var reviewSidebar: some View {
        WorktreeChangeReviewSidebar(coordinator: review) {
            guard let path = selectedWorktreePath, review.selectedWorktree == path.standardizedFileURL,
                  isRecognizedWorktree(path), !closedWorktreePaths.contains(path.standardizedFileURL) else { return nil }
            return presentation(for: path)
        }
    }

    private func refreshWorktreesAndCleanupReferences() async {
        let before = Set(controller.worktrees.map { $0.path.standardizedFileURL })
        guard await controller.refreshWorktrees(retainedPaths: terminalRegistry.retainedPaths) else { return }
        let after = Set(controller.worktrees.map { $0.path.standardizedFileURL })
        let confirmedRemoved = before.subtracting(after)
        for path in confirmedRemoved { removeReferences(for: path) }
        if let selectedWorktreePath { configureReview(for: selectedWorktreePath) }
    }

    private func removeReferences(for path: URL) {
        guard let workspace = controller.preference.lastWorkspaceURL else { return }
        referenceStore.removeConfirmedWorktrees([path], for: workspace)
        referencesDidChange()
    }

    private func presentation(for path: URL) -> TerminalWorkspacePresentation {
        terminalRegistry.presentation(for: path, bindingWorkspace: isRecognizedWorktree(path) ? controller.activeDescriptorURL : nil)
    }

    private var recoveryHeading: String {
        guard case let .recovery(error) = controller.state else {
            return controller.state == .loading ? "Opening workspace" : "No workspace open"
        }
        switch error {
        case .malformedDescriptor, .unreadableDescriptor, .branchNotFound:
            return "Invalid workspace file"
        default:
            return "Workspace could not be opened"
        }
    }

    private var recoveryDescription: String {
        switch controller.state {
        case .loading: "Validating the workspace. No terminal will start until validation succeeds."
        case .recovery: "The workspace could not be opened. Choose another workspace or retry."
        case .empty, .ready: "Open an existing workspace descriptor or create one for a project folder and selected branch."
        }
    }

    private func route(_ action: WorkspaceWindowIntentStore.Action) {
        if action == .open { chooseWorkspace(); return }
        if WorkspaceWindowRouting.opensSeparateWindow(hasActiveProject: controller.activeDescriptor != nil) {
            WorkspaceWindowIntentStore.shared.enqueue(action)
            openWindow(id: "main")
        } else {
            switch action {
            case .open: chooseWorkspace()
            case .create: chooseProjectFolderAndCreateWorkspace()
            }
        }
    }

    private func routeExternalWorkspace(_ url: URL) {
        hasExplicitOpen = true
        if WorkspaceWindowRouting.opensSeparateWindow(hasActiveProject: controller.activeDescriptor != nil) {
            WorkspaceWindowIntentStore.shared.enqueueOpen(url)
            openWindow(id: "main")
        } else {
            Task { _ = await controller.openWorkspace(at: url) }
        }
    }

    private func handles(_ notification: Notification) -> Bool {
        guard let target = notification.userInfo?["windowNumber"] as? Int else {
            return true
        }
        return target == windowNumber
    }

    private func chooseWorkspace() {
        guard !isPresentingPanel else { return }
        isPresentingPanel = true
        let panel = NSOpenPanel()
        panel.title = "Open Workspace"
        panel.prompt = "Open Workspace"
        panel.allowedFileTypes = ["gabcode-workspace"]
        panel.allowsMultipleSelection = false
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        guard let owner = windowNumber.flatMap({ NSApp.window(withWindowNumber: $0) }) ?? NSApp.keyWindow else {
            isPresentingPanel = false
            return
        }
        panel.beginSheetModal(for: owner) { response in
            isPresentingPanel = false
            guard response == .OK, let url = panel.url else { return }
            routeExternalWorkspace(url)
        }
    }

    private func chooseProjectFolderAndCreateWorkspace() {
        guard !isPresentingPanel else { return }
        isPresentingPanel = true
        let panel = NSOpenPanel()
        panel.title = "Choose Project Folder"
        panel.prompt = "Choose Folder"
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        present(panel) { url in
            guard let url else {
                isPresentingPanel = false
                return
            }
            DispatchQueue.main.async { [self] in
                requestWorkspaceName { [self] name in
                    guard let name else {
                        isPresentingPanel = false
                        return
                    }
                    Task { @MainActor in
                        let branchResult = await controller.availableBranches(in: url)
                        guard case let .success(branches) = branchResult, !branches.isEmpty else {
                            isPresentingPanel = false
                            let message = (try? branchResult.get()).map { _ in "No branches were found beneath the selected project folder." }
                                ?? "Git worktree discovery could not resolve this project folder."
                            showAlert(title: "Choose Another Project Folder", message: message)
                            return
                        }
                        DispatchQueue.main.async { [self] in
                            requestBranch(branches) { [self] branch in
                                guard let branch else {
                                    isPresentingPanel = false
                                    return
                                }
                                let save = NSSavePanel()
                                save.title = "Save Workspace"
                                save.prompt = "Save Workspace"
                                save.directoryURL = url
                                save.nameFieldStringValue = name
                                save.allowedFileTypes = ["gabcode-workspace"]
                                DispatchQueue.main.async { [self] in
                                    present(save) { descriptorURL in
                                        isPresentingPanel = false
                                        guard let descriptorURL else { return }
                                        Task {
                                            _ = await controller.createWorkspace(
                                                name: name,
                                                projectRoot: url,
                                                branch: branch,
                                                descriptorURL: descriptorURL
                                            )
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    private func requestBranch(_ branches: [String], completion: @escaping (String?) -> Void) {
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else {
            completion(nil)
            return
        }
        let alert = NSAlert()
        alert.messageText = "Choose the project's main branch"
        alert.informativeText = "Select a local branch to record as this project's main branch."
        let popup = NSPopUpButton(frame: NSRect(x: 0, y: 0, width: 280, height: 26), pullsDown: false)
        popup.addItems(withTitles: branches)
        if branches.contains("main") {
            popup.selectItem(withTitle: "main")
        }
        popup.setAccessibilityLabel("Project main branch")
        alert.accessoryView = popup
        alert.addButton(withTitle: "Continue")
        alert.addButton(withTitle: "Cancel")
        alert.beginSheetModal(for: window) { response in
            completion(response == .alertFirstButtonReturn ? popup.titleOfSelectedItem : nil)
        }
    }

    private func showAlert(title: String, message: String) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = message
        alert.addButton(withTitle: "OK")
        alert.runModal()
    }

    private func requestWorkspaceName(completion: @escaping (String?) -> Void) {
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else {
            completion(nil)
            return
        }
        let alert = NSAlert()
        alert.messageText = "Name this workspace"
        alert.informativeText = "A workspace name is required."
        let field = NSTextField(string: "")
        field.placeholderString = "Workspace name"
        field.setAccessibilityLabel("Workspace name")
        field.frame.size.width = 280
        alert.accessoryView = field
        alert.addButton(withTitle: "Continue")
        alert.addButton(withTitle: "Cancel")
        alert.beginSheetModal(for: window) { response in
            guard response == .alertFirstButtonReturn else {
                completion(nil)
                return
            }
            let name = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            completion(name.isEmpty ? nil : name)
        }
    }

    private func present(_ panel: NSOpenPanel, completion: @escaping (URL?) -> Void) {
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else {
            isPresentingPanel = false
            completion(nil)
            return
        }
        panel.beginSheetModal(for: window) { response in
            completion(response == .OK ? panel.url : nil)
        }
    }

    private func present(_ panel: NSSavePanel, completion: @escaping (URL?) -> Void) {
        guard let window = NSApp.keyWindow ?? NSApp.windows.first else {
            isPresentingPanel = false
            completion(nil)
            return
        }
        panel.beginSheetModal(for: window) { response in
            completion(response == .OK ? panel.url : nil)
        }
    }
}

@MainActor
private struct FallbackAnnouncementBridge: NSViewRepresentable {
    let notice: String

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> NSView {
        let view = NSView(frame: .zero)
        announce(notice, from: view, coordinator: context.coordinator)
        return view
    }

    func updateNSView(_ view: NSView, context: Context) {
        announce(notice, from: view, coordinator: context.coordinator)
    }

    private func announce(_ notice: String, from view: NSView, coordinator: Coordinator) {
        guard coordinator.lastNotice != notice else { return }
        coordinator.lastNotice = notice
        NSAccessibility.post(
            element: view,
            notification: .announcementRequested,
            userInfo: [.announcement: notice, .priority: 50]
        )
    }

    final class Coordinator {
        var lastNotice: String?
    }
}

@MainActor
private struct WindowIdentityReader: NSViewRepresentable {
    let onWindowNumber: (Int) -> Void

    func makeNSView(context: Context) -> NSView {
        let view = NSView(frame: .zero)
        DispatchQueue.main.async {
            if let number = view.window?.windowNumber {
                onWindowNumber(number)
            }
        }
        return view
    }

    func updateNSView(_ view: NSView, context: Context) {
        guard let number = view.window?.windowNumber else { return }
        DispatchQueue.main.async {
            onWindowNumber(number)
        }
    }
}

@MainActor
private struct WindowTitleBridge: NSViewRepresentable {
    let title: String

    func makeNSView(context: Context) -> NSView { NSView(frame: .zero) }

    func updateNSView(_ view: NSView, context: Context) {
        view.window?.title = title
    }
}
