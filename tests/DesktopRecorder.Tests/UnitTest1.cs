using Sdcb.FFmpeg.Codecs;
using Sdcb.FFmpeg.Formats;
using Xunit.Abstractions;

namespace DesktopRecorder.Tests;

public class CodecCapabilitiesTests(ITestOutputHelper output)
{
    [Fact]
    public void BundledFFmpeg_HasRequiredEncodersAndMuxers()
    {
        foreach (string name in new[] { "libx264", "libx265", "libsvtav1", "h264_mf", "h264_amf", "mpeg4", "libmp3lame", "aac", "libopus" })
        {
            try
            {
                Codec? encoder = Codec.FindEncoderByName(name);
                output.WriteLine(encoder is { } c
                    ? $"Encoder '{name}': AVAILABLE ({c.LongName})"
                    : $"Encoder '{name}': null");
            }
            catch (Exception ex)
            {
                output.WriteLine($"Encoder '{name}': missing ({ex.Message})");
            }
        }

        OutputFormat? mkv = OutputFormat.Guess("matroska");
        OutputFormat? mp3 = OutputFormat.Guess("mp3");
        Assert.NotNull(mkv);
        Assert.NotNull(mp3);
        Assert.NotNull(Codec.FindEncoderByName("libx264"));
        Assert.NotNull(Codec.FindEncoderByName("libmp3lame"));
    }
}
