using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// Keep 2 ms of look-ahead for a flat peak split between adjacent packets.
// Only replace short runs at the converter rails with slopes on both sides.
internal sealed class Declipper
{
    internal const int Delay = 96;
    private const int MaxRun = Delay - 3;
    private readonly float[] buffer = new float[Samples + Delay * 2];

    internal static bool AtRail(int sample) => Math.Abs(sample) >= 32760;

    internal void Process(float[] data)
    {
        Array.Copy(buffer, Samples, buffer, 0, Delay * 2);
        data.CopyTo(buffer, Delay * 2);
        // Do not modify the history. A run crossing the output boundary
        // is fitted using exactly the same neighbours on the next call.
        Array.Copy(buffer, Delay, data, 0, Samples);
        const float rail = 32760 / 32768f;
        for (int i = 2; i < Delay + Samples;) {
            float x = buffer[i];
            if (MathF.Abs(x) < rail) { i++; continue; }
            float sign = MathF.Sign(x);
            int left = i - 1;
            while (i < buffer.Length && sign * buffer[i] >= rail) i++;
            int length = i - left;
            if (length < 3 || length > MaxRun + 1 || i + 1 >= buffer.Length || i <= Delay) continue;
            float a = sign * buffer[left], b = sign * buffer[i];
            float rise = a - sign * buffer[left - 1], fall = b - sign * buffer[i + 1];
            if (rise <= 0 || fall <= 0 || a < 0.65f || b < 0.65f) continue;
            for (int k = Math.Max(Delay, left + 1); k < Math.Min(i, Delay + Samples); k++) {
                float t = (k - left) / (float)length;
                float u = 1 - t;
                float fit = a * (1 + 2*t) * u*u + b * (1 + 2*u) * t*t +
                            length * u*t * (u*rise + t*fall);
                data[k - Delay] = sign * Math.Clamp(fit, MathF.Abs(buffer[k]), 1.45f);
            }
        }
    }
}
