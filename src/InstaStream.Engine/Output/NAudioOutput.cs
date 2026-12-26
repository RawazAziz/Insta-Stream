using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using InstaStream.Core.Interfaces;
using NAudio.Wave;

namespace InstaStream.Engine.Output;

/// <summary>
/// Real Windows audio output built on NAudio WaveOutEvent using 32-bit IEEE float PCM buffers.
/// Handles volume, mute, immediate buffer flushing on pause/stop/seek, and graceful headless degradation.
/// </summary>
public sealed class NAudioOutput : IAudioOutput
{
    private readonly object _lock = new();
    private WaveOutEvent? _waveOut;
    private BufferedWaveProvider? _buffer;
    private byte[]? _scaledBytes;
    private float[]? _sampleScratch;
    private int _sampleRate;
    private int _channels;
    private double _volume = 1.0;
    private bool _isMuted;
    private bool _isStarted;
    private DateTime _lastNoDeviceCheckUtc = DateTime.MinValue;
    private bool _disposed;

    public bool EnableSoftLimiter { get; set; } = true;
    public bool IsAvailable { get; private set; }
    public string StatusMessage { get; private set; } = "Audio Idle";
    public TimeSpan BufferedDuration
    {
        get
        {
            lock (_lock) return _buffer?.BufferedDuration ?? TimeSpan.Zero;
        }
    }

    public double Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0.0, 2.0);
    }

    public bool IsMuted
    {
        get => _isMuted;
        set => _isMuted = value;
    }

    public Task<bool> InitializeAsync(int sampleRate, int channels)
    {
        lock (_lock)
        {
            if (_disposed) return Task.FromResult(false);
            if (sampleRate <= 0) sampleRate = 48000;
            if (channels <= 0) channels = 2;

            if (_waveOut != null && _sampleRate == sampleRate && _channels == channels)
            {
                return Task.FromResult(IsAvailable);
            }

            ReleaseDeviceUnsafe();

            try
            {
                if (WaveOut.DeviceCount <= 0)
                {
                    _lastNoDeviceCheckUtc = DateTime.UtcNow;
                    IsAvailable = false;
                    StatusMessage = "Audio: No Windows playback device detected";
                    return Task.FromResult(false);
                }

                var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
                _buffer = new BufferedWaveProvider(format)
                {
                    BufferDuration = TimeSpan.FromMilliseconds(1200),
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };

                _waveOut = new WaveOutEvent
                {
                    DesiredLatency = 120,
                    NumberOfBuffers = 4
                };
                _waveOut.Init(_buffer);

                _sampleRate = sampleRate;
                _channels = channels;
                IsAvailable = true;
                StatusMessage = $"Audio: Windows WaveOut ({sampleRate} Hz, {channels}ch)";
                return Task.FromResult(true);
            }
            catch (Exception ex)
            {
                ReleaseDeviceUnsafe();
                IsAvailable = false;
                StatusMessage = $"Audio Unavailable: {ex.Message}";
                return Task.FromResult(false);
            }
        }
    }

    public Task StartAsync()
    {
        lock (_lock)
        {
            _isStarted = true;
            if (!_disposed && _waveOut != null && IsAvailable)
            {
                if (_waveOut.PlaybackState != PlaybackState.Playing)
                {
                    _waveOut.Play();
                }
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        lock (_lock)
        {
            _isStarted = false;
            _buffer?.ClearBuffer();
            if (_waveOut != null && _waveOut.PlaybackState != PlaybackState.Stopped)
            {
                try { _waveOut.Stop(); } catch { }
            }
        }
        return Task.CompletedTask;
    }

    public void ClearBuffer()
    {
        lock (_lock)
        {
            _buffer?.ClearBuffer();
        }
    }

    public async Task WriteAsync(IAudioFrame frame)
    {
        if (_disposed || !_isStarted || frame == null || frame.Data == IntPtr.Zero || frame.Samples <= 0)
            return;

        if (_waveOut == null || _sampleRate != frame.SampleRate || _channels != frame.Channels)
        {
            if (_waveOut == null && (DateTime.UtcNow - _lastNoDeviceCheckUtc) < TimeSpan.FromSeconds(5))
                return;

            await InitializeAsync(frame.SampleRate, frame.Channels).ConfigureAwait(false);
        }

        lock (_lock)
        {
            if (_disposed || !_isStarted || _buffer == null || _waveOut == null || !IsAvailable)
                return;

            if (_waveOut.PlaybackState != PlaybackState.Playing)
            {
                _waveOut.Play();
            }

            int totalFloats = frame.Samples * frame.Channels;
            int byteCount = totalFloats * sizeof(float);

            if (_sampleScratch == null || _sampleScratch.Length < totalFloats)
            {
                _sampleScratch = new float[totalFloats];
            }
            if (_scaledBytes == null || _scaledBytes.Length < byteCount)
            {
                _scaledBytes = new byte[byteCount];
            }

            Marshal.Copy(frame.Data, _sampleScratch, 0, totalFloats);

            float gain = _isMuted ? 0f : (float)_volume;
            if (Math.Abs(gain - 1.0f) > 0.0001f || EnableSoftLimiter)
            {
                for (int i = 0; i < totalFloats; i++)
                {
                    _sampleScratch[i] = InstaStream.Engine.Playback.AudioFrame.SoftLimitSample(_sampleScratch[i] * gain, EnableSoftLimiter);
                }
            }

            Buffer.BlockCopy(_sampleScratch, 0, _scaledBytes, 0, byteCount);
            _buffer.AddSamples(_scaledBytes, 0, byteCount);
        }
    }

    private void ReleaseDeviceUnsafe()
    {
        if (_waveOut != null)
        {
            try { _waveOut.Stop(); } catch { }
            try { _waveOut.Dispose(); } catch { }
            _waveOut = null;
        }
        _buffer = null;
        _sampleRate = 0;
        _channels = 0;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseDeviceUnsafe();
            _scaledBytes = null;
            _sampleScratch = null;
        }
    }
}
