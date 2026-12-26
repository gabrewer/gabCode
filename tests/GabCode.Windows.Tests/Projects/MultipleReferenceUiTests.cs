using System.IO;
using System.Text.Json;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

public sealed class MultipleReferenceUiTests
{
    [Fact]
    public void Setup_examples_preserve_executable_path_and_forward_only_the_binding_name()
    {
        const string executable = @"C:\Program Files\gabCode 📎\GabCode.Windows.exe";
        var examples = WorktreeMcpSetupDialog.Examples(executable);
        Assert.Contains("command = \"C:\\\\Program Files\\\\gabCode 📎\\\\GabCode.Windows.exe\"", examples[0].Configuration);
        Assert.Contains("env_vars = [\"GABCODE_MCP_BINDING\"]", examples[0].Configuration);
        using var json = JsonDocument.Parse(examples[1].Configuration);
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("gabcode");
        Assert.Equal(executable, server.GetProperty("command").GetString());
        Assert.Equal("--mcp-stdio", server.GetProperty("args")[0].GetString());
        Assert.False(server.TryGetProperty("env", out _));
    }

    [Fact]
    public async Task Individual_removal_keeps_other_same_named_references_and_original_files()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabcode-reference-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "one"));
        Directory.CreateDirectory(Path.Combine(root, "two"));
        try
        {
            var first = Path.Combine(root, "one", "plan.md");
            var second = Path.Combine(root, "two", "plan.md");
            await File.WriteAllTextAsync(first, "first");
            await File.WriteAllTextAsync(second, "second");
            var store = new WorktreeReferenceStore(Path.Combine(root, "references.json"));
            var workspace = Path.Combine(root, "workspace.gabcode");
            await store.AddMarkdownAsync(workspace, root, first);
            await store.AddMarkdownAsync(workspace, root, second);
            await store.RemoveMarkdownAsync(workspace, root, first);
            var remaining = await store.ReadCollectionAsync(workspace, root);
            Assert.Equal(second, Assert.Single(remaining.MarkdownPaths));
            Assert.Equal("first", await File.ReadAllTextAsync(first));
            Assert.Equal("second", await File.ReadAllTextAsync(second));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Collection_presentation_distinguishes_same_names_and_retains_missing_paths()
    {
        var collection = new WorktreeReferenceCollection(
            [@"C:\one\plan.md", @"C:\two\plan.md"],
            [new GitHubIssueReference("one", "repo", 42), new GitHubIssueReference("two", "repo", 42)]);
        var items = ReferenceCollectionPresentation.Create(collection, _ => false);
        Assert.Equal(4, items.Count);
        Assert.Contains(@"C:\one\plan.md", items[0].Label);
        Assert.Contains("missing", items[0].Label, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\two\plan.md", items[1].Label);
        Assert.Contains("one/repo#42", items[2].Label);
        Assert.Contains("two/repo#42", items[3].Label);
    }
}
