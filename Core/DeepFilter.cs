using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.ML.OnnxRuntime;

namespace ResonanceVoice.Core;

// Stateful DeepFilterNet3 (torchDF, 48 kHz, 512-sample hop). Input and output
// memories alternate so the graph never overwrites its own recurrent state.
internal sealed class DeepFilter : IDisposable
{
    private const int Hop = 512;
    private static string modelPath, statePath;
    private static bool configured, runtimeReady;
    internal static volatile string Failure;

    internal static void ConfigureRuntime(string library)
    {
        if (runtimeReady) return;
        NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly, (name, _, _) =>
            name == "onnxruntime" ? NativeLibrary.Load(library) : IntPtr.Zero);
        runtimeReady = true;
    }

    internal static void Configure(string library, string model, string states)
    {
        if (configured) return;
        ConfigureRuntime(library);
        modelPath = model;
        statePath = states;
        configured = true;
        Failure = null;
    }


    // Hand the first session to the microphone worker without blocking capture on model loading.
    private static DeepFilter ready;
    internal static void Preload() => ready = new DeepFilter();
    internal static DeepFilter Acquire() => System.Threading.Interlocked.Exchange(ref ready, null) ?? new DeepFilter();
    internal static void ReleaseUnused() => System.Threading.Interlocked.Exchange(ref ready, null)?.Dispose();

    private readonly InferenceSession session;
    private readonly RunOptions options;
    private readonly string[] inputs, outputs;
    private OrtValue[] read, write;
    private int offset;
    private readonly float[][] initial = new float[13][];

    internal DeepFilter()
    {
        if (!configured) throw new InvalidOperationException("DeepFilterNet runtime unavailable");
        try {
            using var settings = new SessionOptions {
                IntraOpNumThreads = 1, InterOpNumThreads = 1,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL
            };
            session = new InferenceSession(modelPath, settings);
            options = new RunOptions();
            inputs = session.InputMetadata.Keys.ToArray();
            outputs = inputs.Select(k => k == "input_frame" ? "enhanced_audio_frame" : "new_" + k).ToArray();
            if (inputs[0] != "input_frame" || inputs.Length != 13)
                throw new InvalidDataException("Unexpected DeepFilterNet graph");
            read = new OrtValue[inputs.Length];
            write = new OrtValue[inputs.Length];
            using var archive = ZipFile.OpenRead(statePath);
            for (int i = 0; i < inputs.Length; i++) {
                var shape = session.InputMetadata[inputs[i]].Dimensions.Select(v => (long)v).ToArray();
                int count = checked((int)shape.Aggregate(1L, (x,y) => x*y));
                float[] data = new float[count];
                if (i == 0 && count != Hop) throw new InvalidDataException("Unexpected input size");
                if (i != 0) {
                    // The pinned initial state file contains little-endian float32 NPY v1 arrays.
                    using var file = archive.GetEntry(inputs[i] + ".npy").Open();
                    using var reader = new BinaryReader(file);
                    reader.ReadBytes(8);
                    reader.ReadBytes(reader.ReadUInt16());
                    file.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
                    if (file.ReadByte() != -1) throw new InvalidDataException(inputs[i]);
                }
                // Keep only pristine model constants, never samples from the microphone.
                if (i != 0) initial[i] = (float[])data.Clone();
                read[i] = OrtValue.CreateTensorValueFromMemory(data, shape);
                write[i] = OrtValue.CreateTensorValueFromMemory(new float[count], shape);
            }
        }
        catch {
            Dispose();
            throw;
        }
    }

    // The ONNX graph is stateless; both alternating tensors and the
    // partially filled 512-sample block belong to the previous route.
    internal void ResetForRoute()
    {
        offset = 0;
        read[0].GetTensorMutableDataAsSpan<float>().Clear();
        for (int i = 1; i < read.Length; i++)
            initial[i].AsSpan().CopyTo(read[i].GetTensorMutableDataAsSpan<float>());
        foreach (var output in write)
            output.GetTensorMutableDataAsSpan<float>().Clear();
    }

    internal void Process(float[] samples)
    {
        // Return the previous hop while collecting the next one. Preserve
        // partial hops across all 960-sample Opus frame boundaries.
        for (int start = 0; start < samples.Length;) {
            int n = Math.Min(Hop - offset, samples.Length - start);
            var span = samples.AsSpan(start, n);
            var buffer = read[0].GetTensorMutableDataAsSpan<float>().Slice(offset, n);
            for (int k = 0; k < n; k++) {
                float input = span[k];
                span[k] = buffer[k];
                buffer[k] = input;
            }
            offset += n;
            start += n;
            if (offset == Hop) {
                session.Run(options, inputs, read, outputs, write);
                (read, write) = (write, read);
                offset = 0;
            }
        }
    }

    public void Dispose()
    {
        if (read != null) foreach (var t in read) t?.Dispose();
        if (write != null) foreach (var t in write) t?.Dispose();
        options?.Dispose();
        session?.Dispose();
    }
}
