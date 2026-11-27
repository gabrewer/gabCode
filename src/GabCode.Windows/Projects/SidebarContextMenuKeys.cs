using System.Windows.Controls;
using System.Windows.Input;

namespace GabCode.Windows.Projects;

internal static class SidebarContextMenuKeys
{
    internal static bool IsGesture(Key key, ModifierKeys modifiers) =>
        key == Key.Apps && modifiers == ModifierKeys.None || key == Key.F10 && modifiers == ModifierKeys.Shift;

    internal static void Open(Button button, KeyEventArgs e)
    {
        if (!IsGesture(e.Key, Keyboard.Modifiers) || button.ContextMenu is null) return;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
        e.Handled = true;
    }
}
