using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// A distant laptop mic picks up the room as well as the speaker. Reduce
// decaying energy in each band, leaving new attacks and consonants intact.
// Process the existing 20 ms packet in four parts, without extra buffering.
internal sealed class RoomCorrection
{
    private const int Block = Rate / 200;
    private static readonly float BassPole = 1 - MathF.Exp(-MathF.Tau * 400 / Rate);
    private static readonly float VoicePole = 1 - MathF.Exp(-MathF.Tau * 1900 / Rate);
    private readonly Band bass = new(), voice = new(), clarity = new();
    private float bassLow, voiceLow;

    internal void Process(float[] pcm, VoiceEffects fx)
    {
        float threshold = MathF.Pow(10, fx.Threshold / 20f);
        float slope = fx.Compressor ? 1f / fx.Ratio - 1f : 0;
        for (int start = 0; start < pcm.Length; start += Block) {
            for (int j = 0; j < Block; j++) {
                float x = pcm[start + j];
                bassLow += BassPole * (x - bassLow);
                voiceLow += VoicePole * (x - voiceLow);
                // Complementary bands sum to x at unity gain.
                bass.Put(j, bassLow);
                voice.Put(j, voiceLow - bassLow);
                clarity.Put(j, x - voiceLow);
            }

            // Only apply extra low-end attenuation when the room boom
            // dominates the speech band. Limit the cut for low voices.
            float balance = (2f * voice.Rms + 0.004f) / (bass.Rms + 0.00001f);
            bass.Update(0.36f, Math.Clamp(balance, 0.67f, 1), threshold, slope);
            voice.Update(0.43f, 1, threshold, slope);
            clarity.Update(0.82f, 1, threshold, slope);
            for (int j = 0; j < Block; j++)
                pcm[start + j] = bass.Read(j) + voice.Read(j) + clarity.Read(j);
        }
    }

    private sealed class Band
    {
        private readonly float[] samples = new float[Block];
        private float energy, peak, recent, compressor = 1, room = 1, gain = 1, step;
        internal float Rms => MathF.Sqrt(energy / Block);

        internal void Put(int index, float sample)
        {
            samples[index] = sample;
            energy += sample * sample;
            peak = Math.Max(peak, MathF.Abs(sample));
        }

        internal void Update(float floor, float balance, float threshold, float slope)
        {
            // Follow the recent syllable over ~170 ms. A low level on its
            // own is not a reason to attenuate a continuously quiet voice.
            float level = Rms;
            recent = Math.Max(level, recent * 0.971f);
            float decay = recent < 0.004f ? 0 : Math.Clamp(1 - 2f * level / recent, 0, 1);
            float target = balance * (1 - (1 - floor) * decay);
            room += (target - room) * (target > room ? 0.90f : 0.25f);

            // Compress independently so a low-frequency burst cannot duck
            // the high-frequency articulation in the same frame.
            float limit = slope != 0 && peak > threshold ? MathF.Pow(peak / threshold, slope) : 1;
            compressor += (limit - compressor) * (limit < compressor ? 0.75f : 0.055f);
            step = (room * compressor - gain) / Block;
            energy = peak = 0;
        }

        internal float Read(int index) => samples[index] * (gain += step);
    }
}
