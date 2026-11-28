using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using GabCode.Windows.Projects;

namespace GabCode.Windows;

public partial class MainWindow
{
    private readonly GitSidebarStashActions stashActions = new();
    private readonly CancellationTokenSource stashWindowLifetime = new();

    private ContextMenu CreateBranchStashMenu()
    {
        var menu = new ContextMenu();
        AutomationProperties.SetName(menu, "Branch stash actions");
        var stash = new MenuItem { Header = "Stash All Changes…", Tag = "StashAll", IsEnabled = false };
        var latest = new MenuItem { Header = "Pop Latest…", Tag = "PopLatest", IsEnabled = false };
        var selected = new MenuItem { Header = "Pop Stash…", Tag = "PopStash", IsEnabled = false };
        stash.Click += StashAllChanges_Click;
        latest.Click += PopLatestStash_Click;
        selected.Click += PopSelectedStash_Click;
        menu.Items.Add(stash); menu.Items.Add(latest); menu.Items.Add(selected);
        menu.Opened += StashMenu_Opened;
        menu.Closed += StashMenu_Closed;
        return menu;
    }

    private WorktreeNavigationEntry? StashContextEntry(object sender)
    {
        if (sender is not MenuItem { Parent: ContextMenu { Tag: StashMenuCapture capture } } ||
            !ReferenceEquals(project, capture.Project) ||
            reviewSidebar?.IsCurrentBranch(capture.Target, capture.Branch) != true) return null;
        return worktreeState?.Entries.FirstOrDefault(entry => entry.Availability == WorktreeAvailability.Available &&
            WorktreePath.Comparer.Equals(entry.Path, capture.Target) && entry.Branch == capture.Branch);
    }

    private async void StashMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        menu.Tag = null;
        if (menu.PlacementTarget is not Button { Tag: string path } ||
            project is not { } selection || !WorktreePath.Comparer.Equals(selection.ProjectFolder, path) ||
            worktreeState?.Entries.FirstOrDefault(entry => entry.Availability == WorktreeAvailability.Available &&
                WorktreePath.Comparer.Equals(entry.Path, path)) is not { } entry ||
            reviewSidebar?.IsCurrentBranch(path, entry.Branch) != true)
        {
            menu.IsOpen = false;
            return;
        }
        var capture = new StashMenuCapture(entry.Path, entry.Branch, selection);
        menu.Tag = capture;
        SetPopAvailability(menu, capture);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stashWindowLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var identity = await stashActions.CaptureBranchAsync(entry.Path, timeout.Token);
            if (!string.Equals(identity?.Name, entry.Branch, StringComparison.Ordinal))
            {
                if (menu.IsOpen && ReferenceEquals(capture, menu.Tag))
                {
                    capture.Error = "Branch or HEAD changed. Refresh worktrees and reopen the stash menu.";
                    SetPopAvailability(menu, capture);
                }
                return;
            }
            capture.Identity = identity;
            capture.Entries = await stashActions.ListAsync(entry.Path, timeout.Token);
            if (menu.IsOpen && ReferenceEquals(capture, menu.Tag)) SetPopAvailability(menu, capture);
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException)
        {
            if (menu.IsOpen && ReferenceEquals(capture, menu.Tag))
            {
                capture.Identity = null;
                capture.Error = "Branch or stashes could not be verified. Refresh and reopen the menu.";
                SetPopAvailability(menu, capture);
            }
        }
    }

    private static void SetPopAvailability(ContextMenu menu, StashMenuCapture capture)
    {
        var help = capture.Error ?? (capture.Entries is null ? "Verifying branch and reading stashes…" :
            capture.Entries.Count == 0 ? "No stashes in this repository." : string.Empty);
        foreach (var item in menu.Items.OfType<MenuItem>().Where(item => item.Tag is "StashAll" or "PopLatest" or "PopStash"))
        {
            item.IsEnabled = capture.Identity is not null && capture.Entries is not null &&
                (item.Tag is "StashAll" || capture.Entries.Count > 0);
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
        if (StashContextEntry(sender) is { } entry && StashIdentity(sender) is { } identity)
            await RunSidebarStashAsync(entry, null, identity);
    }

    private async void PopLatestStash_Click(object sender, RoutedEventArgs e)
    {
        if (StashContextEntry(sender) is { } entry && StashIdentity(sender) is { } identity && StashEntries(sender, entry) is { Count: > 0 } list)
            await RunSidebarStashAsync(entry, list[0], identity);
    }

    private async void PopSelectedStash_Click(object sender, RoutedEventArgs e)
    {
        if (StashContextEntry(sender) is not { } entry || StashIdentity(sender) is not { } identity || StashEntries(sender, entry) is not { Count: > 0 } list)
            return;
        var workspaceAtPickerOpen = project;
        var selection = PickStash(entry.Path, list);
        if (selection is not null && ReferenceEquals(project, workspaceAtPickerOpen))
            await RunSidebarStashAsync(entry, selection, identity);
    }

    private static SidebarBranch? StashIdentity(object sender) =>
        (sender as MenuItem)?.Parent is ContextMenu { Tag: StashMenuCapture capture } ? capture.Identity : null;

    private static IReadOnlyList<SidebarStash>? StashEntries(object sender, WorktreeNavigationEntry entry) =>
        sender is MenuItem { Parent: ContextMenu { Tag: StashMenuCapture capture } } &&
        WorktreePath.Comparer.Equals(capture.Target, entry.Path) ? capture.Entries : null;

    private async Task RunSidebarStashAsync(WorktreeNavigationEntry entry, SidebarStash? stash, SidebarBranch identity)
    {
        if (!IsLoaded || worktreeActionCancellation is not null || workspaceMutationGate.IsEntered) return;
        var selection = project;
        var token = stashWindowLifetime.Token;
        bool StillCurrent() => !token.IsCancellationRequested && ReferenceEquals(project, selection) &&
            reviewSidebar?.IsCurrentBranch(entry.Path, entry.Branch) == true &&
            worktreeState?.Entries.Any(candidate => candidate.Availability == WorktreeAvailability.Available &&
                WorktreePath.Comparer.Equals(candidate.Path, entry.Path) && candidate.Branch == entry.Branch) == true;
        if (!StillCurrent()) return;
        Task<bool> Confirm() => Task.FromResult(StillCurrent() && MessageBox.Show(this, stash is null
                ? $"Save staged, unstaged, and untracked changes from {entry.Path}? Ignored files will stay in place."
                : $"Pop {stash.Selector}: {stash.Description}\nCommit: {stash.Oid}\nInto worktree: {entry.Path}",
            stash is null ? "Stash All Changes" : "Pop Stash", MessageBoxButton.OKCancel,
            MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK);

        var result = stash is null
            ? await stashActions.StashAllAsync(entry.Path, Confirm, StillCurrent, token, identity)
            : await stashActions.PopAsync(entry.Path, stash, Confirm, StillCurrent, token, identity);
        if (StillCurrent() && reviewSidebar is { } sidebar)
        {
            sidebar.SetActionStatus(result.Message);
            sidebar.RequestRefreshAfterAction();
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

    private sealed class StashMenuCapture(string target, string branch, ProjectContext project)
    {
        internal string Target { get; } = target;
        internal string Branch { get; } = branch;
        internal ProjectContext Project { get; } = project;
        internal SidebarBranch? Identity { get; set; }
        internal IReadOnlyList<SidebarStash>? Entries { get; set; }
        internal string? Error { get; set; }
    }
}
