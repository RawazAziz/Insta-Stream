using System;
using System.IO;
using System.Linq;
using System.Text;

namespace InstaStream.Core.Domain;

/// <summary>
/// Thread-safe lightweight diagnostic logger writing bounded daily log files to LocalApplicationData\InstaStream\logs.
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly string DefaultLogDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "InstaStream",
        "logs");

    private static DateTime _lastPruneDateUtc = DateTime.MinValue;

    public static string LogDirectory => DefaultLogDir;

    public static void Info(string source, string message, string? directoryOverride = null)
        => Write("INFO", source, message, null, directoryOverride);

    public static void Warn(string source, string message, Exception? ex = null, string? directoryOverride = null)
        => Write("WARN", source, message, ex, directoryOverride);

    public static void Error(string source, string message, Exception? ex = null, string? directoryOverride = null)
        => Write("ERROR", source, message, ex, directoryOverride);

    private static void Write(string level, string source, string message, Exception? ex, string? directoryOverride)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(directoryOverride) ? DefaultLogDir : directoryOverride;
            var nowUtc = DateTime.UtcNow;
            var line = FormatEntry(nowUtc, level, source, message, ex);

            lock (Gate)
            {
                Directory.CreateDirectory(dir);
                var file = Path.Combine(dir, $"instastream-{nowUtc:yyyyMMdd}.log");
                File.AppendAllText(file, line, Encoding.UTF8);

                if (nowUtc.Date != _lastPruneDateUtc)
                {
                    _lastPruneDateUtc = nowUtc.Date;
                    PruneOldLogs(dir, keepCount: 14);
                }
            }
        }
        catch
        {
            // Logging must never destabilize live broadcast playback
        }
    }

    internal static string FormatEntry(DateTime utcTimestamp, string level, string source, string message, Exception? ex)
    {
        var sb = new StringBuilder();
        sb.Append(utcTimestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"));
        sb.Append(" [").Append(level).Append("] ");
        sb.Append('[').Append(string.IsNullOrWhiteSpace(source) ? "App" : source).Append("] ");
        sb.Append(message);
        if (ex != null)
        {
            sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
            if (!string.IsNullOrWhiteSpace(ex.StackTrace))
            {
                sb.AppendLine().Append(ex.StackTrace);
            }
        }
        sb.AppendLine();
        return sb.ToString();
    }

    private static void PruneOldLogs(string dir, int keepCount)
    {
        try
        {
            var files = new DirectoryInfo(dir)
                .GetFiles("instastream-*.log")
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(keepCount);

            foreach (var old in files)
            {
                try { old.Delete(); } catch { }
            }
        }
        catch
        {
            // Ignore pruning errors
        }
    }
}
