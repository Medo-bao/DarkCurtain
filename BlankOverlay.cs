namespace ScreenBlank;

internal sealed class BlankOverlay : Form
{
    public event Action? DoubleClicked;
    private readonly bool _doubleClickToUnblank;
    private DateTime _lastLeftDown = DateTime.MinValue;
    private Point _lastLeftDownLocation;
    private Cursor? _ownedCursor;

    public BlankOverlay(Rectangle bounds, bool doubleClickToUnblank = false)
    {
        _doubleClickToUnblank = doubleClickToUnblank;
        BackColor = Color.Black;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Bounds = bounds;
        TopMost = true;
        _ownedCursor = BlankCursor.Create();
        Cursor = _ownedCursor;
        if (doubleClickToUnblank) MouseDown += BlankOverlay_MouseDown;
    }

    public void Prepare(Form owner)
    {
        Owner = owner;
        NativeMethods.ConfigureBlackoutWindow(Handle);
    }

    private void BlankOverlay_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        bool withinTime = (DateTime.Now - _lastLeftDown).TotalMilliseconds <= SystemInformation.DoubleClickTime;
        bool withinDistance = Math.Abs(e.Location.X - _lastLeftDownLocation.X) <= SystemInformation.DoubleClickSize.Width
            && Math.Abs(e.Location.Y - _lastLeftDownLocation.Y) <= SystemInformation.DoubleClickSize.Height;

        _lastLeftDown = DateTime.Now;
        _lastLeftDownLocation = e.Location;

        if (withinTime && withinDistance)
        {
            DoubleClicked?.Invoke();
        }
    }

    protected override bool ShowWithoutActivation => true;

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && _ownedCursor is { } cursor)
        {
            _ownedCursor = null;
            IntPtr handle = cursor.Handle;
            cursor.Dispose();
            NativeMethods.DestroyCursor(handle);
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_LAYERED;
            if (!_doubleClickToUnblank) cp.ExStyle |= NativeMethods.WS_EX_TRANSPARENT;
            return cp;
        }
    }
}
