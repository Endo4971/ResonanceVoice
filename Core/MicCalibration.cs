using System;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

internal enum CalibrationStage { Ready, Loading, Capture, Analyze, Result, TooQuiet, DeviceError, ModelError }
internal enum Audition { Stop, Before, After }

// The UI chooses Mode before publishing Capture. The audio worker owns the
// samples, measurements and preview. Result publishes the finished profile.
internal sealed class MicCalibration
{
    internal const int QuietFrames = 250, TotalFrames = 1000;
    internal volatile CalibrationStage Stage;
    internal volatile int Count, Analyzed, Played;
    internal volatile Audition Request;
    internal StudioMode Mode;
    internal int Background => raw.Background;
    internal int Speech => raw.Speech;
    internal int CleanBackground => processed.Background;
    internal int CleanSpeech => processed.Speech;
    internal int Input, Gate;
    internal VoiceEffects Effects;
    internal bool Overloaded;
    private readonly short[] clip = new short[TotalFrames * Samples];
    private readonly short[] block = new short[Samples];
    private readonly Measurement raw = new(), processed = new();
    private readonly float[] samples = new float[Samples];
    private MicrophoneFilter probe, preview;
    private Audition playing;

    internal MicCalibration(StudioMode mode) =>
        Mode = mode is StudioMode.Maximum or StudioMode.Balanced ? mode : StudioMode.Light;

    internal bool ModelFailed =>
        (Mode != StudioMode.Light && DeepFilter.Failure != null) ||
        (Mode == StudioMode.Maximum && NovaRestorer.Failure != null);

    internal void Capture(short[] pcm)
    {
        if (Stage != CalibrationStage.Capture || Count >= TotalFrames) return;
        int n = Count;
        pcm.CopyTo(clip, n * Samples);
        int run = 0;
        for (int i = 0; i < Samples; i++) {
            samples[i] = pcm[i] / 32768f;
            run = Declipper.AtRail(pcm[i]) ? run + 1 : 0;
            if (run == 2 && n >= QuietFrames) Overloaded = true;
        }
        raw.Add(samples, n);
        Count = n + 1;
        if (Count != TotalFrames) return;
        if (!raw.Summarize()) {
            Stage = CalibrationStage.TooQuiet;
            return;
        }

        // Clipped peaks and room tails must be detected on the original.
        // Measure spectral balance only after the chosen neural processing.
        Effects = VoiceEffects.StudioPreset(Mode) with {
            Declip = Overloaded, Dereverb = raw.Reverberant,
            Bass = 0, Mid = 0, Treble = 0
        };
        if (Mode == StudioMode.Light && RnNoise.LibraryPath == null)
            Effects = Effects with { Noise = NoiseMode.Basic };
        Stage = CalibrationStage.Analyze;
    }

    // Run in bounded batches, after closing the input device. Return to the
    // worker between batches so that cancellation and shutdown stay responsive.
    internal void AnalyzeBatch()
    {
        if (Stage != CalibrationStage.Analyze) return;
        probe ??= new MicrophoneFilter();
        int end = Math.Min(TotalFrames, Analyzed + 8);
        while (Analyzed < end && !ModelFailed) {
            int n = Analyzed;
            Array.Copy(clip, n * Samples, block, 0, Samples);
            var filtered = probe.Prepare(block, Effects.Noise == NoiseMode.Basic, null, n * 20, Effects);
            processed.Add(filtered, n);
            Analyzed = n + 1;
        }
        if (Analyzed < TotalFrames && !ModelFailed) return;
        probe.Dispose();
        probe = null;
        if (ModelFailed) {
            Stage = CalibrationStage.ModelError;
            return;
        }
        if (!processed.Summarize()) {
            Stage = CalibrationStage.TooQuiet;
            return;
        }

        // Keep the calibration from chasing attenuation of speech as noise.
        // The gate operates before gain, on the filtered signal.
        int reference = Math.Max(CleanSpeech, Speech - 6);
        Input = Math.Clamp((int)MathF.Round(100 * MathF.Pow(10, (-20 - reference) / 20f)), 40, 300);
        Gate = Math.Clamp(Math.Min(CleanBackground + 6, CleanSpeech - 18), -65, -32);
        Effects = Effects with {
            Bass = processed.BassHeavy ? -3 : 0,
            Mid = Mode == StudioMode.Light && !processed.Sharp ? 1 : 0,
            Treble = processed.Sharp ? -3 : raw.Sharp ? -1 : 0
        };
        Stage = CalibrationStage.Result;
    }

    private sealed class Measurement
    {
        private readonly float[] levels = new float[TotalFrames];
        private readonly float[] bottom = new float[TotalFrames], top = new float[TotalFrames];
        private float bass, smooth, bright, dc;
        internal int Background, Speech;
        internal bool Reverberant, BassHeavy, Sharp;

        internal void Add(ReadOnlySpan<float> pcm, int n)
        {
            float sum = 0, low = 0, high = 0;
            foreach (float v in pcm) {
                dc += 0.005f * (v - dc);
                float x = v - dc;
                bass += 0.036f * (x - bass);
                smooth += 0.46f * (x - smooth);
                float h = x - smooth;
                bright += 0.46f * (h - bright);
                low += bass * bass;
                high += (h - bright) * (h - bright);
                sum += x * x;
            }
            levels[n] = 10 * MathF.Log10(1e-10f + sum / Samples);
            bottom[n] = low / (sum + 1e-8f);
            top[n] = high / (sum + 1e-8f);
        }

        internal bool Summarize()
        {
            // Discard startup and the transition, including the model delay.
            var silence = levels[25..(QuietFrames - 10)];
            Array.Sort(silence);
            Background = (int)MathF.Round(silence[silence.Length * 3 / 4]);
            var speech = levels[(QuietFrames + 10)..];
            Array.Sort(speech);
            Speech = (int)MathF.Round(speech[speech.Length * 9 / 10]);
            int minimum = Math.Max(-57, Background + 8);
            if (Speech < minimum) return false;

            int active = 0, sharp = 0, fades = 0, tails = 0;
            float low = 0;
            for (int i = QuietFrames; i < TotalFrames; i++) {
                if (levels[i] < minimum) continue;
                active++;
                low += bottom[i];
                if (top[i] > 0.047f) sharp++;
                if (i + 9 >= TotalFrames || levels[i] < Speech - 4 ||
                    levels[i+2] > levels[i] - 7 || levels[i+9] > levels[i] - 16) continue;
                fades++;
                float tail = (levels[i+3] + levels[i+4] + levels[i+5]) / 3;
                if (tail > Background + 5 && tail > levels[i] - 24) tails++;
                i += 8;
            }
            Reverberant = tails >= 2 && tails * 2 >= fades;
            BassHeavy = low > 0.56f * active;
            Sharp = sharp * 12 > active;
            return true;
        }
    }

    internal bool SyncPreview()
    {
        var next = Request;
        if (next == playing) return false;
        preview?.Dispose();
        preview = null;
        if (next == Audition.After) preview = new MicrophoneFilter();
        Played = 0;
        playing = next;
        return true;
    }

    internal bool Render(short[] stereo)
    {
        if (playing == Audition.Stop || Stage != CalibrationStage.Result) return false;
        int frame = QuietFrames + Played;
        if (frame >= TotalFrames + 3) {
            Request = playing = Audition.Stop;
            preview?.Dispose();
            preview = null;
            return false;
        }
        if (frame >= TotalFrames) Array.Clear(block);
        else Array.Copy(clip, frame * Samples, block, 0, Samples);
        if (preview != null && !preview.Process(block, Input, Gate, false,
            Effects.Noise == NoiseMode.Basic, null, frame * 20, Effects)) Array.Clear(block);
        if (preview != null && ModelFailed) {
            Request = Audition.Stop;
            Stage = CalibrationStage.ModelError;
            return false;
        }
        for (int i = 0; i < Samples; i++)
            stereo[i * 2] = stereo[i * 2 + 1] = (short)(block[i] / 2);
        Played++;
        return true;
    }

    internal void Release()
    {
        probe?.Dispose();
        probe = null;
        preview?.Dispose();
        preview = null;
        Array.Clear(samples);
        Array.Clear(block);
        Array.Clear(clip);
    }
}
