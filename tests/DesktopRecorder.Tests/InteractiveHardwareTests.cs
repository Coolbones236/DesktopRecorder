using DesktopRecorder.Capture;
using DesktopRecorder.Encoding;
using DesktopRecorder.Models;
using Sdcb.FFmpeg.Formats;

namespace DesktopRecorder.Tests;

/// <summary>
/// Live interactive Windows display and WASAPI audio hardware tests.
/// Tagged with Category=HardwareRequired so headless CI can filter them out cleanly while local dev runs everything.
/// </summary>
[Trait("Category", "HardwareRequired")]
public class InteractiveHardwareTests : IDisposable
{
    private readonly string _tempDir;

    public InteractiveHardwareTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DesktopRecorderHwTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void GdiScreenCapturer_CapturesLiveDesktopAndIsolatedWindow()
    {
        var monitors = CaptureTargetEnumerator.GetMonitors();
        Assert.NotEmpty(monitors);

        using (var capturer = new GdiScreenCapturer(
            new PixelRect(0, 0, 321, 241),
            drawCursor: true,
            targetWindowHandle: 0,
            highlightClicks: true))
        {
            Assert.Equal(320, capturer.Width);
            Assert.Equal(240, capturer.Height);
            Assert.True(capturer.CaptureFrame());
        }

        // If at least one visible window exists on the desktop, exercise isolated PrintWindow capture path too
        var windows = CaptureTargetEnumerator.GetCapturableWindows(excludeCurrentProcess: false);
        if (windows.Count > 0)
        {
            WindowTarget win = windows[0];
            using var winCapturer = new GdiScreenCapturer(
                win.Bounds,
                drawCursor: false,
                targetWindowHandle: win.Handle,
                highlightClicks: false,
                isolateWindowCapture: true);
            _ = winCapturer.CaptureFrame();
        }
    }

    [Fact]
    public async Task RecordingSessionController_ConcurrentStopDeduplication_PauseStress_AndAudioPreview()
    {
        using var controller = new RecordingSessionController();
        var settings = new RecordingSettings
        {
            OutputMode = RecordingOutputMode.BothMkvAndMp3,
            CaptureSource = CaptureSourceType.CustomRegion,
            CustomRegion = new PixelRect(0, 0, 640, 360),
            VideoEncoder = VideoEncoderChoice.CpuX264,
            Quality = VideoQualityPreset.Balanced,
            ResolutionLimit = OutputResolutionLimit.Native,
            FrameRate = 30,
            CaptureCursor = true,
            HighlightMouseClicks = true,
            RecordSystemAudio = true,
            RecordMicrophone = true,
            SeparateAudioTracksInMkv = true,
            OutputDirectory = _tempDir
        };

        controller.StartAudioPreview(settings);
        Assert.True(controller.IsAudioPreviewActive);
        await Task.Delay(120);

        controller.Start(settings, selectedMonitor: null, selectedWindow: null);
        Assert.False(controller.IsAudioPreviewActive);
        Assert.Equal(RecorderState.Recording, controller.State);

        await Task.Delay(450);

        // Rapid pause/resume toggling + forced GC stress
        for (int i = 0; i < 4; i++)
        {
            controller.Pause();
            await Task.Delay(40);
            controller.Resume();
            await Task.Delay(60);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        await Task.Delay(450);

        // Race 4 concurrent StopAsync() calls + StopBlockingForShutdown to verify single-stop task deduplication!
        Task<RecordingStopResult> stop1 = controller.StopAsync();
        Task<RecordingStopResult> stop2 = controller.StopAsync();
        Task<RecordingStopResult> stop3 = Task.Run(() => controller.StopAsync());
        Task<RecordingStopResult> stop4 = Task.Run(() => Task.FromResult(controller.StopBlockingForShutdown(TimeSpan.FromSeconds(5))));

        RecordingStopResult[] results = await Task.WhenAll(stop1, stop2, stop3, stop4);
        RecordingStopResult primary = results[0];

        Assert.True(primary.IsSuccess, primary.ErrorMessage ?? "Expected clean stop result");
        Assert.False(primary.HadFatalError);
        Assert.All(results, r => Assert.Equal(primary.SavedFiles.Count, r.SavedFiles.Count));
        Assert.Equal(RecorderState.Idle, controller.State);
        Assert.Equal(2, primary.SavedFiles.Count);

        string mkvFile = Assert.Single(primary.SavedFiles, f => f.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase));
        string mp3File = Assert.Single(primary.SavedFiles, f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));

        using (FormatContext mkvProbe = FormatContext.OpenInputUrl(mkvFile))
        {
            mkvProbe.LoadStreamInfo();
            Assert.Equal(4, mkvProbe.Streams.Count);
        }

        using (FormatContext mp3Probe = FormatContext.OpenInputUrl(mp3File))
        {
            mp3Probe.LoadStreamInfo();
            Assert.Single(mp3Probe.Streams);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }
}
