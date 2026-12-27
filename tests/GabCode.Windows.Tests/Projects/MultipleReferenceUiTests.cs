using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

public sealed class MultipleReferenceUiTests
{
    [Fact]
    public void Setup_examples_preserve_executable_path_and_forward_only_the_binding_name()
    {
        const string executable = @"C:\Program Files\gabCode 📎\GabCode.Windows.exe";
        var examples = WorktreeMcpSetupDialog.Examples(executable);
        Assert.Contains("pi mcp add gabcode -- 'C:\\Program Files\\gabCode 📎\\GabCode.Windows.exe' --mcp-stdio", examples[0].Configuration);
        Assert.Contains("/mcp → gabcode → Reconnect", examples[0].Configuration);
        Assert.Contains("copilot mcp add gabcode", examples[1].Configuration);
        Assert.Contains("'GABCODE_MCP_BINDING=${GABCODE_MCP_BINDING}'", examples[1].Configuration);
        Assert.DoesNotContain(examples, example => example.Label.Contains("VS Code", StringComparison.Ordinal));
        Assert.Contains("command = \"C:\\\\Program Files\\\\gabCode 📎\\\\GabCode.Windows.exe\"", examples[2].Configuration);
        Assert.Contains("env_vars = [\"GABCODE_MCP_BINDING\"]", examples[2].Configuration);
        using var json = JsonDocument.Parse(examples[3].Configuration);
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

    [Fact]
    public async Task Selecting_a_top_level_reference_opens_that_item_and_detach_is_separate()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var issue = new GitHubIssueReference("one", "repo", 42);
                var rows = ReferenceCollectionPresentation.Create(new([@"C:\one\plan.md", @"C:\two\plan.md"], [issue]), _ => true);
                var menu = new ContextMenu();
                var selections = new List<(string Action, ReferencePresentationItem Item)>();
                Task Select(string action, ReferencePresentationItem item)
                {
                    selections.Add((action, item));
                    return Task.CompletedTask;
                }

                WorktreeReferenceMenu.Populate(menu, true, rows, () => Task.CompletedTask,
                    item => Select("open", item), item => Select("detach", item));
                Assert.Empty(selections);
                var second = Assert.IsType<MenuItem>(menu.Items[1]);
                Assert.False(second.HasItems);
                Assert.Equal(@"Open Markdown: C:\two\plan.md", AutomationProperties.GetName(second));
                second.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                var detach = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, "Detach Markdown"));
                Assert.IsType<MenuItem>(detach.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Equal(new[] { ("open", rows[1]), ("detach", rows[0]) }, selections);

                WorktreeReferenceMenu.Populate(menu, false, rows, () => Task.CompletedTask,
                    item => Select("open", item), item => Select("detach", item));
                Assert.IsType<MenuItem>(menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.Same(issue, selections[^1].Item.Issue);
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Dropdown_labels_show_short_names_by_default_and_paths_for_duplicates()
    {
        var collection = new WorktreeReferenceCollection(
            [@"C:\one\plan.md", @"C:\two\PLAN.md", @"C:\two\notes.md"],
            [new GitHubIssueReference("one", "repo", 42), new GitHubIssueReference("two", "repo", 42)]);
        var rows = ReferenceCollectionPresentation.Create(collection, path => !path.EndsWith("PLAN.md", StringComparison.Ordinal));
        Assert.Equal(@"plan.md — C:\one", rows[0].MenuLabel);
        Assert.Equal(@"PLAN.md — C:\two (missing)", rows[1].MenuLabel);
        Assert.Equal("notes.md", rows[2].MenuLabel);
        Assert.Equal("one/repo#42", rows[3].MenuLabel);
        Assert.Equal("two/repo#42", rows[4].MenuLabel);
    }
}
