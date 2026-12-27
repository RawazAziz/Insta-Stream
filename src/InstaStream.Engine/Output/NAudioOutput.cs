using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using InstaStream.Core.Domain;
using InstaStream.Core.Interfaces;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using PlaybackState = NAudio.Wave.PlaybackState;

namespace InstaStream.Engine.Output;

/// <summary>
/// Real Windows audio output preferring WaveOutEvent (resilient 4x40ms buffers, immune to WASAPI
/// event-sync driver quirks) with automatic fallback to WASAPI shared mode, built-in sample-rate/channel
/// conversion onto a persistent 48 kHz stereo stream (no device teardown on mixed playlists), and
/// automatic recovery when Windows switches or disconnects the playback device.
/// </summary>
public sealed class NAudioOutput : IAudioOutput
{
    private const int DefaultDeviceSampleRate = 48000;
    private const int DefaultDeviceChannels = 2;

    private readonly object _lock = new();
    private IWavePlayer? _player;
    private BufferedWaveProvider? _buffer;
    private byte[]? _scaledBytes;
    private float[]? _sampleScratch;
    private float[]? _outputScratch;
    private int _sampleRate;
    private int _channels;
    private double _volume = 1.0;
    private bool _isMuted;
    private bool _isStarted;
    private bool _pendingPlayStart;
    private bool _deviceNeedsReset;
    private DateTime _lastInitAttemptUtc = DateTime.MinValue;
    private bool _disposed;

    // Stateful linear resampler (used only when clip sample rate differs from device sample rate)
    private double _resampPos;
    private float _resampPrevL;
    private float _resampPrevR;
    private int _resampSrcRate;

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
            if (sampleRate <= 0) sampleRate = DefaultDeviceSampleRate;
            if (channels <= 0) channels = DefaultDeviceChannels;

            if (_player != null && !_deviceNeedsReset)
            {
                return Task.FromResult(IsAvailable);
            }

            // Always keep a single persistent stereo stream (48 kHz default) so mixed-rate clips never recreate the device.
            return Task.FromResult(InitializeDeviceLocked(sampleRate, Math.Min(channels, 2)));
        }
    }

    private bool InitializeDeviceLocked(int deviceSampleRate, int deviceChannels)
    {
        _lastInitAttemptUtc = DateTime.UtcNow;
        ReleaseDeviceUnsafe();
        ResetResamplerLocked();

        try
        {
            var format = WaveFormat.CreateIeeeFloatWaveFormat(deviceSampleRate, deviceChannels);
            var buffer = new BufferedWaveProvider(format)
            {
                BufferDuration = TimeSpan.FromMilliseconds(1200),
                DiscardOnBufferOverflow = true,
                ReadFully = true
            };

            // Prefer WaveOutEvent: resilient event-callback buffers across Realtek, HDMI, USB, Bluetooth, and DeckLink WDM drivers.
            if (WaveOut.DeviceCount > 0)
            {
                WaveOutEvent? waveOut = null;
                try
                {
                    waveOut = new WaveOutEvent
                    {
                        DesiredLatency = 160,
                        NumberOfBuffers = 4
                    };
                    waveOut.PlaybackStopped += OnPlayerPlaybackStopped;
                    waveOut.Init(buffer);

                    _player = waveOut;
                    waveOut = null;
                    _buffer = buffer;
                    _sampleRate = deviceSampleRate;
                    _channels = deviceChannels;
                    _deviceNeedsReset = false;
                    IsAvailable = true;
                    StatusMessage = $"Audio: Windows WaveOut ({deviceSampleRate} Hz, {deviceChannels}ch)";
                    AppLog.Info("NAudioOutput", StatusMessage);
                    return true;
                }
                catch (Exception ex)
                {
                    AppLog.Warn("NAudioOutput", $"WaveOutEvent init failed, trying WASAPI fallback: {ex.Message}");
                    if (waveOut != null)
                    {
                        waveOut.PlaybackStopped -= OnPlayerPlaybackStopped;
                        try { waveOut.Dispose(); } catch { }
                    }
                }
            }

            // Fallback: WASAPI shared mode (150 ms buffer, polling avoids event-sync driver glitches).
            WasapiOut? wasapi = null;
            try
            {
                wasapi = new WasapiOut(AudioClientShareMode.Shared, useEventSync: false, latency: 150);
                wasapi.PlaybackStopped += OnPlayerPlaybackStopped;
                wasapi.Init(buffer);

                _player = wasapi;
                wasapi = null;
                _buffer = buffer;
                _sampleRate = deviceSampleRate;
                _channels = deviceChannels;
                _deviceNeedsReset = false;
                IsAvailable = true;
                StatusMessage = $"Audio: WASAPI ({deviceSampleRate} Hz, {deviceChannels}ch)";
                AppLog.Info("NAudioOutput", StatusMessage);
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Warn("NAudioOutput", $"WASAPI init failed: {ex.Message}");
                if (wasapi != null)
                {
                    wasapi.PlaybackStopped -= OnPlayerPlaybackStopped;
                    try { wasapi.Dispose(); } catch { }
                }
            }

            IsAvailable = false;
            _deviceNeedsReset = false;
            StatusMessage = "Audio: No Windows playback device detected";
            return false;
        }
        catch (Exception ex)
        {
            ReleaseDeviceUnsafe();
            IsAvailable = false;
            _deviceNeedsReset = false;
            StatusMessage = $"Audio Unavailable: {ex.Message}";
            AppLog.Warn("NAudioOutput", StatusMessage, ex);
            return false;
        }
    }

    private void OnPlayerPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        lock (_lock)
        {
            if (_disposed || !ReferenceEquals(sender, _player)) return;
            if (e.Exception != null || _isStarted)
            {
                _deviceNeedsReset = true;
                _pendingPlayStart = true;
                AppLog.Warn("NAudioOutput", $"Audio playback stopped unexpectedly; scheduling recovery. Error={e.Exception?.Message ?? "none"}");
            }
        }
    }

    public Task StartAsync()
    {
        lock (_lock)
        {
            _isStarted = true;
            _pendingPlayStart = true;
            // Defer Play() until WriteAsync buffers >= 80ms so the device never starts by filling with silence.
            if (!_disposed && _player != null && IsAvailable && !_deviceNeedsReset &&
                _buffer != null && _buffer.BufferedDuration >= TimeSpan.FromMilliseconds(40))
            {
                TryStartPlayerLocked();
            }
        }
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        lock (_lock)
        {
            _isStarted = false;
            _pendingPlayStart = false;
            ResetResamplerLocked();
            _buffer?.ClearBuffer();
            if (_player != null && _player.PlaybackState != PlaybackState.Stopped)
            {
                try { _player.Stop(); } catch { }
            }
        }
        return Task.CompletedTask;
    }

    public void ClearBuffer()
    {
        lock (_lock)
        {
            ResetResamplerLocked();
            _buffer?.ClearBuffer();
            if (_isStarted && _player?.PlaybackState != PlaybackState.Playing)
            {
                _pendingPlayStart = true;
            }
        }
    }

    public Task WriteAsync(IAudioFrame frame)
    {
        if (frame == null || frame.Data == IntPtr.Zero || frame.Samples <= 0 || frame.Channels <= 0)
            return Task.CompletedTask;

        lock (_lock)
        {
            if (_disposed || !_isStarted) return Task.CompletedTask;

            if (_player == null || _deviceNeedsReset)
            {
                var cooldown = _deviceNeedsReset ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(5);
                if ((DateTime.UtcNow - _lastInitAttemptUtc) < cooldown)
                    return Task.CompletedTask;

                InitializeDeviceLocked(DefaultDeviceSampleRate, DefaultDeviceChannels);
            }

            if (_buffer == null || _player == null || !IsAvailable || _deviceNeedsReset)
                return Task.CompletedTask;

            try
            {
                int inSamples = frame.Samples;
                int inChannels = frame.Channels;
                int inRate = frame.SampleRate > 0 ? frame.SampleRate : _sampleRate;
                int totalInFloats = inSamples * inChannels;

                if (_sampleScratch == null || _sampleScratch.Length < totalInFloats)
                {
                    _sampleScratch = new float[totalInFloats];
                }
                Marshal.Copy(frame.Data, _sampleScratch, 0, totalInFloats);

                float gain = _isMuted ? 0f : (float)_volume;
                int outFrames;
                if (inRate == _sampleRate && inChannels == _channels)
                {
                    outFrames = inSamples;
                    if (Math.Abs(gain - 1.0f) > 0.0001f || EnableSoftLimiter)
                    {
                        for (int i = 0; i < totalInFloats; i++)
                        {
                            _sampleScratch[i] = InstaStream.Engine.Playback.AudioFrame.SoftLimitSample(_sampleScratch[i] * gain, EnableSoftLimiter);
                        }
                    }
                    CopyFloatsToBufferLocked(_sampleScratch, totalInFloats);
                }
                else
                {
                    outFrames = ResampleAndMixLocked(_sampleScratch, inSamples, inChannels, inRate, gain);
                    if (outFrames > 0)
                    {
                        CopyFloatsToBufferLocked(_outputScratch!, outFrames * _channels);
                    }
                }

                if (_player.PlaybackState != PlaybackState.Playing &&
                    (!_pendingPlayStart || _buffer.BufferedDuration >= TimeSpan.FromMilliseconds(80)))
                {
                    TryStartPlayerLocked();
                }
            }
            catch (Exception ex)
            {
                _deviceNeedsReset = true;
                _pendingPlayStart = true;
                AppLog.Warn("NAudioOutput", $"Audio write failed; scheduling device recovery: {ex.Message}");
            }
        }

        return Task.CompletedTask;
    }

    private void TryStartPlayerLocked()
    {
        if (_player == null || _deviceNeedsReset) return;
        try
        {
            if (_player.PlaybackState != PlaybackState.Playing)
            {
                _player.Play();
            }
            _pendingPlayStart = false;
        }
        catch (Exception ex)
        {
            _deviceNeedsReset = true;
            _pendingPlayStart = true;
            AppLog.Warn("NAudioOutput", $"Audio start failed; scheduling device recovery: {ex.Message}");
        }
    }

    private void CopyFloatsToBufferLocked(float[] samples, int floatCount)
    {
        int byteCount = floatCount * sizeof(float);
        if (_scaledBytes == null || _scaledBytes.Length < byteCount)
        {
            _scaledBytes = new byte[byteCount];
        }
        Buffer.BlockCopy(samples, 0, _scaledBytes, 0, byteCount);
        _buffer!.AddSamples(_scaledBytes, 0, byteCount);
    }

    private int ResampleAndMixLocked(float[] input, int inSamples, int inChannels, int inRate, float gain)
    {
        int outCh = _channels;
        if (inRate == _sampleRate)
        {
            ResetResamplerLocked();
            EnsureOutputScratch(inSamples * outCh);
            for (int s = 0; s < inSamples; s++)
            {
                float l = input[s * inChannels];
                float r = inChannels > 1 ? input[s * inChannels + 1] : l;
                WriteOutputSample(s, outCh, l, r, gain);
            }
            return inSamples;
        }

        if (_resampSrcRate != inRate)
        {
            ResetResamplerLocked();
            _resampSrcRate = inRate;
        }

        double step = (double)inRate / _sampleRate;
        int maxOut = (int)Math.Ceiling((inSamples + 1) / step) + 1;
        EnsureOutputScratch(maxOut * outCh);

        double pos = _resampPos;
        int outFrames = 0;
        while (pos < inSamples - 1)
        {
            int idx0 = (int)Math.Floor(pos);
            float frac = (float)(pos - idx0);
            float l0, r0;
            if (idx0 < 0)
            {
                l0 = _resampPrevL;
                r0 = _resampPrevR;
            }
            else
            {
                l0 = input[idx0 * inChannels];
                r0 = inChannels > 1 ? input[idx0 * inChannels + 1] : l0;
            }
            int idx1 = idx0 + 1;
            float l1 = input[idx1 * inChannels];
            float r1 = inChannels > 1 ? input[idx1 * inChannels + 1] : l1;
            WriteOutputSample(outFrames++, outCh, l0 + (l1 - l0) * frac, r0 + (r1 - r0) * frac, gain);
            pos += step;
        }

        int lastIdx = (inSamples - 1) * inChannels;
        _resampPrevL = input[lastIdx];
        _resampPrevR = inChannels > 1 ? input[lastIdx + 1] : _resampPrevL;
        _resampPos = pos - inSamples;
        return outFrames;
    }

    private void WriteOutputSample(int frameIndex, int outCh, float l, float r, float gain)
    {
        float outL = InstaStream.Engine.Playback.AudioFrame.SoftLimitSample(l * gain, EnableSoftLimiter);
        if (outCh == 1)
        {
            _outputScratch![frameIndex] = outL;
        }
        else
        {
            float outR = InstaStream.Engine.Playback.AudioFrame.SoftLimitSample(r * gain, EnableSoftLimiter);
            _outputScratch![frameIndex * 2] = outL;
            _outputScratch[frameIndex * 2 + 1] = outR;
        }
    }

    private void EnsureOutputScratch(int neededFloats)
    {
        if (_outputScratch == null || _outputScratch.Length < neededFloats)
        {
            _outputScratch = new float[neededFloats];
        }
    }

    private void ResetResamplerLocked()
    {
        _resampPos = 0;
        _resampPrevL = 0;
        _resampPrevR = 0;
        _resampSrcRate = 0;
    }

    private void ReleaseDeviceUnsafe()
    {
        if (_player != null)
        {
            _player.PlaybackStopped -= OnPlayerPlaybackStopped;
            try { _player.Stop(); } catch { }
            try { _player.Dispose(); } catch { }
            _player = null;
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
            _isStarted = false;
            ReleaseDeviceUnsafe();
            _scaledBytes = null;
            _sampleScratch = null;
            _outputScratch = null;
        }
    }
}
