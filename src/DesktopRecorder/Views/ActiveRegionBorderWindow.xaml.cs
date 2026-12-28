using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DesktopRecorder.Models;
using DesktopRecorder.Native;

namespace DesktopRecorder.Views;

/// <summary>
/// Click-through, non-activating outline border positioned outside an active Custom Area recording,
/// marked with WDA_EXCLUDEFROMCAPTURE so the indicator is visible to the user but invisible in the recorded video.
/// </summary>
public partial class ActiveRegionBorderWindow : Window
{
    private const int MarginPixels = 3;
    private PixelRect _targetRegion;

    public ActiveRegionBorderWindow(PixelRect captureRegion)
    {
        _targetRegion = captureRegion;
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        nint hwnd = new WindowInteropHelper(this).Handle;

        // Make 100% click-through, tool-window (hidden from Alt-Tab), and non-activating
        nint exStyle = Win32Interop.GetWindowLongPtr(hwnd, Win32Interop.GWL_EXSTYLE);
        nint updatedStyle = exStyle
            | Win32Interop.WS_EX_TRANSPARENT
            | Win32Interop.WS_EX_LAYERED
            | Win32Interop.WS_EX_TOOLWINDOW
            | Win32Interop.WS_EX_NOACTIVATE;
        Win32Interop.SetWindowLongPtr(hwnd, Win32Interop.GWL_EXSTYLE, updatedStyle);

        // Exclude this indicator frame from DWM/GDI screen capture
        Win32Interop.SetWindowDisplayAffinity(hwnd, Win32Interop.WDA_EXCLUDEFROMCAPTURE);

        PositionAroundRegion(_targetRegion);
    }

    public void PositionAroundRegion(PixelRect region)
    {
        _targetRegion = region;
        nint hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero)
        {
            return;
        }

        Win32Interop.SetWindowPos(
            hwnd,
            Win32Interop.HWND_TOPMOST,
            region.X - MarginPixels,
            region.Y - MarginPixels,
            region.Width + MarginPixels * 2,
            region.Height + MarginPixels * 2,
            Win32Interop.SWP_NOACTIVATE | Win32Interop.SWP_SHOWWINDOW);
    }

    public void SetPausedVisual(bool paused)
    {
        OutlineBorder.BorderBrush = paused
            ? new SolidColorBrush(Color.FromRgb(245, 158, 11))
            : new SolidColorBrush(Color.FromRgb(138, 104, 216)); // Obinyx Amethyst Hover (#8A68D8)
    }
}
