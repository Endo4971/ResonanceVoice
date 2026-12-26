using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// Look ahead inside the 20 ms block we already have. Reduce both channels
// together, so a peak on one side doesn't move a voice across the stereo field.
internal sealed class PeakLimiter
{
    private const float Ceiling = 0.93f;
    private readonly float[] envelope = new float[Samples];
    private float gain = 1;
    private int hold;

    public void Reset()
    {
        gain = 1;
        hold = 0;
    }

    public float Render(float[] pcm, short[] output, int channels)
    {
        // Start backing off before a peak. Never boost quiet input.
        float ahead = 1;
        for (int i = Samples - 1; i >= 0; --i) {
            int offset = i * channels;
            float peak = MathF.Abs(pcm[offset]);
            if (channels == 2)
                peak = Math.Max(peak, MathF.Abs(pcm[offset + 1]));
            float safe = peak > Ceiling ? Ceiling / peak : 1f;
            ahead = Math.Min(safe, ahead + (1f - ahead) * 0.012f);
            envelope[i] = ahead;
        }

        float maximum = 0;
        for (int i = 0; i < Samples; ++i) {
            // Hold for 8 ms across consecutive peaks, then recover over ~170 ms.
            if (envelope[i] <= gain) {
                gain = envelope[i];
                hold = Rate * 8 / 1000;
            }
            else if (hold > 0)
                hold--;
            else
                gain = Math.Min(envelope[i], gain + (1f - gain) * 0.00012f);
            for (int c = 0; c < channels; ++c) {
                int index = i * channels + c;
                float value = pcm[index] * gain;
                maximum = Math.Max(maximum, MathF.Abs(value));
                output[index] = (short)(value * 32767f);
            }
        }
        return maximum;
    }
}

// The mixer thread reports actual audio, including the local microphone.
// Elapsed time keeps the fades consistent across different frame rates.
internal sealed class SpeechMix
{
    private readonly MusicDucker music = new(), effects = new(), ambient = new();
    public float Music { get; private set; } = 1;
    public float Effects { get; private set; } = 1;
    public float Ambient { get; private set; } = 1;

    public void Update(long now, long voice, int musicPercent, int effectsPercent, int ambientPercent)
    {
        Music = music.Update(now, voice, musicPercent);
        Effects = effects.Update(now, voice, effectsPercent);
        Ambient = ambient.Update(now, voice, ambientPercent);
    }
}

internal sealed class MusicDucker
{
    private long lastUpdate;
    private float scale = 1f;

    public float Update(long now, long lastVoice, int percent)
    {
        float elapsed = lastUpdate == 0 ? 16 : Math.Clamp(now - lastUpdate, 0L, 250L);
        lastUpdate = now;
        bool speaking = lastVoice > 0 && now - lastVoice < 650;
        float target = speaking ? percent * 0.01f : 1f;
        float tau = target < scale ? 16f : 300f;
        scale = target + (scale - target) * MathF.Exp(-elapsed / tau);
        if (Math.Abs(scale - target) < 0.001f)
            scale = target;
        return scale;
    }
}
