import AppKit
@testable import gabCode
import XCTest

@MainActor
final class WorkspaceWindowLayoutTests: XCTestCase {
    func testProjectWindowMinimumIsTheCompleteSidebarAndTerminalWidth() {
        XCTAssertGreaterThanOrEqual(WorkspaceWindowLayout.minimumWidth,
            WorkspaceWindowLayout.sidebarMaximumWidth + WorkspaceWindowLayout.dividerWidth
                + WorkspaceWindowLayout.terminalMinimumWidth + WorkspaceWindowLayout.dividerWidth
                + WorkspaceWindowLayout.reviewIdealWidth,
            "The native minimum must cover both sidebar layout proposals and the retained terminal minimum")
        XCTAssertGreaterThanOrEqual(WorkspaceWindowLayout.defaultWidth, WorkspaceWindowLayout.minimumWidth)
        XCTAssertEqual(
            WorkspaceWindowLayout.minimumWidth,
            WorkspaceWindowLayout.sidebarMaximumWidth + WorkspaceWindowLayout.dividerWidth + WorkspaceWindowLayout.terminalMinimumWidth
                + WorkspaceWindowLayout.dividerWidth + WorkspaceWindowLayout.reviewIdealWidth
        )
        XCTAssertGreaterThanOrEqual(WorkspaceWindowLayout.defaultHeight, WorkspaceWindowLayout.minimumHeight)
    }

    func testSideColumnWidthsRespectAvailableSpaceWithoutFixedMaximum() {
        XCTAssertEqual(WorkspaceWindowLayout.sideColumnWidth(requested: 820, ownMinimum: 190, otherWidth: 290, availableWidth: 1900), 820)
        XCTAssertEqual(WorkspaceWindowLayout.sideColumnWidth(requested: 900, ownMinimum: 190, otherWidth: 290, availableWidth: 1300), 441)
        XCTAssertEqual(WorkspaceWindowLayout.sideColumnWidth(requested: 20, ownMinimum: 190, otherWidth: 290, availableWidth: 1300), 190)
    }

    func testTwoOversizedSavedColumnsLeaveTerminalSpace() {
        let available: CGFloat = 1300
        let left = WorkspaceWindowLayout.sideColumnWidth(requested: 800, ownMinimum: 190, otherWidth: 806, availableWidth: available - 6)
        let right = WorkspaceWindowLayout.sideColumnWidth(requested: 800, ownMinimum: 240, otherWidth: 806, availableWidth: available - 6)
        XCTAssertLessThanOrEqual(left + right + 12 + WorkspaceWindowLayout.terminalMinimumWidth, available)
    }

    func testOversizedRestoredColumnsUseAvailableSpaceFairly() {
        let widths = WorkspaceWindowLayout.sideColumnWidths(leftRequested: 800, rightRequested: 800, leftMinimum: 190, rightMinimum: 240, availableWidth: 1300)
        XCTAssertEqual(widths.left + widths.right, 719, accuracy: 0.1)
        XCTAssertGreaterThan(widths.left, 190)
        XCTAssertGreaterThan(widths.right, 240)
        let maxLeft = WorkspaceWindowLayout.sideColumnWidth(requested: .greatestFiniteMagnitude, ownMinimum: 190, otherWidth: widths.right + 6, availableWidth: 1300 - 6)
        XCTAssertEqual(maxLeft, widths.left, accuracy: 0.1)
    }

    func testNativeWindowReceivesTheCompleteProjectMinimumSize() {
        let window = NSWindow()
        window.contentMinSize = .zero

        WorkspaceWindowLayout.applyMinimumSize(to: window)

        XCTAssertEqual(window.contentMinSize.width, WorkspaceWindowLayout.minimumWidth)
        XCTAssertEqual(window.contentMinSize.height, WorkspaceWindowLayout.minimumHeight)
    }

    func testSidebarWidthClampsToTheAvailableProjectWindowWidth() {
        XCTAssertEqual(
            WorkspaceWindowLayout.sidebarWidth(for: WorkspaceWindowLayout.minimumWidth),
            WorkspaceWindowLayout.sidebarMaximumWidth
        )
        XCTAssertEqual(
            WorkspaceWindowLayout.sidebarWidth(
                for: WorkspaceWindowLayout.sidebarIdealWidth
                    + WorkspaceWindowLayout.dividerWidth
                    + WorkspaceWindowLayout.terminalMinimumWidth
                    + WorkspaceWindowLayout.dividerWidth
                    + WorkspaceWindowLayout.reviewMinimumWidth
            ),
            WorkspaceWindowLayout.sidebarIdealWidth
        )
        XCTAssertEqual(
            WorkspaceWindowLayout.sidebarWidth(for: WorkspaceWindowLayout.defaultWidth + 2_000),
            WorkspaceWindowLayout.sidebarMaximumWidth
        )
    }

    func testTerminalAreaKeepsItsMinimumAfterTheSidebarAtWindowMinimum() {
        let width = WorkspaceWindowLayout.minimumWidth
        let remaining = width - WorkspaceWindowLayout.sidebarWidth(for: width) - WorkspaceWindowLayout.dividerWidth
            - WorkspaceWindowLayout.reviewMinimumWidth - WorkspaceWindowLayout.dividerWidth

        XCTAssertGreaterThanOrEqual(remaining, WorkspaceWindowLayout.terminalMinimumWidth)
        XCTAssertGreaterThanOrEqual(width - WorkspaceWindowLayout.sidebarMaximumWidth - WorkspaceWindowLayout.dividerWidth
            - WorkspaceWindowLayout.reviewIdealWidth - WorkspaceWindowLayout.dividerWidth,
            WorkspaceWindowLayout.terminalMinimumWidth)
    }

    func testFrameFittingMovesOnlyOverflowingRestoredWindowIntoVisibleFrame() {
        let visible = NSRect(x: 0, y: 0, width: 1_440, height: 900)
        let alreadyVisible = NSRect(x: 100, y: 100, width: WorkspaceWindowLayout.minimumWidth, height: 640)
        let offscreenLeft = NSRect(x: -80, y: 100, width: WorkspaceWindowLayout.minimumWidth, height: 640)

        XCTAssertEqual(WorkspaceWindowLayout.fittedFrame(alreadyVisible, in: visible), alreadyVisible)
        XCTAssertEqual(WorkspaceWindowLayout.fittedFrame(offscreenLeft, in: visible).minX, visible.minX)
    }
}
