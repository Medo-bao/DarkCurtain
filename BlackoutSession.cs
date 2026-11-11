using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ScreenBlank;

internal sealed class BlackoutSession : IDisposable
{
    private readonly Form _owner;
    private readonly Action<CancellationToken> _applyBrightness;
    private readonly Action _restoreBrightness;
    private readonly Action _dismiss;
    private readonly Action<string> _reportFailure;
    private readonly BlackoutWindowOrder _windowOrder;
    private Dictionary<string, BlackoutWindow> _overlays = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _dimmingCancellation;
    private Task _dimming = Task.CompletedTask;
    private int _refreshPending;
    private bool _doubleClickToUnblank;
    private bool _magnificationInitialized;
    private bool _cursorHidden;

    public BlackoutSession(Form owner, Action<CancellationToken> applyBrightness, Action restoreBrightness,
        Action dismiss, Action<string> reportFailure)
    {
        _owner = owner;
        _applyBrightness = applyBrightness;
        _restoreBrightness = restoreBrightness;
        _dismiss = dismiss;
        _reportFailure = reportFailure;
        _windowOrder = new BlackoutWindowOrder(owner, ReassertTopmost);
    }

    public bool IsActive => _dimmingCancellation is not null;
    public Task Restoration { get; private set; } = Task.CompletedTask;

    public void Start(bool doubleClickToUnblank)
    {
        _doubleClickToUnblank = doubleClickToUnblank;
        try
        {
            RefreshWindows();
            _magnificationInitialized = NativeMethods.MagInitialize();
            if (_magnificationInitialized) _cursorHidden = NativeMethods.MagShowSystemCursor(false);
            NativeMethods.SetThreadExecutionState(
                NativeMethods.ES_CONTINUOUS | NativeMethods.ES_SYSTEM_REQUIRED | NativeMethods.ES_DISPLAY_REQUIRED);

            Task previousRestore = Restoration;
            _dimming = previousRestore;
            _dimmingCancellation = new CancellationTokenSource();
            _windowOrder.Start();
            CancellationToken token = _dimmingCancellation.Token;
            _dimming = Task.Run(async () =>
            {
                // Driver calls are serialized independently of the overlay's lifetime.
                try { await previousRestore.ConfigureAwait(false); }
                catch (Exception) { }
                token.ThrowIfCancellationRequested();
                _applyBrightness(token);
            });
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        _windowOrder.Stop();
        CancellationTokenSource? cancellation = _dimmingCancellation;
        _dimmingCancellation = null;
        if (cancellation is not null)
        {
            cancellation.Cancel();
            Task dimming = _dimming;
            Restoration = Task.Run(async () =>
            {
                // Let an in-flight driver call finish before restoring its original values.
                try { await dimming.ConfigureAwait(false); }
                catch (Exception) { }
                try { _restoreBrightness(); }
                finally { cancellation.Dispose(); }
            });
            _ = Restoration.ContinueWith(task => { _ = task.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }

        if (_cursorHidden)
        {
            NativeMethods.MagShowSystemCursor(true);
            _cursorHidden = false;
        }
        if (_magnificationInitialized)
        {
            NativeMethods.MagUninitialize();
            _magnificationInitialized = false;
        }

        if (_overlays.Count == 0) return;
        foreach (BlackoutWindow overlay in _overlays.Values) overlay.Dispose();
        _overlays.Clear();
        NativeMethods.SetThreadExecutionState(NativeMethods.ES_CONTINUOUS);
    }

    private void ReassertTopmost()
    {
        bool needsRefresh = false;
        foreach (BlackoutWindow overlay in _overlays.Values) needsRefresh |= !overlay.ReassertTopmost();
        if (needsRefresh) RequestLayoutRefresh();
    }

    public void RequestLayoutRefresh()
    {
        if (Interlocked.Exchange(ref _refreshPending, 1) != 0) return;
        try { _owner.BeginInvoke(RefreshAfterDisplayChange); }
        catch (InvalidOperationException) { Interlocked.Exchange(ref _refreshPending, 0); }
    }

    private void RefreshAfterDisplayChange()
    {
        Interlocked.Exchange(ref _refreshPending, 0);
        if (!IsActive) return;
        try { RefreshWindows(); }
        catch (Exception error) { Fail(error); }
    }

    private void RefreshWindows()
    {
        IntPtr previous = NativeMethods.SetThreadDpiAwarenessContext(NativeMethods.PerMonitorAwareV2);
        if (previous == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法设置黑幕的每屏 DPI 上下文。");
        try { SyncWindows(NativeMethods.GetBlackoutDisplays()); }
        finally { NativeMethods.SetThreadDpiAwarenessContext(previous); }
    }

    private void SyncWindows(IReadOnlyList<BlackoutDisplay> displays)
    {
        if (displays.Count == 0) throw new InvalidOperationException("未找到活动显示器。");
        Dictionary<string, BlackoutWindow> next = new(StringComparer.OrdinalIgnoreCase);
        List<BlackoutWindow> created = [];
        try
        {
            foreach (BlackoutDisplay display in displays)
            {
                if (!_overlays.TryGetValue(display.DeviceName, out BlackoutWindow? overlay) || overlay.Handle == IntPtr.Zero)
                {
                    overlay = new BlackoutWindow(display.Bounds, _doubleClickToUnblank, RequestDismiss, RequestLayoutRefresh);
                    created.Add(overlay);
                }
                next.Add(display.DeviceName, overlay);
            }

            foreach (BlackoutDisplay display in displays) next[display.DeviceName].Place(display.Bounds);
        }
        catch
        {
            foreach (BlackoutWindow overlay in created) overlay.Dispose();
            throw;
        }

        foreach ((string device, BlackoutWindow overlay) in _overlays)
            if (next.GetValueOrDefault(device) != overlay) overlay.Dispose();
        _overlays = next;
    }

    private void RequestDismiss()
    {
        CancellationTokenSource? session = _dimmingCancellation;
        if (session is null) return;
        _owner.BeginInvoke(() =>
        {
            if (_dimmingCancellation == session) _dismiss();
        });
    }

    private void Fail(Exception error)
    {
        Stop();
        _reportFailure(error.Message);
    }

    public void Dispose()
    {
        Stop();
        _windowOrder.Dispose();
    }
}
