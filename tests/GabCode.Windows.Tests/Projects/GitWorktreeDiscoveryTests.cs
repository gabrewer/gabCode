using System.Diagnostics;
using System.IO;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

public sealed class GitWorktreeDiscoveryTests
{
    [Fact]
    public async Task Resolves_registered_branch_to_its_worktree()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode worktrees", Guid.NewGuid().ToString("N"));
        var main = Path.Combine(root, "main");
        var feature = Path.Combine(root, "wt", "feature");
        Directory.CreateDirectory(main);
        try
        {
            await Git(main, ["init", "--initial-branch", "main"]);
            await Git(main, ["config", "user.email", "test@example.invalid"]);
            await Git(main, ["config", "user.name", "Test"]);
            await File.WriteAllTextAsync(Path.Combine(main, "README.md"), "x");
            await Git(main, ["add", "."]);
            await Git(main, ["commit", "-m", "initial"]);
            Directory.CreateDirectory(Path.GetDirectoryName(feature)!);
            await Git(main, ["worktree", "add", "-b", "feature/demo", feature]);

            var worktree = await new GitWorktreeDiscovery().ResolveAsync(root, "feature/demo");

            Assert.Equal(Path.GetFullPath(feature), worktree);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Discovers_branch_bearing_worktrees_with_primary_porcelain_order()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode worktrees Ω", Guid.NewGuid().ToString("N"));
        var primary = Path.Combine(root, "primary trunk");
        var alpha = Path.Combine(root, "wt", "alpha");
        var zulu = Path.Combine(root, "wt", "zulu");
        var detached = Path.Combine(root, "wt", "detached");
        Directory.CreateDirectory(primary);
        try
        {
            await Git(primary, ["init", "--initial-branch", "trunk"]);
            await Git(primary, ["config", "user.email", "test@example.invalid"]);
            await Git(primary, ["config", "user.name", "Test"]);
            await File.WriteAllTextAsync(Path.Combine(primary, "README.md"), "x");
            await Git(primary, ["add", "."]);
            await Git(primary, ["commit", "-m", "initial"]);
            Directory.CreateDirectory(Path.GetDirectoryName(alpha)!);
            await Git(primary, ["worktree", "add", "-b", "feature/alpha", alpha]);
            await Git(primary, ["worktree", "add", "-b", "feature/zulu", zulu]);
            await Git(primary, ["worktree", "add", "--detach", detached, "HEAD"]);

            var entries = await new GitWorktreeDiscovery().DiscoverEntriesAsync(root);

            Assert.Equal(3, entries.Count);
            Assert.Equal(Path.GetFullPath(primary), entries[0].Path);
            Assert.Equal("trunk", entries[0].Branch);
            Assert.True(entries[0].IsPrimary);
            Assert.Contains(entries, entry => entry.Branch == "feature/alpha" && entry.Path == Path.GetFullPath(alpha));
            Assert.Contains(entries, entry => entry.Branch == "feature/zulu" && entry.Path == Path.GetFullPath(zulu));
            Assert.DoesNotContain(entries, entry => entry.Path == Path.GetFullPath(detached));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Ignores_dependency_and_generated_trees_when_finding_the_project_repository()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode bounded discovery Ω", Guid.NewGuid().ToString("N"));
        var main = Path.Combine(root, "main");
        var dependencyRepository = Path.Combine(root, "node_modules", "unrelated-repository");
        Directory.CreateDirectory(main);
        try
        {
            await Git(main, ["init", "--initial-branch", "trunk"]);
            await Git(main, ["config", "user.email", "test@example.invalid"]);
            await Git(main, ["config", "user.name", "Test"]);
            await File.WriteAllTextAsync(Path.Combine(main, "README.md"), "x");
            await Git(main, ["add", "."]);
            await Git(main, ["commit", "-m", "initial"]);

            Directory.CreateDirectory(dependencyRepository);
            await Git(dependencyRepository, ["init", "--initial-branch", "unrelated"]);
            await Git(dependencyRepository, ["config", "user.email", "test@example.invalid"]);
            await Git(dependencyRepository, ["config", "user.name", "Test"]);
            await File.WriteAllTextAsync(Path.Combine(dependencyRepository, "package.json"), "{}");
            await Git(dependencyRepository, ["add", "."]);
            await Git(dependencyRepository, ["commit", "-m", "unrelated"]);

            foreach (var directory in new[] { "bin", "obj", ".vs" })
            {
                Directory.CreateDirectory(Path.Combine(root, directory, "nested", "generated"));
            }

            var entries = await new GitWorktreeDiscovery().DiscoverEntriesAsync(root);

            Assert.Single(entries);
            Assert.Equal(Path.GetFullPath(main), entries[0].Path);
            Assert.Equal("trunk", entries[0].Branch);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Discovers_a_repository_after_more_than_4096_folders_within_the_time_budget()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode wide timed discovery", Guid.NewGuid().ToString("N"));
        var main = Path.Combine(root, "main");
        Directory.CreateDirectory(main);
        try
        {
            await Git(main, ["init", "--initial-branch", "trunk"]);
            for (var index = 0; index < 4100; index++)
                Directory.CreateDirectory(Path.Combine(root, $"child-{index:D4}"));

            var entries = await new GitWorktreeDiscovery().DiscoverEntriesAsync(root);

            Assert.Equal(Path.GetFullPath(main), Assert.Single(entries).Path);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Cancels_discovery_in_a_wide_tree_without_a_directory_count_failure()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode wide discovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (var index = 0; index < 256; index++) Directory.CreateDirectory(Path.Combine(root, $"child-{index:D3}"));
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitWorktreeDiscovery().DiscoverEntriesAsync(root, cancellationToken: cancellation.Token));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Rejects_noisy_stdout_and_stderr_instead_of_accepting_truncated_discovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode noisy discovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await Git(root, ["init", "--initial-branch", "trunk"]);
            var fakeGit = Path.Combine(root, "noisy-git.cmd");
            await File.WriteAllTextAsync(fakeGit, "@echo off\r\necho worktree %CD%\r\necho HEAD 000\r\necho branch refs/heads/trunk\r\necho.\r\nfor /L %%i in (1,1,5000) do @echo 012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789\r\nfor /L %%i in (1,1,5000) do @echo 012345678901234567890123456789012345678901234567890123456789012345678901234567890123456789 1>&2\r\n");

            await Assert.ThrowsAsync<InvalidDataException>(() => new GitWorktreeDiscovery(fakeGit, TimeSpan.FromSeconds(5)).DiscoverEntriesAsync(root));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Opening_discovery_can_complete_after_three_seconds()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode slow discovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await Git(root, ["init", "--initial-branch", "trunk"]);
            var fakeGit = Path.Combine(root, "slow-discovery.cmd");
            await File.WriteAllTextAsync(fakeGit, "@echo off\r\nping -n 5 127.0.0.1 > nul\r\ngit %*\r\n");
            var elapsed = Stopwatch.StartNew();
            var entries = await new GitWorktreeDiscovery(fakeGit, TimeSpan.FromSeconds(12)).DiscoverEntriesAsync(root);
            Assert.True(elapsed.Elapsed >= TimeSpan.FromSeconds(3));
            Assert.Equal(Path.GetFullPath(root), Assert.Single(entries).Path);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task User_can_cancel_a_slow_opening_discovery()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode cancel slow discovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await Git(root, ["init", "--initial-branch", "trunk"]);
            var fakeGit = Path.Combine(root, "slow-discovery.cmd");
            await File.WriteAllTextAsync(fakeGit, "@echo off\r\nping -n 9 127.0.0.1 > nul\r\ngit %*\r\n");
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                new GitWorktreeDiscovery(fakeGit, TimeSpan.FromSeconds(12)).DiscoverEntriesAsync(root, cancellationToken: cancellation.Token));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    [Fact]
    public async Task Git_command_timeout_stops_a_hung_git_process()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode hung discovery", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await Git(root, ["init", "--initial-branch", "trunk"]);
            var fakeGit = Path.Combine(root, "hung-git.cmd");
            await File.WriteAllTextAsync(fakeGit, "@echo off\r\nping -n 10 127.0.0.1 > nul\r\n");

            await Assert.ThrowsAsync<TimeoutException>(() => new GitWorktreeDiscovery(fakeGit, TimeSpan.FromMilliseconds(100)).DiscoverEntriesAsync(root));
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }

    private static async Task Git(string directory, IReadOnlyList<string> arguments)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }
}
