using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using InstaStream.Core.Domain;

namespace InstaStream.Engine.Services;

/// <summary>
/// Fetches and polls live ticker text from RSS/Atom feeds, plain text files, or CSV/TSV files.
/// </summary>
public sealed class TickerDataFeedService : IDisposable
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private bool _disposed;

    public bool IsPolling => _pollTask != null && !_pollTask.IsCompleted;

    public event EventHandler<string>? TickerUpdated;
    public event EventHandler<string>? FeedError;

    public async Task<string> FetchTickerTextAsync(TickerDataSourceType sourceType, string sourceLocation)
    {
        if (string.IsNullOrWhiteSpace(sourceLocation))
            return string.Empty;

        var loc = sourceLocation.Trim();
        switch (sourceType)
        {
            case TickerDataSourceType.TextFile:
                if (!File.Exists(loc)) return string.Empty;
                var txtLines = await File.ReadAllLinesAsync(loc).ConfigureAwait(false);
                return JoinTickerItems(txtLines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()));

            case TickerDataSourceType.CSV:
            case TickerDataSourceType.Excel:
                if (!File.Exists(loc)) return string.Empty;
                var rows = await File.ReadAllLinesAsync(loc).ConfigureAwait(false);
                var items = new List<string>();
                foreach (var row in rows)
                {
                    if (string.IsNullOrWhiteSpace(row)) continue;
                    var sep = row.Contains('\t') ? '\t' : ',';
                    var cells = row.Split(sep).Select(c => c.Trim().Trim('"')).Where(c => !string.IsNullOrWhiteSpace(c));
                    var joined = string.Join(" - ", cells);
                    if (!string.IsNullOrWhiteSpace(joined)) items.Add(joined);
                }
                return JoinTickerItems(items);

            case TickerDataSourceType.RSS:
                string xml;
                if (Uri.TryCreate(loc, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    xml = await SharedHttp.GetStringAsync(uri).ConfigureAwait(false);
                }
                else if (File.Exists(loc))
                {
                    xml = await File.ReadAllTextAsync(loc).ConfigureAwait(false);
                }
                else
                {
                    return string.Empty;
                }
                return ParseRssOrAtomTitles(xml);

            default:
                return string.Empty;
        }
    }

    public void StartPolling(
        TickerDataSourceType sourceType,
        string sourceLocation,
        TimeSpan interval,
        Action<string> onUpdated)
    {
        StopPolling();
        if (_disposed || string.IsNullOrWhiteSpace(sourceLocation)) return;

        var effectiveInterval = interval < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : interval;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _pollTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var text = await FetchTickerTextAsync(sourceType, sourceLocation).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        onUpdated(text);
                        TickerUpdated?.Invoke(this, text);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    FeedError?.Invoke(this, ex.Message);
                }

                try { await Task.Delay(effectiveInterval, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, token);
    }

    public void StopPolling()
    {
        var cts = _cts;
        var task = _pollTask;
        _cts = null;
        _pollTask = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            if (task != null)
            {
                try { task.Wait(500); } catch { }
            }
            cts.Dispose();
        }
    }

    public static string ParseRssOrAtomTitles(string xmlContent)
    {
        if (string.IsNullOrWhiteSpace(xmlContent)) return string.Empty;
        var doc = XDocument.Parse(xmlContent);

        // RSS 2.0: //item/title
        var rssTitles = doc.Descendants()
            .Where(e => e.Name.LocalName.Equals("item", StringComparison.OrdinalIgnoreCase))
            .Select(item => item.Elements().FirstOrDefault(c => c.Name.LocalName.Equals("title", StringComparison.OrdinalIgnoreCase))?.Value)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Take(15)
            .Select(t => t!.Trim())
            .ToList();

        if (rssTitles.Count > 0)
            return JoinTickerItems(rssTitles);

        // Atom: //entry/title
        var atomTitles = doc.Descendants()
            .Where(e => e.Name.LocalName.Equals("entry", StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Elements().FirstOrDefault(c => c.Name.LocalName.Equals("title", StringComparison.OrdinalIgnoreCase))?.Value)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Take(15)
            .Select(t => t!.Trim())
            .ToList();

        return JoinTickerItems(atomTitles);
    }

    private static string JoinTickerItems(IEnumerable<string> items)
        => string.Join("   •   ", items);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPolling();
    }
}
