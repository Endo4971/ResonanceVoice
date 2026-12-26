using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using static SDL2.SDL;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice.Audio;

// Use the SDL2 already provided by tModLoader's FNA. No extra native DLLs.
// All calls for a device are made on the audio worker and use SDL queues.
internal sealed class Device : IDisposable
{
    private readonly bool capture;
    private readonly IntPtr pointer;
    private readonly uint frameBytes;
    private uint handle;
    public readonly short[] Pcm;
    public bool IsOpen => handle != 0;
    public uint Pending => handle == 0 ? 0 : SDL_GetQueuedAudioSize(handle);
    public bool CanRead => Pending >= frameBytes;
    public bool NeedsOutput => Pending < frameBytes * 3 / 2;

    public Device(bool capture)
    {
        this.capture = capture;
        Pcm = GC.AllocateArray<short>(capture ? Samples : Samples * 2, pinned: true);
        pointer = Marshal.UnsafeAddrOfPinnedArrayElement(Pcm, 0);
        frameBytes = (uint)Pcm.Length * 2;
    }

    public static string[] Names(bool capture)
    {
        int flag = capture ? 1 : 0;
        var names = new List<string> { "" };
        int count = SDL_GetNumAudioDevices(flag);
        for (int i = 0; i < count; i++) {
            string name = SDL_GetAudioDeviceName(i, flag);
            if (!string.IsNullOrWhiteSpace(name))
                names.Add(name);
        }
        return names.ToArray();
    }

    public void Open(string name)
    {
        if (handle != 0) {
            if (SDL_GetAudioDeviceStatus(handle) == SDL_AudioStatus.SDL_AUDIO_STOPPED)
                throw new InvalidOperationException("Audio device disconnected");
            return;
        }

        var spec = new SDL_AudioSpec {
            freq = Rate, format = AUDIO_S16SYS,
            channels = (byte)(capture ? 1 : 2), samples = 512
        };
        int flag = capture ? 1 : 0;
        handle = string.IsNullOrEmpty(name)
            ? SDL_OpenAudioDevice(IntPtr.Zero, flag, ref spec, out _, 0)
            : SDL_OpenAudioDevice(name, flag, ref spec, out _, 0);
        if (handle == 0)
            throw new InvalidOperationException(SDL_GetError());
        SDL_PauseAudioDevice(handle, 0);
    }

    public bool Read()
    {
        if (Pending > 5 * frameBytes) {
            Clear();
            return false;
        }
        return CanRead && SDL_DequeueAudio(handle, pointer, frameBytes) == frameBytes;
    }

    public void Write()
    {
        if (SDL_QueueAudio(handle, pointer, frameBytes) != 0)
            throw new InvalidOperationException(SDL_GetError());
    }

    public void Clear()
    {
        if (handle != 0)
            SDL_ClearQueuedAudio(handle);
    }

    public void Dispose()
    {
        if (handle != 0)
            SDL_CloseAudioDevice(handle);
        handle = 0;
    }
}
