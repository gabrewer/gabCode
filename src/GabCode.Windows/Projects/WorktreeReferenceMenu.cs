using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace GabCode.Windows.Projects;

internal static class WorktreeReferenceMenu
{
    internal static void Populate(ItemsControl menu, bool markdown, IReadOnlyList<ReferencePresentationItem> references,
        Func<Task> add, Func<ReferencePresentationItem, Task> open, Func<ReferencePresentationItem, Task> detach,
        Action? setup = null)
    {
        menu.Items.Clear();
        var detachMenu = new MenuItem { Header = markdown ? "Detach Markdown" : "Detach issue" };
        foreach (var reference in references.Where(item => (item.MarkdownPath is not null) == markdown))
        {
            menu.Items.Add(ReferenceItem(reference, "Open", open));
            detachMenu.Items.Add(ReferenceItem(reference, "Detach", detach));
        }
        if (detachMenu.HasItems) menu.Items.Add(new Separator());
        else menu.Items.Add(new MenuItem { Header = markdown ? "No Markdown attached" : "No GitHub issues attached", IsEnabled = false });

        var addItem = new MenuItem { Header = markdown ? "Add Markdown…" : "Add GitHub issue…" };
        addItem.Click += async (_, _) => await add();
        menu.Items.Add(addItem);
        if (detachMenu.HasItems) menu.Items.Add(detachMenu);
        if (setup is not null)
        {
            menu.Items.Add(new Separator());
            var setupItem = new MenuItem { Header = "MCP setup…" };
            setupItem.Click += (_, _) => setup();
            menu.Items.Add(setupItem);
        }
    }

    private static MenuItem ReferenceItem(ReferencePresentationItem reference, string action, Func<ReferencePresentationItem, Task> execute)
    {
        var item = new MenuItem
        {
            // Filenames containing underscores are not menu access keys.
            Header = new TextBlock { Text = reference.MenuLabel, TextWrapping = System.Windows.TextWrapping.Wrap, MaxWidth = 480 },
            ToolTip = reference.MarkdownPath ?? reference.Issue!.Url,
        };
        AutomationProperties.SetName(item, $"{action} {reference.Label}");
        item.Click += async (_, _) => await execute(reference);
        return item;
    }

    internal static void Report(TextBlock status, string text)
    {
        if (status.Text == text) return;
        status.Text = text;
        FrameworkElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
