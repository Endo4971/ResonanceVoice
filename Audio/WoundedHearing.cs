using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Audio;

// A quiet, wavering double of incoming voices. Delay modulation changes
// pitch slightly without feeding the delayed signal back into the buffer.
internal sealed class WoundedHearing
{
    private const int Size = 2048;
    private readonly float[] delay = new float[Size * 2];
    private int write;
    private float phase, depth, lag = 0.018f * Rate;
    internal static float Amount(int life, int maximum) =>
        life <= 0 || maximum <= 0 ? 0f : Math.Clamp(1f - life * 10f / (3f * maximum), 0f, 1f);

    internal void Process(float[] stereo, float amount)
    {
        float next = Rate * (0.018f + 0.0035f * MathF.Sin(phase) + 0.0015f * MathF.Sin(phase * 3));
        phase = (phase + MathF.Tau * 0.73f * Samples / Rate) % MathF.Tau;
        float step = (next - lag) / Samples;
        for (int i = 0; i < Samples; i++) {
            lag += step;
            depth += (amount - depth) * 0.00035f;
            int whole = (int)lag;
            float frac = lag - whole;
            int a = (write - whole) & (Size - 1);
            int b = (a - 1) & (Size - 1);
            for (int ch = 0; ch < 2; ch++) {
                float dry = stereo[2 * i + ch];
                delay[2 * write + ch] = dry;
                float wet = delay[2 * a + ch] * (1f - frac) + delay[2 * b + ch] * frac;
                stereo[2 * i + ch] = dry + depth * 0.22f * (wet - dry);
            }
            write = (write + 1) & (Size - 1);
        }
    }
}
