using System.Runtime.InteropServices;
using DesktopRecorder.Audio;
using DesktopRecorder.Capture;
using DesktopRecorder.Encoding;
using DesktopRecorder.Models;
using DesktopRecorder.Services;
using NAudio.Wave;
using Sdcb.FFmpeg.Formats;
using Sdcb.FFmpeg.Raw;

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
    public void PixelRect_NormalizesOddAndUndersizedDimensions()
    {
        var rect = new PixelRect(15, 25, 733, 415);
        PixelRect normalized = rect.NormalizeForYuv420();

        Assert.Equal(15, normalized.X);
        Assert.Equal(25, normalized.Y);
        Assert.Equal(732, normalized.Width);
        Assert.Equal(414, normalized.Height);
        Assert.Equal(0, normalized.Width % 2);
        Assert.Equal(0, normalized.Height % 2);

        PixelRect tiny = new PixelRect(0, 0, 5, 7).NormalizeForYuv420();
        Assert.Equal(32, tiny.Width);
        Assert.Equal(32, tiny.Height);
    }

    [Theory]
    [InlineData("F9", 0u)]
    [InlineData("F10", 0u)]
    [InlineData("Ctrl+Alt+R", 0x0002u | 0x0001u)]
    [InlineData("Ctrl+Shift+P", 0x0002u | 0x0004u)]
    public void GlobalHotkeyService_ParsesShortcutStrings(string spec, uint expectedMod)
    {
        bool ok = GlobalHotkeyService.TryParseHotkey(spec, out uint mod, out uint vk);
        Assert.True(ok);
        Assert.Equal(expectedMod, mod);
        Assert.NotEqual(0u, vk);
    }

    [Fact]
    public void AudioNormalization_Downmixes7Point1SurroundAndResamplesTo48kStereo()
    {
        // Simulate a 44.1 kHz 8-channel (7.1 surround) audio endpoint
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
        const int totalFrames = sampleRate * 2; // 2.0 seconds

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
    public void MkvMediaWriter_ProducesValidH264VideoAndAacAudioMkv()
    {
        string mkvPath = Path.Combine(_tempDir, "test_video.mkv");
        const int width = 640;
        const int height = 360;
        const int fps = 30;
        const int stride = width * 4;

        nint bgraBuf = Marshal.AllocHGlobal(stride * height);
        try
        {
            using (var writer = new MkvMediaWriter(
                mkvPath,
                width,
                height,
                fps,
                VideoEncoderChoice.CpuX264,
                VideoQualityPreset.Balanced))
            {
                byte[] row = new byte[stride * height];
                float[] audioChunk = new float[(AudioCaptureMixer.OutputSampleRate / fps) * 2]; // 1600 stereo frames per 30fps frame

                for (int frameIdx = 0; frameIdx < 45; frameIdx++)
                {
                    // Animated gradient frame
                    for (int y = 0; y < height; y++)
                    {
                        for (int x = 0; x < width; x++)
                        {
                            int idx = (y * width + x) * 4;
                            row[idx] = (byte)((x + frameIdx * 5) & 0xFF);     // B
                            row[idx + 1] = (byte)((y + frameIdx * 3) & 0xFF); // G
                            row[idx + 2] = (byte)((frameIdx * 4) & 0xFF);     // R
                            row[idx + 3] = 255;                               // A
                        }
                    }
                    Marshal.Copy(row, 0, bgraBuf, row.Length);
                    writer.WriteVideoFrameBgra(bgraBuf, stride);

                    for (int s = 0; s < 1600; s++)
                    {
                        double t = (frameIdx * 1600 + s) / 48000.0;
                        float val = 0.25f * MathF.Sin((float)(2.0 * Math.PI * 523.25 * t));
                        audioChunk[s * 2] = val;
                        audioChunk[s * 2 + 1] = val;
                    }
                    writer.WriteAudioSamples(audioChunk, 1600);
                }

                writer.FinalizeFile();
                Assert.Equal(45, writer.EncodedVideoFrames);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(bgraBuf);
        }

        Assert.True(File.Exists(mkvPath));
        Assert.True(new FileInfo(mkvPath).Length > 10_000);

        using FormatContext probe = FormatContext.OpenInputUrl(mkvPath);
        probe.LoadStreamInfo();
        Assert.Equal(2, probe.Streams.Count);

        MediaStream vStream = probe.FindBestStream(AVMediaType.Video);
        Assert.Equal(AVCodecID.H264, vStream.Codecpar!.CodecId);
        Assert.Equal(width, vStream.Codecpar.Width);
        Assert.Equal(height, vStream.Codecpar.Height);

        MediaStream aStream = probe.FindBestStream(AVMediaType.Audio);
        Assert.Equal(AVCodecID.Aac, aStream.Codecpar!.CodecId);
        Assert.Equal(48000, aStream.Codecpar.SampleRate);
    }

    [Fact]
    public void GdiScreenCapturer_CapturesLiveDesktopWithOddRegionNormalized()
    {
        var monitors = CaptureTargetEnumerator.GetMonitors();
        Assert.NotEmpty(monitors);

        using var capturer = new GdiScreenCapturer(new PixelRect(0, 0, 321, 241), drawCursor: true);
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
    public async Task RecordingSessionController_SimultaneousMkvAndMp3_WithPauseAndResume()
    {
        using var controller = new RecordingSessionController();
        var settings = new RecordingSettings
        {
            OutputMode = RecordingOutputMode.BothMkvAndMp3,
            CaptureSource = CaptureSourceType.CustomRegion,
            CustomRegion = new PixelRect(0, 0, 640, 360),
            VideoEncoder = VideoEncoderChoice.CpuX264,
            Quality = VideoQualityPreset.Balanced,
            FrameRate = 30,
            CaptureCursor = true,
            RecordSystemAudio = true,
            RecordMicrophone = true,
            OutputDirectory = _tempDir
        };

        controller.Start(settings, selectedMonitor: null, selectedWindow: null);
        Assert.Equal(RecorderState.Recording, controller.State);

        await Task.Delay(500);
        // Stress-test native SafeHandle rooting under forced full GC mid-recording
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        await Task.Delay(400);

        controller.Pause();
        Assert.Equal(RecorderState.Paused, controller.State);

        await Task.Delay(350);
        controller.Resume();
        Assert.Equal(RecorderState.Recording, controller.State);

        await Task.Delay(600);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        IReadOnlyList<string> files = await controller.StopAsync();

        Assert.Equal(RecorderState.Idle, controller.State);
        Assert.Equal(2, files.Count);

        string mkvFile = Assert.Single(files, f => f.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase));
        string mp3File = Assert.Single(files, f => f.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase));

        Assert.True(File.Exists(mkvFile) && new FileInfo(mkvFile).Length > 4_096);
        Assert.True(File.Exists(mp3File) && new FileInfo(mp3File).Length > 4_096);

        // Verify both containers open and demux cleanly via FFmpeg
        using (FormatContext mkvProbe = FormatContext.OpenInputUrl(mkvFile))
        {
            mkvProbe.LoadStreamInfo();
            Assert.Equal(2, mkvProbe.Streams.Count);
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
