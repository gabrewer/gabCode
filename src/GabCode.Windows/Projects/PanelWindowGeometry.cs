using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace GabCode.Windows.Projects;

/// <summary>Floating rectangles and display work areas share physical screen coordinates, including negative origins.</summary>
internal static class PanelWindowGeometry
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint bounds, nint data);

    internal static IReadOnlyList<(double Left, double Top, double Width, double Height)> WorkAreas()
    {
        var areas = new List<(double, double, double, double)>();
        _ = EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info) && info.Work.Right - info.Work.Left >= 100 && info.Work.Bottom - info.Work.Top >= 100)
            {
                var tuple = ((double)info.Work.Left, (double)info.Work.Top, (double)(info.Work.Right - info.Work.Left), (double)(info.Work.Bottom - info.Work.Top));
                if ((info.Flags & 1) != 0) areas.Insert(0, tuple);
                else areas.Add(tuple);
            }
            return true;
        }, 0);
        return areas;
    }

    internal static double? ClientWidth(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !GetClientRect(handle, out var rect) || rect.Right <= rect.Left) return null;
        return (rect.Right - rect.Left) / System.Windows.Media.VisualTreeHelper.GetDpi(window).DpiScaleX;
    }

    internal static void Set(Window window, PanelLayout state)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return;
        // No z-order or activation change during restore or monitor recovery.
        _ = SetWindowPos(handle, 0, (int)state.Left, (int)state.Top, (int)state.Width, (int)state.Height, 0x0014);
    }

    internal static void Capture(Window window, PanelLayout state)
    {
        if (window.WindowState != WindowState.Normal) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0 || !GetWindowRect(handle, out var rect) || rect.Right - rect.Left < 100 || rect.Bottom - rect.Top < 100) return;
        state.Left = rect.Left;
        state.Top = rect.Top;
        state.Width = rect.Right - rect.Left;
        state.Height = rect.Bottom - rect.Top;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint dc, nint clippingRect, MonitorCallback callback, nint data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out NativeRect rect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint window, out NativeRect rect);
}
