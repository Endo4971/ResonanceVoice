using System;
using Concentus;
using Concentus.Enums;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

internal static class Signal
{
    public static IOpusEncoder Encoder(int kbps)
    {
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        var encoder = OpusCodecFactory.CreateEncoder(Rate, 1, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = kbps * 1000;
        encoder.UseVBR = true;
        encoder.UseConstrainedVBR = true;
        encoder.Complexity = 10;
        return encoder;
    }

    public static IOpusDecoder Decoder()
    {
        OpusCodecFactory.AttemptToUseNativeLibrary = false;
        return OpusCodecFactory.CreateDecoder(Rate, 1);
    }
}

internal sealed class MicrophoneFilter : IDisposable
{
    private readonly float[] filtered = new float[Samples];
    private readonly PeakLimiter limiter = new();
    private NoiseSuppressor denoiser;
    private Declipper declipper;
    private readonly VoiceProcessor processor = new();
    public void Dispose() => processor.Dispose();
    internal MicrophoneFilter RestartDeep()
    {
        var next = new MicrophoneFilter();
        try { processor.TransferDeepTo(next.processor); }
        catch (Exception error) {
            // If reset fails, use the original path and recreate the model.
            System.Diagnostics.Debug.WriteLine(error);
        }
        Dispose();
        return next;
    }
    private float previous, highPass, boost = 1, level = 0;
    private int hangover;
    private float recentSpeech;
    public float Peak { get; private set; }

    // Shared with calibration: observe the actual signal at the gate input,
    // before automatic gain, compression and the output limiter.
    internal ReadOnlySpan<float> Prepare(short[] samples, bool suppressNoise,
        EchoCanceller echo, long now, VoiceEffects effects)
    {
        for (int i = 0; i < Samples; i++) filtered[i] = samples[i] / 32768f;
        if (effects.Declip) (declipper ??= new Declipper()).Process(filtered);
        else declipper = null;
        for (int i = 0; i < Samples; i++) {
            float input = filtered[i];
            // First-order 75 Hz high-pass to reduce handling noise and DC.
            highPass = 0.99023f * (highPass + input - previous);
            previous = input;
            filtered[i] = highPass;
        }
        // Subtract the playback signal before denoising. Gate and auto gain
        // must operate on the cleaned signal rather than the loudspeaker mix.
        echo?.Process(filtered, now);
        if (suppressNoise && effects.Noise is not (NoiseMode.Neural or NoiseMode.Deep))
            (denoiser ??= new NoiseSuppressor()).Process(filtered);
        else
            denoiser = null;
        processor.Prepare(filtered, effects);
        return filtered;
    }

    public bool Process(short[] samples, int gainPercent, int gateDb, bool autoGain,
        bool suppressNoise = false, EchoCanceller echo = null, long now = 0, VoiceEffects effects = default)
    {
        Prepare(samples, suppressNoise, echo, now, effects);
        float energy = 0;
        foreach (float sample in filtered)
            energy += sample * sample;
        float rms = MathF.Sqrt(energy / Samples);
        bool voiced = gateDb <= -70 || rms >= MathF.Pow(10f, gateDb / 20f);
        if (voiced)
            hangover = 12;
        else if (hangover > 0)
            hangover--;

        // Track speech, not the background during pauses. Smooth gain changes
        // across the whole frame. The manual control follows the automatic one.
        recentSpeech = effects.RoomCorrection ? Math.Max(rms, recentSpeech * 0.89f) : 0;
        if (!autoGain)
            boost = 1;
        else if (voiced && rms > 0.003f) {
            // Avoid chasing quiet reflections when the laptop driver also levels the input.
            float target = Math.Clamp(0.095f / rms, 0.55f, effects.RoomCorrection ? 2.5f : 5f);
            float rise = rms < 0.5f * recentSpeech ? 0 : effects.RoomCorrection ? 0.025f : 0.07f;
            boost += (target - boost) * (target < boost ? 0.6f : rise);
        }
        float next = gainPercent * 0.01f * boost;
        float step = (next - level) / Samples;
        for (int i = 0; i < Samples; i++) {
            level += step;
            filtered[i] *= level;
        }
        processor.Compress(filtered);
        Peak = limiter.Render(filtered, samples, 1);
        level = next;
        return gainPercent > 0 && hangover > 0;
    }
}
