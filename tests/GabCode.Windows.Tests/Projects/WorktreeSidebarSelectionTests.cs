using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GabCode.Windows;
using GabCode.Windows.Projects;
using GabCode.Windows.Terminal.Hosting;
using GabCode.Windows.Terminal.Profiles;

namespace GabCode.Windows.Tests.Projects;

[Collection(GabCode.Windows.Tests.Terminal.WpfTestCollection.Name)]
public sealed class WorktreeSidebarSelectionTests
{
    [Fact]
    public async Task Selecting_another_worktree_moves_the_checkmark_and_project_context()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode sidebar selection Ω", Guid.NewGuid().ToString("N"));
        var repository = Path.Combine(root, "primary");
        var feature = Path.Combine(root, "feature worktree");
        Directory.CreateDirectory(repository);

        try
        {
            RunGit(repository, "init", "-b", "trunk");
            RunGit(repository, "config", "user.email", "tests@gabcode.local");
            RunGit(repository, "config", "user.name", "gabCode Tests");
            File.WriteAllText(Path.Combine(repository, "README.md"), "fixture");
            RunGit(repository, "add", "README.md");
            RunGit(repository, "commit", "-m", "fixture");
            RunGit(repository, "worktree", "add", "-b", "feature/sidebar", feature);

            await RunOnStaAsync(async () =>
            {
                var window = new MainWindow(
                    new ProjectContext("Demo", repository),
                    CreateCmdResolver(),
                    new CloseTerminalsConfirmation());
                try
                {
                    var list = Assert.IsType<ListBox>(window.FindName("WorktreeList"));
                    await WaitUntilAsync(() => WorktreeItems(list).Count == 2);

                    var initialPrimary = FindItem(list, repository);
                    Assert.Contains("selected", AutomationProperties.GetName(SidebarContent(initialPrimary)), StringComparison.Ordinal);

                    list.SelectedItem = FindItem(list, feature);

                    Assert.Equal(WorktreePath.Normalize(feature), window.ProjectFolder);
                    var selectedFeature = FindItem(list, feature);
                    var deselectedPrimary = FindItem(list, repository);
                    Assert.Same(selectedFeature, list.SelectedItem);
                    Assert.Contains("selected", AutomationProperties.GetName(SidebarContent(selectedFeature)), StringComparison.Ordinal);
                    Assert.DoesNotContain("selected", AutomationProperties.GetName(SidebarContent(deselectedPrimary)), StringComparison.Ordinal);
                    Assert.Contains(Path.GetFileName(feature), window.Title, StringComparison.Ordinal);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            try { if (Directory.Exists(feature)) RunGit(repository, "worktree", "remove", "--force", feature); }
            catch { }
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Stash_menu_belongs_to_selected_branch_header_not_worktree_navigation()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode branch menu", Guid.NewGuid().ToString("N"));
        var repository = Path.Combine(root, "folder-different-from-branch");
        var feature = Path.Combine(root, "another-folder");
        Directory.CreateDirectory(repository);
        try
        {
            RunGit(repository, "init", "-b", "trunk");
            RunGit(repository, "config", "user.email", "tests@gabcode.local");
            RunGit(repository, "config", "user.name", "gabCode Tests");
            File.WriteAllText(Path.Combine(repository, "README.md"), "fixture");
            RunGit(repository, "add", "README.md"); RunGit(repository, "commit", "-m", "fixture");
            RunGit(repository, "worktree", "add", "-b", "feature/menu", feature);
            await RunOnStaAsync(async () =>
            {
                var window = new MainWindow(new ProjectContext("Demo", repository), CreateCmdResolver(), new CloseTerminalsConfirmation());
                window.Show();
                try
                {
                    var list = Assert.IsType<ListBox>(window.FindName("WorktreeList"));
                    await WaitUntilAsync(() => WorktreeItems(list).Count == 2);
                    var sidebar = Assert.IsType<WorktreeReviewSidebar>(((ContentControl)window.FindName("ReviewSidebarRegion")).Content);
                    var field = typeof(WorktreeReviewSidebar).GetField("branchButton", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(field);
                    var branch = Assert.IsType<Button>(field.GetValue(sidebar));
                    await WaitUntilAsync(() => (branch.Content as TextBlock)?.Text == "trunk");
                    var menu = Assert.IsType<ContextMenu>(branch.ContextMenu);
                    var items = menu.Items.OfType<MenuItem>().ToArray();
                    Assert.Equal(new[] { "Stash All Changes…", "Pop Latest…", "Pop Stash…" }, items.Select(item => item.Header.ToString()));
                    Assert.DoesNotContain(WorktreeItems(list).SelectMany(item => item.ContextMenu!.Items.OfType<MenuItem>()), item => item.Header.ToString()!.Contains("Stash"));
                    Assert.Equal("Branch trunk", AutomationProperties.GetName(branch));
                    Assert.False(items[0].IsEnabled); // Branch identity is loaded only when the menu opens.
                    Assert.False(items[1].IsEnabled);
                    Assert.False(items[2].IsEnabled);
                    list.SelectedItem = FindItem(list, feature);
                    await WaitUntilAsync(() => (branch.Content as TextBlock)?.Text == "feature/menu");
                    Assert.Equal(feature, branch.Tag);
                }
                finally { window.Close(); }
            });
        }
        finally
        {
            try { if (Directory.Exists(feature)) RunGit(repository, "worktree", "remove", "--force", feature); } catch { }
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Selected_worktree_pair_becomes_orphaned_after_two_missing_reconciliations()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode orphan ownership Ω", Guid.NewGuid().ToString("N"));
        var repository = Path.Combine(root, "primary");
        var feature = Path.Combine(root, "feature worktree");
        Directory.CreateDirectory(repository);

        try
        {
            RunGit(repository, "init", "-b", "trunk");
            RunGit(repository, "config", "user.email", "tests@gabcode.local");
            RunGit(repository, "config", "user.name", "gabCode Tests");
            File.WriteAllText(Path.Combine(repository, "README.md"), "fixture");
            RunGit(repository, "add", "README.md");
            RunGit(repository, "commit", "-m", "fixture");
            RunGit(repository, "worktree", "add", "-b", "feature/orphan", feature);

            await RunOnStaAsync(async () =>
            {
                var window = new MainWindow(
                    new ProjectContext("Demo", repository),
                    CreateCmdResolver(),
                    new CloseTerminalsConfirmation());
                try
                {
                    var list = Assert.IsType<ListBox>(window.FindName("WorktreeList"));
                    await WaitUntilAsync(() => WorktreeItems(list).Count == 2);
                    list.SelectedItem = FindItem(list, feature);
                    await WaitUntilAsync(() => WorktreePath.Comparer.Equals(window.ProjectFolder, feature));

                    var stateField = typeof(MainWindow).GetField("worktreeState", BindingFlags.Instance | BindingFlags.NonPublic);
                    var state = Assert.IsType<WorktreeNavigationState>(stateField?.GetValue(window));
                    var primary = new RegisteredWorktree(repository, "trunk", IsPrimary: true);

                    state.Reconcile([primary]);
                    state.Reconcile([primary]);

                    var orphan = Assert.Single(state.Orphaned, entry => WorktreePath.Comparer.Equals(entry.Path, feature));
                    Assert.True(orphan.HasTerminalPair);
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            try { if (Directory.Exists(feature)) RunGit(repository, "worktree", "remove", "--force", feature); }
            catch { }
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Docking_both_panels_retains_live_terminals_and_review_instance()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode docking Ω", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            RunGit(root, "init", "-b", "main");
            RunGit(root, "config", "user.email", "tests@gabcode.local");
            RunGit(root, "config", "user.name", "gabCode Tests");
            File.WriteAllText(Path.Combine(root, "review.txt"), "before");
            RunGit(root, "add", "review.txt");
            RunGit(root, "commit", "-m", "fixture");
            File.WriteAllText(Path.Combine(root, "review.txt"), "after");
            await RunOnStaAsync(async () =>
            {
                var window = new MainWindow(new ProjectContext("Dock", root, "main"), CreateCmdResolver(), new CloseTerminalsConfirmation());
                try
                {
                    window.Show();
                    await WaitUntilAsync(() => window.PiTerminal?.ProcessId is not null && window.CommandsTerminal?.ProcessId is not null);
                    var first = window.PiTerminal;
                    var second = window.CommandsTerminal;
                    var firstPid = first!.ProcessId;
                    var secondPid = second!.ProcessId;
                    var observedOutput = new System.Text.StringBuilder();
                    first.Session!.Connection.TerminalOutput += (_, e) => observedOutput.Append(e.Data);
                    await first.Session.WriteInputAsync("echo BEFORE_DOCK\r");
                    await WaitUntilAsync(() => observedOutput.ToString().Contains("BEFORE_DOCK", StringComparison.Ordinal));
                    var review = Assert.IsType<WorktreeReviewSidebar>(((ContentControl)window.FindName("ReviewSidebarRegion")).Content);
                    await window.OpenReviewDiffAsync(new ReviewFile("review.txt", null, ReviewGroup.Unstaged, ReviewStatus.Modified));
                    var diffRegion = Assert.IsType<ContentControl>(window.FindName("MainTerminalRegion"));
                    var diff = Assert.IsAssignableFrom<FrameworkElement>(diffRegion.Content);
                    window.Width = window.MinWidth;
                    window.Height = window.MinHeight;
                    window.MoveDockPanel("navigation", PanelEdge.Bottom);
                    window.UpdateLayout();
                    Assert.Equal(Visibility.Visible, ((FrameworkElement)window.FindName("DockBottom")).Visibility);
                    window.MoveDockPanel("review", PanelEdge.Bottom);
                    window.UpdateLayout();
                    var bottomHost = Assert.IsType<System.Windows.Controls.Primitives.UniformGrid>(window.FindName("DockBottom"));
                    Assert.Equal(2, bottomHost.Children.Count);
                    Assert.Equal(1, bottomHost.Rows);
                    Assert.InRange(bottomHost.ActualHeight, 130, 230);
                    var terminalArea = Assert.IsType<Grid>(window.FindName("TerminalGrid"));
                    Assert.True(terminalArea.ActualHeight >= 320);
                    Assert.Same(diff, diffRegion.Content);
                    window.MoveDockPanel("review", PanelEdge.Right);
                    window.MoveDockPanel("navigation", PanelEdge.Right);
                    window.UpdateLayout();
                    Assert.Equal(Visibility.Collapsed, ((FrameworkElement)window.FindName("DockBottom")).Visibility);
                    var navigation = (FrameworkElement)window.FindName("WorktreeSidebar");
                    var reviewBorder = (FrameworkElement)window.FindName("ReviewPanelBorder");
                    Assert.True(navigation.ActualHeight <= window.ActualHeight);
                    Assert.Same(navigation.Parent, reviewBorder.Parent);
                    Assert.True(navigation.ActualHeight > 100);
                    Assert.True(reviewBorder.ActualHeight > 100);
                    review.RequestRefresh();
                    Assert.True(review.IsRefreshing);
                    window.FloatDockPanel("review");
                    await WaitUntilAsync(() => !review.IsRefreshing && review.HasFreshSnapshot);
                    Assert.Equal(WorktreePath.Normalize(root), window.ProjectFolder);
                    Assert.Same(first, window.PiTerminal);
                    Assert.Same(second, window.CommandsTerminal);
                    Assert.Equal(firstPid, first.ProcessId);
                    Assert.Equal(secondPid, second.ProcessId);
                    Assert.Same(review, ((ContentControl)window.FindName("ReviewSidebarRegion")).Content);
                    var floatWindow = Assert.Single(window.OwnedWindows.OfType<Window>(), w => w.IsVisible);
                    floatWindow.Close();
                    await WaitUntilAsync(() => !floatWindow.IsVisible);
                    Assert.Same(review, ((ContentControl)window.FindName("ReviewSidebarRegion")).Content);
                    Assert.Equal(firstPid, first.ProcessId);
                    Assert.Equal(secondPid, second.ProcessId);
                    Assert.Same(diff, diffRegion.Content);
                    Assert.False(review.IsDisposed);
                    await first.Session.WriteInputAsync("echo AFTER_DOCK\r");
                    await WaitUntilAsync(() => observedOutput.ToString().Contains("AFTER_DOCK", StringComparison.Ordinal));
                }
                finally
                {
                    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    window.Closed += (_, _) => closed.TrySetResult();
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(7));
                }
            });
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Workspace_close_preserves_floats_and_last_closing_window_wins()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabCode layout ownership Ω", Guid.NewGuid().ToString("N"));
        var repository = Path.Combine(root, "repo");
        Directory.CreateDirectory(repository);
        var descriptor = Path.Combine(root, "Dock.gabcode-workspace");
        try
        {
            RunGit(repository, "init", "-b", "main");
            RunGit(repository, "config", "user.email", "tests@gabcode.local");
            RunGit(repository, "config", "user.name", "gabCode Tests");
            RunGit(repository, "commit", "--allow-empty", "-m", "fixture");
            await new WorkspaceFileStore().SaveNewAsync(descriptor,
                new WorkspaceDocument(1, "Dock", new WorkspaceProject(repository, "main")), repository);
            var descriptorBefore = File.ReadAllText(descriptor);

            await RunOnStaAsync(async () =>
            {
                var store = new WorkspacePanelLayoutStore(Path.Combine(root, "panel-preferences"));
                var confirmation = new TestDockCloseConfirmation();
                MainWindow CreateWindow() => new(CreateCmdResolver(), confirmation,
                    new LastWorkspacePreference(Path.Combine(root, "last-workspace.txt")),
                    new WorkspaceSelectionPreference(Path.Combine(root, "selection.json")), store);
                var first = CreateWindow();
                var second = CreateWindow();
                var firstClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var secondClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                first.Closed += (_, _) => firstClosed.TrySetResult();
                second.Closed += (_, _) => secondClosed.TrySetResult();
                try
                {
                    first.Show();
                    Assert.True(await first.OpenWorkspaceAsync(descriptor));
                    second.Show();
                    Assert.True(await second.OpenWorkspaceAsync(descriptor));
                    await WaitUntilAsync(() => first.ActiveTerminalCount == 2 && second.ActiveTerminalCount == 2);
                    first.FloatDockPanel("navigation");
                    second.MoveDockPanel("review", PanelEdge.Left);
                    second.UpdateLayout();
                    var splitter = Assert.IsType<GridSplitter>(second.FindName("LeftStackSplitter"));
                    splitter.KeyboardIncrement = 70;
                    splitter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(splitter)!, 0, Key.Down)
                        { RoutedEvent = Keyboard.KeyDownEvent });
                    second.UpdateLayout();
                    var worktrees = Assert.IsAssignableFrom<FrameworkElement>(second.FindName("WorktreeSidebar"));
                    var reviewPanel = Assert.IsAssignableFrom<FrameworkElement>(second.FindName("ReviewPanelBorder"));
                    var proportion = worktrees.ActualHeight / (worktrees.ActualHeight + reviewPanel.ActualHeight);
                    Assert.InRange(proportion, 0.55, 0.8);
                    second.MoveDockPanel("review", PanelEdge.Bottom);
                    second.FloatDockPanel("review");
                    second.SetDockPinned("navigation", false);
                    Assert.Single(first.OwnedWindows.OfType<Window>(), w => w.IsVisible);
                    var floating = Assert.Single(second.OwnedWindows.OfType<Window>(), w => w.IsVisible);

                    // Test actual second-display HWND placement if this target exposes one.
                    var displays = PanelWindowGeometry.WorkAreas();
                    if (displays.Count > 1)
                    {
                        var extra = displays[1];
                        var requested = new PanelLayout { Left = extra.Left + 30, Top = extra.Top + 30, Width = 300, Height = 320 };
                        PanelWindowGeometry.Set(floating, requested);
                        var observed = new PanelLayout();
                        PanelWindowGeometry.Capture(floating, observed);
                        Assert.InRange(observed.Left, extra.Left, extra.Left + extra.Width - 150);
                        Assert.InRange(observed.Top, extra.Top, extra.Top + extra.Height - 150);
                    }

                    confirmation.Cancel = true;
                    first.Close();
                    Assert.True(first.IsVisible);
                    Assert.Equal(2, first.ActiveTerminalCount);
                    Assert.Single(first.OwnedWindows.OfType<Window>(), w => w.IsVisible);
                    Assert.False(store.Read(descriptor).Navigation.IsFloating);

                    confirmation.Cancel = false;
                    first.Close();
                    await firstClosed.Task.WaitAsync(TimeSpan.FromSeconds(6));
                    Assert.True(store.Read(descriptor).Navigation.IsFloating);
                    Assert.True(floating.IsVisible);
                    second.Close();
                    await secondClosed.Task.WaitAsync(TimeSpan.FromSeconds(6));
                    var restored = store.Read(descriptor);
                    Assert.False(restored.Navigation.IsFloating);
                    Assert.True(restored.Review.IsFloating);
                    Assert.Equal(PanelEdge.Bottom, restored.Review.LastDock);
                    Assert.False(floating.IsVisible);
                    Assert.False(restored.Navigation.IsPinned);
                    Assert.Equal(proportion, restored.LeftStackRatio, 3);
                    Assert.Equal(descriptorBefore, File.ReadAllText(descriptor));

                    var reopened = CreateWindow();
                    var reopenedClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    reopened.Closed += (_, _) => reopenedClosed.TrySetResult();
                    try
                    {
                        reopened.Show();
                        Assert.True(await reopened.OpenWorkspaceAsync(descriptor));
                        var restoredFloat = Assert.Single(reopened.OwnedWindows.OfType<Window>(), w => w.IsVisible);
                        Assert.Equal("Review", restoredFloat.Title);
                        Assert.Equal(Visibility.Collapsed, ((FrameworkElement)reopened.FindName("WorktreeSidebar")).Visibility);
                        Assert.Equal(Visibility.Visible, ((FrameworkElement)reopened.FindName("NavigationDockTab")).Visibility);
                        reopened.SetDockPinned("navigation", true);
                        reopened.MoveDockPanel("review", PanelEdge.Left);
                        reopened.UpdateLayout();
                        var restoredWorktrees = Assert.IsAssignableFrom<FrameworkElement>(reopened.FindName("WorktreeSidebar"));
                        var restoredReview = Assert.IsAssignableFrom<FrameworkElement>(reopened.FindName("ReviewPanelBorder"));
                        Assert.Equal(proportion, restoredWorktrees.ActualHeight / (restoredWorktrees.ActualHeight + restoredReview.ActualHeight), 3);
                    }
                    finally
                    {
                        reopened.Close();
                        await reopenedClosed.Task.WaitAsync(TimeSpan.FromSeconds(6));
                    }
                }
                finally
                {
                    confirmation.Cancel = false;
                    if (first.IsVisible) { first.Close(); await firstClosed.Task.WaitAsync(TimeSpan.FromSeconds(6)); }
                    if (second.IsVisible) { second.Close(); await secondClosed.Task.WaitAsync(TimeSpan.FromSeconds(6)); }
                }
            });
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            Directory.Delete(root, true);
        }
    }

    private sealed class TestDockCloseConfirmation : ITerminalExitConfirmationService
    {
        internal bool Cancel { get; set; }
        public TerminalExitDecision Confirm(Window owner, int activeTerminalCount) =>
            Cancel ? TerminalExitDecision.Cancel : TerminalExitDecision.CloseAndStopTerminals;
    }

    private static IReadOnlyList<ListBoxItem> WorktreeItems(ListBox list) =>
        list.Items.OfType<ListBoxItem>().Where(item => item.Tag is WorktreeNavigationEntry).ToArray();

    private static ListBoxItem FindItem(ListBox list, string path) =>
        Assert.Single(WorktreeItems(list), item => item.Tag is WorktreeNavigationEntry entry && WorktreePath.Comparer.Equals(entry.Path, path));

    private static WorktreeSidebarItem SidebarContent(ListBoxItem item) =>
        Assert.IsType<WorktreeSidebarItem>(item.Content);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline) throw new TimeoutException("The worktree sidebar did not populate within ten seconds.");
            await Task.Delay(25);
        }
    }

    private static void RunGit(string workingDirectory, params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("git")
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start();
        var standardOutput = process.StandardOutput.ReadToEnd();
        var standardError = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(10_000), $"git {string.Join(' ', arguments)} timed out.");
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {standardError}{standardOutput}");
    }

    private static TerminalProfileResolver CreateCmdResolver() => new(
        [],
        [new TerminalShellCandidate(Environment.GetEnvironmentVariable("ComSpec")!, "cmd", "/d /q")]);

    private static async Task RunOnStaAsync(Func<Task> action)
    {
        Exception? failure = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); }
                catch (Exception exception) { failure = exception; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); done.TrySetResult(); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(thread.Join(TimeSpan.FromSeconds(2)));
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class CloseTerminalsConfirmation : ITerminalExitConfirmationService
    {
        public TerminalExitDecision Confirm(Window owner, int activeTerminalCount) => TerminalExitDecision.CloseAndStopTerminals;
    }
}
