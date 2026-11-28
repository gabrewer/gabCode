using System.IO;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

[Collection(GitSidebarIntegrationCollection.Name)]
public sealed class GitSidebarStashActionsTests
{
    [Fact]
    public async Task Stash_all_includes_untracked_and_preserves_ignored_and_linked_worktree()
    {
        RequireFixture("stash-all-isolation");
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "add", "--", "f");
        await ActionRepository.PutAsync(repo.Primary, "new", "untracked\n");
        await ActionRepository.PutAsync(repo.Primary, "ignored.txt", "ignored\n");
        await ActionRepository.PutAsync(repo.Secondary, "f", "sibling\n");
        var service = new GitSidebarStashActions();
        var result = await service.StashAllAsync(repo.Primary, () => Task.FromResult(true));
        Assert.True(result.Success, result.Message);
        Assert.Equal("base\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
        Assert.False(File.Exists(Path.Combine(repo.Primary, "new")));
        Assert.Equal("ignored\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "ignored.txt")));
        Assert.Equal("sibling\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "f")));
        Assert.Single(await service.ListAsync(repo.Primary));
    }

    [Fact]
    public async Task Older_pop_leaves_newer_and_restores_added_file_as_untracked_preserving_other_index()
    {
        RequireFixture("pop-older-unstaged");
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await ActionRepository.PutAsync(repo.Primary, "added", "addition\n");
        await repo.GitAsync(repo.Primary, "add", "--", "added");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        await ActionRepository.PutAsync(repo.Primary, "f", "newer\n");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "newer");
        await ActionRepository.PutAsync(repo.Secondary, "other", "unrelated\n");
        await repo.GitAsync(repo.Secondary, "add", "--", "other");
        var service = new GitSidebarStashActions(); var entries = await service.ListAsync(repo.Secondary);
        Assert.Equal(2, entries.Count);
        var result = await service.PopAsync(repo.Secondary, entries[1], () => Task.FromResult(true));
        Assert.True(result.Success, result.Message);
        Assert.Equal(entries[0].Oid, Assert.Single(await service.ListAsync(repo.Secondary)).Oid);
        Assert.Equal("addition\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "added")));
        Assert.Contains("?? added\0", (await repo.ObserveAsync(repo.Secondary)).Status);
        Assert.Equal("unrelated\n", await repo.GitAsync(repo.Secondary, "show", ":other"));
    }

    [Fact]
    public async Task Stash_all_refuses_while_git_index_is_locked_and_retains_all_changes()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await ActionRepository.PutAsync(repo.Primary, "new", "untracked\n");
        var index = (await repo.GitAsync(repo.Primary, "rev-parse", "--path-format=absolute", "--git-path", "index")).Trim();
        var before = await repo.ObserveAsync(repo.Primary);
        await File.WriteAllTextAsync(index + ".lock", "external");
        try
        {
            var result = await new GitSidebarStashActions().StashAllAsync(repo.Primary, () => Task.FromResult(true));
            Assert.False(result.Success, result.Message);
            Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
            Assert.Equal("external", await File.ReadAllTextAsync(index + ".lock"));
            Assert.Equal("untracked\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "new")));
        }
        finally { File.Delete(index + ".lock"); }
    }

    [Fact]
    public async Task Latest_pop_is_worktree_local_and_leaves_the_older_entry()
    {
        RequireFixture("pop-latest");
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        await ActionRepository.PutAsync(repo.Primary, "f", "latest\n");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "latest");
        await ActionRepository.PutAsync(repo.Primary, "f", "sibling\n");
        var service = new GitSidebarStashActions();
        var entries = await service.ListAsync(repo.Secondary);
        var result = await service.PopAsync(repo.Secondary, entries[0], () => Task.FromResult(true));
        Assert.True(result.Success, result.Message);
        Assert.Equal(entries[1].Oid, Assert.Single(await service.ListAsync(repo.Primary)).Oid);
        Assert.Equal("latest\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "f")));
        Assert.Equal("sibling\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
        Assert.Contains(" M f\0", (await repo.ObserveAsync(repo.Secondary)).Status);
    }

    [Fact]
    public async Task Conflict_reports_observed_state_and_keeps_stash()
    {
        RequireFixture("pop-conflict");
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        await ActionRepository.PutAsync(repo.Secondary, "f", "conflicting commit\n");
        await repo.GitAsync(repo.Secondary, "commit", "-am", "conflict baseline");
        await ActionRepository.PutAsync(repo.Secondary, "other", "unrelated\n");
        await repo.GitAsync(repo.Secondary, "add", "--", "other");
        var service = new GitSidebarStashActions();
        var selected = Assert.Single(await service.ListAsync(repo.Secondary));
        var result = await service.PopAsync(repo.Secondary, selected, () => Task.FromResult(true));
        Assert.False(result.Success, result.Message);
        Assert.Contains("conflicted row(s)", result.Message);
        Assert.Contains("UU f\0", (await repo.ObserveAsync(repo.Secondary)).Status);
        Assert.Equal(selected, Assert.Single(await service.ListAsync(repo.Secondary)));
        Assert.Equal("unrelated\n", await repo.GitAsync(repo.Secondary, "show", ":other"));
    }

    [Theory]
    [InlineData(1)] // latest at dispatch
    [InlineData(2)] // latest Pop revalidation
    [InlineData(3)] // immediately before Git
    public async Task Worktree_switch_aborts_before_pop(int switchOn)
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        var service = new GitSidebarStashActions();
        var selected = Assert.Single(await service.ListAsync(repo.Secondary));
        var a = await repo.ObserveAsync(repo.Primary); var b = await repo.ObserveAsync(repo.Secondary);
        var checks = 0;
        var result = await service.PopAsync(repo.Secondary, selected, () => Task.FromResult(true), () => ++checks < switchOn);
        Assert.False(result.Success, result.Message);
        Assert.Equal(a, await repo.ObserveAsync(repo.Primary));
        Assert.Equal(b, await repo.ObserveAsync(repo.Secondary));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Branch_switch_during_confirmation_refuses_stash_actions(bool pop, bool differentHead)
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "saved");
        var original = (await repo.GitAsync(repo.Secondary, "branch", "--show-current")).Trim();
        await repo.GitAsync(repo.Secondary, "branch", "alternate");
        if (differentHead)
        {
            await repo.GitAsync(repo.Secondary, "switch", "alternate");
            await repo.GitAsync(repo.Secondary, "commit", "--allow-empty", "-m", "other head");
            await repo.GitAsync(repo.Secondary, "switch", original);
        }
        if (!pop) await ActionRepository.PutAsync(repo.Secondary, "untracked", "keep me\n");
        var service = new GitSidebarStashActions();
        var selected = Assert.Single(await service.ListAsync(repo.Secondary));
        var capture = await service.CaptureBranchAsync(repo.Secondary);
        var before = await repo.ObserveAsync(repo.Secondary);
        Assert.NotNull(capture);
        async Task<bool> Confirm()
        {
            await repo.GitAsync(repo.Secondary, "switch", "alternate");
            var current = await service.CaptureBranchAsync(repo.Secondary);
            Assert.NotNull(current);
            Assert.Equal("alternate", current.Name);
            Assert.Equal(differentHead, capture.Head != current.Head);
            return true;
        }
        var result = pop
            ? await service.PopAsync(repo.Secondary, selected, Confirm, expectedBranch: capture)
            : await service.StashAllAsync(repo.Secondary, Confirm, expectedBranch: capture);
        Assert.False(result.Success, result.Message);
        Assert.Contains("changed", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, await repo.ObserveAsync(repo.Secondary));
        Assert.Equal(selected, Assert.Single(await service.ListAsync(repo.Secondary)));
        if (!pop) Assert.Equal("keep me\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "untracked")));
    }

    [Fact]
    public async Task Advancing_the_displayed_branch_after_menu_open_refuses_before_confirmation()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        var service = new GitSidebarStashActions();
        var capture = await service.CaptureBranchAsync(repo.Secondary);
        Assert.NotNull(capture);
        await repo.GitAsync(repo.Secondary, "commit", "--allow-empty", "-m", "new HEAD");
        await ActionRepository.PutAsync(repo.Secondary, "new", "untracked\n");
        var before = await repo.ObserveAsync(repo.Secondary);
        var result = await service.StashAllAsync(repo.Secondary, () => throw new Exception("Stale menu must not request confirmation."), expectedBranch: capture);
        Assert.False(result.Success, result.Message);
        Assert.Contains("HEAD changed", result.Message);
        Assert.Equal(before, await repo.ObserveAsync(repo.Secondary));
    }

    [Fact]
    public async Task Duplicate_identity_and_empty_list_are_not_guessed()
    {
        RequireFixture("pop-empty");
        RequireFixture("pop-duplicate-identity");
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        var service = new GitSidebarStashActions();
        Assert.Empty(await service.ListAsync(repo.Secondary));
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        var original = Assert.Single(await service.ListAsync(repo.Secondary));
        await ActionRepository.PutAsync(repo.Primary, "f", "different\n");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "different");
        await repo.GitAsync(repo.Primary, "stash", "store", "-m", "duplicate", original.Oid);
        var list = await service.ListAsync(repo.Secondary);
        Assert.Equal(2, list.Count(entry => entry.Oid == original.Oid));
        var before = await repo.ObserveAsync(repo.Secondary);
        var result = await service.PopAsync(repo.Secondary, list[0], () => throw new InvalidOperationException("Must not offer confirmation."));
        Assert.False(result.Success, result.Message);
        Assert.Contains("changed", result.Message);
        Assert.Equal(before, await repo.ObserveAsync(repo.Secondary));
    }

    [Fact]
    public async Task Overlapping_windows_cannot_mutate_and_cancelled_confirmation_never_dispatches()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        using var other = new ActionRepository(); await other.InitializeAsync();
        using var cancel = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var before = await repo.ObserveAsync(repo.Primary);
        var first = new GitSidebarStashActions().StashAllAsync(repo.Primary, () =>
        {
            entered.SetResult();
            return confirm.Task;
        }, token: cancel.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var sibling = await new GitSidebarStashActions().StashAllAsync(repo.Secondary,
                () => throw new InvalidOperationException("The overlap should not be presented."));
            Assert.False(sibling.Success);
            Assert.Contains("stash action is in progress", sibling.Message, StringComparison.OrdinalIgnoreCase);
            var independent = await new GitSidebarStashActions().StashAllAsync(other.Primary, () => Task.FromResult(true));
            Assert.True(independent.Success, independent.Message);
        }
        finally { cancel.Cancel(); confirm.TrySetResult(true); }
        var stopped = await first;
        Assert.False(stopped.Success);
        Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
        var retry = await new GitSidebarStashActions().StashAllAsync(repo.Primary, () => Task.FromResult(true));
        Assert.True(retry.Success, retry.Message);
    }

    [Fact]
    public async Task Another_process_holding_repository_stash_admission_refuses_only_that_repository()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        using var other = new ActionRepository(); await other.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "already there");
        await ActionRepository.PutAsync(repo.Primary, "retry", "stash on release\n");
        var common = (await repo.GitAsync(repo.Primary, "rev-parse", "--path-format=absolute", "--git-common-dir")).Trim();
        var lockPath = Path.Combine(common, "gabcode-stash-action.lock");
        var marker = Path.Combine(Path.GetTempPath(), "gabcode-stash-holder-" + Guid.NewGuid().ToString("N"));
        var script = Path.Combine(Path.GetTempPath(), "gabcode-stash-holder-" + Guid.NewGuid().ToString("N") + ".ps1");
        await File.WriteAllTextAsync(script, "param($lockPath,$marker)\n$h=[IO.File]::Open($lockPath,'OpenOrCreate','ReadWrite','None'); try { [IO.File]::WriteAllText($marker,'ready'); Start-Sleep -Seconds 30 } finally { $h.Dispose() }");
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-File", script, lockPath, marker }) start.ArgumentList.Add(arg);
        using var holder = System.Diagnostics.Process.Start(start)!;
        try
        {
            var limit = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!File.Exists(marker) && !holder.HasExited && DateTime.UtcNow < limit) await Task.Delay(25);
            Assert.True(File.Exists(marker), "Lock-holder process did not start.");
            var original = await repo.ObserveAsync(repo.Primary);
            var sibling = await repo.ObserveAsync(repo.Secondary);
            var service = new GitSidebarStashActions();
            Assert.Equal(2, (await new GitWorktreeDiscovery().DiscoverEntriesAsync(repo.Secondary)).Count);
            var snapshot = await new WorktreeChangeReviewService().GetSnapshotAsync(repo.Primary, "main");
            Assert.False(snapshot.IsStale, snapshot.Error);
            var selected = Assert.Single(await service.ListAsync(repo.Secondary)); // Read-only stash listing is not gated.
            var result = await service.StashAllAsync(repo.Primary, () => throw new Exception("Conflicting action must not confirm."));
            var pop = await service.PopAsync(repo.Secondary, selected, () => throw new Exception("Conflicting Pop must not confirm."));
            Assert.False(result.Success);
            Assert.False(pop.Success);
            Assert.Contains("stash action is in progress", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(result.Message, pop.Message);
            Assert.Equal(original, await repo.ObserveAsync(repo.Primary));
            Assert.Equal(sibling, await repo.ObserveAsync(repo.Secondary));
            var independent = await new GitSidebarStashActions().StashAllAsync(other.Primary, () => Task.FromResult(true));
            Assert.True(independent.Success, independent.Message);
            holder.Kill(entireProcessTree: true);
            await holder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var resumed = await new GitSidebarStashActions().StashAllAsync(repo.Primary, () => Task.FromResult(true));
            Assert.True(resumed.Success, resumed.Message);
        }
        finally
        {
            if (!holder.HasExited) { holder.Kill(entireProcessTree: true); await holder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
            if (File.Exists(marker)) File.Delete(marker);
            if (File.Exists(script)) File.Delete(script);
        }
    }

    [Fact]
    public async Task Identical_external_staging_after_pop_is_not_silently_undone()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await ActionRepository.PutAsync(repo.Primary, "addition", "identical\n");
        await repo.GitAsync(repo.Primary, "add", "--", "addition");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "addition");
        var service = new GitSidebarStashActions(async () =>
        {
            // An OID comparison alone cannot distinguish new staging intent for the
            // same blob; Git must be unable to publish to the real index here.
            var failure = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() => repo.GitAsync(repo.Secondary, "add", "--", "addition"));
            Assert.Contains("index.lock", failure.Message);
        });
        var selected = Assert.Single(await service.ListAsync(repo.Secondary));
        var result = await service.PopAsync(repo.Secondary, selected, () => Task.FromResult(true));
        Assert.True(result.Success, result.Message);
        Assert.Contains("?? addition\0", (await repo.ObserveAsync(repo.Secondary)).Status);
        Assert.Equal("identical\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "addition")));
    }

    [Fact]
    public async Task External_staging_of_a_different_blob_at_a_restored_path_is_not_undone()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await ActionRepository.PutAsync(repo.Primary, "addition", "from stash\n");
        await repo.GitAsync(repo.Primary, "add", "--", "addition");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "addition");
        var service = new GitSidebarStashActions(async () =>
        {
            await ActionRepository.PutAsync(repo.Secondary, "addition", "external work\n");
            var failure = await Assert.ThrowsAsync<Xunit.Sdk.TrueException>(() => repo.GitAsync(repo.Secondary, "add", "--", "addition"));
            Assert.Contains("index.lock", failure.Message);
        });
        var selected = Assert.Single(await service.ListAsync(repo.Secondary));
        var result = await service.PopAsync(repo.Secondary, selected, () => Task.FromResult(true));
        Assert.True(result.Success, result.Message);
        Assert.Contains("?? addition\0", (await repo.ObserveAsync(repo.Secondary)).Status);
        Assert.Equal("external work\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "addition")));
    }

    [Fact]
    public async Task Stack_change_after_native_pop_reports_uncertainty_and_never_retries_or_drops()
    {
        RequireFixture("pop-native-concurrent-outcome");
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        await ActionRepository.PutAsync(repo.Primary, "f", "newer\n");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "newer");
        var entries = await new GitSidebarStashActions().ListAsync(repo.Secondary);
        var calls = 0;
        var service = new GitSidebarStashActions(async () =>
        {
            calls++;
            await repo.GitAsync(repo.Primary, "stash", "store", "-m", "concurrent external entry", entries[1].Oid);
        });
        var result = await service.PopAsync(repo.Secondary, entries[1], () => Task.FromResult(true));
        Assert.False(result.Success, result.Message);
        Assert.Contains("stash stack changed unexpectedly", result.Message);
        Assert.Contains("2 stash(es)", result.Message);
        Assert.Equal(1, calls);
        Assert.Equal(new[] { entries[1].Oid, entries[0].Oid }, (await service.ListAsync(repo.Secondary)).Select(s => s.Oid));
        Assert.Equal("older\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "f")));
    }

    [Fact]
    public async Task Cancel_and_reordered_selection_do_not_invoke_pop()
    {
        RequireFixture("pop-cancel");
        RequireFixture("pop-reordered");
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        var service = new GitSidebarStashActions(); var selected = Assert.Single(await service.ListAsync(repo.Primary));
        var before = await repo.ObserveAsync(repo.Primary);
        Assert.False((await service.PopAsync(repo.Primary, selected, () => Task.FromResult(false))).Success);
        Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
        var result = await service.PopAsync(repo.Primary, selected, async () =>
        {
            await ActionRepository.PutAsync(repo.Primary, "f", "newer\n");
            await repo.GitAsync(repo.Primary, "stash", "push", "-m", "newer");
            before = await repo.ObserveAsync(repo.Primary);
            return true;
        });
        Assert.False(result.Success, result.Message);
        Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
    }

    [Fact]
    public async Task Staged_overlap_is_refused_and_untracked_collision_retains_the_entry()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await ActionRepository.PutAsync(repo.Primary, "collision", "from stash\n");
        await repo.GitAsync(repo.Primary, "stash", "push", "-u", "-m", "with untracked");
        await ActionRepository.PutAsync(repo.Secondary, "f", "staged in target\n");
        await repo.GitAsync(repo.Secondary, "add", "--", "f");
        await ActionRepository.PutAsync(repo.Secondary, "collision", "target untracked\n");
        var service = new GitSidebarStashActions();
        var selected = Assert.Single(await service.ListAsync(repo.Secondary));
        var before = await repo.ObserveAsync(repo.Secondary);
        var refused = await service.PopAsync(repo.Secondary, selected, () => Task.FromResult(true));
        Assert.False(refused.Success, refused.Message);
        Assert.Contains("overlaps existing staged", refused.Message);
        Assert.Equal(before, await repo.ObserveAsync(repo.Secondary));
        await repo.GitAsync(repo.Secondary, "restore", "--staged", "--worktree", "--", "f");
        var conflict = await service.PopAsync(repo.Secondary, selected, () => Task.FromResult(true));
        Assert.False(conflict.Success, conflict.Message);
        Assert.Equal(selected, Assert.Single(await service.ListAsync(repo.Secondary)));
        Assert.Equal("target untracked\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "collision")));
    }

    private static void RequireFixture(string id)
    {
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "../../../../../tests/fixtures/git-sidebar-actions/cases.json"))));
        Assert.Single(json.RootElement.GetProperty("cases").EnumerateArray(), row => row.GetProperty("id").GetString() == id);
    }
}
