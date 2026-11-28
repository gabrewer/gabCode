import AppKit
@testable import gabCode
import XCTest

@MainActor
final class DockPanelLayoutTests: XCTestCase {
    func testSharedFixtureInventoryIsExplicit() throws {
        let fixtureURL = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("tests/fixtures/dockable-panels/cases.json")
        let document = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: fixtureURL)) as? [String: Any])
        let cases = try XCTUnwrap(document["cases"] as? [[String: Any]])
        let ids = try cases.map { try XCTUnwrap($0["id"] as? String) }
        let expected: Set<String> = ["move-navigation-right", "move-review-left", "dock-bottom", "cancel-drag", "float-and-redock", "float-close-redocks", "owner-close-persists-floating", "side-edge-sharing", "bottom-edge-sharing", "independent-collapse-reveal", "keyboard-reveal-focus-dismiss", "pin-revealed-panel", "resize", "two-windows-last-close", "unavailable-monitor", "invalid-preferences", "reset-layout", "narrow-window", "review-refresh-in-flight"]
        XCTAssertEqual(Set(ids), expected)
        XCTAssertEqual(ids.count, expected.count)
        // Inventory only: UI/interaction cases remain unverified, not fixture passes.
    }

    func testFixtureCasesHaveExplicitModelDisposition() throws {
        let fixtureURL = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("tests/fixtures/dockable-panels/cases.json")
        let document = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: fixtureURL)) as? [String: Any])
        let cases = try XCTUnwrap(document["cases"] as? [[String: Any]])
        for item in cases {
            let id = try XCTUnwrap(item["id"] as? String)
            var layout = DockPanelLayout.defaultLayout
            switch id {
            case "move-navigation-right":
                layout.dock(.navigation, at: .right)
                XCTAssertEqual(layout.navigation.edge, .right, id)
                XCTAssertEqual(layout.review.edge, .right, id)
            case "move-review-left":
                layout.dock(.review, at: .left)
                XCTAssertEqual(layout.review.edge, .left, id)
            case "dock-bottom", "bottom-edge-sharing":
                layout.dock(.navigation, at: .bottom); layout.dock(.review, at: .bottom)
                XCTAssertEqual(layout.navigation.edge, .bottom, id); XCTAssertEqual(layout.review.edge, .bottom, id)
            case "side-edge-sharing":
                layout.dock(.review, at: .left)
                XCTAssertEqual(layout.navigation.edge, layout.review.edge, id)
            case "float-and-redock", "float-close-redocks":
                layout.float(.review)
                XCTAssertEqual(layout.review.edge, .floating, id)
                layout.redock(.review)
                XCTAssertEqual(layout.review.edge, .right, id)
            case "owner-close-persists-floating":
                layout.float(.review)
                XCTAssertEqual(layout.review.lastDock, .right, id)
            case "independent-collapse-reveal", "keyboard-reveal-focus-dismiss", "pin-revealed-panel":
                layout.setPinned(false, panel: .navigation)
                XCTAssertFalse(layout.navigation.pinned, id)
                XCTAssertTrue(layout.review.pinned, id)
                layout.setPinned(true, panel: .navigation)
                XCTAssertTrue(layout.navigation.pinned, id)
            case "resize":
                layout.navigation.size = 320
                XCTAssertEqual(layout.navigation.size, 320, id)
            case "two-windows-last-close":
                var another = layout; another.dock(.review, at: .left)
                XCTAssertEqual(layout.review.edge, .right, id)
                XCTAssertEqual(another.review.edge, .left, id)
            case "reset-layout":
                layout.float(.navigation); layout.setPinned(false, panel: .review)
                layout.reset()
                XCTAssertEqual(layout, .defaultLayout, id)
            case "unavailable-monitor", "invalid-preferences":
                let suite = "dock-fixture-\(UUID())"
                let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
                defer { defaults.removePersistentDomain(forName: suite) }
                let store = DockPanelLayoutStore(defaults: defaults)
                let workspace = URL(fileURLWithPath: "/tmp/fixture-workspace.gabcode-workspace")
                if id == "unavailable-monitor" {
                    layout.float(.review)
                    layout.review.floatingFrame = CGRect(x: 5000, y: 5000, width: 400, height: 300)
                    store.save(layout, workspace: workspace)
                    XCTAssertEqual(store.load(workspace: workspace, screens: [CGRect(x: 0, y: 0, width: 1440, height: 900)]).review.edge, .right, id)
                } else {
                    defaults.set(Data("invalid".utf8), forKey: store.key(for: workspace))
                    XCTAssertEqual(store.load(workspace: workspace, screens: []), .defaultLayout, id)
                }
            case "cancel-drag", "narrow-window", "review-refresh-in-flight":
                // No drag, native geometry or review state exists at this isolated model layer.
                // These cases remain explicitly NOT CHECKED until the host is tested.
                XCTAssertEqual(layout.navigation.edge, .left, id)
                XCTAssertEqual(layout.review.edge, .right, id)
            default:
                XCTFail("Unhandled shared case: \(id)")
            }
        }
    }

    func testStackRatioPersistenceAndLegacyMigration() throws {
        let suite = "stack-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = DockPanelLayoutStore(defaults: defaults)
        let url = URL(fileURLWithPath: "/tmp/stack.gabcode-workspace")
        var layout = DockPanelLayout.defaultLayout
        layout.stackRatio = 0.7
        store.save(layout, workspace: url)
        XCTAssertEqual(store.load(workspace: url, screens: []).stackRatio, 0.7)
        var object = try XCTUnwrap(JSONSerialization.jsonObject(with: JSONEncoder().encode(layout)) as? [String: Any])
        object.removeValue(forKey: "stackRatio")
        defaults.set(try JSONSerialization.data(withJSONObject: object), forKey: store.key(for: url))
        XCTAssertEqual(store.load(workspace: url, screens: []).stackRatio, 0.5)
        layout.reset(); XCTAssertEqual(layout.stackRatio, 0.5)
    }

    func testDefaultsAndIndependentLastClose() throws {
        let suite = "dock-layout-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = DockPanelLayoutStore(defaults: defaults)
        let url = URL(fileURLWithPath: "/tmp/workspace ü.gabcode-workspace")
        var first = store.load(workspace: url, screens: [NSRect(x: 0, y: 0, width: 1440, height: 900)])
        var second = first
        XCTAssertEqual(first.navigation.edge, .left)
        XCTAssertEqual(first.review.edge, .right)
        first.navigation.edge = .right
        second.review.edge = .bottom
        store.save(first, workspace: url)
        store.save(second, workspace: url)
        XCTAssertEqual(store.load(workspace: url, screens: [NSRect(x: 0, y: 0, width: 1440, height: 900)]), second)
        XCTAssertEqual(first.review.edge, .right)
    }

    func testMissingDisplayRedocksAndBadDimensionsRecover() throws {
        let suite = "dock-layout-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = DockPanelLayoutStore(defaults: defaults)
        let url = URL(fileURLWithPath: "/tmp/layout.gabcode-workspace")
        var layout = DockPanelLayout.defaultLayout
        layout.review.edge = .floating
        layout.review.floatingFrame = CGRect(x: 5000, y: 5000, width: 400, height: 400)
        store.save(layout, workspace: url)
        XCTAssertEqual(store.load(workspace: url, screens: [CGRect(x: 0, y: 0, width: 800, height: 600)]).review.edge, .right)
        layout.review.size = -1
        store.save(layout, workspace: url)
        XCTAssertEqual(store.load(workspace: url, screens: []), .defaultLayout)
    }

    func testPartlyOffscreenAndMissingFramesRecover() throws {
        let suite = "dock-layout-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = DockPanelLayoutStore(defaults: defaults)
        let workspace = URL(fileURLWithPath: "/tmp/partly-offscreen.gabcode-workspace")
        var layout = DockPanelLayout.defaultLayout
        layout.review.edge = .floating
        layout.review.floatingFrame = CGRect(x: 790, y: 0, width: 300, height: 300)
        store.save(layout, workspace: workspace)
        XCTAssertEqual(store.load(workspace: workspace, screens: [CGRect(x: 0, y: 0, width: 800, height: 600)]).review.edge, .right)
        layout.review.floatingFrame = nil
        store.save(layout, workspace: workspace)
        XCTAssertEqual(store.load(workspace: workspace, screens: []).review.edge, .right)
    }

    func testUnknownPanelsAndOversizedPayloadAreRejected() throws {
        let suite = "dock-layout-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = DockPanelLayoutStore(defaults: defaults)
        let url = URL(fileURLWithPath: "/tmp/layout-validation.gabcode-workspace")
        var layout = DockPanelLayout.defaultLayout
        layout.navigation.edge = .right
        var json = try XCTUnwrap(JSONSerialization.jsonObject(with: JSONEncoder().encode(layout)) as? [String: Any])
        json["other-panel"] = json["navigation"]
        defaults.set(try JSONSerialization.data(withJSONObject: json), forKey: store.key(for: url))
        XCTAssertEqual(store.load(workspace: url, screens: []), .defaultLayout)
        defaults.set(Data(repeating: 32, count: 65537), forKey: store.key(for: url))
        XCTAssertEqual(store.load(workspace: url, screens: []), .defaultLayout)
    }

    func testCorruptPreferencesRecoverToDefaults() throws {
        let suite = "dock-layout-test-\(UUID())"
        let defaults = try XCTUnwrap(UserDefaults(suiteName: suite))
        defer { defaults.removePersistentDomain(forName: suite) }
        let store = DockPanelLayoutStore(defaults: defaults)
        let url = URL(fileURLWithPath: "/tmp/workspace.gabcode-workspace")
        defaults.set(Data("not json".utf8), forKey: store.key(for: url))
        XCTAssertEqual(store.load(workspace: url, screens: []), .defaultLayout)
    }
}
