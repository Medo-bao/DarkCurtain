using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ScreenBlank;

internal sealed class BlackoutWindow : NativeWindow, IDisposable
{
    private readonly bool _doubleClickToUnblank;
    private readonly Action _requestDismiss;
    private readonly Action _requestLayoutRefresh;
    private bool _dismissOnButtonUp;

    public BlackoutWindow(Rectangle bounds, bool doubleClickToUnblank, Action requestDismiss, Action requestLayoutRefresh)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentException("显示器的遮罩尺寸无效。", nameof(bounds));

        _doubleClickToUnblank = doubleClickToUnblank;
        _requestDismiss = requestDismiss;
        _requestLayoutRefresh = requestLayoutRefresh;

        int styles = NativeMethods.WS_EX_TOPMOST | NativeMethods.WS_EX_TOOLWINDOW |
            NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_LAYERED;
        if (!doubleClickToUnblank) styles |= NativeMethods.WS_EX_TRANSPARENT;

        CreateParams parameters = new()
        {
            Caption = "暗黑天幕 · 黑幕",
            ClassStyle = NativeMethods.CS_DBLCLKS,
            Style = NativeMethods.WS_POPUP,
            ExStyle = styles,
            X = bounds.X,
            Y = bounds.Y,
            Width = bounds.Width,
            Height = bounds.Height
        };
        try
        {
            CreateHandle(parameters);
            NativeMethods.ConfigureBlackoutWindow(Handle);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Place(Rectangle bounds)
    {
        if (!NativeMethods.SetWindowPos(Handle, new IntPtr(NativeMethods.HWND_TOPMOST), bounds.X, bounds.Y,
            bounds.Width, bounds.Height, NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法显示或调整黑幕窗口。");
    }

    public bool ReassertTopmost() => Handle != IntPtr.Zero &&
        NativeMethods.SetWindowPos(Handle, new IntPtr(NativeMethods.HWND_TOPMOST), 0, 0, 0, 0,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_SHOWWINDOW);

    protected override void WndProc(ref Message message)
    {
        switch (message.Msg)
        {
            case NativeMethods.WM_PAINT:
                NativeMethods.PaintBlackoutWindow(message.HWnd);
                message.Result = IntPtr.Zero;
                return;
            case NativeMethods.WM_ERASEBKGND:
                message.Result = new IntPtr(1);
                return;
            case NativeMethods.WM_DISPLAYCHANGE:
            case NativeMethods.WM_DPICHANGED:
                _requestLayoutRefresh();
                break;
            case NativeMethods.WM_LBUTTONDOWN:
            case NativeMethods.WM_CANCELMODE:
            case NativeMethods.WM_CAPTURECHANGED:
                _dismissOnButtonUp = false;
                break;
            case NativeMethods.WM_LBUTTONDBLCLK when _doubleClickToUnblank:
                _dismissOnButtonUp = true;
                message.Result = IntPtr.Zero;
                return;
            case NativeMethods.WM_LBUTTONUP when _dismissOnButtonUp:
                _dismissOnButtonUp = false;
                _requestDismiss();
                message.Result = IntPtr.Zero;
                return;
        }

        base.WndProc(ref message);
    }

    public void Dispose()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
    }
}
