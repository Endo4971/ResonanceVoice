using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// Values are persisted in settings.json. Keep Custom at 4.
internal enum VoicePreset { Original, Natural, PoorMic, Studio, Custom, StudioAI = 6, Calibrated = 7 }
internal enum NoiseMode { Off, Basic, Neural, Deep }

internal readonly record struct VoiceEffects(NoiseMode Noise, bool Equalizer, bool Compressor,
    int Bass, int Mid, int Treble, int Threshold, int Ratio)
{
    public bool Declip { get; init; }
    public bool Dereverb { get; init; }
    public bool RoomCorrection { get; init; }

    public StudioMode Studio { get; init; }

    internal static VoiceEffects StudioPreset(StudioMode mode) => mode switch {
        StudioMode.Light => new VoiceEffects(NoiseMode.Neural, true, true, 0, 1, -1, -18, 2)
            { Studio = StudioMode.Light },
        _ => new VoiceEffects(NoiseMode.Deep, true, true, 0, 0, -1, -18, 2) {
            Studio = mode == StudioMode.Maximum ? mode : StudioMode.Balanced, RoomCorrection = true
        }
    };

    internal static VoiceEffects Preset(VoicePreset preset) => preset switch {
        VoicePreset.Original => new(NoiseMode.Off, false, false, 0, 0, 0, -18, 2),
        VoicePreset.PoorMic => new(NoiseMode.Neural, true, true, -5, 4, -2, -23, 4),
        VoicePreset.StudioAI => StudioPreset(StudioMode.Balanced),
        VoicePreset.Studio => new(NoiseMode.Neural, true, true, 2, 2, 2, -21, 3),
        _ => new(NoiseMode.Neural, true, true, -1, 1, 0, -17, 2)
    };

    internal VoiceEffects Validated() => this with {
        Studio = Enum.IsDefined(Studio) ? Studio : StudioMode.Off,
        Noise = Enum.IsDefined(Noise) ? Noise : NoiseMode.Off,
        Bass = Math.Clamp(Bass,-9,9), Mid = Math.Clamp(Mid,-9,9), Treble = Math.Clamp(Treble,-9,9),
        Threshold = Math.Clamp(Threshold,-36,-6), Ratio = Math.Clamp(Ratio,2,8)
    };
}

internal sealed class VoiceProcessor : IDisposable
{
    private RnNoise neural;
    private DeepFilter deep;
    private RoomCorrection room;
    private LateReverb late;
    private NovaRestorer nova;
    private StudioVoice studio;
    private VoiceEffects current;
    private Biquad low, mid, high;
    private float envelope, gain = 1;

    internal void TransferDeepTo(VoiceProcessor fresh)
    {
        if (deep == null || DeepFilter.Failure != null) return;
        deep.ResetForRoute();
        fresh.deep = deep;
        deep = null;
    }

    internal void Prepare(float[] data, VoiceEffects fx)
    {
        if (fx.Noise != NoiseMode.Deep && deep != null) {
            deep.Dispose();
            deep = null;
        }
        if (fx.Noise == NoiseMode.Deep && DeepFilter.Failure == null) {
            try {
                (deep ??= DeepFilter.Acquire()).Process(data);
            }
            catch (Exception ex) {
                DeepFilter.Failure = ex.ToString();
                Array.Clear(data);
                deep?.Dispose();
                deep = null;
            }
        }
        if (fx.Noise != NoiseMode.Neural && neural != null) {
            neural.Dispose();
            neural = null;
        }
        if (fx.Noise == NoiseMode.Neural)
            (neural ??= new RnNoise()).Process(data);

        if (!fx.Dereverb || fx.Noise != current.Noise || fx.Declip != current.Declip) late = null;
        if (fx.Dereverb) (late ??= new LateReverb()).Process(data);

        if (fx.Studio != current.Studio || fx.Noise != current.Noise) {
            nova?.Dispose();
            nova = null;
            studio = null;
            room = null;
        }
        if (fx.Studio == StudioMode.Maximum && NovaRestorer.Failure == null) {
            try { (nova ??= new NovaRestorer()).Process(data); }
            catch (Exception error) {
                NovaRestorer.Failure = error.ToString();
                nova?.Dispose();
                nova = null;
            }
        }
        if (fx.Studio != StudioMode.Off)
            (studio ??= new StudioVoice()).Process(data, fx.Equalizer && fx.Studio != StudioMode.Light);

        if (fx.Equalizer && (!current.Equalizer || current.Bass != fx.Bass ||
            current.Mid != fx.Mid || current.Treble != fx.Treble)) {
            low = new Biquad(160, fx.Bass);
            mid = new Biquad(2200, fx.Mid);
            high = new Biquad(7000, fx.Treble);
        }
        if (fx.Equalizer)
            for (int i = 0; i < data.Length; i++)
                data[i] = high.Tick(mid.Tick(low.Tick(data[i])));
        if (!fx.RoomCorrection) room = null;
        if (!fx.Compressor || fx.RoomCorrection) { envelope = 0; gain = 1; }
        current = fx;
    }

    // Smooth the peak detector sample by sample; compute the gain curve
    // once per millisecond. The existing limiter still catches short spikes.
    internal void Compress(float[] data)
    {
        if (current.RoomCorrection) {
            (room ??= new RoomCorrection()).Process(data, current);
            return;
        }
        if (!current.Compressor) return;
        float threshold = MathF.Pow(10, current.Threshold / 20f);
        float slope = 1f / current.Ratio - 1f;
        float target = gain;
        for (int i = 0; i < data.Length; i++) {
            envelope = Math.Max(MathF.Abs(data[i]), envelope * 0.99980f);
            if (i % 48 == 0)
                target = envelope > threshold ? MathF.Pow(envelope / threshold, slope) : 1;
            gain += (target - gain) * (target < gain ? 0.0052f : 0.00026f);
            data[i] *= gain;
        }
    }

    public void Dispose() { nova?.Dispose(); nova = null; neural?.Dispose(); neural = null; deep?.Dispose(); deep = null; }

    private struct Biquad
    {
        private readonly float b0, b1, b2, a2;
        private float s1, s2;
        internal Biquad(float hz, float db)
        {
            float omega = 2 * MathF.PI * hz / Rate;
            float alpha = MathF.Sin(omega) / 1.6f;
            float a = MathF.Pow(10, db / 40f);
            float inv = 1 / (1 + alpha / a);
            b0 = (1 + alpha * a) * inv;
            b1 = -2 * MathF.Cos(omega) * inv;
            b2 = (1 - alpha * a) * inv;
            a2 = (1 - alpha / a) * inv;
            s1 = s2 = 0;
        }
        internal float Tick(float x)
        {
            float y = b0 * x + s1;
            s1 = b1 * (x - y) + s2;
            s2 = b2 * x - a2 * y;
            return y;
        }
    }
}
