import AppKit
import SwiftUI

enum WorkspaceWindowLayout {
    // Reserve both native sidebar proposals plus the terminal's minimum. A narrower
    // NSWindow may stay resizable while silently placing sidebar controls offscreen.
    static let minimumWidth: CGFloat = sidebarMaximumWidth + dividerWidth + terminalMinimumWidth
        + dividerWidth + reviewIdealWidth
    static let minimumHeight: CGFloat = 640
    static let sidebarMinimumWidth: CGFloat = 190
    static let sidebarIdealWidth: CGFloat = 240
    static let sidebarMaximumWidth: CGFloat = 300
    static let dividerWidth: CGFloat = 1
    static let reviewMinimumWidth: CGFloat = 240
    static let reviewIdealWidth: CGFloat = 290
    static let terminalMinimumWidth: CGFloat = 569
    static let defaultWidth: CGFloat = 1_180
    static let defaultHeight: CGFloat = 720

    static func sideColumnWidths(leftRequested: CGFloat, rightRequested: CGFloat, leftMinimum: CGFloat, rightMinimum: CGFloat, availableWidth: CGFloat) -> (left: CGFloat, right: CGFloat) {
        let budget = max(leftMinimum + rightMinimum, availableWidth - terminalMinimumWidth - 12)
        let left = max(leftMinimum, leftRequested), right = max(rightMinimum, rightRequested)
        let extra = max(0, budget - leftMinimum - rightMinimum)
        let desired = max(0, left - leftMinimum) + max(0, right - rightMinimum)
        guard desired > extra, desired > 0 else { return (left, right) }
        return (leftMinimum + extra * max(0, left - leftMinimum) / desired,
                rightMinimum + extra * max(0, right - rightMinimum) / desired)
    }

    static func sideColumnWidth(requested: CGFloat, ownMinimum: CGFloat, otherWidth: CGFloat, availableWidth: CGFloat) -> CGFloat {
        guard requested.isFinite, ownMinimum.isFinite, otherWidth.isFinite, availableWidth.isFinite else { return 0 }
        let maximum = max(ownMinimum, availableWidth - otherWidth - terminalMinimumWidth)
        return min(maximum, max(ownMinimum, requested))
    }

    static func sidebarWidth(for windowWidth: CGFloat) -> CGFloat {
        min(
            sidebarMaximumWidth,
            max(sidebarMinimumWidth, windowWidth - terminalMinimumWidth - reviewMinimumWidth - 2 * dividerWidth)
        )
    }

    static func fittedFrame(_ frame: NSRect, in visibleFrame: NSRect) -> NSRect {
        let fittedSize = NSSize(
            width: min(frame.width, visibleFrame.width),
            height: min(frame.height, visibleFrame.height)
        )
        let fittedOrigin = NSPoint(
            x: min(max(frame.minX, visibleFrame.minX), visibleFrame.maxX - fittedSize.width),
            y: min(max(frame.minY, visibleFrame.minY), visibleFrame.maxY - fittedSize.height)
        )
        return NSRect(origin: fittedOrigin, size: fittedSize)
    }

    static func applyMinimumSize(to window: NSWindow) {
        window.contentMinSize = NSSize(width: minimumWidth, height: minimumHeight)
        guard !window.styleMask.contains(.fullScreen), let screen = window.screen ?? NSScreen.main else { return }

        let fittedFrame = fittedFrame(window.frame, in: screen.visibleFrame)
        guard fittedFrame != window.frame else { return }
        window.setFrame(fittedFrame, display: true)
    }
}

@MainActor
struct WindowMinimumSizeBridge: NSViewRepresentable {
    final class Coordinator {
        weak var configuredWindow: NSWindow?
    }

    func makeCoordinator() -> Coordinator { Coordinator() }

    func makeNSView(context: Context) -> NSView {
        let view = NSView(frame: .zero)
        apply(to: view, coordinator: context.coordinator)
        return view
    }

    func updateNSView(_ view: NSView, context: Context) {
        apply(to: view, coordinator: context.coordinator)
    }

    private func apply(to view: NSView, coordinator: Coordinator) {
        DispatchQueue.main.async {
            guard let window = view.window, coordinator.configuredWindow !== window else { return }
            coordinator.configuredWindow = window
            WorkspaceWindowLayout.applyMinimumSize(to: window)
            #if DEBUG
            let environment = ProcessInfo.processInfo.environment
            if let suite = environment["GABCODE_UI_TEST_PREFERENCE_SUITE"], !suite.isEmpty,
               let fixture = environment["GABCODE_UI_TEST_WINDOW_WIDTH"],
               fixture == "default" || fixture == "minimum" || fixture == "wide" {
                // Use content size rather than a scene default, which restoration can override.
                var size = window.contentRect(forFrameRect: window.frame).size
                size.width = fixture == "minimum" ? window.contentMinSize.width : fixture == "wide" ? 1_600 : WorkspaceWindowLayout.defaultWidth
                window.setContentSize(size)
                if let screen = window.screen ?? NSScreen.main {
                    window.setFrame(WorkspaceWindowLayout.fittedFrame(window.frame, in: screen.visibleFrame), display: true)
                }
            }
            #endif
        }
    }
}
