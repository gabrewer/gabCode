using System.Diagnostics;
using System.IO;
using System.Text.Json;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

// Keep Git sidebar integration cases in a dedicated collection for predictable fixture runtime.
// These multi-command cases must not contend with those deadline assertions.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GitSidebarIntegrationCollection
{
    public const string Name = "Git sidebar real-repository integration";
}

[Collection(GitSidebarIntegrationCollection.Name)]
public sealed class GitSidebarActionsBaselineTests
{
    [Fact]
    public async Task Action_fixtures_can_be_seeded_and_observed_in_two_real_worktrees_without_writes()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "../../../../../tests/fixtures/git-sidebar-actions/cases.json"))));
        Assert.Equal(1, fixture.RootElement.GetProperty("schemaVersion").GetInt32());
        var cases = fixture.RootElement.GetProperty("cases").EnumerateArray().ToDictionary(
            row => row.GetProperty("id").GetString()!, StringComparer.Ordinal);
        Assert.Contains("stage-untracked-literal", cases.Keys);
        Assert.Contains("stage-mixed", cases.Keys);
        Assert.Contains("ignore-nested-override", cases.Keys);
        Assert.Contains("pop-latest", cases.Keys);

        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older", "--", "f");
        await ActionRepository.PutAsync(repo.Primary, "f", "newer\n");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "newer", "--", "f");
        await ActionRepository.PutAsync(repo.Primary, "f", "staged\n");
        await repo.GitAsync(repo.Primary, "add", "--", "f");
        await ActionRepository.PutAsync(repo.Primary, "f", "more\n");
        await ActionRepository.PutAsync(repo.Primary, "dir/[a] é.txt", "literal\n");
        await ActionRepository.PutAsync(repo.Primary, "dir/a é.txt", "different\n");
        await ActionRepository.PutAsync(repo.Primary, "ignored.txt", "ignored\n");
        await ActionRepository.PutAsync(repo.Secondary, "f", "linked changes\n");

        var a = await repo.ObserveAsync(repo.Primary);
        var b = await repo.ObserveAsync(repo.Secondary);
        Assert.Equal("staged\n", await repo.GitAsync(repo.Primary, "show", ":f"));
        Assert.Equal("base\n", await repo.GitAsync(repo.Secondary, "show", ":f"));
        Assert.Equal("more\n", await File.ReadAllTextAsync(Path.Combine(repo.Primary, "f")));
        Assert.Equal("linked changes\n", await File.ReadAllTextAsync(Path.Combine(repo.Secondary, "f")));
        Assert.Contains("MM f\0", a.Status);
        Assert.Contains(" M f\0", b.Status);
        Assert.Contains("?? dir/[a] é.txt\0", a.Status);
        Assert.Contains("?? dir/a é.txt\0", a.Status);
        Assert.Contains("!! ignored.txt\0", a.Status);
        Assert.Equal(a.Stashes, b.Stashes);
        var stashes = a.Stashes.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Collection(stashes, newest => Assert.EndsWith("newer", newest), oldest => Assert.EndsWith("older", oldest));
        Assert.NotEqual(stashes[0].Split('\0')[0], stashes[1].Split('\0')[0]);

        var service = new WorktreeChangeReviewService();
        var primary = await service.GetSnapshotAsync(repo.Primary, "main");
        Assert.False(primary.IsStale, primary.Error);
        Assert.Contains(primary.Working, file => file.Path == "f" && file.Group == ReviewGroup.Staged);
        Assert.Contains(primary.Working, file => file.Path == "f" && file.Group == ReviewGroup.Unstaged);
        Assert.Contains(primary.Working, file => file.Path == "dir/[a] é.txt" && file.Status == ReviewStatus.Untracked);
        Assert.DoesNotContain(primary.Working, file => file.Path == "ignored.txt");
        var linked = await service.GetSnapshotAsync(repo.Secondary, "main");
        Assert.False(linked.IsStale, linked.Error);
        Assert.Collection(linked.Working, file =>
        {
            Assert.Equal("f", file.Path);
            Assert.Equal(ReviewGroup.Unstaged, file.Group);
        });
        Assert.Equal(a, await repo.ObserveAsync(repo.Primary));
        Assert.Equal(b, await repo.ObserveAsync(repo.Secondary));
    }
}

internal sealed class ActionRepository : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "gabCode actions Ω " + Guid.NewGuid().ToString("N"));
    internal string Primary => Path.Combine(root, "trunk");
    internal string Secondary => Path.Combine(root, "linked");

    internal async Task InitializeAsync()
    {
        Directory.CreateDirectory(Primary);
        await GitAsync(Primary, "init", "--initial-branch=main");
        await GitAsync(Primary, "config", "core.autocrlf", "false");
        await PutAsync(Primary, "f", "base\n");
        await PutAsync(Primary, ".gitignore", "/ignored.txt\n");
        await GitAsync(Primary, "add", "--", "f", ".gitignore");
        await GitAsync(Primary, "commit", "-m", "base");
        await GitAsync(Primary, "worktree", "add", "-b", "linked", Secondary);
        await PutAsync(Primary, "f", "older\n");
    }

    internal static async Task PutAsync(string directory, string relative, string content)
    {
        var path = Path.Combine(directory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, content);
    }

    internal async Task<(string Status, string Index, string Stashes)> ObserveAsync(string directory) =>
        (await GitAsync(directory, "status", "--porcelain=v1", "-z", "--ignored", "--untracked-files=all"),
         await GitAsync(directory, "ls-files", "--stage", "-z"),
         await GitAsync(directory, "stash", "list", "--format=%H%x00%gs"));

    internal async Task<string> GitAsync(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            CreateNoWindow = true
        };
        // Never let a caller's shell target Git setup commands at a different checkout.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(root, "no-global-config");
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        foreach (var name in new[] { "GIT_AUTHOR_NAME", "GIT_COMMITTER_NAME" })
            start.Environment[name] = "gabCode Test";
        foreach (var name in new[] { "GIT_AUTHOR_EMAIL", "GIT_COMMITTER_EMAIL" })
            start.Environment[name] = "test@example.invalid";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Git did not start.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var stderr = await errors;
            Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} returned {process.ExitCode}: {stderr}");
            return await output;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            throw new TimeoutException($"Git test setup timed out: {string.Join(' ', arguments)}");
        }
    }

    public void Dispose()
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }
}
