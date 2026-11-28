using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InstaStream.Data.Migrations
{
    public partial class InitialCreate : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CGTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    JsonData = table.Column<string>(type: "TEXT", nullable: false),
                    ThumbnailPath = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CGTemplates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ChannelSettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ChannelName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    VideoMode = table.Column<int>(type: "INTEGER", nullable: false),
                    PixelFormat = table.Column<int>(type: "INTEGER", nullable: false),
                    EnableFillKey = table.Column<bool>(type: "INTEGER", nullable: false),
                    FillDeviceIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    KeyDeviceIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    EnableGenlock = table.Column<bool>(type: "INTEGER", nullable: false),
                    EnableTimecodeOutput = table.Column<bool>(type: "INTEGER", nullable: false),
                    EmbeddedAudioChannels = table.Column<int>(type: "INTEGER", nullable: false),
                    AudioChannelMap = table.Column<string>(type: "TEXT", nullable: true),
                    MediaRootPath = table.Column<string>(type: "TEXT", nullable: false),
                    ThumbnailCachePath = table.Column<string>(type: "TEXT", nullable: false),
                    TranscodeTempPath = table.Column<string>(type: "TEXT", nullable: false),
                    LogPath = table.Column<string>(type: "TEXT", nullable: false),
                    AutoStartOnBoot = table.Column<bool>(type: "INTEGER", nullable: false),
                    ResumeAfterCrash = table.Column<bool>(type: "INTEGER", nullable: false),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    Theme = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelSettings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MediaItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    FilePath = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    MediaType = table.Column<int>(type: "INTEGER", nullable: false),
                    Duration = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    FileSize = table.Column<long>(type: "INTEGER", nullable: false),
                    VideoCodec = table.Column<string>(type: "TEXT", nullable: true),
                    AudioCodec = table.Column<string>(type: "TEXT", nullable: true),
                    Width = table.Column<int>(type: "INTEGER", nullable: false),
                    Height = table.Column<int>(type: "INTEGER", nullable: false),
                    FrameRate = table.Column<double>(type: "REAL", nullable: false),
                    AspectRatio = table.Column<double>(type: "REAL", nullable: false),
                    InPoint = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    OutPoint = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    HasValidOutPoint = table.Column<bool>(type: "INTEGER", nullable: false),
                    AspectRatioMode = table.Column<int>(type: "INTEGER", nullable: false),
                    AudioTrack = table.Column<int>(type: "INTEGER", nullable: false),
                    AudioGainDb = table.Column<double>(type: "REAL", nullable: false),
                    LoudnessLufs = table.Column<double>(type: "REAL", nullable: false),
                    Tags = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsMissing = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsCorrupt = table.Column<bool>(type: "INTEGER", nullable: false),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaItems", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "OutputDevices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Mode = table.Column<int>(type: "INTEGER", nullable: false),
                    DeviceIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    DeviceName = table.Column<string>(type: "TEXT", nullable: true),
                    StreamingUrl = table.Column<string>(type: "TEXT", nullable: true),
                    StreamKey = table.Column<string>(type: "TEXT", nullable: true),
                    StreamingBitrate = table.Column<int>(type: "INTEGER", nullable: false),
                    StreamingCodec = table.Column<string>(type: "TEXT", nullable: true),
                    StreamingPreset = table.Column<string>(type: "TEXT", nullable: true),
                    NDISourceIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    NDIGroup = table.Column<string>(type: "TEXT", nullable: true),
                    ScreenIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    IsPrimary = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutputDevices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Playlists",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    Loop = table.Column<bool>(type: "INTEGER", nullable: false),
                    AutoPlayNext = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Playlists", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Users",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    Language = table.Column<string>(type: "TEXT", nullable: false),
                    Theme = table.Column<string>(type: "TEXT", nullable: false),
                    HotkeysJson = table.Column<string>(type: "TEXT", nullable: true),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastLoginAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Users", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AdBreaks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PlaylistId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Interval = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    MaxDuration = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    FixedStartTime = table.Column<DateTime>(type: "TEXT", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    RotationMode = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdBreaks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AdBreaks_Playlists_PlaylistId",
                        column: x => x.PlaylistId,
                        principalTable: "Playlists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PlaylistItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    PlaylistId = table.Column<Guid>(type: "TEXT", nullable: false),
                    MediaItemId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Order = table.Column<int>(type: "INTEGER", nullable: false),
                    Transition = table.Column<int>(type: "INTEGER", nullable: false),
                    TransitionDuration = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    CGTemplateId = table.Column<Guid>(type: "TEXT", nullable: true),
                    Notes = table.Column<string>(type: "TEXT", nullable: true),
                    AddedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaylistItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlaylistItems_CGTemplates_CGTemplateId",
                        column: x => x.CGTemplateId,
                        principalTable: "CGTemplates",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PlaylistItems_MediaItems_MediaItemId",
                        column: x => x.MediaItemId,
                        principalTable: "MediaItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PlaylistItems_Playlists_PlaylistId",
                        column: x => x.PlaylistId,
                        principalTable: "Playlists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ScheduleEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PlaylistId = table.Column<Guid>(type: "TEXT", nullable: false),
                    StartTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndTime = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ScheduleType = table.Column<int>(type: "INTEGER", nullable: false),
                    IsRecurring = table.Column<bool>(type: "INTEGER", nullable: false),
                    RecurrencePattern = table.Column<string>(type: "TEXT", nullable: true),
                    RecurrenceDays = table.Column<string>(type: "TEXT", nullable: true),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    Priority = table.Column<int>(type: "INTEGER", nullable: false),
                    Notes = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ScheduleEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ScheduleEntries_Playlists_PlaylistId",
                        column: x => x.PlaylistId,
                        principalTable: "Playlists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "PlayLogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    MediaItemId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PlaylistId = table.Column<Guid>(type: "TEXT", nullable: true),
                    ScheduleEntryId = table.Column<Guid>(type: "TEXT", nullable: true),
                    PlannedStartTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ActualStartTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ActualEndTime = table.Column<DateTime>(type: "TEXT", nullable: true),
                    PlannedDuration = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    ActualDuration = table.Column<TimeSpan>(type: "TEXT", nullable: false),
                    EndState = table.Column<int>(type: "INTEGER", nullable: false),
                    ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                    DroppedFrames = table.Column<int>(type: "INTEGER", nullable: false),
                    LateFrames = table.Column<int>(type: "INTEGER", nullable: false),
                    LoggedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlayLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlayLogs_MediaItems_MediaItemId",
                        column: x => x.MediaItemId,
                        principalTable: "MediaItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PlayLogs_Playlists_PlaylistId",
                        column: x => x.PlaylistId,
                        principalTable: "Playlists",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PlayLogs_ScheduleEntries_ScheduleEntryId",
                        column: x => x.ScheduleEntryId,
                        principalTable: "ScheduleEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(name: "IX_AdBreaks_PlaylistId", table: "AdBreaks", column: "PlaylistId");
            migrationBuilder.CreateIndex(name: "IX_CGTemplates_Name", table: "CGTemplates", column: "Name", unique: true);
            migrationBuilder.CreateIndex(name: "IX_MediaItems_CreatedAt", table: "MediaItems", column: "CreatedAt");
            migrationBuilder.CreateIndex(name: "IX_MediaItems_FilePath", table: "MediaItems", column: "FilePath", unique: true);
            migrationBuilder.CreateIndex(name: "IX_MediaItems_IsMissing", table: "MediaItems", column: "IsMissing");
            migrationBuilder.CreateIndex(name: "IX_MediaItems_MediaType", table: "MediaItems", column: "MediaType");
            migrationBuilder.CreateIndex(name: "IX_OutputDevices_IsPrimary", table: "OutputDevices", column: "IsPrimary");
            migrationBuilder.CreateIndex(name: "IX_PlaylistItems_CGTemplateId", table: "PlaylistItems", column: "CGTemplateId");
            migrationBuilder.CreateIndex(name: "IX_PlaylistItems_MediaItemId", table: "PlaylistItems", column: "MediaItemId");
            migrationBuilder.CreateIndex(name: "IX_PlaylistItems_PlaylistId_Order", table: "PlaylistItems", columns: new[] { "PlaylistId", "Order" });
            migrationBuilder.CreateIndex(name: "IX_Playlists_Name", table: "Playlists", column: "Name", unique: true);
            migrationBuilder.CreateIndex(name: "IX_PlayLogs_ActualStartTime", table: "PlayLogs", column: "ActualStartTime");
            migrationBuilder.CreateIndex(name: "IX_PlayLogs_MediaItemId", table: "PlayLogs", column: "MediaItemId");
            migrationBuilder.CreateIndex(name: "IX_PlayLogs_PlaylistId", table: "PlayLogs", column: "PlaylistId");
            migrationBuilder.CreateIndex(name: "IX_PlayLogs_ScheduleEntryId", table: "PlayLogs", column: "ScheduleEntryId");
            migrationBuilder.CreateIndex(name: "IX_ScheduleEntries_IsActive", table: "ScheduleEntries", column: "IsActive");
            migrationBuilder.CreateIndex(name: "IX_ScheduleEntries_PlaylistId", table: "ScheduleEntries", column: "PlaylistId");
            migrationBuilder.CreateIndex(name: "IX_ScheduleEntries_StartTime", table: "ScheduleEntries", column: "StartTime");
            migrationBuilder.CreateIndex(name: "IX_Users_Username", table: "Users", column: "Username", unique: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "AdBreaks");
            migrationBuilder.DropTable(name: "ChannelSettings");
            migrationBuilder.DropTable(name: "OutputDevices");
            migrationBuilder.DropTable(name: "PlaylistItems");
            migrationBuilder.DropTable(name: "PlayLogs");
            migrationBuilder.DropTable(name: "Users");
            migrationBuilder.DropTable(name: "CGTemplates");
            migrationBuilder.DropTable(name: "MediaItems");
            migrationBuilder.DropTable(name: "ScheduleEntries");
            migrationBuilder.DropTable(name: "Playlists");
        }
    }
}
