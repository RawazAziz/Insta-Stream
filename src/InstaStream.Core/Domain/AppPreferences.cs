using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace InstaStream.Core.Domain;

/// <summary>
/// Persisted application-level operator preferences not backed by EF Core schema columns.
/// </summary>
public sealed class AppPreferences
{
    public bool WebRemoteEnabled { get; set; } = true;
    public int WebRemotePort { get; set; } = 5080;
    public AspectRatioMode DefaultAspectRatioMode { get; set; } = AspectRatioMode.Letterbox;
    public bool AutoFillEnabled { get; set; } = false;
    public string? SelectedFillerPlaylistName { get; set; }
    public double PlaylistFontSize { get; set; } = 11.0;
    public bool FollowOnAirRow { get; set; } = true;
    public bool DeckLinkOutputEnabled { get; set; } = false;
    public int DeckLinkDeviceIndex { get; set; } = 0;
    public bool AutoOptimizeHeavyClips { get; set; } = true;
    public Dictionary<string, double> RundownColumnWidths { get; set; } = new();
    public Dictionary<string, int> RundownColumnDisplayIndices { get; set; } = new();
}

/// <summary>
/// Atomic JSON store for <see cref="AppPreferences"/>.
/// </summary>
public sealed class AppPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly string _filePath;

    public AppPreferencesStore(string? filePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "InstaStream",
                "app-preferences.json")
            : filePath;
    }

    public async Task<AppPreferences> LoadAsync()
    {
        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(_filePath))
                return new AppPreferences();

            var json = await File.ReadAllTextAsync(_filePath).ConfigureAwait(false);
            var loaded = JsonSerializer.Deserialize<AppPreferences>(json, JsonOptions);
            if (loaded == null) return new AppPreferences();

            if (loaded.WebRemotePort is < 1024 or > 65535)
                loaded.WebRemotePort = 5080;

            if (double.IsNaN(loaded.PlaylistFontSize) || double.IsInfinity(loaded.PlaylistFontSize) || loaded.PlaylistFontSize is < 9.0 or > 24.0)
                loaded.PlaylistFontSize = 11.0;

            loaded.RundownColumnWidths ??= new Dictionary<string, double>();
            loaded.RundownColumnDisplayIndices ??= new Dictionary<string, int>();

            return loaded;
        }
        catch
        {
            return new AppPreferences();
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task SaveAsync(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);

        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            var tempPath = _filePath + ".tmp";
            var json = JsonSerializer.Serialize(preferences, JsonOptions);
            await File.WriteAllTextAsync(tempPath, json).ConfigureAwait(false);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            _ioGate.Release();
        }
    }
}
