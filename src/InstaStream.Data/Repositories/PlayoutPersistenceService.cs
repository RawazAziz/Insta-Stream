using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using InstaStream.Core.Domain;
using InstaStream.Data.EntityFramework;

namespace InstaStream.Data.Repositories;

/// <summary>
/// Thread-safe, scope-isolated persistence coordinator bridging UI/engine operations and SQLite repositories.
/// Ensures MediaItem uniqueness on FilePath, preserves per-slot clip trims/gains/tracks across duplicate items,
/// protects streaming credentials via DPAPI, and coordinates write transactions.
/// </summary>
public sealed class PlayoutPersistenceService
{
    private const string ClipMetaPrefix = "<!--INSTASTREAM_CLIP_META:";
    private const string ClipMetaSuffix = "-->";

    private sealed class PlaylistSlotMetadata
    {
        public Guid SlotMediaId { get; set; }
        public string? Name { get; set; }
        public long InPointTicks { get; set; }
        public long OutPointTicks { get; set; }
        public bool HasValidOutPoint { get; set; }
        public AspectRatioMode AspectRatioMode { get; set; }
        public AudioTrackSelection AudioTrack { get; set; }
        public double AudioGainDb { get; set; }
        public long? FixedStartTicks { get; set; }
        public string? UserNotes { get; set; }
    }

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly FailedAttemptLimiter _pinAttemptLimiter = new(maxFailures: 5, cooldown: TimeSpan.FromSeconds(30));

    public PlayoutPersistenceService(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    }

    public async Task<Playlist> LoadOrCreatePlaylistAsync(string name = "Main Rundown")
    {
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var existing = await db.Playlists
                .AsNoTracking()
                .Include(p => p.Items.OrderBy(i => i.Order))
                    .ThenInclude(i => i.MediaItem)
                .Include(p => p.Items.OrderBy(i => i.Order))
                    .ThenInclude(i => i.CGTemplate)
                .FirstOrDefaultAsync(p => p.Name == name)
                .ConfigureAwait(false);

            if (existing != null)
            {
                HydrateLoadedPlaylist(existing);
                return existing;
            }
        }

        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();

            var playlist = await db.Playlists
                .AsNoTracking()
                .Include(p => p.Items.OrderBy(i => i.Order))
                    .ThenInclude(i => i.MediaItem)
                .Include(p => p.Items.OrderBy(i => i.Order))
                    .ThenInclude(i => i.CGTemplate)
                .FirstOrDefaultAsync(p => p.Name == name)
                .ConfigureAwait(false);

            if (playlist == null)
            {
                playlist = new Playlist
                {
                    Name = name,
                    Description = "Saved broadcast rundown",
                    AutoPlayNext = true
                };
                await db.Playlists.AddAsync(playlist).ConfigureAwait(false);
                await db.SaveChangesAsync().ConfigureAwait(false);
                return playlist;
            }

            HydrateLoadedPlaylist(playlist);
            return playlist;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<Playlist>> GetAllPlaylistsAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
        var list = await db.Playlists
            .AsNoTracking()
            .Include(p => p.Items.OrderBy(i => i.Order))
                .ThenInclude(i => i.MediaItem)
            .OrderBy(p => p.Name)
            .ToListAsync()
            .ConfigureAwait(false);

        foreach (var pl in list)
        {
            HydrateLoadedPlaylist(pl);
        }
        return list;
    }

    public async Task SavePlaylistAsync(
        string playlistName,
        IEnumerable<PlaylistItem> items,
        bool loop,
        bool autoPlayNext)
    {
        if (string.IsNullOrWhiteSpace(playlistName)) playlistName = "Main Rundown";
        var itemSnapshot = items.ToList();

        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);

            var playlist = await db.Playlists
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.Name == playlistName)
                .ConfigureAwait(false);

            bool isNewPlaylist = playlist == null;
            bool headerChanged = false;
            if (isNewPlaylist)
            {
                playlist = new Playlist
                {
                    Name = playlistName,
                    Loop = loop,
                    AutoPlayNext = autoPlayNext
                };
                await db.Playlists.AddAsync(playlist).ConfigureAwait(false);
                await db.SaveChangesAsync().ConfigureAwait(false);
                headerChanged = true;
            }
            else if (playlist!.Loop != loop || playlist.AutoPlayNext != autoPlayNext)
            {
                playlist.Loop = loop;
                playlist.AutoPlayNext = autoPlayNext;
                headerChanged = true;
            }

            var validCgIds = (await db.CGTemplates.Select(t => t.Id).ToListAsync().ConfigureAwait(false)).ToHashSet();
            var mediaCache = new Dictionary<string, MediaItem>(StringComparer.OrdinalIgnoreCase);
            var assignedInMemoryIds = new HashSet<Guid>();
            var targetEntries = new List<PlaylistItem>(itemSnapshot.Count);
            int order = 0;

            foreach (var source in itemSnapshot)
            {
                if (source.MediaItem == null || string.IsNullOrWhiteSpace(source.MediaItem.FilePath))
                    continue;

                var path = source.MediaItem.FilePath;
                if (!mediaCache.TryGetValue(path, out var dbMedia))
                {
                    dbMedia = await db.MediaItems.FirstOrDefaultAsync(m => m.FilePath == path).ConfigureAwait(false);
                    if (dbMedia == null)
                    {
                        dbMedia = source.MediaItem.Clone();
                        dbMedia.Id = source.MediaItem.Id != Guid.Empty ? source.MediaItem.Id : Guid.NewGuid();
                        await db.MediaItems.AddAsync(dbMedia).ConfigureAwait(false);
                    }
                    else
                    {
                        dbMedia.Name = source.MediaItem.Name;
                        if (ShouldReplaceMediaDuration(dbMedia.Duration, source.MediaItem.Duration))
                        {
                            dbMedia.Duration = source.MediaItem.Duration;
                        }
                        dbMedia.InPoint = source.MediaItem.InPoint;
                        dbMedia.OutPoint = source.MediaItem.OutPoint;
                        dbMedia.HasValidOutPoint = source.MediaItem.HasValidOutPoint;
                        dbMedia.AudioGainDb = source.MediaItem.AudioGainDb;
                        dbMedia.AspectRatioMode = source.MediaItem.AspectRatioMode;
                        dbMedia.AudioTrack = source.MediaItem.AudioTrack;
                        dbMedia.LoudnessLufs = source.MediaItem.LoudnessLufs;
                        dbMedia.Width = source.MediaItem.Width;
                        dbMedia.Height = source.MediaItem.Height;
                        dbMedia.FrameRate = source.MediaItem.FrameRate;
                        dbMedia.VideoCodec = source.MediaItem.VideoCodec;
                        dbMedia.AudioCodec = source.MediaItem.AudioCodec;
                        dbMedia.ModifiedAt = DateTime.UtcNow;
                    }
                    mediaCache[path] = dbMedia;
                }
                else if (ShouldHealDuplicateSlotDuration(dbMedia.Duration, source.MediaItem.Duration))
                {
                    dbMedia.Duration = source.MediaItem.Duration;
                    dbMedia.ModifiedAt = DateTime.UtcNow;
                }

                // Preserve distinct per-slot in-memory MediaItem IDs so duplicate/split clips never collide
                if (source.MediaItem.Id == Guid.Empty)
                {
                    source.MediaItem.Id = assignedInMemoryIds.Add(dbMedia.Id) ? dbMedia.Id : Guid.NewGuid();
                }
                else if (!assignedInMemoryIds.Add(source.MediaItem.Id))
                {
                    source.MediaItem.Id = Guid.NewGuid();
                    assignedInMemoryIds.Add(source.MediaItem.Id);
                }

                Guid? validCgId = source.CGTemplateId.HasValue && validCgIds.Contains(source.CGTemplateId.Value)
                    ? source.CGTemplateId.Value
                    : null;

                targetEntries.Add(new PlaylistItem
                {
                    Id = Guid.NewGuid(),
                    PlaylistId = playlist!.Id,
                    MediaItemId = dbMedia.Id,
                    Order = order++,
                    Transition = source.Transition,
                    TransitionDuration = source.TransitionDuration,
                    CGTemplateId = validCgId,
                    Notes = EncodeSlotNotes(source.Notes, source.MediaItem, source.FixedStartTime)
                });
            }

            bool anyRowChanged = false;
            if (isNewPlaylist)
            {
                if (targetEntries.Count > 0)
                {
                    await db.PlaylistItems.AddRangeAsync(targetEntries).ConfigureAwait(false);
                    anyRowChanged = true;
                }
            }
            else
            {
                var existingRows = playlist!.Items.OrderBy(i => i.Order).ToList();
                int sharedCount = Math.Min(existingRows.Count, targetEntries.Count);

                for (int i = 0; i < sharedCount; i++)
                {
                    var existingRow = existingRows[i];
                    var targetRow = targetEntries[i];

                    if (existingRow.MediaItemId != targetRow.MediaItemId ||
                        existingRow.Order != targetRow.Order ||
                        existingRow.Transition != targetRow.Transition ||
                        existingRow.TransitionDuration != targetRow.TransitionDuration ||
                        existingRow.CGTemplateId != targetRow.CGTemplateId ||
                        !string.Equals(existingRow.Notes, targetRow.Notes, StringComparison.Ordinal))
                    {
                        existingRow.MediaItemId = targetRow.MediaItemId;
                        existingRow.Order = targetRow.Order;
                        existingRow.Transition = targetRow.Transition;
                        existingRow.TransitionDuration = targetRow.TransitionDuration;
                        existingRow.CGTemplateId = targetRow.CGTemplateId;
                        existingRow.Notes = targetRow.Notes;
                        anyRowChanged = true;
                    }
                }

                if (existingRows.Count > targetEntries.Count)
                {
                    db.PlaylistItems.RemoveRange(existingRows.Skip(targetEntries.Count));
                    anyRowChanged = true;
                }
                else if (targetEntries.Count > existingRows.Count)
                {
                    await db.PlaylistItems.AddRangeAsync(targetEntries.Skip(existingRows.Count)).ConfigureAwait(false);
                    anyRowChanged = true;
                }
            }

            if (headerChanged || anyRowChanged)
            {
                playlist!.ModifiedAt = DateTime.UtcNow;
            }

            if (db.ChangeTracker.HasChanges())
            {
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
            await tx.CommitAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> DeletePlaylistAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;

        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var playlist = await db.Playlists
                .Include(p => p.Items)
                .FirstOrDefaultAsync(p => p.Name == name)
                .ConfigureAwait(false);
            if (playlist == null) return false;

            var linkedSchedules = await db.ScheduleEntries
                .Where(s => s.PlaylistId == playlist.Id)
                .ToListAsync()
                .ConfigureAwait(false);
            if (linkedSchedules.Count > 0)
            {
                db.ScheduleEntries.RemoveRange(linkedSchedules);
            }

            var linkedAdBreaks = await db.AdBreaks
                .Where(a => a.PlaylistId == playlist.Id)
                .ToListAsync()
                .ConfigureAwait(false);
            if (linkedAdBreaks.Count > 0)
            {
                db.AdBreaks.RemoveRange(linkedAdBreaks);
            }

            db.PlaylistItems.RemoveRange(playlist.Items);
            db.Playlists.Remove(playlist);
            await db.SaveChangesAsync().ConfigureAwait(false);
            return true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<CGTemplate>> GetCgTemplatesAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
        return await db.CGTemplates
            .OrderBy(t => t.Name)
            .ToListAsync();
    }

    public async Task<CGTemplate?> GetCgTemplateByIdAsync(Guid id)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
        return await db.CGTemplates.FindAsync(id);
    }

    public async Task<CGTemplate> SaveCgTemplateAsync(string name, string jsonData, string? description = null)
    {
        var cleanName = string.IsNullOrWhiteSpace(name) ? "CG Preset" : name.Trim();
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var existing = await db.CGTemplates.FirstOrDefaultAsync(t => t.Name == cleanName).ConfigureAwait(false);
            if (existing == null)
            {
                existing = new CGTemplate
                {
                    Name = cleanName,
                    Description = description ?? "Saved CG Preset",
                    JsonData = jsonData
                };
                await db.CGTemplates.AddAsync(existing).ConfigureAwait(false);
            }
            else
            {
                existing.JsonData = jsonData;
                if (!string.IsNullOrWhiteSpace(description))
                    existing.Description = description;
                existing.ModifiedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
            return existing;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task DeleteCgTemplateAsync(Guid id)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var entity = await db.CGTemplates.FindAsync(id).ConfigureAwait(false);
            if (entity != null)
            {
                var referencing = await db.PlaylistItems.Where(i => i.CGTemplateId == id).ToListAsync().ConfigureAwait(false);
                foreach (var r in referencing) r.CGTemplateId = null;
                db.CGTemplates.Remove(entity);
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<ChannelSettings> GetChannelSettingsAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
        var settings = await db.ChannelSettings.FirstOrDefaultAsync();
        if (settings != null) return settings;

        settings = new ChannelSettings
        {
            ChannelName = "Insta Stream",
            VideoMode = DeckLinkVideoMode.HD1080p25,
            PixelFormat = DeckLinkPixelFormat.RGB8Bit
        };
        await db.ChannelSettings.AddAsync(settings);
        await db.SaveChangesAsync();
        return settings;
    }

    public async Task SaveChannelSettingsAsync(ChannelSettings updated)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var existing = await db.ChannelSettings.FirstOrDefaultAsync().ConfigureAwait(false);
            if (existing == null)
            {
                updated.ModifiedAt = DateTime.UtcNow;
                await db.ChannelSettings.AddAsync(updated).ConfigureAwait(false);
            }
            else
            {
                existing.ChannelName = updated.ChannelName;
                existing.VideoMode = updated.VideoMode;
                existing.PixelFormat = updated.PixelFormat;
                existing.EnableFillKey = updated.EnableFillKey;
                existing.FillDeviceIndex = updated.FillDeviceIndex;
                existing.KeyDeviceIndex = updated.KeyDeviceIndex;
                existing.EnableGenlock = updated.EnableGenlock;
                existing.EnableTimecodeOutput = updated.EnableTimecodeOutput;
                existing.EmbeddedAudioChannels = updated.EmbeddedAudioChannels;
                existing.AudioChannelMap = updated.AudioChannelMap?.ToArray();
                existing.MediaRootPath = updated.MediaRootPath;
                existing.ThumbnailCachePath = updated.ThumbnailCachePath;
                existing.TranscodeTempPath = updated.TranscodeTempPath;
                existing.LogPath = updated.LogPath;
                existing.AutoStartOnBoot = updated.AutoStartOnBoot;
                existing.ResumeAfterCrash = updated.ResumeAfterCrash;
                existing.Language = string.IsNullOrWhiteSpace(updated.Language) ? "en" : updated.Language;
                existing.Theme = string.IsNullOrWhiteSpace(updated.Theme) ? "Classic" : updated.Theme;
                existing.ModifiedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<OutputDeviceSettings> GetOrCreateOutputSettingsAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
        var entry = await db.OutputDevices.FirstOrDefaultAsync();
        if (entry == null)
        {
            entry = new OutputDeviceSettings
            {
                Name = "Primary Program Output",
                Mode = OutputMode.NDI,
                DeviceName = "Insta Stream",
                NDIGroup = "",
                IsEnabled = true,
                IsPrimary = true
            };
            await db.OutputDevices.AddAsync(entry);
            await db.SaveChangesAsync();
        }
        return entry;
    }

    public async Task SaveOutputSettingsAsync(OutputDeviceSettings settings, string? plainStreamKey = null)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var existing = await db.OutputDevices.FirstOrDefaultAsync().ConfigureAwait(false);
            string? protectedKey = plainStreamKey != null
                ? (string.IsNullOrWhiteSpace(plainStreamKey) ? string.Empty : StreamCredentialProtector.Protect(plainStreamKey))
                : settings.StreamKey;

            if (existing == null)
            {
                settings.StreamKey = protectedKey;
                settings.ModifiedAt = DateTime.UtcNow;
                await db.OutputDevices.AddAsync(settings).ConfigureAwait(false);
            }
            else
            {
                existing.Name = settings.Name;
                existing.Mode = settings.Mode;
                existing.DeviceIndex = settings.DeviceIndex;
                existing.DeviceName = settings.DeviceName;
                existing.NDISourceIndex = settings.NDISourceIndex;
                existing.NDIGroup = settings.NDIGroup;
                existing.ScreenIndex = settings.ScreenIndex;
                existing.StreamingUrl = settings.StreamingUrl;
                if (plainStreamKey != null) existing.StreamKey = protectedKey;
                existing.StreamingBitrate = settings.StreamingBitrate;
                existing.StreamingCodec = settings.StreamingCodec;
                existing.StreamingPreset = settings.StreamingPreset;
                existing.IsEnabled = settings.IsEnabled;
                existing.IsPrimary = settings.IsPrimary;
                existing.ModifiedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<UserSettings> GetOrCreateOperatorLockSettingsAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Username == "Operator");
        if (user == null)
        {
            user = new UserSettings
            {
                Username = "Operator",
                Role = "OperatorLock",
                PasswordHash = string.Empty,
                IsActive = false
            };
            await db.Users.AddAsync(user);
            await db.SaveChangesAsync();
        }
        return user;
    }

    public async Task SaveOperatorPinAsync(bool lockEnabled, string? newPin)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var user = await db.Users.FirstOrDefaultAsync(u => u.Username == "Operator").ConfigureAwait(false);
            if (user == null)
            {
                user = new UserSettings { Username = "Operator", Role = "OperatorLock" };
                await db.Users.AddAsync(user).ConfigureAwait(false);
            }

            user.IsActive = lockEnabled;
            if (newPin != null)
            {
                user.PasswordHash = string.IsNullOrWhiteSpace(newPin) ? string.Empty : HashOperatorPin(newPin.Trim());
            }
            user.ModifiedAt = DateTime.UtcNow;
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<bool> VerifyOperatorPinAsync(string? pin)
    {
        if (pin == null) return false;
        var user = await GetOrCreateOperatorLockSettingsAsync().ConfigureAwait(false);
        if (string.IsNullOrEmpty(user.PasswordHash)) return true;

        const string limiterKey = "OperatorPin";
        if (_pinAttemptLimiter.IsBlocked(limiterKey, out var remaining))
        {
            AppLog.Warn("OperatorLock", $"Operator PIN temporarily locked out for {Math.Ceiling(remaining.TotalSeconds)}s after repeated failures.");
            return false;
        }

        if (VerifyOperatorPinHash(pin.Trim(), user.PasswordHash))
        {
            _pinAttemptLimiter.Reset(limiterKey);
            return true;
        }

        _pinAttemptLimiter.RecordFailure(limiterKey);
        return false;
    }

    private const int PinPbkdf2Iterations = 100_000;

    private static string HashOperatorPin(string pin)
    {
        byte[] salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        byte[] hash = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
            pin,
            salt,
            PinPbkdf2Iterations,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            32);
        return $"PBKDF2:{PinPbkdf2Iterations}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    private static bool VerifyOperatorPinHash(string pin, string stored)
    {
        if (stored.StartsWith("PBKDF2:", StringComparison.Ordinal))
        {
            var pbkdf2Parts = stored.Split(':', 4);
            if (pbkdf2Parts.Length != 4 || !int.TryParse(pbkdf2Parts[1], out int iterations) || iterations <= 0)
                return false;
            try
            {
                byte[] salt = Convert.FromBase64String(pbkdf2Parts[2]);
                byte[] expected = Convert.FromBase64String(pbkdf2Parts[3]);
                byte[] actual = System.Security.Cryptography.Rfc2898DeriveBytes.Pbkdf2(
                    pin,
                    salt,
                    iterations,
                    System.Security.Cryptography.HashAlgorithmName.SHA256,
                    expected.Length);
                return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, expected);
            }
            catch
            {
                return false;
            }
        }

        // Legacy salted SHA-256 verification
        var parts = stored.Split(':', 2);
        if (parts.Length != 2) return false;
        try
        {
            byte[] salt = Convert.FromBase64String(parts[0]);
            byte[] expected = Convert.FromBase64String(parts[1]);
            byte[] pinBytes = System.Text.Encoding.UTF8.GetBytes(pin);
            byte[] combined = new byte[salt.Length + pinBytes.Length];
            Buffer.BlockCopy(salt, 0, combined, 0, salt.Length);
            Buffer.BlockCopy(pinBytes, 0, combined, salt.Length, pinBytes.Length);
            byte[] actual = System.Security.Cryptography.SHA256.HashData(combined);
            return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<ScheduleEntry>> GetScheduleEntriesAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
        return await db.ScheduleEntries.Include(s => s.Playlist).OrderBy(s => s.StartTime).ToListAsync().ConfigureAwait(false);
    }

    public async Task SaveScheduleEntryAsync(ScheduleEntry entry)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var existing = await db.ScheduleEntries.FindAsync(entry.Id).ConfigureAwait(false);
            if (existing == null)
            {
                await db.ScheduleEntries.AddAsync(entry).ConfigureAwait(false);
            }
            else
            {
                existing.Name = entry.Name;
                existing.PlaylistId = entry.PlaylistId;
                existing.StartTime = entry.StartTime;
                existing.EndTime = entry.EndTime;
                existing.ScheduleType = entry.ScheduleType;
                existing.IsRecurring = entry.IsRecurring;
                existing.RecurrenceDays = entry.RecurrenceDays;
                existing.IsActive = entry.IsActive;
                existing.Priority = entry.Priority;
                existing.ModifiedAt = DateTime.UtcNow;
            }
            await db.SaveChangesAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task DeleteScheduleEntryAsync(Guid id)
    {
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            var entity = await db.ScheduleEntries.FindAsync(id).ConfigureAwait(false);
            if (entity != null)
            {
                db.ScheduleEntries.Remove(entity);
                await db.SaveChangesAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static string EncodeSlotNotes(string? rawNotes, MediaItem media, TimeSpan? fixedStartTime = null)
    {
        var meta = new PlaylistSlotMetadata
        {
            SlotMediaId = media.Id,
            Name = media.Name,
            InPointTicks = media.InPoint.Ticks,
            OutPointTicks = media.OutPoint.Ticks,
            HasValidOutPoint = media.HasValidOutPoint,
            AspectRatioMode = media.AspectRatioMode,
            AudioTrack = media.AudioTrack,
            AudioGainDb = media.AudioGainDb,
            FixedStartTicks = fixedStartTime.HasValue ? NormalizeTimeOfDay(fixedStartTime.Value).Ticks : null,
            UserNotes = StripSlotMetadata(rawNotes)
        };
        return ClipMetaPrefix + JsonSerializer.Serialize(meta) + ClipMetaSuffix;
    }

    private static readonly TimeSpan FallbackDurationSentinel = TimeSpan.FromSeconds(30);

    private static bool ShouldReplaceMediaDuration(TimeSpan existingDuration, TimeSpan candidateDuration)
    {
        if (candidateDuration <= TimeSpan.Zero) return false;
        if (candidateDuration == FallbackDurationSentinel &&
            existingDuration > TimeSpan.Zero &&
            existingDuration != FallbackDurationSentinel)
        {
            return false;
        }
        return true;
    }

    private static bool ShouldHealDuplicateSlotDuration(TimeSpan existingDuration, TimeSpan candidateDuration)
    {
        if (candidateDuration <= TimeSpan.Zero) return false;
        if (existingDuration <= TimeSpan.Zero) return true;
        return existingDuration == FallbackDurationSentinel && candidateDuration != FallbackDurationSentinel;
    }

    private static TimeSpan NormalizeTimeOfDay(TimeSpan value)
    {
        var ticks = value.Ticks % TimeSpan.TicksPerDay;
        if (ticks < 0) ticks += TimeSpan.TicksPerDay;
        return TimeSpan.FromTicks(ticks);
    }

    private static string? StripSlotMetadata(string? rawNotes)
    {
        if (string.IsNullOrEmpty(rawNotes)) return rawNotes;
        if (!rawNotes.StartsWith(ClipMetaPrefix, StringComparison.Ordinal)) return rawNotes;
        int endIdx = rawNotes.IndexOf(ClipMetaSuffix, ClipMetaPrefix.Length, StringComparison.Ordinal);
        if (endIdx < 0) return rawNotes;
        var json = rawNotes.Substring(ClipMetaPrefix.Length, endIdx - ClipMetaPrefix.Length);
        try
        {
            var meta = JsonSerializer.Deserialize<PlaylistSlotMetadata>(json);
            return meta?.UserNotes;
        }
        catch
        {
            return null;
        }
    }

    private static void HydrateLoadedPlaylist(Playlist playlist)
    {
        if (playlist.Items == null || playlist.Items.Count == 0) return;

        var usedIds = new HashSet<Guid>();
        foreach (var item in playlist.Items.OrderBy(i => i.Order))
        {
            if (item.MediaItem == null) continue;

            var cloned = item.MediaItem.Clone();
            Guid slotId = item.MediaItem.Id;

            if (!string.IsNullOrEmpty(item.Notes) && item.Notes.StartsWith(ClipMetaPrefix, StringComparison.Ordinal))
            {
                int endIdx = item.Notes.IndexOf(ClipMetaSuffix, ClipMetaPrefix.Length, StringComparison.Ordinal);
                if (endIdx > ClipMetaPrefix.Length)
                {
                    var json = item.Notes.Substring(ClipMetaPrefix.Length, endIdx - ClipMetaPrefix.Length);
                    try
                    {
                        var meta = JsonSerializer.Deserialize<PlaylistSlotMetadata>(json);
                        if (meta != null)
                        {
                            if (meta.SlotMediaId != Guid.Empty)
                                slotId = meta.SlotMediaId;
                            if (!string.IsNullOrWhiteSpace(meta.Name))
                                cloned.Name = meta.Name;
                            cloned.InPoint = TimeSpan.FromTicks(Math.Max(0, meta.InPointTicks));
                            cloned.OutPoint = TimeSpan.FromTicks(Math.Max(0, meta.OutPointTicks));
                            cloned.HasValidOutPoint = meta.HasValidOutPoint;
                            cloned.AspectRatioMode = meta.AspectRatioMode;
                            cloned.AudioTrack = meta.AudioTrack;
                            cloned.AudioGainDb = meta.AudioGainDb;
                            item.FixedStartTime = meta.FixedStartTicks.HasValue
                                ? NormalizeTimeOfDay(TimeSpan.FromTicks(meta.FixedStartTicks.Value))
                                : null;
                            item.Notes = meta.UserNotes;
                        }
                    }
                    catch
                    {
                        // Ignore malformed metadata and fall back to canonical row fields
                    }
                }
            }

            cloned.Id = slotId != Guid.Empty && usedIds.Add(slotId) ? slotId : Guid.NewGuid();
            usedIds.Add(cloned.Id);

            if (!string.IsNullOrWhiteSpace(cloned.FilePath) &&
                !cloned.FilePath.StartsWith("test://", StringComparison.OrdinalIgnoreCase) &&
                !cloned.FilePath.Contains("://", StringComparison.Ordinal))
            {
                cloned.IsMissing = !File.Exists(cloned.FilePath);
            }
            else
            {
                cloned.IsMissing = false;
            }

            item.MediaItem = cloned;
            item.MediaItemId = cloned.Id;
        }
    }

    public static async Task ExportM3uAsync(string filePath, IEnumerable<MediaItem> items)
    {
        var lines = new List<string> { "#EXTM3U" };
        foreach (var item in items)
        {
            lines.Add($"#EXTINF:{(int)Math.Round(item.Duration.TotalSeconds)},{item.Name}");
            lines.Add(item.FilePath);
        }
        await File.WriteAllLinesAsync(filePath, lines);
    }

    public static async Task<IReadOnlyList<string>> ReadM3uPathsAsync(string filePath)
    {
        var result = new List<string>();
        var baseDir = Path.GetDirectoryName(filePath) ?? "";
        var lines = await File.ReadAllLinesAsync(filePath);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#')) continue;
            var resolved = Path.IsPathRooted(line) ? line : Path.GetFullPath(Path.Combine(baseDir, line));
            result.Add(resolved);
        }
        return result;
    }
}
