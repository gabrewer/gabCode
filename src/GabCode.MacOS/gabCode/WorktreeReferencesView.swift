import AppKit
import SwiftUI

enum WorktreeReferenceCommand: Equatable {
    case openMarkdown(URL), detachMarkdown(URL), openIssue(URL), detachIssue(URL)
}

@MainActor
struct WorktreeReferencesPresentation {
    struct Item {
        let identity: URL
        let label: String
        let isMissing: Bool
        let openCommand: WorktreeReferenceCommand?
        let detachCommand: WorktreeReferenceCommand
    }

    let markdownItems: [Item]
    let issueItems: [Item]

    init(references: WorktreeReferences) {
        let names = references.markdownURLs.map(\.lastPathComponent)
        markdownItems = references.markdownURLs.map { url in
            let missing = !WorktreeReferenceLauncher.isExistingMarkdownFile(url)
            let label = names.filter { $0 == url.lastPathComponent }.count > 1 ? url.path : url.lastPathComponent
            return Item(identity: url, label: label, isMissing: missing,
                        openCommand: missing ? nil : .openMarkdown(url), detachCommand: .detachMarkdown(url))
        }
        issueItems = references.issues.map { issue in
            Item(identity: issue.url, label: issue.displayIdentity, isMissing: false,
                 openCommand: .openIssue(issue.url), detachCommand: .detachIssue(issue.url))
        }
    }
}

/// Only this child view subscribes to cross-process updates. A reference refresh must not
/// select/recreate the terminal stack or overwrite a sibling sheet's editing state.
@MainActor
struct ObservedWorktreeReferencesBar: View {
    @StateObject private var observer: WorktreeReferencesObserver
    let onChooseMarkdown: () -> Void
    let onAddIssue: () -> Void
    let onCommand: (WorktreeReferenceCommand) -> Void

    init(store: WorktreeReferenceStore, workspace: URL, worktree: URL,
         onChooseMarkdown: @escaping () -> Void, onAddIssue: @escaping () -> Void,
         onCommand: @escaping (WorktreeReferenceCommand) -> Void) {
        _observer = StateObject(wrappedValue: WorktreeReferencesObserver(store: store, workspaceURL: workspace, worktreeURL: worktree))
        self.onChooseMarkdown = onChooseMarkdown
        self.onAddIssue = onAddIssue
        self.onCommand = onCommand
    }

    var body: some View {
        WorktreeReferencesBar(references: observer.references, readFailed: observer.readFailed,
                              onChooseMarkdown: onChooseMarkdown, onAddIssue: onAddIssue, onCommand: onCommand)
            .onAppear { observer.start() }
            .onDisappear { observer.stop() }
    }
}

@MainActor
struct WorktreeReferencesBar: View {
    let references: WorktreeReferences
    var readFailed = false
    let onChooseMarkdown: () -> Void
    let onAddIssue: () -> Void
    let onCommand: (WorktreeReferenceCommand) -> Void

    var body: some View {
        HStack(spacing: 12) {
            Text("References")
                .font(.headline)
                .accessibilityAddTraits(.isHeader)
            Divider().frame(height: 24)
            markdownSlot
            Divider().frame(height: 24)
            issueSlot
            if readFailed {
                Label("References unavailable", systemImage: "exclamationmark.triangle")
                    .foregroundStyle(.red)
                    .accessibilityLabel("References unavailable. Unable to read saved references.")
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, 10)
        .padding(.vertical, 7)
        .background(.quaternary.opacity(0.35))
        .accessibilityElement(children: .contain)
        .accessibilityIdentifier("worktree-references-bar")
    }

    private var markdownSlot: some View {
        let items = WorktreeReferencesPresentation(references: references).markdownItems
        return Menu {
            ForEach(items, id: \.identity) { item in
                Button(item.isMissing ? "\(item.label) — Missing" : item.label) {
                    if let command = item.openCommand { onCommand(command) }
                }
                .disabled(item.isMissing)
            }
            if !items.isEmpty { Divider() }
            Button("Add Markdown…", action: onChooseMarkdown)
            if items.contains(where: \.isMissing) {
                Button("Locate Missing Markdown…", action: onChooseMarkdown)
            }
            if !items.isEmpty {
                Menu("Detach Markdown") {
                    ForEach(items, id: \.identity) { item in
                        Button(item.isMissing ? "\(item.label) — Missing" : item.label) { onCommand(item.detachCommand) }
                    }
                }
            }
        } label: {
            referenceLabel(text: "Markdown", icon: "doc.text", status: items.isEmpty ? "Not assigned" : "\(items.count)")
        }
        .menuStyle(.borderlessButton)
        .accessibilityLabel("Markdown references")
        .accessibilityValue("\(items.count) references")
        .accessibilityIdentifier("markdown-reference")
    }

    private var issueSlot: some View {
        let items = WorktreeReferencesPresentation(references: references).issueItems
        return Menu {
            ForEach(items, id: \.identity) { item in
                Button(item.label) { if let command = item.openCommand { onCommand(command) } }
            }
            if !items.isEmpty { Divider() }
            Button("Add issue…", action: onAddIssue)
            if !items.isEmpty {
                Menu("Detach issue") {
                    ForEach(items, id: \.identity) { item in
                        Button(item.label) { onCommand(item.detachCommand) }
                    }
                }
            }
        } label: {
            referenceLabel(text: "GitHub issues", icon: "number", status: items.isEmpty ? "Not assigned" : "\(items.count)")
        }
        .menuStyle(.borderlessButton)
        .accessibilityLabel("GitHub issue references")
        .accessibilityValue("\(items.count) references")
        .accessibilityIdentifier("issue-reference")
    }

    private func referenceLabel(text: String, icon: String, status: String?) -> some View {
        HStack(spacing: 5) {
            Label(text, systemImage: icon)
                .lineLimit(1)
            if let status {
                Text(status)
                    .foregroundStyle(status == "Missing" ? .red : .secondary)
            }
            Image(systemName: "chevron.down")
                .font(.caption2)
                .foregroundStyle(.secondary)
        }
        .contentShape(Rectangle())
    }
}

@MainActor
struct GitHubIssueEntrySheet: View {
    @Environment(\.dismiss) private var dismiss
    @State private var text = ""
    let onAdd: (GitHubIssueReference) -> Bool
    @State private var saveFailed = false

    private var parsed: GitHubIssueReference? { GitHubIssueReference(urlString: text) }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Add GitHub issue").font(.title2)
            TextField("https://github.com/owner/repository/issues/42", text: $text)
                .textFieldStyle(.roundedBorder)
                .accessibilityLabel("GitHub issue URL")
            if !text.isEmpty && parsed == nil {
                Text("Enter a canonical HTTPS GitHub issue URL.")
                    .foregroundStyle(.red)
                    .accessibilityLabel("Invalid GitHub issue URL")
            }
            if saveFailed {
                Text("Unable to save this reference. Check the worktree and storage, then retry.")
                    .foregroundStyle(.red)
                    .accessibilityLabel("Unable to save this reference")
            }
            HStack {
                Spacer()
                Button("Cancel") { dismiss() }
                Button("Add") {
                    guard let parsed else { return }
                    if onAdd(parsed) { dismiss() } else { saveFailed = true }
                }
                .keyboardShortcut(.defaultAction)
                .disabled(parsed == nil)
            }
        }
        .padding(22)
        .frame(width: 480)
    }
}

@MainActor
struct WorktreeReferenceLauncher {
    let isRegularMarkdownFile: (URL) -> Bool
    let codeApplicationURL: () -> URL?
    let openInApplication: ([URL], URL, @escaping (Error?) -> Void) -> Void
    let openURL: (URL) -> Bool

    static let system = WorktreeReferenceLauncher(
        isRegularMarkdownFile: isExistingMarkdownFile,
        codeApplicationURL: { NSWorkspace.shared.urlForApplication(withBundleIdentifier: "com.microsoft.VSCode") },
        openInApplication: { urls, application, completion in
            NSWorkspace.shared.open(urls, withApplicationAt: application, configuration: NSWorkspace.OpenConfiguration()) { _, error in
                completion(error)
            }
        },
        openURL: { NSWorkspace.shared.open($0) }
    )

    static func isExistingMarkdownFile(_ url: URL) -> Bool {
        let values = try? url.resourceValues(forKeys: [.isRegularFileKey])
        return values?.isRegularFile == true && ["md", "markdown"].contains(url.pathExtension.lowercased())
    }

    func openMarkdown(_ url: URL, completion: @escaping (String?) -> Void) {
        guard isRegularMarkdownFile(url) else {
            completion("The Markdown file is missing or is no longer a Markdown file: \(url.path)")
            return
        }
        guard let application = codeApplicationURL() else {
            completion("Visual Studio Code could not be found.")
            return
        }
        openInApplication([url], application) { error in
            completion(error.map { "Visual Studio Code could not open the Markdown file: \($0.localizedDescription)" })
        }
    }

    func openIssue(_ issue: GitHubIssueReference) -> String? {
        openURL(issue.url) ? nil : "The default browser could not open the issue."
    }
}
