import Combine
import Darwin
import Foundation

/// Watches the containing directory because atomic replacement changes the file inode.
/// Bounded reconciliation also covers a missing/replaced directory and missing target files.
@MainActor
final class WorktreeReferencesObserver: ObservableObject {
    @Published private(set) var references: WorktreeReferences = .empty
    @Published private(set) var readFailed = false
    @Published private(set) var missingFiles: Set<URL> = []
    private let store: WorktreeReferenceStore
    private let workspaceURL: URL
    private let worktreeURL: URL
    private var source: DispatchSourceFileSystemObject?
    private var timer: Timer?
    private var notification: NSObjectProtocol?
    private var generation = 0

    init(store: WorktreeReferenceStore, workspaceURL: URL, worktreeURL: URL) {
        self.store = store
        self.workspaceURL = workspaceURL
        self.worktreeURL = worktreeURL
    }

    @discardableResult
    func start() -> Bool {
        guard timer == nil else { return false }
        refresh()
        startWatching()
        let currentGeneration = generation
        notification = NotificationCenter.default.addObserver(forName: .gabCodeReferencesChanged, object: nil, queue: .main) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.generation == currentGeneration else { return }
                self.refresh()
            }
        }
        timer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.generation == currentGeneration else { return }
                self.refresh()
                self.startWatching()
            }
        }
        return true
    }

    private func startWatching() {
        guard source == nil, let directory = store.observationDirectoryURL else { return }
        let fd = open(directory.path, O_EVTONLY | O_CLOEXEC)
        guard fd >= 0 else { return }
        let watcher = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: [.write, .delete, .rename, .revoke], queue: .main)
        let currentGeneration = generation
        watcher.setEventHandler { [weak self] in
            Task { @MainActor in
                guard let self, self.generation == currentGeneration else { return }
                if let events = self.source?.data, !events.intersection([.delete, .rename, .revoke]).isEmpty {
                    self.source?.cancel()
                    self.source = nil
                }
                self.refresh()
            }
        }
        watcher.setCancelHandler { close(fd) }
        source = watcher
        watcher.resume()
    }

    private func refresh() {
        do {
            let next = try store.strictReferences(for: workspaceURL, worktreeURL: worktreeURL)
            if next != references { references = next }
            if readFailed { readFailed = false }
        } catch {
            if !readFailed { readFailed = true }
        }
        let nextMissing = Set(references.markdownURLs.filter { !WorktreeReferenceLauncher.isExistingMarkdownFile($0) })
        if nextMissing != missingFiles { missingFiles = nextMissing }
    }

    func stop() {
        generation += 1
        timer?.invalidate()
        timer = nil
        if let notification { NotificationCenter.default.removeObserver(notification) }
        notification = nil
        source?.cancel()
        source = nil
    }

    deinit {
        timer?.invalidate()
        if let notification { NotificationCenter.default.removeObserver(notification) }
        source?.cancel()
    }
}
