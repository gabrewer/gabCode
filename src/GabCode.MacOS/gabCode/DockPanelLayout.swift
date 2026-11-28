import AppKit

enum DockPanelEdge: String, Codable { case left, right, bottom, floating }
enum DockPanelID { case navigation, review }

struct DockPanelState: Codable, Equatable {
    var edge: DockPanelEdge
    var lastDock: DockPanelEdge
    var pinned: Bool = true
    var size: Double = 240
    var bottomSize: Double? = 240
    var floatingFrame: CGRect?
}

struct DockPanelLayout: Codable, Equatable {
    var navigation: DockPanelState
    var review: DockPanelState
    var stackRatio: Double? = nil
    static let defaultLayout = DockPanelLayout(
        navigation: DockPanelState(edge: .left, lastDock: .left),
        review: DockPanelState(edge: .right, lastDock: .right, size: 290, bottomSize: 290), stackRatio: 0.5
    )
    private mutating func update(_ panel: DockPanelID, _ action: (inout DockPanelState) -> Void) {
        switch panel { case .navigation: action(&navigation); case .review: action(&review) }
    }
    mutating func dock(_ panel: DockPanelID, at edge: DockPanelEdge) {
        guard edge != .floating else { return }
        update(panel) {
            if $0.bottomSize == nil { $0.bottomSize = $0.size }
            $0.edge = edge; $0.lastDock = edge
        }
    }
    mutating func float(_ panel: DockPanelID) {
        update(panel) { $0.edge = .floating }
    }
    mutating func redock(_ panel: DockPanelID) {
        update(panel) { $0.edge = $0.lastDock }
    }
    mutating func setPinned(_ pinned: Bool, panel: DockPanelID) {
        update(panel) { $0.pinned = pinned }
    }
    mutating func reset() { self = .defaultLayout }
}

@MainActor
final class DockPanelLayoutStore {
    private let defaults: UserDefaults
    init(defaults: UserDefaults = .standard) { self.defaults = defaults }
    func key(for workspace: URL) -> String { "dockPanelLayout:" + workspace.standardizedFileURL.path }
    func save(_ layout: DockPanelLayout, workspace: URL) {
        guard workspace.isFileURL, let data = try? JSONEncoder().encode(layout) else { return }
        defaults.set(data, forKey: key(for: workspace))
    }
    func load(workspace: URL, screens: [CGRect]) -> DockPanelLayout {
        guard workspace.isFileURL, let data = defaults.data(forKey: key(for: workspace)), data.count <= 65_536,
              let object = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              Set(object.keys).isSubset(of: Set(["navigation", "review", "stackRatio"])),
              object["navigation"] != nil, object["review"] != nil,
              var layout = try? JSONDecoder().decode(DockPanelLayout.self, from: data) else { return .defaultLayout }
        func valid(_ state: DockPanelState) -> Bool {
            state.size.isFinite && (100...1_000_000).contains(state.size) && (state.bottomSize.map { $0.isFinite && (100...2000).contains($0) } ?? true) && state.lastDock != .floating &&
            (state.floatingFrame.map { $0.origin.x.isFinite && $0.origin.y.isFinite && $0.width.isFinite && $0.height.isFinite && $0.width >= 100 && $0.height >= 100 } ?? true)
        }
        guard valid(layout.navigation), valid(layout.review), layout.stackRatio.map({ $0.isFinite && (0...1).contains($0) }) ?? true else { return .defaultLayout }
        if layout.stackRatio == nil { layout.stackRatio = 0.5 }
        func recover(_ state: inout DockPanelState) {
            if state.edge == .floating {
                guard let frame = state.floatingFrame,
                      screens.contains(where: { $0.contains(frame) }) else {
                    state.edge = state.lastDock
                    state.floatingFrame = nil
                    return
                }
            }
        }
        recover(&layout.navigation)
        recover(&layout.review)
        return layout
    }
}
