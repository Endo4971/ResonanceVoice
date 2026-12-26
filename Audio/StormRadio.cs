using System;

namespace ResonanceVoice.Audio;

// One shared mono recording, one independent signal path per remote speaker.
// The recording is mixed only after decoding, VAD, muting and world acoustics.
internal sealed class StormRadio
{
    private static float[] recording = Array.Empty<float>();
    private int cursor, remaining = Random.Shared.Next(6000, 13920);
    private float blend, dip, targetDip, band, bass, hissGain;

    internal static void Load(byte[] pcm)
    {
        if (pcm.Length < 2 || pcm.Length % 2 != 0) throw new ArgumentException("Invalid radio static");
        var data = new float[pcm.Length / 2];
        for (int i = 0; i < data.Length; i++)
            data[i] = (short)(pcm[2 * i] | pcm[2 * i + 1] << 8) / 32768f;
        recording = data;
    }

    internal StormRadio() => cursor = Random.Shared.Next(recording.Length);

    internal bool Active => blend > 0;
    internal float Strength { get; set; } = 1f;
    private float currentStrength;

    internal void Process(float[] samples, bool storm)
    {
        float energy = 0;
        foreach (float s in samples) energy += s * s;
        // A closed noise gate or silent packet must stay silent.
        if (energy == 0) {
            hissGain = band = bass = 0;
            if (!storm) blend = 0;
            return;
        }
        float level = MathF.Min(0.16f, MathF.Sqrt(energy / samples.Length));
        if (!Active) currentStrength = Strength;
        float delta = (Strength - currentStrength) / samples.Length;
        float step = (storm ? 1f : -1f) / 720;
        for (int i = 0; i < samples.Length; i++) {
            if (remaining-- <= 0) {
                // Brief fades separated by longer stretches of clear reception.
                bool fading = targetDip == 0;
                targetDip = fading ? 0.4f + 0.42f * Random.Shared.NextSingle() : 0;
                remaining = fading ? Random.Shared.Next(1440, 4560) : Random.Shared.Next(11520, 35040);
            }
            blend = Math.Clamp(blend + step, 0f, 1f);
            dip += (targetDip - dip) * 0.004f;
            hissGain += (level - hissGain) * 0.005f;
            currentStrength += delta;
            float extra = Math.Max(0f, currentStrength - 1f);
            float dry = samples[i];
            band += (0.44f - 0.24f * dip) * (dry - band);
            bass += 0.021f * (dry - bass);
            float voice = (0.35f * dry + 0.65f * (band - bass)) * (1 - dip);
            float crackle = 0;
            if (recording.Length > 0) {
                crackle = recording[cursor++] * hissGain * (1.35f + 2.4f * dip);
                if (cursor == recording.Length) cursor = 0;
            }
            // Deeper fades at high settings, without reversing the voice signal.
            voice *= 1f - extra * dip;
            crackle *= 1f + extra;
            samples[i] = dry + blend * Math.Min(1f, currentStrength) * (voice + crackle - dry);
        }
        currentStrength = Strength;
    }
}
