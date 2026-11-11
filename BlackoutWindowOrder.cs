namespace ScreenBlank;

internal sealed class BlackoutWindowOrder : IDisposable
{
    private readonly Control _dispatcher;
    private readonly Action _raiseWindows;
    private readonly NativeMethods.WinEventCallback _onWindowEvent;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private IntPtr _foregroundHook;
    private IntPtr _windowHook;
    private bool _running;
    private bool _raiseQueued;

    public BlackoutWindowOrder(Control dispatcher, Action raiseWindows)
    {
        _dispatcher = dispatcher;
        _raiseWindows = raiseWindows;
        _onWindowEvent = OnWindowEvent;
        _timer.Tick += (_, _) => RaiseWindows();
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        const uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
        _foregroundHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_FOREGROUND,
            NativeMethods.EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _onWindowEvent, 0, 0, flags);
        _windowHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_OBJECT_SHOW,
            NativeMethods.EVENT_OBJECT_REORDER, IntPtr.Zero, _onWindowEvent, 0, 0, flags);

        // A window can change its stacking order without sending one of the hooked events.
        _timer.Start();
    }

    public void Stop()
    {
        _running = false;
        _timer.Stop();
        if (_foregroundHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_foregroundHook);
        if (_windowHook != IntPtr.Zero) NativeMethods.UnhookWinEvent(_windowHook);
        _foregroundHook = IntPtr.Zero;
        _windowHook = IntPtr.Zero;
    }

    private void OnWindowEvent(IntPtr hook, uint eventType, IntPtr window,
        int objectId, int childId, uint eventThread, uint eventTime)
    {
        if (!_running || _raiseQueued || window == IntPtr.Zero || objectId != 0 || childId != 0) return;
        if (eventType != NativeMethods.EVENT_SYSTEM_FOREGROUND && eventType != NativeMethods.EVENT_OBJECT_SHOW &&
            eventType != NativeMethods.EVENT_OBJECT_REORDER) return;

        _raiseQueued = true;
        try
        {
            _dispatcher.BeginInvoke(() =>
            {
                _raiseQueued = false;
                RaiseWindows();
            });
        }
        catch (InvalidOperationException) { _raiseQueued = false; }
    }

    private void RaiseWindows()
    {
        if (_running) _raiseWindows();
    }

    public void Dispose()
    {
        Stop();
        _timer.Dispose();
    }
}
