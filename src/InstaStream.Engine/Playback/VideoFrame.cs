using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Represents a raw unmanaged video frame with explicit lifetime and ownership semantics.
/// Includes a lock-free pooled allocator for large frame buffers to eliminate kernel VirtualAlloc/VirtualFree stalls.
/// </summary>
public sealed class VideoFrame : IFrame
{
    private const int MaxPooledBuffersPerBucket = 8;
    private const int MaxBuckets = 4;
    private const int MaxPoolableBufferBytes = 32 * 1024 * 1024;
    private sealed class PoolBucket
    {
        public readonly ConcurrentBag<IntPtr> Items = new();
        public int Count;
    }
    private static readonly ConcurrentDictionary<int, PoolBucket> BufferPool = new();
    private static int _bucketCount;

    private IntPtr _data;
    private int _disposed;
    private readonly bool _ownsData;
    private readonly bool _returnToPool;

    public IntPtr Data
    {
        get
        {
            ThrowIfDisposed();
            return _data;
        }
    }

    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public PixelFormat Format { get; }
    public TimeSpan Timestamp { get; }
    public TimeSpan Duration { get; }
    public bool IsKeyFrame { get; }
    public long FrameNumber { get; }
    public int BufferSize => Stride * Height;

    public VideoFrame(
        IntPtr data,
        int width,
        int height,
        int stride,
        PixelFormat format,
        TimeSpan timestamp,
        TimeSpan duration,
        bool isKeyFrame = true,
        long frameNumber = 0,
        bool ownsData = true)
        : this(data, width, height, stride, format, timestamp, duration, isKeyFrame, frameNumber, ownsData, returnToPool: false)
    {
    }

    private VideoFrame(
        IntPtr data,
        int width,
        int height,
        int stride,
        PixelFormat format,
        TimeSpan timestamp,
        TimeSpan duration,
        bool isKeyFrame,
        long frameNumber,
        bool ownsData,
        bool returnToPool)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");
        if (stride <= 0) throw new ArgumentOutOfRangeException(nameof(stride), "Stride must be positive.");

        _data = data;
        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
        Timestamp = timestamp;
        Duration = duration;
        IsKeyFrame = isKeyFrame;
        FrameNumber = frameNumber;
        _ownsData = ownsData;
        _returnToPool = returnToPool;
    }

    /// <summary>
    /// Allocates an unmanaged BGRA32 frame buffer with 4 bytes per pixel, reusing pooled memory when available.
    /// </summary>
    public static VideoFrame AllocateBgra32(
        int width,
        int height,
        TimeSpan timestamp,
        TimeSpan duration,
        long frameNumber = 0,
        bool clearBuffer = true)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Width must be positive.");
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height), "Height must be positive.");

        var stride = checked(width * 4);
        var size = checked(stride * height);
        bool usePool = size > 0 && size <= MaxPoolableBufferBytes;

        IntPtr ptr = IntPtr.Zero;
        if (usePool && BufferPool.TryGetValue(size, out var bucket) && bucket.Items.TryTake(out ptr))
        {
            Interlocked.Decrement(ref bucket.Count);
        }

        if (ptr == IntPtr.Zero)
        {
            ptr = Marshal.AllocHGlobal(size);
        }

        try
        {
            if (clearBuffer)
            {
                unsafe
                {
                    var pBytes = (byte*)ptr;
                    new Span<byte>(pBytes, size).Clear();
                }
            }

            return new VideoFrame(ptr, width, height, stride, PixelFormat.BGRA32, timestamp, duration, true, frameNumber, ownsData: true, returnToPool: usePool);
        }
        catch
        {
            Marshal.FreeHGlobal(ptr);
            throw;
        }
    }

    /// <summary>
    /// Releases pooled unmanaged buffers back to the OS.
    /// </summary>
    public static void TrimPool()
    {
        foreach (var kvp in BufferPool)
        {
            while (kvp.Value.Items.TryTake(out var ptr))
            {
                Interlocked.Decrement(ref kvp.Value.Count);
                if (ptr != IntPtr.Zero) Marshal.FreeHGlobal(ptr);
            }
        }
    }

    /// <summary>
    /// Copies byte buffer into this frame's unmanaged memory.
    /// </summary>
    public void CopyFrom(byte[] sourceBytes, int offset = 0)
    {
        ThrowIfDisposed();
        if (sourceBytes == null) throw new ArgumentNullException(nameof(sourceBytes));
        var count = Math.Min(sourceBytes.Length - offset, BufferSize);
        if (count > 0)
        {
            Marshal.Copy(sourceBytes, offset, _data, count);
        }
    }

    /// <summary>
    /// Copies from a source unmanaged pointer.
    /// </summary>
    public void CopyFrom(IntPtr sourcePtr, int byteCount)
    {
        ThrowIfDisposed();
        if (sourcePtr == IntPtr.Zero) throw new ArgumentNullException(nameof(sourcePtr));
        var count = Math.Min(byteCount, BufferSize);
        unsafe
        {
            Buffer.MemoryCopy((void*)sourcePtr, (void*)_data, BufferSize, count);
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(VideoFrame), "Attempted to access disposed frame data.");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        var ptr = Interlocked.Exchange(ref _data, IntPtr.Zero);
        if (_ownsData && ptr != IntPtr.Zero)
        {
            if (_returnToPool)
            {
                if (!BufferPool.TryGetValue(BufferSize, out var bucket))
                {
                    if (Interlocked.Increment(ref _bucketCount) <= MaxBuckets)
                    {
                        var created = new PoolBucket();
                        bucket = BufferPool.GetOrAdd(BufferSize, created);
                        if (!ReferenceEquals(bucket, created))
                        {
                            Interlocked.Decrement(ref _bucketCount);
                        }
                    }
                    else
                    {
                        Interlocked.Decrement(ref _bucketCount);
                    }
                }

                if (bucket != null && Interlocked.Increment(ref bucket.Count) <= MaxPooledBuffersPerBucket)
                {
                    bucket.Items.Add(ptr);
                    return;
                }
                if (bucket != null)
                {
                    Interlocked.Decrement(ref bucket.Count);
                }
            }
            Marshal.FreeHGlobal(ptr);
        }
    }
}
