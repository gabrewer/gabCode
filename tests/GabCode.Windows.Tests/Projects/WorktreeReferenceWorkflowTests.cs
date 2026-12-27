using System.IO;

namespace GabCode.Windows.Tests.Projects;

public sealed class WorktreeReferenceWorkflowTests
{
    [Fact]
    public void Main_window_declares_a_keyboard_accessible_references_bar_and_context_actions()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "GabCode.Windows");
        var xaml = File.ReadAllText(Path.Combine(root, "MainWindow.xaml"));
        var code = File.ReadAllText(Path.Combine(root, "MainWindow.xaml.cs"));

        Assert.Contains("x:Name=\"WorktreeReferencesBar\"", xaml);
        Assert.Contains("x:Name=\"MarkdownReferenceButton\"", xaml);
        Assert.Contains("x:Name=\"IssueReferenceButton\"", xaml);
        Assert.Contains("Header=\"_MCP setup…\" Click=\"McpSetup_Click\"", xaml);
        Assert.Contains("Header=\"E_xit\" Click=\"ExitMenu_Click\"", xaml);
        Assert.DoesNotContain("MCP setup…", File.ReadAllText(Path.Combine(root, "Projects", "WorktreeReferenceMenu.cs")));
        Assert.Contains("Opened=\"ReferenceMenu_Opened\"", xaml);
        Assert.Contains("SubmenuOpened=\"WorktreeReferenceSubmenu_Opened\"", xaml);
        Assert.DoesNotContain("new WorktreeReferencesDialog", code);
        Assert.Contains("RemoveWorktreeAsync", code);
    }
}
