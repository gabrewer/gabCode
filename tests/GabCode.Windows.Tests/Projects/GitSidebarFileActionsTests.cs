using System.IO;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

[Collection(GitSidebarIntegrationCollection.Name)]
public sealed class GitSidebarFileActionsTests
{
    [Theory]
    [InlineData("stage-mixed", true, "more\n")]
    [InlineData("unstage-mixed", false, "base\n")]
    public async Task Mixed_state_changes_only_the_selected_index_entry(string id, bool stage, string expectedIndex)
    {
        RequireFixture(id);
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        await ActionRepository.PutAsync(repo.Primary, "f", "staged\n");
        await repo.GitAsync(repo.Primary, "add", "--", "f");
        await ActionRepository.PutAsync(repo.Primary, "f", "more\n");
        await ActionRepository.PutAsync(repo.Primary, "other", "other\n");
        await repo.GitAsync(repo.Primary, "add", "--", "other");
        var linked = await repo.ObserveAsync(repo.Secondary);
        var result = await Act(repo, "f", stage ? SidebarFileAction.Stage : SidebarFileAction.Unstage);
        Assert.True(result.Success, result.Message);
        Assert.Equal(expectedIndex, await repo.GitAsync(repo.Primary, "show", ":f"));
        Assert.Equal("more\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
        Assert.Equal("other\n", await repo.GitAsync(repo.Primary, "show", ":other"));
        Assert.Equal(linked, await repo.ObserveAsync(repo.Secondary));
    }

    [Fact]
    public async Task Stage_then_unstage_nested_literal_leaves_neighbor_and_working_bytes()
    {
        RequireFixture("stage-untracked-literal");
        RequireFixture("unstage-added");
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        const string file = "dir/[a] é.txt";
        const string neighbor = "dir/a é.txt";
        await ActionRepository.PutAsync(repo.Primary, file, "literal\n");
        await ActionRepository.PutAsync(repo.Primary, neighbor, "different\n");
        var linked = await repo.ObserveAsync(repo.Secondary);
        var staged = await Act(repo, file, SidebarFileAction.Stage);
        Assert.True(staged.Success, staged.Message);
        Assert.Equal("literal\n", await repo.GitAsync(repo.Primary, "show", ":" + file));
        Assert.Contains("?? " + neighbor + "\0", (await repo.ObserveAsync(repo.Primary)).Status);
        var unstaged = await Act(repo, file, SidebarFileAction.Unstage);
        Assert.True(unstaged.Success, unstaged.Message);
        var observed = await repo.ObserveAsync(repo.Primary);
        Assert.Contains("?? " + file + "\0", observed.Status);
        Assert.DoesNotContain(file, observed.Index);
        Assert.Equal("literal\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, file)));
        Assert.Equal("different\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, neighbor)));
        Assert.Equal(linked, await repo.ObserveAsync(repo.Secondary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discard_restores_working_path_without_index_or_linked_changes(bool deleted)
    {
        if (deleted) RequireFixture("discard-tracked-deletion");
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        if (deleted) File.Delete(Path.Combine(repo.Primary, "f"));
        var before = await repo.ObserveAsync(repo.Primary);
        var linked = await repo.ObserveAsync(repo.Secondary);
        var result = await Act(repo, "f", SidebarFileAction.Discard, () => Task.FromResult(true));
        Assert.True(result.Success, result.Message);
        Assert.Equal("base\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
        var after = await repo.ObserveAsync(repo.Primary);
        Assert.Equal(before.Index, after.Index);
        Assert.DoesNotContain(" f\0", after.Status);
        Assert.Equal(linked, await repo.ObserveAsync(repo.Secondary));
    }

    [Theory]
    [InlineData("discard-cancel")]
    [InlineData("discard-stale-confirmation")]
    [InlineData("discard-mixed-refused")]
    [InlineData("worktree-switch")]
    public async Task Discard_confirmation_never_targets_unconfirmed_state_or_the_linked_worktree(string id)
    {
        RequireFixture(id);
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        if (id == "discard-mixed-refused")
            await repo.GitAsync(repo.Primary, "add", "--", "f");
        await ActionRepository.PutAsync(repo.Primary, "f", "dirty\n");
        await ActionRepository.PutAsync(repo.Secondary, "f", "linked\n");
        var aPath = repo.Primary;
        var b = await repo.ObserveAsync(repo.Secondary);
        var expected = await repo.ObserveAsync(repo.Primary);
        var asked = false;
        var result = await Act(repo, "f", SidebarFileAction.Discard, async () =>
        {
            asked = true;
            if (id == "discard-cancel") return false;
            if (id == "discard-stale-confirmation")
            {
                await repo.GitAsync(repo.Primary, "add", "--", "f");
                expected = await repo.ObserveAsync(repo.Primary);
            }
            if (id == "worktree-switch") aPath = repo.Secondary;
            return true;
        }, () => aPath == repo.Primary);
        Assert.False(result.Success, result.Message);
        Assert.Equal(id != "discard-mixed-refused", asked);
        Assert.Equal(expected, await repo.ObserveAsync(repo.Primary));
        Assert.Equal(b, await repo.ObserveAsync(repo.Secondary));
        Assert.Equal("dirty\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
        Assert.Equal("linked\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "f")));
    }

    [Theory]
    [InlineData("ignore-exact", "dir/[a] #.txt", true)]
    [InlineData("ignore-nested-override", "dir/f.txt", false)]
    public async Task Ignore_appends_at_root_without_staging_or_changing_git_precedence(string id, string file, bool ignored)
    {
        RequireFixture(id);
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        const string staged = "/ignored.txt\r\n# staged\r\n";
        const string working = "/ignored.txt\r\n# staged\r\n# working no newline";
        await ActionRepository.PutAsync(repo.Primary, ".gitignore", staged);
        await repo.GitAsync(repo.Primary, "add", "--", ".gitignore");
        await ActionRepository.PutAsync(repo.Primary, ".gitignore", working);
        const string nested = "!f.txt\n";
        if (!ignored) await ActionRepository.PutAsync(repo.Primary, "dir/.gitignore", nested);
        await ActionRepository.PutAsync(repo.Primary, file, "selected\n");
        await ActionRepository.PutAsync(repo.Primary, "dir/a #.txt", "other\n");
        var linked = await repo.ObserveAsync(repo.Secondary);
        var result = await Act(repo, file, SidebarFileAction.Ignore);
        Assert.True(result.Success, result.Message);
        var ignore = await File.ReadAllTextAsync(Path.Combine(repo.Primary, ".gitignore"));
        Assert.StartsWith(working + "\r\n/dir/", ignore);
        Assert.Equal(staged, await repo.GitAsync(repo.Primary, "show", ":.gitignore"));
        Assert.Equal("selected\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, file)));
        var status = (await repo.ObserveAsync(repo.Primary)).Status;
        Assert.Contains((ignored ? "!! " : "?? ") + file + "\0", status);
        Assert.Contains("?? dir/a #.txt\0", status);
        if (!ignored) Assert.Equal(nested, await File.ReadAllTextAsync(Path.Combine(repo.Primary, "dir/.gitignore")));
        Assert.Equal(linked, await repo.ObserveAsync(repo.Secondary));
    }

    [Fact]
    public async Task A_live_index_lock_refuses_stage_and_preserves_unrelated_state()
    {
        RequireFixture("git-lock");
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        var index = (await repo.GitAsync(repo.Primary, "rev-parse", "--path-format=absolute", "--git-path", "index")).Trim();
        var before = await repo.ObserveAsync(repo.Primary);
        await File.WriteAllTextAsync(index + ".lock", "external lock");
        try
        {
            var result = await Act(repo, "f", SidebarFileAction.Stage);
            Assert.False(result.Success, result.Message);
            Assert.Contains("lock", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
            Assert.Equal("external lock", await File.ReadAllTextAsync(index + ".lock"));
            Assert.Equal("older\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
        }
        finally { File.Delete(index + ".lock"); }
    }

    [Fact]
    public async Task Discard_refuses_when_working_bytes_change_without_a_porcelain_change()
    {
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        var before = await repo.ObserveAsync(repo.Primary);
        var result = await Act(repo, "f", SidebarFileAction.Discard, async () =>
        {
            await ActionRepository.PutAsync(repo.Primary, "f", "newer\n");
            return true;
        });
        Assert.False(result.Success, result.Message);
        Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
        Assert.Equal("newer\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
    }

    [Fact]
    public async Task Ignore_never_overwrites_a_concurrent_writer()
    {
        RequireFixture("ignore-concurrent-edit");
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        await ActionRepository.PutAsync(repo.Primary, "candidate", "untracked\n");
        var expected = (await repo.ObserveAsync(repo.Primary)).Index;
        var ignore = Path.Combine(repo.Primary, ".gitignore");
        using (var writer = new FileStream(ignore, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            var result = await Act(repo, "candidate", SidebarFileAction.Ignore, stillCurrent: () =>
            {
                writer.Write("# external\n"u8);
                writer.Flush();
                return true;
            });
            Assert.False(result.Success, result.Message);
        }
        Assert.All((await File.ReadAllLinesAsync(ignore)).Skip(1), line => Assert.Equal("# external", line));
        Assert.Contains("# external\n", await File.ReadAllTextAsync(ignore));
        Assert.Equal(expected, (await repo.ObserveAsync(repo.Primary)).Index);
        Assert.Equal("untracked\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "candidate")));
    }

    [Fact]
    public async Task Rename_pairs_and_unmerged_index_entries_are_not_ordinary_file_actions()
    {
        RequireFixture("rename-ambiguous");
        RequireFixture("conflict-refused");
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "mv", "f", "renamed");
        var rename = await repo.ObserveAsync(repo.Primary);
        Assert.False((await Act(repo, "renamed", SidebarFileAction.Unstage)).Success);
        Assert.Equal(rename, await repo.ObserveAsync(repo.Primary));
        Assert.Equal("older\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "renamed")));

        await repo.GitAsync(repo.Primary, "restore", "--staged", "--worktree", "--", "f", "renamed");
        var original = (await repo.GitAsync(repo.Primary, "rev-parse", "HEAD")).Trim();
        await ActionRepository.PutAsync(repo.Primary, "f", "our version\n");
        await repo.GitAsync(repo.Primary, "commit", "-am", "ours");
        var ours = (await repo.GitAsync(repo.Primary, "rev-parse", "HEAD")).Trim();
        await repo.GitAsync(repo.Primary, "switch", "--detach", original);
        await ActionRepository.PutAsync(repo.Primary, "f", "their version\n");
        await repo.GitAsync(repo.Primary, "commit", "-am", "theirs");
        await repo.GitAsync(repo.Primary, "read-tree", "-m", original, "HEAD", ours);
        var conflict = await repo.ObserveAsync(repo.Primary);
        Assert.Contains("UU f\0", conflict.Status);
        Assert.False((await Act(repo, "f", SidebarFileAction.Stage)).Success);
        Assert.False((await Act(repo, "f", SidebarFileAction.Discard)).Success);
        Assert.Equal(conflict, await repo.ObserveAsync(repo.Primary));
        Assert.Equal("their version\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
    }

    [Fact]
    public async Task Unborn_HEAD_does_not_allow_discard()
    {
        RequireFixture("unborn-discard-refused");
        using var repo = new ActionRepository();
        Directory.CreateDirectory(repo.Primary);
        await repo.GitAsync(repo.Primary, "init", "--initial-branch=main");
        await ActionRepository.PutAsync(repo.Primary, "f", "new\n");
        var before = await repo.ObserveAsync(repo.Primary);
        var result = await Act(repo, "f", SidebarFileAction.Discard, () => throw new InvalidOperationException("Must not ask"));
        Assert.False(result.Success);
        Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
        Assert.Equal("new\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
    }

    [Fact]
    public async Task Root_ignore_symlink_does_not_modify_its_target()
    {
        RequireFixture("ignore-symlink-refused");
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        var target = Path.Combine(repo.Secondary, "f");
        var link = Path.Combine(repo.Primary, ".gitignore");
        File.Delete(link);
        File.CreateSymbolicLink(link, target);
        try
        {
            await ActionRepository.PutAsync(repo.Primary, "candidate", "untracked\n");
            var before = await repo.ObserveAsync(repo.Primary);
            var result = await Act(repo, "candidate", SidebarFileAction.Ignore);
            Assert.False(result.Success, result.Message);
            Assert.Contains("reparse point", result.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(before, await repo.ObserveAsync(repo.Primary));
            Assert.Equal(target, new FileInfo(link).LinkTarget);
            Assert.Equal("base\n", await File.ReadAllTextAsync(target));
            Assert.Equal("untracked\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "candidate")));
        }
        finally { File.Delete(link); }
    }

    [Fact]
    public async Task External_git_cannot_replace_the_selected_index_entry_during_final_unstage_check()
    {
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "add", "--", "f");
        await ActionRepository.PutAsync(repo.Primary, "f", "external candidate\n");
        var callbackCount = 0;
        var result = await Act(repo, "f", SidebarFileAction.Unstage, stillCurrent: () =>
        {
            callbackCount++;
            var failure = Assert.Throws<Xunit.Sdk.TrueException>(() =>
                repo.GitAsync(repo.Primary, "add", "--", "f").GetAwaiter().GetResult());
            Assert.Contains("index.lock", failure.Message);
            return true;
        });
        Assert.True(result.Success, result.Message);
        Assert.Equal(2, callbackCount);
        Assert.Equal("base\n", await repo.GitAsync(repo.Primary, "show", ":f"));
        Assert.Equal("external candidate\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
    }

    private static async Task<SidebarActionResult> Act(ActionRepository repo, string path, SidebarFileAction action,
        Func<Task<bool>>? confirm = null, Func<bool>? stillCurrent = null)
    {
        var snapshot = await new WorktreeChangeReviewService().GetSnapshotAsync(repo.Primary, "main");
        Assert.False(snapshot.IsStale, snapshot.Error);
        return await new GitSidebarFileActions().ExecuteAsync(snapshot, path, action, confirm, stillCurrent);
    }

    private static void RequireFixture(string id)
    {
        using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "../../../../../tests/fixtures/git-sidebar-actions/cases.json"))));
        Assert.Single(json.RootElement.GetProperty("cases").EnumerateArray(), row => row.GetProperty("id").GetString() == id);
    }
}
