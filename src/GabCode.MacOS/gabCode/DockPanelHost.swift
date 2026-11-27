import AppKit
import Combine
import SwiftUI

extension DockPanelID: CaseIterable {
    static var allCases: [Self] { [.navigation, .review] }
    var title: String { self == .navigation ? "Worktrees" : "Changes & History" }
    var identifier: String { self == .navigation ? "navigation" : "review" }
    var minimumWidth: CGFloat { self == .navigation ? WorkspaceWindowLayout.sidebarMinimumWidth : WorkspaceWindowLayout.reviewMinimumWidth }
}

@MainActor
final class DockPanelHost: ObservableObject {
    @Published private(set) var layout = DockPanelLayout.defaultLayout
    @Published private(set) var preview: DockPanelEdge?
    private var hosts: [DockPanelID: NSHostingView<AnyView>] = [:]
    private var windows: [DockPanelID: DockFloatWindow] = [:]
    private weak var owner: NSWindow?
    private(set) var closing = false
    private var drag: (panel: DockPanelID, start: NSPoint)?
    private var escapeMonitor: Any?
    private var workspace: URL?
    private var store: DockPanelLayoutStore?

    func configure(owner: NSWindow, workspace: URL, defaults: UserDefaults) {
        let workspace = workspace.standardizedFileURL
        guard self.owner !== owner || self.workspace != workspace else { return }
        dismissWindows()
        closing = false
        self.owner = owner
        self.workspace = workspace
        let store = DockPanelLayoutStore(defaults: defaults)
        self.store = store
        layout = store.load(workspace: workspace, screens: NSScreen.screens.map(\.visibleFrame))
    }

    func state(_ panel: DockPanelID) -> DockPanelState {
        panel == .navigation ? layout.navigation : layout.review
    }

    func host(_ panel: DockPanelID, content: AnyView) -> NSHostingView<AnyView> {
        if let host = hosts[panel] { host.rootView = content; return host }
        let host = NSHostingView(rootView: content)
        host.sizingOptions = []
        hosts[panel] = host
        return host
    }

    func dock(_ panel: DockPanelID, edge: DockPanelEdge) {
        guard !closing, edge != .floating else { return }
        let wasKey = windows[panel]?.isKeyWindow == true
        dismissWindow(panel)
        layout.dock(panel, at: edge)
        if wasKey { owner?.makeKeyAndOrderFront(nil) }
    }

    func float(_ panel: DockPanelID, near point: NSPoint? = nil) {
        guard !closing, owner != nil else { return }
        if let window = windows[panel] { window.makeKeyAndOrderFront(nil); return }
        layout.float(panel)
        if let point { withState(panel) { $0.floatingFrame = initialFrame(near: point) } }
        showFloating(panel, activate: true)
    }

    func showFloating(_ panel: DockPanelID, activate: Bool = false) {
        guard !closing, state(panel).edge == .floating, windows[panel] == nil,
              let owner, let host = hosts[panel], let frame = state(panel).floatingFrame ?? initialFrame() else { return }
        host.removeFromSuperview()
        host.translatesAutoresizingMaskIntoConstraints = true
        let window = DockFloatWindow(contentRect: .zero, styleMask: [.titled, .closable, .resizable, .utilityWindow], backing: .buffered, defer: false)
        window.title = panel.title
        window.isReleasedWhenClosed = false
        window.contentMinSize = NSSize(width: panel.minimumWidth, height: 200)
        window.contentView = host
        window.setFrame(frame, display: false)
        window.onClose = { [weak self] in self?.floatClosed(panel) }
        windows[panel] = window
        owner.addChildWindow(window, ordered: .above)
        if activate { window.makeKeyAndOrderFront(nil) }
    }

    func resize(_ panel: DockPanelID, by delta: CGFloat) {
        guard !closing, delta.isFinite else { return }
        if let window = windows[panel] {
            let bounds = window.screen?.visibleFrame ?? owner?.screen?.visibleFrame
            guard let bounds else { return }
            var frame = window.frame
            frame.size.width = max(window.minSize.width, frame.width + delta)
            frame.size.height = max(225, frame.height + delta)
            window.setFrame(WorkspaceWindowLayout.fittedFrame(frame, in: bounds), display: true)
        } else {
            withState(panel) { $0.size = min(490, max(panel.minimumWidth, $0.size + delta)) }
        }
    }

    func ownerClosed() {
        guard !closing else { return }
        closing = true
        cancelDrag()
        var snapshot = layout
        for (panel, window) in windows {
            if panel == .navigation { snapshot.navigation.floatingFrame = window.frame }
            else { snapshot.review.floatingFrame = window.frame }
        }
        if let workspace { store?.save(snapshot, workspace: workspace) }
        dismissWindows()
        for host in hosts.values { host.rootView = AnyView(EmptyView()) }
        hosts.removeAll()
    }

    func beginDrag(_ panel: DockPanelID, at point: NSPoint) {
        guard !closing else { return }
        cancelDrag()
        drag = (panel, point)
        escapeMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard event.keyCode == 53, self?.drag != nil else { return event }
            self?.cancelDrag()
            return nil
        }
    }

    func updateDrag(at point: NSPoint) {
        guard let drag, hypot(point.x - drag.start.x, point.y - drag.start.y) > 6 else { return }
        preview = edge(at: point)
    }

    func finishDrag(at point: NSPoint) {
        guard let drag else { return }
        defer { cancelDrag() }
        guard hypot(point.x - drag.start.x, point.y - drag.start.y) > 6 else { return }
        if let edge = edge(at: point) {
            if edge != .floating { dock(drag.panel, edge: edge) }
            else if let window = windows[drag.panel], let frame = initialFrame(near: point, size: window.frame.size) {
                window.setFrame(frame, display: true)
            } else { float(drag.panel, near: point) }
        }
    }

    func cancelDrag() {
        drag = nil
        if preview != nil { preview = nil }
        if let escapeMonitor { NSEvent.removeMonitor(escapeMonitor); self.escapeMonitor = nil }
    }

    func resetLayout() {
        cancelDrag()
        dismissWindows()
        layout.reset()
        owner?.makeKeyAndOrderFront(nil)
    }

    func screensChanged() {
        let screens = NSScreen.screens.map(\.visibleFrame)
        for (panel, window) in Array(windows) where !screens.contains(where: { $0.contains(window.frame) }) {
            dock(panel, edge: state(panel).lastDock)
        }
    }

    private func edge(at point: NSPoint) -> DockPanelEdge? {
        guard let owner else { return nil }
        let frame = owner.contentRect(forFrameRect: owner.frame)
        guard frame.contains(point) else { return owner.frame.contains(point) ? nil : .floating }
        if point.y - frame.minY < 65 { return .bottom }
        if point.x - frame.minX < 75 { return .left }
        if frame.maxX - point.x < 75 { return .right }
        return nil
    }

    private func initialFrame(near point: NSPoint? = nil, size: NSSize = NSSize(width: 360, height: 500)) -> NSRect? {
        guard let owner else { return nil }
        let point = point ?? NSPoint(x: owner.frame.midX, y: owner.frame.midY)
        guard let screen = NSScreen.screens.first(where: { $0.frame.contains(point) }) ?? owner.screen ?? NSScreen.main else { return nil }
        return WorkspaceWindowLayout.fittedFrame(NSRect(x: point.x - size.width / 2, y: point.y - size.height + 24, width: size.width, height: size.height), in: screen.visibleFrame)
    }

    private func withState(_ panel: DockPanelID, _ update: (inout DockPanelState) -> Void) {
        var next = layout
        if panel == .navigation { update(&next.navigation) } else { update(&next.review) }
        layout = next
    }

    private func floatClosed(_ panel: DockPanelID) {
        guard let window = windows.removeValue(forKey: panel) else { return }
        let wasKey = window.isKeyWindow
        owner?.removeChildWindow(window)
        window.contentView = nil
        layout.redock(panel)
        if wasKey { owner?.makeKeyAndOrderFront(nil) }
    }

    private func dismissWindow(_ panel: DockPanelID) {
        guard let window = windows.removeValue(forKey: panel) else { return }
        window.onClose = nil
        owner?.removeChildWindow(window)
        window.contentView = nil
        window.close()
    }

    private func dismissWindows() { for panel in DockPanelID.allCases { dismissWindow(panel) } }
}

@MainActor
private final class DockFloatWindow: NSPanel, NSWindowDelegate {
    var onClose: (() -> Void)?
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }
    override init(contentRect: NSRect, styleMask style: NSWindow.StyleMask, backing backingStoreType: NSWindow.BackingStoreType, defer flag: Bool) {
        super.init(contentRect: contentRect, styleMask: style, backing: backingStoreType, defer: flag)
        delegate = self
        hidesOnDeactivate = false
        isFloatingPanel = false
    }
    func windowWillClose(_ notification: Notification) { onClose?() }
}

@MainActor
struct DockRetainedPanel: NSViewRepresentable {
    let manager: DockPanelHost
    let panel: DockPanelID
    let content: AnyView
    var floating = false

    func makeNSView(context: Context) -> NSView { NSView() }
    func updateNSView(_ container: NSView, context: Context) {
        guard !manager.closing, (manager.state(panel).edge == .floating) == floating else { return }
        let hosted = manager.host(panel, content: content)
        if floating {
            DispatchQueue.main.async { manager.showFloating(panel) }
            return
        }
        guard hosted.superview !== container else { return }
        hosted.removeFromSuperview()
        hosted.translatesAutoresizingMaskIntoConstraints = false
        container.addSubview(hosted)
        NSLayoutConstraint.activate([
            hosted.leadingAnchor.constraint(equalTo: container.leadingAnchor), hosted.trailingAnchor.constraint(equalTo: container.trailingAnchor),
            hosted.topAnchor.constraint(equalTo: container.topAnchor), hosted.bottomAnchor.constraint(equalTo: container.bottomAnchor)
        ])
    }
}

@MainActor
struct DockPanelDragRegion: NSViewRepresentable {
    let manager: DockPanelHost
    let panel: DockPanelID

    func makeNSView(context: Context) -> Capture { Capture() }
    func updateNSView(_ view: Capture, context: Context) { view.manager = manager; view.panel = panel }

    final class Capture: NSView {
        weak var manager: DockPanelHost?
        var panel = DockPanelID.navigation
        private func screenPoint(_ event: NSEvent) -> NSPoint {
            event.window?.convertPoint(toScreen: event.locationInWindow) ?? NSEvent.mouseLocation
        }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override func mouseDown(with event: NSEvent) { manager?.beginDrag(panel, at: screenPoint(event)) }
        override func mouseDragged(with event: NSEvent) { manager?.updateDrag(at: screenPoint(event)) }
        override func mouseUp(with event: NSEvent) { manager?.finishDrag(at: screenPoint(event)) }
    }
}
