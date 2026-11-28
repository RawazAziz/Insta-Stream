using System;
using System.IO;
using System.Text.Json;

namespace InstaStream.Engine.Services;

public sealed record CrashRecoveryState(
    string PlaylistName,
    int ActiveItemIndex,
    string FilePath,
    long PositionTicks,
    bool WasPlaying,
    bool CleanShutdown,
    DateTime UpdatedUtc);

/// <summary>
/// Persists lightweight active-playout checkpoint state to disk so unexpected process crashes
/// can automatically resume playback near the exact on-air item and position on relaunch.
/// </summary>
public sealed class CrashRecoveryService
{
    private readonly string _statePath;
    private readonly object _lock = new();

    public CrashRecoveryService(string? statePath = null)
    {
        _statePath = statePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InstaStream",
            "crash-state.json");
    }

    public void SaveCheckpoint(string playlistName, int activeIndex, string filePath, TimeSpan position, bool wasPlaying)
    {
        var state = new CrashRecoveryState(
            playlistName,
            activeIndex,
            filePath,
            position.Ticks,
            wasPlaying,
            CleanShutdown: false,
            UpdatedUtc: DateTime.UtcNow);
        WriteAtomic(state);
    }

    public void MarkCleanShutdown()
    {
        var state = new CrashRecoveryState(
            string.Empty,
            -1,
            string.Empty,
            0,
            false,
            CleanShutdown: true,
            UpdatedUtc: DateTime.UtcNow);
        WriteAtomic(state);
    }

    public CrashRecoveryState? TryLoadRecoverableState()
    {
        lock (_lock)
        {
            if (!File.Exists(_statePath)) return null;
            try
            {
                var json = File.ReadAllText(_statePath);
                var state = JsonSerializer.Deserialize<CrashRecoveryState>(json);
                if (state == null || state.CleanShutdown || string.IsNullOrWhiteSpace(state.FilePath))
                {
                    return null;
                }
                return state;
            }
            catch
            {
                return null;
            }
        }
    }

    private void WriteAtomic(CrashRecoveryState state)
    {
        lock (_lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_statePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = _statePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(state));
                File.Move(tmp, _statePath, overwrite: true);
            }
            catch { }
        }
    }
}
