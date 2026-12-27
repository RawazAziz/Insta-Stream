using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Decodes live and on-demand network streams (rtmp://, srt://, rtsp://, http(s):// HLS .m3u8, udp://, tcp://)
/// via an installed FFmpeg executable into normalized BGRA32 video frames and 48kHz stereo IEEE float audio frames.
/// </summary>
public sealed class FfmpegStreamDecoder : IMediaDecoder
{
    private static readonly string[] StreamPrefixes =
    {
        "rtmp://", "rtmps://", "srt://", "rtsp://", "http://", "https://", "udp://", "tcp://", "mms://"
    };

    private static readonly string[] CandidateFfmpegPaths =
    {
        Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
        @"C:\ffmpeg\bin\ffmpeg.exe",
        @"C:\Program Files\EibolSoft\FFmpeg Batch AV Converter\ffmpeg.exe",
        @"C:\Program Files (x86)\Common Files\Axel Technology\Utility\FFMpeg\ffmpeg.exe",
        @"C:\Program Files\MovieBoxPro\MovieBoxPro\FFmpeg\ffmpeg.exe"
    };

    private static string? _cachedValidatedFfmpegPath;
    private static readonly object PathLock = new();

    private readonly object _lock = new();
    private readonly ConcurrentQueue<AudioFrame> _audioQueue = new();
    private readonly StringBuilder _stderrLog = new();

    private Process? _process;
    private Stream? _videoStream;
    private TcpListener? _audioListener;
    private Task? _audioReaderTask;
    private CancellationTokenSource? _streamCts;
    private string? _currentUrl;
    private bool _attemptedAudioMapping;

    private readonly int _width;
    private readonly int _height;
    private readonly double _frameRate;
    private readonly int _frameBytes;
    private byte[] _frameScratch;
    private int _bufferedFrameBytes;
    private Task<int>? _pendingStartupRead;
    private TimeSpan _position = TimeSpan.Zero;
    private TimeSpan _nextAudioPts = TimeSpan.Zero;
    private long _frameNumber;
    private long _audioFrameNumber;
    private bool _hasAudio;
    private bool _isEndOfStream;
    private bool _isOpen;
    private bool _disposed;

    public bool HasVideo => true;
    public bool HasAudio => _hasAudio;
    public int AudioSampleRate => 48000;
    public int AudioChannels => 2;
    public TimeSpan Duration => TimeSpan.Zero; // Live / unbounded network stream
    public TimeSpan Position => _position;
    public bool IsEndOfStream => _isEndOfStream;

    public static bool IsAvailable => ResolveFfmpegPath() != null;

    public FfmpegStreamDecoder(int width = 1280, int height = 720, double frameRate = 25.0)
    {
        _width = width > 0 ? width : 1280;
        _height = height > 0 ? height : 720;
        _frameRate = frameRate > 0 ? frameRate : 25.0;
        _frameBytes = _width * _height * 4;
        _frameScratch = new byte[_frameBytes];
    }

    public static bool IsStreamUri(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (var prefix in StreamPrefixes)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string? ResolveFfmpegPath()
    {
        lock (PathLock)
        {
            if (_cachedValidatedFfmpegPath != null && File.Exists(_cachedValidatedFfmpegPath))
            {
                return _cachedValidatedFfmpegPath;
            }

            var candidates = new System.Collections.Generic.List<string>(CandidateFfmpegPaths);
            var pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        var candidate = Path.Combine(dir.Trim(), "ffmpeg.exe");
                        if (!candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                            candidates.Add(candidate);
                    }
                    catch { }
                }
            }

            foreach (var p in candidates)
            {
                if (File.Exists(p) && ValidateRawVideoCapable(p))
                {
                    _cachedValidatedFfmpegPath = p;
                    return p;
                }
            }
            return null;
        }
    }

    private static bool ValidateRawVideoCapable(string ffmpegExe)
    {
        try
        {
            using var probe = Process.Start(new ProcessStartInfo
            {
                FileName = ffmpegExe,
                Arguments = "-hide_banner -encoders",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (probe == null) return false;
            probe.ErrorDataReceived += (_, _) => { };
            probe.BeginErrorReadLine();
            string output = probe.StandardOutput.ReadToEnd();
            probe.WaitForExit(3000);
            return output.Contains("rawvideo", StringComparison.OrdinalIgnoreCase) &&
                   output.Contains("pcm_f32le", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public bool CanHandle(string filePath) => IsStreamUri(filePath);

    public Task<MediaMetadata> ReadMetadataAsync(string filePath)
    {
        if (!IsStreamUri(filePath))
        {
            throw new MediaDecodeException($"Unsupported stream URL '{filePath}'.", filePath);
        }

        if (ResolveFfmpegPath() == null)
        {
            throw new MediaDecodeException("ffmpeg.exe not found on this machine for RTMP/SRT/HLS stream decoding.", filePath);
        }

        return Task.FromResult(new MediaMetadata(
            Duration: TimeSpan.Zero,
            Width: _width,
            Height: _height,
            FrameRate: _frameRate,
            VideoCodec: "FFmpeg-Stream",
            AudioCodec: "PCM-Float32",
            FileSize: 0));
    }

    public async Task<bool> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        Close();
        if (!IsStreamUri(filePath))
        {
            throw new MediaDecodeException($"Unsupported stream URL '{filePath}'.", filePath);
        }

        _currentUrl = filePath;
        await LaunchFfmpegProcessAsync(filePath, includeAudio: true, cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task LaunchFfmpegProcessAsync(string filePath, bool includeAudio, CancellationToken cancellationToken)
    {
        string? ffmpegPath = ResolveFfmpegPath();
        if (ffmpegPath == null)
        {
            throw new MediaDecodeException("Compatible ffmpeg.exe (with rawvideo + pcm_f32le support) was not found.", filePath);
        }

        TcpListener? listener = null;
        int audioPort = 0;
        if (includeAudio)
        {
            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            audioPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var cts = new CancellationTokenSource();
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = BuildFfmpegArguments(filePath, includeAudio ? audioPort : 0, _width, _height, _frameRate),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        lock (_stderrLog) _stderrLog.Clear();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                lock (_stderrLog)
                {
                    if (_stderrLog.Length > 4096) _stderrLog.Remove(0, 2048);
                    _stderrLog.AppendLine(e.Data);
                }
            }
        };

        if (!proc.Start())
        {
            listener?.Stop();
            cts.Dispose();
            throw new MediaDecodeException($"Failed to launch FFmpeg for '{filePath}'.", filePath);
        }
        proc.BeginErrorReadLine();

        lock (_lock)
        {
            _process = proc;
            _videoStream = proc.StandardOutput.BaseStream;
            _audioListener = listener;
            _streamCts = cts;
            _attemptedAudioMapping = includeAudio;
            _position = TimeSpan.Zero;
            _nextAudioPts = TimeSpan.Zero;
            _frameNumber = 0;
            _audioFrameNumber = 0;
            _hasAudio = false;
            _isEndOfStream = false;
            _isOpen = true;
            _bufferedFrameBytes = 0;
            _pendingStartupRead = null;
        }

        if (listener != null)
        {
            _audioReaderTask = Task.Run(() => AcceptAndReadAudioLoopAsync(listener, cts.Token), cts.Token);
        }

        // Wait up to 1.5s for initial video data or early ffmpeg exit instead of a blind 120ms delay.
        Task<int> firstReadTask = proc.StandardOutput.BaseStream.ReadAsync(_frameScratch, 0, _frameBytes, cts.Token);
        await Task.WhenAny(firstReadTask, Task.Delay(1500, cancellationToken)).ConfigureAwait(false);

        if (cancellationToken.IsCancellationRequested)
        {
            Close();
            cancellationToken.ThrowIfCancellationRequested();
        }

        if (firstReadTask.IsCompleted)
        {
            int initialRead = 0;
            try
            {
                initialRead = await firstReadTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                AppLog.Warn("FfmpegStreamDecoder", $"Initial stream read failed for '{filePath}'.", ex);
            }

            if (initialRead <= 0)
            {
                await HandleFailedStartupAsync(proc, filePath, includeAudio, cancellationToken).ConfigureAwait(false);
                return;
            }

            lock (_lock)
            {
                _bufferedFrameBytes = initialRead;
                _pendingStartupRead = null;
            }
        }
        else if (proc.HasExited)
        {
            await HandleFailedStartupAsync(proc, filePath, includeAudio, cancellationToken).ConfigureAwait(false);
            return;
        }
        else
        {
            // Keep the single in-flight read handle so ReadNextFrameAsync awaits it without racing on stdout.
            lock (_lock)
            {
                _bufferedFrameBytes = 0;
                _pendingStartupRead = firstReadTask;
            }
        }
    }

    private async Task HandleFailedStartupAsync(Process proc, string filePath, bool includeAudio, CancellationToken cancellationToken)
    {
        try { if (proc.WaitForExit(300)) proc.WaitForExit(); } catch { }
        string err;
        lock (_stderrLog) err = _stderrLog.ToString().Trim();
        Close();
        if (includeAudio && err.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase))
        {
            await LaunchFfmpegProcessAsync(filePath, includeAudio: false, cancellationToken).ConfigureAwait(false);
            return;
        }
        throw new MediaDecodeException($"Stream failed to open '{filePath}': {err}", filePath);
    }

    private async Task AcceptAndReadAudioLoopAsync(TcpListener listener, CancellationToken ct)
    {
        try
        {
            using var client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            _hasAudio = true;
            await using var netStream = client.GetStream();

            const int samplesPerChunk = 1920; // 40ms @ 48kHz
            const int bytesPerChunk = samplesPerChunk * 2 * sizeof(float);
            var buf = new byte[bytesPerChunk];

            while (!ct.IsCancellationRequested)
            {
                int offset = 0;
                while (offset < bytesPerChunk && !ct.IsCancellationRequested)
                {
                    int read = await netStream.ReadAsync(buf.AsMemory(offset, bytesPerChunk - offset), ct).ConfigureAwait(false);
                    if (read <= 0) return;
                    offset += read;
                }

                var duration = TimeSpan.FromSeconds((double)samplesPerChunk / 48000.0);
                TimeSpan ts;
                lock (_lock)
                {
                    if (!_isOpen || _disposed) return;
                    if (_audioFrameNumber == 0 || Math.Abs((_nextAudioPts - _position).TotalMilliseconds) > 500)
                        ts = _position;
                    else
                        ts = _nextAudioPts;
                    _nextAudioPts = ts + duration;

                    var af = AudioFrame.AllocateFloat32(48000, 2, samplesPerChunk, ts, duration, _audioFrameNumber++, clearBuffer: false);
                    Marshal.Copy(buf, 0, af.Data, bytesPerChunk);

                    _audioQueue.Enqueue(af);
                    while (_audioQueue.Count > 32 && _audioQueue.TryDequeue(out var old))
                    {
                        old.Dispose();
                        // Re-anchor audio PTS to video clock after dropping stale queued chunks.
                        _nextAudioPts = _position;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            _ = ex;
        }
        catch (Exception ex)
        {
            AppLog.Warn("FfmpegStreamDecoder", $"Audio stream reader failed for '{_currentUrl}'.", ex);
        }
    }

    public async Task<IFrame?> ReadNextFrameAsync(CancellationToken cancellationToken = default)
    {
        Stream? stream;
        Task<int>? pendingRead;
        int offset;
        lock (_lock)
        {
            if (!_isOpen || _isEndOfStream || _videoStream == null) return null;
            stream = _videoStream;
            pendingRead = _pendingStartupRead;
            _pendingStartupRead = null;
            offset = _bufferedFrameBytes;
            _bufferedFrameBytes = 0;
        }

        while (offset < _frameBytes && !cancellationToken.IsCancellationRequested)
        {
            int read;
            if (pendingRead != null)
            {
                try
                {
                    read = await pendingRead.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    lock (_lock)
                    {
                        if (_isOpen && !pendingRead.IsCompleted) _pendingStartupRead = pendingRead;
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    AppLog.Warn("FfmpegStreamDecoder", $"Pending stream read failed for '{_currentUrl}'.", ex);
                    read = 0;
                }
                pendingRead = null;
            }
            else
            {
                read = await stream.ReadAsync(_frameScratch.AsMemory(offset, _frameBytes - offset), cancellationToken).ConfigureAwait(false);
            }

            if (read <= 0)
            {
                bool shouldRetryVideoOnly = false;
                bool exitedNonZero = false;
                string? stderrMsg = null;
                var proc = _process;
                if (_frameNumber == 0 && proc != null)
                {
                    try { if (proc.WaitForExit(300)) proc.WaitForExit(); } catch { }
                    lock (_stderrLog)
                    {
                        stderrMsg = _stderrLog.ToString().Trim();
                        if (_attemptedAudioMapping && !string.IsNullOrEmpty(_currentUrl))
                        {
                            shouldRetryVideoOnly = stderrMsg.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                    exitedNonZero = proc.HasExited && proc.ExitCode != 0;
                }

                if (shouldRetryVideoOnly && !cancellationToken.IsCancellationRequested)
                {
                    string retryUrl = _currentUrl!;
                    Close();
                    await LaunchFfmpegProcessAsync(retryUrl, includeAudio: false, cancellationToken).ConfigureAwait(false);
                    return await ReadNextFrameAsync(cancellationToken).ConfigureAwait(false);
                }

                _isEndOfStream = true;
                if (_frameNumber == 0 && exitedNonZero && !cancellationToken.IsCancellationRequested)
                {
                    throw new MediaDecodeException($"Stream failed for '{_currentUrl}': {stderrMsg}", _currentUrl ?? string.Empty);
                }
                return null;
            }
            offset += read;
        }

        if (cancellationToken.IsCancellationRequested) return null;

        var interval = TimeSpan.FromSeconds(1.0 / _frameRate);
        var frame = VideoFrame.AllocateBgra32(_width, _height, _position, interval, _frameNumber++, clearBuffer: false);
        unsafe
        {
            fixed (byte* pSrc = _frameScratch)
            {
                MediaFoundationVideoDecoder.CopyRgb32AsOpaqueBgra32((IntPtr)pSrc, _frameBytes, _width, _height, _width * 4, frame.Data, frame.Stride);
            }
        }
        _position += interval;
        return frame;
    }

    public Task<IAudioFrame?> ReadNextAudioFrameAsync(CancellationToken cancellationToken = default)
    {
        if (_audioQueue.TryDequeue(out var af))
        {
            return Task.FromResult<IAudioFrame?>(af);
        }
        return Task.FromResult<IAudioFrame?>(null);
    }

    public Task<bool> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
        => Task.FromResult(_isOpen);

    private static string BuildFfmpegArguments(string url, int audioPort, int w, int h, double fps)
    {
        string safeUrl = url.Replace("\"", "\\\"");
        string vf = $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1";
        string netOpts = url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase) ? "-rtsp_transport tcp " : string.Empty;
        string videoOut = $"-map 0:v:0 -an -vf \"{vf}\" -r {fps.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} -f rawvideo -pix_fmt bgra pipe:1";
        string audioOut = audioPort > 0 ? $" -map 0:a:0? -vn -f f32le -ac 2 -ar 48000 tcp://127.0.0.1:{audioPort}" : string.Empty;
        return $"-hide_banner -loglevel warning {netOpts}-i \"{safeUrl}\" {videoOut}{audioOut}";
    }

    public void Close()
    {
        CancellationTokenSource? cts;
        TcpListener? listener;
        Process? proc;
        Task? audioTask;
        lock (_lock)
        {
            _isOpen = false;
            _videoStream = null;
            _bufferedFrameBytes = 0;
            _pendingStartupRead = null;
            cts = _streamCts;
            _streamCts = null;
            listener = _audioListener;
            _audioListener = null;
            proc = _process;
            _process = null;
            audioTask = _audioReaderTask;
            _audioReaderTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
        }
        if (listener != null)
        {
            try { listener.Stop(); } catch { }
        }
        if (proc != null)
        {
            try
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree: true);
            }
            catch { }
            proc.Dispose();
        }
        if (audioTask != null)
        {
            try { audioTask.Wait(500); } catch { }
        }
        if (cts != null)
        {
            cts.Dispose();
        }
        while (_audioQueue.TryDequeue(out var af))
        {
            af.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close();
    }
}
