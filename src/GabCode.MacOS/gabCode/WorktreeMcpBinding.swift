import Darwin
import Foundation

/// A launch receipt, readable by the packaged stdio mode. The token is not a workspace
/// selector: a receipt also requires the originating live app, shell and Unix session.
/// Like the reference store, this is local metadata for the current OS user; it is not
/// a sandbox against arbitrary programs running as that user.
struct WorktreeMcpBinding {
    static let environmentKey = "GABCODE_WORKTREE_MCP_BINDING"

    struct ProcessIdentity: Codable, Equatable {
        let pid: pid_t
        let seconds: UInt64
        let microseconds: UInt64

        init?(_ pid: pid_t) {
            guard let info = Self.liveInfo(pid) else { return nil }
            self.pid = pid
            seconds = info.pbi_start_tvsec
            microseconds = info.pbi_start_tvusec
        }

        static func liveInfo(_ pid: pid_t) -> proc_bsdinfo? {
            guard pid > 1 else { return nil }
            var info = proc_bsdinfo()
            let size = Int32(MemoryLayout<proc_bsdinfo>.size)
            guard proc_pidinfo(pid, PROC_PIDTBSDINFO, 0, &info, size) == size,
                  info.pbi_uid == geteuid(), info.pbi_status != SZOMB else { return nil }
            return info
        }
    }

    private struct FileIdentity: Codable, Equatable {
        let device: Int32
        let inode: UInt64
        let birthSeconds: Int
        let birthNanoseconds: Int

        init?(_ url: URL, type: mode_t) {
            var info = stat()
            guard lstat(url.path, &info) == 0, info.st_mode & S_IFMT == type else { return nil }
            device = info.st_dev
            inode = info.st_ino
            birthSeconds = info.st_birthtimespec.tv_sec
            birthNanoseconds = info.st_birthtimespec.tv_nsec
        }
    }

    /// Each registration retains both worktree and Git administrative directory identity.
    /// A removed and recreated worktree at the same path is not the original registration.
    struct Registration: Codable, Equatable {
        private let directory: FileIdentity
        private let administrativePath: String
        private let administrativeDirectory: FileIdentity
        private let marker: FileIdentity
        private let backlink: FileIdentity?

        init?(_ worktree: URL) {
            let root = worktree.resolvingSymlinksInPath()
            let markerURL = root.appendingPathComponent(".git")
            guard let directory = FileIdentity(root, type: S_IFDIR) else { return nil }
            self.directory = directory
            let admin: URL
            if let marker = FileIdentity(markerURL, type: S_IFDIR) {
                self.marker = marker
                admin = markerURL
                backlink = nil
            } else {
                guard let marker = FileIdentity(markerURL, type: S_IFREG),
                      let value = WorktreeMcpBinding.smallText(markerURL), value.hasPrefix("gitdir: ") else { return nil }
                self.marker = marker
                admin = Self.path(String(value.dropFirst(8)), relativeTo: root).resolvingSymlinksInPath()
                let back = admin.appendingPathComponent("gitdir")
                if FileIdentity(admin.appendingPathComponent("commondir"), type: S_IFREG) != nil {
                    guard let backlink = FileIdentity(back, type: S_IFREG),
                          let target = WorktreeMcpBinding.smallText(back),
                          Self.path(target, relativeTo: admin).resolvingSymlinksInPath().path == markerURL.path else { return nil }
                    self.backlink = backlink
                } else {
                    // A primary worktree may use a separate Git directory without a linked-worktree backlink.
                    guard FileIdentity(admin.appendingPathComponent("objects"), type: S_IFDIR) != nil else { return nil }
                    backlink = nil
                }
            }
            guard FileIdentity(admin.appendingPathComponent("HEAD"), type: S_IFREG) != nil,
                  let administrativeDirectory = FileIdentity(admin, type: S_IFDIR) else { return nil }
            administrativePath = admin.path
            self.administrativeDirectory = administrativeDirectory
        }

        private static func path(_ value: String, relativeTo directory: URL) -> URL {
            value.hasPrefix("/") ? URL(fileURLWithPath: value) : directory.appendingPathComponent(value)
        }
    }

    private struct Receipt: Codable, Equatable {
        let owner: ProcessIdentity
        let shell: ProcessIdentity
        let workspacePath: String
        let worktreePath: String
        let registration: Registration
    }

    let token = UUID().uuidString
    private let workspace: URL
    private let worktree: URL
    private let registration: Registration
    private let owner: ProcessIdentity
    private let receipts: URL

    init?(workspace: URL, worktree: URL, environment: [String: String] = ProcessInfo.processInfo.environment) {
        guard workspace.isFileURL, worktree.isFileURL,
              let registration = Registration(worktree), let owner = ProcessIdentity(getpid()) else { return nil }
        self.workspace = workspace.standardizedFileURL
        self.worktree = worktree.standardizedFileURL
        self.registration = registration
        self.owner = owner
        self.receipts = Self.receiptDirectory(environment)
    }

    func publish(shellPID: pid_t) throws {
        guard getsid(shellPID) == shellPID, let shell = ProcessIdentity(shellPID),
              Registration(worktree) == registration else { throw CocoaError(.fileWriteUnknown) }
        let url = Self.receiptURL(token, in: receipts)
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true,
                                                attributes: [.posixPermissions: 0o700])
        let receipt = Receipt(owner: owner, shell: shell, workspacePath: workspace.path,
                              worktreePath: worktree.path, registration: registration)
        try JSONEncoder().encode(receipt).write(to: url, options: [.atomic])
    }

    func revoke() {
        try? FileManager.default.removeItem(at: Self.receiptURL(token, in: receipts))
    }

    /// Capture the original receipt once. Every tool operation rechecks it, including after
    /// acquiring the reference transaction lock. Neither shell cwd nor window selection is read.
    static func connection(environment: [String: String]) -> (resolve: () -> WorktreeMcpContext?, live: () -> Bool) {
        let unbound: (() -> WorktreeMcpContext?, () -> Bool) = ({ nil }, { true })
        guard let supplied = environment[environmentKey], let uuid = UUID(uuidString: supplied),
              supplied == uuid.uuidString else { return unbound }
        let url = receiptURL(supplied, in: receiptDirectory(environment))
        guard let initial = readReceipt(url), terminalIsLive(initial) else { return unbound }
        return ({
            guard readReceipt(url) == initial, terminalIsLive(initial) else { return nil }
            let worktree = URL(fileURLWithPath: initial.worktreePath, isDirectory: true)
            guard Registration(worktree) == initial.registration else { return nil }
            return WorktreeMcpContext(workspaceURL: URL(fileURLWithPath: initial.workspacePath), worktreeURL: worktree)
        }, { terminalIsLive(initial) })
    }

    private static func terminalIsLive(_ receipt: Receipt) -> Bool {
        guard receipt.owner == ProcessIdentity(receipt.owner.pid), receipt.shell == ProcessIdentity(receipt.shell.pid),
              getsid(receipt.shell.pid) == receipt.shell.pid else { return false }
        // Some MCP clients (including Pi) give workers their own Unix session. Their
        // live kernel parent chain must still reach the original terminal session.
        var candidate = getpid()
        for _ in 0..<64 {
            guard let info = ProcessIdentity.liveInfo(candidate) else { return false }
            if getsid(candidate) == receipt.shell.pid { return true }
            let parent = pid_t(info.pbi_ppid)
            guard parent > 1, parent != candidate else { return false }
            candidate = parent
        }
        return false
    }

    static func testRoot(_ environment: [String: String]) -> URL? {
        #if DEBUG
        if let path = environment["GABCODE_UI_TEST_MCP_DIRECTORY"], path.hasPrefix("/"), !path.utf8.contains(0) {
            return URL(fileURLWithPath: path, isDirectory: true)
        }
        #endif
        return nil
    }

    private static func receiptDirectory(_ environment: [String: String]) -> URL {
        if let root = testRoot(environment) { return root.appendingPathComponent("bindings", isDirectory: true) }
        return URL(fileURLWithPath: NSHomeDirectory(), isDirectory: true)
            .appendingPathComponent("Library/Application Support/gabCode/Worktree MCP Bindings", isDirectory: true)
    }

    private static func receiptURL(_ token: String, in directory: URL) -> URL {
        directory.appendingPathComponent(token).appendingPathExtension("json")
    }

    private static func readReceipt(_ url: URL) -> Receipt? {
        guard let bytes = smallFile(url, maxBytes: 32_768),
              let receipt = try? JSONDecoder().decode(Receipt.self, from: bytes),
              receipt.workspacePath.hasPrefix("/"), receipt.worktreePath.hasPrefix("/") else { return nil }
        return receipt
    }

    private static func smallText(_ url: URL) -> String? {
        guard let data = smallFile(url, maxBytes: 8192), var text = String(data: data, encoding: .utf8),
              !text.utf8.contains(0) else { return nil }
        if text.last == "\n" { text.removeLast() }
        return text.isEmpty ? nil : text
    }

    private static func smallFile(_ url: URL, maxBytes: Int) -> Data? {
        let fd = open(url.path, O_RDONLY | O_NOFOLLOW | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { return nil }
        let file = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        var info = stat()
        guard fstat(fd, &info) == 0, info.st_mode & S_IFMT == S_IFREG,
              info.st_size >= 0, info.st_size <= maxBytes else { return nil }
        guard let data = try? file.read(upToCount: maxBytes + 1), data.count <= maxBytes else { return nil }
        return data
    }
}
