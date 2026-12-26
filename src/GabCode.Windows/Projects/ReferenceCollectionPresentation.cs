using System.IO;

namespace GabCode.Windows.Projects;

internal sealed record ReferencePresentationItem(string Label, string MenuLabel, string? MarkdownPath, GitHubIssueReference? Issue);

internal static class ReferenceCollectionPresentation
{
    internal static IReadOnlyList<ReferencePresentationItem> Create(WorktreeReferenceCollection collection, Func<string, bool> fileExists)
    {
        var items = new List<ReferencePresentationItem>();
        var names = collection.MarkdownPaths.ToLookup(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);
        foreach (var path in collection.MarkdownPaths)
        {
            var name = Path.GetFileName(path);
            var detail = names[name].Count() > 1 ? $" — {Path.GetDirectoryName(path)}" : string.Empty;
            var missing = fileExists(path) ? string.Empty : " (missing)";
            items.Add(new($"Markdown: {path}{missing}", $"{name}{detail}{missing}", path, null));
        }
        items.AddRange(collection.Issues.Select(issue => new ReferencePresentationItem(
            $"GitHub issue: {issue.DisplayName}", issue.DisplayName, null, issue)));
        return items;
    }
}
