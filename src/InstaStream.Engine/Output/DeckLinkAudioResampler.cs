using System;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Playback;

namespace InstaStream.Engine.Output;

/// <summary>
/// Converts float audio frames into interleaved 16-bit stereo PCM at 48 kHz for DeckLink output.
/// When the source is not 48 kHz, linear interpolation is used and the interpolation position is carried
/// across frame boundaries. This keeps the long-run sample count exact and avoids a discontinuity at every
/// buffer seam that a stateless per-buffer conversion would introduce.
/// </summary>
public sealed unsafe class DeckLinkAudioResampler
{
    public const int OutputSampleRate = 48000;
    private const int OutputChannels = 2;

    // Position of the next output sample in source-sample units, relative to the start of the next input buffer.
    private double _nextSourcePosition;
    private float _previousLeft;
    private float _previousRight;
    private int _sourceRate;
    private int _sourceChannels;
    private AudioSampleFormat _sourceFormat;

    /// <summary>
    /// Upper bound on the number of 48 kHz stereo frames <see cref="Process"/> can write for the given input.
    /// </summary>
    public static int MaximumOutputFrames(int inputFrames, int sourceRate)
    {
        if (inputFrames <= 0) return 0;
        if (sourceRate <= 0) sourceRate = OutputSampleRate;
        if (sourceRate == OutputSampleRate) return inputFrames;

        double step = (double)sourceRate / OutputSampleRate;
        return (int)Math.Ceiling((inputFrames + 1) / step) + 1;
    }

    /// <summary>Upper bound, in bytes, on what <see cref="Process"/> can write for the given input.</summary>
    public static int MaximumOutputBytes(int inputFrames, int sourceRate) =>
        checked(MaximumOutputFrames(inputFrames, sourceRate) * OutputChannels * sizeof(short));

    /// <summary>
    /// Forget interpolation history. Call when output is stopped, restarted, switched, or the source format changes.
    /// </summary>
    public void Reset()
    {
        _nextSourcePosition = 0;
        _previousLeft = 0;
        _previousRight = 0;
        _sourceRate = 0;
        _sourceChannels = 0;
        _sourceFormat = AudioSampleFormat.Unknown;
    }

    /// <summary>
    /// Converts one source frame into 48 kHz interleaved 16-bit stereo PCM.
    /// </summary>
    /// <param name="frame">Float source frame (interleaved FLT or planar FLTP). Only the first two channels are used.</param>
    /// <param name="destination">Interleaved 16-bit stereo PCM buffer.</param>
    /// <param name="destinationCapacityBytes">Capacity of <paramref name="destination"/> in bytes.</param>
    /// <param name="gain">Linear gain applied before limiting.</param>
    /// <param name="enableSoftLimiter">Whether the broadcast soft limiter is applied.</param>
    /// <returns>The number of 48 kHz stereo frames written; can be zero for a very short first buffer.</returns>
    public int Process(IAudioFrame frame, IntPtr destination, int destinationCapacityBytes, float gain, bool enableSoftLimiter)
    {
        ArgumentNullException.ThrowIfNull(frame);

        int inSamples = frame.Samples;
        int inChannels = frame.Channels;
        if (inSamples <= 0 || inChannels <= 0 || destination == IntPtr.Zero)
            return 0;

        IntPtr source = frame.Data;
        if (source == IntPtr.Zero)
            return 0;

        int srcRate = frame.SampleRate > 0 ? frame.SampleRate : OutputSampleRate;
        int capacityFrames = destinationCapacityBytes / (OutputChannels * sizeof(short));
        int maxFrames = MaximumOutputFrames(inSamples, srcRate);
        if (capacityFrames < maxFrames)
        {
            throw new ArgumentException(
                $"Destination buffer holds {capacityFrames} frames but {maxFrames} may be required.",
                nameof(destinationCapacityBytes));
        }

        float* pSrc = (float*)source;
        short* pDst = (short*)destination;
        bool isPlanar = frame.Format == AudioSampleFormat.FLTP;
        float absGain = MathF.Max(0f, gain);

        if (srcRate == OutputSampleRate)
        {
            // Native rate: sample-for-sample conversion with no interpolation.
            Reset();
            for (int s = 0; s < inSamples; s++)
            {
                ReadStereoSample(pSrc, inSamples, inChannels, isPlanar, s, out float left, out float right);
                WriteSample(pDst, s, left, right, absGain, enableSoftLimiter);
            }
            return inSamples;
        }

        if (_sourceRate != srcRate || _sourceChannels != inChannels || _sourceFormat != frame.Format)
        {
            Reset();
            _sourceRate = srcRate;
            _sourceChannels = inChannels;
            _sourceFormat = frame.Format;
        }

        double step = (double)srcRate / OutputSampleRate;
        double position = _nextSourcePosition;
        int outFrames = 0;
        while (position < inSamples - 1)
        {
            int idx0 = (int)Math.Floor(position);
            float frac = (float)(position - idx0);

            float l0, r0;
            if (idx0 < 0)
            {
                l0 = _previousLeft;
                r0 = _previousRight;
            }
            else
            {
                ReadStereoSample(pSrc, inSamples, inChannels, isPlanar, idx0, out l0, out r0);
            }

            ReadStereoSample(pSrc, inSamples, inChannels, isPlanar, idx0 + 1, out float l1, out float r1);
            WriteSample(
                pDst,
                outFrames,
                l0 + (l1 - l0) * frac,
                r0 + (r1 - r0) * frac,
                absGain,
                enableSoftLimiter);
            outFrames++;
            position += step;
        }

        // Carry the interpolation position and the last sample into the next buffer so that samples between
        // the last one of this buffer and the first one of the next buffer are not lost.
        ReadStereoSample(pSrc, inSamples, inChannels, isPlanar, inSamples - 1, out float lastLeft, out float lastRight);
        _previousLeft = lastLeft;
        _previousRight = lastRight;
        _nextSourcePosition = position - inSamples;

        return outFrames;
    }

    private static void WriteSample(
        short* pDst,
        int frameIndex,
        float left,
        float right,
        float absGain,
        bool enableSoftLimiter)
    {
        float l = AudioFrame.SoftLimitSample(left * absGain, enableSoftLimiter);
        float r = AudioFrame.SoftLimitSample(right * absGain, enableSoftLimiter);
        pDst[frameIndex * 2] = (short)Math.Clamp(l * 32767f, -32768f, 32767f);
        pDst[frameIndex * 2 + 1] = (short)Math.Clamp(r * 32767f, -32768f, 32767f);
    }

    private static void ReadStereoSample(
        float* pSrc,
        int totalSamples,
        int channels,
        bool isPlanar,
        int sampleIndex,
        out float left,
        out float right)
    {
        if (isPlanar)
        {
            left = pSrc[sampleIndex];
            right = channels > 1 ? pSrc[totalSamples + sampleIndex] : left;
        }
        else
        {
            int baseIdx = sampleIndex * channels;
            left = pSrc[baseIdx];
            right = channels > 1 ? pSrc[baseIdx + 1] : left;
        }
    }
}
