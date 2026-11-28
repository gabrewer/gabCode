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
    private(set) var dragFeedback: (panel: DockPanelID, point: NSPoint)?
    private(set) var dragBadge: DockDragBadge?
    static let sideDropWidth: CGFloat = 75
    static let bottomDropHeight: CGFloat = 65
    @Published private(set) var revealed: Set<DockPanelID> = []
    private var focusMonitor: Any?
    private var edgeControls: [DockPanelID: WeakDockView] = [:]
    private var pendingEdgeFocus: DockPanelID?
    private var hosts: [DockPanelID: NSHostingView<AnyView>] = [:]
    private var windows: [DockPanelID: DockFloatWindow] = [:]
    private weak var owner: NSWindow?
    private(set) var closing = false
    private var drag: (panel: DockPanelID, start: NSPoint, windowNumber: Int)?
    private var escapeMonitor: Any?
    private var workspace: URL?
    private var store: DockPanelLayoutStore?

    func configure(owner: NSWindow, workspace: URL, defaults: UserDefaults) {
        let workspace = workspace.standardizedFileURL
        guard self.owner !== owner || self.workspace != workspace else { return }
        cancelDrag()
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

    func isPanelVisible(_ panel: DockPanelID) -> Bool {
        state(panel).edge == .floating || state(panel).pinned || revealed.contains(panel)
    }

    func setPinned(_ pinned: Bool, panel: DockPanelID) {
        guard !closing, state(panel).edge != .floating else { return }
        if !pinned { pendingEdgeFocus = panel }
        layout.setPinned(pinned, panel: panel)
        dismiss(panel)
    }

    func reveal(_ panel: DockPanelID) {
        guard !closing, !state(panel).pinned, state(panel).edge != .floating else { return }
        revealed.insert(panel)
        installFocusMonitor()
    }

    func dismiss(_ panel: DockPanelID, restoreFocus: Bool = false) {
        revealed.remove(panel)
        if revealed.isEmpty, let focusMonitor { NSEvent.removeMonitor(focusMonitor); self.focusMonitor = nil }
        if restoreFocus {
            DispatchQueue.main.async { [weak self] in
                guard let self, let view = self.edgeControls[panel]?.view else { return }
                self.owner?.makeFirstResponder(view)
            }
        }
    }

    func registerEdgeControl(_ view: NSView, panel: DockPanelID) {
        edgeControls[panel] = WeakDockView(view)
        guard pendingEdgeFocus == panel else { return }
        pendingEdgeFocus = nil
        DispatchQueue.main.async { [weak self, weak view] in
            guard let self, let view, view.window === self.owner, !self.state(panel).pinned else { return }
            self.owner?.makeFirstResponder(view)
        }
    }

    private func isFocusInPanel(_ responder: NSView, panel: DockPanelID) -> Bool {
        if edgeControls[panel]?.view === responder { return true }
        guard let host = hosts[panel] else { return false }
        return responder === host || responder.isDescendant(of: host)
    }

    private func installFocusMonitor() {
        guard focusMonitor == nil else { return }
        focusMonitor = NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .rightMouseDown, .keyDown]) { [weak self] event in
            guard let self, !self.revealed.isEmpty, self.drag == nil, let owner = self.owner,
                  event.window === owner, owner.attachedSheet == nil else { return event }
            if event.type == .keyDown && event.keyCode == 53 {
                guard let responder = owner.firstResponder as? NSView,
                      let panel = self.revealed.first(where: { self.isFocusInPanel(responder, panel: $0) }) else { return event }
                self.dismiss(panel, restoreFocus: true)
                return nil
            }
            if event.type == .leftMouseDown, let window = event.window, window === self.owner {
                if window.contentView?.hitTest(event.locationInWindow) is DockStackDivider.Capture { return event }
                for panel in Array(self.revealed) {
                    let views = [self.hosts[panel], self.edgeControls[panel]?.view].compactMap { $0 }
                    if !views.contains(where: { $0.bounds.contains($0.convert(event.locationInWindow, from: nil)) }) {
                        DispatchQueue.main.async { [weak self] in self?.dismiss(panel) }
                    }
                }
            } else if event.type == .keyDown && event.keyCode == 48 {
                DispatchQueue.main.async { [weak self] in self?.dismissIfFocusLeft() }
            }
            return event
        }
    }

    private func dismissIfFocusLeft() {
        guard let owner, owner.attachedSheet == nil, NSApp.currentEvent?.type != .rightMouseDown else { return }
        guard let responder = owner.firstResponder as? NSView else { return }
        for panel in Array(revealed) where !isFocusInPanel(responder, panel: panel) { dismiss(panel) }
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

    func resizeStack(to ratio: CGFloat) {
        guard !closing, ratio.isFinite else { return }
        let ratio = Double(min(1, max(0, ratio)))
        guard layout.stackRatio != ratio else { return }
        layout.stackRatio = ratio
    }

    func resizeSide(_ edge: DockPanelEdge, to width: CGFloat) {
        guard !closing, edge == .left || edge == .right, width.isFinite else { return }
        for panel in DockPanelID.allCases where state(panel).edge == edge {
            withState(panel) {
                if $0.bottomSize == nil { $0.bottomSize = $0.size }
                $0.size = max(panel.minimumWidth, width)
            }
        }
    }

    func resize(_ panel: DockPanelID, by delta: CGFloat, renderedWidth: CGFloat? = nil, maximum: CGFloat? = nil, oppositeWidth: CGFloat? = nil) {
        guard !closing, delta.isFinite else { return }
        if let window = windows[panel] {
            let bounds = window.screen?.visibleFrame ?? owner?.screen?.visibleFrame
            guard let bounds else { return }
            var frame = window.frame
            frame.size.width = max(window.minSize.width, frame.width + delta)
            frame.size.height = max(225, frame.height + delta)
            window.setFrame(WorkspaceWindowLayout.fittedFrame(frame, in: bounds), display: true)
        } else if state(panel).edge == .left || state(panel).edge == .right {
            guard let renderedWidth, let maximum, renderedWidth.isFinite, maximum.isFinite else { return }
            let edge = state(panel).edge
            let minimum = DockPanelID.allCases.filter { state($0).edge == edge }.map(\.minimumWidth).max() ?? panel.minimumWidth
            let target = min(maximum, max(minimum, renderedWidth + delta))
            guard abs(target - renderedWidth) > 0.01 else { return }
            if let oppositeWidth, oppositeWidth > 0 {
                resizeSide(edge == .left ? .right : .left, to: oppositeWidth)
            }
            resizeSide(edge, to: target)
        } else {
            withState(panel) { $0.bottomSize = min(490, max(panel.minimumWidth, ($0.bottomSize ?? $0.size) + delta)) }
        }
    }

    func ownerClosed() {
        guard !closing else { return }
        closing = true
        cancelDrag()
        for panel in Array(revealed) { dismiss(panel) }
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

    func beginDrag(_ panel: DockPanelID, at point: NSPoint, from source: NSWindow? = nil) {
        guard !closing, let source = source ?? owner else { return }
        cancelDrag()
        drag = (panel, point, source.windowNumber)
        escapeMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self, let drag = self.drag, event.keyCode == 53, event.windowNumber == drag.windowNumber else { return event }
            self.cancelDrag()
            return nil
        }
    }

    func updateDrag(at point: NSPoint) {
        guard let drag else { return }
        let moved = hypot(point.x - drag.start.x, point.y - drag.start.y) > 6
        guard moved || dragBadge != nil else { return }
        let target = moved ? edge(at: point) : nil
        if preview != target { preview = target }
        dragFeedback = (drag.panel, point)
        let badge = dragBadge ?? DockDragBadge(title: drag.panel.title)
        badge.follow(point)
        if dragBadge == nil {
            dragBadge = badge
            badge.orderFrontRegardless()
        }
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
        dragBadge?.close()
        dragBadge = nil
        dragFeedback = nil
        if preview != nil { preview = nil }
        if let escapeMonitor { NSEvent.removeMonitor(escapeMonitor); self.escapeMonitor = nil }
    }

    func resetLayout() {
        cancelDrag()
        dismissWindows()
        layout.reset()
        for panel in Array(revealed) { dismiss(panel) }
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
        if point.y - frame.minY < Self.bottomDropHeight { return .bottom }
        if point.x - frame.minX < Self.sideDropWidth { return .left }
        if frame.maxX - point.x < Self.sideDropWidth { return .right }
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
private final class WeakDockView {
    weak var view: NSView?
    init(_ view: NSView) { self.view = view }
}

@MainActor
struct DockEdgeControl: NSViewRepresentable {
    let manager: DockPanelHost
    let panel: DockPanelID
    func makeNSView(context: Context) -> NSButton {
        let button = NSButton(title: panel.title, target: context.coordinator, action: #selector(Coordinator.reveal))
        button.setAccessibilityLabel("Reveal \(panel.title)")
        button.setAccessibilityValue("Collapsed")
        return button
    }
    func makeCoordinator() -> Coordinator { Coordinator(manager: manager, panel: panel) }
    func updateNSView(_ button: NSButton, context: Context) {
        button.setAccessibilityValue(manager.isPanelVisible(panel) ? "Revealed" : "Collapsed")
        manager.registerEdgeControl(button, panel: panel)
    }
    final class Coordinator: NSObject {
        let manager: DockPanelHost
        let panel: DockPanelID
        init(manager: DockPanelHost, panel: DockPanelID) { self.manager = manager; self.panel = panel }
        @objc func reveal() { manager.reveal(panel) }
    }
}

@MainActor
final class DockDragBadge: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }

    init(title: String) {
        super.init(contentRect: NSRect(x: 0, y: 0, width: 180, height: 32),
                   styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        isReleasedWhenClosed = false
        isOpaque = false
        backgroundColor = .clear
        hasShadow = true
        hidesOnDeactivate = true
        ignoresMouseEvents = true
        isExcludedFromWindowsMenu = true
        level = .floating
        collectionBehavior = [.fullScreenAuxiliary, .ignoresCycle]
        contentView = NSHostingView(rootView:
            Text(title).font(.headline).lineLimit(1).padding(.horizontal, 10)
                .frame(maxWidth: .infinity, maxHeight: .infinity)
                .background(.regularMaterial, in: RoundedRectangle(cornerRadius: 8))
                .accessibilityHidden(true)
        )
    }

    func follow(_ point: NSPoint) {
        let size = frame.size
        let gap: CGFloat = 14
        let visible = NSScreen.screens.first(where: { $0.frame.contains(point) })?.visibleFrame
        var rect = NSRect(x: point.x + gap, y: point.y - size.height - gap, width: size.width, height: size.height)
        if let visible {
            if rect.maxX > visible.maxX { rect.origin.x = point.x - size.width - gap }
            if rect.minY < visible.minY { rect.origin.y = point.y + gap }
            rect = WorkspaceWindowLayout.fittedFrame(rect, in: visible)
        }
        setFrameOrigin(rect.origin)
    }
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
struct DockSideDivider: NSViewRepresentable {
    let manager: DockPanelHost
    let edge: DockPanelEdge
    let width: CGFloat
    let minimum: CGFloat
    let maximum: CGFloat
    let oppositeWidth: CGFloat
    func makeNSView(context: Context) -> Capture {
        let view = Capture()
        view.wantsLayer = true
        view.layer?.backgroundColor = NSColor.separatorColor.withAlphaComponent(0.15).cgColor
        return view
    }
    func updateNSView(_ view: Capture, context: Context) {
        view.manager = manager; view.edge = edge; view.width = width; view.minimum = minimum; view.maximum = maximum; view.oppositeWidth = oppositeWidth
        view.setAccessibilityElement(true)
        view.setAccessibilityRole(.splitter)
        view.setAccessibilityIdentifier("\(edge.rawValue)-side-resize-divider")
        view.setAccessibilityLabel("Resize \(edge.rawValue) sidebar")
        view.window?.invalidateCursorRects(for: view)
    }
    final class Capture: NSView {
        weak var manager: DockPanelHost?
        var edge = DockPanelEdge.left
        var width: CGFloat = 0, minimum: CGFloat = 0, maximum: CGFloat = 0, oppositeWidth: CGFloat = 0
        private var start: (x: CGFloat, width: CGFloat, opposite: CGFloat, maximum: CGFloat)?
        override var acceptsFirstResponder: Bool { true }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override func hitTest(_ point: NSPoint) -> NSView? { bounds.contains(convert(point, from: superview)) ? self : nil }
        override func resetCursorRects() { addCursorRect(bounds, cursor: .columnResize) }
        override func draw(_ dirtyRect: NSRect) {
            NSColor.separatorColor.setFill()
            NSRect(x: bounds.midX - 0.5, y: 0, width: 1, height: bounds.height).fill()
        }
        override func mouseDown(with event: NSEvent) {
            guard let window = event.window else { return }
            start = (window.convertPoint(toScreen: event.locationInWindow).x, width, oppositeWidth, maximum)
        }
        override func mouseDragged(with event: NSEvent) {
            guard let start, let window = event.window else { return }
            let x = window.convertPoint(toScreen: event.locationInWindow).x
            let delta = (x - start.x) * (edge == .left ? 1 : -1)
            let target = min(start.maximum, max(minimum, start.width + delta))
            guard abs(target - width) > 0.01 else { return }
            let opposite: DockPanelEdge = edge == .left ? .right : .left
            if start.opposite > 0 { manager?.resizeSide(opposite, to: start.opposite) }
            manager?.resizeSide(edge, to: target)
        }
        override func mouseUp(with event: NSEvent) { start = nil }
    }
}

@MainActor
struct DockStackDivider: NSViewRepresentable {
    let manager: DockPanelHost
    let height: CGFloat
    let upper: CGFloat
    let minimum: CGFloat
    func makeNSView(context: Context) -> Capture { Capture() }
    func updateNSView(_ view: Capture, context: Context) {
        view.manager = manager; view.height = height; view.upper = upper; view.minimum = minimum
        view.setAccessibilityElement(true); view.setAccessibilityRole(.splitter)
        view.setAccessibilityLabel("Resize stacked panels")
        view.setAccessibilityOrientation(.horizontal)
        view.setAccessibilityValue("\(Int((height > 0 ? upper / height : 0.5) * 100)) percent")
        view.window?.invalidateCursorRects(for: view)
    }
    final class Capture: NSView {
        weak var manager: DockPanelHost?
        var height: CGFloat = 0, upper: CGFloat = 0, minimum: CGFloat = 0
        private var start: (screenY: CGFloat, upper: CGFloat)?
        override var acceptsFirstResponder: Bool { true }
        override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
        override func resetCursorRects() { addCursorRect(bounds, cursor: .rowResize) }
        override func draw(_ dirtyRect: NSRect) {
            NSColor.separatorColor.setFill()
            NSRect(x: 0, y: bounds.midY - 0.5, width: bounds.width, height: 1).fill()
        }
        override func mouseDown(with event: NSEvent) {
            guard let window = event.window else { return }
            start = (window.convertPoint(toScreen: event.locationInWindow).y, upper)
        }
        override func mouseDragged(with event: NSEvent) {
            guard let start, let window = event.window else { return }
            let screenY = window.convertPoint(toScreen: event.locationInWindow).y
            setUpper(start.upper + start.screenY - screenY)
        }
        override func mouseUp(with event: NSEvent) { start = nil }
        override func keyDown(with event: NSEvent) {
            guard event.modifierFlags.intersection([.command, .control, .option, .shift]).isEmpty,
                  event.keyCode == 125 || event.keyCode == 126 else { super.keyDown(with: event); return }
            setUpper(upper + (event.keyCode == 125 ? 24 : -24))
        }
        private func setUpper(_ target: CGFloat) {
            guard height > minimum * 2 else { return }
            let next = min(height - minimum, max(minimum, target))
            guard abs(next - upper) > 0.01 else { return }
            manager?.resizeStack(to: next / height)
        }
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
        override func mouseDown(with event: NSEvent) { manager?.beginDrag(panel, at: screenPoint(event), from: window) }
        override func mouseDragged(with event: NSEvent) { manager?.updateDrag(at: screenPoint(event)) }
        override func mouseUp(with event: NSEvent) { manager?.finishDrag(at: screenPoint(event)) }
    }
}
