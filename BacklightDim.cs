using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Management;

namespace ScreenBlank;

internal sealed class BacklightDim
{
    private const byte DimmedBrightness = 1;
    private readonly Dictionary<string, byte> _originalBrightness = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<IReadOnlyDictionary<string, byte>> _readBrightness;
    private readonly Action<IReadOnlyDictionary<string, byte>, Dictionary<string, byte>, CancellationToken> _dimBacklight;
    private readonly Action<Dictionary<string, byte>> _restoreBacklight;

    public BacklightDim(Func<IReadOnlyDictionary<string, byte>>? readBrightness = null,
        Action<IReadOnlyDictionary<string, byte>, Dictionary<string, byte>, CancellationToken>? dimBacklight = null,
        Action<Dictionary<string, byte>>? restoreBacklight = null)
    {
        _readBrightness = readBrightness ?? ReadBrightness;
        _dimBacklight = dimBacklight ?? DimBrightness;
        _restoreBacklight = restoreBacklight ?? RestoreBrightness;
    }

    public void Apply(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // An unavailable panel keeps its original value while the other panels can still dim.
        try { Restore(); }
        catch (InvalidOperationException) { }

        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyDictionary<string, byte> captured;
        try { captured = _readBrightness(); }
        catch (OperationCanceledException) { throw; }
        catch { return; }
        if (_originalBrightness.Count > 0)
        {
            captured = captured.Where(panel => !_originalBrightness.ContainsKey(panel.Key))
                .ToDictionary(panel => panel.Key, panel => panel.Value, StringComparer.OrdinalIgnoreCase);
        }
        if (captured.Count == 0) return;
        cancellationToken.ThrowIfCancellationRequested();
        _dimBacklight(captured, _originalBrightness, cancellationToken);
    }

    public void Restore()
    {
        if (_originalBrightness.Count == 0) return;
        _restoreBacklight(_originalBrightness);
        _originalBrightness.Clear();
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
                try
                {
                    if (monitor["InstanceName"] is not string name || !captured.TryGetValue(name, out byte original) || original == DimmedBrightness)
                        continue;

                    using ManagementBaseObject? parameters = monitor.GetMethodParameters("WmiSetBrightness");
                    if (parameters is null) continue;

                    cancellationToken.ThrowIfCancellationRequested();
                    // A provider can lose the reply after the driver has received the write.
                    pendingRestore[name] = original;
                    if (SetBrightness(monitor, parameters, DimmedBrightness) is > 0) pendingRestore.Remove(name);
                }
                catch (Exception error) when (error is ManagementException or COMException or UnauthorizedAccessException) { }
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
}
