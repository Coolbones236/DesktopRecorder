using System.Runtime.InteropServices;
using System.Windows.Input;
using DesktopRecorder.Audio;
using DesktopRecorder.Capture;
using DesktopRecorder.Encoding;
using DesktopRecorder.Models;
using DesktopRecorder.Services;
using NAudio.Wave;
using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;
using Sdcb.FFmpeg.Swscales;
using Sdcb.FFmpeg.Utils;

namespace DesktopRecorder.Tests;

public class RecorderEndToEndTests : IDisposable
{
    private readonly string _tempDir;

    public RecorderEndToEndTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DesktopRecorderTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void PixelRect_NormalizesAndDownscalesHighDpiDimensionsAccurately()
    {
        var rect = new PixelRect(15, 25, 733, 415);
        PixelRect normalized = rect.NormalizeForYuv420();
        Assert.Equal(732, normalized.Width);
        Assert.Equal(414, normalized.Height);

        // Ryzen AI 9 2880x1800 (16:10) OLED laptop display downscaled to 1080p and 720p caps
        var (w1080, h1080) = PixelRect.ComputeScaledDimensions(2880, 1800, OutputResolutionLimit.Max1080p);
        Assert.Equal(1728, w1080);
        Assert.Equal(1080, h1080);

        var (w720, h720) = PixelRect.ComputeScaledDimensions(2880, 1800, OutputResolutionLimit.Max720p);
        Assert.Equal(1152, w720);
        Assert.Equal(720, h720);

        // Small window is never upscaled
        var (wSmall, hSmall) = PixelRect.ComputeScaledDimensions(800, 600, OutputResolutionLimit.Max1080p);
        Assert.Equal(800, wSmall);
        Assert.Equal(600, hSmall);
    }

    [Theory]
    [InlineData("F9", 0u)]
    [InlineData("F10", 0u)]
    [InlineData("Ctrl+Alt+R", 0x0002u | 0x0001u)]
    [InlineData("Ctrl+Shift+P", 0x0002u | 0x0004u)]
    public void GlobalHotkeyService_ParsesAndFormatsShortcutStrings(string spec, uint expectedMod)
    {
        bool ok = GlobalHotkeyService.TryParseHotkey(spec, out uint mod, out uint vk);
        Assert.True(ok);
        Assert.Equal(expectedMod, mod);
        Assert.NotEqual(0u, vk);

        Assert.Equal("F9", GlobalHotkeyService.FormatCapturedHotkey(Key.F9, ModifierKeys.None));
        Assert.Equal("Ctrl+Alt+R", GlobalHotkeyService.FormatCapturedHotkey(Key.R, ModifierKeys.Control | ModifierKeys.Alt));
        Assert.Null(GlobalHotkeyService.FormatCapturedHotkey(Key.R, ModifierKeys.None));
        Assert.Null(GlobalHotkeyService.FormatCapturedHotkey(Key.LeftCtrl, ModifierKeys.Control));
    }

    [Fact]
    public void AudioNormalization_Downmixes7Point1SurroundAndResamplesTo48kStereo()
    {
        var surroundFormat = WaveFormat.CreateIeeeFloatWaveFormat(44100, 8);
        var buffered = new BufferedWaveProvider(surroundFormat)
        {
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };

        ISampleProvider chain = AudioCaptureMixer.BuildNormalized48kStereoChain(buffered);
        Assert.Equal(48000, chain.WaveFormat.SampleRate);
        Assert.Equal(2, chain.WaveFormat.Channels);

        float[] output = new float[960 * 2];
        int read = chain.Read(output.AsSpan());
        Assert.Equal(output.Length, read);
    }

    [Fact]
    public void Mp3AudioWriter_ProducesValidPlayableMp3Stream()
    {
        string mp3Path = Path.Combine(_tempDir, "test_tone.mp3");
        const int sampleRate = AudioCaptureMixer.OutputSampleRate;
        const int totalFrames = sampleRate * 2;

        using (var writer = new Mp3AudioWriter(mp3Path, VideoQualityPreset.High))
        {
            float[] chunk = new float[960 * 2];
            int emitted = 0;
            while (emitted < totalFrames)
            {
                int frames = Math.Min(960, totalFrames - emitted);
                for (int i = 0; i < frames; i++)
                {
                    double t = (emitted + i) / (double)sampleRate;
                    chunk[i * 2] = 0.4f * MathF.Sin((float)(2.0 * Math.PI * 440.0 * t));
                    chunk[i * 2 + 1] = 0.4f * MathF.Sin((float)(2.0 * Math.PI * 660.0 * t));
                }
                writer.WriteAudioSamples(chunk.AsSpan(0, frames * 2), frames);
                emitted += frames;
            }
            writer.FinalizeFile();
        }

        Assert.True(File.Exists(mp3Path));
        Assert.True(new FileInfo(mp3Path).Length > 20_000);

        using FormatContext probe = FormatContext.OpenInputUrl(mp3Path);
        probe.LoadStreamInfo();
        Assert.Single(probe.Streams);
        MediaStream audioStream = probe.Streams[0];
        Assert.Equal(AVCodecID.Mp3, audioStream.Codecpar!.CodecId);
        Assert.Equal(48000, audioStream.Codecpar.SampleRate);
        Assert.Equal(2, audioStream.Codecpar.ChLayout.nb_channels);
    }

    [Fact]
    public unsafe void MkvMediaWriter_DecodedPixelsMatchFourColorQuadrants_NoGreenScreen_AndSupportsDownscaleAndMultiTrack()
    {
        string mkvPath = Path.Combine(_tempDir, "quadrant_color_verify.mkv");
        const int srcWidth = 1920;
        const int srcHeight = 1080;
        const int expectedOutWidth = 1280;
        const int expectedOutHeight = 720;
        const int fps = 30;
        const int stride = srcWidth * 4;

        nint bgraBuf = Marshal.AllocHGlobal(stride * srcHeight);
        try
        {
            byte[] pixels = new byte[stride * srcHeight];
            // Paint 4 vivid color quadrants in BGRA32:
            // Top-Left: Red (240, 20, 20), Top-Right: Blue (20, 40, 240)
            // Bottom-Left: White (245, 245, 245), Bottom-Right: Yellow (240, 230, 20)
            for (int y = 0; y < srcHeight; y++)
            {
                bool top = y < srcHeight / 2;
                for (int x = 0; x < srcWidth; x++)
                {
                    bool left = x < srcWidth / 2;
                    int idx = (y * srcWidth + x) * 4;

                    (byte r, byte g, byte b) = (top, left) switch
                    {
                        (true, true) => ((byte)240, (byte)20, (byte)20),
                        (true, false) => ((byte)20, (byte)40, (byte)240),
                        (false, true) => ((byte)245, (byte)245, (byte)245),
                        (false, false) => ((byte)240, (byte)230, (byte)20)
                    };

                    pixels[idx] = b;
                    pixels[idx + 1] = g;
                    pixels[idx + 2] = r;
                    pixels[idx + 3] = 255;
                }
            }
            Marshal.Copy(pixels, 0, bgraBuf, pixels.Length);

            using (var writer = new MkvMediaWriter(
                mkvPath,
                srcWidth,
                srcHeight,
                fps,
                VideoEncoderChoice.CpuX264,
                VideoQualityPreset.High,
                OutputResolutionLimit.Max720p,
                separateAudioTracks: true))
            {
                Assert.Equal(expectedOutWidth, writer.Width);
                Assert.Equal(expectedOutHeight, writer.Height);
                Assert.Equal(3, writer.AudioTrackCount);

                float[] mix = new float[1600 * 2];
                float[] sys = new float[1600 * 2];
                float[] mic = new float[1600 * 2];

                for (int f = 0; f < 15; f++)
                {
                    writer.WriteVideoFrameBgra(bgraBuf, stride);
                    writer.WriteAudioSamples(mix, 1600, sys, mic);
                }
                writer.FinalizeFile();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(bgraBuf);
        }

        // Open MKV, verify 1 video + 3 audio streams = 4 streams, AND decode Frame 0 back to BGRA to verify exact colors!
        using FormatContext input = FormatContext.OpenInputUrl(mkvPath);
        input.LoadStreamInfo();
        Assert.Equal(4, input.Streams.Count);

        MediaStream vStream = input.FindBestStream(AVMediaType.Video);
        Assert.Equal(expectedOutWidth, vStream.Codecpar!.Width);
        Assert.Equal(expectedOutHeight, vStream.Codecpar.Height);

        Codec decoder = Codec.FindDecoderById(vStream.Codecpar.CodecId);
        using var decCtx = new CodecContext(decoder);
        decCtx.FillParameters(vStream.Codecpar);
        decCtx.Open(decoder);

        using var packet = new Packet();
        using var decodedYuv = new Frame();
        bool gotFrame = false;

        while (input.ReadFrame(packet) == CodecResult.Success)
        {
            if (packet.StreamIndex == vStream.Index)
            {
                decCtx.SendPacket(packet);
                if (decCtx.ReceiveFrame(decodedYuv) == CodecResult.Success)
                {
                    gotFrame = true;
                    packet.Unref();
                    break;
                }
            }
            packet.Unref();
        }

        Assert.True(gotFrame, "Expected to decode at least one video frame from the MKV file.");

        // Convert decoded YUV frame back to BGRA32 and inspect pixel colors at the center of all 4 quadrants
        int outStride = expectedOutWidth * 4;
        nint decodedBgraPtr = Marshal.AllocHGlobal(outStride * expectedOutHeight);
        try
        {
            using var toBgra = new PixelConverter(
                expectedOutWidth,
                expectedOutHeight,
                (AVPixelFormat)decodedYuv.Format,
                expectedOutWidth,
                expectedOutHeight,
                AVPixelFormat.Bgra,
                SWS.Bilinear);

            byte_ptrArray8 dstData = default;
            dstData[0] = decodedBgraPtr;
            int_array8 dstStride = default;
            dstStride[0] = outStride;

            toBgra.Convert(decodedYuv.Data, decodedYuv.Linesize, expectedOutHeight, dstData, dstStride, 0);

            (byte R, byte G, byte B) SamplePixel(int x, int y)
            {
                byte* p = (byte*)decodedBgraPtr + y * outStride + x * 4;
                return (p[2], p[1], p[0]);
            }

            // Top-Left = Red (NOT green 0,135,0!)
            var tl = SamplePixel(expectedOutWidth / 4, expectedOutHeight / 4);
            Assert.InRange(tl.R, 205, 255);
            Assert.InRange(tl.G, 0, 55);
            Assert.InRange(tl.B, 0, 55);

            // Top-Right = Blue
            var tr = SamplePixel(expectedOutWidth * 3 / 4, expectedOutHeight / 4);
            Assert.InRange(tr.R, 0, 55);
            Assert.InRange(tr.G, 10, 75);
            Assert.InRange(tr.B, 205, 255);

            // Bottom-Left = White
            var bl = SamplePixel(expectedOutWidth / 4, expectedOutHeight * 3 / 4);
            Assert.InRange(bl.R, 215, 255);
            Assert.InRange(bl.G, 215, 255);
            Assert.InRange(bl.B, 215, 255);

            // Bottom-Right = Yellow
            var br = SamplePixel(expectedOutWidth * 3 / 4, expectedOutHeight * 3 / 4);
            Assert.InRange(br.R, 205, 255);
            Assert.InRange(br.G, 195, 255);
            Assert.InRange(br.B, 0, 60);
        }
        finally
        {
            Marshal.FreeHGlobal(decodedBgraPtr);
        }
    }

    [Fact]
    public void GdiScreenCapturer_CapturesLiveDesktopWithClickHighlightsEnabled()
    {
        var monitors = CaptureTargetEnumerator.GetMonitors();
        Assert.NotEmpty(monitors);

        using var capturer = new GdiScreenCapturer(
            new PixelRect(0, 0, 321, 241),
            drawCursor: true,
            targetWindowHandle: 0,
            highlightClicks: true);

        Assert.Equal(320, capturer.Width);
        Assert.Equal(240, capturer.Height);

        for (int i = 0; i < 3; i++)
        {
            bool ok = capturer.CaptureFrame();
            Assert.True(ok);
            Assert.Equal(320 * 240 * 4, capturer.GetBufferSpan().Length);
        }
    }

    [Fact]
    public async Task RecordingSessionController_ParallelRingBuffer_SimultaneousMkvAndMp3_WithPauseResumeAndAudioPreview()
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

        // Verify pre-recording audio level preview starts and stops cleanly
        controller.StartAudioPreview(settings);
        Assert.True(controller.IsAudioPreviewActive);
        await Task.Delay(150);
        _ = controller.GetPreviewAudioLevels();

        // Starting recording automatically stops preview mixer and launches ring-buffered capture
        controller.Start(settings, selectedMonitor: null, selectedWindow: null);
        Assert.False(controller.IsAudioPreviewActive);
        Assert.Equal(RecorderState.Recording, controller.State);

        await Task.Delay(500);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(350);

        controller.Pause();
        Assert.Equal(RecorderState.Paused, controller.State);

        await Task.Delay(300);
        controller.Resume();
        Assert.Equal(RecorderState.Recording, controller.State);

        await Task.Delay(550);
        IReadOnlyList<string> files = await controller.StopAsync();

        Assert.Equal(RecorderState.Idle, controller.State);
        Assert.Equal(2, files.Count);

        string mkvFile = Assert.Single(files, f => f.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase));
        string mp3File = Assert.Single(files, f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));

        Assert.True(File.Exists(mkvFile) && new FileInfo(mkvFile).Length > 4_096);
        Assert.True(File.Exists(mp3File) && new FileInfo(mp3File).Length > 4_096);

        using (FormatContext mkvProbe = FormatContext.OpenInputUrl(mkvFile))
        {
            mkvProbe.LoadStreamInfo();
            // 1 H.264 video stream + 3 AAC audio tracks (Mixed, Desktop Only, Mic Only)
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
        catch
        {
            // Ignore temp cleanup locks
        }
    }
}
