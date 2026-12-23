using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using DesktopRecorder.Capture;
using DesktopRecorder.Models;
using DesktopRecorder.Native;

namespace DesktopRecorder.Views;

public partial class RegionPickerWindow : Window
{
    private bool _isDragging;
    private Win32Interop.POINT _startPhysicalPt;
    private PixelRect _currentPhysicalRect;

    public PixelRect? SelectedRegion { get; private set; }

    public RegionPickerWindow()
    {
        InitializeComponent();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        PixelRect virtualBounds = CaptureTargetEnumerator.GetVirtualScreenBounds();
        nint hwnd = new WindowInteropHelper(this).Handle;
        Win32Interop.SetWindowPos(
            hwnd,
            Win32Interop.HWND_TOPMOST,
            virtualBounds.X,
            virtualBounds.Y,
            virtualBounds.Width,
            virtualBounds.Height,
            Win32Interop.SWP_SHOWWINDOW);
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SelectedRegion = null;
            DialogResult = false;
            Close();
        }
    }

    private void Window_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        SelectedRegion = null;
        DialogResult = false;
        Close();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!Win32Interop.GetCursorPos(out _startPhysicalPt))
        {
            return;
        }

        _isDragging = true;
        CaptureMouse();
        SelectionBorder.Visibility = Visibility.Visible;
        DimensionBadge.Visibility = Visibility.Visible;
        UpdateSelectionFromCursor();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (_isDragging)
        {
            UpdateSelectionFromCursor();
        }
    }

    private void Window_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragging)
        {
            return;
        }

        _isDragging = false;
        ReleaseMouseCapture();
        UpdateSelectionFromCursor();

        if (_currentPhysicalRect.Width >= 32 && _currentPhysicalRect.Height >= 32)
        {
            SelectedRegion = _currentPhysicalRect.NormalizeForYuv420();
            DialogResult = true;
            Close();
        }
        else
        {
            // Too small accidental click: reset drag so user can drag again
            SelectionBorder.Visibility = Visibility.Collapsed;
            DimensionBadge.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateSelectionFromCursor()
    {
        if (!Win32Interop.GetCursorPos(out Win32Interop.POINT currentPt))
        {
            return;
        }

        int left = Math.Min(_startPhysicalPt.X, currentPt.X);
        int top = Math.Min(_startPhysicalPt.Y, currentPt.Y);
        int right = Math.Max(_startPhysicalPt.X, currentPt.X);
        int bottom = Math.Max(_startPhysicalPt.Y, currentPt.Y);

        _currentPhysicalRect = new PixelRect(left, top, right - left, bottom - top);

        // Convert physical screen pixels into WPF OverlayCanvas DIPs cleanly for mixed-DPI accuracy
        Point topLeftDip = OverlayCanvas.PointFromScreen(new Point(left, top));
        Point bottomRightDip = OverlayCanvas.PointFromScreen(new Point(right, bottom));

        double dipWidth = Math.Max(1, bottomRightDip.X - topLeftDip.X);
        double dipHeight = Math.Max(1, bottomRightDip.Y - topLeftDip.Y);

        Canvas.SetLeft(SelectionBorder, topLeftDip.X);
        Canvas.SetTop(SelectionBorder, topLeftDip.Y);
        SelectionBorder.Width = dipWidth;
        SelectionBorder.Height = dipHeight;

        PixelRect normalized = _currentPhysicalRect.NormalizeForYuv420();
        DimensionText.Text = _currentPhysicalRect.Width >= 32 && _currentPhysicalRect.Height >= 32
            ? $"{normalized.Width} × {normalized.Height} px"
            : $"{_currentPhysicalRect.Width} × {_currentPhysicalRect.Height} px (min 32×32)";

        double badgeY = topLeftDip.Y >= 36 ? topLeftDip.Y - 32 : bottomRightDip.Y + 8;
        Canvas.SetLeft(DimensionBadge, topLeftDip.X);
        Canvas.SetTop(DimensionBadge, badgeY);
    }
}
