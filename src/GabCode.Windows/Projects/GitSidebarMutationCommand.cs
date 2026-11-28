using System.Diagnostics;
using System.IO;
using System.Text;

namespace GabCode.Windows.Projects;

// Explicit action command boundary. Refresh/read-only adapters have no path to these commands.
internal sealed class GitSidebarCommandException(int exitCode, string message) : InvalidOperationException(message)
{
    internal int ExitCode { get; } = exitCode;
}

internal sealed class GitSidebarMutationCommand(string executable = "git")
{
    // File and stash actions on one worktree share in-process admission. Different
    // worktrees are independent here; the stash stack has its own repository guard.
    private static readonly HashSet<string> ActiveWorktrees = new(WorktreePath.Comparer);

    internal static IDisposable? TryEnterWorktree(string path)
    {
        var root = WorktreePath.Normalize(path);
        lock (ActiveWorktrees) return ActiveWorktrees.Add(root) ? new WorktreeLease(root) : null;
    }

    private sealed class WorktreeLease(string root) : IDisposable
    {
        private string? path = root;

        public void Dispose()
        {
            var released = Interlocked.Exchange(ref path, null);
            if (released is not null)
                lock (ActiveWorktrees) ActiveWorktrees.Remove(released);
        }
    }

    private static readonly string[] TargetOverrides =
    [
        "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
        "GIT_NAMESPACE", "GIT_PREFIX", "GIT_IMPLICIT_WORK_TREE", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT",
        "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_LITERAL_PATHSPECS",
        "GIT_GLOB_PATHSPECS", "GIT_NOGLOB_PATHSPECS", "GIT_ICASE_PATHSPECS"
    ];

    internal static void RefuseTargetOverrides()
    {
        if (Array.Exists(TargetOverrides, v => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))))
            throw new InvalidOperationException("Git environment overrides prevent verifying the selected worktree.");
    }

    internal async Task<string> TextAsync(string root, CancellationToken token, params string[] arguments) =>
        new UTF8Encoding(false, true).GetString(await RunAsync(root, token, arguments).ConfigureAwait(false));

    internal Task<byte[]> RunAsync(string root, CancellationToken token, params string[] arguments) =>
        RunCoreAsync(root, null, token, arguments);

    internal Task<byte[]> RunWithPrivateIndexAsync(string root, string privateIndex, CancellationToken token, params string[] arguments) =>
        RunCoreAsync(root, privateIndex, token, arguments);

    private async Task<byte[]> RunCoreAsync(string root, string? privateIndex, CancellationToken token, string[] arguments)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true };
        info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        info.ArgumentList.Add("--no-pager");
        // Native stash push calls clean with its own pathspec magic to remove captured untracked
        // files. There are no user pathspecs in this command; forcing literal there breaks cleanup.
        if (arguments is not ["stash", "push", ..]) info.ArgumentList.Add("--literal-pathspecs");
        foreach (var arg in new[] { "-c", "core.fsmonitor=false", "-c", "core.hooksPath=NUL" })
            info.ArgumentList.Add(arg);
        if (privateIndex is not null)
        {
            info.Environment["GIT_INDEX_FILE"] = privateIndex;
            foreach (var arg in new[] { "-c", "core.splitIndex=false", "-c", "index.sparse=false" })
                info.ArgumentList.Add(arg);
        }
        foreach (var arg in arguments) info.ArgumentList.Add(arg);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var operationToken = deadline.Token;
        try
        {
            operationToken.ThrowIfCancellationRequested();
            using var owned = OwnedGitProcess.Start(info);
            var output = ReadAsync(owned.StandardOutput.BaseStream, 32 * 1024 * 1024, operationToken);
            var error = ReadAsync(owned.StandardError.BaseStream, 64 * 1024, operationToken);
            var exit = owned.Process.WaitForExitAsync(operationToken);
            try
            {
                var pending = new List<Task> { output, error, exit };
                while (pending.Count != 0)
                {
                    var finished = await Task.WhenAny(pending).WaitAsync(operationToken).ConfigureAwait(false);
                    await finished.ConfigureAwait(false);
                    pending.Remove(finished);
                }
                if (owned.Process.ExitCode != 0)
                {
                    var diagnostic = Encoding.UTF8.GetString(await error.ConfigureAwait(false)).Trim();
                    var firstLine = diagnostic.Split('\n', 2)[0].TrimEnd('\r');
                    throw new GitSidebarCommandException(owned.Process.ExitCode, firstLine.Length > 500 ? firstLine[..500] :
                        firstLine.Length != 0 ? firstLine : $"Git exited {owned.Process.ExitCode}.");
                }
                return await output.ConfigureAwait(false);
            }
            finally
            {
                deadline.Cancel();
                owned.Stop();
                await owned.WaitForEmptyAsync().ConfigureAwait(false);
                try { await Task.WhenAll(output, error, exit).WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception e) when (e is not TimeoutException) { /* The original failure remains authoritative. */ }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Git action timed out. Check the refreshed state before trying again.");
        }
    }

    private static async Task<byte[]> ReadAsync(Stream input, int limit, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int size;
        while ((size = await input.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + size > limit) throw new InvalidDataException("Git action output exceeded its limit.");
            buffer.Write(chunk, 0, size);
        }
        return buffer.ToArray();
    }
}
