using System.Windows.Controls;
using System.Windows.Input;

namespace GabCode.Windows.Projects;

internal static class SidebarContextMenuKeys
{
    internal static bool IsGesture(Key key, ModifierKeys modifiers) =>
        key == Key.Apps && modifiers == ModifierKeys.None || key == Key.F10 && modifiers == ModifierKeys.Shift;

    internal static void Open(Button button, KeyEventArgs e)
    {
        if (IsGesture(e.Key, Keyboard.Modifiers) && Open(button)) e.Handled = true;
    }

    internal static bool Open(Button button)
    {
        if (button.ContextMenu is not { } menu || !button.IsEnabled) return false;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
        return true;
    }
}
