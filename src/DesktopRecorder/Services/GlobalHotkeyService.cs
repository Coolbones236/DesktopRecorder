using System.Windows.Input;
using System.Windows.Interop;
using DesktopRecorder.Native;

namespace DesktopRecorder.Services;

public sealed class GlobalHotkeyService : IDisposable
{
    private const int StartStopHotkeyId = 0x9001;
    private const int PauseResumeHotkeyId = 0x9002;

    private HwndSource? _hwndSource;
    private nint _windowHandle;
    private bool _startStopRegistered;
    private bool _pauseResumeRegistered;
    private bool _disposed;

    public event Action? StartStopPressed;
    public event Action? PauseResumePressed;

    public void Attach(nint windowHandle)
    {
        _windowHandle = windowHandle;
        _hwndSource = HwndSource.FromHwnd(windowHandle);
        _hwndSource?.AddHook(WndProc);
    }

    public (bool StartStopOk, bool PauseResumeOk) RegisterBindings(string startStopSpec, string pauseResumeSpec)
    {
        UnregisterAll();

        if (_windowHandle == nint.Zero)
        {
            return (false, false);
        }

        if (TryParseHotkey(startStopSpec, out uint mod1, out uint vk1))
        {
            _startStopRegistered = Win32Interop.RegisterHotKey(
                _windowHandle,
                StartStopHotkeyId,
                mod1 | Win32Interop.MOD_NOREPEAT,
                vk1);
        }

        if (!string.Equals(startStopSpec, pauseResumeSpec, StringComparison.OrdinalIgnoreCase)
            && TryParseHotkey(pauseResumeSpec, out uint mod2, out uint vk2))
        {
            _pauseResumeRegistered = Win32Interop.RegisterHotKey(
                _windowHandle,
                PauseResumeHotkeyId,
                mod2 | Win32Interop.MOD_NOREPEAT,
                vk2);
        }

        return (_startStopRegistered, _pauseResumeRegistered);
    }

    /// <summary>
    /// Formats a live keyboard press into a normalized shortcut string (e.g. "F9", "Ctrl+Shift+R"),
    /// or returns null if only a modifier key was pressed or the unmodified alphanumeric key is unsafe globally.
    /// </summary>
    public static string? FormatCapturedHotkey(Key rawKey, ModifierKeys modifiers)
    {
        if (rawKey is Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin
            or Key.System or Key.None)
        {
            return null;
        }

        bool isFunctionOrNavigationKey =
            (rawKey >= Key.F1 && rawKey <= Key.F24)
            || rawKey is Key.Pause or Key.Scroll or Key.Insert or Key.PrintScreen;

        // Require at least Ctrl or Alt on normal letter/digit keys so typing isn't hijacked globally
        bool hasCtrlOrAlt = (modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0;
        if (!isFunctionOrNavigationKey && !hasCtrlOrAlt)
        {
            return null;
        }

        var parts = new List<string>(4);
        if ((modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        parts.Add(rawKey.ToString());

        return string.Join("+", parts);
    }

    public static bool TryParseHotkey(string? spec, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;

        if (string.IsNullOrWhiteSpace(spec))
        {
            return false;
        }

        string[] tokens = spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Key parsedKey = Key.None;

        foreach (string token in tokens)
        {
            if (token.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
                || token.Equals("Control", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= Win32Interop.MOD_CONTROL;
            }
            else if (token.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= Win32Interop.MOD_ALT;
            }
            else if (token.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                modifiers |= Win32Interop.MOD_SHIFT;
            }
            else if (Enum.TryParse(token, ignoreCase: true, out Key key))
            {
                parsedKey = key;
            }
        }

        if (parsedKey == Key.None)
        {
            return false;
        }

        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(parsedKey);
        return virtualKey != 0;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == Win32Interop.WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == StartStopHotkeyId)
            {
                handled = true;
                StartStopPressed?.Invoke();
            }
            else if (id == PauseResumeHotkeyId)
            {
                handled = true;
                PauseResumePressed?.Invoke();
            }
        }

        return nint.Zero;
    }

    public void UnregisterAll()
    {
        if (_windowHandle != nint.Zero)
        {
            if (_startStopRegistered)
            {
                Win32Interop.UnregisterHotKey(_windowHandle, StartStopHotkeyId);
                _startStopRegistered = false;
            }

            if (_pauseResumeRegistered)
            {
                Win32Interop.UnregisterHotKey(_windowHandle, PauseResumeHotkeyId);
                _pauseResumeRegistered = false;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        UnregisterAll();
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }
    }
}
