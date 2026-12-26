using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Audio;

// Closed-mouth vocalization driven solely by the three mouth animation levels.
// The oscillator, intonation and nasal resonance are all local to this listener.
internal sealed class MuffledHum
{
    private readonly Random random;
    private readonly float pitch;
    private float phase, hz, low, band, lastLeft, lastRight;
    private float inflection, emphasis;
    private int remaining;

    internal MuffledHum(int slot)
    {
        random = new Random(slot);
        hz = pitch = 109 + slot * 17 % 34;
    }

    internal bool Playing => lastLeft != 0 || lastRight != 0;

    internal void Mix(float[] sum, byte level, float left, float right)
    {
        if (!Playing || remaining <= 0) {
            remaining = random.Next(6, 13);
            inflection = random.NextSingle() * 20 - 10;
        }
        // A small pitch excursion per syllable avoids a constant mechanical buzz.
        float targetHz = pitch + inflection + 5 * level + remaining * 0.8f;
        emphasis += 0.45f * (MathF.Min(1f, remaining / 4f) - emphasis);
        remaining--;
        float gain = (level switch { 1 => 0.065f, 2 => 0.115f, 3 => 0.17f, _ => 0f })
            * (0.64f + 0.36f * emphasis);
        float endLeft = gain * left, endRight = gain * right;
        float dl = (endLeft - lastLeft) / Samples, dr = (endRight - lastRight) / Samples;
        for (int i = 0; i < Samples; i++) {
            hz += (targetHz - hz) * 0.00065f;
            phase += hz / Rate;
            if (phase >= 1) phase -= 1;

            // Smooth glottal pulse with a slow opening and a shorter closing.
            float t = phase < 0.42f ? phase / 0.42f : MathF.Max(0, (0.61f - phase) / 0.19f);
            float pulse = t * t * (3 - 2 * t) - 0.305f;
            // Low nasal formant around 260 Hz at 48 kHz.
            low += 0.034f * band;
            band += 0.034f * (pulse - low - 0.52f * band);
            float sample = 0.72f * low + 0.22f * pulse + 0.12f * band;
            sum[2 * i] += sample * (lastLeft += dl);
            sum[2 * i + 1] += sample * (lastRight += dr);
        }
        // An empty queue supplies level zero for one final 20 ms fade.
        lastLeft = endLeft;
        lastRight = endRight;
    }
}
