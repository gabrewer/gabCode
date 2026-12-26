namespace GabCode.Windows.Projects;

internal sealed record ReferencePresentationItem(string Label, string? MarkdownPath, GitHubIssueReference? Issue);

internal static class ReferenceCollectionPresentation
{
    internal static IReadOnlyList<ReferencePresentationItem> Create(WorktreeReferenceCollection collection, Func<string, bool> fileExists)
    {
        var items = new List<ReferencePresentationItem>();
        items.AddRange(collection.MarkdownPaths.Select(path => new ReferencePresentationItem(
            $"Markdown: {path}{(fileExists(path) ? string.Empty : " (missing)")}", path, null)));
        items.AddRange(collection.Issues.Select(issue => new ReferencePresentationItem(
            $"GitHub issue: {issue.DisplayName}", null, issue)));
        return items;
    }
}
