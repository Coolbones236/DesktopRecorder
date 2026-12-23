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

    public static IReadOnlyList<string> AvailableStartStopHotkeys { get; } =
    [
        "F9",
        "F8",
        "Ctrl+Alt+R",
        "Ctrl+Shift+R"
    ];

    public static IReadOnlyList<string> AvailablePauseResumeHotkeys { get; } =
    [
        "F10",
        "F7",
        "Ctrl+Alt+P",
        "Ctrl+Shift+P"
    ];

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
