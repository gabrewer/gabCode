using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GabCode.Windows.Projects;

internal sealed record GitHubIssueReference(string Owner, string Repository, int Number)
{
    internal string Url => $"https://github.com/{Owner}/{Repository}/issues/{Number}";

    internal string DisplayName => $"{Owner}/{Repository}#{Number}";

    internal static GitHubIssueReference Parse(string value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !uri.IsDefaultPort)
            throw new FormatException("Enter a GitHub issue URL.");

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 4 ||
            !IsNameSegment(segments[0]) ||
            !IsNameSegment(segments[1]) ||
            !string.Equals(segments[2], "issues", StringComparison.Ordinal) ||
            !int.TryParse(segments[3], out var number) ||
            number <= 0)
            throw new FormatException("Enter a GitHub issue URL.");

        return new GitHubIssueReference(segments[0], segments[1], number);
    }

    private static bool IsNameSegment(string value) =>
        value.Length != 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
}

internal sealed record WorktreeReference(string? MarkdownPath, GitHubIssueReference? Issue)
{
    internal static WorktreeReference Empty { get; } = new(null, null);
}

internal sealed record WorktreeReferenceCollection(IReadOnlyList<string> MarkdownPaths, IReadOnlyList<GitHubIssueReference> Issues);

internal sealed record WorktreeReferenceMutation<T>(T Reference, bool Changed);

internal sealed class WorktreeReferenceContextUnavailableException : InvalidOperationException { }

internal sealed class WorktreeReferenceStore
{
    private readonly string path;
    private readonly Func<bool>? contextIsLive;

    internal WorktreeReferenceStore(string? path = null, Func<bool>? contextIsLive = null)
    {
        this.contextIsLive = contextIsLive;
        this.path = path ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "gabCode",
            "worktree-references.json");
    }

    internal Task<WorktreeReferenceCollection> ReadCollectionAsync(string workspacePath, string worktreePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => WithLock(() => ToCollection(ReadAll().GetValueOrDefault(Key(workspacePath, worktreePath), PersistedReference.Empty)), cancellationToken), cancellationToken);

    internal Task<WorktreeReferenceMutation<string>> AddMarkdownAsync(string workspacePath, string worktreePath, string markdownPath, CancellationToken cancellationToken = default) =>
        ChangeMarkdownAsync(workspacePath, worktreePath, markdownPath, add: true, cancellationToken);

    internal Task<WorktreeReferenceMutation<string>> RemoveMarkdownAsync(string workspacePath, string worktreePath, string markdownPath, CancellationToken cancellationToken = default) =>
        ChangeMarkdownAsync(workspacePath, worktreePath, markdownPath, add: false, cancellationToken);

    internal Task<WorktreeReferenceMutation<GitHubIssueReference>> AddIssueAsync(string workspacePath, string worktreePath, GitHubIssueReference issue, CancellationToken cancellationToken = default) =>
        ChangeIssueAsync(workspacePath, worktreePath, issue, add: true, cancellationToken);

    internal Task<WorktreeReferenceMutation<GitHubIssueReference>> RemoveIssueAsync(string workspacePath, string worktreePath, GitHubIssueReference issue, CancellationToken cancellationToken = default) =>
        ChangeIssueAsync(workspacePath, worktreePath, issue, add: false, cancellationToken);

    private Task<WorktreeReferenceMutation<string>> ChangeMarkdownAsync(string workspacePath, string worktreePath, string markdownPath, bool add, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(markdownPath);
            if (Path.IsPathRooted(markdownPath) && !Path.IsPathFullyQualified(markdownPath))
                throw new ArgumentException("Use a worktree-relative or fully qualified Markdown path.", nameof(markdownPath));
            var reference = ValidateMarkdown(Path.GetFullPath(markdownPath, Path.GetFullPath(worktreePath)), requireFile: add);
            return MutateCollection(workspacePath, worktreePath, reference, add, cancellationToken,
                current => ToCollection(current).MarkdownPaths,
                (current, paths) => current with { MarkdownPaths = paths, MarkdownPath = null },
                (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        }, cancellationToken);

    private Task<WorktreeReferenceMutation<GitHubIssueReference>> ChangeIssueAsync(string workspacePath, string worktreePath, GitHubIssueReference issue, bool add, CancellationToken cancellationToken) =>
        Task.Run(() => MutateCollection(workspacePath, worktreePath, GitHubIssueReference.Parse(issue.Url), add, cancellationToken,
            current => ToCollection(current).Issues,
            (current, issues) => current with { IssueUrls = issues.Select(i => i.Url).ToArray(), IssueUrl = null },
            (a, b) => string.Equals(a.Url, b.Url, StringComparison.OrdinalIgnoreCase)), cancellationToken);

    private WorktreeReferenceMutation<T> MutateCollection<T>(string workspacePath, string worktreePath, T value, bool add, CancellationToken cancellationToken,
        Func<PersistedReference, IReadOnlyList<T>> get, Func<PersistedReference, T[], PersistedReference> set, Func<T, T, bool> same) where T : class =>
        Change(workspacePath, worktreePath, current =>
        {
            var items = get(current);
            var existing = items.FirstOrDefault(item => same(item, value));
            if (add == (existing is not null)) return (null, new WorktreeReferenceMutation<T>(existing ?? value, false));
            var updated = add ? items.Append(value) : items.Where(item => !same(item, value));
            return (set(current, updated.ToArray()), new WorktreeReferenceMutation<T>(existing ?? value, true));
        }, cancellationToken);

    internal Task<WorktreeReference> ReadAsync(string workspacePath, string worktreePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => WithLock(() =>
        {
            var references = ReadAll();
            return references.TryGetValue(Key(workspacePath, worktreePath), out var stored)
                ? ToReference(stored)
                : WorktreeReference.Empty;
        }, cancellationToken), cancellationToken);

    internal Task SaveMarkdownAsync(string workspacePath, string worktreePath, string markdownPath, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var normalizedMarkdownPath = ValidateMarkdown(markdownPath);
            Mutate(workspacePath, worktreePath, current => current with { MarkdownPath = normalizedMarkdownPath }, cancellationToken);
        }, cancellationToken);

    internal Task SaveIssueAsync(string workspacePath, string worktreePath, GitHubIssueReference issue, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(issue);
        return Task.Run(() =>
            Mutate(workspacePath, worktreePath, current => current with { IssueUrl = GitHubIssueReference.Parse(issue.Url).Url }, cancellationToken), cancellationToken);
    }

    internal Task RemoveMarkdownAsync(string workspacePath, string worktreePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => Mutate(workspacePath, worktreePath, current => { var selected = ToReference(current).MarkdownPath; return current with { MarkdownPath = null, MarkdownPaths = ToCollection(current).MarkdownPaths.Where(p => !string.Equals(p, selected, StringComparison.OrdinalIgnoreCase)).ToArray() }; }, cancellationToken), cancellationToken);

    internal Task RemoveIssueAsync(string workspacePath, string worktreePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => Mutate(workspacePath, worktreePath, current => { var selected = ToReference(current).Issue?.Url; return current with { IssueUrl = null, IssueUrls = ToCollection(current).Issues.Where(i => !string.Equals(i.Url, selected, StringComparison.OrdinalIgnoreCase)).Select(i => i.Url).ToArray() }; }, cancellationToken), cancellationToken);

    internal Task RemoveWorktreeAsync(string workspacePath, string worktreePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => WithLock(() =>
        {
            var references = ReadAll();
            if (references.Remove(Key(workspacePath, worktreePath)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                WriteAll(references);
            }
            return 0;
        }, cancellationToken), cancellationToken);

    private void Mutate(string workspacePath, string worktreePath, Func<PersistedReference, PersistedReference> mutate, CancellationToken cancellationToken) =>
        Change(workspacePath, worktreePath, current => (mutate(current), 0), cancellationToken);

    private T Change<T>(string workspacePath, string worktreePath, Func<PersistedReference, (PersistedReference? Updated, T Result)> change, CancellationToken cancellationToken) =>
        WithLock(() =>
        {
            var references = ReadAll();
            var key = Key(workspacePath, worktreePath);
            var (updated, result) = change(references.GetValueOrDefault(key, PersistedReference.Empty));
            if (updated is null) return result;
            if (string.IsNullOrWhiteSpace(updated.MarkdownPath) && string.IsNullOrWhiteSpace(updated.IssueUrl) &&
                (updated.MarkdownPaths?.Length ?? 0) == 0 && (updated.IssueUrls?.Length ?? 0) == 0) references.Remove(key);
            else references[key] = updated;
            cancellationToken.ThrowIfCancellationRequested();
            WriteAll(references);
            return result;
        }, cancellationToken);

    private Dictionary<string, PersistedReference> ReadAll()
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, PersistedReference>>(File.ReadAllText(path));
            if (parsed is null || parsed.Values.Any(value => value is null)) throw new JsonException("Reference metadata must contain valid records.");
            return new(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
        catch (DirectoryNotFoundException) { return new(StringComparer.OrdinalIgnoreCase); }
        catch (JsonException error) { throw new IOException("Stored references are unreadable. No references were changed.", error); }
    }

    private void WriteAll(Dictionary<string, PersistedReference> references)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(references));
            RequireLiveContext();
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private T WithLock<T>(Func<T> action, CancellationToken cancellationToken)
    {
        var mutexName = $"Local\\gabCode.worktreeReferences.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())))}";
        using var mutex = new Mutex(initiallyOwned: false, mutexName);
        var acquired = false;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            while (!acquired && stopwatch.Elapsed < TimeSpan.FromSeconds(2))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(50)); }
                catch (AbandonedMutexException) { acquired = true; }
            }
            if (!acquired) throw new IOException("Timed out while saving worktree references.");
            cancellationToken.ThrowIfCancellationRequested();
            RequireLiveContext();
            return action();
        }
        finally
        {
            if (acquired) mutex.ReleaseMutex();
        }
    }

    private void RequireLiveContext()
    {
        if (contextIsLive?.Invoke() == false) throw new WorktreeReferenceContextUnavailableException();
    }

    private static string Key(string workspacePath, string worktreePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(worktreePath);
        return $"{Path.GetFullPath(workspacePath)}\u001F{WorktreePath.Normalize(worktreePath)}";
    }

    private static string ValidateMarkdown(string markdownPath, bool requireFile = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markdownPath);
        var fullPath = Path.GetFullPath(markdownPath);
        var extension = Path.GetExtension(fullPath);
        if (!string.Equals(extension, ".md", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(extension, ".markdown", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a Markdown file.", nameof(markdownPath));
        if (requireFile && !File.Exists(fullPath)) throw new FileNotFoundException("The Markdown file could not be found.", fullPath);
        return fullPath;
    }

    private static WorktreeReference ToReference(PersistedReference stored)
    {
        var collection = ToCollection(stored);
        var markdownPath = IsStoredMarkdownPath(stored.MarkdownPath) ? Path.GetFullPath(stored.MarkdownPath!) : collection.MarkdownPaths.FirstOrDefault();
        var issue = collection.Issues.FirstOrDefault(i => string.Equals(i.Url, stored.IssueUrl, StringComparison.OrdinalIgnoreCase)) ?? collection.Issues.FirstOrDefault();
        return markdownPath is null && issue is null ? WorktreeReference.Empty : new WorktreeReference(markdownPath, issue);
    }

    private static bool IsStoredMarkdownPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value)) return false;
        try
        {
            var fullPath = Path.GetFullPath(value);
            return string.Equals(Path.GetExtension(fullPath), ".md", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetExtension(fullPath), ".markdown", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static WorktreeReferenceCollection ToCollection(PersistedReference stored)
    {
        var paths = (stored.MarkdownPaths ?? []).Concat(stored.MarkdownPath is null ? [] : [stored.MarkdownPath]).Where(IsStoredMarkdownPath).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var issues = new List<GitHubIssueReference>();
        foreach (var url in (stored.IssueUrls ?? []).Concat(stored.IssueUrl is null ? [] : [stored.IssueUrl]))
            try { var issue = GitHubIssueReference.Parse(url); if (!issues.Any(i => string.Equals(i.Url, issue.Url, StringComparison.OrdinalIgnoreCase))) issues.Add(issue); } catch (FormatException) { }
        return new(paths, issues);
    }

    private sealed record PersistedReference(string? MarkdownPath, string? IssueUrl, string[]? MarkdownPaths = null, string[]? IssueUrls = null)
    {
        internal static PersistedReference Empty { get; } = new(null, null);
    }
}
