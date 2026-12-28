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

/// <summary>
/// Headless unit and media-pipeline integration tests that run in GitHub Actions CI
/// without requiring an interactive display session or physical audio devices.
/// </summary>
public class HeadlessMediaAndReliabilityTests : IDisposable
{
    private readonly string _tempDir;

    public HeadlessMediaAndReliabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DesktopRecorderHeadlessTests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    private sealed class ConstantFrameSampleProvider(WaveFormat format, float[] singleFrameValues) : ISampleProvider
    {
        public WaveFormat WaveFormat => format;

        public int Read(Span<float> buffer)
        {
            int ch = format.Channels;
            int frames = buffer.Length / ch;
            for (int f = 0; f < frames; f++)
            {
                for (int c = 0; c < ch; c++)
                {
                    buffer[f * ch + c] = singleFrameValues[c];
                }
            }
            return frames * ch;
        }
    }

    [Fact]
    public void PixelRect_NormalizesAndDownscalesHighDpiDimensionsAccurately()
    {
        var rect = new PixelRect(15, 25, 733, 415);
        PixelRect normalized = rect.NormalizeForYuv420();
        Assert.Equal(732, normalized.Width);
        Assert.Equal(414, normalized.Height);

        var (w1080, h1080) = PixelRect.ComputeScaledDimensions(2880, 1800, OutputResolutionLimit.Max1080p);
        Assert.Equal(1728, w1080);
        Assert.Equal(1080, h1080);

        var (w720, h720) = PixelRect.ComputeScaledDimensions(2880, 1800, OutputResolutionLimit.Max720p);
        Assert.Equal(1152, w720);
        Assert.Equal(720, h720);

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
    public async Task SettingsSaveDebouncer_CoalescesRapidSliderUpdatesIntoSingleWrite()
    {
        int saveCount = 0;
        using var debouncer = new SettingsSaveDebouncer(() => Interlocked.Increment(ref saveCount), debounceMs: 90);

        for (int i = 0; i < 40; i++)
        {
            debouncer.ScheduleSave();
        }

        Assert.Equal(0, Volatile.Read(ref saveCount));
        await Task.Delay(220);
        Assert.Equal(1, Volatile.Read(ref saveCount));

        // Verify immediate synchronous flush on demand
        debouncer.ScheduleSave();
        debouncer.FlushNow();
        Assert.Equal(2, Volatile.Read(ref saveCount));
    }

    [Fact]
    public void MultiChannelToStereo_Quad4Point0_RoutesRearLeftOnlyToLeftChannel()
    {
        // 4.0 Quadraphonic: [FL, FR, BL, BR] — Ch2 is Rear-Left, NOT Front-Center!
        var quadFmt = WaveFormat.CreateIeeeFloatWaveFormat(48000, 4);
        var src = new ConstantFrameSampleProvider(quadFmt, [0f, 0f, 1.0f, 0f]);
        var downmix = new MultiChannelToStereoSampleProvider(src);

        float[] stereo = new float[8];
        int read = downmix.Read(stereo);
        Assert.Equal(8, read);

        Assert.InRange(stereo[0], 0.70f, 0.72f); // Left receives 0.7071 * BL
        Assert.Equal(0f, stereo[1], 4);          // Right receives 0 (not center-panned!)
    }

    [Fact]
    public void MultiChannelToStereo_7Point1_PreservesBothRearAndSideChannels()
    {
        // 7.1 Surround: [FL(0), FR(1), FC(2), LFE(3), BL(4), BR(5), SL(6), SR(7)]
        var fmt71 = WaveFormat.CreateIeeeFloatWaveFormat(48000, 8);

        // Test Side-Left (Ch6)
        var slProvider = new MultiChannelToStereoSampleProvider(
            new ConstantFrameSampleProvider(fmt71, [0f, 0f, 0f, 0f, 0f, 0f, 1.0f, 0f]));
        float[] slOut = new float[4];
        slProvider.Read(slOut);
        Assert.InRange(slOut[0], 0.70f, 0.72f);
        Assert.Equal(0f, slOut[1], 4);

        // Test Side-Right (Ch7)
        var srProvider = new MultiChannelToStereoSampleProvider(
            new ConstantFrameSampleProvider(fmt71, [0f, 0f, 0f, 0f, 0f, 0f, 0f, 1.0f]));
        float[] srOut = new float[4];
        srProvider.Read(srOut);
        Assert.Equal(0f, srOut[0], 4);
        Assert.InRange(srOut[1], 0.70f, 0.72f);
    }

    [Fact]
    public void DriftCompensatedStereoQueue_CompensatesFastAndSlowClocksWithoutOverflowOrUnderrun()
    {
        const int wallClockChunk = 960; // 20 ms @ 48 kHz
        float[] outBuf = new float[wallClockChunk * 2];

        // 1. Simulate +2,500 ppm fast hardware audio clock (962-963 frames arriving every 20 ms) over 2,000 ticks (40s)
        var fastQueue = new DriftCompensatedStereoQueue();
        float[] fastIn = new float[963 * 2];
        Array.Fill(fastIn, 0.25f);
        fastQueue.EnqueueInterleaved(new float[2400 * 2], 2400); // Seed target 50 ms cushion

        for (int tick = 0; tick < 2000; tick++)
        {
            int produced = (tick % 2 == 0) ? 962 : 963;
            fastQueue.EnqueueInterleaved(fastIn.AsSpan(0, produced * 2), produced);
            fastQueue.PullDriftCompensated(outBuf, wallClockChunk, receivedNewInputThisTick: true);
        }

        Assert.True(fastQueue.CurrentRateRatio > 1.0005, $"Expected >1.0 consumption ratio for fast clock, got {fastQueue.CurrentRateRatio}");
        Assert.InRange(fastQueue.BufferedFrames, 1500, 12000); // Stabilized well below 19,200 overflow ceiling

        // 2. Simulate -2,500 ppm slow hardware audio clock (957-958 frames arriving every 20 ms) over 2,000 ticks (40s)
        var slowQueue = new DriftCompensatedStereoQueue();
        float[] slowIn = new float[958 * 2];
        Array.Fill(slowIn, 0.35f);
        float[] seed = new float[2400 * 2];
        Array.Fill(seed, 0.35f);
        slowQueue.EnqueueInterleaved(seed, 2400);

        for (int tick = 0; tick < 2000; tick++)
        {
            int produced = (tick % 2 == 0) ? 958 : 957;
            slowQueue.EnqueueInterleaved(slowIn.AsSpan(0, produced * 2), produced);
            slowQueue.PullDriftCompensated(outBuf, wallClockChunk, receivedNewInputThisTick: true);

            // Verify no zero-fill underrun dropouts occurred
            Assert.InRange(outBuf[wallClockChunk * 2 - 1], 0.30f, 0.40f);
        }

        Assert.True(slowQueue.CurrentRateRatio < 0.9995, $"Expected <1.0 consumption ratio for slow clock, got {slowQueue.CurrentRateRatio}");
        Assert.InRange(slowQueue.BufferedFrames, 300, 3000);
    }

    [Fact]
    public void VideoFrameRingBuffer_OverflowDropsOldestSlotsAndPreservesWallClockPtsIndex()
    {
        const int stride = 64 * 4;
        const int height = 64;
        using var ring = new VideoFrameRingBuffer(stride, height);
        nint dummyFrame = Marshal.AllocHGlobal(stride * height);

        try
        {
            for (long pts = 0; pts < 10; pts++)
            {
                ring.EnqueueFrame(dummyFrame, ptsIndex: pts, hasNewPixels: true);
            }

            // 10 frames pushed into 3-slot buffer -> 7 oldest frames dropped, 3 newest wall-clock timestamps retained
            Assert.Equal(7, ring.DroppedFrames);

            var observedPts = new List<long>();
            while (ring.TryWaitAndAcquireReadSlot(5, out int slot, out _, out long pts, out _))
            {
                observedPts.Add(pts);
                ring.ReleaseReadSlot(slot);
            }

            Assert.Equal([7L, 8L, 9L], observedPts);
        }
        finally
        {
            Marshal.FreeHGlobal(dummyFrame);
        }
    }

    [Fact]
    public void MkvMediaWriter_DroppedFramesPreserveExactWallClockTimestampAndAudioSync()
    {
        // Simulate a 2.00-second recording @ 30 FPS (PTS indices 0..59) where frames 10..39 (1.0 full second!)
        // were dropped due to a heavy stall. Video timeline must still span ~2.00s (not shrink to 1.00s!).
        string mkvPath = Path.Combine(_tempDir, "dropped_frame_sync.mkv");
        const int width = 320;
        const int height = 240;
        const int fps = 30;
        const int stride = width * 4;

        nint bgraBuf = Marshal.AllocHGlobal(stride * height);
        try
        {
            byte[] fill = new byte[stride * height];
            Array.Fill<byte>(fill, 180);
            Marshal.Copy(fill, 0, bgraBuf, fill.Length);

            using (var writer = new MkvMediaWriter(
                mkvPath,
                width,
                height,
                fps,
                VideoEncoderChoice.CpuX264,
                VideoQualityPreset.Balanced))
            {
                for (long pts = 0; pts < 60; pts++)
                {
                    if (pts >= 10 && pts < 40)
                    {
                        // Simulate 30 dropped frames (1.0 second stall)
                        continue;
                    }
                    writer.WriteVideoFrameBgra(bgraBuf, stride, ptsIndex: pts);
                }

                // Write full 2.00 seconds (96,000 stereo frames) of audio
                float[] audio = new float[960 * 2];
                for (int chunk = 0; chunk < 100; chunk++)
                {
                    writer.WriteAudioSamples(audio, 960);
                }

                writer.FinalizeFile(finalPtsIndex: 59);
                Assert.Equal(30, writer.EncodedVideoFrames);
                Assert.Equal(59, writer.LastVideoPts);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(bgraBuf);
        }

        // Demux MKV and verify the final video packet PTS corresponds to 59/30s (~1.967s), NOT 29/30s (~0.967s)!
        using FormatContext input = FormatContext.OpenInputUrl(mkvPath);
        input.LoadStreamInfo();
        MediaStream vStream = input.FindBestStream(AVMediaType.Video);
        double tbSec = vStream.TimeBase.Num / (double)vStream.TimeBase.Den;

        using var pkt = new Packet();
        long maxVideoPts = 0;
        int videoPacketCount = 0;

        while (input.ReadFrame(pkt) == CodecResult.Success)
        {
            if (pkt.StreamIndex == vStream.Index)
            {
                videoPacketCount++;
                if (pkt.Pts > maxVideoPts)
                {
                    maxVideoPts = pkt.Pts;
                }
            }
            pkt.Unref();
        }

        Assert.Equal(30, videoPacketCount);
        double lastVideoTimestampSeconds = maxVideoPts * tbSec;
        Assert.InRange(lastVideoTimestampSeconds, 1.93, 2.01);
    }

    [Fact]
    public unsafe void MkvMediaWriter_TagsBt709ColorSpaceAndDecodesAccurateQuadrantColors()
    {
        string mkvPath = Path.Combine(_tempDir, "bt709_quadrant_verify.mkv");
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
                float[] silence = new float[1600 * 2];
                for (int f = 0; f < 10; f++)
                {
                    writer.WriteVideoFrameBgra(bgraBuf, stride, ptsIndex: f);
                    writer.WriteAudioSamples(silence, 1600, silence, silence);
                }
                writer.FinalizeFile();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(bgraBuf);
        }

        using FormatContext input = FormatContext.OpenInputUrl(mkvPath);
        input.LoadStreamInfo();
        Assert.Equal(4, input.Streams.Count);

        MediaStream vStream = input.FindBestStream(AVMediaType.Video);
        Assert.Equal(AVColorSpace.Bt709, vStream.Codecpar!.ColorSpace);
        Assert.Equal(AVColorPrimaries.Bt709, vStream.Codecpar.ColorPrimaries);
        Assert.Equal(AVColorTransferCharacteristic.Bt709, vStream.Codecpar.ColorTrc);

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

        Assert.True(gotFrame);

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

            int* bt709 = ffmpeg.sws_getCoefficients((int)SWS_CS.Itu709);
            ffmpeg.sws_setColorspaceDetails((SwsContext*)toBgra, bt709, 0, bt709, 1, 0, 1 << 16, 1 << 16);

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

            var tl = SamplePixel(expectedOutWidth / 4, expectedOutHeight / 4);
            Assert.InRange(tl.R, 220, 255);
            Assert.InRange(tl.G, 5, 38);
            Assert.InRange(tl.B, 5, 38);

            var tr = SamplePixel(expectedOutWidth * 3 / 4, expectedOutHeight / 4);
            Assert.InRange(tr.R, 5, 38);
            Assert.InRange(tr.G, 25, 58);
            Assert.InRange(tr.B, 220, 255);

            var bl = SamplePixel(expectedOutWidth / 4, expectedOutHeight * 3 / 4);
            Assert.InRange(bl.R, 230, 255);
            Assert.InRange(bl.G, 230, 255);
            Assert.InRange(bl.B, 230, 255);

            var br = SamplePixel(expectedOutWidth * 3 / 4, expectedOutHeight * 3 / 4);
            Assert.InRange(br.R, 220, 255);
            Assert.InRange(br.G, 210, 250);
            Assert.InRange(br.B, 5, 42);
        }
        finally
        {
            Marshal.FreeHGlobal(decodedBgraPtr);
        }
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
        Assert.Equal(AVCodecID.Mp3, probe.Streams[0].Codecpar!.CodecId);
    }

    [Fact]
    public async Task AudioCaptureMixer_PropagatesDownstreamWriteFailureWithoutSwallowing()
    {
        using var mixer = new AudioCaptureMixer(
            enableSystemAudio: false,
            systemDeviceId: null,
            systemVolume: 1.0f,
            enableMicrophone: false,
            microphoneDeviceId: null,
            microphoneVolume: 1.0f);

        var tcs = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        mixer.AudioSamplesAvailable += (_, _, _, _) => throw new IOException("Simulated disk full ENOSPC");
        mixer.AudioWriteFailed += ex => tcs.TrySetResult(ex);

        mixer.Start();
        Exception caught = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        mixer.Stop();

        Assert.IsType<IOException>(caught);
        Assert.Contains("ENOSPC", caught.Message);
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
