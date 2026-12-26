using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;

namespace GabCode.Windows.Projects;

internal sealed class WorktreeReferencesDialog : Window
{
    private readonly ListBox references = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBlock loadStatus = new() { TextWrapping = TextWrapping.Wrap, Text = "Loading references…", Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock actionStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer refresh = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource lifetime = new();
    private readonly Dictionary<string, ListBoxItem> rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly WorktreeReferenceStore store;
    private readonly string workspace;
    private readonly string worktree;
    private readonly Func<bool> targetAvailable;
    private readonly Action<string> openMarkdown;
    private bool refreshing;
    private bool busy;
    private bool closed;
    private bool loadedReferences;

    internal WorktreeReferencesDialog(WorktreeReferenceStore store, string workspace, string worktree, Func<bool> targetAvailable, Action<string> openMarkdown)
    {
        this.store = store;
        this.workspace = workspace;
        this.worktree = worktree;
        this.targetAvailable = targetAvailable;
        this.openMarkdown = openMarkdown;
        Title = "Worktree references";
        Width = 620;
        Height = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ScrollViewer.SetHorizontalScrollBarVisibility(references, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(references, "Attached references");
        AutomationProperties.SetLiveSetting(loadStatus, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(actionStatus, AutomationLiveSetting.Polite);

        var panel = new DockPanel { Margin = new Thickness(16) };
        var target = new TextBlock { Text = worktree, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(target, Dock.Top);
        panel.Children.Add(target);
        var footer = new StackPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        footer.Children.Add(loadStatus);
        footer.Children.Add(actionStatus);
        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        footer.Children.Add(buttons);
        var addMarkdown = Button("Add _Markdown…", async () => await RunActionAsync(AddMarkdownAsync));
        buttons.Children.Add(addMarkdown);
        buttons.Children.Add(Button("Add GitHub _issue…", async () => await RunActionAsync(AddIssueAsync)));
        buttons.Children.Add(Button("_Open selected", async () => await RunActionAsync(OpenAsync)));
        buttons.Children.Add(Button("_Detach selected", async () => await RunActionAsync(RemoveAsync)));
        buttons.Children.Add(new Button { Content = "Close", IsCancel = true, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 8, 4) });
        panel.Children.Add(references);
        Content = panel;

        Loaded += (_, _) =>
        {
            addMarkdown.Focus();
            refresh.Start();
            _ = RefreshAsync();
        };
        refresh.Tick += (_, _) => _ = RefreshAsync();
        Closed += (_, _) =>
        {
            closed = true;
            refresh.Stop();
            lifetime.Cancel();
            lifetime.Dispose();
        };
    }

    private static Button Button(string label, Func<Task> action)
    {
        var button = new Button { Content = label, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 0, 8, 4) };
        button.Click += async (_, _) => await action();
        return button;
    }

    private async Task RefreshAsync()
    {
        if (closed || refreshing || busy) return;
        if (!targetAvailable())
        {
            loadedReferences = false;
            Report(loadStatus, "This worktree is no longer available. Close this window and refresh worktrees.");
            return;
        }

        var token = lifetime.Token;
        refreshing = true;
        try
        {
            var snapshot = await store.ReadCollectionAsync(workspace, worktree, token);
            var items = await Task.Run(() => ReferenceCollectionPresentation.Create(snapshot, File.Exists), token);
            if (closed || !targetAvailable()) return;
            // Keep unchanged item containers, focus, and selection across external writes.
            var current = items.ToDictionary(Identity, StringComparer.OrdinalIgnoreCase);
            foreach (var key in rows.Keys.Where(key => !current.ContainsKey(key)).ToArray())
            {
                references.Items.Remove(rows[key]);
                rows.Remove(key);
            }
            foreach (var item in items)
            {
                var key = Identity(item);
                if (!rows.TryGetValue(key, out var row))
                {
                    row = new ListBoxItem { Content = new TextBlock { TextWrapping = TextWrapping.Wrap } };
                    rows.Add(key, row);
                    references.Items.Add(row);
                }
                if (!Equals(row.Tag, item))
                {
                    row.Tag = item;
                    ((TextBlock)row.Content).Text = item.Label;
                    AutomationProperties.SetName(row, item.Label);
                }
            }
            loadedReferences = true;
            Report(loadStatus, items.Count == 0 ? "No references attached." : $"Attached references: {items.Count}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsReferenceError(error))
        {
            loadedReferences = false;
            if (!closed) Report(loadStatus, $"Could not load references: {error.Message}");
        }
        finally { refreshing = false; }
    }

    private static string Identity(ReferencePresentationItem item) => item.MarkdownPath ?? item.Issue!.Url;

    private async Task RunActionAsync(Func<CancellationToken, Task<string?>> action)
    {
        if (closed || busy) return;
        if (!targetAvailable() || !loadedReferences)
        {
            Report(actionStatus, "References are unavailable. Wait for refresh or reopen this window.");
            return;
        }
        var token = lifetime.Token;
        busy = true;
        try
        {
            var message = await action(token);
            if (!closed && message is not null) Report(actionStatus, message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsReferenceError(error))
        {
            if (!closed) Report(actionStatus, $"Reference action failed: {error.Message}");
        }
        finally { busy = false; }
        await RefreshAsync();
    }

    private async Task<string?> AddMarkdownAsync(CancellationToken token)
    {
        var picker = new OpenFileDialog { Filter = "Markdown files|*.md;*.markdown", CheckFileExists = true, InitialDirectory = worktree };
        if (picker.ShowDialog(this) != true) return null;
        RequireTarget();
        var result = await store.AddMarkdownAsync(workspace, worktree, picker.FileName, token);
        return result.Changed ? "Markdown reference added." : "Markdown reference already attached.";
    }

    private async Task<string?> AddIssueAsync(CancellationToken token)
    {
        var dialog = new GitHubIssueDialog { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Issue is not { } issue) return null;
        RequireTarget();
        var result = await store.AddIssueAsync(workspace, worktree, issue, token);
        return result.Changed ? "GitHub issue reference added." : "GitHub issue reference already attached.";
    }

    private async Task<string?> OpenAsync(CancellationToken token)
    {
        if (references.SelectedItem is not ListBoxItem { Tag: ReferencePresentationItem item }) return "Select a reference to open.";
        if (item.MarkdownPath is { } markdown)
        {
            if (!await Task.Run(() => File.Exists(markdown), token)) return "That Markdown file is missing or unavailable. You can still detach its reference.";
            token.ThrowIfCancellationRequested();
            RequireTarget();
            openMarkdown(markdown);
        }
        else if (item.Issue is { } issue)
        {
            using var browser = Process.Start(new ProcessStartInfo(issue.Url) { UseShellExecute = true })
                ?? throw new InvalidOperationException("The default browser could not be started.");
        }
        return "Opened reference.";
    }

    private async Task<string?> RemoveAsync(CancellationToken token)
    {
        if (references.SelectedItem is not ListBoxItem { Tag: ReferencePresentationItem item }) return "Select a reference to detach.";
        RequireTarget();
        var changed = item.MarkdownPath is { } markdown
            ? (await store.RemoveMarkdownAsync(workspace, worktree, markdown, token)).Changed
            : (await store.RemoveIssueAsync(workspace, worktree, item.Issue!, token)).Changed;
        return changed ? "Reference detached. The file or GitHub issue was not changed." : "Reference is no longer attached.";
    }

    private void RequireTarget()
    {
        if (closed || !targetAvailable()) throw new InvalidOperationException("This worktree is no longer available.");
    }

    private static bool IsReferenceError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception;

    internal static void Report(TextBlock status, string text)
    {
        if (status.Text == text) return;
        status.Text = text;
        FrameworkElementAutomationPeer.CreatePeerForElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
