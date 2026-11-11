using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Management;

namespace ScreenBlank;

internal sealed class GammaDim
{
    private const byte DimmedBrightness = 1;
    private readonly List<DisplayRamp> _displays = [];
    private readonly Dictionary<string, byte> _originalBrightness = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IReadOnlyDictionary<string, byte>> _readBrightness;
    private readonly Action<IReadOnlyDictionary<string, byte>, Dictionary<string, byte>, CancellationToken> _dimBacklight;
    private readonly Action<Dictionary<string, byte>> _restoreBacklight;
    private bool _dimmed;

    public GammaDim(Func<IReadOnlyDictionary<string, byte>>? readBrightness = null,
        Action<IReadOnlyDictionary<string, byte>, Dictionary<string, byte>, CancellationToken>? dimBacklight = null,
        Action<Dictionary<string, byte>>? restoreBacklight = null)
    {
        _readBrightness = readBrightness ?? ReadBrightness;
        _dimBacklight = dimBacklight ?? DimBrightness;
        _restoreBacklight = restoreBacklight ?? RestoreBrightness;
    }

    public void Apply(CancellationToken cancellationToken = default)
    {
        // Keep a failed restoration's original values until it has actually completed.
        if (_dimmed) Restore();
        EnumerateDisplays();
        if (_displays.Count == 0)
        {
            return;
        }

        foreach (DisplayRamp display in _displays)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (display.SaveOriginal())
            {
                cancellationToken.ThrowIfCancellationRequested();
                _dimmed = true;
                display.ApplyDark();
            }
        }
        CaptureAndDimBacklight(cancellationToken);
    }

    public void Restore()
    {
        if (!_dimmed)
        {
            return;
        }

        foreach (DisplayRamp display in _displays)
        {
            display.RestoreOriginal();
        }
        _displays.Clear();
        if (_originalBrightness.Count > 0) _restoreBacklight(_originalBrightness);
        _originalBrightness.Clear();
        _dimmed = false;
    }

    internal void CaptureAndDimBacklight(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyDictionary<string, byte> captured;
        try { captured = _readBrightness(); }
        catch (OperationCanceledException) { throw; }
        catch { return; }
        // Never dim a backlight whose original brightness could not be saved.
        if (captured.Count == 0) return;
        cancellationToken.ThrowIfCancellationRequested();
        try { _dimBacklight(captured, _originalBrightness, cancellationToken); }
        finally { _dimmed |= _originalBrightness.Count > 0; }
    }

    private static IReadOnlyDictionary<string, byte> ReadBrightness()
    {
        Dictionary<string, byte> values = new(StringComparer.OrdinalIgnoreCase);
        foreach (ManagementObject monitor in QueryMonitors("SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness WHERE Active = TRUE"))
        {
            if (monitor["InstanceName"] is string { Length: > 0 } name && monitor["CurrentBrightness"] is byte brightness)
                values[name] = brightness;
        }
        return values;
    }

    private static void DimBrightness(IReadOnlyDictionary<string, byte> captured, Dictionary<string, byte> pendingRestore,
        CancellationToken cancellationToken)
    {
        try
        {
            foreach (ManagementObject monitor in QueryMonitors("SELECT * FROM WmiMonitorBrightnessMethods WHERE Active = TRUE"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (monitor["InstanceName"] is not string name || !captured.TryGetValue(name, out byte original) || original == DimmedBrightness)
                    continue;

                using ManagementBaseObject? parameters = monitor.GetMethodParameters("WmiSetBrightness");
                if (parameters is null) continue;

                cancellationToken.ThrowIfCancellationRequested();
                // A provider can lose the reply after the driver has received the write.
                pendingRestore[name] = original;
                if (SetBrightness(monitor, parameters, DimmedBrightness) is > 0) pendingRestore.Remove(name);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { }
    }

    private static void RestoreBrightness(Dictionary<string, byte> pendingRestore)
    {
        Exception? failure = null;
        bool waitForReadback = false;
        try
        {
            foreach (ManagementObject monitor in QueryMonitors("SELECT * FROM WmiMonitorBrightnessMethods"))
            {
                if (monitor["InstanceName"] is not string name || !pendingRestore.TryGetValue(name, out byte original))
                    continue;
                try
                {
                    using ManagementBaseObject? parameters = monitor.GetMethodParameters("WmiSetBrightness");
                    if (parameters is null) continue;
                    uint? status = SetBrightness(monitor, parameters, original);
                    waitForReadback |= status is null;
                    if (status != 0) continue;
                    pendingRestore.Remove(name);
                    if (pendingRestore.Count == 0) return;
                }
                catch (Exception error) when (error is ManagementException or COMException or UnauthorizedAccessException)
                {
                    failure ??= error;
                }
            }
        }
        catch (Exception error) when (error is ManagementException or COMException or UnauthorizedAccessException)
        {
            failure ??= error;
        }

        // A driver can return before the new brightness is visible to WMI.
        try
        {
            Stopwatch readback = Stopwatch.StartNew();
            while (pendingRestore.Count > 0)
            {
                foreach ((string name, byte current) in ReadBrightness())
                    if (pendingRestore.TryGetValue(name, out byte original) && current == original)
                        pendingRestore.Remove(name);

                if (pendingRestore.Count == 0 || !waitForReadback || readback.ElapsedMilliseconds >= 1000) break;
                Thread.Sleep(100);
            }
        }
        catch (Exception error) when (error is ManagementException or COMException or UnauthorizedAccessException)
        {
            failure ??= error;
        }

        if (pendingRestore.Count > 0) throw new InvalidOperationException("未能恢复已调暗显示器的亮度。", failure);
    }

    private static IEnumerable<ManagementObject> QueryMonitors(string query)
    {
        using ManagementObjectSearcher searcher = new(new ManagementScope(@"\\.\root\wmi"), new WqlObjectQuery(query));
        using ManagementObjectCollection monitors = searcher.Get();
        foreach (ManagementObject monitor in monitors)
        {
            using (monitor) yield return monitor;
        }
    }

    private static uint? SetBrightness(ManagementObject monitor, ManagementBaseObject parameters, byte level)
    {
        parameters["Brightness"] = level;
        parameters["Timeout"] = 1u;
        using ManagementBaseObject? result = monitor.InvokeMethod("WmiSetBrightness", parameters, null);
        return result?["ReturnValue"] is uint status ? status : null;
    }

    private void EnumerateDisplays()
    {
        _displays.Clear();
        for (uint index = 0; ; index++)
        {
            NativeMethods.DISPLAY_DEVICE device = new() { cb = (uint)Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
            if (!NativeMethods.EnumDisplayDevices(null, index, ref device, 0))
            {
                break;
            }

            if (device.StateFlags.HasFlag(NativeMethods.DisplayDeviceStateFlags.AttachedToDesktop))
            {
                _displays.Add(new DisplayRamp(device.DeviceName));
            }
        }
    }
}

internal sealed class DisplayRamp
{
    private const ushort DarkValue = 2;
    private readonly string _deviceName;
    private readonly ushort[] _original = new ushort[3 * 256];
    private bool _originalCaptured;

    public DisplayRamp(string deviceName)
    {
        _deviceName = deviceName;
    }

    public bool SaveOriginal()
    {
        using DisplayContext context = new(_deviceName);
        if (!context.IsValid)
        {
            return false;
        }

        bool ok = NativeMethods.GetDeviceGammaRamp(context.Handle, _original);
        _originalCaptured = ok;
        return ok;
    }

    public void ApplyDark()
    {
        using DisplayContext context = new(_deviceName);
        if (!context.IsValid)
        {
            return;
        }

        ushort[] dark = new ushort[3 * 256];
        for (int i = 0; i < dark.Length; i++)
        {
            dark[i] = DarkValue;
        }
        SetRamp(context.Handle, dark);
    }

    public void RestoreOriginal()
    {
        if (!_originalCaptured)
        {
            return;
        }

        using DisplayContext context = new(_deviceName);
        if (!context.IsValid)
        {
            return;
        }

        SetRamp(context.Handle, _original);
    }

    private void SetRamp(IntPtr hdc, ushort[] ramp)
    {
        GCHandle handle = GCHandle.Alloc(ramp, GCHandleType.Pinned);
        try
        {
            _ = NativeMethods.SetDeviceGammaRamp(hdc, handle.AddrOfPinnedObject());
        }
        finally
        {
            handle.Free();
        }
    }
}

internal sealed class DisplayContext : IDisposable
{
    private readonly IntPtr _hdc;

    public DisplayContext(string deviceName)
    {
        _hdc = NativeMethods.CreateDC(deviceName, deviceName, null, IntPtr.Zero);
    }

    public IntPtr Handle => _hdc;
    public bool IsValid => _hdc != IntPtr.Zero;

    public void Dispose()
    {
        if (_hdc != IntPtr.Zero)
        {
            _ = NativeMethods.DeleteDC(_hdc);
        }
    }
}
