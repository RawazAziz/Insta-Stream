using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using InstaStream.Core.Domain;
using InstaStream.UI.Services;
using Xunit;

namespace InstaStream.Tests;

public sealed class CoreAndSecurityTests : IDisposable
{
    private readonly string _tempDir;

    public CoreAndSecurityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "InstaStreamTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void FailedAttemptLimiter_BlocksAtThreshold_AndUnblocksAfterCooldownOrReset()
    {
        var now = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        var limiter = new FailedAttemptLimiter(maxFailures: 3, cooldown: TimeSpan.FromSeconds(30), utcNow: () => now);

        limiter.RecordFailure("client1");
        limiter.RecordFailure("client1");
        Assert.False(limiter.IsBlocked("client1", out _));

        limiter.RecordFailure("client1");
        Assert.True(limiter.IsBlocked("client1", out var remaining));
        Assert.Equal(30, (int)remaining.TotalSeconds);

        now = now.AddSeconds(31);
        Assert.False(limiter.IsBlocked("client1", out _));

        limiter.RecordFailure("client2");
        limiter.RecordFailure("client2");
        limiter.Reset("client2");
        limiter.RecordFailure("client2");
        Assert.False(limiter.IsBlocked("client2", out _));
    }

    [Fact]
    public void StreamCredentialProtector_ProtectsWithDpapiAndRoundTrips()
    {
        const string secret = "live_rtmp_secret_key_9988";
        string protectedValue = StreamCredentialProtector.Protect(secret);

        Assert.StartsWith("ENC:", protectedValue, StringComparison.Ordinal);
        Assert.True(StreamCredentialProtector.IsProtected(protectedValue));
        Assert.Equal(secret, StreamCredentialProtector.Unprotect(protectedValue));
        Assert.Equal("legacyPlain", StreamCredentialProtector.Unprotect("OBF:bGVnYWN5UGxhaW4="));
    }

    [Fact]
    public async Task AppPreferencesStore_SanitizesInvalidFontSizeAndPort()
    {
        string prefsFile = Path.Combine(_tempDir, "prefs.json");
        var store = new AppPreferencesStore(prefsFile);

        await store.SaveAsync(new AppPreferences
        {
            WebRemotePort = 80,
            PlaylistFontSize = 99.0,
            AutoFillEnabled = true,
            SelectedFillerPlaylistName = "Filler Loop"
        });

        var loaded = await store.LoadAsync();
        Assert.Equal(5080, loaded.WebRemotePort);
        Assert.Equal(11.0, loaded.PlaylistFontSize);
        Assert.True(loaded.AutoFillEnabled);
        Assert.Equal("Filler Loop", loaded.SelectedFillerPlaylistName);

        await store.SaveAsync(new AppPreferences
        {
            WebRemotePort = 8088,
            PlaylistFontSize = 16.0,
            FollowOnAirRow = false,
            RundownColumnWidths = new System.Collections.Generic.Dictionary<string, double> { ["Duration"] = 95.0 },
            RundownColumnDisplayIndices = new System.Collections.Generic.Dictionary<string, int> { ["Duration"] = 2 }
        });
        var valid = await store.LoadAsync();
        Assert.Equal(8088, valid.WebRemotePort);
        Assert.Equal(16.0, valid.PlaylistFontSize);
        Assert.False(valid.FollowOnAirRow);
        Assert.Equal(95.0, valid.RundownColumnWidths["Duration"]);
        Assert.Equal(2, valid.RundownColumnDisplayIndices["Duration"]);
    }

    [Fact]
    public void AppThemeManager_ApplyPlaylistFontSize_ClampsAndPopulatesResources()
    {
        var resources = new ResourceDictionary();
        AppThemeManager.ApplyPlaylistFontSize(30.0, resources);

        Assert.Equal(24.0, (double)resources["StudioPlaylistFontSize"]);
        Assert.Equal(23.5, (double)resources["StudioPlaylistTrimFontSize"]);
        Assert.Equal(16.0, (double)resources["StudioPlaylistHeaderFontSize"]);
        Assert.True((double)resources["StudioPlaylistRowMinHeight"] >= 45.0);

        AppThemeManager.ApplyPlaylistFontSize(double.NaN, resources);
        Assert.Equal(11.0, (double)resources["StudioPlaylistFontSize"]);
    }

    [Fact]
    public void AppLog_WritesFormattedEntriesToOverrideDirectory()
    {
        string logDir = Path.Combine(_tempDir, "logs");
        AppLog.Error("UnitTest", "Test failure recorded", new InvalidOperationException("Boom"), logDir);

        var files = Directory.GetFiles(logDir, "instastream-*.log");
        Assert.Single(files);
        string content = File.ReadAllText(files[0]);
        Assert.Contains("[ERROR] [UnitTest] Test failure recorded | InvalidOperationException: Boom", content);
    }
}
