using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopRecorder.Models;

public enum RecordingOutputMode
{
    VideoAndAudioMkv,
    AudioOnlyMp3,
    BothMkvAndMp3
}

public enum CaptureSourceType
{
    Monitor,
    AllMonitors,
    Window,
    CustomRegion
}

public enum VideoEncoderChoice
{
    CpuX264,
    CpuHevc,
    MediaFoundationH264,
    AmdAmfH264
}

public enum VideoQualityPreset
{
    High,
    Balanced,
    Lightweight
}

public enum OutputResolutionLimit
{
    Native,
    Max1080p,
    Max720p
}

public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public bool IsValid => Width >= 16 && Height >= 16;

    /// <summary>
    /// Ensures dimensions are at least 32x32 and strictly divisible by 2 for YUV420P H.264/HEVC encoding.
    /// </summary>
    public PixelRect NormalizeForYuv420()
    {
        int w = Math.Max(32, Width);
        int h = Math.Max(32, Height);
        if ((w & 1) != 0) w--;
        if ((h & 1) != 0) h--;
        return new PixelRect(X, Y, w, h);
    }

    public static (int OutWidth, int OutHeight) ComputeScaledDimensions(
        int sourceWidth,
        int sourceHeight,
        OutputResolutionLimit limit)
    {
        int srcW = Math.Max(32, sourceWidth & ~1);
        int srcH = Math.Max(32, sourceHeight & ~1);

        (int maxW, int maxH) = limit switch
        {
            OutputResolutionLimit.Max1080p => (1920, 1080),
            OutputResolutionLimit.Max720p => (1280, 720),
            _ => (int.MaxValue, int.MaxValue)
        };

        // Allow portrait or landscape monitors without over-shrinking
        int srcLong = Math.Max(srcW, srcH);
        int srcShort = Math.Min(srcW, srcH);
        int limitLong = Math.Max(maxW, maxH);
        int limitShort = Math.Min(maxW, maxH);

        if (srcLong <= limitLong && srcShort <= limitShort)
        {
            return (srcW, srcH);
        }

        double scale = Math.Min((double)limitLong / srcLong, (double)limitShort / srcShort);
        int outW = Math.Max(32, (int)Math.Round(srcW * scale));
        int outH = Math.Max(32, (int)Math.Round(srcH * scale));
        if ((outW & 1) != 0) outW--;
        if ((outH & 1) != 0) outH--;
        return (outW, outH);
    }

    public override string ToString() => $"{Width}×{Height} at ({X}, {Y})";
}

public sealed record MonitorTarget(
    string DeviceName,
    string FriendlyName,
    PixelRect Bounds,
    bool IsPrimary)
{
    public string DisplayLabel => IsPrimary
        ? $"{FriendlyName} ({Bounds.Width}×{Bounds.Height}) [Primary]"
        : $"{FriendlyName} ({Bounds.Width}×{Bounds.Height})";
}

public sealed record WindowTarget(
    nint Handle,
    string Title,
    string ProcessName,
    PixelRect Bounds)
{
    public string DisplayLabel => string.IsNullOrWhiteSpace(ProcessName)
        ? $"{Title} ({Bounds.Width}×{Bounds.Height})"
        : $"[{ProcessName}] {Title} ({Bounds.Width}×{Bounds.Height})";
}

public sealed record AudioDeviceItem(
    string? Id,
    string Name,
    bool IsDefault)
{
    public string DisplayLabel => IsDefault ? $"{Name} (Default)" : Name;
}

public sealed class RecordingSettings
{
    public RecordingOutputMode OutputMode { get; set; } = RecordingOutputMode.VideoAndAudioMkv;
    public CaptureSourceType CaptureSource { get; set; } = CaptureSourceType.Monitor;
    public string? SelectedMonitorDeviceName { get; set; }
    public PixelRect CustomRegion { get; set; } = new(100, 100, 1280, 720);

    public VideoEncoderChoice VideoEncoder { get; set; } = VideoEncoderChoice.CpuX264;
    public VideoQualityPreset Quality { get; set; } = VideoQualityPreset.Balanced;
    public OutputResolutionLimit ResolutionLimit { get; set; } = OutputResolutionLimit.Native;
    public int FrameRate { get; set; } = 30;
    public bool CaptureCursor { get; set; } = true;
    public bool HighlightMouseClicks { get; set; } = false;
    public bool IsolateWindowCapture { get; set; } = true;

    public bool RecordSystemAudio { get; set; } = true;
    public string? SystemAudioDeviceId { get; set; }
    public float SystemAudioVolume { get; set; } = 1.0f;

    public bool RecordMicrophone { get; set; } = true;
    public string? MicrophoneDeviceId { get; set; }
    public float MicrophoneVolume { get; set; } = 1.0f;
    public bool SeparateAudioTracksInMkv { get; set; } = false;

    public string OutputDirectory { get; set; } = GetDefaultOutputDirectory();
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool MinimizeToTrayOnRecord { get; set; } = false;
    public bool ExcludeRecorderFromCapture { get; set; } = true;
    public bool ShowRegionBorderOverlay { get; set; } = true;
    public bool CountdownBeforeRecord { get; set; } = false;

    public string StartStopHotkey { get; set; } = "F9";
    public string PauseResumeHotkey { get; set; } = "F10";

    public static string GetDefaultOutputDirectory()
    {
        string videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(videos))
        {
            videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        return Path.Combine(videos, "DesktopRecorder");
    }

    private static string GetSettingsFilePath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(appData, "DesktopRecorder", "settings.json");
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static RecordingSettings Load()
    {
        try
        {
            string path = GetSettingsFilePath();
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                RecordingSettings? loaded = JsonSerializer.Deserialize<RecordingSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.OutputDirectory))
                    {
                        loaded.OutputDirectory = GetDefaultOutputDirectory();
                    }
                    loaded.FrameRate = Math.Clamp(loaded.FrameRate, 10, 60);
                    loaded.SystemAudioVolume = Math.Clamp(loaded.SystemAudioVolume, 0f, 2f);
                    loaded.MicrophoneVolume = Math.Clamp(loaded.MicrophoneVolume, 0f, 2f);
                    if (string.IsNullOrWhiteSpace(loaded.StartStopHotkey))
                    {
                        loaded.StartStopHotkey = "F9";
                    }
                    if (string.IsNullOrWhiteSpace(loaded.PauseResumeHotkey))
                    {
                        loaded.PauseResumeHotkey = "F10";
                    }
                    return loaded;
                }
            }
        }
        catch
        {
            // Ignore malformed settings file and fall back to safe defaults
        }

        return new RecordingSettings();
    }

    public void Save()
    {
        try
        {
            string path = GetSettingsFilePath();
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string json = JsonSerializer.Serialize(this, JsonOptions);
            File.WriteAllText(path, json);
        }
        catch
        {
            // Non-fatal if disk is read-only
        }
    }
}
