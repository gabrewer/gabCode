using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using GabCode.Windows.Projects;
using GabCode.Windows.Terminal.Hosting;
using GabCode.Windows.Terminal.Profiles;

namespace GabCode.Windows.Tests.Projects;

[Collection(GabCode.Windows.Tests.Terminal.WpfTestCollection.Name)]
public sealed class PanelAutoHideTests
{
    [Fact]
    public async Task Independent_tabs_activate_dismiss_and_pin_without_losing_live_content()
    {
        var root = Path.Combine(Path.GetTempPath(), "gabcode autohide Ω", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await OnStaAsync(async () =>
            {
                var resolver = new TerminalProfileResolver([], [new TerminalShellCandidate(Environment.GetEnvironmentVariable("ComSpec")!, "cmd", "/d /q")]);
                var window = new MainWindow(new ProjectContext("Dock", root), resolver, new CloseTerminals());
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                try
                {
                    window.Show();
                    await WaitUntilAsync(() => window.PiTerminal?.ProcessId is not null && window.CommandsTerminal?.ProcessId is not null);
                    var first = window.PiTerminal!;
                    var second = window.CommandsTerminal!;
                    var firstPid = first.ProcessId;
                    var secondPid = second.ProcessId;
                    var navigation = (FrameworkElement)window.FindName("WorktreeSidebar");
                    var review = (FrameworkElement)window.FindName("ReviewPanelBorder");
                    window.MoveDockPanel("review", PanelEdge.Left);
                    window.SetDockPinned("navigation", false);
                    window.SetDockPinned("review", false);
                    var navTab = Assert.IsType<Button>(window.FindName("NavigationDockTab"));
                    var reviewTab = Assert.IsType<Button>(window.FindName("ReviewDockTab"));
                    Assert.Equal(Visibility.Visible, navTab.Visibility);
                    Assert.Equal(Visibility.Visible, reviewTab.Visibility);
                    Assert.Equal("Show Worktrees panel", AutomationProperties.GetName(navTab));
                    Assert.Equal(Visibility.Collapsed, navigation.Visibility);
                    Assert.Equal(Visibility.Collapsed, review.Visibility);

                    var invoke = Assert.IsAssignableFrom<IInvokeProvider>(new ButtonAutomationPeer(navTab).GetPattern(PatternInterface.Invoke));
                    invoke.Invoke();
                    await WaitUntilAsync(() => navigation.Visibility == Visibility.Visible);
                    Assert.Equal(Visibility.Collapsed, review.Visibility);
                    Assert.Equal("Temporarily revealed", AutomationProperties.GetItemStatus(navTab));

                    var options = Assert.IsType<Button>(window.FindName("NavigationDockOptions"));
                    Assert.IsNotType<string>(options.Content);
                    Assert.Equal("Worktrees panel options", AutomationProperties.GetName(options));
                    Assert.Equal("Worktrees panel options", options.ToolTip);
                    var reviewOptions = Assert.IsType<Button>(window.FindName("ReviewDockOptions"));
                    Assert.IsNotType<string>(reviewOptions.Content);
                    Assert.Equal("Review panel options", AutomationProperties.GetName(reviewOptions));
                    Assert.Equal("Review panel options", reviewOptions.ToolTip);
                    var openOptions = Assert.IsAssignableFrom<IInvokeProvider>(new ButtonAutomationPeer(options).GetPattern(PatternInterface.Invoke));
                    openOptions.Invoke();
                    await WaitUntilAsync(() => options.ContextMenu?.IsOpen is true);
                    var menu = options.ContextMenu;
                    var submenu = Assert.IsType<MenuItem>(menu.Items[0]);
                    submenu.Focus();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Assert.Equal(Visibility.Visible, navigation.Visibility);
                    menu.IsOpen = false;
                    var escapeSource = PresentationSource.FromVisual(options)!;
                    options.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, escapeSource, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                    Assert.Equal(Visibility.Collapsed, navigation.Visibility);
                    Assert.Equal(Visibility.Visible, navTab.Visibility);
                    Assert.Equal("Collapsed", AutomationProperties.GetItemStatus(navTab));
                    Assert.True(navTab.IsKeyboardFocused);
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Assert.Equal(Visibility.Collapsed, navigation.Visibility);

                    invoke.Invoke();
                    await WaitUntilAsync(() => navigation.Visibility == Visibility.Visible);
                    var outside = Assert.IsType<Button>(window.FindName("SwapTerminalsButton"));
                    Assert.True(outside.Focus());
                    await WaitUntilAsync(() => navigation.Visibility == Visibility.Collapsed);

                    invoke.Invoke();
                    await WaitUntilAsync(() => navigation.Visibility == Visibility.Visible);
                    var pin = Assert.IsType<MenuItem>(window.FindName("NavigationPinMenu"));
                    var toggle = Assert.IsAssignableFrom<IToggleProvider>(new MenuItemAutomationPeer(pin).GetPattern(PatternInterface.Toggle));
                    Assert.Equal(ToggleState.Off, toggle.ToggleState);
                    toggle.Toggle();
                    await WaitUntilAsync(() => pin.IsChecked);
                    Assert.Equal(Visibility.Visible, navigation.Visibility);
                    Assert.Equal(Visibility.Collapsed, navTab.Visibility);
                    Assert.Equal(Visibility.Visible, reviewTab.Visibility);
                    window.UpdateLayout();
                    var previousWidth = navigation.ActualWidth;
                    var panelMenu = Assert.IsType<MenuItem>(window.FindName("NavigationPanelMenu"));
                    var increase = Assert.Single(panelMenu.Items.OfType<MenuItem>(), item => Equals(item.Tag, "navigation:increase"));
                    var increaseViaUi = Assert.IsAssignableFrom<IInvokeProvider>(new MenuItemAutomationPeer(increase).GetPattern(PatternInterface.Invoke));
                    increaseViaUi.Invoke();
                    await WaitUntilAsync(() => navigation.ActualWidth > previousWidth);
                    Assert.Same(first, window.PiTerminal);
                    Assert.Same(second, window.CommandsTerminal);
                    Assert.Equal(firstPid, first.ProcessId);
                    Assert.Equal(secondPid, second.ProcessId);
                    window.FloatDockPanel("navigation");
                    var reset = Assert.IsType<MenuItem>(window.FindName("ResetPanelLayoutMenu"));
                    reset.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.DoesNotContain(window.OwnedWindows.OfType<Window>(), x => x.IsVisible);
                    Assert.Equal(Visibility.Collapsed, reviewTab.Visibility);
                    Assert.Equal(Visibility.Visible, review.Visibility);
                    Assert.Equal(Visibility.Visible, navigation.Visibility);
                    Assert.Equal(firstPid, first.ProcessId);
                    Assert.Equal(secondPid, second.ProcessId);
                    Assert.False(window.Dispatcher.HasShutdownStarted);
                }
                finally { window.Close(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("Left", "LeftStackSplitter")]
    [InlineData("Right", "RightStackSplitter")]
    public async Task Panels_sharing_a_sidebar_can_resize_vertically_without_affecting_width_or_sessions(string side, string divider)
    {
        var edge = Enum.Parse<PanelEdge>(side);
        var root = Path.Combine(Path.GetTempPath(), "gabcode stacked resize", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await OnStaAsync(async () =>
            {
                var resolver = new TerminalProfileResolver([], [new TerminalShellCandidate(Environment.GetEnvironmentVariable("ComSpec")!, "cmd", "/d /q")]);
                var window = new MainWindow(new ProjectContext("Dock", root), resolver, new CloseTerminals());
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed += (_, _) => closed.TrySetResult();
                try
                {
                    window.Show();
                    await WaitUntilAsync(() => window.PiTerminal?.ProcessId is not null && window.CommandsTerminal?.ProcessId is not null);
                    window.MoveDockPanel("navigation", edge);
                    window.MoveDockPanel("review", edge);
                    window.UpdateLayout();
                    var first = window.PiTerminal!.ProcessId;
                    var second = window.CommandsTerminal!.ProcessId;
                    var navigation = (FrameworkElement)window.FindName("WorktreeSidebar");
                    var review = (FrameworkElement)window.FindName("ReviewPanelBorder");
                    var splitter = Assert.IsType<GridSplitter>(window.FindName(divider));
                    Assert.True(splitter.IsVisible);
                    Assert.Equal("Resize stacked panels", AutomationProperties.GetName(splitter));
                    var top = navigation.ActualHeight;
                    var bottom = review.ActualHeight;
                    var width = navigation.ActualWidth;
                    splitter.KeyboardIncrement = 65;
                    var source = PresentationSource.FromVisual(splitter)!;
                    splitter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Down) { RoutedEvent = Keyboard.KeyDownEvent });
                    splitter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Down) { RoutedEvent = Keyboard.KeyUpEvent });
                    window.UpdateLayout();
                    Assert.InRange(navigation.ActualHeight, top + 64, top + 66);
                    Assert.InRange(review.ActualHeight, bottom - 66, bottom - 64);
                    Assert.InRange(navigation.ActualWidth, width - 1, width + 1);

                    window.SetDockPinned("review", false);
                    Assert.False(splitter.IsVisible);
                    var reviewTab = Assert.IsType<Button>(window.FindName("ReviewDockTab"));
                    var revealReview = Assert.IsAssignableFrom<IInvokeProvider>(new ButtonAutomationPeer(reviewTab).GetPattern(PatternInterface.Invoke));
                    revealReview.Invoke();
                    await WaitUntilAsync(() => splitter.IsVisible);
                    Assert.True(splitter.Focus());
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Assert.True(review.IsVisible);
                    window.SetDockPinned("review", true);
                    window.UpdateLayout();
                    Assert.True(splitter.IsVisible);
                    Assert.InRange(navigation.ActualHeight, top + 64, top + 66);

                    // Drive the native Thumb event path independently of the keyboard one.
                    void Drag(double dy, bool canceled)
                    {
                        splitter.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
                        splitter.RaiseEvent(new DragDeltaEventArgs(0, dy) { RoutedEvent = Thumb.DragDeltaEvent });
                        splitter.RaiseEvent(new DragCompletedEventArgs(0, dy, canceled) { RoutedEvent = Thumb.DragCompletedEvent });
                        window.UpdateLayout();
                    }
                    Drag(-30, canceled: true);
                    Assert.InRange(navigation.ActualHeight, top + 64, top + 66);
                    Drag(-30, canceled: false);
                    Assert.InRange(navigation.ActualHeight, top + 34, top + 36);
                    Drag(-2000, canceled: false);
                    Assert.InRange(navigation.ActualHeight, 71, 73);
                    Assert.True(review.IsVisible);

                    Assert.Equal(first, window.PiTerminal!.ProcessId);
                    Assert.Equal(second, window.CommandsTerminal!.ProcessId);
                }
                finally { window.Close(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(8)); }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("navigation", "WorktreeSidebar", "LeftDockSplitter", "NavigationPanelMenu", Key.Right, Key.Left)]
    [InlineData("review", "ReviewPanelBorder", "RightDockSplitter", "ReviewPanelMenu", Key.Left, Key.Right)]
    public async Task Docked_side_width_is_user_selected_and_recovers_after_window_shrink(
        string id, string panelName, string splitterName, string menuName, Key grow, Key shrink)
    {
        var root = Path.Combine(Path.GetTempPath(), "gabcode side width", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await OnStaAsync(async () =>
            {
                var resolver = new TerminalProfileResolver([], []);
                var window = new MainWindow(new ProjectContext("Dock widths", root), resolver, new CloseTerminals()) { Width = 1800 };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    var panel = Assert.IsAssignableFrom<FrameworkElement>(window.FindName(panelName));
                    var splitter = Assert.IsType<GridSplitter>(window.FindName(splitterName));
                    var terminals = Assert.IsType<Grid>(window.FindName("TerminalGrid"));
                    var workspace = Assert.IsType<Grid>(window.FindName("TerminalWorkspace"));
                    var column = workspace.ColumnDefinitions[id == "navigation" ? 0 : 4];
                    var opposite = workspace.ColumnDefinitions[id == "navigation" ? 4 : 0];
                    var start = column.ActualWidth;
                    var oppositeChoice = opposite.ActualWidth;
                    var menu = Assert.IsType<MenuItem>(window.FindName(menuName));
                    IInvokeProvider ResizeCommand(string operation)
                    {
                        var item = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Tag, id + ":" + operation));
                        return Assert.IsAssignableFrom<IInvokeProvider>(new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke));
                    }
                    var increase = ResizeCommand("increase");
                    var decrease = ResizeCommand("decrease");

                    void ResizeWithSplitter(Key key, double amount)
                    {
                        splitter.KeyboardIncrement = amount;
                        var source = PresentationSource.FromVisual(splitter)!;
                        splitter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
                        splitter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyUpEvent });
                        window.UpdateLayout();
                    }

                    ResizeWithSplitter(grow, 300);
                    Assert.InRange(panel.ActualWidth, start + 299, start + 301);
                    var chosen = panel.ActualWidth;
                    window.Width = window.MinWidth;
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    window.UpdateLayout();
                    Assert.True(column.ActualWidth < chosen, $"Window {window.ActualWidth}; workspace {workspace.ActualWidth}; panel allocation {column.ActualWidth}; chosen {chosen}");
                    Assert.True(workspace.ActualWidth <= window.ActualWidth + 1);
                    Assert.True(terminals.ActualWidth >= 499);
                    window.Width = 1800;
                    await WaitUntilAsync(() => Math.Abs(window.ActualWidth - 1800) <= 1 && Math.Abs(panel.ActualWidth - chosen) <= 1);

                    // With both preferences squeezed, growing into an already-minimum
                    // terminal is a no-op, not a smaller panel; decreasing takes 25 DIPs.
                    window.Width = window.MinWidth;
                    await WaitUntilAsync(() => column.ActualWidth < chosen - 30);
                    var squeezed = column.ActualWidth;
                    increase.Invoke();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Assert.InRange(column.ActualWidth, squeezed - 1, squeezed + 1);
                    decrease.Invoke();
                    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
                    Assert.InRange(column.ActualWidth, squeezed - 26, squeezed - 24);
                    window.Width = 1800;
                    await WaitUntilAsync(() => Math.Abs(window.ActualWidth - 1800) <= 1);
                    Assert.InRange(opposite.ActualWidth, oppositeChoice - 1, oppositeChoice + 1);

                    ResizeWithSplitter(shrink, chosen + 20);
                    // A padded child can report a larger desired/render width; the
                    // allocated column is the visible and resizable width.
                    Assert.InRange(column.ActualWidth, 0, 1);
                    Assert.False(panel.IsVisible);
                    Assert.True(splitter.IsVisible);
                    increase.Invoke();
                    await WaitUntilAsync(() => column.ActualWidth >= 24);
                    Assert.InRange(column.ActualWidth, 24, 26);
                    Assert.True(panel.IsVisible);
                }
                finally
                {
                    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    window.Closed += (_, _) => closed.TrySetResult();
                    window.Close();
                    await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
                }
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Menus_and_automation_identify_placement_recovery_and_panel_state()
    {
        await OnStaAsync(() =>
        {
            var window = new MainWindow();
            try
            {
                var menu = Assert.IsType<MenuItem>(window.FindName("NavigationPanelMenu"));
                var reset = Assert.IsType<MenuItem>(window.FindName("ResetPanelLayoutMenu"));
                var state = Assert.IsType<MenuItem>(window.FindName("NavigationPinMenu"));
                Assert.Equal("Worktrees panel", AutomationProperties.GetName(menu));
                Assert.Equal("Reset panel layout", AutomationProperties.GetName(reset));
                Assert.True(state.IsCheckable);
                Assert.True(state.IsChecked);
            }
            finally { window.Close(); }
            return Task.CompletedTask;
        });
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var stop = DateTime.UtcNow + TimeSpan.FromSeconds(8);
        while (!condition()) { if (DateTime.UtcNow >= stop) throw new TimeoutException(); await Task.Delay(25); }
    }

    private static async Task OnStaAsync(Func<Task> action)
    {
        Exception? error = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); } catch (Exception e) { error = e; }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); done.TrySetResult(); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(thread.Join(TimeSpan.FromSeconds(3)));
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    private sealed class CloseTerminals : ITerminalExitConfirmationService
    {
        public TerminalExitDecision Confirm(Window owner, int activeTerminalCount) => TerminalExitDecision.CloseAndStopTerminals;
    }
}
