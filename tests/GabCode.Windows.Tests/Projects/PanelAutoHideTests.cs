using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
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
