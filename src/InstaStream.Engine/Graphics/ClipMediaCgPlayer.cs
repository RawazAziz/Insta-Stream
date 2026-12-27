using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Playback;

namespace InstaStream.Engine.Graphics;

/// <summary>
/// Real-time lock-free triple-buffered background decoder for motion/video/animated Character Generator (CG) overlays
/// (.mov with ProRes/Animation alpha, .mp4, .webm, .mkv, .avi, .gif, .apng, .wmv, .mxf, .flv, .tga, etc.).
/// Outputs pre-scaled BGRA32 frames preserving original alpha transparency plus tight active-row bounds.
/// </summary>
public sealed class ClipMediaCgPlayer : IDisposable
{
    private readonly object _swapLock = new();
    private readonly string _filePath;
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly double _frameRate;
    private readonly bool _loop;
    private readonly int _frameBytes;

    private readonly byte[][] _buffers = new byte[3][];
    private readonly int[][] _rowMinX = new int[3][];
    private readonly int[][] _rowMaxX = new int[3][];
    private readonly int[] _minRows = new int[3];
    private readonly int[] _maxRows = new int[3];
    private int _frontIdx = 0;
    private int _writeIdx = 1;
    private int _consumerIdx = -1;
    private bool _hasFrame;

    private readonly ManualResetEventSlim _firstFrameEvent = new(false);
    private CancellationTokenSource? _cts;
    private Process? _ffmpegProcess;
    private Task? _workerTask;
    private int _disposed;

    public string FilePath => _filePath;
    public int Width => _width;
    public int Height => _height;
    public bool Loop => _loop;

    public ClipMediaCgPlayer(string filePath, int width, int height, double frameRate = 25.0, bool loop = true)
    {
        _filePath = filePath;
        _width = width > 0 ? width : 1920;
        _height = height > 0 ? height : 1080;
        _stride = _width * 4;
        _frameRate = frameRate > 0 ? frameRate : 25.0;
        _loop = loop;
        _frameBytes = _stride * _height;

        for (int i = 0; i < 3; i++)
        {
            _buffers[i] = new byte[_frameBytes];
            _rowMinX[i] = new int[_height];
            _rowMaxX[i] = new int[_height];
            _maxRows[i] = _height - 1;
        }

        Start();
    }

    private void Start()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _workerTask = Task.Run(() => DecodeLoopAsync(ct), ct);
    }

    private async Task DecodeLoopAsync(CancellationToken ct)
    {
        string? ffmpegExe = FfmpegStreamDecoder.ResolveFfmpegPath();
        if (ffmpegExe != null)
        {
            await DecodeWithFfmpegAsync(ffmpegExe, ct).ConfigureAwait(false);
            return;
        }

        await DecodeWithMediaFoundationFallbackAsync(ct).ConfigureAwait(false);
    }

    private async Task DecodeWithFfmpegAsync(string ffmpegExe, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            string safeInput = _filePath.Replace("\"", "\\\"");
            string loopArg = _loop ? "-stream_loop -1 " : string.Empty;
            string vf = $"scale={_width}:{_height}:force_original_aspect_ratio=decrease:flags=fast_bilinear,format=bgra,pad={_width}:{_height}:(ow-iw)/2:(oh-ih)/2:color=0x00000000,setsar=1";
            string fpsStr = _frameRate.ToString("0.##", CultureInfo.InvariantCulture);

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegExe,
                // Cap FFmpeg threads so animated CG overlays cannot starve the main playout decoder/audio
                Arguments = $"-hide_banner -loglevel error -threads 2 {loopArg}-i \"{safeInput}\" -an -vf \"{vf}\" -r {fpsStr} -f rawvideo -pix_fmt bgra pipe:1",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            Process? proc = null;
            long framesDecodedInPass = 0;
            long pacingFrames = 0;

            try
            {
                proc = new Process { StartInfo = psi };
                proc.ErrorDataReceived += (_, _) => { };
                if (!proc.Start())
                {
                    return;
                }
                proc.BeginErrorReadLine();

                bool abortedBeforeRegister = false;
                lock (_swapLock)
                {
                    if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                    {
                        abortedBeforeRegister = true;
                    }
                    else
                    {
                        _ffmpegProcess = proc;
                    }
                }
                if (abortedBeforeRegister)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    try { proc.Dispose(); } catch { }
                    proc = null;
                    break;
                }

                var stdout = proc.StandardOutput.BaseStream;
                var clock = Stopwatch.StartNew();
                double frameMs = 1000.0 / _frameRate;

                while (!ct.IsCancellationRequested)
                {
                    int wIdx;
                    lock (_swapLock)
                    {
                        wIdx = _writeIdx;
                    }
                    var writeBuf = _buffers[wIdx];

                    int offset = 0;
                    while (offset < _frameBytes && !ct.IsCancellationRequested)
                    {
                        int read = await stdout.ReadAsync(writeBuf.AsMemory(offset, _frameBytes - offset), ct).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            goto PassEnded;
                        }
                        offset += read;
                    }

                    if (ct.IsCancellationRequested) break;

                    ComputeActiveRowBounds(writeBuf, _width, _height, _rowMinX[wIdx], _rowMaxX[wIdx], out int minY, out int maxY);
                    PublishWriteBuffer(wIdx, minY, maxY);

                    framesDecodedInPass++;
                    pacingFrames++;
                    double targetMs = pacingFrames * frameMs;
                    double sleepMs = targetMs - clock.Elapsed.TotalMilliseconds;
                    if (sleepMs > 2.0)
                    {
                        await Task.Delay((int)Math.Min(sleepMs, 100.0), ct).ConfigureAwait(false);
                    }
                    else if (sleepMs < -250.0)
                    {
                        // Re-anchor only the sleep timer so a brief stall never bursts CPU to catch up.
                        clock.Restart();
                        pacingFrames = 0;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }
            finally
            {
                bool shouldDispose = false;
                lock (_swapLock)
                {
                    if (ReferenceEquals(_ffmpegProcess, proc))
                    {
                        _ffmpegProcess = null;
                        shouldDispose = true;
                    }
                }
                // Only the thread that clears _ffmpegProcess kills/disposes it, preventing Process.Close() NullReferenceException races
                if (shouldDispose && proc != null)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    try { proc.Dispose(); } catch { }
                }
            }

        PassEnded:
            if (!_loop || framesDecodedInPass == 0)
            {
                if (!_loop)
                {
                    lock (_swapLock) _hasFrame = false;
                }
                break;
            }

            try { await Task.Delay(20, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task DecodeWithMediaFoundationFallbackAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath)) return;

        while (!ct.IsCancellationRequested)
        {
            using var decoder = new MediaFoundationVideoDecoder();
            try
            {
                if (!decoder.CanHandle(_filePath) || !await decoder.OpenAsync(_filePath, ct).ConfigureAwait(false) || !decoder.HasVideo)
                {
                    return;
                }

                var frameIntervalMs = 1000.0 / _frameRate;
                var clock = Stopwatch.StartNew();
                long framesInPass = 0;
                long pacingFrames = 0;

                while (!ct.IsCancellationRequested)
                {
                    using var frame = await decoder.ReadNextFrameAsync(ct).ConfigureAwait(false);
                    if (frame == null) break;

                    int wIdx;
                    lock (_swapLock) wIdx = _writeIdx;

                    var dst = _buffers[wIdx];
                    CopyScaledBgraFrame(frame, dst);
                    ComputeActiveRowBounds(dst, _width, _height, _rowMinX[wIdx], _rowMaxX[wIdx], out int minY, out int maxY);
                    PublishWriteBuffer(wIdx, minY, maxY);
                    framesInPass++;
                    pacingFrames++;

                    double targetMs = pacingFrames * frameIntervalMs;
                    double sleepMs = targetMs - clock.Elapsed.TotalMilliseconds;
                    if (sleepMs > 2.0)
                    {
                        await Task.Delay((int)Math.Min(sleepMs, 100.0), ct).ConfigureAwait(false);
                    }
                    else if (sleepMs < -250.0)
                    {
                        clock.Restart();
                        pacingFrames = 0;
                    }
                }

                if (!_loop || framesInPass == 0)
                {
                    if (!_loop)
                    {
                        lock (_swapLock) _hasFrame = false;
                    }
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                break;
            }
        }
    }

    private void PublishWriteBuffer(int writtenIdx, int minY, int maxY)
    {
        lock (_swapLock)
        {
            _minRows[writtenIdx] = minY;
            _maxRows[writtenIdx] = maxY;
            _frontIdx = writtenIdx;
            _hasFrame = true;
            _firstFrameEvent.Set();

            for (int i = 0; i < 3; i++)
            {
                if (i != _frontIdx && i != _consumerIdx)
                {
                    _writeIdx = i;
                    break;
                }
            }
        }
    }

    private unsafe void CopyScaledBgraFrame(IFrame src, byte[] dst)
    {
        if (src.Data == IntPtr.Zero || src.Width <= 0 || src.Height <= 0) return;

        if (src.Width == _width && src.Height == _height && src.Stride == _stride)
        {
            Marshal.Copy(src.Data, dst, 0, _frameBytes);
            return;
        }

        double scale = Math.Min((double)_width / src.Width, (double)_height / src.Height);
        int dstW = Math.Max(1, (int)(src.Width * scale));
        int dstH = Math.Max(1, (int)(src.Height * scale));
        int offX = (_width - dstW) / 2;
        int offY = (_height - dstH) / 2;

        Array.Clear(dst, 0, _frameBytes);
        byte* sBase = (byte*)src.Data;
        for (int y = 0; y < dstH; y++)
        {
            int sy = Math.Min(src.Height - 1, (int)(y / scale));
            byte* sRow = sBase + sy * src.Stride;
            int dRowOffset = ((offY + y) * _width + offX) * 4;
            for (int x = 0; x < dstW; x++)
            {
                int sx = Math.Min(src.Width - 1, (int)(x / scale)) * 4;
                int d = dRowOffset + x * 4;
                dst[d] = sRow[sx];
                dst[d + 1] = sRow[sx + 1];
                dst[d + 2] = sRow[sx + 2];
                dst[d + 3] = sRow[sx + 3];
            }
        }
    }

    internal static unsafe void ComputeActiveRowBounds(
        byte[] bgra,
        int width,
        int height,
        int[] rowMinX,
        int[] rowMaxX,
        out int minY,
        out int maxY)
    {
        minY = height;
        maxY = -1;

        fixed (byte* pBase = bgra)
        {
            uint* pPixels = (uint*)pBase;
            for (int y = 0; y < height; y++)
            {
                uint* pRow = pPixels + y * width;
                ulong* pRow64 = (ulong*)pRow;
                int pairs = width >> 1;

                int firstPair = -1;
                for (int i = 0; i < pairs; i++)
                {
                    if ((pRow64[i] & 0xFF000000FF000000UL) != 0)
                    {
                        firstPair = i;
                        break;
                    }
                }

                int rowLeft = -1;
                int rowRight = -1;
                if (firstPair >= 0)
                {
                    int leftPx = firstPair << 1;
                    rowLeft = (pRow[leftPx] & 0xFF000000u) != 0 ? leftPx : leftPx + 1;

                    int lastPair = firstPair;
                    for (int i = pairs - 1; i >= firstPair; i--)
                    {
                        if ((pRow64[i] & 0xFF000000FF000000UL) != 0)
                        {
                            lastPair = i;
                            break;
                        }
                    }

                    int rightStart = (lastPair << 1) + 1;
                    if ((width & 1) != 0 && (pRow[width - 1] & 0xFF000000u) != 0)
                    {
                        rowRight = width - 1;
                    }
                    else
                    {
                        rowRight = (pRow[rightStart] & 0xFF000000u) != 0 ? rightStart : rightStart - 1;
                    }
                }
                else if ((width & 1) != 0 && (pRow[width - 1] & 0xFF000000u) != 0)
                {
                    rowLeft = width - 1;
                    rowRight = width - 1;
                }

                rowMinX[y] = rowLeft;
                rowMaxX[y] = rowRight;

                if (rowLeft >= 0)
                {
                    if (y < minY) minY = y;
                    maxY = y;
                }
            }
        }
    }

    internal bool TryAcquireLatestFrame(
        out byte[]? buffer,
        out int[]? rowMinX,
        out int[]? rowMaxX,
        out int minY,
        out int maxY)
    {
        lock (_swapLock)
        {
            if (!_hasFrame)
            {
                buffer = null;
                rowMinX = null;
                rowMaxX = null;
                minY = 0;
                maxY = -1;
                return false;
            }
            _consumerIdx = _frontIdx;
            buffer = _buffers[_consumerIdx];
            rowMinX = _rowMinX[_consumerIdx];
            rowMaxX = _rowMaxX[_consumerIdx];
            minY = _minRows[_consumerIdx];
            maxY = _maxRows[_consumerIdx];
            return true;
        }
    }

    internal void ReleaseLatestFrame()
    {
        lock (_swapLock)
        {
            _consumerIdx = -1;
        }
    }

    public bool TryCopyLatestFrame(byte[] destinationBuffer)
    {
        if (destinationBuffer == null || destinationBuffer.Length < _frameBytes)
            return false;

        if (!TryAcquireLatestFrame(out var src, out _, out _, out _, out _) || src == null)
            return false;

        try
        {
            Buffer.BlockCopy(src, 0, destinationBuffer, 0, _frameBytes);
            return true;
        }
        finally
        {
            ReleaseLatestFrame();
        }
    }

    public bool WaitForFirstFrame(int timeoutMs = 250)
    {
        if (_hasFrame) return true;
        try { return _firstFrameEvent.Wait(timeoutMs); }
        catch { return false; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var cts = _cts;
        try { cts?.Cancel(); } catch { }

        Process? proc;
        lock (_swapLock)
        {
            proc = _ffmpegProcess;
            _ffmpegProcess = null;
        }
        if (proc != null)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            try { proc.Dispose(); } catch { }
        }

        if (_workerTask != null)
        {
            try { _workerTask.Wait(1000); } catch { }
        }
        _cts = null;
        try { cts?.Dispose(); } catch { }
        try { _firstFrameEvent.Dispose(); } catch { }
    }
}
