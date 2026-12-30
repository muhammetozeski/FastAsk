using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace FastAsk.Services;

/// <summary>Registers a customizable global hotkey using Win32 RegisterHotKey via CsWin32.</summary>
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

    /// <summary>Creates a hidden message window and registers the configured global hotkey.</summary>
    /// <param name="modifiersText">Modifier names separated by '+', such as "Ctrl+Shift".</param>
    /// <param name="virtualKey">Win32 virtual key code.</param>
    /// <returns>True when registration succeeded; false if another application owns the hotkey.</returns>
    public bool Register(string modifiersText, int virtualKey)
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
        var modifiers = ParseModifiers(modifiersText) | HOT_KEY_MODIFIERS.MOD_NOREPEAT;
        _registered = PInvoke.RegisterHotKey(hwnd, HotkeyId, modifiers, (uint)virtualKey);
        string label = FormatHotkeyLabel(modifiers, virtualKey);
        if (!_registered)
        {
            int err = Marshal.GetLastWin32Error();
            Log($"RegisterHotKey failed; label={label}; vk=0x{virtualKey:X2}; win32Error={err}", isRun: IsLogEnabled);
            return false;
        }

        Log($"RegisterHotKey succeeded; label={label}; vk=0x{virtualKey:X2}", isRun: IsLogEnabled);
        return true;
    }

    /// <summary>Parses a persisted modifier string into Win32 HOT_KEY_MODIFIERS flags.</summary>
    /// <param name="modifiersText">Modifier text such as "Ctrl", "Ctrl+Shift", or "Alt".</param>
    /// <returns>Parsed modifier flags.</returns>
    public static HOT_KEY_MODIFIERS ParseModifiers(string? modifiersText)
    {
        HOT_KEY_MODIFIERS flags = 0;
        if (string.IsNullOrWhiteSpace(modifiersText))
            return HOT_KEY_MODIFIERS.MOD_CONTROL;

        foreach (string part in modifiersText.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) || part.Equals("Control", StringComparison.OrdinalIgnoreCase))
                flags |= HOT_KEY_MODIFIERS.MOD_CONTROL;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                flags |= HOT_KEY_MODIFIERS.MOD_SHIFT;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                flags |= HOT_KEY_MODIFIERS.MOD_ALT;
            else if (part.Equals("Win", StringComparison.OrdinalIgnoreCase) || part.Equals("Windows", StringComparison.OrdinalIgnoreCase))
                flags |= HOT_KEY_MODIFIERS.MOD_WIN;
        }

        return flags == 0 ? HOT_KEY_MODIFIERS.MOD_CONTROL : flags;
    }

    /// <summary>Serializes WPF ModifierKeys into a normalized '+'-separated string.</summary>
    public static string SerializeModifiers(ModifierKeys modifiers)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        return string.Join("+", parts);
    }

    /// <summary>Formats a Win32 modifier mask and virtual key code for display.</summary>
    public static string FormatHotkeyLabel(HOT_KEY_MODIFIERS modifiers, int virtualKey)
    {
        var parts = new List<string>();
        if (modifiers.HasFlag(HOT_KEY_MODIFIERS.MOD_CONTROL)) parts.Add("Ctrl");
        if (modifiers.HasFlag(HOT_KEY_MODIFIERS.MOD_ALT)) parts.Add("Alt");
        if (modifiers.HasFlag(HOT_KEY_MODIFIERS.MOD_SHIFT)) parts.Add("Shift");
        if (modifiers.HasFlag(HOT_KEY_MODIFIERS.MOD_WIN)) parts.Add("Win");
        parts.Add(FormatVirtualKey(virtualKey));
        return string.Join(" + ", parts);
    }

    /// <summary>Formats a single virtual key code cleanly, mapping OEM_102 to '&lt;'.</summary>
    public static string FormatVirtualKey(int virtualKey)
    {
        if (virtualKey == DefaultHotkeyVirtualKeyOem102)
            return "<";

        Key key = KeyInterop.KeyFromVirtualKey(virtualKey);
        return key switch
        {
            Key.Oem102 => "<",
            Key.Space => "Space",
            Key.OemComma => ",",
            Key.OemPeriod => ".",
            Key.OemMinus => "-",
            Key.OemPlus => "+",
            Key.OemQuestion => "?",
            Key.OemTilde => "\"",
            _ when key >= Key.D0 && key <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            _ => key.ToString()
        };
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

    /// <summary>Applies native Windows 11 rounded corners so the window avoids AllowsTransparency software overhead.</summary>
    /// <param name="hwndHandle">Native window handle.</param>
    public static unsafe void ApplyRoundedCorners(IntPtr hwndHandle)
    {
        var preference = DWM_WINDOW_CORNER_PREFERENCE.DWMWCP_ROUND;
        PInvoke.DwmSetWindowAttribute(
            new HWND(hwndHandle),
            DWMWINDOWATTRIBUTE.DWMWA_WINDOW_CORNER_PREFERENCE,
            &preference,
            (uint)sizeof(DWM_WINDOW_CORNER_PREFERENCE));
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
