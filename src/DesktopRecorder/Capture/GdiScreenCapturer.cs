using System.Diagnostics;
using System.Runtime.InteropServices;
using DesktopRecorder.Models;
using DesktopRecorder.Native;

namespace DesktopRecorder.Capture;

/// <summary>
/// Zero-allocation reusable GDI DIBSection screen/window/region capturer.
/// For window capture, supports isolated DWM PrintWindow(PW_RENDERFULLCONTENT) rendering so overlapping
/// windows and popups do not appear in the video, automatically falling back to screen BitBlt (with a user warning)
/// if a target window refuses isolated rendering.
/// </summary>
public sealed class GdiScreenCapturer : IDisposable
{
    private struct ClickRipple
    {
        public int ScreenX;
        public int ScreenY;
        public long StartTimestamp;
        public byte R;
        public byte G;
        public byte B;
        public bool Active;
    }

    private const double RippleDurationSeconds = 0.34;
    private readonly ClickRipple[] _ripples = new ClickRipple[8];
    private bool _wasLeftDown;
    private bool _wasRightDown;

    private readonly PixelRect _fixedRegion;
    private readonly nint _targetWindow;
    private readonly bool _drawCursor;
    private readonly bool _highlightClicks;
    private readonly bool _preferIsolatedWindowCapture;

    private nint _memDc;
    private nint _dibHandle;
    private nint _oldBitmap;
    private nint _bitsPtr;

    // Secondary scratch surface allocated only for isolated PrintWindow capture
    private nint _winScratchDc;
    private nint _winScratchDib;
    private nint _winScratchOldBmp;
    private nint _winScratchBitsPtr;
    private int _winScratchW;
    private int _winScratchH;
    private int _isolatedFailureStreak;

    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int BufferByteLength { get; }
    public nint BufferPtr => _bitsPtr;

    /// <summary>
    /// Becomes true if isolated window rendering (PrintWindow) could not render the target window
    /// and the capturer fell back to desktop region BitBlt (where overlapping windows may be visible).
    /// </summary>
    public bool FellBackToScreenWindowCapture { get; private set; }

    public GdiScreenCapturer(
        PixelRect captureRegion,
        bool drawCursor,
        nint targetWindowHandle = 0,
        bool highlightClicks = false,
        bool isolateWindowCapture = true)
    {
        PixelRect normalized = captureRegion.NormalizeForYuv420();
        _fixedRegion = normalized;
        _targetWindow = targetWindowHandle;
        _drawCursor = drawCursor;
        _highlightClicks = highlightClicks;
        _preferIsolatedWindowCapture = isolateWindowCapture && targetWindowHandle != nint.Zero;

        if (targetWindowHandle != nint.Zero && !isolateWindowCapture)
        {
            FellBackToScreenWindowCapture = true;
        }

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

            var bmi = CreateTopDownBmi(Width, Height);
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

    private static Win32Interop.BITMAPINFO CreateTopDownBmi(int width, int height) => new()
    {
        bmiHeader = new Win32Interop.BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<Win32Interop.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // Top-down BGRA32 layout
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Win32Interop.BI_RGB,
            biSizeImage = (uint)(width * height * 4)
        }
    };

    private void EnsureWindowScratchSurface(nint screenDc, int fullWinW, int fullWinH)
    {
        if (_winScratchDc != nint.Zero && _winScratchW == fullWinW && _winScratchH == fullWinH)
        {
            return;
        }

        FreeWindowScratchSurface();

        _winScratchDc = Win32Interop.CreateCompatibleDC(screenDc);
        if (_winScratchDc == nint.Zero)
        {
            return;
        }

        var bmi = CreateTopDownBmi(fullWinW, fullWinH);
        _winScratchDib = Win32Interop.CreateDIBSection(screenDc, ref bmi, 0, out _winScratchBitsPtr, nint.Zero, 0);
        if (_winScratchDib == nint.Zero || _winScratchBitsPtr == nint.Zero)
        {
            FreeWindowScratchSurface();
            return;
        }

        _winScratchOldBmp = Win32Interop.SelectObject(_winScratchDc, _winScratchDib);
        _winScratchW = fullWinW;
        _winScratchH = fullWinH;
    }

    private void FreeWindowScratchSurface()
    {
        if (_winScratchDc != nint.Zero && _winScratchOldBmp != nint.Zero)
        {
            Win32Interop.SelectObject(_winScratchDc, _winScratchOldBmp);
            _winScratchOldBmp = nint.Zero;
        }
        if (_winScratchDib != nint.Zero)
        {
            Win32Interop.DeleteObject(_winScratchDib);
            _winScratchDib = nint.Zero;
        }
        if (_winScratchDc != nint.Zero)
        {
            Win32Interop.DeleteDC(_winScratchDc);
            _winScratchDc = nint.Zero;
        }
        _winScratchBitsPtr = nint.Zero;
        _winScratchW = 0;
        _winScratchH = 0;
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

            if (scaleToFit)
            {
                Win32Interop.PatBlt(_memDc, 0, 0, Width, Height, Win32Interop.BLACKNESS);
                double scale = Math.Min((double)Width / sourceRect.Width, (double)Height / sourceRect.Height);
                destW = Math.Max(1, (int)Math.Round(sourceRect.Width * scale));
                destH = Math.Max(1, (int)Math.Round(sourceRect.Height * scale));
                destX = (Width - destW) / 2;
                destY = (Height - destH) / 2;
            }

            bool capturedViaIsolatedPrintWindow = false;
            if (_preferIsolatedWindowCapture && !FellBackToScreenWindowCapture)
            {
                capturedViaIsolatedPrintWindow = TryCaptureWindowIsolated(screenDc, sourceRect, destX, destY, destW, destH, scaleToFit);
                if (!capturedViaIsolatedPrintWindow)
                {
                    _isolatedFailureStreak++;
                    if (_isolatedFailureStreak >= 3)
                    {
                        FellBackToScreenWindowCapture = true;
                        FreeWindowScratchSurface();
                    }
                }
                else
                {
                    _isolatedFailureStreak = 0;
                }
            }

            if (!capturedViaIsolatedPrintWindow)
            {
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
            }

            if (_highlightClicks)
            {
                UpdateAndDrawClickRipples(sourceRect, destX, destY, destW, destH);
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

    private unsafe bool TryCaptureWindowIsolated(
        nint screenDc,
        PixelRect visibleDwmBounds,
        int destX,
        int destY,
        int destW,
        int destH,
        bool scaleToFit)
    {
        if (!Win32Interop.GetWindowRect(_targetWindow, out Win32Interop.RECT fullWinRect)
            || fullWinRect.Width < 16
            || fullWinRect.Height < 16)
        {
            return false;
        }

        EnsureWindowScratchSurface(screenDc, fullWinRect.Width, fullWinRect.Height);
        if (_winScratchDc == nint.Zero || _winScratchBitsPtr == nint.Zero)
        {
            return false;
        }

        // Clear scratch buffer before PrintWindow so we can verify non-empty rendering
        Win32Interop.PatBlt(_winScratchDc, 0, 0, _winScratchW, _winScratchH, Win32Interop.BLACKNESS);

        if (!Win32Interop.PrintWindow(_targetWindow, _winScratchDc, Win32Interop.PW_RENDERFULLCONTENT))
        {
            return false;
        }

        // Sample 24 distributed pixels to detect apps that return true from PrintWindow while leaving an all-zero buffer
        uint* px = (uint*)_winScratchBitsPtr;
        int totalPixels = _winScratchW * _winScratchH;
        int step = Math.Max(1, totalPixels / 25);
        bool anyNonZero = false;
        for (int idx = step / 2; idx < totalPixels; idx += step)
        {
            if ((px[idx] & 0x00FFFFFFu) != 0)
            {
                anyNonZero = true;
                break;
            }
        }

        if (!anyNonZero)
        {
            return false;
        }

        // Crop out Windows 10/11's invisible 7px DWM resize/shadow margin
        int cropX = Math.Clamp(visibleDwmBounds.X - fullWinRect.Left, 0, Math.Max(0, _winScratchW - 16));
        int cropY = Math.Clamp(visibleDwmBounds.Y - fullWinRect.Top, 0, Math.Max(0, _winScratchH - 16));
        int cropW = Math.Min(visibleDwmBounds.Width, _winScratchW - cropX);
        int cropH = Math.Min(visibleDwmBounds.Height, _winScratchH - cropY);

        if (!scaleToFit && cropW == Width && cropH == Height)
        {
            return Win32Interop.BitBlt(_memDc, 0, 0, Width, Height, _winScratchDc, cropX, cropY, Win32Interop.SRCCOPY);
        }

        return Win32Interop.StretchBlt(
            _memDc,
            destX,
            destY,
            destW,
            destH,
            _winScratchDc,
            cropX,
            cropY,
            cropW,
            cropH,
            Win32Interop.SRCCOPY);
    }

    private void UpdateAndDrawClickRipples(PixelRect sourceRect, int destX, int destY, int destW, int destH)
    {
        bool leftDown = (Win32Interop.GetAsyncKeyState(Win32Interop.VK_LBUTTON) & 0x8000) != 0;
        bool rightDown = (Win32Interop.GetAsyncKeyState(Win32Interop.VK_RBUTTON) & 0x8000) != 0;

        bool hasCursorPos = Win32Interop.GetCursorPos(out Win32Interop.POINT cursorPt);
        long now = Stopwatch.GetTimestamp();

        if (hasCursorPos)
        {
            if (leftDown && !_wasLeftDown)
            {
                SpawnRipple(cursorPt.X, cursorPt.Y, now, r: 138, g: 104, b: 216); // Obinyx Amethyst Hover (#8A68D8)
            }
            if (rightDown && !_wasRightDown)
            {
                SpawnRipple(cursorPt.X, cursorPt.Y, now, r: 245, g: 158, b: 11); // Obinyx Warning Amber (#F59E0B)
            }
        }

        _wasLeftDown = leftDown;
        _wasRightDown = rightDown;

        double scaleX = (double)destW / Math.Max(1, sourceRect.Width);
        double scaleY = (double)destH / Math.Max(1, sourceRect.Height);

        if (hasCursorPos && (leftDown || rightDown))
        {
            int cx = destX + (int)Math.Round((cursorPt.X - sourceRect.X) * scaleX);
            int cy = destY + (int)Math.Round((cursorPt.Y - sourceRect.Y) * scaleY);
            byte hr = leftDown ? (byte)138 : (byte)245;
            byte hg = leftDown ? (byte)104 : (byte)158;
            byte hb = leftDown ? (byte)216 : (byte)11;
            DrawAlphaCircleFilled(cx, cy, radius: 10f, hr, hg, hb, alpha: 75);
        }

        for (int i = 0; i < _ripples.Length; i++)
        {
            if (!_ripples[i].Active)
            {
                continue;
            }

            double elapsed = (now - _ripples[i].StartTimestamp) / (double)Stopwatch.Frequency;
            if (elapsed >= RippleDurationSeconds || elapsed < 0)
            {
                _ripples[i].Active = false;
                continue;
            }

            float progress = (float)(elapsed / RippleDurationSeconds);
            float radius = 7f + progress * 23f;
            byte alpha = (byte)Math.Clamp((int)(MathF.Pow(1f - progress, 1.4f) * 220f), 0, 255);

            int rx = destX + (int)Math.Round((_ripples[i].ScreenX - sourceRect.X) * scaleX);
            int ry = destY + (int)Math.Round((_ripples[i].ScreenY - sourceRect.Y) * scaleY);

            DrawAlphaRing(rx, ry, radius, thickness: 2.6f, _ripples[i].R, _ripples[i].G, _ripples[i].B, alpha);
        }
    }

    private void SpawnRipple(int screenX, int screenY, long timestamp, byte r, byte g, byte b)
    {
        int targetIdx = 0;
        long oldestTs = long.MaxValue;

        for (int i = 0; i < _ripples.Length; i++)
        {
            if (!_ripples[i].Active)
            {
                targetIdx = i;
                break;
            }
            if (_ripples[i].StartTimestamp < oldestTs)
            {
                oldestTs = _ripples[i].StartTimestamp;
                targetIdx = i;
            }
        }

        _ripples[targetIdx] = new ClickRipple
        {
            ScreenX = screenX,
            ScreenY = screenY,
            StartTimestamp = timestamp,
            R = r,
            G = g,
            B = b,
            Active = true
        };
    }

    private unsafe void DrawAlphaRing(int cx, int cy, float radius, float thickness, byte r, byte g, byte b, byte alpha)
    {
        if (alpha == 0 || _bitsPtr == nint.Zero)
        {
            return;
        }

        float outer = radius + thickness * 0.5f + 1.0f;
        float inner = Math.Max(0f, radius - thickness * 0.5f - 1.0f);
        int minX = Math.Max(0, (int)MathF.Floor(cx - outer));
        int maxX = Math.Min(Width - 1, (int)MathF.Ceiling(cx + outer));
        int minY = Math.Max(0, (int)MathF.Floor(cy - outer));
        int maxY = Math.Min(Height - 1, (int)MathF.Ceiling(cy + outer));

        byte* basePtr = (byte*)_bitsPtr;
        float halfThick = thickness * 0.5f;

        for (int y = minY; y <= maxY; y++)
        {
            float dy = y - cy;
            byte* rowPtr = basePtr + y * Stride;

            for (int x = minX; x <= maxX; x++)
            {
                float dx = x - cx;
                float distSq = dx * dx + dy * dy;
                if (distSq > outer * outer || distSq < inner * inner)
                {
                    continue;
                }

                float dist = MathF.Sqrt(distSq);
                float edgeDist = MathF.Abs(dist - radius);
                if (edgeDist >= halfThick + 1.0f)
                {
                    continue;
                }

                float coverage = Math.Clamp(halfThick + 0.5f - edgeDist, 0f, 1f);
                int srcA = (int)(alpha * coverage);
                if (srcA <= 0)
                {
                    continue;
                }

                int invA = 255 - srcA;
                byte* px = rowPtr + x * 4;
                px[0] = (byte)((b * srcA + px[0] * invA) >> 8);
                px[1] = (byte)((g * srcA + px[1] * invA) >> 8);
                px[2] = (byte)((r * srcA + px[2] * invA) >> 8);
                px[3] = 255;
            }
        }
    }

    private unsafe void DrawAlphaCircleFilled(int cx, int cy, float radius, byte r, byte g, byte b, byte alpha)
    {
        if (alpha == 0 || _bitsPtr == nint.Zero)
        {
            return;
        }

        float outer = radius + 1.0f;
        int minX = Math.Max(0, (int)MathF.Floor(cx - outer));
        int maxX = Math.Min(Width - 1, (int)MathF.Ceiling(cx + outer));
        int minY = Math.Max(0, (int)MathF.Floor(cy - outer));
        int maxY = Math.Min(Height - 1, (int)MathF.Ceiling(cy + outer));

        byte* basePtr = (byte*)_bitsPtr;

        for (int y = minY; y <= maxY; y++)
        {
            float dy = y - cy;
            byte* rowPtr = basePtr + y * Stride;

            for (int x = minX; x <= maxX; x++)
            {
                float dx = x - cx;
                float distSq = dx * dx + dy * dy;
                if (distSq > outer * outer)
                {
                    continue;
                }

                float dist = MathF.Sqrt(distSq);
                float coverage = Math.Clamp(radius + 0.5f - dist, 0f, 1f);
                int srcA = (int)(alpha * coverage);
                if (srcA <= 0)
                {
                    continue;
                }

                int invA = 255 - srcA;
                byte* px = rowPtr + x * 4;
                px[0] = (byte)((b * srcA + px[0] * invA) >> 8);
                px[1] = (byte)((g * srcA + px[1] * invA) >> 8);
                px[2] = (byte)((r * srcA + px[2] * invA) >> 8);
                px[3] = 255;
            }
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

        FreeWindowScratchSurface();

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
