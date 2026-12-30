using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FastAsk.Services;

/// <summary>Registers the global Ctrl + &lt; hotkey using Win32 RegisterHotKey via CsWin32.</summary>
internal sealed class GlobalHotkeyService : IDisposable
{
    const bool IsLogEnabled = true;
    const int HotkeyId = 0x4641; // "FA"

    HwndSource? _source;
    bool _registered;

    /// <summary>Raised on the UI thread when the global hotkey is pressed.</summary>
    public event Action? HotkeyPressed;

    /// <summary>Gets whether the global hotkey is currently registered with Windows.</summary>
    public bool IsRegistered => _registered;

    /// <summary>Creates a hidden message window and registers Ctrl + &lt; (VK_OEM_102).</summary>
    /// <param name="virtualKey">Virtual key code to register. Defaults to VK_OEM_102 (&lt; on Turkish Q).</param>
    /// <returns>True when registration succeeded; false if another application owns the hotkey.</returns>
    public bool Register(int virtualKey = DefaultHotkeyVirtualKeyOem102)
    {
        Unregister();

        var parameters = new HwndSourceParameters("FastAskHotkeySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);

        var hwnd = new HWND(_source.Handle);
        var modifiers = HOT_KEY_MODIFIERS.MOD_CONTROL | HOT_KEY_MODIFIERS.MOD_NOREPEAT;
        _registered = PInvoke.RegisterHotKey(hwnd, HotkeyId, modifiers, (uint)virtualKey);
        if (!_registered)
        {
            int err = Marshal.GetLastWin32Error();
            Log($"RegisterHotKey failed; vk=0x{virtualKey:X2}; win32Error={err}", isRun: IsLogEnabled);
            return false;
        }

        Log($"RegisterHotKey succeeded; label={DefaultHotkeyLabel}; vk=0x{virtualKey:X2}", isRun: IsLogEnabled);
        return true;
    }

    /// <summary>Unregisters the hotkey and destroys the message window.</summary>
    public void Unregister()
    {
        if (_source is not null)
        {
            if (_registered)
            {
                PInvoke.UnregisterHotKey(new HWND(_source.Handle), HotkeyId);
                _registered = false;
                Log("Global hotkey unregistered.", isRun: IsLogEnabled);
            }

            _source.RemoveHook(WndProc);
            _source.Dispose();
            _source = null;
        }
    }

    /// <summary>Brings a WPF window to the foreground reliably even when invoked from a global hotkey.</summary>
    /// <param name="hwndHandle">Native window handle to activate.</param>
    public static void ForceForeground(IntPtr hwndHandle)
    {
        var target = new HWND(hwndHandle);
        PInvoke.AllowSetForegroundWindow(unchecked((uint)-1));
        PInvoke.ShowWindow(target, SHOW_WINDOW_CMD.SW_SHOW);

        HWND foreground = PInvoke.GetForegroundWindow();
        uint currentThread = PInvoke.GetCurrentThreadId();
        uint foregroundThread = foreground.IsNull ? 0 : PInvoke.GetWindowThreadProcessId(foreground);

        if (foregroundThread != 0 && foregroundThread != currentThread)
        {
            PInvoke.AttachThreadInput(foregroundThread, currentThread, true);
            try
            {
                PInvoke.SetForegroundWindow(target);
            }
            finally
            {
                PInvoke.AttachThreadInput(foregroundThread, currentThread, false);
            }
        }
        else
        {
            PInvoke.SetForegroundWindow(target);
        }
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == PInvoke.WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            Log("Global hotkey pressed.", isRun: IsLogEnabled);
            HotkeyPressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    /// <inheritdoc />
    public void Dispose() => Unregister();
}
