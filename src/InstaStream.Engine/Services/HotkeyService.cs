using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Input;
using InstaStream.Core.Interfaces;
using DomainKeyGesture = InstaStream.Core.Interfaces.KeyGesture;

namespace InstaStream.Engine.Services;

/// <summary>
/// Manages configurable broadcast operator hotkeys (Space=Play/Pause, F5=Take, F6=Cue, F7=Stop, F8=Next, M=Mute, [ / ]=Trim).
/// </summary>
public sealed class HotkeyService : IHotkeyService
{
    private readonly Dictionary<string, DomainKeyGesture> _bindings = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _settingsPath;

    public event EventHandler<string>? HotkeyPressed;

    public HotkeyService(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InstaStream",
            "hotkeys.json");
        RegisterDefaults();
    }

    private void RegisterDefaults()
    {
        Register("PlayPause", new DomainKeyGesture(Key.Space, ModifierKeys.None));
        Register("Play", new DomainKeyGesture(Key.F5, ModifierKeys.None));
        Register("Cue", new DomainKeyGesture(Key.F6, ModifierKeys.None));
        Register("Stop", new DomainKeyGesture(Key.F7, ModifierKeys.None));
        Register("Next", new DomainKeyGesture(Key.F8, ModifierKeys.None));
        Register("Mute", new DomainKeyGesture(Key.M, ModifierKeys.None));
        Register("Jingle1", new DomainKeyGesture(Key.F1, ModifierKeys.None));
        Register("Jingle2", new DomainKeyGesture(Key.F2, ModifierKeys.None));
        Register("Jingle3", new DomainKeyGesture(Key.F3, ModifierKeys.None));
        Register("Jingle4", new DomainKeyGesture(Key.F4, ModifierKeys.None));
        Register("MarkIn", new DomainKeyGesture(Key.OemOpenBrackets, ModifierKeys.None));
        Register("MarkOut", new DomainKeyGesture(Key.OemCloseBrackets, ModifierKeys.None));
    }

    public void Register(string action, DomainKeyGesture gesture)
    {
        if (!string.IsNullOrWhiteSpace(action))
        {
            _bindings[action] = gesture;
        }
    }

    public void Unregister(string action)
    {
        _bindings.Remove(action);
    }

    public void ResetDefaults()
    {
        _bindings.Clear();
        RegisterDefaults();
    }

    public static string FormatGesture(DomainKeyGesture gesture)
    {
        var parts = new List<string>();
        if (gesture.Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (gesture.Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (gesture.Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        parts.Add(gesture.Key.ToString());
        return string.Join("+", parts);
    }

    public IEnumerable<(string Action, DomainKeyGesture Gesture)> GetRegisteredHotkeys()
        => _bindings.Select(kv => (kv.Key, kv.Value)).ToList();

    public bool TryDispatchKey(Key key, ModifierKeys modifiers)
    {
        foreach (var kv in _bindings)
        {
            if (kv.Value.Key == key && kv.Value.Modifiers == modifiers)
            {
                HotkeyPressed?.Invoke(this, kv.Key);
                return true;
            }
        }
        return false;
    }

    public async Task SaveAsync()
    {
        var dir = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var dto = _bindings.ToDictionary(kv => kv.Key, kv => new HotkeyDto((int)kv.Value.Key, (int)kv.Value.Modifiers));
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_settingsPath, json);
    }

    public async Task LoadAsync()
    {
        if (!File.Exists(_settingsPath)) return;
        try
        {
            var json = await File.ReadAllTextAsync(_settingsPath);
            var dto = JsonSerializer.Deserialize<Dictionary<string, HotkeyDto>>(json);
            if (dto != null)
            {
                foreach (var kv in dto)
                {
                    _bindings[kv.Key] = new DomainKeyGesture((Key)kv.Value.Key, (ModifierKeys)kv.Value.Modifiers);
                }
            }
        }
        catch { }
    }

    private sealed record HotkeyDto(int Key, int Modifiers);
}
