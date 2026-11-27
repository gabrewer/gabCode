using System.IO;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GabCode.Windows.Projects;

namespace GabCode.Windows.Tests.Projects;

[Collection(GabCode.Windows.Tests.Terminal.WpfTestCollection.Name)]
public sealed class ReviewFocusPreservationTests
{
    [Theory]
    [InlineData(Key.Apps, ModifierKeys.None, true)]
    [InlineData(Key.F10, ModifierKeys.Shift, true)]
    [InlineData(Key.F10, ModifierKeys.None, false)]
    [InlineData(Key.F10, ModifierKeys.Control | ModifierKeys.Shift, false)]
    public void Sidebar_menu_key_routing_does_not_capture_other_gestures(Key key, ModifierKeys modifiers, bool opens) =>
        Assert.Equal(opens, SidebarContextMenuKeys.IsGesture(key, modifiers));

    [Fact]
    public async Task An_explicit_file_action_updates_real_status_without_stealing_focus()
    {
        using var repo = new ActionRepository();
        await repo.InitializeAsync();
        const string path = "selected.txt";
        await ActionRepository.PutAsync(repo.Primary, path, "selected\n");
        await ActionRepository.PutAsync(repo.Secondary, "f", "sibling\n");
        var sibling = await repo.ObserveAsync(repo.Secondary);
        await OnSta(async () =>
        {
            using var sidebar = new WorktreeReviewSidebar(new WorktreeChangeReviewService());
            var outside = new Button { Content = "Other workspace control" };
            var panel = new DockPanel();
            DockPanel.SetDock(outside, Dock.Top);
            panel.Children.Add(outside);
            panel.Children.Add(sidebar);
            var window = new Window { Content = panel, Width = 680, Height = 480, ShowInTaskbar = false };
            window.Show();
            try
            {
                sidebar.Select(repo.Primary, "main");
                var untracked = new ReviewFile(path, null, ReviewGroup.Unstaged, ReviewStatus.Untracked);
                await WaitUntilAsync(() => Buttons(sidebar).Any(button => Equals(button.Tag, untracked.Identity)));
                var button = Assert.Single(Buttons(sidebar), candidate => Equals(candidate.Tag, untracked.Identity));
                var stage = Assert.Single(button.ContextMenu!.Items.OfType<MenuItem>(), item => Equals(item.Header, "Stage Changes"));
                Assert.Equal("Stage Changes", System.Windows.Automation.AutomationProperties.GetName(stage));
                var peer = new System.Windows.Automation.Peers.MenuItemAutomationPeer(stage);
                ((System.Windows.Automation.Provider.IInvokeProvider)peer).Invoke();
                Assert.True(outside.Focus());
                var staged = new ReviewFile(path, null, ReviewGroup.Staged, ReviewStatus.Added);
                await WaitUntilAsync(() => Buttons(sidebar).Any(candidate => Equals(candidate.Tag, staged.Identity)));
                Assert.Same(outside, Keyboard.FocusedElement);
                var status = Assert.Single(Descendants<TextBlock>(sidebar), label => label.Text.StartsWith("Staged changes: ", StringComparison.Ordinal));
                Assert.Equal(System.Windows.Automation.AutomationLiveSetting.Polite, System.Windows.Automation.AutomationProperties.GetLiveSetting(status));
            }
            finally { window.Close(); }
        });
        Assert.Equal("selected\n", await repo.GitAsync(repo.Primary, "show", ":" + path));
        Assert.Equal(sibling, await repo.ObserveAsync(repo.Secondary));
    }

    [Fact]
    public async Task Native_stash_picker_lists_linked_worktree_stashes_newest_first_and_cancel_writes_nothing()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "older");
        await ActionRepository.PutAsync(repo.Primary, "f", "newer\n");
        await repo.GitAsync(repo.Primary, "stash", "push", "-m", "newer");
        var entries = await new GitSidebarStashActions().ListAsync(repo.Secondary);
        var before = await repo.ObserveAsync(repo.Secondary);
        await OnSta(async () =>
        {
            var window = new MainWindow { ShowInTaskbar = false, Width = 620, Height = 470 };
            window.Show();
            try
            {
                var picker = typeof(MainWindow).GetMethod("PickStash", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var inspection = Dispatcher.CurrentDispatcher.InvokeAsync(() =>
                {
                    var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
                    try
                    {
                        dialog.UpdateLayout();
                        var list = Assert.Single(Descendants<ListBox>(dialog));
                        Assert.Equal("Repository stashes, newest first", System.Windows.Automation.AutomationProperties.GetName(list));
                        Assert.Equal(entries, list.Items.OfType<ListBoxItem>().Select(item => Assert.IsType<SidebarStash>(item.Tag)));
                        Assert.Equal(0, list.SelectedIndex);
                        list.SelectedIndex = 1;
                        Assert.Same(entries[1], Assert.IsType<ListBoxItem>(list.SelectedItem).Tag);
                        Assert.Contains(repo.Secondary, Assert.Single(Descendants<TextBlock>(dialog), t => t.Text.StartsWith("Choose a stash")).Text);
                        var cancel = Assert.Single(Buttons(dialog), button => button.IsCancel);
                        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    finally { if (dialog.IsVisible) dialog.DialogResult = false; }
                }, DispatcherPriority.ApplicationIdle);
                Assert.Null(picker.Invoke(window, [repo.Secondary, entries]));
                await inspection.Task;
            }
            finally { window.Close(); }
        });
        Assert.Equal(before, await repo.ObserveAsync(repo.Secondary));
    }

    [Fact]
    public async Task Failed_inflight_refresh_does_not_drop_the_action_invalidation()
    {
        await OnSta(async () =>
        {
            using var sidebar = new WorktreeReviewSidebar(new WorktreeChangeReviewService());
            var window = new Window { Content = sidebar, Width = 680, Height = 480, ShowInTaskbar = false };
            window.Show();
            try
            {
                var root = Path.Combine(Path.GetTempPath(), "missing action refresh " + Guid.NewGuid().ToString("N"));
                typeof(WorktreeReviewSidebar).GetField("worktree", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sidebar, root);
                var coordinator = (WorktreeChangeReviewCoordinator)typeof(WorktreeReviewSidebar).GetField("coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!;
                coordinator.Select(root, "main");
                typeof(WorktreeReviewSidebar).GetField("refreshRunning", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sidebar, true);
                sidebar.RequestRefreshAfterAction();
                Assert.True((bool)typeof(WorktreeReviewSidebar).GetField("refreshAfterAction", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!);
                // Complete a real failed refresh after the queued action invalidation.
                typeof(WorktreeReviewSidebar).GetField("refreshRunning", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sidebar, false);
                sidebar.RequestRefresh();
                await WaitUntilAsync(() => coordinator.IsPaused);
                Assert.True((bool)typeof(WorktreeReviewSidebar).GetField("refreshAfterAction", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Action_refresh_is_queued_when_a_refresh_is_already_running()
    {
        using var repo = new ActionRepository(); await repo.InitializeAsync();
        await OnSta(async () =>
        {
            using var sidebar = new WorktreeReviewSidebar(new WorktreeChangeReviewService());
            var window = new Window { Content = sidebar, Width = 680, Height = 480, ShowInTaskbar = false };
            window.Show();
            try
            {
                sidebar.Select(repo.Primary, "main");
                var untracked = new ReviewFile("queued.txt", null, ReviewGroup.Unstaged, ReviewStatus.Untracked);
                await WaitUntilAsync(() => sidebar.HasFreshSnapshot);
                var running = typeof(WorktreeReviewSidebar).GetField("refreshRunning", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var queued = typeof(WorktreeReviewSidebar).GetField("refreshAfterAction", BindingFlags.NonPublic | BindingFlags.Instance)!;
                running.SetValue(sidebar, true);
                await ActionRepository.PutAsync(repo.Primary, "queued.txt", "new\n");
                sidebar.RequestRefreshAfterAction();
                Assert.True((bool)queued.GetValue(sidebar)!);
                running.SetValue(sidebar, false);
                // Trigger completion of a real refresh: the pending invalidation is not dropped.
                sidebar.RequestRefresh();
                await WaitUntilAsync(() => Buttons(sidebar).Any(button => Equals(button.Tag, untracked.Identity)));
                await WaitUntilAsync(() => !(bool)queued.GetValue(sidebar)!);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Untracked_working_row_exposes_only_the_permitted_file_actions()
    {
        await OnSta(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "sidebar action Ω " + Guid.NewGuid().ToString("N"));
            using var sidebar = new WorktreeReviewSidebar(new WorktreeChangeReviewService());
            var window = new Window { Content = sidebar, Width = 680, Height = 480, ShowInTaskbar = false };
            window.Show();
            try
            {
                typeof(WorktreeReviewSidebar).GetField("worktree", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sidebar, root);
                var expanded = (HashSet<string>)typeof(WorktreeReviewSidebar).GetField("expanded", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!;
                expanded.UnionWith(["working", "unstaged"]);
                var file = new ReviewFile("dir/[a] é.txt", null, ReviewGroup.Unstaged, ReviewStatus.Untracked);
                var snapshot = new ReviewSnapshot(root, null, null, [file], [], false, null);
                var coordinator = (WorktreeChangeReviewCoordinator)typeof(WorktreeReviewSidebar).GetField("coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!;
                typeof(WorktreeChangeReviewCoordinator).GetProperty("Snapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(coordinator, snapshot);
                Render(sidebar, snapshot);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var button = Assert.Single(Buttons(sidebar), b => Equals(b.Tag, file.Identity));
                Assert.NotNull(button.ContextMenu);
                var labels = button.ContextMenu.Items.OfType<MenuItem>().Where(m => m.IsEnabled).Select(m => m.Header?.ToString()).ToArray();
                Assert.Contains("Stage Changes", labels);
                Assert.Contains("Add to .gitignore", labels);
                Assert.DoesNotContain("Discard Changes…", labels);
                Assert.DoesNotContain("Unstage Changes", labels);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_review_restore_cannot_steal_focus_after_user_moves_to_another_control(bool moveWithinTree)
    {
        await OnSta(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "focus tree Ω " + Guid.NewGuid().ToString("N"));
            using var sidebar = new WorktreeReviewSidebar(new WorktreeChangeReviewService());
            var outside = new Button { Content = "Terminal focus stand-in" };
            var panel = new DockPanel();
            panel.Children.Add(outside);
            panel.Children.Add(sidebar);
            var window = new Window { Content = panel, Width = 680, Height = 480, ShowInTaskbar = false };
            window.Show();
            try
            {
                typeof(WorktreeReviewSidebar).GetField("worktree", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sidebar, root);
                var expanded = (HashSet<string>)typeof(WorktreeReviewSidebar).GetField("expanded", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!;
                expanded.UnionWith(["working", "staged", "unstaged"]);
                var file = new ReviewFile("one.txt", null, ReviewGroup.Unstaged, ReviewStatus.Untracked);
                var otherFile = new ReviewFile("two.txt", null, ReviewGroup.Unstaged, ReviewStatus.Untracked);
                var snapshot = new ReviewSnapshot(root, null, null, [file, otherFile], [], false, null);
                var coordinator = (WorktreeChangeReviewCoordinator)typeof(WorktreeReviewSidebar).GetField("coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!;
                typeof(WorktreeChangeReviewCoordinator).GetProperty("Snapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(coordinator, snapshot);
                Render(sidebar, snapshot);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var button = Assert.Single(Buttons(sidebar), b => Equals(b.Tag, file.Identity));
                Assert.True(button.Focus());
                Render(sidebar, snapshot); // Captures button, replaces it and schedules focus restoration.
                window.UpdateLayout();
                var destination = moveWithinTree
                    ? Assert.Single(Buttons(sidebar), b => Equals(b.Tag, otherFile.Identity))
                    : outside;
                Assert.True(destination.Focus()); // Newer user intent before the scheduled callback.
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(destination, Keyboard.FocusedElement);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(false, "create_schemas.sql", null)]
    [InlineData(true, "create_schemas.sql", null)]
    [InlineData(true, "create__schemas.sql", null)]
    [InlineData(true, "renamed.sql", "create_schemas.sql")]
    public async Task File_name_underscore_must_not_register_an_s_access_key_that_opens_a_diff(bool appChrome, string path, string? oldPath)
    {
        await OnSta(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "review mnemonic Ω " + Guid.NewGuid().ToString("N"));
            using var sidebar = new WorktreeReviewSidebar(new WorktreeChangeReviewService());
            Window window = appChrome ? new MainWindow() : new Window();
            window.Content = sidebar;
            window.Width = 680;
            window.Height = 480;
            window.ShowInTaskbar = false;
            window.Show();
            try
            {
                typeof(WorktreeReviewSidebar).GetField("worktree", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(sidebar, root);
                var expanded = (HashSet<string>)typeof(WorktreeReviewSidebar).GetField("expanded", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!;
                expanded.UnionWith(["working", "staged", "unstaged"]);
                var file = new ReviewFile(path, oldPath, ReviewGroup.Unstaged, oldPath is null ? ReviewStatus.Untracked : ReviewStatus.Renamed);
                var snapshot = new ReviewSnapshot(root, null, null, [file], [], false, null);
                var coordinator = (WorktreeChangeReviewCoordinator)typeof(WorktreeReviewSidebar).GetField("coordinator", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(sidebar)!;
                typeof(WorktreeChangeReviewCoordinator).GetProperty("Snapshot", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(coordinator, snapshot);
                var activations = 0;
                sidebar.DiffRequested += (_, _) => activations++;
                Render(sidebar, snapshot);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var button = Assert.Single(Buttons(sidebar), b => Equals(b.Tag, file.Identity));
                button.ApplyTemplate();
                button.UpdateLayout();
                var scope = PresentationSource.FromVisual(window)!;
                AccessKeyManager.ProcessKey(scope, "S", false); // Scoped WPF mnemonic processing, not a desktop keystroke.
                Assert.Equal(0, activations);
                Assert.False(AccessKeyManager.IsKeyRegistered(scope, "S"));
                Assert.Contains(path, System.Windows.Automation.AutomationProperties.GetName(button));
                var literal = Assert.Single(Descendants<TextBlock>(button));
                Assert.Equal(button.Content, literal.Text); // Rendered underscores and old rename path stay literal.
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(1, activations); // Deliberately opening the file still works.
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Delayed_document_open_focus_cannot_override_newer_user_focus()
    {
        await OnSta(async () =>
        {
            var document = new ReadOnlyDiffView("read-only review", null);
            var outside = new Button { Content = "Later focus destination" };
            var panel = new StackPanel();
            panel.Children.Add(document);
            panel.Children.Add(outside);
            var window = new Window { Content = panel, Width = 680, Height = 480, ShowInTaskbar = false };
            document.FocusDocument(); // Queues focus for when the view loads.
            window.Show();
            try
            {
                Assert.True(outside.Focus());
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(outside, Keyboard.FocusedElement);
            }
            finally { document.DisposeViewer(); window.Close(); }
        });
    }

    [Fact]
    public async Task Delayed_document_open_focus_cannot_override_later_navigation_within_document()
    {
        await OnSta(async () =>
        {
            var document = new ReadOnlyDiffView("read-only review", null);
            var later = new Button { Content = "Later in-document destination" };
            ((Grid)document.Content).Children.Add(later);
            Grid.SetRow(later, 3);
            var window = new Window { Content = document, Width = 680, Height = 480, ShowInTaskbar = false };
            document.FocusDocument();
            window.Show();
            try
            {
                Assert.True(later.Focus()); // Explicit later choice, despite remaining inside the opening view.
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Same(later, Keyboard.FocusedElement);
            }
            finally { document.DisposeViewer(); window.Close(); }
        });
    }

    private static async Task WaitUntilAsync(Func<bool> predicate)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!predicate()) await Task.Delay(25, deadline.Token);
    }

    private static void Render(WorktreeReviewSidebar sidebar, ReviewSnapshot snapshot) =>
        typeof(WorktreeReviewSidebar).GetMethod("Render", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(ReviewSnapshot)])!.Invoke(sidebar, [snapshot]);

    private static IEnumerable<Button> Buttons(DependencyObject root) => Descendants<Button>(root);

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T typed) yield return typed;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static async Task OnSta(Func<Task> action)
    {
        Exception? failure = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); }
                catch (Exception error) { failure = error; }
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
}
