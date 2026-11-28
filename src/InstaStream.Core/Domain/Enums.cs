namespace InstaStream.Core.Domain;

public enum MediaType
{
    Video,
    Audio,
    Image,
    LiveInput,
    Stream
}

public enum PlaybackState
{
    Stopped,
    Playing,
    Paused,
    Buffering,
    Error
}

public enum TransitionType
{
    Cut,
    Fade,
    Dissolve,
    Wipe
}

public enum ScheduleType
{
    HardStart,
    SoftStart
}

public enum OutputMode
{
    DeckLink,
    NDI,
    Streaming,
    FullScreen,
    Simulated
}

public enum AspectRatioMode
{
    Letterbox,
    Crop,
    Stretch,
    Original
}

public enum AudioTrackSelection
{
    Auto,
    Track1,
    Track2,
    Track3,
    Track4
}

public enum LogLevel
{
    Debug,
    Information,
    Warning,
    Error,
    Critical
}

public enum CGElementType
{
    Text,
    Image,
    Video,
    Shape,
    Clock,
    Ticker,
    HTML,
    Subtitle
}

public enum TickerDataSourceType
{
    TextFile,
    RSS,
    CSV,
    Excel
}

public enum DeckLinkPixelFormat
{
    YUV10Bit,
    YUV8Bit,
    RGB10Bit,
    RGB8Bit
}

public enum DeckLinkVideoMode
{
    NTSC,
    PAL,
    HD1080i50,
    HD1080i5994,
    HD1080p25,
    HD1080p2997,
    HD1080p30,
    HD1080p50,
    HD1080p5994,
    HD720p50,
    HD720p5994,
    UHD2160p25,
    UHD2160p2997,
    UHD2160p30,
    UHD2160p50,
    UHD2160p5994,
    HD1080i60,
    HD1080p2398,
    HD1080p24,
    HD1080p60,
    HD720p25,
    HD720p2997,
    HD720p30,
    HD720p60,
    PAL576p50,
    NTSC480p5994,
    UHD2160p60
}

public readonly record struct VideoModeSpec(
    DeckLinkVideoMode Mode,
    int Width,
    int Height,
    double FrameRate,
    bool IsInterlaced,
    string ShortCode,
    string DisplayName);

public static class VideoModeCatalog
{
    public static IReadOnlyList<VideoModeSpec> All { get; } = new VideoModeSpec[]
    {
        // Interlaced HD (i)
        new(DeckLinkVideoMode.HD1080i50,    1920, 1080, 25.0,   true,  "1080i50",    "1080i 50 Hz (1920x1080 Interlaced PAL)"),
        new(DeckLinkVideoMode.HD1080i5994,  1920, 1080, 29.97,  true,  "1080i59.94", "1080i 59.94 Hz (1920x1080 Interlaced NTSC)"),
        new(DeckLinkVideoMode.HD1080i60,    1920, 1080, 30.0,   true,  "1080i60",    "1080i 60 Hz (1920x1080 Interlaced)"),

        // Progressive Full HD (p)
        new(DeckLinkVideoMode.HD1080p2398,  1920, 1080, 23.976, false, "1080p23.98", "1080p 23.98 Hz (1920x1080 Progressive Film)"),
        new(DeckLinkVideoMode.HD1080p24,    1920, 1080, 24.0,   false, "1080p24",    "1080p 24 Hz (1920x1080 Progressive)"),
        new(DeckLinkVideoMode.HD1080p25,    1920, 1080, 25.0,   false, "1080p25",    "1080p 25 Hz (1920x1080 Progressive PAL)"),
        new(DeckLinkVideoMode.HD1080p2997,  1920, 1080, 29.97,  false, "1080p29.97", "1080p 29.97 Hz (1920x1080 Progressive NTSC)"),
        new(DeckLinkVideoMode.HD1080p30,    1920, 1080, 30.0,   false, "1080p30",    "1080p 30 Hz (1920x1080 Progressive)"),
        new(DeckLinkVideoMode.HD1080p50,    1920, 1080, 50.0,   false, "1080p50",    "1080p 50 Hz (1920x1080 Progressive High-FPS)"),
        new(DeckLinkVideoMode.HD1080p5994,  1920, 1080, 59.94,  false, "1080p59.94", "1080p 59.94 Hz (1920x1080 Progressive)"),
        new(DeckLinkVideoMode.HD1080p60,    1920, 1080, 60.0,   false, "1080p60",    "1080p 60 Hz (1920x1080 Progressive)"),

        // Progressive HD 720 (p)
        new(DeckLinkVideoMode.HD720p25,     1280, 720,  25.0,   false, "720p25",     "720p 25 Hz (1280x720 Progressive)"),
        new(DeckLinkVideoMode.HD720p2997,   1280, 720,  29.97,  false, "720p29.97",  "720p 29.97 Hz (1280x720 Progressive)"),
        new(DeckLinkVideoMode.HD720p30,     1280, 720,  30.0,   false, "720p30",     "720p 30 Hz (1280x720 Progressive)"),
        new(DeckLinkVideoMode.HD720p50,     1280, 720,  50.0,   false, "720p50",     "720p 50 Hz (1280x720 Progressive PAL)"),
        new(DeckLinkVideoMode.HD720p5994,   1280, 720,  59.94,  false, "720p59.94",  "720p 59.94 Hz (1280x720 Progressive NTSC)"),
        new(DeckLinkVideoMode.HD720p60,     1280, 720,  60.0,   false, "720p60",     "720p 60 Hz (1280x720 Progressive)"),

        // SD Interlaced (i) & Progressive (p)
        new(DeckLinkVideoMode.PAL,          720,  576,  25.0,   true,  "576i50",     "PAL 576i 50 Hz (720x576 Interlaced SD)"),
        new(DeckLinkVideoMode.PAL576p50,    720,  576,  50.0,   false, "576p50",     "PAL 576p 50 Hz (720x576 Progressive SD)"),
        new(DeckLinkVideoMode.NTSC,         720,  486,  29.97,  true,  "486i59.94",  "NTSC 486i 59.94 Hz (720x486 Interlaced SD)"),
        new(DeckLinkVideoMode.NTSC480p5994, 720,  486,  59.94,  false, "486p59.94",  "NTSC 486p 59.94 Hz (720x486 Progressive SD)"),

        // 4K UHD Progressive (p)
        new(DeckLinkVideoMode.UHD2160p25,   3840, 2160, 25.0,   false, "2160p25",    "4K UHD 2160p 25 Hz (3840x2160 Progressive)"),
        new(DeckLinkVideoMode.UHD2160p2997, 3840, 2160, 29.97,  false, "2160p29.97", "4K UHD 2160p 29.97 Hz (3840x2160 Progressive)"),
        new(DeckLinkVideoMode.UHD2160p30,   3840, 2160, 30.0,   false, "2160p30",    "4K UHD 2160p 30 Hz (3840x2160 Progressive)"),
        new(DeckLinkVideoMode.UHD2160p50,   3840, 2160, 50.0,   false, "2160p50",    "4K UHD 2160p 50 Hz (3840x2160 Progressive)"),
        new(DeckLinkVideoMode.UHD2160p5994, 3840, 2160, 59.94,  false, "2160p59.94", "4K UHD 2160p 59.94 Hz (3840x2160 Progressive)"),
        new(DeckLinkVideoMode.UHD2160p60,   3840, 2160, 60.0,   false, "2160p60",    "4K UHD 2160p 60 Hz (3840x2160 Progressive)")
    };

    private static readonly Dictionary<DeckLinkVideoMode, VideoModeSpec> ByMode = BuildLookup();

    private static Dictionary<DeckLinkVideoMode, VideoModeSpec> BuildLookup()
    {
        var map = new Dictionary<DeckLinkVideoMode, VideoModeSpec>();
        foreach (var spec in All) map[spec.Mode] = spec;
        return map;
    }

    public static VideoModeSpec Resolve(DeckLinkVideoMode mode) =>
        ByMode.TryGetValue(mode, out var spec)
            ? spec
            : new VideoModeSpec(DeckLinkVideoMode.HD1080p25, 1920, 1080, 25.0, false, "1080p25", "1080p 25 Hz (1920x1080 Progressive PAL)");
}