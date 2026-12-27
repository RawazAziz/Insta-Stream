using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using InstaStream.Core.Interfaces;

namespace InstaStream.Engine.Playback;

/// <summary>
/// Represents a raw unmanaged PCM audio frame with explicit lifetime and ownership semantics.
/// Default internal format for broadcast mixing, local playback, VU metering, and NDI is 32-bit IEEE float.
/// </summary>
public sealed class AudioFrame : IAudioFrame
{
    private const int MaxPooledBuffersPerBucket = 16;
    private const int MaxBuckets = 8;
    private const int MaxPoolableBufferBytes = 1024 * 1024;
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

    public int Channels { get; }
    public int SampleRate { get; }
    public int Samples { get; }
    public AudioSampleFormat Format { get; }
    public TimeSpan Timestamp { get; }
    public TimeSpan Duration { get; }
    public long FrameNumber { get; }
    public int ByteSize { get; }

    public AudioFrame(
        IntPtr data,
        int sampleRate,
        int channels,
        int samples,
        AudioSampleFormat format,
        TimeSpan timestamp,
        TimeSpan duration,
        long frameNumber = 0,
        bool ownsData = true)
        : this(data, sampleRate, channels, samples, format, timestamp, duration, frameNumber, ownsData, returnToPool: false)
    {
    }

    private AudioFrame(
        IntPtr data,
        int sampleRate,
        int channels,
        int samples,
        AudioSampleFormat format,
        TimeSpan timestamp,
        TimeSpan duration,
        long frameNumber,
        bool ownsData,
        bool returnToPool)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (samples < 0) throw new ArgumentOutOfRangeException(nameof(samples));

        _data = data;
        SampleRate = sampleRate;
        Channels = channels;
        Samples = samples;
        Format = format;
        Timestamp = timestamp;
        Duration = duration;
        FrameNumber = frameNumber;
        _ownsData = ownsData;
        _returnToPool = returnToPool;
        ByteSize = samples * channels * GetBytesPerSample(format);
    }

    private static int GetBytesPerSample(AudioSampleFormat format) => format switch
    {
        AudioSampleFormat.U8 or AudioSampleFormat.U8P => 1,
        AudioSampleFormat.S16 or AudioSampleFormat.S16P => 2,
        AudioSampleFormat.S32 or AudioSampleFormat.S32P or AudioSampleFormat.FLT or AudioSampleFormat.FLTP => 4,
        AudioSampleFormat.DBL or AudioSampleFormat.DBLP => 8,
        _ => 4
    };

    public static AudioFrame AllocateFloat32(
        int sampleRate,
        int channels,
        int samples,
        TimeSpan timestamp,
        TimeSpan duration,
        long frameNumber = 0,
        bool clearBuffer = true)
    {
        if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels <= 0) throw new ArgumentOutOfRangeException(nameof(channels));
        if (samples < 0) throw new ArgumentOutOfRangeException(nameof(samples));

        int byteSize = checked(Math.Max(4, samples * channels * 4));
        bool usePool = byteSize <= MaxPoolableBufferBytes;
        IntPtr ptr = IntPtr.Zero;
        if (usePool && BufferPool.TryGetValue(byteSize, out var bucket) && bucket.Items.TryTake(out ptr))
        {
            Interlocked.Decrement(ref bucket.Count);
        }
        if (ptr == IntPtr.Zero)
        {
            ptr = Marshal.AllocHGlobal(byteSize);
        }
        try
        {
            if (clearBuffer)
            {
                unsafe
                {
                    new Span<byte>((void*)ptr, byteSize).Clear();
                }
            }
            return new AudioFrame(ptr, sampleRate, channels, samples, AudioSampleFormat.FLT, timestamp, duration, frameNumber, true, returnToPool: usePool);
        }
        catch
        {
            Marshal.FreeHGlobal(ptr);
            throw;
        }
    }

    /// <summary>
    /// Releases pooled unmanaged audio buffers back to the OS.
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

    public unsafe void CopyFromFloat(IntPtr srcPtr, int byteCount)
    {
        ThrowIfDisposed();
        if (srcPtr == IntPtr.Zero || byteCount <= 0) return;
        var count = Math.Min(byteCount, ByteSize);
        Buffer.MemoryCopy((void*)srcPtr, (void*)_data, ByteSize, count);
    }

    public unsafe void CopyFromPcm16ToFloat(IntPtr srcPtr, int srcByteCount)
    {
        ThrowIfDisposed();
        if (srcPtr == IntPtr.Zero || srcByteCount <= 0) return;
        int srcSamples = srcByteCount / 2;
        int dstSamples = ByteSize / 4;
        int count = Math.Min(srcSamples, dstSamples);
        short* pSrc = (short*)srcPtr;
        float* pDst = (float*)_data;
        const float scale = 1.0f / 32768.0f;
        for (int i = 0; i < count; i++)
        {
            pDst[i] = pSrc[i] * scale;
        }
    }

    public unsafe void CopyFromPcm24ToFloat(IntPtr srcPtr, int srcByteCount)
    {
        ThrowIfDisposed();
        if (srcPtr == IntPtr.Zero || srcByteCount <= 0) return;
        int srcSamples = srcByteCount / 3;
        int dstSamples = ByteSize / 4;
        int count = Math.Min(srcSamples, dstSamples);
        byte* pSrc = (byte*)srcPtr;
        float* pDst = (float*)_data;
        const float scale = 1.0f / 8388608.0f;
        for (int i = 0; i < count; i++)
        {
            int idx = i * 3;
            int val = (pSrc[idx] | (pSrc[idx + 1] << 8) | (pSrc[idx + 2] << 16));
            if ((val & 0x00800000) != 0) val |= unchecked((int)0xFF000000);
            pDst[i] = val * scale;
        }
    }

    public unsafe void CopyFromPcm32IntToFloat(IntPtr srcPtr, int srcByteCount)
    {
        ThrowIfDisposed();
        if (srcPtr == IntPtr.Zero || srcByteCount <= 0) return;
        int srcSamples = srcByteCount / 4;
        int dstSamples = ByteSize / 4;
        int count = Math.Min(srcSamples, dstSamples);
        int* pSrc = (int*)srcPtr;
        float* pDst = (float*)_data;
        const float scale = 1.0f / 2147483648.0f;
        for (int i = 0; i < count; i++)
        {
            pDst[i] = pSrc[i] * scale;
        }
    }

    /// <summary>
    /// Broadcast soft-knee peak limiter preventing digital clipping (> -1.0 dBFS / ~0.891) when normalizing gain upward.
    /// Passes normal signal cleanly below knee and smoothly compresses peaks asymptoting toward 0.985.
    /// </summary>
    public static float SoftLimitSample(float sample, bool enableLimiter = true)
    {
        if (!enableLimiter)
        {
            return Math.Clamp(sample, -1.0f, 1.0f);
        }

        const float threshold = 0.89125f; // -1.0 dBFS
        const float headroom = 0.09375f;  // max ceiling ~0.985
        float abs = MathF.Abs(sample);
        if (abs <= threshold) return sample;

        float over = (abs - threshold) / headroom;
        float limited = threshold + headroom * MathF.Tanh(over);
        return sample >= 0f ? limited : -limited;
    }

    /// <summary>
    /// Computes normalized linear peak amplitude [0..1+] per stereo channel without allocations.
    /// </summary>
    public unsafe (float LeftPeak, float RightPeak) MeasureStereoPeak(float gain = 1.0f, bool enableSoftLimiter = true)
    {
        ThrowIfDisposed();
        if (Samples <= 0 || Format != AudioSampleFormat.FLT) return (0f, 0f);

        float* pSamples = (float*)_data;
        float maxL = 0f;
        float maxR = 0f;
        float absGain = MathF.Abs(gain);

        if (Channels >= 2)
        {
            int stride = Channels;
            for (int i = 0; i < Samples; i++)
            {
                float l = MathF.Abs(SoftLimitSample(pSamples[i * stride] * absGain, enableSoftLimiter));
                float r = MathF.Abs(SoftLimitSample(pSamples[i * stride + 1] * absGain, enableSoftLimiter));
                if (l > maxL) maxL = l;
                if (r > maxR) maxR = r;
            }
        }
        else
        {
            for (int i = 0; i < Samples; i++)
            {
                float v = MathF.Abs(SoftLimitSample(pSamples[i] * absGain, enableSoftLimiter));
                if (v > maxL) maxL = v;
            }
            maxR = maxL;
        }

        return (maxL, maxR);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(AudioFrame), "Attempted to access disposed audio frame.");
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
                if (!BufferPool.TryGetValue(ByteSize, out var bucket))
                {
                    if (Interlocked.Increment(ref _bucketCount) <= MaxBuckets)
                    {
                        var created = new PoolBucket();
                        bucket = BufferPool.GetOrAdd(ByteSize, created);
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
