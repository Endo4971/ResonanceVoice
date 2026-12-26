using System;
using Microsoft.ML.OnnxRuntime;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// NovaSR is stateless. Share only the graph. All audio/history belongs to one
// capture route and is discarded when the mic is muted or the route changes.
internal sealed class NovaRestorer : IDisposable
{
    private const int Radius = 36, Context = 240;
    internal const int Delay = Context + Radius;
    private const int InputCount = (Samples + 2 * Context) / 3;
    // The pinned ONNX export returns 3*N-4. Discard both edges, using the
    // surrounding 5 ms of speech on each side as convolution context.
    private const int OutputCount = 3 * InputCount - 4;
    private static readonly float[] AntiAlias = LowPass(7200), Split = LowPass(8600);
    private static readonly string[] Inputs = { "audio_16k" }, Outputs = { "audio_48k" };
    private static InferenceSession session;
    internal static volatile string Failure;

    internal static void Load(string path)
    {
        using var settings = new SessionOptions {
            IntraOpNumThreads = 1, InterOpNumThreads = 1,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
        };
        session = new InferenceSession(path, settings);
        using var warm = new NovaRestorer();
        warm.Process(new float[Samples]);
    }

    internal static void Unload()
    {
        session?.Dispose();
        session = null;
    }

    private readonly float[] original = new float[Samples + 2 * Delay];
    private readonly float[] input = new float[InputCount], output = new float[OutputCount];
    private readonly float[] detail = new float[Samples];
    private readonly RunOptions options = new();
    private readonly OrtValue[] src = new OrtValue[1], dst = new OrtValue[1];
    private float mix;

    internal NovaRestorer()
    {
        try {
            src[0] = OrtValue.CreateTensorValueFromMemory(input, new long[] { 1, 1, InputCount });
            dst[0] = OrtValue.CreateTensorValueFromMemory(output, new long[] { 1, 1, OutputCount });
        }
        catch { Dispose(); throw; }
    }

    internal void Process(float[] data)
    {
        Array.Copy(original, Samples, original, 0, 2 * Delay);
        data.CopyTo(original, 2 * Delay);
        for (int i = 0; i < InputCount; i++)
            input[i] = Math.Clamp(Filter(original, 3 * i + Radius, AntiAlias), -1, 1);
        session.Run(options, Inputs, src, Outputs, dst);

        // Never replace the 48 kHz recording. Mix only the predicted top
        // octave where it is missing. Keep the dry signal at unity gain.
        const int chunk = Samples / 4;
        for (int start = 0; start < Samples; start += chunk) {
            float power = 0, present = 0, predicted = 0;
            for (int i = start; i < start + chunk; i++) {
                float dry = original[Delay + i];
                float high = dry - Filter(original, Delay + i, Split);
                float extra = output[Context + i] - Filter(output, Context + i, Split);
                power += dry * dry;
                present += high * high;
                predicted += extra * extra;
                detail[i] = extra;
            }
            if (!float.IsFinite(predicted)) throw new ArithmeticException("Invalid NovaSR output");
            // Cap added energy, including on sibilants. Suppress possible
            // model noise in pauses. Ramp gain at the original sample rate.
            float missing = Math.Clamp(1 - MathF.Sqrt(present / (predicted + 1e-12f)), 0, 1);
            float speech = Math.Clamp((MathF.Sqrt(power / chunk) - 0.001f) * 200, 0, 1);
            float limit = 0.08f * MathF.Sqrt(power / (predicted + 1e-12f));
            float target = Math.Min(0.65f * missing * speech, limit);
            float step = (target - mix) / chunk;
            for (int i = start; i < start + chunk; i++)
                data[i] = original[Delay + i] + detail[i] * (mix += step);
            mix = target;
        }
    }

    private static float[] LowPass(int hz)
    {
        // One half of a symmetric, unity-DC, Blackman-windowed sinc.
        float[] taps = new float[Radius + 1];
        float sum = taps[0] = 2f * hz / Rate;
        for (int k = 1; k <= Radius; k++) {
            float a = MathF.PI * k / Radius;
            float window = 0.42f + 0.5f * MathF.Cos(a) + 0.08f * MathF.Cos(2 * a);
            taps[k] = window * MathF.Sin(MathF.PI * taps[0] * k) / (MathF.PI * k);
            sum += 2 * taps[k];
        }
        for (int k = 0; k <= Radius; k++) taps[k] /= sum;
        return taps;
    }

    private static float Filter(float[] data, int center, float[] taps)
    {
        float sum = data[center] * taps[0];
        for (int k = 1; k <= Radius; k++)
            sum += taps[k] * (data[center - k] + data[center + k]);
        return sum;
    }

    public void Dispose()
    {
        src[0]?.Dispose();
        dst[0]?.Dispose();
        options.Dispose();
    }
}
