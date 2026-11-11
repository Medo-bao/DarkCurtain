namespace ScreenBlank;

internal sealed class BlackoutWindowOrder : IDisposable
{
    private readonly Control _dispatcher;
    private readonly Action _raiseWindows;
    private readonly NativeMethods.WinEventCallback _onWindowEvent;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly List<IntPtr> _hooks = [];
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

        Watch(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND);
        Watch(NativeMethods.EVENT_OBJECT_SHOW, NativeMethods.EVENT_OBJECT_REORDER);
        Watch(NativeMethods.EVENT_OBJECT_UNCLOAKED, NativeMethods.EVENT_OBJECT_UNCLOAKED);

        // A window can change its stacking order without sending one of the hooked events.
        _timer.Start();
    }

    public void Stop()
    {
        _running = false;
        _timer.Stop();
        foreach (IntPtr hook in _hooks) NativeMethods.UnhookWinEvent(hook);
        _hooks.Clear();
    }

    private void Watch(uint firstEvent, uint lastEvent)
    {
        const uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
        IntPtr hook = NativeMethods.SetWinEventHook(firstEvent, lastEvent, IntPtr.Zero, _onWindowEvent, 0, 0, flags);
        if (hook != IntPtr.Zero) _hooks.Add(hook);
    }

    private void OnWindowEvent(IntPtr hook, uint eventType, IntPtr window,
        int objectId, int childId, uint eventThread, uint eventTime)
    {
        if (!_running || _raiseQueued || window == IntPtr.Zero || objectId != 0 || childId != 0) return;
        if (eventType is not (NativeMethods.EVENT_SYSTEM_FOREGROUND or NativeMethods.EVENT_OBJECT_SHOW or
            NativeMethods.EVENT_OBJECT_REORDER or NativeMethods.EVENT_OBJECT_UNCLOAKED)) return;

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
