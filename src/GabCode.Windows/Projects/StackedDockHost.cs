using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GabCode.Windows.Projects;

/// <summary>Two side panels share height without changing the width of their dock edge.</summary>
internal sealed class StackedDockHost : Grid
{
    private const double DividerHeight = 6;
    private const double MinimumPanelHeight = 72;
    private readonly GridSplitter divider;
    private readonly RowDefinition upper = new();
    private readonly RowDefinition lower = new();
    private readonly RowDefinition space = new();
    private bool navigationOnTop;
    private double navigationRatio;

    internal StackedDockHost(string name, string dividerName)
    {
        Name = name;
        ClipToBounds = true;
        RowDefinitions.Add(upper);
        RowDefinitions.Add(space);
        RowDefinitions.Add(lower);

        divider = new GridSplitter
        {
            Name = dividerName,
            Height = DividerHeight,
            ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.SizeNS,
            ShowsPreview = true,
            Visibility = Visibility.Collapsed,
        };
        divider.SetResourceReference(BackgroundProperty, SystemColors.ControlDarkBrushKey);
        AutomationProperties.SetName(divider, "Resize stacked panels");
        AutomationProperties.SetHelpText(divider, "Drag or use Up and Down to adjust the height of both panels.");
        SetRow(divider, 1);
        Children.Add(divider);
        divider.DragCompleted += (_, e) =>
        {
            // GridSplitter applies its preview even when Thumb reports lost capture.
            if (e.Canceled && divider.Visibility == Visibility.Visible) ApplyRatio();
        };

        // The native mouse, keyboard, and UI Automation paths all set star lengths.
        // Unlike actual height, those lengths don't change when the window resizes.
        LayoutUpdated += (_, _) => RememberDividerPosition();
    }

    internal GridSplitter Divider => divider;
    internal event Action<double>? NavigationRatioChanged;

    internal bool OwnsDivider(DependencyObject element) =>
        ReferenceEquals(element, divider) || (element is Visual visual && divider.IsAncestorOf(visual));

    internal void ArrangePanels(FrameworkElement navigation, double ratio)
    {
        var panels = Children.OfType<FrameworkElement>()
            .Where(child => child != divider && child.Visibility == Visibility.Visible).ToArray();
        var split = panels.Length == 2;
        navigationRatio = ratio;
        navigationOnTop = split && ReferenceEquals(panels[0], navigation);
        divider.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        space.Height = new GridLength(split ? DividerHeight : 0);
        upper.MinHeight = lower.MinHeight = split ? MinimumPanelHeight : 0;
        if (split) ApplyRatio();
        else
        {
            upper.Height = new GridLength(1, GridUnitType.Star);
            lower.Height = new GridLength(0);
        }
        for (var i = 0; i < panels.Length; i++)
        {
            SetRow(panels[i], i == 0 ? 0 : 2);
            SetRowSpan(panels[i], split ? 1 : 3);
        }
    }

    private void ApplyRatio()
    {
        var topShare = navigationOnTop ? navigationRatio : 1 - navigationRatio;
        upper.Height = new GridLength(topShare, GridUnitType.Star);
        lower.Height = new GridLength(1 - topShare, GridUnitType.Star);
    }

    private void RememberDividerPosition()
    {
        if (!divider.IsVisible || divider.IsDragging) return;
        var total = upper.Height.Value + lower.Height.Value;
        if (total <= 0 || !upper.Height.IsStar || !lower.Height.IsStar) return;
        var ratio = (navigationOnTop ? upper.Height.Value : lower.Height.Value) / total;
        if (Math.Abs(ratio - navigationRatio) < 0.000001) return;
        navigationRatio = ratio;
        NavigationRatioChanged?.Invoke(ratio);
    }
}
