using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace InstaStream.Engine.Graphics;

public sealed record SubtitleCue(TimeSpan Start, TimeSpan End, string Text);

/// <summary>
/// Parses standard SubRip (.srt) files and resolves active caption cues at any playback timestamp.
/// </summary>
public static partial class SrtSubtitleParser
{
    private static readonly Regex HtmlTagRegex = MyHtmlTagRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex MyHtmlTagRegex();

    public static IReadOnlyList<SubtitleCue> ParseFile(string srtPath)
    {
        if (string.IsNullOrWhiteSpace(srtPath) || !File.Exists(srtPath))
            return Array.Empty<SubtitleCue>();
        return ParseContent(File.ReadAllText(srtPath));
    }

    public static IReadOnlyList<SubtitleCue> ParseContent(string content)
    {
        var cues = new List<SubtitleCue>();
        if (string.IsNullOrWhiteSpace(content)) return cues;

        var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        var blocks = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);

        foreach (var rawBlock in blocks)
        {
            var lines = rawBlock.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length < 2) continue;

            int timeLineIdx = -1;
            for (int i = 0; i < Math.Min(2, lines.Length); i++)
            {
                if (lines[i].Contains("-->", StringComparison.Ordinal))
                {
                    timeLineIdx = i;
                    break;
                }
            }
            if (timeLineIdx < 0) continue;

            var parts = lines[timeLineIdx].Split("-->", StringSplitOptions.TrimEntries);
            if (parts.Length < 2) continue;
            if (!TryParseTimestamp(parts[0], out var start) ||
                !TryParseTimestamp(parts[1].Split(' ')[0], out var end))
            {
                continue;
            }

            if (end <= start) continue;
            var textLines = new List<string>();
            for (int i = timeLineIdx + 1; i < lines.Length; i++)
            {
                var cleaned = HtmlTagRegex.Replace(lines[i], string.Empty).Trim();
                if (!string.IsNullOrEmpty(cleaned))
                    textLines.Add(cleaned);
            }

            if (textLines.Count > 0)
            {
                cues.Add(new SubtitleCue(start, end, string.Join("\n", textLines)));
            }
        }

        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        return cues;
    }

    public static string? LookupCueText(IReadOnlyList<SubtitleCue> cues, TimeSpan position)
    {
        if (cues == null || cues.Count == 0) return null;
        int lo = 0;
        int hi = cues.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var cue = cues[mid];
            if (position < cue.Start)
            {
                hi = mid - 1;
            }
            else if (position > cue.End)
            {
                lo = mid + 1;
            }
            else
            {
                return cue.Text;
            }
        }
        return null;
    }

    public static string? TryFindMatchingSrt(string mediaFilePath)
    {
        if (string.IsNullOrWhiteSpace(mediaFilePath) || mediaFilePath.Contains("://", StringComparison.Ordinal))
            return null;
        try
        {
            var srtPath = Path.ChangeExtension(mediaFilePath, ".srt");
            return !string.IsNullOrEmpty(srtPath) && File.Exists(srtPath) ? srtPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseTimestamp(string raw, out TimeSpan timestamp)
    {
        var clean = raw.Trim().Replace(',', '.');
        return TimeSpan.TryParseExact(
            clean,
            new[] { @"hh\:mm\:ss\.fff", @"h\:mm\:ss\.fff", @"hh\:mm\:ss\.ff", @"hh\:mm\:ss" },
            CultureInfo.InvariantCulture,
            out timestamp);
    }
}
