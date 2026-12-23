using System.Runtime.InteropServices;
using DesktopRecorder.Models;
using DesktopRecorder.Native;

namespace DesktopRecorder.Capture;

/// <summary>
/// Zero-allocation reusable GDI DIBSection screen/window/region capturer.
/// Uses CPU-friendly DWM surface BitBlt to avoid AMD AMF / DXGI shared-texture
/// black screens and GPU device resets on Ryzen AI 9 integrated graphics.
/// </summary>
public sealed class GdiScreenCapturer : IDisposable
{
    private readonly PixelRect _fixedRegion;
    private readonly nint _targetWindow;
    private readonly bool _drawCursor;

    private nint _memDc;
    private nint _dibHandle;
    private nint _oldBitmap;
    private nint _bitsPtr;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int BufferByteLength { get; }
    public nint BufferPtr => _bitsPtr;

    public GdiScreenCapturer(PixelRect captureRegion, bool drawCursor, nint targetWindowHandle = 0)
    {
        PixelRect normalized = captureRegion.NormalizeForYuv420();
        _fixedRegion = normalized;
        _targetWindow = targetWindowHandle;
        _drawCursor = drawCursor;

        Width = normalized.Width;
        Height = normalized.Height;
        Stride = Width * 4;
        BufferByteLength = Stride * Height;

        InitializeDibSection();
    }

    private void InitializeDibSection()
    {
        nint screenDc = Win32Interop.GetDC(nint.Zero);
        try
        {
            _memDc = Win32Interop.CreateCompatibleDC(screenDc);
            if (_memDc == nint.Zero)
            {
                throw new InvalidOperationException("Failed to create compatible GDI memory DC.");
            }

            var bmi = new Win32Interop.BITMAPINFO
            {
                bmiHeader = new Win32Interop.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<Win32Interop.BITMAPINFOHEADER>(),
                    biWidth = Width,
                    biHeight = -Height, // Top-down BGRA32 layout
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = Win32Interop.BI_RGB,
                    biSizeImage = (uint)BufferByteLength
                }
            };

            _dibHandle = Win32Interop.CreateDIBSection(screenDc, ref bmi, 0, out _bitsPtr, nint.Zero, 0);
            if (_dibHandle == nint.Zero || _bitsPtr == nint.Zero)
            {
                throw new InvalidOperationException("Failed to allocate GDI DIBSection buffer.");
            }

            _oldBitmap = Win32Interop.SelectObject(_memDc, _dibHandle);
            Win32Interop.SetStretchBltMode(_memDc, Win32Interop.COLORONCOLOR);
        }
        finally
        {
            if (screenDc != nint.Zero)
            {
                Win32Interop.ReleaseDC(nint.Zero, screenDc);
            }
        }
    }

    /// <summary>
    /// Captures the latest desktop/window/region frame into <see cref="BufferPtr"/> (BGRA32 top-down).
    /// Returns true if new pixels were captured, or false if target window is minimized (retaining previous frame).
    /// </summary>
    public bool CaptureFrame()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        PixelRect sourceRect = _fixedRegion;
        bool scaleToFit = false;

        if (_targetWindow != nint.Zero)
        {
            if (!Win32Interop.IsWindow(_targetWindow) || Win32Interop.IsIconic(_targetWindow))
            {
                // Window is minimized or closed; preserve the last valid frame cleanly
                return false;
            }

            PixelRect liveBounds = CaptureTargetEnumerator.GetWindowBounds(_targetWindow);
            if (liveBounds.Width >= 16 && liveBounds.Height >= 16)
            {
                sourceRect = liveBounds;
                scaleToFit = Math.Abs(liveBounds.Width - Width) > 2 || Math.Abs(liveBounds.Height - Height) > 2;
            }
        }

        nint screenDc = Win32Interop.GetDC(nint.Zero);
        if (screenDc == nint.Zero)
        {
            return false;
        }

        try
        {
            int destX = 0;
            int destY = 0;
            int destW = Width;
            int destH = Height;

            if (!scaleToFit)
            {
                Win32Interop.BitBlt(
                    _memDc,
                    0,
                    0,
                    Width,
                    Height,
                    screenDc,
                    sourceRect.X,
                    sourceRect.Y,
                    Win32Interop.SRCCOPY);
            }
            else
            {
                // Window was resized mid-recording: letterbox/pillarbox cleanly inside fixed encoder frame
                Win32Interop.PatBlt(_memDc, 0, 0, Width, Height, Win32Interop.BLACKNESS);

                double scale = Math.Min((double)Width / sourceRect.Width, (double)Height / sourceRect.Height);
                destW = Math.Max(1, (int)Math.Round(sourceRect.Width * scale));
                destH = Math.Max(1, (int)Math.Round(sourceRect.Height * scale));
                destX = (Width - destW) / 2;
                destY = (Height - destH) / 2;

                Win32Interop.StretchBlt(
                    _memDc,
                    destX,
                    destY,
                    destW,
                    destH,
                    screenDc,
                    sourceRect.X,
                    sourceRect.Y,
                    sourceRect.Width,
                    sourceRect.Height,
                    Win32Interop.SRCCOPY);
            }

            if (_drawCursor)
            {
                DrawCursorOverlay(sourceRect, destX, destY, destW, destH);
            }

            return true;
        }
        finally
        {
            Win32Interop.ReleaseDC(nint.Zero, screenDc);
        }
    }

    private void DrawCursorOverlay(PixelRect sourceRect, int destX, int destY, int destW, int destH)
    {
        var cursorInfo = new Win32Interop.CURSORINFO
        {
            cbSize = Marshal.SizeOf<Win32Interop.CURSORINFO>()
        };

        if (!Win32Interop.GetCursorInfo(ref cursorInfo)
            || (cursorInfo.flags & Win32Interop.CURSOR_SHOWING) == 0
            || cursorInfo.hCursor == nint.Zero)
        {
            return;
        }

        int screenCursorX = cursorInfo.ptScreenPos.X;
        int screenCursorY = cursorInfo.ptScreenPos.Y;

        if (screenCursorX < sourceRect.X - 32
            || screenCursorY < sourceRect.Y - 32
            || screenCursorX > sourceRect.X + sourceRect.Width + 32
            || screenCursorY > sourceRect.Y + sourceRect.Height + 32)
        {
            return;
        }

        int hotspotX = 0;
        int hotspotY = 0;

        if (Win32Interop.GetIconInfo(cursorInfo.hCursor, out Win32Interop.ICONINFO iconInfo))
        {
            hotspotX = iconInfo.xHotspot;
            hotspotY = iconInfo.yHotspot;

            // Always release bitmaps allocated by GetIconInfo to prevent GDI handle leaks!
            if (iconInfo.hbmMask != nint.Zero)
            {
                Win32Interop.DeleteObject(iconInfo.hbmMask);
            }
            if (iconInfo.hbmColor != nint.Zero)
            {
                Win32Interop.DeleteObject(iconInfo.hbmColor);
            }
        }

        double scaleX = (double)destW / Math.Max(1, sourceRect.Width);
        double scaleY = (double)destH / Math.Max(1, sourceRect.Height);

        int drawX = destX + (int)Math.Round((screenCursorX - sourceRect.X - hotspotX) * scaleX);
        int drawY = destY + (int)Math.Round((screenCursorY - sourceRect.Y - hotspotY) * scaleY);

        Win32Interop.DrawIconEx(
            _memDc,
            drawX,
            drawY,
            cursorInfo.hCursor,
            0,
            0,
            0,
            nint.Zero,
            Win32Interop.DI_NORMAL);
    }

    public unsafe ReadOnlySpan<byte> GetBufferSpan()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new ReadOnlySpan<byte>((void*)_bitsPtr, BufferByteLength);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_memDc != nint.Zero && _oldBitmap != nint.Zero)
        {
            Win32Interop.SelectObject(_memDc, _oldBitmap);
            _oldBitmap = nint.Zero;
        }

        if (_dibHandle != nint.Zero)
        {
            Win32Interop.DeleteObject(_dibHandle);
            _dibHandle = nint.Zero;
        }

        if (_memDc != nint.Zero)
        {
            Win32Interop.DeleteDC(_memDc);
            _memDc = nint.Zero;
        }

        _bitsPtr = nint.Zero;
    }
}
