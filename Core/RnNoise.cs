using System;
using System.Runtime.InteropServices;

namespace ResonanceVoice.Core;

// One state per capture stream. RNNoise accepts 480 mono float samples in
// signed 16-bit units; Opus frames here contain two such blocks.
internal sealed class RnNoise : IDisposable
{
    internal static string LibraryPath;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Create(IntPtr model);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void Destroy(IntPtr state);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FrameSize();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate float Run(IntPtr state, IntPtr output, IntPtr input);

    private IntPtr library, state;
    private readonly Destroy destroy;
    private readonly Run run;
    private const int Block = 480;
    private readonly float[] buffer = GC.AllocateArray<float>(Block, pinned: true);
    private readonly IntPtr address;

    private T Export<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));

    internal RnNoise()
    {
        if (LibraryPath == null) throw new PlatformNotSupportedException("RNNoise");
        library = NativeLibrary.Load(LibraryPath);
        try {
            if (Export<FrameSize>("rnnoise_get_frame_size")() != Block)
                throw new InvalidOperationException("Unexpected RNNoise frame size");
            destroy = Export<Destroy>("rnnoise_destroy");
            run = Export<Run>("rnnoise_process_frame");
            address = Marshal.UnsafeAddrOfPinnedArrayElement(buffer, 0);
            state = Export<Create>("rnnoise_create")(IntPtr.Zero);
            if (state == IntPtr.Zero) throw new InvalidOperationException("RNNoise initialization failed");
        }
        catch {
            Dispose();
            throw;
        }
    }

    internal void Process(float[] pcm)
    {
        for (int start = 0; start < pcm.Length; start += Block) {
            for (int i = 0; i < Block; i++) buffer[i] = pcm[start + i] * 32768f;
            run(state, address, address);
            for (int i = 0; i < Block; i++) pcm[start + i] = buffer[i] / 32768f;
        }
        GC.KeepAlive(buffer);
    }

    public void Dispose()
    {
        if (state != IntPtr.Zero) destroy(state);
        state = IntPtr.Zero;
        if (library != IntPtr.Zero) NativeLibrary.Free(library);
        library = IntPtr.Zero;
    }
}
