import AppKit
@testable import gabCode
import SwiftUI
import XCTest

@MainActor
final class DockPanelHostTests: XCTestCase {
    func testFloatCloseAndOwnerCloseHaveDistinctPersistence() throws {
        let suite = "dock-host-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let owner = NSWindow(contentRect: NSRect(x: 100, y: 100, width: 1000, height: 700), styleMask: [.titled], backing: .buffered, defer: false)
        owner.isReleasedWhenClosed = false
        defer { owner.close() }
        let workspace = URL(fileURLWithPath: "/tmp/dock-host.gabcode-workspace")
        let host = DockPanelHost()
        host.configure(owner: owner, workspace: workspace, defaults: defaults)
        let retained = host.host(.review, content: AnyView(Text("Review")))
        host.float(.review)
        let floating = try XCTUnwrap(owner.childWindows?.first)
        XCTAssertTrue(floating.contentView === retained)
        floating.close()
        XCTAssertEqual(host.state(.review).edge, .right)
        host.float(.review)
        host.ownerClosed()
        let saved = DockPanelLayoutStore(defaults: defaults).load(workspace: workspace, screens: NSScreen.screens.map(\.visibleFrame))
        XCTAssertEqual(saved.review.edge, .floating)
        XCTAssertNotNil(saved.review.floatingFrame)
        XCTAssertTrue(owner.childWindows?.isEmpty ?? true)
    }

    func testOwnerCloseReleasesRetainedPanelAndKeyChildRoutesToOwner() throws {
        let owner = NSWindow(contentRect: NSRect(x: 100, y: 100, width: 1000, height: 700), styleMask: [.titled], backing: .buffered, defer: false)
        owner.isReleasedWhenClosed = false
        defer { owner.close() }
        var manager: DockPanelHost? = DockPanelHost()
        weak var weakManager = manager
        manager?.configure(owner: owner, workspace: URL(fileURLWithPath: "/tmp/release-\(UUID()).gabcode-workspace"), defaults: .standard)
        let retained = try XCTUnwrap(manager).host(.review, content: AnyView(Text("Review")))
        manager?.float(.review)
        let child = try XCTUnwrap(owner.childWindows?.first)
        XCTAssertTrue(child.contentView === retained)
        manager?.ownerClosed()
        manager = nil
        XCTAssertNil(weakManager)
    }

    func testRevealMonitorDoesNotConsumeEscapeFromAnotherWindow() throws {
        let owner = NSWindow(); owner.isReleasedWhenClosed = false
        let other = NSWindow(); other.isReleasedWhenClosed = false
        defer { owner.close(); other.close() }
        let host = DockPanelHost()
        host.configure(owner: owner, workspace: URL(fileURLWithPath: "/tmp/focus-\(UUID()).gabcode-workspace"), defaults: .standard)
        host.setPinned(false, panel: .navigation)
        host.reveal(.navigation)
        let event = try XCTUnwrap(NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: [], timestamp: 0, windowNumber: other.windowNumber, context: nil, characters: "\u{1b}", charactersIgnoringModifiers: "\u{1b}", isARepeat: false, keyCode: 53))
        NSApp.sendEvent(event)
        XCTAssertTrue(host.isPanelVisible(.navigation), "Another workspace must not dismiss this reveal")
        host.ownerClosed()
    }

    func testTwoWindowsSaveOnlyTheirOwnSnapshotOnClose() throws {
        let suite = "dock-two-window-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let workspace = URL(fileURLWithPath: "/tmp/two-windows.gabcode-workspace")
        let first = NSWindow(); first.isReleasedWhenClosed = false
        let second = NSWindow(); second.isReleasedWhenClosed = false
        defer { first.close(); second.close() }
        let a = DockPanelHost(), b = DockPanelHost()
        a.configure(owner: first, workspace: workspace, defaults: defaults)
        b.configure(owner: second, workspace: workspace, defaults: defaults)
        a.dock(.navigation, edge: .right)
        b.dock(.review, edge: .left)
        XCTAssertEqual(a.state(.review).edge, .right)
        XCTAssertEqual(b.state(.navigation).edge, .left)
        a.ownerClosed(); b.ownerClosed()
        let loaded = DockPanelLayoutStore(defaults: defaults).load(workspace: workspace, screens: [])
        XCTAssertEqual(loaded.navigation.edge, .left)
        XCTAssertEqual(loaded.review.edge, .left)
    }

    func testAutoHideRequiresFreshRevealAndPinKeepsPanelOpen() {
        let owner = NSWindow(); owner.isReleasedWhenClosed = false
        defer { owner.close() }
        let host = DockPanelHost()
        host.configure(owner: owner, workspace: URL(fileURLWithPath: "/tmp/autohide-\(UUID()).gabcode-workspace"), defaults: .standard)
        host.setPinned(false, panel: .navigation)
        XCTAssertFalse(host.isPanelVisible(.navigation))
        XCTAssertTrue(host.isPanelVisible(.review))
        host.reveal(.navigation)
        XCTAssertTrue(host.isPanelVisible(.navigation))
        host.dismiss(.navigation)
        XCTAssertFalse(host.isPanelVisible(.navigation))
        host.reveal(.navigation)
        host.setPinned(true, panel: .navigation)
        XCTAssertFalse(host.revealed.contains(.navigation), "Pin clears temporary monitoring")
        XCTAssertTrue(host.isPanelVisible(.navigation))
        host.dismiss(.navigation)
        XCTAssertTrue(host.isPanelVisible(.navigation))
    }

    func testDraggingDividerMovesWidthWithRealAppKitEvents() throws {
        let suite = "pointer-side-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let owner = NSWindow(contentRect: NSRect(x: 100, y: 100, width: 1600, height: 700), styleMask: [.titled], backing: .buffered, defer: false)
        owner.isReleasedWhenClosed = false
        defer { owner.close() }
        let manager = DockPanelHost()
        manager.configure(owner: owner, workspace: URL(fileURLWithPath: "/tmp/pointer.gabcode-workspace"), defaults: defaults)
        let view = DockSideDivider.Capture(frame: NSRect(x: 240, y: 0, width: 6, height: 400))
        view.manager = manager; view.edge = .left; view.width = 240; view.minimum = 190; view.maximum = 700
        owner.contentView?.addSubview(view)
        func event(_ type: NSEvent.EventType, x: CGFloat) throws -> NSEvent {
            try XCTUnwrap(NSEvent.mouseEvent(with: type, location: NSPoint(x: x, y: 100), modifierFlags: [], timestamp: 0, windowNumber: owner.windowNumber, context: nil, eventNumber: 0, clickCount: 1, pressure: 1))
        }
        view.mouseDown(with: try event(.leftMouseDown, x: 243))
        view.mouseDragged(with: try event(.leftMouseDragged, x: 323))
        XCTAssertEqual(manager.state(.navigation).size, 320, accuracy: 0.1)
    }

    func testSideSizingDoesNotChangeBottomSizing() {
        let owner = NSWindow(); owner.isReleasedWhenClosed = false
        defer { owner.close() }
        let host = DockPanelHost()
        host.configure(owner: owner, workspace: URL(fileURLWithPath: "/tmp/bottom-size-\(UUID()).gabcode-workspace"), defaults: .standard)
        let bottomSize = host.state(.navigation).bottomSize
        host.resizeSide(.left, to: 700)
        host.dock(.navigation, edge: .bottom)
        XCTAssertEqual(host.state(.navigation).bottomSize, bottomSize)
    }

    func testSideResizeIsContinuousSharedAndPersisted() throws {
        let suite = "side-resize-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let owner = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 2000, height: 800), styleMask: [.titled], backing: .buffered, defer: false)
        owner.isReleasedWhenClosed = false
        defer { owner.close() }
        let workspace = URL(fileURLWithPath: "/tmp/side-sizing.gabcode-workspace")
        let host = DockPanelHost()
        host.configure(owner: owner, workspace: workspace, defaults: defaults)
        host.dock(.review, edge: .left)
        host.resizeSide(.left, to: 723.5)
        XCTAssertEqual(host.state(.navigation).size, 723.5)
        XCTAssertEqual(host.state(.review).size, 723.5)
        host.ownerClosed()
        let stored = DockPanelLayoutStore(defaults: defaults).load(workspace: workspace, screens: [])
        XCTAssertEqual(stored.navigation.size, 723.5)
        XCTAssertEqual(stored.review.size, 723.5)
        var reset = stored; reset.reset()
        XCTAssertEqual(reset, .defaultLayout)
    }

    func testCancelAndSharedEdgeMovesDoNotMutateOtherPanel() {
        let owner = NSWindow(contentRect: NSRect(x: 100, y: 100, width: 1000, height: 700), styleMask: [.titled], backing: .buffered, defer: false)
        owner.isReleasedWhenClosed = false
        defer { owner.close() }
        let host = DockPanelHost()
        host.configure(owner: owner, workspace: URL(fileURLWithPath: "/tmp/cancel-\(UUID()).gabcode-workspace"), defaults: .standard)
        host.beginDrag(.navigation, at: NSPoint(x: 300, y: 300))
        host.cancelDrag()
        host.finishDrag(at: NSPoint(x: 4000, y: 4000))
        XCTAssertEqual(host.state(.navigation).edge, .left)
        host.dock(.review, edge: .left)
        XCTAssertEqual(host.state(.navigation).edge, .left)
        XCTAssertEqual(host.state(.review).edge, .left)
    }
}
