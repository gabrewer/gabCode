using System.ComponentModel;
using System.IO;

namespace GabCode.Windows.Projects;

internal sealed record SidebarStash(string Repository, string Selector, string Oid, string Description);
internal sealed record SidebarBranch(string Name, string Head);

internal sealed class GitSidebarStashActions(Func<Task>? afterPop = null)
{
    private readonly GitSidebarMutationCommand git = new();
    private readonly WorktreeChangeReviewService review = new();

    internal async Task<IReadOnlyList<SidebarStash>> ListAsync(string worktree, CancellationToken token = default)
    {
        var target = await ResolveAsync(worktree, token).ConfigureAwait(false);
        return await ListAsync(target, token).ConfigureAwait(false);
    }

    internal async Task<SidebarBranch?> CaptureBranchAsync(string worktree, CancellationToken token = default)
    {
        GitSidebarMutationCommand.RefuseTargetOverrides();
        // Git reports the branch and commit in the same worktree record. Do not pair
        // the branch from one Git command with the HEAD from a later command.
        var list = await git.TextAsync(worktree, token, "worktree", "list", "--porcelain", "-z").ConfigureAwait(false);
        const string prefix = "branch refs/heads/";
        foreach (var record in list.Split("\0\0", StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Split('\0');
            if (!fields[0].StartsWith("worktree ", StringComparison.Ordinal) ||
                !WorktreePath.Comparer.Equals(WorktreePath.Normalize(fields[0][9..]), WorktreePath.Normalize(worktree))) continue;
            var head = fields.FirstOrDefault(field => field.StartsWith("HEAD ", StringComparison.Ordinal))?[5..];
            var branch = fields.FirstOrDefault(field => field.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
            return !string.IsNullOrEmpty(branch) && head is { Length: 40 or 64 } && head.All(Uri.IsHexDigit) && head.Any(ch => ch != '0')
                ? new(branch, head) : null;
        }
        return null;
    }

    internal Task<SidebarActionResult> StashAllAsync(string worktree, Func<Task<bool>> confirm,
        Func<bool>? current = null, CancellationToken token = default, SidebarBranch? expectedBranch = null) =>
        ExecuteAsync(worktree, null, confirm, current, token, expectedBranch);

    internal Task<SidebarActionResult> PopAsync(string worktree, SidebarStash selection, Func<Task<bool>> confirm,
        Func<bool>? current = null, CancellationToken token = default, SidebarBranch? expectedBranch = null) =>
        ExecuteAsync(worktree, selection, confirm, current, token, expectedBranch);

    private async Task<SidebarActionResult> ExecuteAsync(string worktree, SidebarStash? selection, Func<Task<bool>> confirm,
        Func<bool>? current, CancellationToken token, SidebarBranch? expectedBranch)
    {
        Target? target = null;
        GitSidebarWindowsPath? pinnedCommon = null;
        FileStream? repositoryLease = null;
        IDisposable? worktreeLease = null;
        var dispatched = false;
        try
        {
            target = await ResolveAsync(worktree, token);
            token.ThrowIfCancellationRequested();
            pinnedCommon = GitSidebarWindowsPath.PinParent(Path.Combine(target.CommonDir, "HEAD"));
            // Only stash transactions use this file. The OS releases its open handle
            // on exit; the empty file itself is not a sentinel and must not be deleted.
            try
            {
                repositoryLease = GitSidebarWindowsPath.OpenFile(Path.Combine(target.CommonDir, "gabcode-stash-action.lock"),
                    writable: true, FileMode.OpenOrCreate, FileShare.None) ?? throw new IOException("Could not acquire repository stash admission.");
            }
            catch (Win32Exception e) when (e.NativeErrorCode == 32)
            { return new(false, "Another stash action is in progress for this repository."); }
            worktreeLease = GitSidebarMutationCommand.TryEnterWorktree(target.Root);
            if (worktreeLease is null) return new(false, "Another Git sidebar action is in progress for this worktree.");
            var branch = await CaptureBranchAsync(target.Root, token);
            if (branch is null || (expectedBranch is not null && branch != expectedBranch)) return BranchChanged();
            var originalList = await ListAsync(target, token);
            if (selection is not null && !Matches(originalList, selection)) return Changed();
            if (current?.Invoke() == false) return Changed();
            if (!await confirm()) return new(false, "Cancelled. No changes made.");
            if (current?.Invoke() == false) return Changed();

            var link = Path.Combine(target.Root, ".git");
            using var root = GitSidebarWindowsPath.PinParent(link);
            using var metadata = GitSidebarWindowsPath.PinParent(target.Index);
            // In a linked tree, hold .git itself across the final identity check and
            // dispatch so the path cannot be redirected to a different index/common dir.
            using var pointer = Directory.Exists(link) ? null :
                GitSidebarWindowsPath.OpenFile(link, false) ?? throw new IOException("The linked worktree pointer is missing.");
            var stableTarget = await ResolveAsync(worktree, token);
            if (stableTarget != target) return Changed();
            if (branch != await CaptureBranchAsync(target.Root, token)) return BranchChanged();
            var head = branch.Head;
            var status = WorktreeChangeReviewService.ParseStatus(await review.RunStatusWithoutFiltersAsync(target.Root, token));
            if (status.Any(file => file.Status == ReviewStatus.Conflicted))
                return new(false, "Resolve unmerged files before using stash actions.");

            if (selection is null)
            {
                if (status.Count == 0) return new(false, "No changes to stash.");
                if (branch != await CaptureBranchAsync(target.Root, token)) return BranchChanged();
                if (current?.Invoke() == false) return Changed();
                dispatched = true;
                await git.RunAsync(target.Root, token, "stash", "push", "--include-untracked");
                var list = await ListAsync(target, token);
                var remaining = await review.RunStatusWithoutFiltersAsync(target.Root, token);
                if (list.Count == 0 || originalList.SequenceEqual(list) || remaining.Length != 0)
                    return await ObservedFailureAsync(target, "A complete stash and clean working state could not be verified.");
                return new(true, $"Stashed changes in {target.Root}. {list.Count} stash(es).");
            }

            using var reservation = GitSidebarFileActions.LockIndex(target.Index);
            var before = await IndexRowsAsync(target.Root, token);
            var touched = await TouchedPathsAsync(target, selection, token);
            var staged = Names(await git.TextAsync(target.Root, token, "diff", "--cached", "--name-only",
                "--no-renames", "-z", head));
            if (staged.Any(path => touched.Any(change => PathsOverlap(path, change))))
                return new(false, "The stash overlaps existing staged changes. Nothing was applied.");

            var capturedList = await ListAsync(target, token);
            if (!originalList.SequenceEqual(capturedList) || !Matches(capturedList, selection) ||
                current?.Invoke() == false) return Changed();
            dispatched = true;
            return await PopWithPrivateIndexAsync(target, selection, before, touched, staged, capturedList, branch, current, token);
        }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or TimeoutException or OperationCanceledException)
        {
            var reason = e is OperationCanceledException ? "Git stash action cancelled." : $"Git stash action stopped: {e.Message}";
            return dispatched && target is not null ? await ObservedFailureAsync(target, reason) : new(false, reason);
        }
        finally
        {
            worktreeLease?.Dispose();
            repositoryLease?.Dispose();
            pinnedCommon?.Dispose();
        }
    }

    private async Task<SidebarActionResult> PopWithPrivateIndexAsync(Target target, SidebarStash selection,
        Dictionary<string, string> before, HashSet<string> touched, HashSet<string> staged,
        IReadOnlyList<SidebarStash> capturedList, SidebarBranch branch, Func<bool>? current, CancellationToken token)
    {
        // The real index stays reserved. Native Pop can stage additions in its
        // private copy; dropping that copy leaves the restored files unstaged.
        // If Git produces actual merge conflict stages, preserve them instead.
        var scratch = Path.Combine(Path.GetDirectoryName(target.Index)!, $"gabcode-pop-index-{Guid.NewGuid():N}");
        try
        {
            using (var source = GitSidebarWindowsPath.OpenFile(target.Index, false) ?? throw new IOException("Git index is missing."))
            using (var copy = new FileStream(scratch, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await source.CopyToAsync(copy, token);
            var currentList = await ListAsync(target, token);
            if (!capturedList.SequenceEqual(currentList)) return Changed();
            if (branch != await CaptureBranchAsync(target.Root, token)) return BranchChanged();
            if (current?.Invoke() == false) return Changed();
            try
            {
                await git.RunWithPrivateIndexAsync(target.Root, scratch, token,
                    "-c", "stash.index=false", "stash", "pop", "--quiet", selection.Selector);
            }
            catch (Exception error) when (error is GitSidebarCommandException or OperationCanceledException or TimeoutException)
            {
                using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var rows = await ReadPrivateIndexRowsAsync(target, scratch, recovery.Token);
                var hasConflict = rows.Values.Any(values => values.Any(value => !value.EndsWith(" 0", StringComparison.Ordinal)));
                if (hasConflict && ExistingStagingIntact(rows, before, staged) &&
                    branch == await CaptureBranchAsync(target.Root, recovery.Token))
                    File.Move(scratch, target.Index, overwrite: true);
                throw;
            }
            if (afterPop is not null) await afterPop();
            var afterList = await ListAsync(target, token);
            if (!afterList.Select(entry => (entry.Oid, entry.Description)).SequenceEqual(capturedList
                .Where(entry => entry != selection).Select(entry => (entry.Oid, entry.Description))))
                return await ObservedFailureAsync(target, "Git returned from Pop, but the stash stack changed unexpectedly. No follow-up mutation was made.");

            var after = await ReadPrivateIndexRowsAsync(target, scratch, token);
            if (before.Any(row => !after.TryGetValue(row.Key, out var values) || values.Length != 1 || row.Value != values[0]) ||
                after.Any(row => !before.ContainsKey(row.Key) &&
                    (!touched.Contains(row.Key) || row.Value.Length != 1 || !IsRegularStageZero(row.Value[0]))))
                return await ObservedFailureAsync(target, "Git returned from Pop, but the resulting index could not be verified.");
            return new(true, $"Popped {selection.Description} into {target.Root}. {afterList.Count} stash(es) remain.");
        }
        finally
        {
            if (File.Exists(scratch)) File.Delete(scratch);
            if (File.Exists(scratch + ".lock")) File.Delete(scratch + ".lock");
        }
    }

    private async Task<Dictionary<string, string[]>> ReadPrivateIndexRowsAsync(Target target, string scratch, CancellationToken token)
    {
        var bytes = await git.RunWithPrivateIndexAsync(target.Root, scratch, token, "ls-files", "--stage", "-z");
        var raw = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        return raw.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(row => row.Split('\t', 2))
            .GroupBy(fields => fields[1], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(row => row[0]).ToArray(), StringComparer.Ordinal);
    }

    private static bool ExistingStagingIntact(Dictionary<string, string[]> rows, Dictionary<string, string> before,
        HashSet<string> staged) => staged.All(path => before.TryGetValue(path, out var prior)
            ? rows.TryGetValue(path, out var after) && after.Length == 1 && after[0] == prior
            : !rows.ContainsKey(path));

    private async Task<SidebarActionResult> ObservedFailureAsync(Target target, string reason)
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            var rows = WorktreeChangeReviewService.ParseStatus(await review.RunStatusWithoutFiltersAsync(target.Root, budget.Token));
            var list = await ListAsync(target, budget.Token);
            var conflicts = rows.Count(row => row.Status == ReviewStatus.Conflicted);
            return new(false, $"{reason} {conflicts} conflicted row(s), {rows.Count} changed row(s), {list.Count} stash(es).");
        }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException or
            ArgumentException or TimeoutException or OperationCanceledException)
        { return new(false, $"{reason} The current Git state could not be verified. Refresh before trying again."); }
    }

    private async Task<Target> ResolveAsync(string worktree, CancellationToken token)
    {
        GitSidebarMutationCommand.RefuseTargetOverrides();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree));
        var lines = (await git.TextAsync(root, token, "rev-parse", "--path-format=absolute", "--show-toplevel",
            "--absolute-git-dir", "--git-common-dir", "--git-path", "index")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var registered = await git.TextAsync(root, token, "worktree", "list", "--porcelain", "-z");
        if (lines.Length != 4 || !WorktreePath.Comparer.Equals(root, Path.GetFullPath(lines[0])) ||
            !registered.Split('\0').Any(row => row.StartsWith("worktree ", StringComparison.Ordinal) &&
                WorktreePath.Comparer.Equals(root, Path.GetFullPath(row[9..]))))
            throw new InvalidOperationException("The selected Git worktree is no longer registered.");
        return new(root, Path.GetFullPath(lines[1]), Path.GetFullPath(lines[2]), Path.GetFullPath(lines[3]));
    }

    private async Task<IReadOnlyList<SidebarStash>> ListAsync(Target target, CancellationToken token)
    {
        var raw = await git.TextAsync(target.Root, token, "-c", "i18n.logOutputEncoding=UTF-8",
            "stash", "list", "-z", "--format=%gd%x00%H%x00%gs");
        var records = raw.Split('\0');
        if (records.Length % 3 != 1 || records[^1].Length != 0) throw new IOException("Invalid Git stash list.");
        var result = new List<SidebarStash>();
        for (var i = 0; i + 2 < records.Length; i += 3)
        {
            var selector = $"stash@{{{i / 3}}}";
            if (records[i] != selector || records[i + 1].Length is not (40 or 64) || !records[i + 1].All(Uri.IsHexDigit))
                throw new IOException("Git returned an invalid stash selector.");
            result.Add(new(target.CommonDir, selector, records[i + 1], records[i + 2]));
        }
        return result;
    }

    private async Task<HashSet<string>> TouchedPathsAsync(Target target, SidebarStash stash, CancellationToken token)
    {
        var paths = Names(await git.TextAsync(target.Root, token, "diff-tree", "--no-commit-id", "--no-renames",
            "-r", "-z", "--name-only", stash.Oid + "^1", stash.Oid));
        var parents = (await git.TextAsync(target.Root, token, "rev-list", "--parents", "-n", "1", stash.Oid))
            .Trim().Split(' ');
        if (parents.Length == 4)
            paths.UnionWith(Names(await git.TextAsync(target.Root, token, "ls-tree", "-r", "-z", "--name-only", parents[3])));
        else if (parents.Length != 3) throw new IOException("The selected Git object is not a supported stash.");
        return paths;
    }

    private async Task<Dictionary<string, string>> IndexRowsAsync(string root, CancellationToken token)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var raw = await git.TextAsync(root, token, "ls-files", "--stage", "-z");
        foreach (var row in raw.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = row.IndexOf('\t');
            if (tab <= 0 || !result.TryAdd(row[(tab + 1)..], row[..tab]))
                throw new IOException("Git index contains unmerged or ambiguous entries.");
        }
        return result;
    }

    private static HashSet<string> Names(string data) => data.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    private static bool Matches(IReadOnlyList<SidebarStash> entries, SidebarStash selected) =>
        entries.Contains(selected) && entries.Count(entry => entry.Oid == selected.Oid) == 1;
    private static bool IsRegularStageZero(string value) => (value.StartsWith("100644 ", StringComparison.Ordinal) ||
        value.StartsWith("100755 ", StringComparison.Ordinal)) && value.EndsWith(" 0", StringComparison.Ordinal);
    private static bool PathsOverlap(string one, string two) => WorktreePath.Comparer.Equals(one, two) ||
        one.StartsWith(two + "/", StringComparison.OrdinalIgnoreCase) || two.StartsWith(one + "/", StringComparison.OrdinalIgnoreCase);
    private static SidebarActionResult Changed() => new(false, "The selected worktree or stash changed. Choose the action again.");
    private static SidebarActionResult BranchChanged() => new(false, "Branch or HEAD changed. Refresh worktrees and reopen the stash menu.");
    private sealed record Target(string Root, string GitDir, string CommonDir, string Index);
}
