using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using GabCode.Windows.Projects;

namespace GabCode.Windows;

public partial class MainWindow
{
    private string? draggingPanel;
    private Point dragStart;
    private bool dragStarted;

    private void DockHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string id } header || !header.CaptureMouse()) return;
        draggingPanel = id;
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
        if (e.Key != Key.Escape || draggingPanel is null) return;
        CancelDockDrag();
        e.Handled = true;
    }

    private void CancelDockDrag()
    {
        if (draggingPanel is null) return;
        draggingPanel = null;
        dragStarted = false;
        DockPreviewText.Visibility = Visibility.Collapsed;
        Mouse.Capture(null);
    }

    private void ResetDockLayout_Click(object sender, RoutedEventArgs e)
    {
        if (project is null) return;
        dockLayout.Reset();
        MoveDockPanel("navigation", PanelEdge.Left);
        MoveDockPanel("review", PanelEdge.Right);
    }
    private void DockPanelCommand_Click(object sender, RoutedEventArgs e)
    {
        if (project is null || sender is not MenuItem { Tag: string tag }) return;
        var parts = tag.Split(':');
        if (parts.Length != 2) return;
        if (parts[1] == "float") FloatDockPanel(parts[0]);
        else if (parts[1] is "increase" or "decrease") ResizeDockPanel(parts[0], parts[1] == "increase" ? 25 : -25);
        else MoveDockPanel(parts[0], parts[1] switch { "left" => PanelEdge.Left, "right" => PanelEdge.Right, "bottom" => PanelEdge.Bottom, _ => throw new ArgumentException("Invalid dock edge.") });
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
        Grid.SetColumn(left, 0); Grid.SetColumn(right, 4); Grid.SetColumnSpan(bottom, 5); Grid.SetRow(bottom, 1);
        left.SizeChanged += (_, _) => { if (left.Children.Count != 0 && left.ActualWidth >= 190) { if (dockLayout.Navigation.Edge == PanelEdge.Left && !dockLayout.Navigation.IsFloating) dockLayout.Navigation.Size = left.ActualWidth; else if (dockLayout.Review.Edge == PanelEdge.Left && !dockLayout.Review.IsFloating) dockLayout.Review.Size = left.ActualWidth; } };
        right.SizeChanged += (_, _) => { if (right.Children.Count != 0 && right.ActualWidth >= 230) { if (dockLayout.Review.Edge == PanelEdge.Right && !dockLayout.Review.IsFloating) dockLayout.Review.Size = right.ActualWidth; else if (dockLayout.Navigation.Edge == PanelEdge.Right && !dockLayout.Navigation.IsFloating) dockLayout.Navigation.Size = right.ActualWidth; } };
        TerminalWorkspace.Children.Add(left); TerminalWorkspace.Children.Add(right); TerminalWorkspace.Children.Add(bottom);
        left.Children.Add(WorktreeSidebar); right.Children.Add(ReviewPanelBorder);
        TerminalWorkspace.SizeChanged += (_, _) => UpdateDockHostVisibility();
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += DockDisplaySettingsChanged;
        UpdateDockHostVisibility();
    }

    private FrameworkElement DockView(string id) => id switch { "navigation" => WorktreeSidebar, "review" => ReviewPanelBorder, _ => throw new ArgumentException("Unknown panel", nameof(id)) };
    internal void MoveDockPanel(string id, PanelEdge edge)
    {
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
        UpdateDockHostVisibility();
    }
    private void ResizeDockPanel(string id, double delta)
    {
        EnsureDockHosts();
        var panel = id == "navigation" ? dockLayout.Navigation : id == "review" ? dockLayout.Review : throw new ArgumentException("Unknown panel.", nameof(id));
        panel.Size = Math.Clamp(panel.Size + delta, 190, 430);
        if (panel.IsFloating && floatingPanels.TryGetValue(id, out var window)) window.Width = Math.Max(window.MinWidth, Math.Min(window.Width + delta, SystemParameters.WorkArea.Width));
        else UpdateDockHostVisibility();
    }
    private void UpdateDockHostVisibility()
    {
        var left = DockHost(PanelEdge.Left)!;
        var right = DockHost(PanelEdge.Right)!;
        var bottom = DockHost(PanelEdge.Bottom)!;
        bottom.Visibility = bottom.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        var height = TerminalWorkspace.ActualHeight > 0 ? TerminalWorkspace.ActualHeight : MinHeight - 70;
        var bottomSize = Math.Clamp(dockLayout.Navigation.Edge == PanelEdge.Bottom && !dockLayout.Navigation.IsFloating ? dockLayout.Navigation.Size : dockLayout.Review.Size, 140, Math.Clamp(height - 370, 140, 430));
        ((FrameworkElement)bottom).Height = bottomSize;
        DockMainTerminalRow.MinHeight = bottom.Children.Count > 0 ? 175 : 250;
        DockLowerTerminalRow.MinHeight = bottom.Children.Count > 0 ? 135 : 190;
        TerminalWorkspace.ColumnDefinitions[0].MinWidth = left.Children.Count == 0 ? 0 : 190;
        var available = Math.Max(500, (TerminalWorkspace.ActualWidth > 0 ? TerminalWorkspace.ActualWidth : MinWidth) - 510);
        var leftSize = left.Children.Count == 0 ? 0 : Math.Clamp(dockLayout.Navigation.Edge == PanelEdge.Left && !dockLayout.Navigation.IsFloating ? dockLayout.Navigation.Size : dockLayout.Review.Size, 190, Math.Min(350, available - (right.Children.Count == 0 ? 0 : 230)));
        TerminalWorkspace.ColumnDefinitions[0].Width = new GridLength(leftSize);
        TerminalWorkspace.ColumnDefinitions[1].Width = new GridLength(left.Children.Count == 0 ? 0 : 5);
        TerminalWorkspace.ColumnDefinitions[4].MinWidth = right.Children.Count == 0 ? 0 : 230;
        TerminalWorkspace.ColumnDefinitions[4].Width = right.Children.Count == 0 ? new GridLength(0) : new GridLength(Math.Clamp(dockLayout.Review.Edge == PanelEdge.Right && !dockLayout.Review.IsFloating ? dockLayout.Review.Size : dockLayout.Navigation.Size, 230, Math.Min(430, available - leftSize)));
        TerminalWorkspace.ColumnDefinitions[3].Width = new GridLength(right.Children.Count == 0 ? 0 : 5);
    }
    internal void FloatDockPanel(string id) => FloatDockPanelAt(id, null);

    private void FloatDockPanelAt(string id, Point? screen)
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
        UpdateDockHostVisibility();
        dockLayout.Float(id);
        var panel = id == "navigation" ? dockLayout.Navigation : dockLayout.Review;
        if (screen is { } drop) { panel.Left = drop.X - 24; panel.Top = drop.Y - 20; }
        var work = PanelWindowGeometry.WorkAreas();
        if (work.Count != 0) dockLayout.RecoverFloating(work);
        var floating = new Window
        {
            Owner = this, Title = id == "navigation" ? "Worktrees" : "Review", ShowInTaskbar = false,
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
        dockLayout = dockStore.Read(activeWorkspacePath);
        var savedNavigationFloat = dockLayout.Navigation.IsFloating;
        var savedReviewFloat = dockLayout.Review.IsFloating;
        MoveDockPanel("navigation", dockLayout.Navigation.Edge);
        MoveDockPanel("review", dockLayout.Review.Edge);
        if (savedNavigationFloat) FloatDockPanel("navigation");
        if (savedReviewFloat) FloatDockPanel("review");
    }
}
