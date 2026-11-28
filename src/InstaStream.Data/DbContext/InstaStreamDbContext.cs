using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using InstaStream.Core.Domain;

namespace InstaStream.Data.EntityFramework;

public class InstaStreamDbContext : DbContext
{
    public DbSet<MediaItem> MediaItems => Set<MediaItem>();
    public DbSet<Playlist> Playlists => Set<Playlist>();
    public DbSet<PlaylistItem> PlaylistItems => Set<PlaylistItem>();
    public DbSet<CGTemplate> CGTemplates => Set<CGTemplate>();
    public DbSet<ScheduleEntry> ScheduleEntries => Set<ScheduleEntry>();
    public DbSet<AdBreak> AdBreaks => Set<AdBreak>();
    public DbSet<ChannelSettings> ChannelSettings => Set<ChannelSettings>();
    public DbSet<OutputDeviceSettings> OutputDevices => Set<OutputDeviceSettings>();
    public DbSet<PlayLogEntry> PlayLogs => Set<PlayLogEntry>();
    public DbSet<UserSettings> Users => Set<UserSettings>();

    public InstaStreamDbContext(Microsoft.EntityFrameworkCore.DbContextOptions<InstaStreamDbContext> options) : base(options) { }

    public async Task InitializeDatabaseAsync()
    {
        // Safe upgrade path: if an existing SQLite DB was previously created via EnsureCreated() without
        // __EFMigrationsHistory, baseline the InitialCreate migration before running MigrateAsync().
        if (Database.IsRelational())
        {
            await BaselineLegacyEnsureCreatedIfNeededAsync();
            await Database.MigrateAsync();

            if (Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
            {
                try
                {
                    await Database.ExecuteSqlRawAsync(
                        "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
                }
                catch
                {
                    // Ignore pragma failures on restricted/read-only providers
                }
            }
        }
        else
        {
            await Database.EnsureCreatedAsync();
        }

        if (!await ChannelSettings.AnyAsync())
        {
            await ChannelSettings.AddAsync(new ChannelSettings
            {
                ChannelName = "Insta Stream",
                VideoMode = DeckLinkVideoMode.HD1080p25,
                PixelFormat = DeckLinkPixelFormat.RGB8Bit
            });
            await SaveChangesAsync();
        }

        if (!await Playlists.AnyAsync())
        {
            await Playlists.AddAsync(new Playlist
            {
                Name = "Main Rundown",
                Description = "Default broadcast playout queue",
                AutoPlayNext = true
            });
            await SaveChangesAsync();
        }
    }

    private async Task BaselineLegacyEnsureCreatedIfNeededAsync()
    {
        var conn = Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync();
        try
        {
            using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText =
                "SELECT " +
                "(SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='MediaItems') AS HasTables, " +
                "(SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory') AS HasHistory;";
            using var reader = await checkCmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                var hasTables = Convert.ToInt32(reader["HasTables"]) > 0;
                var hasHistory = Convert.ToInt32(reader["HasHistory"]) > 0;
                if (hasTables && !hasHistory)
                {
                    reader.Close();
                    using var createHistory = conn.CreateCommand();
                    createHistory.CommandText =
                        "CREATE TABLE IF NOT EXISTS \"__EFMigrationsHistory\" (" +
                        "\"MigrationId\" TEXT NOT NULL CONSTRAINT \"PK___EFMigrationsHistory\" PRIMARY KEY, " +
                        "\"ProductVersion\" TEXT NOT NULL); " +
                        "INSERT OR IGNORE INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") " +
                        "VALUES ('20260101000000_InitialCreate', '8.0.8');";
                    await createHistory.ExecuteNonQueryAsync();
                }
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    protected override void OnConfiguring(Microsoft.EntityFrameworkCore.DbContextOptionsBuilder optionsBuilder)
    {
        if (!optionsBuilder.IsConfigured)
        {
            var dbPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InstaStream",
                "instream.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            optionsBuilder.UseSqlite($"Data Source={dbPath}");
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<MediaItem>(entity =>
        {
            entity.HasIndex(e => e.FilePath).IsUnique();
            entity.HasIndex(e => e.MediaType);
            entity.HasIndex(e => e.IsMissing);
            entity.HasIndex(e => e.CreatedAt);
            entity.Property(e => e.Tags).HasMaxLength(1000);
            entity.Property(e => e.Notes).HasMaxLength(2000);
        });

        modelBuilder.Entity<Playlist>(entity =>
        {
            entity.HasIndex(e => e.Name).IsUnique();
            entity.HasMany(e => e.Items)
                .WithOne(e => e.Playlist)
                .HasForeignKey(e => e.PlaylistId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlaylistItem>(entity =>
        {
            entity.HasIndex(e => new { e.PlaylistId, e.Order });
            entity.HasOne(e => e.MediaItem)
                .WithMany()
                .HasForeignKey(e => e.MediaItemId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(e => e.CGTemplate)
                .WithMany(e => e.PlaylistItems)
                .HasForeignKey(e => e.CGTemplateId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CGTemplate>(entity =>
        {
            entity.HasIndex(e => e.Name).IsUnique();
        });

        modelBuilder.Entity<ScheduleEntry>(entity =>
        {
            entity.HasIndex(e => e.StartTime);
            entity.HasIndex(e => e.IsActive);
            entity.HasOne(e => e.Playlist)
                .WithMany()
                .HasForeignKey(e => e.PlaylistId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AdBreak>(entity =>
        {
            entity.HasOne(e => e.AdPlaylist)
                .WithMany()
                .HasForeignKey(e => e.PlaylistId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ChannelSettings>(entity =>
        {
            var prop = entity.Property(e => e.AudioChannelMap)
                .HasConversion(
                    v => string.Join(',', v ?? Array.Empty<int>()),
                    v => ParseAudioChannelMap(v));

            prop.Metadata.SetValueComparer(new ValueComparer<int[]?>(
                (a, b) => (a == null && b == null) || (a != null && b != null && a.SequenceEqual(b)),
                v => v == null ? 0 : v.Aggregate(0, (h, x) => HashCode.Combine(h, x)),
                v => v == null ? null : v.ToArray()));
        });

        modelBuilder.Entity<OutputDeviceSettings>(entity =>
        {
            entity.HasIndex(e => e.IsPrimary);
        });

        modelBuilder.Entity<PlayLogEntry>(entity =>
        {
            entity.HasIndex(e => e.ActualStartTime);
            entity.HasIndex(e => e.MediaItemId);
            entity.HasIndex(e => e.PlaylistId);
            entity.HasOne(e => e.MediaItem)
                .WithMany()
                .HasForeignKey(e => e.MediaItemId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.Playlist)
                .WithMany()
                .HasForeignKey(e => e.PlaylistId)
                .OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.ScheduleEntry)
                .WithMany()
                .HasForeignKey(e => e.ScheduleEntryId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<UserSettings>(entity =>
        {
            entity.HasIndex(e => e.Username).IsUnique();
        });
    }

    private static int[] ParseAudioChannelMap(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<int>();
        var list = new List<int>();
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(token.Trim(), out int parsed))
                list.Add(parsed);
        }
        return list.ToArray();
    }
}