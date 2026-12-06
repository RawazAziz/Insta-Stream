using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Data.EntityFramework;
using InstaStream.Data.Repositories;
using InstaStream.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace InstaStream.Tests;

public sealed class PersistenceAndRemoteApiTests : IDisposable
{
    private readonly string _tempDir;

    public PersistenceAndRemoteApiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "InstaStreamDbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private ServiceProvider BuildTestServiceProvider()
    {
        string dbPath = Path.Combine(_tempDir, "test.db");
        var services = new ServiceCollection();
        services.AddDbContext<InstaStreamDbContext>(opt => opt.UseSqlite($"Data Source={dbPath}"));
        services.AddSingleton<PlayoutPersistenceService>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task PlayoutPersistenceService_PreservesPerSlotTrimsOnDuplicateFile()
    {
        await using var sp = BuildTestServiceProvider();
        using (var initScope = sp.CreateScope())
        {
            await initScope.ServiceProvider.GetRequiredService<InstaStreamDbContext>().InitializeDatabaseAsync();
        }

        var persistence = sp.GetRequiredService<PlayoutPersistenceService>();
        var clipPath = Path.Combine(_tempDir, "promo.mp4");
        await File.WriteAllBytesAsync(clipPath, new byte[] { 1, 2, 3 });

        var slot1 = new PlaylistItem
        {
            MediaItem = new MediaItem
            {
                Name = "Promo Part 1",
                FilePath = clipPath,
                Duration = TimeSpan.FromMinutes(1),
                InPoint = TimeSpan.FromSeconds(2),
                OutPoint = TimeSpan.FromSeconds(20),
                HasValidOutPoint = true,
                AudioGainDb = -2.0
            }
        };
        var slot2 = new PlaylistItem
        {
            MediaItem = new MediaItem
            {
                Name = "Promo Part 2",
                FilePath = clipPath,
                Duration = TimeSpan.FromMinutes(1),
                InPoint = TimeSpan.FromSeconds(25),
                OutPoint = TimeSpan.FromSeconds(50),
                HasValidOutPoint = true,
                AudioGainDb = 1.5
            }
        };

        await persistence.SavePlaylistAsync("Main Rundown", new[] { slot1, slot2 }, loop: false, autoPlayNext: true);
        var loaded = await persistence.LoadOrCreatePlaylistAsync("Main Rundown");

        Assert.Equal(2, loaded.Items.Count);
        var ordered = new List<PlaylistItem>(loaded.Items);
        ordered.Sort((a, b) => a.Order.CompareTo(b.Order));

        Assert.Equal(TimeSpan.FromSeconds(2), ordered[0].MediaItem!.InPoint);
        Assert.Equal(TimeSpan.FromSeconds(20), ordered[0].MediaItem!.OutPoint);
        Assert.Equal(TimeSpan.FromSeconds(25), ordered[1].MediaItem!.InPoint);
        Assert.Equal(TimeSpan.FromSeconds(50), ordered[1].MediaItem!.OutPoint);
        Assert.NotEqual(ordered[0].MediaItem!.Id, ordered[1].MediaItem!.Id);
    }

    [Fact]
    public async Task PlayoutPersistenceService_IncrementalSavePreservesUnchangedRowIds()
    {
        await using var sp = BuildTestServiceProvider();
        using (var initScope = sp.CreateScope())
        {
            await initScope.ServiceProvider.GetRequiredService<InstaStreamDbContext>().InitializeDatabaseAsync();
        }

        var persistence = sp.GetRequiredService<PlayoutPersistenceService>();
        var files = new[] { "a.mp4", "b.mp4", "c.mp4" }.Select(n => Path.Combine(_tempDir, n)).ToArray();
        foreach (var f in files) await File.WriteAllBytesAsync(f, new byte[] { 1 });

        var initialItems = files.Select((f, idx) => new PlaylistItem
        {
            MediaItem = new MediaItem { Name = $"Clip {idx}", FilePath = f, Duration = TimeSpan.FromSeconds(30) }
        }).ToList();

        await persistence.SavePlaylistAsync("Main Rundown", initialItems, loop: false, autoPlayNext: true);

        Guid[] initialRowIds;
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            initialRowIds = await db.PlaylistItems
                .OrderBy(i => i.Order)
                .Select(i => i.Id)
                .ToArrayAsync();
        }
        Assert.Equal(3, initialRowIds.Length);

        // Trim only item 1 and append item 3; item 0 and 2 remain untouched
        initialItems[1].MediaItem!.InPoint = TimeSpan.FromSeconds(5);
        initialItems.Add(new PlaylistItem
        {
            MediaItem = new MediaItem { Name = "Clip 3", FilePath = files[0], Duration = TimeSpan.FromSeconds(30) }
        });

        await persistence.SavePlaylistAsync("Main Rundown", initialItems, loop: false, autoPlayNext: true);

        Guid[] updatedRowIds;
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<InstaStreamDbContext>();
            updatedRowIds = await db.PlaylistItems
                .OrderBy(i => i.Order)
                .Select(i => i.Id)
                .ToArrayAsync();
        }

        Assert.Equal(4, updatedRowIds.Length);
        Assert.Equal(initialRowIds[0], updatedRowIds[0]);
        Assert.Equal(initialRowIds[1], updatedRowIds[1]);
        Assert.Equal(initialRowIds[2], updatedRowIds[2]);
    }

    [Fact]
    public async Task PlayoutPersistenceService_OperatorPinLocksOutAfterRepeatedFailures()
    {
        await using var sp = BuildTestServiceProvider();
        using (var initScope = sp.CreateScope())
        {
            await initScope.ServiceProvider.GetRequiredService<InstaStreamDbContext>().InitializeDatabaseAsync();
        }

        var persistence = sp.GetRequiredService<PlayoutPersistenceService>();
        await persistence.SaveOperatorPinAsync(lockEnabled: true, newPin: "4321");

        Assert.True(await persistence.VerifyOperatorPinAsync("4321"));

        for (int i = 0; i < 5; i++)
        {
            Assert.False(await persistence.VerifyOperatorPinAsync("0000"));
        }

        // Now locked out even for the right PIN until cooldown elapses
        Assert.False(await persistence.VerifyOperatorPinAsync("4321"));
    }

    private sealed class StubBridge : IPlayoutRemoteBridge
    {
        public string? LastAction { get; private set; }
        public PlayoutRemoteStatus GetStatus() => new("Playing", "Clip 1", "Clip 2", "00:00:10", "00:01:00", 1.0, false, true, "NDI", true, false, false, false, false);
        public IReadOnlyList<PlayoutRemoteQueueItem> GetQueue() => new[] { new PlayoutRemoteQueueItem(0, "Clip 1", "00:01:00", "Video", true) };
        public Task<(bool Success, string Message)> ExecuteCommandAsync(PlayoutControlCommand command)
        {
            LastAction = command.Action;
            return Task.FromResult((true, "OK"));
        }
    }

    private static HttpClient CreateLoopbackClient(Microsoft.AspNetCore.Builder.WebApplication app)
    {
        var raw = new List<string>(app.Urls)[0];
        var uri = new UriBuilder(raw) { Host = "127.0.0.1" }.Uri;
        return new HttpClient { BaseAddress = uri };
    }

    [Fact]
    public async Task PlayoutRemoteHost_EnforcesApiKeyAndRateLimit()
    {
        const string key = "test-secret-api-key-123456";
        var bridge = new StubBridge();
        await using var app = await PlayoutRemoteHost.StartEmbeddedAsync(0, key, bridge);
        using var client = CreateLoopbackClient(app);

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // 5 unauthorized calls should return 401; 6th should return 429 TooManyRequests
        for (int i = 0; i < 5; i++)
        {
            var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/playout/status");
            badReq.Headers.Add("X-Api-Key", "wrong-key");
            var badResp = await client.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
        }

        var lockedReq = new HttpRequestMessage(HttpMethod.Get, "/api/playout/status");
        lockedReq.Headers.Add("X-Api-Key", key);
        var lockedResp = await client.SendAsync(lockedReq);
        Assert.Equal((HttpStatusCode)429, lockedResp.StatusCode);
    }

    [Fact]
    public async Task PlayoutRemoteHost_AuthorizedControlExecutesBridgeCommand()
    {
        const string key = "valid-secret-api-key-98765";
        var bridge = new StubBridge();
        await using var app = await PlayoutRemoteHost.StartEmbeddedAsync(0, key, bridge);
        using var client = CreateLoopbackClient(app);
        client.DefaultRequestHeaders.Add("X-Api-Key", key);

        var okStatus = await client.GetAsync("/api/playout/status");
        Assert.Equal(HttpStatusCode.OK, okStatus.StatusCode);

        var badCmd = await client.PostAsJsonAsync("/api/playout/control", new PlayoutControlCommand("invalid-op"));
        Assert.Equal(HttpStatusCode.BadRequest, badCmd.StatusCode);

        var goodCmd = await client.PostAsJsonAsync("/api/playout/control", new PlayoutControlCommand("pause"));
        Assert.Equal(HttpStatusCode.OK, goodCmd.StatusCode);
        Assert.Equal("pause", bridge.LastAction);
    }
}
