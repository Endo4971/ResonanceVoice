using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ResonanceVoice.Core;
using Terraria;
using Terraria.ModLoader;

namespace ResonanceVoice;

internal static class NativeSetup
{
    private static string RuntimeId => RuntimeInformation.ProcessArchitecture switch {
            Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
            Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
            Architecture.Arm64 when OperatingSystem.IsLinux() => "linux-arm64",
            _ => null
        };

    private static string Install(Mod mod, string asset, string prefix, string extension)
    {
        byte[] image = mod.GetFileBytes("Native/" + asset + ".bin");
        string folder = Path.Combine(Main.SavePath, "ResonanceVoice", "native");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, prefix + "-" + Convert.ToHexString(SHA256.HashData(image)) + extension);
        if (!File.Exists(file) || !image.AsSpan().SequenceEqual(File.ReadAllBytes(file))) {
            string temp = file + "." + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(temp, image);
            File.Move(temp, file, true);
        }
        return file;
    }

    private static System.Threading.Tasks.Task loading;
    internal static bool DeepLoading => loading is { IsCompleted: false };
    internal static void Unload()
    {
        vadLoading?.GetAwaiter().GetResult();
        SileroModel.Ready?.Dispose();
        SileroModel.Ready = null;
        loading?.GetAwaiter().GetResult();
        DeepFilter.ReleaseUnused();
        novaLoading?.GetAwaiter().GetResult();
        NovaRestorer.Unload();
    }

    private static System.Threading.Tasks.Task vadLoading;
    internal static void PrepareVad(Mod mod)
    {
        if (vadLoading != null || SileroModel.Failure != null) return;
        try {
            if (RuntimeId == null) throw new PlatformNotSupportedException();
            DeepFilter.ConfigureRuntime(Runtime(mod));
            string path = Install(mod, "SileroVAD", "silero-v6.2.0", ".onnx");
            vadLoading = System.Threading.Tasks.Task.Run(() => {
                try { SileroModel.Ready = new SileroModel(path); }
                catch (Exception error) {
                    SileroModel.Failure = error.Message;
                    mod.Logger.Warn("Silero VAD failed to load", error);
                }
            });
        }
        catch (Exception error) {
            SileroModel.Failure = error.Message;
            mod.Logger.Warn("Silero VAD unavailable", error);
        }
    }

    private static string runtime;
    private static string Runtime(Mod mod) => runtime ??=
        Install(mod, "ort-" + RuntimeId, "ort", OperatingSystem.IsWindows() ? ".dll" : ".so");

    private static System.Threading.Tasks.Task novaLoading;
    internal static bool NovaLoading => novaLoading is { IsCompleted: false };
    internal static void PrepareNova(Mod mod)
    {
        if (novaLoading != null || NovaRestorer.Failure != null) return;
        try {
            if (RuntimeId == null) throw new PlatformNotSupportedException();
            DeepFilter.ConfigureRuntime(Runtime(mod));
            string path = Install(mod, "NovaSR", "novasr", ".onnx");
            novaLoading = System.Threading.Tasks.Task.Run(() => {
                try { NovaRestorer.Load(path); }
                catch (Exception error) {
                    NovaRestorer.Failure = error.Message;
                    mod.Logger.Warn("NovaSR failed to load", error);
                }
            });
        }
        catch (Exception error) {
            NovaRestorer.Failure = error.Message;
            mod.Logger.Warn("NovaSR unavailable", error);
        }
    }

    private static bool deepPrepared;
    internal static void PrepareDeep(Mod mod)
    {
        if (deepPrepared) return;
        deepPrepared = true;
        try {
            if (RuntimeId == null) throw new PlatformNotSupportedException();
            DeepFilter.Configure(
                Runtime(mod),
                Install(mod, "DeepFilterNet3", "dfn3", ".onnx"),
                Install(mod, "States", "dfn3", ".npz"));
            loading = System.Threading.Tasks.Task.Run(() => {
                try { DeepFilter.Preload(); }
                catch (Exception error) {
                    DeepFilter.Failure = error.Message;
                    mod.Logger.Warn("DeepFilterNet failed to load", error);
                }
            });
        }
        catch (Exception error) {
            DeepFilter.Failure = error.Message;
            mod.Logger.Warn("DeepFilterNet unavailable", error);
        }
    }

    internal static void Prepare(Mod mod)
    {
        RnNoise.LibraryPath = null;
        if (RuntimeId == null) return;
        try {
            RnNoise.LibraryPath = Install(mod, RuntimeId, "rnnoise", OperatingSystem.IsWindows() ? ".dll" : ".so");
            using var probe = new RnNoise();
        }
        catch (Exception error) {
            RnNoise.LibraryPath = null;
            mod.Logger.Warn("RNNoise unavailable. Using built-in noise suppression.", error);
        }
    }
}
