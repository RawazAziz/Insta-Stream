using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace InstaStream.UI.Services;

public sealed record AppThemeOption(string Key, string DisplayName, string Description);

public static class AppThemeManager
{
    public const string ClassicKey = "Classic";
    public const string MidnightDarkKey = "MidnightDark";
    public const string BroadcastBlueKey = "BroadcastBlue";

    public const double DefaultPlaylistFontSize = 11.0;
    public const double MinPlaylistFontSize = 9.0;
    public const double MaxPlaylistFontSize = 24.0;

    public static double CurrentPlaylistFontSize { get; private set; } = DefaultPlaylistFontSize;
    public static event Action<double>? PlaylistFontSizeChanged;

    public static IReadOnlyList<AppThemeOption> AvailableThemes { get; } = new[]
    {
        new AppThemeOption(ClassicKey, "Classic Studio", "Warm studio grey console with bronze-tan rundown and status highlights"),
        new AppThemeOption(MidnightDarkKey, "Dark", "Deep obsidian broadcast dark console and slate rundown"),
        new AppThemeOption(BroadcastBlueKey, "Blue", "Midnight navy and vibrant cobalt broadcast console")
    };

    public static string CurrentThemeKey { get; private set; } = ClassicKey;

    public static string NormalizeThemeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ClassicKey;
        var trimmed = raw.Trim();
        if (trimmed.Equals(MidnightDarkKey, StringComparison.OrdinalIgnoreCase))
            return MidnightDarkKey;
        if (trimmed.Equals(BroadcastBlueKey, StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("Blue", StringComparison.OrdinalIgnoreCase))
            return BroadcastBlueKey;
        return ClassicKey;
    }

    public static string GetDisplayName(string? themeKey)
    {
        var normalized = NormalizeThemeKey(themeKey);
        foreach (var opt in AvailableThemes)
        {
            if (opt.Key == normalized) return opt.DisplayName;
        }
        return "Classic Studio";
    }

    public static void ApplyTheme(string? themeKey, ResourceDictionary? targetResources = null)
    {
        var key = NormalizeThemeKey(themeKey);
        CurrentThemeKey = key;

        var resources = targetResources ?? Application.Current?.Resources;
        if (resources == null) return;

        var palette = key switch
        {
            MidnightDarkKey => GetDarkPalette(),
            BroadcastBlueKey => GetBluePalette(),
            _ => GetClassicPalette()
        };

        foreach (var (brushKey, hex) in palette)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            resources[brushKey] = brush;
        }
    }

    public static double NormalizePlaylistFontSize(double size)
    {
        if (double.IsNaN(size) || double.IsInfinity(size))
            return DefaultPlaylistFontSize;
        return Math.Clamp(Math.Round(size * 2.0) / 2.0, MinPlaylistFontSize, MaxPlaylistFontSize);
    }

    public static void ApplyPlaylistFontSize(double fontSize, ResourceDictionary? targetResources = null)
    {
        double normalized = NormalizePlaylistFontSize(fontSize);
        CurrentPlaylistFontSize = normalized;

        var resources = targetResources ?? Application.Current?.Resources;
        if (resources != null)
        {
            resources["StudioPlaylistFontSize"] = normalized;
            resources["StudioPlaylistTrimFontSize"] = Math.Max(MinPlaylistFontSize - 0.5, normalized - 0.5);
            resources["StudioPlaylistHeaderFontSize"] = Math.Clamp(normalized - 0.5, 10.5, 16.0);
            resources["StudioPlaylistRowMinHeight"] = Math.Max(22.0, Math.Round(normalized * 1.9 + 1.0));
        }

        PlaylistFontSizeChanged?.Invoke(normalized);
    }

    private static Dictionary<string, string> GetClassicPalette() => new()
    {
        ["StudioCanvasBrush"] = "#383838",
        ["StudioPanelBrush"] = "#424242",
        ["StudioHeaderBarBrush"] = "#323232",
        ["StudioSubStripBrush"] = "#383838",
        ["StudioTimelineStripBrush"] = "#343434",
        ["StudioToolbarStripBrush"] = "#3C3C3C",
        ["StudioFooterBarBrush"] = "#2C2C2C",
        ["StudioMeterBgBrush"] = "#333333",
        ["StudioVideoFormatBgBrush"] = "#3D3D3D",
        ["StudioCardBrush"] = "#4A4A4A",
        ["StudioInputBrush"] = "#262626",
        ["StudioBorderBrush"] = "#565656",
        ["StudioBorderStrongBrush"] = "#707070",
        ["StudioAccentBrush"] = "#3B75AD",
        ["StudioAccentHoverBrush"] = "#4A87C4",
        ["StudioButtonBgBrush"] = "#4E4E4E",
        ["StudioButtonBorderBrush"] = "#666666",
        ["StudioButtonHoverBrush"] = "#5C5C5C",
        ["StudioToggleBgBrush"] = "#353535",
        ["StudioToggleBorderBrush"] = "#585858",
        ["StudioClockFillBrush"] = "#3D75AD",
        ["StudioClockBorderBrush"] = "#A6CBEF",
        ["StudioTextPrimaryBrush"] = "#F2F4F7",
        ["StudioTextMutedBrush"] = "#BDBDBD",
        ["StudioTextDimBrush"] = "#8C8C8C",
        ["StudioPopupBgBrush"] = "#353535",
        ["StudioGridBgBrush"] = "#2D2D2D",
        ["StudioGridHeaderBgBrush"] = "#EBEBEB",
        ["StudioGridHeaderFgBrush"] = "#1A1A1A",
        ["StudioGridHeaderBorderBrush"] = "#C4C4C4",
        ["StudioGridRowBgBrush"] = "#666666",
        ["StudioGridRowAltBgBrush"] = "#6F6F6F",
        ["StudioGridRowPlayedBrush"] = "#7D6143",
        ["StudioGridRowPlayedAltBrush"] = "#8A6C4B",
        ["StudioGridLineBrush"] = "#8F9299",
        ["StudioGridRowPlayingBrush"] = "#6D7714",
        ["StudioGridRowCuedBrush"] = "#3373AE",
        ["StudioGridRowMissingBrush"] = "#E01818",
        ["StudioGridRowSelectedBrush"] = "#235C94"
    };

    private static Dictionary<string, string> GetDarkPalette() => new()
    {
        ["StudioCanvasBrush"] = "#101216",
        ["StudioPanelBrush"] = "#161A22",
        ["StudioHeaderBarBrush"] = "#12151C",
        ["StudioSubStripBrush"] = "#181C24",
        ["StudioTimelineStripBrush"] = "#141820",
        ["StudioToolbarStripBrush"] = "#191E28",
        ["StudioFooterBarBrush"] = "#0C0E12",
        ["StudioMeterBgBrush"] = "#13171F",
        ["StudioVideoFormatBgBrush"] = "#171C25",
        ["StudioCardBrush"] = "#1D222D",
        ["StudioInputBrush"] = "#0D1016",
        ["StudioBorderBrush"] = "#282F3D",
        ["StudioBorderStrongBrush"] = "#394254",
        ["StudioAccentBrush"] = "#2176C7",
        ["StudioAccentHoverBrush"] = "#2E87DC",
        ["StudioButtonBgBrush"] = "#212632",
        ["StudioButtonBorderBrush"] = "#343C4C",
        ["StudioButtonHoverBrush"] = "#2B3343",
        ["StudioToggleBgBrush"] = "#181D26",
        ["StudioToggleBorderBrush"] = "#2E3545",
        ["StudioClockFillBrush"] = "#1A4D80",
        ["StudioClockBorderBrush"] = "#3B7AB8",
        ["StudioTextPrimaryBrush"] = "#EAECEF",
        ["StudioTextMutedBrush"] = "#95A0B2",
        ["StudioTextDimBrush"] = "#626C7E",
        ["StudioPopupBgBrush"] = "#161A22",
        ["StudioGridBgBrush"] = "#0F1218",
        ["StudioGridHeaderBgBrush"] = "#1B2029",
        ["StudioGridHeaderFgBrush"] = "#A9B7CC",
        ["StudioGridHeaderBorderBrush"] = "#2B3240",
        ["StudioGridRowBgBrush"] = "#161B24",
        ["StudioGridRowAltBgBrush"] = "#1B212C",
        ["StudioGridRowPlayedBrush"] = "#3C3226",
        ["StudioGridRowPlayedAltBrush"] = "#45392B",
        ["StudioGridLineBrush"] = "#262E3D",
        ["StudioGridRowPlayingBrush"] = "#566311",
        ["StudioGridRowCuedBrush"] = "#1E568A",
        ["StudioGridRowMissingBrush"] = "#A61C1C",
        ["StudioGridRowSelectedBrush"] = "#1D446E"
    };

    private static Dictionary<string, string> GetBluePalette() => new()
    {
        ["StudioCanvasBrush"] = "#0B1626",
        ["StudioPanelBrush"] = "#122238",
        ["StudioHeaderBarBrush"] = "#0D1A2E",
        ["StudioSubStripBrush"] = "#152842",
        ["StudioTimelineStripBrush"] = "#102036",
        ["StudioToolbarStripBrush"] = "#162A46",
        ["StudioFooterBarBrush"] = "#091220",
        ["StudioMeterBgBrush"] = "#0F1E33",
        ["StudioVideoFormatBgBrush"] = "#142742",
        ["StudioCardBrush"] = "#182F4E",
        ["StudioInputBrush"] = "#0B1525",
        ["StudioBorderBrush"] = "#27456E",
        ["StudioBorderStrongBrush"] = "#3A6399",
        ["StudioAccentBrush"] = "#2B7FD4",
        ["StudioAccentHoverBrush"] = "#4094EB",
        ["StudioButtonBgBrush"] = "#1B3457",
        ["StudioButtonBorderBrush"] = "#31578A",
        ["StudioButtonHoverBrush"] = "#244470",
        ["StudioToggleBgBrush"] = "#142742",
        ["StudioToggleBorderBrush"] = "#2C4E7D",
        ["StudioClockFillBrush"] = "#2062A8",
        ["StudioClockBorderBrush"] = "#60A2EA",
        ["StudioTextPrimaryBrush"] = "#F0F5FF",
        ["StudioTextMutedBrush"] = "#A2BBE0",
        ["StudioTextDimBrush"] = "#6C88B0",
        ["StudioPopupBgBrush"] = "#122238",
        ["StudioGridBgBrush"] = "#0B1626",
        ["StudioGridHeaderBgBrush"] = "#1B3659",
        ["StudioGridHeaderFgBrush"] = "#E2EEFF",
        ["StudioGridHeaderBorderBrush"] = "#2F5485",
        ["StudioGridRowBgBrush"] = "#132642",
        ["StudioGridRowAltBgBrush"] = "#172E4F",
        ["StudioGridRowPlayedBrush"] = "#343E54",
        ["StudioGridRowPlayedAltBrush"] = "#3C4861",
        ["StudioGridLineBrush"] = "#244169",
        ["StudioGridRowPlayingBrush"] = "#1E6B42",
        ["StudioGridRowCuedBrush"] = "#2672BF",
        ["StudioGridRowMissingBrush"] = "#B5212B",
        ["StudioGridRowSelectedBrush"] = "#2D66A8"
    };
}
