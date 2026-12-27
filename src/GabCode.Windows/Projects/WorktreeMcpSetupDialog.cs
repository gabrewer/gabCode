using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace GabCode.Windows.Projects;

internal sealed class WorktreeMcpSetupDialog : Window
{
    internal WorktreeMcpSetupDialog(string executable)
    {
        Title = "Worktree references MCP setup";
        Width = 620;
        Height = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "Configure your MCP client once, using the examples below. Launch the client inside a gabCode worktree terminal, then call list_references to verify setup. If your client filters environment variables, forward GABCODE_MCP_BINDING by name. Do not save its value. gabCode will not change client settings.",
            TextWrapping = TextWrapping.Wrap,
        });
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        foreach (var (label, configuration) in Examples(executable))
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 2) });
            var snippet = new TextBox
            {
                Text = configuration,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
            };
            AutomationProperties.SetName(snippet, label);
            panel.Children.Add(snippet);
            var copy = new Button { Content = $"Copy {label}", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0) };
            copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(configuration); WorktreeReferenceMenu.Report(status, $"Copied {label}."); }
                catch (ExternalException) { WorktreeReferenceMenu.Report(status, "Could not copy. Select the example and press Ctrl+C to retry."); }
            };
            panel.Children.Add(copy);
        }
        panel.Children.Add(status);
        panel.Children.Add(new Button { Content = "Close", IsCancel = true, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) });
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    internal static (string Label, string Configuration)[] Examples(string executable) =>
    [
        ("Pi — run in a gabCode worktree terminal (PowerShell)", $"pi mcp add gabcode -- {QuotePowerShellPath(executable)} --mcp-stdio\n# In an existing Pi session, run /reload, then /mcp → gabcode → Reconnect."),
        ("GitHub Copilot CLI — run in a gabCode worktree terminal (PowerShell)", $"copilot mcp add gabcode --env 'GABCODE_MCP_BINDING=${{GABCODE_MCP_BINDING}}' -- {QuotePowerShellPath(executable)} --mcp-stdio\n# Start or restart Copilot CLI in the same gabCode worktree terminal; use /mcp to inspect."),
        ("Codex TOML", $"[mcp_servers.gabcode]\ncommand = {QuoteTomlPath(executable)}\nargs = [\"--mcp-stdio\"]\nenv_vars = [\"GABCODE_MCP_BINDING\"]"),
        ("Claude Code JSON", JsonSerializer.Serialize(new
        {
            mcpServers = new { gabcode = new { type = "stdio", command = executable, args = new[] { "--mcp-stdio" } } },
        }, new JsonSerializerOptions { WriteIndented = true })),
    ];

    private static string QuotePowerShellPath(string executable) => "'" + executable.Replace("'", "''") + "'";

    // Native Windows executable paths cannot contain control characters. Preserve Unicode scalars as-is.
    private static string QuoteTomlPath(string executable) => $"\"{executable.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";
}
