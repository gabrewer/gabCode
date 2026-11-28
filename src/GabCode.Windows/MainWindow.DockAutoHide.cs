using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GabCode.Windows.Projects;

namespace GabCode.Windows;

public partial class MainWindow
{
    private const double EdgeTabWidth = 30;
    private static readonly string[] PanelIds = ["navigation", "review"];
    private readonly Dictionary<PanelEdge, StackPanel> dockRails = new();
    private readonly Dictionary<string, Button> dockTabs = new();
    private string? revealedPanel;

    private static string DockPanelLabel(string id) => id switch
    {
        "navigation" => "Worktrees",
        "review" => "Review",
        _ => throw new ArgumentException("Unknown panel.", nameof(id)),
    };

    private PanelLayout DockState(string id) => id switch
    {
        "navigation" => dockLayout.Navigation,
        "review" => dockLayout.Review,
        _ => throw new ArgumentException("Unknown panel.", nameof(id)),
    };

    private void CreateDockRail(PanelEdge edge, Panel host, int column, int row = 0, int columnSpan = 1)
    {
        var side = edge != PanelEdge.Bottom;
        var rail = new StackPanel
        {
            Orientation = side ? Orientation.Vertical : Orientation.Horizontal,
            Visibility = Visibility.Collapsed,
        };
        rail.SetResourceReference(Panel.BackgroundProperty, SystemColors.ControlBrushKey);
        dockRails.Add(edge, rail);
        var wrapper = new DockPanel();
        DockPanel.SetDock(rail, edge switch { PanelEdge.Left => Dock.Left, PanelEdge.Right => Dock.Right, _ => Dock.Bottom });
        Grid.SetColumn(wrapper, column);
        Grid.SetRow(wrapper, row);
        Grid.SetColumnSpan(wrapper, columnSpan);
        wrapper.Children.Add(rail);
        wrapper.Children.Add(host);
        TerminalWorkspace.Children.Add(wrapper);
    }

    private void CreateDockTabs()
    {
        foreach (var id in PanelIds)
        {
            var tab = new Button
            {
                Name = id == "navigation" ? "NavigationDockTab" : "ReviewDockTab",
                Padding = new Thickness(5, 4, 5, 4),
                Margin = new Thickness(1),
                Style = null,
                Visibility = Visibility.Collapsed,
            };
            RegisterName(tab.Name, tab);
            dockTabs.Add(id, tab);
            tab.Click += (_, _) =>
            {
                if (revealedPanel == id) DismissDockPanel(id);
                else RevealDockPanel(id);
            };
        }
        PreviewGotKeyboardFocus += (_, _) => QueueDockFocusCheck();
        PreviewMouseDown += (_, e) =>
        {
            if (revealedPanel is { } id && e.OriginalSource is DependencyObject source && !IsDockFocus(id, source))
                DismissDockPanel(id, returnFocus: false);
        };
        Deactivated += (_, _) => QueueDockFocusCheck();
    }

    private bool IsDockFocus(string id, DependencyObject? element)
    {
        var view = DockView(id);
        var tab = dockTabs[id];
        if (element is not null && DockHost(DockState(id).Edge) is StackedDockHost stack && stack.OwnsDivider(element))
            return true;
        while (element is not null)
        {
            if (ReferenceEquals(element, view) || ReferenceEquals(element, tab)) return true;
            element = element switch
            {
                ContextMenu menu => menu.PlacementTarget,
                MenuItem item => ItemsControl.ItemsControlFromItemContainer(item) ?? (DependencyObject?)item.Parent,
                Visual visual => VisualTreeHelper.GetParent(visual) ?? (visual as FrameworkElement)?.Parent,
                ContentElement content => ContentOperations.GetParent(content),
                _ => null,
            };
        }
        return false;
    }

    private void QueueDockFocusCheck()
    {
        if (revealedPanel is not { } id) return;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!ownerClosing && revealedPanel == id && (Keyboard.FocusedElement is not DependencyObject focus || !IsDockFocus(id, focus)))
                DismissDockPanel(id, returnFocus: false);
        });
    }

    private void RevealDockPanel(string id)
    {
        var state = DockState(id);
        if (state.IsFloating || state.IsPinned) return;
        revealedPanel = id;
        UpdateDockPresentation();
        FocusDockOptions(id);
    }

    internal void DismissDockPanel(string id) => DismissDockPanel(id, returnFocus: true);

    private void DismissDockPanel(string id, bool returnFocus)
    {
        if (revealedPanel != id) return;
        revealedPanel = null;
        UpdateDockPresentation();
        if (returnFocus) dockTabs[id].Focus();
    }

    internal void SetDockPinned(string id, bool pinned)
    {
        EnsureDockHosts();
        var state = DockState(id);
        if (state.IsFloating || state.IsPinned == pinned) return;
        dockLayout.SetPinned(id, pinned);
        if (revealedPanel == id) revealedPanel = null;
        UpdateDockPresentation();
        if (pinned) FocusDockOptions(id);
        else dockTabs[id].Focus();
    }

    private void UpdateDockPresentation()
    {
        manualSideAllocation = null;
        foreach (var id in PanelIds)
        {
            var view = DockView(id);
            var state = DockState(id);
            var label = DockPanelLabel(id);
            var tab = dockTabs[id];
            var rail = dockRails[state.Edge];
            if (!ReferenceEquals(tab.Parent, rail))
            {
                if (tab.Parent is Panel oldRail) oldRail.Children.Remove(tab);
                rail.Children.Add(tab);
            }
            var expanded = revealedPanel == id;
            var isAutoHidden = !state.IsFloating && !state.IsPinned;
            var edge = state.Edge.ToString().ToLowerInvariant();
            tab.Visibility = isAutoHidden ? Visibility.Visible : Visibility.Collapsed;
            tab.Content = new TextBlock
            {
                Text = label,
                LayoutTransform = state.Edge == PanelEdge.Bottom ? Transform.Identity : new RotateTransform(state.Edge == PanelEdge.Left ? -90 : 90),
            };
            AutomationProperties.SetName(tab, (expanded ? "Hide " : "Show ") + label + " panel");
            AutomationProperties.SetItemStatus(tab, expanded ? "Temporarily revealed" : "Collapsed");
            AutomationProperties.SetHelpText(tab, $"Auto-hidden at the {edge} edge. Activate to " + (expanded ? "hide." : "reveal."));
            view.Visibility = !isAutoHidden || expanded ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(view, label + " panel");
            AutomationProperties.SetItemStatus(view, state.IsFloating ? "Floating" : $"Docked {edge}, " + (state.IsPinned ? "pinned" : expanded ? "temporarily revealed" : "collapsed"));
            var pinMenu = id == "navigation" ? NavigationPinMenu : ReviewPinMenu;
            pinMenu.IsChecked = state.IsPinned;
            pinMenu.IsEnabled = !state.IsFloating;
        }
        foreach (var rail in dockRails.Values)
            rail.Visibility = rail.Children.OfType<Button>().Any(tab => tab.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;
        ((StackedDockHost)DockHost(PanelEdge.Left)!).ArrangePanels(WorktreeSidebar, dockLayout.LeftStackRatio);
        ((StackedDockHost)DockHost(PanelEdge.Right)!).ArrangePanels(WorktreeSidebar, dockLayout.RightStackRatio);
        UpdateDockHostVisibility();
    }

    private void FocusDockOptions(string id)
    {
        var options = id == "navigation" ? NavigationDockOptions : ReviewDockOptions;
        if (options.IsVisible) options.Focus();
        else if (dockTabs.TryGetValue(id, out var tab) && tab.IsVisible) tab.Focus();
    }

    private void DockPinMenu_Changed(object sender, RoutedEventArgs e)
    {
        if (dockTabs.Count == 0 || sender is not MenuItem { Tag: string command } item) return;
        var id = command.Split(':')[0];
        SetDockPinned(id, item.IsChecked);
    }

    private void DockOptions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } button) return;
        var panel = DockState(id);
        var label = DockPanelLabel(id);
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        AutomationProperties.SetName(menu, label + " panel options");
        void Add(string label, string command, bool enabled = true, bool checkable = false, bool isChecked = false)
        {
            var item = new MenuItem { Header = label, Tag = id + ":" + command, IsEnabled = enabled, IsCheckable = checkable, IsChecked = isChecked };
            if (checkable)
            {
                item.Checked += DockPinMenu_Changed;
                item.Unchecked += DockPinMenu_Changed;
            }
            else item.Click += DockPanelCommand_Click;
            menu.Items.Add(item);
        }
        Add("Dock _left", "left"); Add("Dock _right", "right"); Add("Dock _bottom", "bottom");
        Add("_Float", "float", !panel.IsFloating);
        Add("_Pinned", "pin", !panel.IsFloating, true, panel.IsPinned);
        Add("_Dismiss", "dismiss", revealedPanel == id);
        Add("_Increase size", "increase"); Add("D_ecrease size", "decrease");
        var reset = new MenuItem { Header = "_Reset panel layout" };
        reset.Click += ResetDockLayout_Click;
        menu.Items.Add(reset);
        menu.Closed += (_, _) => QueueDockFocusCheck();
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }
}
