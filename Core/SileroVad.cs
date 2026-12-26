using System;
using Microsoft.ML.OnnxRuntime;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Core;

// One inference session per client. Only the audio worker calls Score.
// Each speaker owns the recurrent state, input history and gate timing.
internal sealed class SileroModel : IDisposable
{
    private readonly InferenceSession session;
    private readonly RunOptions options;
    private readonly string[] inputs = { "input", "state", "sr" }, outputs = { "output", "stateN" };
    private readonly OrtValue[] read = new OrtValue[3], write = new OrtValue[2];
    internal static volatile SileroModel Ready;
    internal static volatile string Failure;

    internal SileroModel(string path)
    {
        try {
            using var settings = new SessionOptions {
                IntraOpNumThreads = 1, InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
            };
            session = new InferenceSession(path, settings);
            options = new RunOptions();
            read[0] = OrtValue.CreateTensorValueFromMemory(new float[576], new long[]{1,576});
            read[1] = OrtValue.CreateTensorValueFromMemory(new float[256], new long[]{2,1,128});
            read[2] = OrtValue.CreateTensorValueFromMemory(new long[]{16000}, Array.Empty<long>());
            write[0] = OrtValue.CreateTensorValueFromMemory(new float[1], new long[]{1,1});
            write[1] = OrtValue.CreateTensorValueFromMemory(new float[256], new long[]{2,1,128});
            Score(new float[576], new float[256]);
        }
        catch { Dispose(); throw; }
    }

    internal float Score(float[] input, float[] state)
    {
        input.AsSpan().CopyTo(read[0].GetTensorMutableDataAsSpan<float>());
        state.AsSpan().CopyTo(read[1].GetTensorMutableDataAsSpan<float>());
        session.Run(options, inputs, read, outputs, write);
        write[1].GetTensorDataAsSpan<float>().CopyTo(state);
        float score = write[0].GetTensorDataAsSpan<float>()[0];
        if (!float.IsFinite(score)) throw new InvalidOperationException("Silero VAD score");
        return score;
    }

    public void Dispose()
    {
        foreach (var t in read) t?.Dispose();
        foreach (var t in write) t?.Dispose();
        options?.Dispose();
        session?.Dispose();
    }
}

internal sealed class SileroVad
{
    private readonly float[] input = new float[576], state = new float[256];
    private int offset = 64, hold;
    private bool candidate;
    internal bool Speech { get; private set; }
    internal bool Open => hold > 0;
    // A single probable window can admit the onset softly. Only confirmed
    // speech earns the 280 ms hold, triggers indicators or ducks game sound.
    internal float GateGain => Open ? 1f : candidate ? 0.8f : 0f;

    internal void Analyze(SileroModel model, short[] pcm)
    {
        Speech = false;
        if (hold > 0) hold--;
        // Only downsample the analysis copy. 960 samples at 48 kHz give
        // 320 samples at 16 kHz. Preserve partial windows between packets.
        for (int i = 0; i < Samples; i += 3) {
            input[offset++] = (pcm[i] + pcm[i+1] + pcm[i+2]) / 98304f;
            if (offset < input.Length) continue;
            float probability = model.Score(input, state);
            Array.Copy(input, 512, input, 0, 64);
            offset = 64;
            Speech = probability >= (hold > 0 ? 0.35f : 0.55f) && (hold > 0 || candidate || probability >= 0.9f);
            candidate = probability >= 0.55f;
            if (Speech) hold = 14;
        }
    }
}
