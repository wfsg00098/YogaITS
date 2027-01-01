using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace YogaITS.Tray.Services.Touch;

// Fn keys can change the Windows preference without changing the PnP tree.
internal sealed class TouchpadWatcher : IDisposable
{
    private readonly AutoResetEvent _signal = new(false);
    private readonly Action _refresh;
    private readonly RegistryKey? _key;
    private RegisteredWaitHandle? _wait;

    public TouchpadWatcher(Action refresh)
    {
        _refresh = refresh;
        try
        {
            _key = Registry.CurrentUser.OpenSubKey(PrecisionTouchpad.StatusKey);
            if (_key is null || !Arm()) return;
            _wait = ThreadPool.RegisterWaitForSingleObject(_signal, OnChange, null, Timeout.Infinite, false);
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex.Message); }
    }

    private bool Arm() => RegNotifyChangeKeyValue(_key!.Handle, false,
        0x10000004, _signal.SafeWaitHandle, true) == 0; // THREAD_AGNOSTIC | LAST_SET

    private void OnChange(object? state, bool timedOut)
    {
        lock (_signal)
        {
            if (_wait is null) return;
            Arm();
            _refresh();
        }
    }

    public void Dispose()
    {
        lock (_signal)
        {
            _wait?.Unregister(null);
            _wait = null;
            _key?.Dispose();
            _signal.Dispose();
        }
    }

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, uint filter,
        SafeWaitHandle signal, bool asynchronous);
}
