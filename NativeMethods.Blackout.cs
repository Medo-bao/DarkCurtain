using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ScreenBlank;

internal readonly record struct BlackoutDisplay(string DeviceName, Rectangle Bounds);

internal static partial class NativeMethods
{
    internal const int WM_DISPLAYCHANGE = 0x007E;
    internal const int WM_DPICHANGED = 0x02E0;
    internal const int WM_PAINT = 0x000F;
    internal const int WM_ERASEBKGND = 0x0014;
    internal const int WM_CANCELMODE = 0x001F;
    internal const int WM_LBUTTONDOWN = 0x0201;
    internal const int WM_LBUTTONUP = 0x0202;
    internal const int WM_LBUTTONDBLCLK = 0x0203;
    internal const int WM_CAPTURECHANGED = 0x0215;
    internal const int CS_DBLCLKS = 0x0008;
    internal const int WS_POPUP = unchecked((int)0x80000000);
    internal const int WS_EX_TOPMOST = 0x00000008;
    internal const int WS_EX_TOOLWINDOW = 0x00000080;
    internal const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    internal const uint EVENT_OBJECT_SHOW = 0x8002;
    internal const uint EVENT_OBJECT_REORDER = 0x8004;
    internal const uint EVENT_OBJECT_UNCLOAKED = 0x8018;
    internal const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    internal const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    internal static readonly IntPtr PerMonitorAwareV2 = new(-4);
    private const int BLACK_BRUSH = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor;
        public Rect WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr Hdc;
        public int Erase;
        public Rect PaintRectangle;
        public int Restore;
        public int IncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] Reserved;
    }

    private delegate bool MonitorCallback(IntPtr monitor, IntPtr hdc, IntPtr bounds, IntPtr data);
    internal delegate void WinEventCallback(IntPtr hook, uint eventType, IntPtr window,
        int objectId, int childId, uint eventThread, uint eventTime);

    [DllImport("user32.dll")]
    internal static extern IntPtr SetWinEventHook(uint firstEvent, uint lastEvent, IntPtr module,
        WinEventCallback callback, uint process, uint thread, uint flags);

    [DllImport("user32.dll")]
    internal static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr window, out PaintStruct paint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr window, in PaintStruct paint);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, in Rect rectangle, IntPtr brush);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    [DllImport("Magnification.dll")]
    internal static extern bool MagInitialize();

    [DllImport("Magnification.dll")]
    internal static extern bool MagShowSystemCursor(bool show);

    [DllImport("Magnification.dll")]
    internal static extern bool MagUninitialize();

    internal static IReadOnlyList<BlackoutDisplay> GetBlackoutDisplays()
    {
        List<BlackoutDisplay> displays = [];
        int error = 0;
        uint infoSize = (uint)Marshal.SizeOf<MonitorInfo>();
        bool completed = EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            MonitorInfo info = new() { Size = infoSize, DeviceName = string.Empty };
            if (!GetMonitorInfo(monitor, ref info))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            Rect rect = info.Monitor;
            displays.Add(new BlackoutDisplay(info.DeviceName, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom)));
            return true;
        }, IntPtr.Zero);

        if (!completed)
            throw new Win32Exception(error != 0 ? error : Marshal.GetLastWin32Error(), "无法读取当前显示器布局。");
        return displays;
    }

    internal static void PaintBlackoutWindow(IntPtr window)
    {
        IntPtr hdc = BeginPaint(window, out PaintStruct paint);
        if (hdc == IntPtr.Zero) return;
        try { FillRect(hdc, in paint.PaintRectangle, GetStockObject(BLACK_BRUSH)); }
        finally { EndPaint(window, in paint); }
    }
}
