using System;
using ResonanceVoice.Core;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Audio;

// Per remote speaker, after Opus decoding and before spatial gain and the limiter.
internal sealed class WorldAcoustics
{
    private const int Size = 16384, Mask = Size - 1;
    private readonly float[] delay = new float[Size];
    private readonly Random random = new();
    private int index, tail, nextBubble;
    private float low, body, phase, bubblePhase, pitch, amplitude, envelope, wet;
    private VoiceScene mode;
    internal float Strength { get; set; } = 1f;
    internal byte AirDeficit { get; set; }
    internal float BubbleVolume { get; set; } = 1f;
    private float currentStrength, currentBubbleVolume;
    internal bool HasTail => tail > 0;
    internal bool Active => mode != VoiceScene.Normal;

    internal void Reset()
    {
        if (Active) Array.Clear(delay);
        mode = VoiceScene.Normal;
        index = tail = nextBubble = 0;
        low = body = phase = bubblePhase = pitch = amplitude = envelope = wet = 0;
    }

    // A null input advances the reflections after the last voice packet.
    internal void Process(short[] input, VoiceScene scene, float[] output)
    {
        bool ending = input != null && scene == VoiceScene.Normal;
        if (input != null && scene != mode && !ending) {
            Reset();
            mode = scene;
            currentStrength = Strength;
            currentBubbleVolume = BubbleVolume;
        }
        if (input != null) tail = mode switch { VoiceScene.Cave => 17, VoiceScene.Whisper => 0, _ => 3 };
        else tail--;

        // Smooth live changes over one frame. Echo tails keep the last speech level.
        float delta = (Strength - currentStrength) / Samples;
        float bubbleDelta = (BubbleVolume - currentBubbleVolume) / Samples;
        for (int i = 0; i < Samples; i++) {
            currentStrength += delta;
            float dry = input == null ? 0 : input[i] / 32768f;
            float effect = mode switch {
                VoiceScene.Cave => Cave(dry),
                VoiceScene.Whisper => Whisper(dry),
                _ => Water(dry)
            };
            index = (index + 1) & Mask;
            wet = ending ? Math.Max(0, wet - 1f / 720) : Math.Min(1, wet + 1f / 720);
            // Above 100% increase the underwater coloration inside Water instead
            // of subtracting the direct signal, which would invert consonants.
            float mix = mode == VoiceScene.Cave ? currentStrength : Math.Min(1f, currentStrength);
            float change = mix * (effect - dry);
            if (mode == VoiceScene.Water) {
                currentBubbleVolume += bubbleDelta;
                change += currentBubbleVolume * Bubbles(dry);
            }
            output[i] = dry + wet * change;
        }
        currentStrength = Strength;
        currentBubbleVolume = BubbleVolume;
        if (ending || (input == null && tail == 0)) Reset();
    }

    // Soften the voiced low end without boosting hiss or changing pitch.
    private float Whisper(float dry)
    {
        low += 0.05f * (dry - low);
        return dry - 0.65f * low;
    }

    private float Cave(float dry)
    {
        // Non-periodic, progressively quieter reflections at 73–318 ms.
        low += 0.38f * (dry - low);
        delay[index] = low;
        return dry * 0.94f + 0.24f * delay[(index - 3504) & Mask]
            + 0.155f * delay[(index - 6247) & Mask] + 0.096f * delay[(index - 9931) & Mask]
            + 0.052f * delay[(index - 15264) & Mask];
    }

    private float Water(float dry)
    {
        // Keep a little direct sound for consonants. A moving short reflection
        // and a two-pole low pass give the voice a submerged quality.
        float extra = Math.Max(0f, currentStrength - 1f);
        float cutoff = 0.21f - 0.08f * extra;
        low += cutoff * (dry - low);
        body += cutoff * (low - body);
        delay[index] = body;
        phase += 2 * MathF.PI * 1.65f / Rate;
        if (phase >= 2 * MathF.PI) phase -= 2 * MathF.PI;
        float offset = 430 + 65 * MathF.Sin(phase);
        int tap = index - (int)offset;
        float reflected = delay[tap & Mask] * (1 - offset % 1) + delay[(tap - 1) & Mask] * (offset % 1);

        return dry * (0.16f - 0.12f * extra) + body * 0.78f
            + reflected * (0.26f + 0.12f * extra);
    }

    private float Bubbles(float dry)
    {
        if (AirDeficit == Wire.NoBubbles || currentBubbleVolume <= 0f) {
            nextBubble = 0;
            amplitude = envelope = 0;
            return 0;
        }

        // Each bubble is a short rising resonance. Silence cannot trigger one.
        envelope = Math.Max(Math.Abs(dry), envelope * 0.9993f);
        if (nextBubble > 0) nextBubble--;
        if (nextBubble == 0 && envelope > 0.012f && Math.Abs(dry) > 0.002f) {
            pitch = 2 * MathF.PI * random.Next(340, 830) / Rate;
            bubblePhase = 0;
            amplitude = Math.Min(0.09f, envelope * 0.36f);
            // Shorten only the interval, from the original cadence to twice
            // as many bubbles. The submerged voice filter is independent.
            nextBubble = random.Next(4000, 13200) * Wire.MaxAirDeficit / (Wire.MaxAirDeficit + AirDeficit);
        }
        float bubble = 0;
        if (amplitude > 0.00001f) {
            bubble = MathF.Sin(bubblePhase) * amplitude;
            bubblePhase += pitch;
            pitch *= 1.00033f;
            amplitude *= 0.9984f;
        }
        return bubble;
    }
}
