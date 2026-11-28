using System;
using InstaStream.Data.EntityFramework;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InstaStream.Data.Migrations
{
    [DbContext(typeof(InstaStreamDbContext))]
    [Migration("20260101000000_InitialCreate")]
    partial class InitialCreate
    {
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
            modelBuilder.HasAnnotation("ProductVersion", "8.0.8");

            modelBuilder.Entity("InstaStream.Core.Domain.AdBreak", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<DateTime?>("FixedStartTime").HasColumnType("TEXT");
                b.Property<TimeSpan>("Interval").HasColumnType("TEXT");
                b.Property<bool>("IsEnabled").HasColumnType("INTEGER");
                b.Property<TimeSpan>("MaxDuration").HasColumnType("TEXT");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<string>("Name").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
                b.Property<Guid>("PlaylistId").HasColumnType("TEXT");
                b.Property<int>("RotationMode").HasColumnType("INTEGER");
                b.HasKey("Id");
                b.HasIndex("PlaylistId");
                b.ToTable("AdBreaks");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.CGTemplate", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<string>("Description").HasColumnType("TEXT");
                b.Property<string>("JsonData").IsRequired().HasColumnType("TEXT");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<string>("Name").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
                b.Property<string>("ThumbnailPath").HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("Name").IsUnique();
                b.ToTable("CGTemplates");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.ChannelSettings", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<string>("AudioChannelMap").HasColumnType("TEXT");
                b.Property<bool>("AutoStartOnBoot").HasColumnType("INTEGER");
                b.Property<string>("ChannelName").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<int>("EmbeddedAudioChannels").HasColumnType("INTEGER");
                b.Property<bool>("EnableFillKey").HasColumnType("INTEGER");
                b.Property<bool>("EnableGenlock").HasColumnType("INTEGER");
                b.Property<bool>("EnableTimecodeOutput").HasColumnType("INTEGER");
                b.Property<int>("FillDeviceIndex").HasColumnType("INTEGER");
                b.Property<int>("KeyDeviceIndex").HasColumnType("INTEGER");
                b.Property<string>("Language").IsRequired().HasColumnType("TEXT");
                b.Property<string>("LogPath").IsRequired().HasColumnType("TEXT");
                b.Property<string>("MediaRootPath").IsRequired().HasColumnType("TEXT");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<int>("PixelFormat").HasColumnType("INTEGER");
                b.Property<bool>("ResumeAfterCrash").HasColumnType("INTEGER");
                b.Property<string>("Theme").IsRequired().HasColumnType("TEXT");
                b.Property<string>("ThumbnailCachePath").IsRequired().HasColumnType("TEXT");
                b.Property<string>("TranscodeTempPath").IsRequired().HasColumnType("TEXT");
                b.Property<int>("VideoMode").HasColumnType("INTEGER");
                b.HasKey("Id");
                b.ToTable("ChannelSettings");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.MediaItem", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<double>("AspectRatio").HasColumnType("REAL");
                b.Property<int>("AspectRatioMode").HasColumnType("INTEGER");
                b.Property<string>("AudioCodec").HasColumnType("TEXT");
                b.Property<double>("AudioGainDb").HasColumnType("REAL");
                b.Property<int>("AudioTrack").HasColumnType("INTEGER");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<TimeSpan>("Duration").HasColumnType("TEXT");
                b.Property<string>("ErrorMessage").HasColumnType("TEXT");
                b.Property<string>("FilePath").IsRequired().HasMaxLength(2000).HasColumnType("TEXT");
                b.Property<long>("FileSize").HasColumnType("INTEGER");
                b.Property<double>("FrameRate").HasColumnType("REAL");
                b.Property<bool>("HasValidOutPoint").HasColumnType("INTEGER");
                b.Property<int>("Height").HasColumnType("INTEGER");
                b.Property<TimeSpan>("InPoint").HasColumnType("TEXT");
                b.Property<bool>("IsCorrupt").HasColumnType("INTEGER");
                b.Property<bool>("IsMissing").HasColumnType("INTEGER");
                b.Property<double>("LoudnessLufs").HasColumnType("REAL");
                b.Property<int>("MediaType").HasColumnType("INTEGER");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<string>("Name").IsRequired().HasMaxLength(500).HasColumnType("TEXT");
                b.Property<string>("Notes").HasMaxLength(2000).HasColumnType("TEXT");
                b.Property<TimeSpan>("OutPoint").HasColumnType("TEXT");
                b.Property<string>("Tags").HasMaxLength(1000).HasColumnType("TEXT");
                b.Property<string>("VideoCodec").HasColumnType("TEXT");
                b.Property<int>("Width").HasColumnType("INTEGER");
                b.HasKey("Id");
                b.HasIndex("CreatedAt");
                b.HasIndex("FilePath").IsUnique();
                b.HasIndex("IsMissing");
                b.HasIndex("MediaType");
                b.ToTable("MediaItems");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.OutputDeviceSettings", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<int>("DeviceIndex").HasColumnType("INTEGER");
                b.Property<string>("DeviceName").HasColumnType("TEXT");
                b.Property<bool>("IsEnabled").HasColumnType("INTEGER");
                b.Property<bool>("IsPrimary").HasColumnType("INTEGER");
                b.Property<int>("Mode").HasColumnType("INTEGER");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<string>("NDIGroup").HasColumnType("TEXT");
                b.Property<int>("NDISourceIndex").HasColumnType("INTEGER");
                b.Property<string>("Name").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
                b.Property<int>("ScreenIndex").HasColumnType("INTEGER");
                b.Property<string>("StreamKey").HasColumnType("TEXT");
                b.Property<int>("StreamingBitrate").HasColumnType("INTEGER");
                b.Property<string>("StreamingCodec").HasColumnType("TEXT");
                b.Property<string>("StreamingPreset").HasColumnType("TEXT");
                b.Property<string>("StreamingUrl").HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("IsPrimary");
                b.ToTable("OutputDevices");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.PlayLogEntry", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<TimeSpan>("ActualDuration").HasColumnType("TEXT");
                b.Property<DateTime?>("ActualEndTime").HasColumnType("TEXT");
                b.Property<DateTime>("ActualStartTime").HasColumnType("TEXT");
                b.Property<int>("DroppedFrames").HasColumnType("INTEGER");
                b.Property<int>("EndState").HasColumnType("INTEGER");
                b.Property<string>("ErrorMessage").HasColumnType("TEXT");
                b.Property<int>("LateFrames").HasColumnType("INTEGER");
                b.Property<DateTime>("LoggedAt").HasColumnType("TEXT");
                b.Property<Guid?>("MediaItemId").HasColumnType("TEXT");
                b.Property<TimeSpan>("PlannedDuration").HasColumnType("TEXT");
                b.Property<DateTime>("PlannedStartTime").HasColumnType("TEXT");
                b.Property<Guid?>("PlaylistId").HasColumnType("TEXT");
                b.Property<Guid?>("ScheduleEntryId").HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("ActualStartTime");
                b.HasIndex("MediaItemId");
                b.HasIndex("PlaylistId");
                b.HasIndex("ScheduleEntryId");
                b.ToTable("PlayLogs");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.Playlist", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<bool>("AutoPlayNext").HasColumnType("INTEGER");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<string>("Description").HasColumnType("TEXT");
                b.Property<bool>("Loop").HasColumnType("INTEGER");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<string>("Name").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("Name").IsUnique();
                b.ToTable("Playlists");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.PlaylistItem", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<DateTime>("AddedAt").HasColumnType("TEXT");
                b.Property<Guid?>("CGTemplateId").HasColumnType("TEXT");
                b.Property<Guid>("MediaItemId").HasColumnType("TEXT");
                b.Property<string>("Notes").HasColumnType("TEXT");
                b.Property<int>("Order").HasColumnType("INTEGER");
                b.Property<Guid>("PlaylistId").HasColumnType("TEXT");
                b.Property<int>("Transition").HasColumnType("INTEGER");
                b.Property<TimeSpan>("TransitionDuration").HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("CGTemplateId");
                b.HasIndex("MediaItemId");
                b.HasIndex("PlaylistId", "Order");
                b.ToTable("PlaylistItems");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.ScheduleEntry", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<DateTime?>("EndTime").HasColumnType("TEXT");
                b.Property<bool>("IsActive").HasColumnType("INTEGER");
                b.Property<bool>("IsRecurring").HasColumnType("INTEGER");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<string>("Name").IsRequired().HasMaxLength(200).HasColumnType("TEXT");
                b.Property<string>("Notes").HasColumnType("TEXT");
                b.Property<Guid>("PlaylistId").HasColumnType("TEXT");
                b.Property<int>("Priority").HasColumnType("INTEGER");
                b.Property<string>("RecurrenceDays").HasColumnType("TEXT");
                b.Property<string>("RecurrencePattern").HasColumnType("TEXT");
                b.Property<int>("ScheduleType").HasColumnType("INTEGER");
                b.Property<DateTime>("StartTime").HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("IsActive");
                b.HasIndex("PlaylistId");
                b.HasIndex("StartTime");
                b.ToTable("ScheduleEntries");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.UserSettings", b =>
            {
                b.Property<Guid>("Id").ValueGeneratedOnAdd().HasColumnType("TEXT");
                b.Property<DateTime>("CreatedAt").HasColumnType("TEXT");
                b.Property<string>("HotkeysJson").HasColumnType("TEXT");
                b.Property<bool>("IsActive").HasColumnType("INTEGER");
                b.Property<DateTime?>("LastLoginAt").HasColumnType("TEXT");
                b.Property<string>("Language").IsRequired().HasColumnType("TEXT");
                b.Property<DateTime>("ModifiedAt").HasColumnType("TEXT");
                b.Property<string>("PasswordHash").IsRequired().HasColumnType("TEXT");
                b.Property<string>("Role").IsRequired().HasColumnType("TEXT");
                b.Property<string>("Theme").IsRequired().HasColumnType("TEXT");
                b.Property<string>("Username").IsRequired().HasMaxLength(100).HasColumnType("TEXT");
                b.HasKey("Id");
                b.HasIndex("Username").IsUnique();
                b.ToTable("Users");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.AdBreak", b =>
            {
                b.HasOne("InstaStream.Core.Domain.Playlist", "AdPlaylist").WithMany().HasForeignKey("PlaylistId").OnDelete(DeleteBehavior.Restrict).IsRequired();
                b.Navigation("AdPlaylist");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.PlayLogEntry", b =>
            {
                b.HasOne("InstaStream.Core.Domain.MediaItem", "MediaItem").WithMany().HasForeignKey("MediaItemId").OnDelete(DeleteBehavior.SetNull);
                b.HasOne("InstaStream.Core.Domain.Playlist", "Playlist").WithMany().HasForeignKey("PlaylistId").OnDelete(DeleteBehavior.SetNull);
                b.HasOne("InstaStream.Core.Domain.ScheduleEntry", "ScheduleEntry").WithMany().HasForeignKey("ScheduleEntryId").OnDelete(DeleteBehavior.SetNull);
                b.Navigation("MediaItem");
                b.Navigation("Playlist");
                b.Navigation("ScheduleEntry");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.PlaylistItem", b =>
            {
                b.HasOne("InstaStream.Core.Domain.CGTemplate", "CGTemplate").WithMany("PlaylistItems").HasForeignKey("CGTemplateId").OnDelete(DeleteBehavior.SetNull);
                b.HasOne("InstaStream.Core.Domain.MediaItem", "MediaItem").WithMany().HasForeignKey("MediaItemId").OnDelete(DeleteBehavior.Restrict).IsRequired();
                b.HasOne("InstaStream.Core.Domain.Playlist", "Playlist").WithMany("Items").HasForeignKey("PlaylistId").OnDelete(DeleteBehavior.Cascade).IsRequired();
                b.Navigation("CGTemplate");
                b.Navigation("MediaItem");
                b.Navigation("Playlist");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.ScheduleEntry", b =>
            {
                b.HasOne("InstaStream.Core.Domain.Playlist", "Playlist").WithMany().HasForeignKey("PlaylistId").OnDelete(DeleteBehavior.Restrict).IsRequired();
                b.Navigation("Playlist");
            });

            modelBuilder.Entity("InstaStream.Core.Domain.CGTemplate", b => b.Navigation("PlaylistItems"));
            modelBuilder.Entity("InstaStream.Core.Domain.Playlist", b => b.Navigation("Items"));
        }
    }
}
