using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

internal enum StudioMode { Off, Light, Balanced, Maximum }

// Runs on the capture thread, in four subframes of the existing Opus packet.
// The sidechains measure the input, so gain changes do not feed the detectors.
internal sealed class StudioVoice
{
    private const int Block = Rate / 200;
    private readonly Band sibilance = new(6800, 1.25f);
    private readonly Band box = new(360, 0.88f);
    private readonly Band presence = new(2550, 1.1f);
    private float total, boxPower, presencePower;

    internal void Process(float[] data, bool adaptive)
    {
        for (int start = 0; start < data.Length; start += Block) {
            float energy = 0;
            for (int j = 0; j < Block; j++) {
                float sample = data[start + j];
                energy += sample * sample;
                sibilance.Analyze(j, sample);
                if (adaptive) {
                    box.Analyze(j, sample);
                    presence.Analyze(j, sample);
                }
            }
            // De-ess only when the treble dominates, never boost quiet hiss.
            float ratio = sibilance.Energy / (energy + Block * 0.000016f);
            float cut = 0.56f * Math.Clamp((ratio - 0.17f) / 0.47f, 0, 1);
            sibilance.SetGain(-cut, 0.88f, 0.09f);
            if (adaptive) {
                // About 150 ms of speech context. Keep tonal changes modest
                // and stop lifting the presence band during sharp consonants.
                total += 0.033f * (energy - total);
                boxPower += 0.033f * (box.Energy - boxPower);
                presencePower += 0.033f * (presence.Energy - presencePower);
                float reference = total + Block * 0.000025f;
                float boom = Math.Clamp((boxPower / reference - 0.38f) * 2.5f, 0, 1);
                float dull = Math.Clamp((0.20f - presencePower / reference) * 6f, 0, 1);
                float voiced = Math.Clamp(total / (Block * 0.0001f), 0, 1);
                box.SetGain(-0.25f * boom, 0.10f, 0.04f);
                presence.SetGain(0.22f * dull * voiced * (1 - cut), 0.04f, 0.12f);
            }
            for (int j = 0; j < Block; j++) {
                float sample = data[start + j];
                if (adaptive) sample += box.Correction(j) + presence.Correction(j);
                data[start + j] = sample + sibilance.Correction(j);
            }
        }
    }

    // Constant peak-gain band-pass. Only its contribution to the dry signal
    // varies, leaving the filter coefficients and phase continuous.
    private sealed class Band
    {
        private readonly float[] band = new float[Block];
        private readonly float b, a1, a2;
        private float z1, z2, gain, step;
        internal float Energy { get; private set; }

        internal Band(float hz, float q)
        {
            float w = MathF.Tau * hz / Rate;
            float alpha = MathF.Sin(w) / (2 * q);
            b = alpha / (1 + alpha);
            a1 = -2 * MathF.Cos(w) / (1 + alpha);
            a2 = (1 - alpha) / (1 + alpha);
        }

        internal void Analyze(int index, float x)
        {
            float y = b * x + z1;
            z1 = z2 - a1 * y;
            z2 = -b * x - a2 * y;
            band[index] = y;
            Energy += y * y;
        }

        internal void SetGain(float target, float attack, float release)
        {
            step = (target - gain) * (MathF.Abs(target) > MathF.Abs(gain) ? attack : release) / Block;
            Energy = 0;
        }

        internal float Correction(int index) => (gain += step) * band[index];
    }
}
