using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Graphics;
using InstaStream.Engine.Output;
using InstaStream.Engine.Playback;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace InstaStream.Web;

public record PlayoutRemoteQueueItem(int Index, string Name, string Duration, string MediaType, bool IsPlaying);

public record PlayoutRemoteStatus(
    string State,
    string? ActiveItem,
    string? NextItem,
    string Position,
    string Duration,
    double Volume,
    bool IsMuted,
    bool NdiEnabled,
    string OutputMode,
    bool IsLive,
    bool ClockOverlay,
    bool LowerThirdOverlay,
    bool TickerOverlay,
    bool LogoOverlay);

public record PlayoutControlCommand(string Action, int? Index = null, double? Volume = null, bool? Muted = null, string? Layer = null);

public interface IPlayoutRemoteBridge
{
    PlayoutRemoteStatus GetStatus();
    Task<PlayoutRemoteStatus> GetStatusAsync() => Task.FromResult(GetStatus());
    IReadOnlyList<PlayoutRemoteQueueItem> GetQueue();
    Task<(bool Success, string Message)> ExecuteCommandAsync(PlayoutControlCommand command);
}

/// <summary>
/// Standalone or in-process remote bridge wired directly to the live IPlaybackEngine, SkiaCGOverlayEngine, and INdiOutputService.
/// </summary>
public sealed class EnginePlayoutRemoteBridge : IPlayoutRemoteBridge
{
    private readonly IPlaybackEngine _engine;
    private readonly INdiOutputService? _ndi;
    private readonly SkiaCGOverlayEngine? _cg;
    private readonly Func<IReadOnlyList<PlayoutRemoteQueueItem>>? _queueProvider;
    private readonly Func<string, Task<(bool, string)>>? _customActionHandler;
    private readonly Func<bool>? _isLockedChecker;

    public EnginePlayoutRemoteBridge(
        IPlaybackEngine engine,
        INdiOutputService? ndi = null,
        SkiaCGOverlayEngine? cg = null,
        Func<IReadOnlyList<PlayoutRemoteQueueItem>>? queueProvider = null,
        Func<string, Task<(bool, string)>>? customActionHandler = null,
        Func<bool>? isLockedChecker = null)
    {
        _engine = engine;
        _ndi = ndi;
        _cg = cg;
        _queueProvider = queueProvider;
        _customActionHandler = customActionHandler;
        _isLockedChecker = isLockedChecker;
    }

    public PlayoutRemoteStatus GetStatus()
        => GetStatusAsync().GetAwaiter().GetResult();

    public async Task<PlayoutRemoteStatus> GetStatusAsync()
    {
        var next = await _engine.GetNextItemAsync().ConfigureAwait(false);
        return new PlayoutRemoteStatus(
            State: _engine.State.ToString(),
            ActiveItem: _engine.CurrentItem?.Name,
            NextItem: next?.Name,
            Position: _engine.Position.ToString(@"hh\:mm\:ss"),
            Duration: _engine.Duration.ToString(@"hh\:mm\:ss"),
            Volume: Math.Round(_engine.Volume, 2),
            IsMuted: _engine.IsMuted,
            NdiEnabled: _ndi?.IsEnabled ?? false,
            OutputMode: (_ndi?.IsEnabled == true) ? $"NDI ({_ndi.SourceName}) + Preview" : "Simulated Preview",
            IsLive: _engine.State == PlaybackState.Playing,
            ClockOverlay: _cg?.IsClockEnabled ?? false,
            LowerThirdOverlay: _cg?.IsLowerThirdEnabled ?? false,
            TickerOverlay: _cg?.IsTickerEnabled ?? false,
            LogoOverlay: _cg?.IsLogoEnabled ?? false);
    }

    public IReadOnlyList<PlayoutRemoteQueueItem> GetQueue()
        => _queueProvider?.Invoke() ?? Array.Empty<PlayoutRemoteQueueItem>();

    public async Task<(bool Success, string Message)> ExecuteCommandAsync(PlayoutControlCommand command)
    {
        if (_isLockedChecker?.Invoke() == true)
        {
            return (false, "Operator Lock is active. Unlock controls on the main console first.");
        }

        var action = command.Action.Trim().ToLowerInvariant();
        if (_customActionHandler != null)
        {
            var custom = await _customActionHandler(action).ConfigureAwait(false);
            if (custom.Item1) return custom;
        }

        bool IsValidQueueIndex(int idx)
        {
            if (idx < 0) return false;
            if (_queueProvider == null) return true;
            return idx < _queueProvider().Count;
        }

        switch (action)
        {
            case "play":
                return (await _engine.PlayAsync().ConfigureAwait(false), "Play triggered.");
            case "pause":
                await _engine.PauseAsync().ConfigureAwait(false);
                return (true, "Paused.");
            case "stop":
                await _engine.StopAsync().ConfigureAwait(false);
                return (true, "Stopped (queue preserved).");
            case "next":
                await _engine.NextAsync().ConfigureAwait(false);
                return (true, "Advanced to next clip.");
            case "previous":
                await _engine.PreviousAsync().ConfigureAwait(false);
                return (true, "Moved to previous clip.");
            case "cue":
                if (command.Index.HasValue && IsValidQueueIndex(command.Index.Value) && _engine is FFmpegPlaybackEngine ffe)
                {
                    return (await ffe.CueItemAsync(command.Index.Value).ConfigureAwait(false), $"Cued item {command.Index.Value}.");
                }
                return (false, "Cue requires a valid item index.");
            case "take":
                if (command.Index.HasValue)
                {
                    if (!IsValidQueueIndex(command.Index.Value))
                    {
                        return (false, $"Invalid item index {command.Index.Value}.");
                    }
                    await _engine.SeekToItemAsync(command.Index.Value).ConfigureAwait(false);
                    return (true, $"Taking item {command.Index.Value}.");
                }
                return (await _engine.PlayAsync().ConfigureAwait(false), "Play triggered.");
            case "volume":
                if (command.Volume.HasValue && double.IsFinite(command.Volume.Value))
                {
                    _engine.Volume = Math.Clamp(command.Volume.Value, 0.0, 2.0);
                    return (true, $"Volume set to {Math.Round(_engine.Volume * 100)}%.");
                }
                return (false, "Valid finite volume value is required.");
            case "mute":
                _engine.IsMuted = command.Muted ?? !_engine.IsMuted;
                return (true, _engine.IsMuted ? "Audio muted." : "Audio unmuted.");
            case "toggle-ndi":
                if (_ndi == null) return (false, "NDI output service unavailable.");
                bool state = _ndi.SetEnabled(!_ndi.IsEnabled);
                return (true, state ? "NDI enabled." : "NDI disabled.");
            case "toggle-cg":
                if (_cg == null) return (false, "CG overlay engine unavailable.");
                switch (command.Layer?.ToLowerInvariant())
                {
                    case "clock":
                        _cg.IsClockEnabled = !_cg.IsClockEnabled;
                        _cg.NotifyOverlayChanged();
                        return (true, $"Clock overlay {(_cg.IsClockEnabled ? "enabled" : "disabled")}.");
                    case "lowerthird":
                        _cg.IsLowerThirdEnabled = !_cg.IsLowerThirdEnabled;
                        _cg.NotifyOverlayChanged();
                        return (true, $"Lower third {(_cg.IsLowerThirdEnabled ? "enabled" : "disabled")}.");
                    case "ticker":
                        _cg.IsTickerEnabled = !_cg.IsTickerEnabled;
                        _cg.NotifyOverlayChanged();
                        return (true, $"Ticker {(_cg.IsTickerEnabled ? "enabled" : "disabled")}.");
                    case "logo":
                        _cg.IsLogoEnabled = !_cg.IsLogoEnabled;
                        _cg.NotifyOverlayChanged();
                        return (true, $"Logo bug {(_cg.IsLogoEnabled ? "enabled" : "disabled")}.");
                    default:
                        return (false, "Unknown CG layer.");
                }
            default:
                return (false, $"Unsupported action '{command.Action}'.");
        }
    }
}

public static class PlayoutRemoteHost
{
    private static readonly string[] ValidActions =
    {
        "play", "pause", "stop", "next", "previous", "cue", "take", "volume", "mute", "toggle-ndi", "toggle-cg"
    };

    public static string GetOrCreateProtectedApiKey(string? keyFilePath = null)
    {
        keyFilePath ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InstaStream",
            "remote-api.key");

        try
        {
            if (File.Exists(keyFilePath))
            {
                var protectedContent = File.ReadAllText(keyFilePath).Trim();
                var plain = StreamCredentialProtector.Unprotect(protectedContent);
                if (!string.IsNullOrWhiteSpace(plain) && plain.Length >= 16)
                {
                    return plain;
                }
            }

            var bytes = RandomNumberGenerator.GetBytes(24);
            string generated = Convert.ToBase64String(bytes)
                .Replace('+', '-')
                .Replace('/', '_')
                .TrimEnd('=');

            var dir = Path.GetDirectoryName(keyFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(keyFilePath, StreamCredentialProtector.Protect(generated));
            return generated;
        }
        catch
        {
            return Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        }
    }

    public static void MapPlayoutEndpoints(WebApplication app, IPlayoutRemoteBridge bridge, string requiredApiKey)
    {
        var apiKeyLimiter = new FailedAttemptLimiter(maxFailures: 5, cooldown: TimeSpan.FromSeconds(30));

        IResult? AuthorizeRequest(HttpRequest request)
        {
            string clientKey = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "local";
            if (apiKeyLimiter.IsBlocked(clientKey, out var remaining))
            {
                return Results.Json(
                    new { error = $"Too many failed API key attempts. Retry after {Math.Max(1, (int)Math.Ceiling(remaining.TotalSeconds))}s." },
                    statusCode: StatusCodes.Status429TooManyRequests);
            }

            if (!request.Headers.TryGetValue("X-Api-Key", out var supplied) || string.IsNullOrEmpty(requiredApiKey))
            {
                apiKeyLimiter.RecordFailure(clientKey);
                AppLog.Warn("WebRemote", $"Unauthorized API request from {clientKey} (missing X-Api-Key).");
                return Results.Unauthorized();
            }

            var a = Encoding.UTF8.GetBytes(supplied.ToString());
            var b = Encoding.UTF8.GetBytes(requiredApiKey);
            if (a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b))
            {
                apiKeyLimiter.Reset(clientKey);
                return null;
            }

            apiKeyLimiter.RecordFailure(clientKey);
            AppLog.Warn("WebRemote", $"Unauthorized API request from {clientKey} (invalid X-Api-Key).");
            return Results.Unauthorized();
        }

        app.MapGet("/", () => Results.Content(BuildRemoteHtml(), "text/html", Encoding.UTF8));

        app.MapGet("/health", () => Results.Ok(new
        {
            status = "Healthy",
            service = "InstaStream Playout Remote API",
            version = "1.1.0",
            engineBackend = "MediaFoundation + NDI + SkiaCG"
        }));

        app.MapGet("/api/playout/status", async (HttpRequest request) =>
        {
            if (AuthorizeRequest(request) is { } failure) return failure;
            return Results.Ok(await bridge.GetStatusAsync().ConfigureAwait(false));
        });

        app.MapGet("/api/playout/playlist", (HttpRequest request) =>
        {
            if (AuthorizeRequest(request) is { } failure) return failure;
            return Results.Ok(bridge.GetQueue());
        });

        app.MapPost("/api/playout/control", async (HttpRequest request, PlayoutControlCommand? command) =>
        {
            if (AuthorizeRequest(request) is { } failure) return failure;

            if (command == null || string.IsNullOrWhiteSpace(command.Action))
            {
                return Results.BadRequest(new { error = "Action parameter is required." });
            }

            var normalized = command.Action.Trim().ToLowerInvariant();
            if (!ValidActions.Contains(normalized))
            {
                return Results.BadRequest(new { error = $"Invalid action '{command.Action}'." });
            }

            var (success, message) = await bridge.ExecuteCommandAsync(command).ConfigureAwait(false);
            if (!success)
            {
                return Results.BadRequest(new { error = message });
            }

            return Results.Ok(new
            {
                success = true,
                action = normalized,
                message,
                status = await bridge.GetStatusAsync().ConfigureAwait(false)
            });
        });
    }

    public static async Task<WebApplication> StartEmbeddedAsync(int port, string apiKey, IPlayoutRemoteBridge bridge)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        var app = builder.Build();
        MapPlayoutEndpoints(app, bridge, apiKey);
        try
        {
            await app.StartAsync().ConfigureAwait(false);
            return app;
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string BuildRemoteHtml() => """
<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>Insta Stream Remote Console</title>
<style>
  body { font-family: Segoe UI, sans-serif; background:#14161b; color:#f0f2f5; margin:0; padding:16px; }
  .card { background:#1e222a; border:1px solid #2e3440; border-radius:8px; padding:16px; max-width:680px; margin:0 auto 14px; }
  h2 { margin:0 0 10px; font-size:18px; }
  .row { display:flex; gap:8px; flex-wrap:wrap; margin-top:10px; }
  button { background:#2b313c; color:#fff; border:1px solid #434c5e; padding:10px 14px; border-radius:6px; cursor:pointer; font-weight:600; }
  button.primary { background:#0078d4; border-color:#005a9e; }
  button.danger { background:#a82424; border-color:#7d1818; }
  input { background:#101216; color:#fff; border:1px solid #3b4252; padding:8px 10px; border-radius:6px; width:260px; }
  .badge { display:inline-block; padding:4px 8px; border-radius:4px; font-size:12px; font-weight:700; background:#2b313c; }
  .live { background:#c62828; }
  .list-item { padding:8px 10px; border-bottom:1px solid #2b313c; display:flex; justify-content:space-between; align-items:center; }
</style>
</head>
<body>
  <div class="card">
    <h2>Insta Stream Web Remote</h2>
    <div class="row">
      <input id="apiKey" type="password" placeholder="Enter Remote API Key (see Settings)" />
      <button onclick="saveKey()">Connect</button>
      <span id="stateBadge" class="badge">DISCONNECTED</span>
    </div>
    <p id="nowPlaying" style="margin:12px 0 4px;font-size:16px;font-weight:bold;">-</p>
    <p id="timeInfo" style="margin:0;color:#88c0d0;font-family:Consolas,monospace;">00:00:00 / 00:00:00</p>
    <div class="row">
      <button class="primary" onclick="sendCmd('play')">PLAY</button>
      <button onclick="sendCmd('pause')">PAUSE</button>
      <button class="danger" onclick="sendCmd('stop')">STOP</button>
      <button onclick="sendCmd('previous')">PREV</button>
      <button onclick="sendCmd('next')">NEXT</button>
      <button onclick="sendCmd('mute')">MUTE</button>
      <button onclick="sendCmd('toggle-ndi')">NDI ON/OFF</button>
    </div>
    <div class="row">
      <button onclick="sendCmd('toggle-cg',null,'clock')">Clock CG</button>
      <button onclick="sendCmd('toggle-cg',null,'lowerthird')">Lower Third</button>
      <button onclick="sendCmd('toggle-cg',null,'ticker')">Ticker</button>
      <button onclick="sendCmd('toggle-cg',null,'logo')">Logo Bug</button>
    </div>
  </div>
  <div class="card">
    <h2>Playlist Queue</h2>
    <div id="queue"></div>
  </div>
<script>
const keyEl = document.getElementById('apiKey');
keyEl.value = localStorage.getItem('instastream_key') || '';
function saveKey() { localStorage.setItem('instastream_key', keyEl.value); refresh(); }
function headers() { return { 'Content-Type':'application/json', 'X-Api-Key': keyEl.value }; }
async function sendCmd(action, index=null, layer=null) {
  await fetch('/api/playout/control', { method:'POST', headers:headers(), body:JSON.stringify({action, index, layer}) });
  refresh();
}
async function refresh() {
  if (!keyEl.value) return;
  try {
    const r = await fetch('/api/playout/status', { headers:headers() });
    if (!r.ok) { document.getElementById('stateBadge').textContent = 'AUTH REQUIRED ('+r.status+')'; return; }
    const s = await r.json();
    const b = document.getElementById('stateBadge');
    b.textContent = s.state.toUpperCase() + (s.ndiEnabled ? ' • NDI ON' : '');
    b.className = 'badge' + (s.isLive ? ' live' : '');
    document.getElementById('nowPlaying').textContent = (s.activeItem || 'No Active Media') + (s.nextItem ? '  →  Next: ' + s.nextItem : '');
    document.getElementById('timeInfo').textContent = s.position + ' / ' + s.duration + ' | ' + s.outputMode;
    const pr = await fetch('/api/playout/playlist', { headers:headers() });
    if (pr.ok) {
      const items = await pr.json();
      const q = document.getElementById('queue');
      const frag = document.createDocumentFragment();
      for (const i of items) {
        const row = document.createElement('div');
        row.className = 'list-item';
        const label = document.createElement('span');
        label.textContent = `${i.index + 1}. ${i.name} (${i.duration})`;
        const btn = document.createElement('button');
        btn.textContent = i.isPlaying ? 'ON AIR' : 'TAKE';
        const idx = Number(i.index);
        btn.addEventListener('click', () => sendCmd('take', idx));
        row.appendChild(label);
        row.appendChild(btn);
        frag.appendChild(row);
      }
      q.replaceChildren(frag);
    }
  } catch {}
}
setInterval(refresh, 1500);
refresh();
</script>
</body>
</html>
""";
}
