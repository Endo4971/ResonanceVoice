using System;

namespace ResonanceVoice.Core;

// Estimate the diffuse late field independently in each frequency bin.
// Leave the first 40 ms of a new sound alone. Smooth the decay estimate
// across time and the synthesis gains across neighbouring frequencies.
internal sealed class LateReverb : SpectralFilter
{
    private const int Lag = 12; // 12 * 160 samples at 48 kHz
    private readonly float[] history = new float[Lag * Bins];
    private readonly float[] late = new float[Bins], power = new float[Bins];
    private int cursor;

    protected override void UpdateMask()
    {
        for (int k = 0; k < Bins; k++) {
            float p = real[k] * real[k] + imag[k] * imag[k];
            float delayed = history[cursor + k];
            history[cursor + k] = p;
            // Approximate exponential late decay. Ignore steady vowels and
            // return to unity immediately on fresh energy in the same band.
            late[k] += 0.064f * (delayed - late[k]);
            power[k] += (p > power[k] ? 0.85f : 0.30f) * (p - power[k]);
            float ratio = late[k] / (power[k] + 0.00004f);
            float excess = Math.Max(0, ratio - 1.6f);
            float floor = k < 20 ? 0.32f : 0.52f;
            float target = floor + (1 - floor) / (1 + 0.38f * excess);
            gain[k] += (target - gain[k]) * (target > gain[k] ? 0.94f : 0.22f);
        }
        cursor = (cursor + Bins) % history.Length;
    }
}
