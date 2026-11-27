using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace GabCode.Windows.Projects;

internal enum SidebarFileAction { Stage, Unstage, Discard, Ignore }
internal sealed record SidebarActionResult(bool Success, string Message);

internal sealed class GitSidebarFileActions
{
    // One explicit action at a time across windows of this app; external Git is not bound by this gate.
    private static readonly SemaphoreSlim ActionSlot = new(1, 1);
    private readonly GitSidebarMutationCommand git = new();
    private readonly WorktreeChangeReviewService review = new();

    internal static bool Available(ReviewSnapshot snapshot, string path, SidebarFileAction action)
    {
        if (snapshot.IsStale) return false;
        var rows = Related(snapshot.Working, path);
        if (rows.Any(row => row.Path != path || row.OldPath is not null ||
            row.Status is ReviewStatus.Conflicted or ReviewStatus.Renamed)) return false;
        var staged = rows.Any(row => row.Group == ReviewGroup.Staged);
        var unstaged = rows.FirstOrDefault(row => row.Group == ReviewGroup.Unstaged);
        return action switch
        {
            SidebarFileAction.Stage => unstaged is not null,
            SidebarFileAction.Unstage => staged,
            SidebarFileAction.Discard => !staged && snapshot.Head is not null &&
                unstaged?.Status is ReviewStatus.Modified or ReviewStatus.Deleted,
            SidebarFileAction.Ignore => unstaged?.Status is ReviewStatus.Untracked,
            _ => false
        };
    }

    internal async Task<SidebarActionResult> ExecuteAsync(ReviewSnapshot snapshot, string path, SidebarFileAction action,
        Func<Task<bool>>? confirm = null, Func<bool>? stillCurrent = null, CancellationToken token = default)
    {
        if (!Available(snapshot, path, action))
            return new(false, "Action is unavailable for this Git file state.");
        if (!ActionSlot.Wait(0))
            return new(false, "Another Git sidebar action is in progress.");
        try
        {
            GitSidebarMutationCommand.RefuseTargetOverrides();
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot.Worktree));
            var target = FilePath(root, path);
            var captured = await ObserveAsync(snapshot, root, path, token);
            if (action == SidebarFileAction.Discard)
            {
                FileCapture? bytes;
                using (GitSidebarWindowsPath.PinParent(target))
                using (var file = GitSidebarWindowsPath.OpenFile(target, false))
                    bytes = await FingerprintAsync(file, token);
                if (stillCurrent?.Invoke() == false) return Changed();
                if (confirm is null || !await confirm()) return new(false, "Discard cancelled. No changes made.");
                if (stillCurrent?.Invoke() == false) return Changed();

                using var parent = GitSidebarWindowsPath.PinParent(target);
                using var metadata = GitSidebarWindowsPath.PinParent(captured.Index);
                using var indexLock = LockIndex(captured.Index);
                var current = await ObserveAsync(snapshot, root, path, token);
                if (captured != current || stillCurrent?.Invoke() == false) return Changed();
                if (current.HeadEntry is not { } entry || !RegularMode(entry.Mode) ||
                    current.IndexEntry != entry)
                    return new(false, "Discard requires the same regular file in HEAD and the index.");
                var restore = await git.RunAsync(root, token, "cat-file", "--filters", snapshot.Head + ":" + path);
                if (captured != await ObserveAsync(snapshot, root, path, token) || stillCurrent?.Invoke() == false)
                    return Changed();
                using var live = GitSidebarWindowsPath.OpenFile(target, true);
                if (await FingerprintAsync(live, token) != bytes || stillCurrent?.Invoke() == false) return Changed();
                token.ThrowIfCancellationRequested();
                if (live is null)
                {
                    using var created = GitSidebarWindowsPath.OpenFile(target, true, FileMode.CreateNew)!;
                    ReplaceContents(created, restore);
                }
                else ReplaceContents(live, restore);
                return new(true, $"Discarded changes: {path}");
            }

            using var pinned = GitSidebarWindowsPath.PinParent(target);
            using var working = GitSidebarWindowsPath.OpenFile(target, false);
            using var indexParent = GitSidebarWindowsPath.PinParent(captured.Index);
            using var indexReservation = LockIndex(captured.Index);
            if (captured != await ObserveAsync(snapshot, root, path, token) || stillCurrent?.Invoke() == false)
                return Changed();
            switch (action)
            {
                case SidebarFileAction.Stage:
                    if (working is null && captured.UnstagedStatus != ReviewStatus.Deleted) return Changed();
                    if (working is not null && captured.UnstagedStatus == ReviewStatus.Deleted) return Changed();
                    // A missing file could be replaced by a directory. update-index takes an exact
                    // entry, whereas a literal add pathspec can still recurse into a directory.
                    return await ChangeIndexAsync(snapshot, root, path, captured, stillCurrent, token,
                        working is null ? ["update-index", "--force-remove", "--", path] : ["add", "--", path],
                        $"Staged changes: {path}");
                case SidebarFileAction.Unstage:
                    if (captured.HeadEntry is { } prior && !RegularMode(prior.Mode))
                        return new(false, "Unstage requires a regular Git file.");
                    return await ChangeIndexAsync(snapshot, root, path, captured, stillCurrent, token,
                        captured.HeadEntry is { } head
                            ? ["update-index", "--add", "--cacheinfo", $"{head.Mode},{head.Oid},{path}"]
                            : ["update-index", "--force-remove", "--", path],
                        $"Unstaged changes: {path}");
                case SidebarFileAction.Ignore:
                    if (working is null || string.Equals(path, ".gitignore", StringComparison.OrdinalIgnoreCase))
                        return new(false, "Cannot safely add this path to the root .gitignore.");
                    token.ThrowIfCancellationRequested();
                    AppendIgnoreRule(Path.Combine(root, ".gitignore"), path);
                    return new(true, $"Added a root .gitignore rule for {path}.");
                default:
                    return new(false, "Unknown Git sidebar file action.");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return new(false, "Git action cancelled. Review the current Git state."); }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or TimeoutException)
        { return new(false, $"Git action stopped: {e.Message}"); }
        finally { ActionSlot.Release(); }
    }

    private async Task<SidebarActionResult> ChangeIndexAsync(ReviewSnapshot snapshot, string root, string path,
        State captured, Func<bool>? stillCurrent, CancellationToken token, string[] command, string message)
    {
        // The actual index.lock is held by the caller. Git operates against a private index
        // in the same metadata directory; only a complete result is renamed into place.
        var scratch = Path.Combine(Path.GetDirectoryName(captured.Index)!, $"gabcode-index-{Guid.NewGuid():N}");
        try
        {
            using (var source = GitSidebarWindowsPath.OpenFile(captured.Index, false))
            {
                if (source is not null)
                {
                    using var destination = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await source.CopyToAsync(destination, token);
                }
            }
            await git.RunWithPrivateIndexAsync(root, scratch, token, command);
            if (captured != await ObserveAsync(snapshot, root, path, token) || stillCurrent?.Invoke() == false)
                return Changed();
            token.ThrowIfCancellationRequested();
            File.Move(scratch, captured.Index, overwrite: true);
            return new(true, message);
        }
        finally
        {
            if (File.Exists(scratch)) File.Delete(scratch);
            if (File.Exists(scratch + ".lock")) File.Delete(scratch + ".lock");
        }
    }

    private async Task<State> ObserveAsync(ReviewSnapshot snapshot, string root, string path, CancellationToken token)
    {
        var info = (await git.TextAsync(root, token, "rev-parse", "--path-format=absolute", "--show-toplevel",
            "--absolute-git-dir", "--git-common-dir", "--git-path", "index")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (info.Length != 4 || !SamePath(info[0], root))
            throw new InvalidOperationException("The selected path is not the registered worktree root.");
        var registered = await git.TextAsync(root, token, "worktree", "list", "--porcelain", "-z");
        if (!registered.Split('\0').Any(field => field.StartsWith("worktree ", StringComparison.Ordinal) && SamePath(field[9..], root)))
            throw new InvalidOperationException("The selected worktree is no longer registered.");
        string? head;
        try { head = (await git.TextAsync(root, token, "rev-parse", "--verify", "--quiet", "HEAD^{commit}")).Trim(); }
        catch (GitSidebarCommandException e) when (e.ExitCode == 1) { head = null; }
        var now = Related(WorktreeChangeReviewService.ParseStatus(await review.RunStatusWithoutFiltersAsync(root, token)), path);
        if (head != snapshot.Head || !now.SequenceEqual(Related(snapshot.Working, path)))
            throw new InvalidOperationException("The selected file or HEAD has changed. Refresh and choose the action again.");
        var index = (await git.TextAsync(root, token, "ls-files", "--stage", "-z", "--", path))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var trees = head is null ? [] : (await git.TextAsync(root, token, "ls-tree", "-z", head, "--", path))
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var indexEntry = index.Length == 0 ? null : ParseEntry(index, path, true);
        var headEntry = trees.Length == 0 ? null : ParseEntry(trees, path, false);
        if (indexEntry is not null && !RegularMode(indexEntry.Mode))
            throw new IOException("Action refused for a non-regular Git index entry.");
        return new(Path.GetFullPath(info[1]), Path.GetFullPath(info[2]), Path.GetFullPath(info[3]), head,
            indexEntry, headEntry, now.FirstOrDefault(row => row.Group == ReviewGroup.Unstaged)?.Status);
    }

    private static Entry ParseEntry(string[] lines, string path, bool index)
    {
        if (lines.Length != 1) throw new InvalidOperationException("Git entry is ambiguous.");
        var row = lines[0].Split('\t', 2);
        if (row.Length != 2 || row[1] != path) throw new IOException("Git did not return an exact file entry.");
        var fields = row[0].Split(' ');
        if (fields.Length != 3 || (index ? fields[2] != "0" : fields[1] != "blob"))
            throw new IOException("Git did not return a regular, merged file entry.");
        var oid = fields[index ? 1 : 2];
        if (oid.Length is not (40 or 64) || !oid.All(Uri.IsHexDigit))
            throw new IOException("Git returned an invalid object identity.");
        return new(fields[0], oid);
    }

    private static FileStream LockIndex(string path) =>
        new(path + ".lock", FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1, FileOptions.DeleteOnClose);

    private static string FilePath(string root, string path)
    {
        if (path.Split('/').Any(p => p.Length == 0 || p is "." or ".." || p.EndsWith(' ') || p.EndsWith('.') ||
            p.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            p.Contains('~') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("The file path is not a safe local Windows Git file name.");
        return Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
    }

    private static bool SamePath(string one, string two) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(one)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(two)),
            StringComparison.OrdinalIgnoreCase);

    private static ReviewFile[] Related(IReadOnlyList<ReviewFile> rows, string path) => rows.Where(row =>
        string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(row.OldPath, path, StringComparison.OrdinalIgnoreCase)).ToArray();

    private static bool RegularMode(string mode) => mode is "100644" or "100755";
    private static SidebarActionResult Changed() => new(false, "The selected worktree or file changed. Choose the action again.");

    private static async Task<FileCapture?> FingerprintAsync(FileStream? file, CancellationToken token)
    {
        if (file is null) return null;
        if (file.Length > 32 * 1024 * 1024) throw new IOException("File exceeds the safe discard limit.");
        return new(GitSidebarWindowsPath.Identity(file), Convert.ToHexString(await SHA256.HashDataAsync(file, token)));
    }

    private static void ReplaceContents(FileStream stream, byte[] data)
    {
        stream.Position = 0;
        stream.Write(data);
        stream.SetLength(data.Length);
        stream.Flush(flushToDisk: true);
    }

    private static void AppendIgnoreRule(string ignorePath, string path)
    {
        using var ignore = GitSidebarWindowsPath.OpenFile(ignorePath, true) ??
            GitSidebarWindowsPath.OpenFile(ignorePath, true, FileMode.CreateNew)!;
        var originalLength = ignore.Length;
        if (originalLength > 1024 * 1024) throw new IOException("The root .gitignore exceeds the safe append limit.");
        var bytes = new byte[checked((int)originalLength)];
        ignore.ReadExactly(bytes);
        if (Array.IndexOf(bytes, (byte)0) >= 0) throw new IOException("Root .gitignore uses an unsupported encoding.");
        var firstLf = Array.IndexOf(bytes, (byte)'\n');
        var newline = firstLf > 0 && bytes[firstLf - 1] == '\r' ? "\r\n" : "\n";
        var rule = new StringBuilder();
        if (bytes.Length != 0 && bytes[^1] != '\n')
            rule.Append(bytes[^1] == '\r' ? "\n" : newline);
        rule.Append('/');
        foreach (var c in path)
        {
            if (c is '*' or '?' or '[' or ']' or '#' or '!' or ' ' or '\\') rule.Append('\\');
            rule.Append(c);
        }
        rule.Append(newline);
        ignore.Write(Encoding.UTF8.GetBytes(rule.ToString()));
        ignore.Flush(flushToDisk: true);
    }

    private sealed record Entry(string Mode, string Oid);
    private sealed record State(string GitDir, string CommonDir, string Index, string? Head,
        Entry? IndexEntry, Entry? HeadEntry, ReviewStatus? UnstagedStatus);
    private sealed record FileCapture((uint Volume, ulong File) Identity, string Sha);
}
