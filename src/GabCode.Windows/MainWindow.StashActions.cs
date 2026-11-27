using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using GabCode.Windows.Projects;

namespace GabCode.Windows;

public partial class MainWindow
{
    private readonly GitSidebarStashActions stashActions = new();
    private readonly CancellationTokenSource stashWindowLifetime = new();

    private async void StashMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu ||
            menu.PlacementTarget is not ListBoxItem { Tag: WorktreeNavigationEntry entry } ||
            entry.Availability != WorktreeAvailability.Available) return;
        var capture = new StashMenuCapture(entry.Path);
        menu.Tag = capture;
        SetPopAvailability(menu, capture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stashWindowLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            capture.Entries = await stashActions.ListAsync(entry.Path, timeout.Token);
            if (menu.IsOpen && ReferenceEquals(capture, menu.Tag)) SetPopAvailability(menu, capture);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException)
        {
            if (menu.IsOpen && ReferenceEquals(capture, menu.Tag))
            {
                capture.Error = "Stashes could not be read. Reopen the menu to refresh.";
                SetPopAvailability(menu, capture);
            }
        }
    }

    private static void SetPopAvailability(ContextMenu menu, StashMenuCapture capture)
    {
        var help = capture.Error ?? (capture.Entries is null ? "Reading stashes…" :
            capture.Entries.Count == 0 ? "No stashes in this repository." : string.Empty);
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Tag is "PopLatest" or "PopStash"))
        {
            item.IsEnabled = capture.Entries is { Count: > 0 };
            item.ToolTip = help.Length == 0 ? null : help;
            ToolTipService.SetShowOnDisabled(item, true);
            AutomationProperties.SetHelpText(item, help);
        }
    }

    private void StashMenu_Closed(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        // WPF may close the popup before routing MenuItem.Click. Do not clear the
        // captured list until the next open; a command validates it before dispatch.
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Tag is "PopLatest" or "PopStash"))
            item.ToolTip = null;
    }

    private async void StashAllChanges_Click(object sender, RoutedEventArgs e)
    {
        if (ContextEntry(sender) is { } entry) await RunSidebarStashAsync(entry, null);
    }

    private async void PopLatestStash_Click(object sender, RoutedEventArgs e)
    {
        if (ContextEntry(sender) is { } entry && StashEntries(sender, entry) is { Count: > 0 } list)
            await RunSidebarStashAsync(entry, list[0]);
    }

    private async void PopSelectedStash_Click(object sender, RoutedEventArgs e)
    {
        if (ContextEntry(sender) is not { } entry || StashEntries(sender, entry) is not { Count: > 0 } list)
            return;
        var workspaceAtPickerOpen = project;
        var selection = PickStash(entry.Path, list);
        if (selection is not null && ReferenceEquals(project, workspaceAtPickerOpen))
            await RunSidebarStashAsync(entry, selection);
    }

    private static IReadOnlyList<SidebarStash>? StashEntries(object sender, WorktreeNavigationEntry entry) =>
        sender is MenuItem { Parent: ContextMenu { Tag: StashMenuCapture capture } } &&
        WorktreePath.Comparer.Equals(capture.Target, entry.Path) ? capture.Entries : null;

    private async Task RunSidebarStashAsync(WorktreeNavigationEntry entry, SidebarStash? stash)
    {
        if (!IsLoaded || worktreeActionCancellation is not null || workspaceMutationGate.IsEntered) return;
        var selection = project;
        var token = stashWindowLifetime.Token;
        bool StillCurrent() => !token.IsCancellationRequested && ReferenceEquals(project, selection) &&
            worktreeState?.Entries.Any(candidate => candidate.Availability == WorktreeAvailability.Available &&
                WorktreePath.Comparer.Equals(candidate.Path, entry.Path)) == true;
        if (!StillCurrent()) return;
        Task<bool> Confirm() => Task.FromResult(StillCurrent() && MessageBox.Show(this, stash is null
                ? $"Save staged, unstaged, and untracked changes from {entry.Path}? Ignored files will stay in place."
                : $"Pop {stash.Selector}: {stash.Description}\nCommit: {stash.Oid}\nInto worktree: {entry.Path}",
            stash is null ? "Stash All Changes" : "Pop Stash", MessageBoxButton.OKCancel,
            MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK);

        var result = stash is null
            ? await stashActions.StashAllAsync(entry.Path, Confirm, StillCurrent, token)
            : await stashActions.PopAsync(entry.Path, stash, Confirm, StillCurrent, token);
        if (!token.IsCancellationRequested && ReferenceEquals(project, selection))
        {
            RefreshStatusText.Text = result.Message;
            FrameworkElementAutomationPeer.CreatePeerForElement(RefreshStatusText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            if (WorktreePath.Comparer.Equals(project?.ProjectFolder, entry.Path)) reviewSidebar?.RequestRefreshAfterAction();
        }
    }

    private SidebarStash? PickStash(string worktree, IReadOnlyList<SidebarStash> entries)
    {
        var panel = new DockPanel { Margin = new Thickness(14) };
        var caption = new TextBlock { Text = $"Choose a stash to pop into {worktree}", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) };
        DockPanel.SetDock(caption, Dock.Top);
        panel.Children.Add(caption);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        var list = new ListBox();
        AutomationProperties.SetName(list, "Repository stashes, newest first");
        foreach (var entry in entries)
        {
            var text = new TextBlock { Text = $"{entry.Selector}: {entry.Description}", TextWrapping = TextWrapping.Wrap };
            var item = new ListBoxItem { Content = text, Tag = entry, ToolTip = entry.Oid };
            AutomationProperties.SetName(item, $"{text.Text}, commit {entry.Oid}");
            list.Items.Add(item);
        }
        var next = new Button { Content = "Continue…", IsDefault = true, IsEnabled = false, Margin = new Thickness(0, 10, 8, 0), Padding = new Thickness(10, 4, 10, 4) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(0, 10, 0, 0), Padding = new Thickness(10, 4, 10, 4) };
        buttons.Children.Add(next); buttons.Children.Add(cancel);
        panel.Children.Add(list);
        var dialog = new Window { Title = "Pop Stash", Owner = this, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 590, Height = 370, MinWidth = 390, MinHeight = 220, Content = panel };
        list.SelectionChanged += (_, _) => next.IsEnabled = list.SelectedItem is not null;
        next.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => { list.SelectedIndex = 0; ((ListBoxItem)list.Items[0]).Focus(); };
        return dialog.ShowDialog() == true && list.SelectedItem is ListBoxItem { Tag: SidebarStash selected } ? selected : null;
    }

    private sealed class StashMenuCapture(string target)
    {
        internal string Target { get; } = target;
        internal IReadOnlyList<SidebarStash>? Entries { get; set; }
        internal string? Error { get; set; }
    }
}
