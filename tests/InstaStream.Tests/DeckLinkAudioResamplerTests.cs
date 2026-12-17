using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using InstaStream.Core.Interfaces;
using InstaStream.Engine.Output;
using InstaStream.Engine.Playback;
using Xunit;

namespace InstaStream.Tests;

public sealed class DeckLinkAudioResamplerTests
{
    [Fact]
    public void Resampler_44100Hz_ChunkedRamp_IsContinuousAndDoesNotDrift()
    {
        const int inputFrames = 1024;
        const int chunks = 40;
        var resampler = new DeckLinkAudioResampler();
        int capacity = DeckLinkAudioResampler.MaximumOutputBytes(inputFrames, 44100);
        IntPtr destination = Marshal.AllocHGlobal(capacity);
        try
        {
            var left = new List<short>();
            var right = new List<short>();

            for (int c = 0; c < chunks; c++)
            {
                using var frame = AudioFrame.AllocateFloat32(44100, 2, inputFrames, TimeSpan.Zero, TimeSpan.Zero);
                var interleaved = new float[inputFrames * 2];
                for (int i = 0; i < inputFrames; i++)
                {
                    int n = c * inputFrames + i;
                    interleaved[i * 2] = n * 0.00001f;
                    interleaved[i * 2 + 1] = 0.25f;
                }

                Marshal.Copy(interleaved, 0, frame.Data, interleaved.Length);

                int frames = resampler.Process(frame, destination, capacity, 1.0f, enableSoftLimiter: false);
                Assert.InRange(frames, 1, DeckLinkAudioResampler.MaximumOutputFrames(inputFrames, 44100));

                var pcm = new short[frames * 2];
                Marshal.Copy(destination, pcm, 0, pcm.Length);
                for (int f = 0; f < frames; f++)
                {
                    left.Add(pcm[f * 2]);
                    right.Add(pcm[f * 2 + 1]);
                }
            }

            // Resampling each buffer independently rounds its length and accumulates drift. This stream has
            // 40960 input frames at 44.1 kHz = 44582.3 output frames at 48 kHz; the old per-buffer rounding
            // produced 44600, 18 frames too many. A continuous stream must land within a frame of the truth.
            double expectedFrames = (double)inputFrames * chunks * 48000.0 / 44100.0;
            Assert.InRange(left.Count, (int)Math.Floor(expectedFrames) - 1, (int)Math.Ceiling(expectedFrames) + 1);

            // The left channel is a monotonic ramp: one output frame never advances by more than one 16-bit
            // step, including across the 40 buffer boundaries (a reset would jump or repeat samples).
            for (int i = 1; i < left.Count; i++)
            {
                Assert.InRange(left[i] - left[i - 1], 0, 1);
            }

            // The right channel is a constant 0.25 full-scale: interpolation must not ring or fade.
            Assert.All(right, r => Assert.Equal((short)8191, r));
            Assert.True(left[^1] > left[0] + 12000, "The ramp should progress across all chunks.");
        }
        finally
        {
            Marshal.FreeHGlobal(destination);
        }
    }

    [Fact]
    public void Resampler_44100Hz_PlanarFloat_ConvertsBothChannelsAtTheCorrectRate()
    {
        const int inputFrames = 441;
        var resampler = new DeckLinkAudioResampler();

        // Planar FLTP layout: the left channel occupies the first half of the buffer, the right the second.
        var planar = new float[inputFrames * 2];
        for (int i = 0; i < inputFrames; i++)
        {
            planar[i] = 0.2f;
            planar[inputFrames + i] = -0.4f;
        }

        IntPtr source = Marshal.AllocHGlobal(inputFrames * 2 * sizeof(float));
        try
        {
            Marshal.Copy(planar, 0, source, planar.Length);
            using var planarFrame = new AudioFrame(source, 44100, 2, inputFrames, AudioSampleFormat.FLTP,
                TimeSpan.Zero, TimeSpan.Zero, 0, ownsData: false);

            int capacity = DeckLinkAudioResampler.MaximumOutputBytes(inputFrames, 44100);
            IntPtr destination = Marshal.AllocHGlobal(capacity);
            try
            {
                int frames = resampler.Process(planarFrame, destination, capacity, 1.0f, enableSoftLimiter: false);
                Assert.InRange(frames, 479, 481);

                var pcm = new short[frames * 2];
                Marshal.Copy(destination, pcm, 0, pcm.Length);
                for (int f = 0; f < frames; f++)
                {
                    Assert.Equal((short)6553, pcm[f * 2]);
                    Assert.Equal((short)-13106, pcm[f * 2 + 1]);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(destination);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(source);
        }
    }

    [Fact]
    public void Resampler_48000Hz_IsSampleForSample()
    {
        const int inputFrames = 256;
        var resampler = new DeckLinkAudioResampler();
        using var frame = AudioFrame.AllocateFloat32(48000, 2, inputFrames, TimeSpan.Zero, TimeSpan.Zero);

        var interleaved = new float[inputFrames * 2];
        for (int i = 0; i < inputFrames; i++)
        {
            interleaved[i * 2] = 0.25f;
            interleaved[i * 2 + 1] = -0.5f;
        }
        Marshal.Copy(interleaved, 0, frame.Data, interleaved.Length);

        int capacity = DeckLinkAudioResampler.MaximumOutputBytes(inputFrames, 48000);
        IntPtr destination = Marshal.AllocHGlobal(capacity);
        try
        {
            int frames = resampler.Process(frame, destination, capacity, 1.0f, enableSoftLimiter: true);
            Assert.Equal(inputFrames, frames);

            var pcm = new short[frames * 2];
            Marshal.Copy(destination, pcm, 0, pcm.Length);
            for (int f = 0; f < frames; f++)
            {
                Assert.Equal((short)8191, pcm[f * 2]);
                Assert.Equal((short)-16383, pcm[f * 2 + 1]);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(destination);
        }
    }
}
