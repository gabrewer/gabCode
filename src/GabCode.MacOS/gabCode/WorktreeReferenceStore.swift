import Foundation
import Darwin

struct GitHubIssueReference: Equatable, Codable {
    let url: URL
    let owner: String
    let repository: String
    let number: Int

    var displayIdentity: String { "\(owner)/\(repository)#\(number)" }

    init?(urlString: String) {
        guard let suppliedURL = URL(string: urlString.trimmingCharacters(in: .whitespacesAndNewlines)),
              let components = URLComponents(url: suppliedURL, resolvingAgainstBaseURL: false),
              components.scheme?.lowercased() == "https", components.host?.lowercased() == "github.com",
              components.user == nil, components.password == nil, components.port == nil else { return nil }
        let path = components.percentEncodedPath.split(separator: "/", omittingEmptySubsequences: true)
        guard path.count == 4, path[2] == "issues",
              let owner = String(path[0]).removingPercentEncoding,
              let repository = String(path[1]).removingPercentEncoding,
              Self.validComponent(owner), Self.validComponent(repository),
              let number = Int(path[3]), number > 0 else { return nil }
        self.owner = owner
        self.repository = repository
        self.number = number
        url = URL(string: "https://github.com/\(owner)/\(repository)/issues/\(number)")!
    }

    private static func validComponent(_ value: String) -> Bool {
        !value.isEmpty && value.unicodeScalars.allSatisfy {
            CharacterSet.alphanumerics.contains($0) || $0 == "-" || $0 == "_" || $0 == "."
        }
    }

    func hasSameIdentity(as other: Self) -> Bool {
        owner.lowercased() == other.owner.lowercased() &&
        repository.lowercased() == other.repository.lowercased() && number == other.number
    }
}

struct WorktreeReferences: Equatable {
    var markdownURLs: [URL] = []
    var issues: [GitHubIssueReference] = []
    var markdownURL: URL? { markdownURLs.first }
    var issue: GitHubIssueReference? { issues.first }
    static let empty = WorktreeReferences()
}

enum WorktreeReferenceKind { case markdown, issue }
enum WorktreeReferenceStatus { case added, alreadyAttached, removed, notAttached }
enum WorktreeReferenceStoreError: Error { case invalidReference, unavailableContext, storageFailure }

@MainActor
final class WorktreeReferenceStore {
    static let storageKey = "worktreeReferences.v1"
    private static let collectionKey = "worktreeReferences.v2"

    private struct Record: Codable {
        let workspacePath: String
        let worktreePath: String
        var markdownPath: String? = nil
        var issueURL: String? = nil
        var markdownPaths: [String]? = nil
        var issueURLs: [String]? = nil
    }
    private struct Key: Hashable {
        let workspacePath: String
        let worktreePath: String
    }
    private let defaults: UserDefaults
    private let fileURL: URL?
    var observationDirectoryURL: URL? { fileURL?.deletingLastPathComponent() }
    private let beforePersist: () throws -> Void

    init(defaults: UserDefaults = .standard, storageFileURL: URL? = nil, beforePersist: @escaping () throws -> Void = {}) {
        self.defaults = defaults
        self.fileURL = storageFileURL ?? (defaults === UserDefaults.standard ? Self.defaultStorageFileURL : nil)
        self.beforePersist = beforePersist
    }

    private static var defaultStorageFileURL: URL {
        URL(fileURLWithPath: NSHomeDirectory(), isDirectory: true)
            .appendingPathComponent("Library/Application Support/gabCode/Worktree References", isDirectory: true)
            .appendingPathComponent("references.json")
    }

    // All cooperating production processes lock a separate, stable inode across read/modify/replace.
    private func transaction<T>(_ body: () throws -> T) throws -> T {
        guard let fileURL else { return try body() }
        let directory = fileURL.deletingLastPathComponent()
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        let fd = open(fileURL.appendingPathExtension("lock").path, O_CREAT | O_RDWR | O_CLOEXEC | O_NOFOLLOW, S_IRUSR | S_IWUSR)
        guard fd >= 0 else { throw WorktreeReferenceStoreError.storageFailure }
        defer { close(fd) }
        let deadline = DispatchTime.now() + .seconds(1)
        while flock(fd, LOCK_EX | LOCK_NB) != 0 {
            guard (errno == EWOULDBLOCK || errno == EINTR), DispatchTime.now() < deadline else {
                throw WorktreeReferenceStoreError.storageFailure
            }
            Thread.sleep(forTimeInterval: 0.01)
        }
        defer { flock(fd, LOCK_UN) }
        return try body()
    }

    private func load(strict: Bool = true) throws -> [Key: WorktreeReferences] {
        func preferenceData(_ key: String) throws -> Data? {
            guard let value = defaults.object(forKey: key) else { return nil }
            guard let bytes = value as? Data else { throw WorktreeReferenceStoreError.storageFailure }
            return bytes
        }
        let data: Data?
        if let fileURL {
            var info = stat()
            if lstat(fileURL.path, &info) == 0 {
                guard info.st_mode & S_IFMT == S_IFREG else { throw WorktreeReferenceStoreError.storageFailure }
                data = try Data(contentsOf: fileURL)
            } else {
                guard errno == ENOENT else { throw WorktreeReferenceStoreError.storageFailure }
                data = try preferenceData(Self.storageKey)
            }
        } else {
            data = try preferenceData(Self.collectionKey) ?? preferenceData(Self.storageKey)
        }
        guard let data else { return [:] }
        let records = try JSONDecoder().decode([Record].self, from: data)
        var result: [Key: WorktreeReferences] = [:]
        for record in records {
            guard record.workspacePath.hasPrefix("/"), record.worktreePath.hasPrefix("/") else {
                throw WorktreeReferenceStoreError.storageFailure
            }
            let key = Key(workspacePath: URL(fileURLWithPath: record.workspacePath).standardizedFileURL.path,
                          worktreePath: URL(fileURLWithPath: record.worktreePath).standardizedFileURL.path)
            guard result[key] == nil else { throw WorktreeReferenceStoreError.storageFailure }
            var refs = WorktreeReferences.empty
            for path in record.markdownPaths ?? record.markdownPath.map({ [$0] }) ?? [] {
                guard let url = Self.markdown(path) else {
                    if strict { throw WorktreeReferenceStoreError.storageFailure }
                    continue
                }
                refs.markdownURLs.append(url)
            }
            for value in record.issueURLs ?? record.issueURL.map({ [$0] }) ?? [] {
                guard let issue = GitHubIssueReference(urlString: value) else {
                    if strict { throw WorktreeReferenceStoreError.storageFailure }
                    continue
                }
                refs.issues.append(issue)
            }
            result[key] = refs
        }
        return result
    }

    private func persist(_ associations: [Key: WorktreeReferences], isContextValid: () -> Bool = { true }) throws {
        let records = associations.map { key, refs in
            Record(workspacePath: key.workspacePath, worktreePath: key.worktreePath,
                   markdownPaths: refs.markdownURLs.map(\.path), issueURLs: refs.issues.map { $0.url.absoluteString })
        }
        let data = try JSONEncoder().encode(records)
        try beforePersist()
        guard isContextValid() else { throw WorktreeReferenceStoreError.unavailableContext }
        if let fileURL {
            try data.write(to: fileURL, options: .atomic)
        } else {
            defaults.set(data, forKey: Self.collectionKey)
        }
    }

    private func key(_ workspace: URL, _ worktree: URL) -> Key {
        Key(workspacePath: workspace.standardizedFileURL.path, worktreePath: worktree.standardizedFileURL.path)
    }

    func references(for workspaceURL: URL, worktreeURL: URL) -> WorktreeReferences {
        (try? transaction { try load(strict: false)[key(workspaceURL, worktreeURL)] ?? .empty }) ?? .empty
    }

    func strictReferences(for workspaceURL: URL, worktreeURL: URL, isContextValid: () -> Bool = { true }) throws -> WorktreeReferences {
        do {
            return try transaction {
                guard isContextValid() else { throw WorktreeReferenceStoreError.unavailableContext }
                let references = try load()[key(workspaceURL, worktreeURL)] ?? .empty
                guard isContextValid() else { throw WorktreeReferenceStoreError.unavailableContext }
                return references
            }
        } catch WorktreeReferenceStoreError.unavailableContext {
            throw WorktreeReferenceStoreError.unavailableContext
        } catch {
            throw WorktreeReferenceStoreError.storageFailure
        }
    }

    private func update<T>(_ workspace: URL, _ worktree: URL, isContextValid: () -> Bool = { true },
                           _ change: (inout WorktreeReferences) throws -> (T, Bool)) throws -> T {
        do {
            return try transaction {
                guard isContextValid() else { throw WorktreeReferenceStoreError.unavailableContext }
                var all = try load()
                let k = key(workspace, worktree)
                var refs = all[k] ?? .empty
                let (result, changed) = try change(&refs)
                if changed {
                    if refs == .empty { all.removeValue(forKey: k) } else { all[k] = refs }
                    try persist(all, isContextValid: isContextValid)
                } else if !isContextValid() {
                    throw WorktreeReferenceStoreError.unavailableContext
                }
                return result
            }
        } catch let error as WorktreeReferenceStoreError {
            throw error
        } catch {
            throw WorktreeReferenceStoreError.storageFailure
        }
    }

    @discardableResult
    func addReference(kind: WorktreeReferenceKind, value: String, for workspaceURL: URL, worktreeURL: URL,
                      isContextValid: () -> Bool = { true }) throws -> WorktreeReferenceStatus {
        try update(workspaceURL, worktreeURL, isContextValid: isContextValid) { refs in
            switch kind {
            case .markdown:
                guard let url = Self.markdown(value), (try? url.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true else {
                    throw WorktreeReferenceStoreError.invalidReference
                }
                if refs.markdownURLs.contains(where: { Self.sameMarkdownPath($0, url) }) { return (.alreadyAttached, false) }
                refs.markdownURLs.append(url)
            case .issue:
                guard let issue = GitHubIssueReference(urlString: value) else { throw WorktreeReferenceStoreError.invalidReference }
                if refs.issues.contains(where: { $0.hasSameIdentity(as: issue) }) { return (.alreadyAttached, false) }
                refs.issues.append(issue)
            }
            return (.added, true)
        }
    }

    @discardableResult
    func removeReference(kind: WorktreeReferenceKind, value: String, for workspaceURL: URL, worktreeURL: URL,
                         isContextValid: () -> Bool = { true }) throws -> WorktreeReferenceStatus {
        try update(workspaceURL, worktreeURL, isContextValid: isContextValid) { refs in
            switch kind {
            case .markdown:
                guard let url = Self.markdown(value) else { throw WorktreeReferenceStoreError.invalidReference }
                guard let index = refs.markdownURLs.firstIndex(where: { Self.sameMarkdownPath($0, url) }) else { return (.notAttached, false) }
                refs.markdownURLs.remove(at: index)
            case .issue:
                guard let issue = GitHubIssueReference(urlString: value) else { throw WorktreeReferenceStoreError.invalidReference }
                guard let index = refs.issues.firstIndex(where: { $0.hasSameIdentity(as: issue) }) else { return (.notAttached, false) }
                refs.issues.remove(at: index)
            }
            return (.removed, true)
        }
    }

    @discardableResult
    func setMarkdownURL(_ url: URL, for workspaceURL: URL, worktreeURL: URL) -> Bool {
        guard url.isFileURL, let normalized = Self.markdown(url.standardizedFileURL.path),
              (try? normalized.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true else { return false }
        return (try? update(workspaceURL, worktreeURL) { refs in
            if !refs.markdownURLs.isEmpty { refs.markdownURLs.removeFirst() }
            refs.markdownURLs.removeAll { Self.sameMarkdownPath($0, normalized) }
            refs.markdownURLs.insert(normalized, at: 0)
            return (true, true)
        }) ?? false
    }
    func removeMarkdown(for workspaceURL: URL, worktreeURL: URL) {
        _ = try? update(workspaceURL, worktreeURL) { refs in
            guard !refs.markdownURLs.isEmpty else { return (true, false) }
            refs.markdownURLs.removeFirst()
            return (true, true)
        }
    }
    func setIssue(_ issue: GitHubIssueReference, for workspaceURL: URL, worktreeURL: URL) {
        _ = try? update(workspaceURL, worktreeURL) { refs in
            if !refs.issues.isEmpty { refs.issues.removeFirst() }
            refs.issues.removeAll { $0.hasSameIdentity(as: issue) }
            refs.issues.insert(issue, at: 0)
            return (true, true)
        }
    }
    func removeIssue(for workspaceURL: URL, worktreeURL: URL) {
        _ = try? update(workspaceURL, worktreeURL) { refs in
            guard !refs.issues.isEmpty else { return (true, false) }
            refs.issues.removeFirst()
            return (true, true)
        }
    }
    func removeConfirmedWorktrees(_ worktreeURLs: [URL], for workspaceURL: URL) {
        let paths = Set(worktreeURLs.map { $0.standardizedFileURL.path })
        guard !paths.isEmpty else { return }
        _ = try? transaction {
            var all = try load()
            all = all.filter { $0.key.workspacePath != workspaceURL.standardizedFileURL.path || !paths.contains($0.key.worktreePath) }
            try persist(all)
        }
    }
    private static func sameMarkdownPath(_ lhs: URL, _ rhs: URL) -> Bool {
        if lhs.path == rhs.path { return true }
        guard lhs.path.compare(rhs.path, options: .caseInsensitive, locale: Locale(identifier: "en_US_POSIX")) == .orderedSame else {
            return false
        }
        // Probe the nearest existing ancestor so a missing attachment is still detachable.
        var ancestor = lhs.deletingLastPathComponent()
        while !ancestor.path.isEmpty {
            if let values = try? ancestor.resourceValues(forKeys: [.volumeSupportsCaseSensitiveNamesKey]),
               let caseSensitive = values.volumeSupportsCaseSensitiveNames {
                return !caseSensitive
            }
            if ancestor.path == "/" { break }
            ancestor.deleteLastPathComponent()
        }
        return false
    }

    private static func markdown(_ path: String) -> URL? {
        guard path.hasPrefix("/"), !path.utf8.contains(0) else { return nil }
        let url = URL(fileURLWithPath: path).standardizedFileURL
        return ["md", "markdown"].contains(url.pathExtension.lowercased()) ? url : nil
    }
}
