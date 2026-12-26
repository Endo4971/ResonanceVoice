using System;
using System.Numerics;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// Estimate the loudspeaker-to-mic path from the actual limited SDL output.
// A short sparse filter is fitted anew on each mic frame, so queue jitter,
// clock drift and device latency do not require a user-set delay.
internal sealed class EchoCanceller
{
    private const int History = 18 * Samples, Step = 4, ShortFrame = Samples / Step;
    private readonly float[] reference = new float[History];
    private readonly float[] coarse = new float[History / Step];
    private readonly double[] energyPrefix = new double[History / Step + 1];
    private readonly float[] mic = new float[ShortFrame];
    private float prev, hp;
    private long lastWrite;
    private int available;

    public void Reset()
    {
        available = 0;
        lastWrite = 0;
        prev = hp = 0;
    }

    public void Remember(short[] stereo, long now)
    {
        if (now - lastWrite > 380)
            Reset();
        // Only the valid tail is searched. Insert silence across underruns.
        int gap = available == 0 ? 0 : Math.Clamp((int)((now - lastWrite - 10) / 20), 0, 16);
        int shift = (1 + gap) * Samples;
        Array.Copy(reference, shift, reference, 0, History - shift);
        Array.Copy(coarse, shift / Step, coarse, 0, (History - shift) / Step);
        if (gap > 0) {
            Array.Clear(reference, History - shift, gap * Samples);
            Array.Clear(coarse, (History - shift) / Step, gap * ShortFrame);
            prev = hp = 0;
        }
        for (int i = 0; i < Samples; ++i) {
            float sample = (stereo[2 * i] + stereo[2 * i + 1]) / 65536f;
            hp = 0.99023f * (hp + sample - prev);
            prev = sample;
            reference[History - Samples + i] = hp;
        }
        Reduce(reference, History - Samples, coarse, coarse.Length - ShortFrame);
        available = Math.Min(History, available + shift);
        // Cache all sliding-window powers once per output block. Computing
        // these separately for every possible alignment dominates CPU time.
        int start = (History - available) / Step;
        energyPrefix[start] = 0;
        for (int i = start; i < coarse.Length; i++)
            energyPrefix[i + 1] = energyPrefix[i] + (double)coarse[i] * coarse[i];
        lastWrite = now;
    }

    public void Process(float[] pcm, long now)
    {
        if (available == 0 || now - lastWrite > 380)
            return;

        // Successive projections cancel the direct path and up to two
        // reflections. Unrelated near-end speech is left in the residual.
        for (int path = 0; path < 3; ++path) {
            float energy = Dot(pcm, 0, pcm, 0, Samples);
            if (energy < 0.00005f)
                break;
            Reduce(pcm, 0, mic, 0);
            int start = (History - available) / Step;
            float best = 0;
            int center = -1;
            for (int i = start; i <= coarse.Length - ShortFrame; ++i) {
                float xy = Dot(mic, 0, coarse, i, ShortFrame);
                float xx = (float)(energyPrefix[i + ShortFrame] - energyPrefix[i]);
                float score = xy * xy / (xx + 0.0001f);
                if (score > best) {
                    center = i * Step;
                    best = score;
                }
            }
            if (center < 0)
                break;

            // Require a strong full-rate match before subtracting anything.
            // With simultaneous speech, prefer passing residual echo to
            // suppressing the local voice.
            int match = -1;
            float coefficient = 0;
            best = energy * (path == 0 ? 0.17f : 0.10f);
            int end = Math.Min(center + Step, History - Samples);
            for (int i = Math.Max(History - available, center - Step); i <= end; ++i) {
                float xy = Dot(pcm, 0, reference, i, Samples);
                float xx = Dot(reference, i, reference, i, Samples) + 0.0001f;
                float score = xy * xy / xx;
                if (score > best && MathF.Abs(xy) <= 2 * xx) {
                    best = score;
                    match = i;
                    coefficient = xy / xx;
                }
            }
            if (match < 0)
                break;
            for (int i = 0; i < Samples; i++)
                pcm[i] -= coefficient * reference[match + i];
        }
    }

    private static void Reduce(float[] src, int from, float[] dst, int to)
    {
        for (int i = 0; i < ShortFrame; i++, from += Step)
            dst[to + i] = (src[from] + src[from + 1] + src[from + 2] + src[from + 3]) * 0.25f;
    }

    private static float Dot(float[] a, int aOffset, float[] b, int offset, int length)
    {
        Vector<float> total = Vector<float>.Zero;
        int i = 0;
        for (; i <= length - Vector<float>.Count; i += Vector<float>.Count)
            total += new Vector<float>(a, aOffset + i) * new Vector<float>(b, i + offset);
        float result = Vector.Sum(total);
        for (; i < length; i++)
            result += a[aOffset + i] * b[offset + i];
        return result;
    }
}
