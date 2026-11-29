using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.IO;

namespace InstaStream.Core.Domain;

public class MediaItem
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(500)]
    public string Name { get; set; } = string.Empty;

    [Required, MaxLength(2000)]
    public string FilePath { get; set; } = string.Empty;

    public MediaType MediaType { get; set; }

    public TimeSpan Duration { get; set; }

    public long FileSize { get; set; }

    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double FrameRate { get; set; }
    public double AspectRatio { get; set; }

    public TimeSpan InPoint { get; set; } = TimeSpan.Zero;
    public TimeSpan OutPoint { get; set; } = TimeSpan.Zero;
    public bool HasValidOutPoint { get; set; } = false;

    public AspectRatioMode AspectRatioMode { get; set; } = AspectRatioMode.Letterbox;
    public AudioTrackSelection AudioTrack { get; set; } = AudioTrackSelection.Auto;
    public double AudioGainDb { get; set; } = 0.0;
    public double LoudnessLufs { get; set; } = -23.0;

    public string? Tags { get; set; }
    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;

    public bool IsMissing { get; set; } = false;
    public bool IsCorrupt { get; set; } = false;
    public string? ErrorMessage { get; set; }

    [NotMapped]
    public bool IsValid => !IsMissing && !IsCorrupt;

    [NotMapped]
    public string? ThumbnailPath { get; set; }

    public MediaItem Clone()
    {
        return new MediaItem
        {
            Name = Name,
            FilePath = FilePath,
            MediaType = MediaType,
            Duration = Duration,
            FileSize = FileSize,
            VideoCodec = VideoCodec,
            AudioCodec = AudioCodec,
            Width = Width,
            Height = Height,
            FrameRate = FrameRate,
            AspectRatio = AspectRatio,
            InPoint = InPoint,
            OutPoint = OutPoint,
            HasValidOutPoint = HasValidOutPoint,
            AspectRatioMode = AspectRatioMode,
            AudioTrack = AudioTrack,
            AudioGainDb = AudioGainDb,
            LoudnessLufs = LoudnessLufs,
            Tags = Tags,
            Notes = Notes,
            ThumbnailPath = ThumbnailPath
        };
    }
}

public class Playlist
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public bool Loop { get; set; } = false;
    public bool AutoPlayNext { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;

    public virtual ICollection<PlaylistItem> Items { get; set; } = new List<PlaylistItem>();

    public TimeSpan TotalDuration
    {
        get
        {
            if (Items == null) return TimeSpan.Zero;
            var total = TimeSpan.Zero;
            foreach (var item in Items)
            {
                if (item.MediaItem != null && item.MediaItem.IsValid)
                {
                    total += item.EffectiveDuration;
                }
            }
            return total;
        }
    }

    public int ValidItemCount => Items?.Count(i => i.MediaItem != null && i.MediaItem.IsValid) ?? 0;
}

public class PlaylistItem
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid PlaylistId { get; set; }
    public virtual Playlist? Playlist { get; set; }

    public Guid MediaItemId { get; set; }
    public virtual MediaItem? MediaItem { get; set; }

    public int Order { get; set; }

    public TransitionType Transition { get; set; } = TransitionType.Cut;
    public TimeSpan TransitionDuration { get; set; } = TimeSpan.FromSeconds(1);

    public Guid? CGTemplateId { get; set; }
    public virtual CGTemplate? CGTemplate { get; set; }

    public string? Notes { get; set; }

    [NotMapped]
    public TimeSpan? FixedStartTime { get; set; }

    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    public TimeSpan EffectiveDuration => MediaItem?.HasValidOutPoint == true && MediaItem.OutPoint > MediaItem.InPoint
        ? MediaItem.OutPoint - MediaItem.InPoint
        : MediaItem?.Duration ?? TimeSpan.Zero;
}

public class CGTemplate
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }
    public string JsonData { get; set; } = "{}";

    public string? ThumbnailPath { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;

    public virtual ICollection<PlaylistItem> PlaylistItems { get; set; } = new List<PlaylistItem>();
}

public class ScheduleEntry
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    public Guid PlaylistId { get; set; }
    public virtual Playlist? Playlist { get; set; }

    public DateTime StartTime { get; set; }
    public DateTime? EndTime { get; set; }

    public ScheduleType ScheduleType { get; set; } = ScheduleType.HardStart;

    public bool IsRecurring { get; set; } = false;
    public string? RecurrencePattern { get; set; }

    public DayOfWeek[]? RecurrenceDays { get; set; }

    public bool IsActive { get; set; } = true;

    public int Priority { get; set; } = 0;

    public string? Notes { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}

public class AdBreak
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(200)]
    public string Name { get; set; } = string.Empty;

    public Guid PlaylistId { get; set; }
    public virtual Playlist? AdPlaylist { get; set; }

    public TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromMinutes(3);

    public DateTime? FixedStartTime { get; set; }

    public bool IsEnabled { get; set; } = true;

    public int RotationMode { get; set; } = 0;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}

public class ChannelSettings
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(100)]
    public string ChannelName { get; set; } = "Insta Stream";

    public DeckLinkVideoMode VideoMode { get; set; } = DeckLinkVideoMode.HD1080i50;
    public DeckLinkPixelFormat PixelFormat { get; set; } = DeckLinkPixelFormat.YUV10Bit;

    public bool EnableFillKey { get; set; } = false;
    public int FillDeviceIndex { get; set; } = 0;
    public int KeyDeviceIndex { get; set; } = 1;

    public bool EnableGenlock { get; set; } = false;
    public bool EnableTimecodeOutput { get; set; } = false;

    public int EmbeddedAudioChannels { get; set; } = 8;
    public int[]? AudioChannelMap { get; set; }

    public string MediaRootPath { get; set; } = string.Empty;
    public string ThumbnailCachePath { get; set; } = string.Empty;
    public string TranscodeTempPath { get; set; } = string.Empty;
    public string LogPath { get; set; } = string.Empty;

    public bool AutoStartOnBoot { get; set; } = false;
    public bool ResumeAfterCrash { get; set; } = true;

    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "Classic";

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}

public class OutputDeviceSettings
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    public OutputMode Mode { get; set; }

    public int DeviceIndex { get; set; } = 0;
    public string? DeviceName { get; set; }

    public string? StreamingUrl { get; set; }
    public string? StreamKey { get; set; }
    public int StreamingBitrate { get; set; } = 5000000;
    public string? StreamingCodec { get; set; } = "libx264";
    public string? StreamingPreset { get; set; } = "veryfast";

    public int NDISourceIndex { get; set; } = 0;
    public string? NDIGroup { get; set; }

    public int ScreenIndex { get; set; } = 0;

    public bool IsEnabled { get; set; } = true;
    public bool IsPrimary { get; set; } = false;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
}

public class PlayLogEntry
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid? MediaItemId { get; set; }
    public virtual MediaItem? MediaItem { get; set; }

    public Guid? PlaylistId { get; set; }
    public virtual Playlist? Playlist { get; set; }

    public Guid? ScheduleEntryId { get; set; }
    public virtual ScheduleEntry? ScheduleEntry { get; set; }

    public DateTime PlannedStartTime { get; set; }
    public DateTime ActualStartTime { get; set; }
    public DateTime? ActualEndTime { get; set; }

    public TimeSpan PlannedDuration { get; set; }
    public TimeSpan ActualDuration { get; set; }

    public PlaybackState EndState { get; set; }
    public string? ErrorMessage { get; set; }

    public int DroppedFrames { get; set; } = 0;
    public int LateFrames { get; set; } = 0;

    public DateTime LoggedAt { get; set; } = DateTime.UtcNow;
}

public class UserSettings
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(100)]
    public string Username { get; set; } = string.Empty;

    public string PasswordHash { get; set; } = string.Empty;
    public string Role { get; set; } = "Operator";

    public string Language { get; set; } = "en";
    public string Theme { get; set; } = "Classic";

    public string? HotkeysJson { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAt { get; set; }
}