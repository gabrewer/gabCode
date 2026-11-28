using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using GabCode.Windows.Projects;

namespace GabCode.Windows;

public partial class MainWindow
{
    private string? draggingPanel;
    private FrameworkElement? dragHeader;
    private Point dragStart;
    private bool dragStarted;

    private void DockHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } header || !header.CaptureMouse()) return;
        draggingPanel = id;
        dragHeader = header;
        dragStart = header.PointToScreen(e.GetPosition(header));
        dragStarted = false;
        header.Focus();
        e.Handled = true;
    }

    private void DockHeader_MouseMove(object sender, MouseEventArgs e)
    {
        if (draggingPanel is null || sender is not FrameworkElement header || e.LeftButton != MouseButtonState.Pressed) return;
        var cursor = header.PointToScreen(e.GetPosition(header));
        var scale = System.Windows.Media.VisualTreeHelper.GetDpi(header);
        if (!dragStarted)
            dragStarted = Math.Abs(cursor.X - dragStart.X) >= SystemParameters.MinimumHorizontalDragDistance * scale.DpiScaleX ||
                Math.Abs(cursor.Y - dragStart.Y) >= SystemParameters.MinimumVerticalDragDistance * scale.DpiScaleY;
        if (!dragStarted) return;
        DockPreviewText.Text = $"Release to {(DockDropEdge(cursor) is { } edge ? "dock " + edge.ToString().ToLowerInvariant() : "float")} · Esc cancels";
        DockPreviewText.Visibility = Visibility.Visible;
    }

    private void DockHeader_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (draggingPanel is not { } id || sender is not FrameworkElement header) return;
        var moved = dragStarted;
        var cursor = header.PointToScreen(e.GetPosition(header));
        CancelDockDrag();
        if (!moved) return;
        if (DockDropEdge(cursor) is { } edge) MoveDockPanel(id, edge);
        else FloatDockPanelAt(id, cursor);
        e.Handled = true;
    }

    private void DockHeader_LostMouseCapture(object sender, MouseEventArgs e) => CancelDockDrag();

    private PanelEdge? DockDropEdge(Point screen)
    {
        var p = TerminalWorkspace.PointFromScreen(screen);
        var width = TerminalWorkspace.ActualWidth;
        var height = TerminalWorkspace.ActualHeight;
        if (p.X < 0 || p.X >= width || p.Y < 0 || p.Y >= height) return null;
        if (p.Y >= height - 100) return PanelEdge.Bottom;
        if (p.X < 140) return PanelEdge.Left;
        if (p.X >= width - 140) return PanelEdge.Right;
        return null;
    }

    private void DockDrag_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (draggingPanel is not null) CancelDockDrag();
        else if (revealedPanel is { } id && e.OriginalSource is DependencyObject source && IsDockFocus(id, source))
            DismissDockPanel(id);
        else return;
        e.Handled = true;
    }

    private void CancelDockDrag()
    {
        if (draggingPanel is null) return;
        draggingPanel = null;
        dragStarted = false;
        DockPreviewText.Visibility = Visibility.Collapsed;
        var header = dragHeader;
        dragHeader = null;
        if (header?.IsMouseCaptured == true) header.ReleaseMouseCapture();
    }

    private void ResetDockLayout_Click(object sender, RoutedEventArgs e)
    {
        if (project is null) return;
        revealedPanel = null;
        dockLayout.Reset();
        MoveDockPanel("navigation", PanelEdge.Left);
        MoveDockPanel("review", PanelEdge.Right);
    }
    private void DockPanelCommand_Click(object sender, RoutedEventArgs e)
    {
        if (project is null || sender is not MenuItem { Tag: string tag }) return;
        var parts = tag.Split(':');
        if (parts.Length != 2) return;
        var id = parts[0];
        switch (parts[1])
        {
            case "dismiss": DismissDockPanel(id); break;
            case "float": FloatDockPanel(id); FocusDockOptions(id); break;
            case "increase": ResizeDockPanel(id, 25); break;
            case "decrease": ResizeDockPanel(id, -25); break;
            case "left": MoveDockPanel(id, PanelEdge.Left); FocusDockOptions(id); break;
            case "right": MoveDockPanel(id, PanelEdge.Right); FocusDockOptions(id); break;
            case "bottom": MoveDockPanel(id, PanelEdge.Bottom); FocusDockOptions(id); break;
        }
    }
    private WorkspacePanelLayout dockLayout = WorkspacePanelLayout.Default();
    private readonly WorkspacePanelLayoutStore dockStore;
    private bool ownerClosing;
    private readonly Dictionary<string, Window> floatingPanels = new();
    private System.Windows.Controls.Panel? DockHost(PanelEdge edge) => FindName(edge switch { PanelEdge.Left => "DockLeft", PanelEdge.Right => "DockRight", _ => "DockBottom" }) as System.Windows.Controls.Panel;

    private void EnsureDockHosts()
    {
        if (DockHost(PanelEdge.Left) is not null) return;
        TerminalWorkspace.Children.Remove(WorktreeSidebar);
        TerminalWorkspace.Children.Remove(ReviewPanelBorder);
        var left = new System.Windows.Controls.Primitives.UniformGrid { Name = "DockLeft", Columns = 1 };
        var right = new System.Windows.Controls.Primitives.UniformGrid { Name = "DockRight", Columns = 1 };
        var bottom = new System.Windows.Controls.Primitives.UniformGrid { Name = "DockBottom", Rows = 1, VerticalAlignment = VerticalAlignment.Bottom, Height = 230, Visibility = Visibility.Collapsed };
        RegisterName(left.Name, left); RegisterName(right.Name, right); RegisterName(bottom.Name, bottom);
        TerminalWorkspace.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        TerminalWorkspace.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        CreateDockRail(PanelEdge.Left, left, column: 0);
        CreateDockRail(PanelEdge.Right, right, column: 4);
        CreateDockRail(PanelEdge.Bottom, bottom, column: 0, row: 1, columnSpan: 5);
        left.Children.Add(WorktreeSidebar);
        right.Children.Add(ReviewPanelBorder);
        CreateDockTabs();
        TerminalWorkspace.SizeChanged += (_, _) => UpdateDockHostVisibility();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DockDisplaySettingsChanged;
        UpdateDockPresentation();
    }

    private FrameworkElement DockView(string id) => id switch { "navigation" => WorktreeSidebar, "review" => ReviewPanelBorder, _ => throw new ArgumentException("Unknown panel", nameof(id)) };
    internal void MoveDockPanel(string id, PanelEdge edge)
    {
        if (ownerClosing) return;
        EnsureDockHosts();
        var view = DockView(id);
        if (floatingPanels.Remove(id, out var floating))
        {
            floating.Content = null;
            floating.Close();
        }
        if (view.Parent is Panel parent) parent.Children.Remove(view);
        dockLayout.Move(id, edge);
        DockHost(edge)!.Children.Add(view);
        UpdateDockPresentation();
    }
    private void ResizeDockPanel(string id, double delta)
    {
        EnsureDockHosts();
        var panel = DockState(id);
        if (panel.IsFloating && floatingPanels.TryGetValue(id, out var window))
        {
            window.Width = Math.Clamp(window.ActualWidth + delta, window.MinWidth, 2000);
            window.Height = Math.Clamp(window.ActualHeight + delta, window.MinHeight, 2000);
        }
        else
        {
            var depth = DockHost(panel.Edge) is { } host
                ? panel.Edge == PanelEdge.Bottom ? host.ActualHeight : host.ActualWidth
                : panel.Size;
            ResizeDockEdge(panel.Edge, (depth > 0 ? depth : panel.Size) + delta, id);
            UpdateDockHostVisibility();
        }
    }
    private void DockSideSplitter_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (!e.Canceled) CaptureDockSide(sender);
    }

    private void DockSideSplitter_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Right) CaptureDockSide(sender);
    }

    private void CaptureDockSide(object splitter)
    {
        var edge = ReferenceEquals(splitter, LeftDockSplitter) ? PanelEdge.Left : PanelEdge.Right;
        var column = TerminalWorkspace.ColumnDefinitions[edge == PanelEdge.Left ? 0 : 4].Width;
        if (!column.IsAbsolute) return;
        var rail = dockRails[edge].Visibility == Visibility.Visible ? EdgeTabWidth : 0;
        ResizeDockEdge(edge, column.Value - rail);
        UpdateDockHostVisibility();
    }

    private void ResizeDockEdge(PanelEdge edge, double depth, string? target = null)
    {
        depth = Math.Clamp(depth, edge == PanelEdge.Bottom ? 130 : 190, 430);
        foreach (var id in PanelIds)
        {
            var state = DockState(id);
            if (!state.IsFloating && state.Edge == edge && (id == target || DockView(id).Visibility == Visibility.Visible))
                state.Size = depth;
        }
    }

    private void UpdateDockHostVisibility()
    {
        bool HasVisible(PanelEdge edge) => DockHost(edge)!.Children.OfType<UIElement>().Any(panel => panel.Visibility == Visibility.Visible);
        double Desired(PanelEdge edge, double min, double max)
        {
            var panels = PanelIds.Where(id => DockState(id) is { IsFloating: false } p && p.Edge == edge && DockView(id).Visibility == Visibility.Visible);
            return Math.Clamp(panels.Select(id => DockState(id).Size).DefaultIfEmpty(min).Max(), min, max);
        }
        double Rail(PanelEdge edge) => dockRails[edge].Visibility == Visibility.Visible ? EdgeTabWidth : 0;

        var hasBottom = HasVisible(PanelEdge.Bottom);
        var bottom = DockHost(PanelEdge.Bottom)!;
        bottom.Visibility = hasBottom ? Visibility.Visible : Visibility.Collapsed;
        DockMainTerminalRow.MinHeight = hasBottom ? 175 : 250;
        DockLowerTerminalRow.MinHeight = hasBottom ? 135 : 190;
        var height = TerminalWorkspace.ActualHeight > 0 ? TerminalWorkspace.ActualHeight : MinHeight - 70;
        bottom.Height = hasBottom ? Desired(PanelEdge.Bottom, 130, Math.Clamp(height - 365 - Rail(PanelEdge.Bottom), 130, 430)) : 0;

        var leftRail = Rail(PanelEdge.Left);
        var rightRail = Rail(PanelEdge.Right);
        var width = TerminalWorkspace.ActualWidth > 0 ? TerminalWorkspace.ActualWidth : MinWidth;
        var available = Math.Max(490, width - 510) - leftRail - rightRail;
        var leftVisible = HasVisible(PanelEdge.Left);
        var rightVisible = HasVisible(PanelEdge.Right);
        var left = leftVisible ? Desired(PanelEdge.Left, 190, Math.Clamp(available - (rightVisible ? 190 : 0), 190, 350)) : 0;
        var right = rightVisible ? Desired(PanelEdge.Right, 190, Math.Clamp(available - left, 190, 430)) : 0;
        TerminalWorkspace.ColumnDefinitions[0].MinWidth = (leftVisible ? 190 : 0) + leftRail;
        TerminalWorkspace.ColumnDefinitions[0].Width = new GridLength(left + leftRail);
        TerminalWorkspace.ColumnDefinitions[1].Width = new GridLength(leftVisible ? 5 : 0);
        LeftDockSplitter.Visibility = leftVisible ? Visibility.Visible : Visibility.Collapsed;
        TerminalWorkspace.ColumnDefinitions[4].MinWidth = (rightVisible ? 190 : 0) + rightRail;
        TerminalWorkspace.ColumnDefinitions[4].Width = new GridLength(right + rightRail);
        TerminalWorkspace.ColumnDefinitions[3].Width = new GridLength(rightVisible ? 5 : 0);
        RightDockSplitter.Visibility = rightVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void FloatDockPanel(string id) => FloatDockPanelAt(id, null);

    private void FloatDockPanelAt(string id, Point? screen, bool activate = true)
    {
        EnsureDockHosts();
        if (ownerClosing) return;
        if (floatingPanels.TryGetValue(id, out var existing))
        {
            if (screen is { } target)
            {
                var state = id == "navigation" ? dockLayout.Navigation : dockLayout.Review;
                state.Left = target.X - 24;
                state.Top = target.Y - 20;
                var areas = PanelWindowGeometry.WorkAreas();
                if (areas.Count != 0) dockLayout.RecoverFloating(areas);
                PanelWindowGeometry.Set(existing, state);
            }
            return;
        }
        var view = DockView(id);
        if (view.Parent is Panel parent) parent.Children.Remove(view);
        if (revealedPanel == id) revealedPanel = null;
        dockLayout.Float(id);
        var panel = DockState(id);
        UpdateDockPresentation();
        if (screen is { } drop) { panel.Left = drop.X - 24; panel.Top = drop.Y - 20; }
        var work = PanelWindowGeometry.WorkAreas();
        if (work.Count != 0) dockLayout.RecoverFloating(work);
        var floating = new Window
        {
            Owner = this, Title = DockPanelLabel(id), ShowInTaskbar = false, ShowActivated = activate,
            MinWidth = 160, MinHeight = 160, Width = 300, Height = 500,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = view
        };
        floating.Loaded += (_, _) => { if (work.Count != 0) PanelWindowGeometry.Set(floating, panel); PanelWindowGeometry.Capture(floating, panel); };
        floating.LocationChanged += (_, _) => { if (floating.IsLoaded) PanelWindowGeometry.Capture(floating, panel); };
        floating.SizeChanged += (_, _) => { if (floating.IsLoaded) PanelWindowGeometry.Capture(floating, panel); };
        floatingPanels[id] = floating;
        System.Windows.Automation.AutomationProperties.SetName(floating, floating.Title + " floating panel");
        floating.PreviewKeyDown += DockDrag_PreviewKeyDown;
        floating.Closing += (_, e) =>
        {
            if (ownerClosing || !floatingPanels.TryGetValue(id, out var current) || current != floating) return;
            e.Cancel = true;
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!ownerClosing && floatingPanels.TryGetValue(id, out var current) && current == floating) RedockPanel(id);
            });
        };
        floating.Show();
    }
    internal void RedockPanel(string id)
    {
        dockLayout.Redock(id);
        var edge = id == "navigation" ? dockLayout.Navigation.Edge : dockLayout.Review.Edge;
        MoveDockPanel(id, edge);
    }

    private void DockDisplaySettingsChanged(object? sender, EventArgs e)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (ownerClosing || floatingPanels.Count == 0) return;
            var work = PanelWindowGeometry.WorkAreas();
            if (work.Count == 0) return;
            dockLayout.RecoverFloating(work);
            foreach (var (id, window) in floatingPanels)
                if (window.WindowState == WindowState.Normal) PanelWindowGeometry.Set(window, id == "navigation" ? dockLayout.Navigation : dockLayout.Review);
        });
    }

    private void RestoreDockLayout()
    {
        if (activeWorkspacePath is null) return;
        try { dockLayout = dockStore.Read(activeWorkspacePath); }
        catch (ArgumentException) { dockLayout = WorkspacePanelLayout.Default(); }
        var savedNavigationFloat = dockLayout.Navigation.IsFloating;
        var savedReviewFloat = dockLayout.Review.IsFloating;
        MoveDockPanel("navigation", dockLayout.Navigation.Edge);
        MoveDockPanel("review", dockLayout.Review.Edge);
        if (savedNavigationFloat) FloatDockPanelAt("navigation", null, activate: false);
        if (savedReviewFloat) FloatDockPanelAt("review", null, activate: false);
    }
}
