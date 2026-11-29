using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using InstaStream.Core.Domain;

namespace InstaStream.Data.Repositories;

/// <summary>
/// Serializes and deserializes broadcast playlists (.xml) preserving clip order, In/Out trim points,
/// transitions, audio tracks/gain, aspect modes, and attached CG overlay definitions.
/// </summary>
public static class PlaylistXmlSerializer
{
    public static async Task SaveAsync(string filePath, Playlist playlist)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            throw new ArgumentException("File path cannot be empty.", nameof(filePath));
        if (playlist == null)
            throw new ArgumentNullException(nameof(playlist));

        var ordered = (playlist.Items ?? Array.Empty<PlaylistItem>())
            .Where(i => i.MediaItem != null)
            .OrderBy(i => i.Order)
            .ToList();

        var root = new XElement("InstaStreamPlaylist",
            new XAttribute("Version", "1"),
            new XAttribute("Name", playlist.Name ?? "Main Rundown"),
            new XAttribute("Loop", playlist.Loop),
            new XAttribute("AutoPlayNext", playlist.AutoPlayNext),
            new XAttribute("ExportedUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture)),
            new XElement("Items",
                ordered.Select((item, idx) =>
                {
                    var media = item.MediaItem!;
                    var clipEl = new XElement("Clip",
                        new XAttribute("Order", idx),
                        new XElement("Name", media.Name ?? string.Empty),
                        new XElement("FilePath", media.FilePath ?? string.Empty),
                        new XElement("MediaType", media.MediaType.ToString()),
                        new XElement("DurationTicks", media.Duration.Ticks),
                        new XElement("Duration", media.Duration.ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture)),
                        new XElement("InPointTicks", media.InPoint.Ticks),
                        new XElement("OutPointTicks", media.OutPoint.Ticks),
                        new XElement("HasValidOutPoint", media.HasValidOutPoint),
                        new XElement("Width", media.Width),
                        new XElement("Height", media.Height),
                        new XElement("FrameRate", media.FrameRate.ToString("R", CultureInfo.InvariantCulture)),
                        new XElement("VideoCodec", media.VideoCodec ?? string.Empty),
                        new XElement("AudioCodec", media.AudioCodec ?? string.Empty),
                        new XElement("AudioTrack", media.AudioTrack.ToString()),
                        new XElement("AudioGainDb", media.AudioGainDb.ToString("R", CultureInfo.InvariantCulture)),
                        new XElement("LoudnessLufs", media.LoudnessLufs.ToString("R", CultureInfo.InvariantCulture)),
                        new XElement("AspectRatioMode", media.AspectRatioMode.ToString()),
                        new XElement("Transition", item.Transition.ToString()),
                        new XElement("TransitionDurationMs", ((int)Math.Round(item.TransitionDuration.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture))
                    );

                    if (item.FixedStartTime.HasValue)
                    {
                        clipEl.Add(new XElement("FixedStartTime", item.FixedStartTime.Value.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)));
                    }

                    if (item.CGTemplate != null)
                    {
                        clipEl.Add(new XElement("CgTemplate",
                            new XElement("Id", item.CGTemplate.Id.ToString("D")),
                            new XElement("Name", item.CGTemplate.Name ?? string.Empty),
                            new XElement("Description", item.CGTemplate.Description ?? string.Empty),
                            new XElement("JsonData", item.CGTemplate.JsonData ?? string.Empty)));
                    }

                    return clipEl;
                })));

        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root);
        var xmlText = doc.ToString(SaveOptions.None);
        await File.WriteAllTextAsync(filePath, xmlText, System.Text.Encoding.UTF8).ConfigureAwait(false);
    }

    public static async Task<(Playlist Playlist, IReadOnlyList<CGTemplate> Templates)> LoadAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Playlist file was not found.", filePath);

        string content = await File.ReadAllTextAsync(filePath, System.Text.Encoding.UTF8).ConfigureAwait(false);
        var baseDir = Path.GetDirectoryName(filePath) ?? string.Empty;
        var defaultName = Path.GetFileNameWithoutExtension(filePath);

        if (content.TrimStart().StartsWith('<'))
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };

            try
            {
                XDocument doc;
                using (var sr = new StringReader(content))
                using (var xr = XmlReader.Create(sr, settings))
                {
                    doc = XDocument.Load(xr);
                }

                var root = doc.Root ?? throw new InvalidDataException("Invalid XML rundown: missing root element.");
                if (string.Equals(root.Name.LocalName, "InstaStreamPlaylist", StringComparison.OrdinalIgnoreCase))
                {
                    return ParseNativeXmlPlaylist(root, baseDir, defaultName);
                }

                return ParseExternalXmlPlaylist(doc, baseDir, defaultName);
            }
            catch (XmlException)
            {
                // Fall back to line/INI playlist parsing when extension or body is non-XML (.ply / text)
            }
        }

        return ParseTextOrPlyPlaylist(content, baseDir, defaultName);
    }

    private static (Playlist Playlist, IReadOnlyList<CGTemplate> Templates) ParseNativeXmlPlaylist(
        XElement root,
        string baseDir,
        string defaultName)
    {
        var playlist = new Playlist
        {
            Id = Guid.NewGuid(),
            Name = (string?)root.Attribute("Name") ?? defaultName,
            Loop = ParseBool((string?)root.Attribute("Loop"), false),
            AutoPlayNext = ParseBool((string?)root.Attribute("AutoPlayNext"), true),
            Items = new List<PlaylistItem>()
        };

        var templates = new Dictionary<string, CGTemplate>(StringComparer.OrdinalIgnoreCase);
        var itemsEl = root.Element("Items");
        if (itemsEl == null)
        {
            return (playlist, Array.Empty<CGTemplate>());
        }

        int order = 0;
        foreach (var clipEl in itemsEl.Elements("Clip"))
        {
            string rawPath = ((string?)clipEl.Element("FilePath") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(rawPath)) continue;

            string resolvedPath = ResolvePlaylistPath(rawPath, baseDir);
            string name = (string?)clipEl.Element("Name") ?? Path.GetFileNameWithoutExtension(resolvedPath);
            var mediaType = Enum.TryParse<MediaType>((string?)clipEl.Element("MediaType"), true, out var mt)
                ? mt
                : InferMediaType(resolvedPath);

            TimeSpan duration = ParseTicksOrTimeSpan(clipEl.Element("DurationTicks"), clipEl.Element("Duration"));
            TimeSpan inPoint = ParseTicksOrTimeSpan(clipEl.Element("InPointTicks"), null);
            TimeSpan outPoint = ParseTicksOrTimeSpan(clipEl.Element("OutPointTicks"), null);
            bool hasValidOut = ParseBool((string?)clipEl.Element("HasValidOutPoint"), false) && outPoint > inPoint;

            bool isMissing = !IsRemoteOrLivePath(resolvedPath) && !File.Exists(resolvedPath);
            var media = new MediaItem
            {
                Id = Guid.NewGuid(),
                Name = name,
                FilePath = resolvedPath,
                MediaType = mediaType,
                Duration = duration,
                InPoint = inPoint,
                OutPoint = outPoint,
                HasValidOutPoint = hasValidOut,
                Width = ParseInt((string?)clipEl.Element("Width"), 1920),
                Height = ParseInt((string?)clipEl.Element("Height"), 1080),
                FrameRate = ParseDouble((string?)clipEl.Element("FrameRate"), 25.0),
                VideoCodec = NullIfEmpty((string?)clipEl.Element("VideoCodec")),
                AudioCodec = NullIfEmpty((string?)clipEl.Element("AudioCodec")),
                AudioTrack = Enum.TryParse<AudioTrackSelection>((string?)clipEl.Element("AudioTrack"), true, out var trk)
                    ? trk
                    : AudioTrackSelection.Auto,
                AudioGainDb = Math.Clamp(ParseDouble((string?)clipEl.Element("AudioGainDb"), 0.0), -24.0, 18.0),
                LoudnessLufs = ParseDouble((string?)clipEl.Element("LoudnessLufs"), -23.0),
                AspectRatioMode = Enum.TryParse<AspectRatioMode>((string?)clipEl.Element("AspectRatioMode"), true, out var arm)
                    ? arm
                    : AspectRatioMode.Letterbox,
                IsMissing = isMissing
            };

            var trans = Enum.TryParse<TransitionType>((string?)clipEl.Element("Transition"), true, out var tr)
                ? tr
                : TransitionType.Cut;
            int transMs = Math.Clamp(ParseInt((string?)clipEl.Element("TransitionDurationMs"), 500), 0, 5000);

            CGTemplate? cgTemplate = null;
            var cgEl = clipEl.Element("CgTemplate");
            if (cgEl != null)
            {
                string tplName = ((string?)cgEl.Element("Name") ?? string.Empty).Trim();
                string tplJson = (string?)cgEl.Element("JsonData") ?? string.Empty;
                string tplDesc = (string?)cgEl.Element("Description") ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(tplName))
                {
                    if (!templates.TryGetValue(tplName, out cgTemplate))
                    {
                        cgTemplate = new CGTemplate
                        {
                            Id = Guid.TryParse((string?)cgEl.Element("Id"), out var parsedId) ? parsedId : Guid.NewGuid(),
                            Name = tplName,
                            Description = tplDesc,
                            JsonData = tplJson
                        };
                        templates[tplName] = cgTemplate;
                    }
                }
            }

            TimeSpan? fixedStart = null;
            var fixedStartStr = ((string?)clipEl.Element("FixedStartTime"))?.Trim();
            if (!string.IsNullOrEmpty(fixedStartStr) &&
                TimeSpan.TryParse(fixedStartStr, CultureInfo.InvariantCulture, out var parsedFixed) &&
                parsedFixed >= TimeSpan.Zero && parsedFixed < TimeSpan.FromDays(1))
            {
                fixedStart = parsedFixed;
            }

            playlist.Items.Add(new PlaylistItem
            {
                Id = Guid.NewGuid(),
                Order = order++,
                MediaItemId = media.Id,
                MediaItem = media,
                Transition = trans,
                TransitionDuration = TimeSpan.FromMilliseconds(transMs),
                FixedStartTime = fixedStart,
                CGTemplateId = cgTemplate?.Id,
                CGTemplate = cgTemplate
            });
        }

        return (playlist, templates.Values.ToList());
    }

    private static (Playlist Playlist, IReadOnlyList<CGTemplate> Templates) ParseExternalXmlPlaylist(
        XDocument doc,
        string baseDir,
        string defaultName)
    {
        var playlist = new Playlist
        {
            Id = Guid.NewGuid(),
            Name = defaultName,
            AutoPlayNext = true,
            Items = new List<PlaylistItem>()
        };

        string[] pathKeys = { "FilePath", "Path", "File", "FileName", "Filename", "MediaPath", "ClipPath", "Source", "Src", "URI", "Uri" };
        string[] nameKeys = { "Name", "Title", "ClipName", "Caption" };
        int order = 0;

        foreach (var el in doc.Descendants())
        {
            if (el.HasElements)
            {
                string? rawPath = pathKeys
                    .Select(k => el.Elements().FirstOrDefault(c => string.Equals(c.Name.LocalName, k, StringComparison.OrdinalIgnoreCase))?.Value)
                    .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
                    ?? pathKeys
                        .Select(k => el.Attributes().FirstOrDefault(a => string.Equals(a.Name.LocalName, k, StringComparison.OrdinalIgnoreCase))?.Value)
                        .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                rawPath = rawPath.Trim();

                string resolvedPath = ResolvePlaylistPath(rawPath, baseDir);
                string? rawTitle = nameKeys
                    .Select(k => el.Elements().FirstOrDefault(c => string.Equals(c.Name.LocalName, k, StringComparison.OrdinalIgnoreCase))?.Value)
                    .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
                string? durationStr = el.Elements().FirstOrDefault(c => string.Equals(c.Name.LocalName, "Duration", StringComparison.OrdinalIgnoreCase))?.Value;
                TimeSpan dur = TimeSpan.TryParse(durationStr, CultureInfo.InvariantCulture, out var parsedDur) && parsedDur > TimeSpan.Zero
                    ? parsedDur
                    : TimeSpan.Zero;

                playlist.Items.Add(BuildExternalPlaylistItem(resolvedPath, rawTitle, dur, order++));
            }
        }

        return (playlist, Array.Empty<CGTemplate>());
    }

    private static (Playlist Playlist, IReadOnlyList<CGTemplate> Templates) ParseTextOrPlyPlaylist(
        string content,
        string baseDir,
        string defaultName)
    {
        var playlist = new Playlist
        {
            Id = Guid.NewGuid(),
            Name = defaultName,
            AutoPlayNext = true,
            Items = new List<PlaylistItem>()
        };

        string? pendingTitle = null;
        TimeSpan pendingDur = TimeSpan.Zero;
        int order = 0;

        foreach (var rawLine in content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(';') || line.StartsWith("[", StringComparison.Ordinal))
                continue;

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var after = line[8..];
                int comma = after.IndexOf(',');
                if (comma >= 0)
                {
                    if (double.TryParse(after[..comma].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double secs) && secs > 0)
                        pendingDur = TimeSpan.FromSeconds(secs);
                    pendingTitle = after[(comma + 1)..].Trim();
                }
                continue;
            }
            if (line.StartsWith('#')) continue;

            string? extractedPath = ExtractPathFromTextLine(line);
            if (string.IsNullOrWhiteSpace(extractedPath)) continue;

            string resolved = ResolvePlaylistPath(extractedPath, baseDir);
            playlist.Items.Add(BuildExternalPlaylistItem(resolved, pendingTitle, pendingDur, order++));
            pendingTitle = null;
            pendingDur = TimeSpan.Zero;
        }

        return (playlist, Array.Empty<CGTemplate>());
    }

    private static string? ExtractPathFromTextLine(string line)
    {
        int eqIdx = line.IndexOf('=');
        if (eqIdx > 0)
        {
            var key = line[..eqIdx].Trim();
            var val = line[(eqIdx + 1)..].Trim().Trim('"');
            if ((key.Equals("Path", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("FilePath", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("File", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("Filename", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("FileName", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(val))
            {
                return val;
            }
            return null;
        }

        foreach (var part in line.Split(new[] { '|', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = part.Trim().Trim('"');
            if (IsPlausibleMediaPath(token))
                return token;
        }

        var trimmed = line.Trim('"');
        return IsPlausibleMediaPath(trimmed) ? trimmed : null;
    }

    private static bool IsPlausibleMediaPath(string candidate) =>
        candidate.Contains("://", StringComparison.Ordinal) ||
        candidate.StartsWith(@"\\", StringComparison.Ordinal) ||
        (candidate.Length >= 3 && char.IsLetter(candidate[0]) && candidate[1] == ':' && (candidate[2] == '\\' || candidate[2] == '/')) ||
        (!candidate.Contains('=') && !candidate.StartsWith('['));

    private static PlaylistItem BuildExternalPlaylistItem(string resolvedPath, string? title, TimeSpan duration, int order)
    {
        bool isMissing = !IsRemoteOrLivePath(resolvedPath) && !File.Exists(resolvedPath);
        var media = new MediaItem
        {
            Id = Guid.NewGuid(),
            Name = !string.IsNullOrWhiteSpace(title) ? title.Trim() : Path.GetFileNameWithoutExtension(resolvedPath),
            FilePath = resolvedPath,
            MediaType = InferMediaType(resolvedPath),
            Duration = duration,
            IsMissing = isMissing
        };

        return new PlaylistItem
        {
            Id = Guid.NewGuid(),
            Order = order,
            MediaItemId = media.Id,
            MediaItem = media,
            Transition = TransitionType.Cut,
            TransitionDuration = TimeSpan.FromMilliseconds(500)
        };
    }

    private static string ResolvePlaylistPath(string rawPath, string baseDir) =>
        IsRemoteOrLivePath(rawPath) || Path.IsPathRooted(rawPath)
            ? rawPath
            : Path.GetFullPath(Path.Combine(baseDir, rawPath));

    private static bool IsRemoteOrLivePath(string path) =>
        path.Contains("://", StringComparison.Ordinal);

    private static MediaType InferMediaType(string path)
    {
        if (path.StartsWith("ndi://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("cam://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("test://", StringComparison.OrdinalIgnoreCase))
            return MediaType.LiveInput;
        if (path.Contains("://", StringComparison.Ordinal))
            return MediaType.Stream;

        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".mp3" or ".wav" or ".aac" or ".m4a" => MediaType.Audio,
            ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" => MediaType.Image,
            _ => MediaType.Video
        };
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool ParseBool(string? value, bool fallback) =>
        bool.TryParse(value, out bool parsed) ? parsed : fallback;

    private static int ParseInt(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : fallback;

    private static double ParseDouble(string? value, double fallback) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ? parsed : fallback;

    private static TimeSpan ParseTicksOrTimeSpan(XElement? ticksEl, XElement? textEl)
    {
        if (ticksEl != null && long.TryParse(ticksEl.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long ticks))
            return TimeSpan.FromTicks(Math.Max(0, ticks));
        if (textEl != null && TimeSpan.TryParse(textEl.Value, CultureInfo.InvariantCulture, out var ts))
            return ts < TimeSpan.Zero ? TimeSpan.Zero : ts;
        return TimeSpan.Zero;
    }
}
