using System;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using ResonanceVoice.Core;
using Terraria;
using Terraria.Audio;

namespace ResonanceVoice;

public sealed partial class VoiceSystem
{
    private SpeechMix mix = new();

    private void HookGameAudio()
    {
        IL_Main.UpdateAudio += ScaleTracks;
        IL_ActiveSound.Update += ScaleActiveSounds;
        IL_LegacySoundPlayer.PlaySound += ScaleLegacySounds;
    }

    // Change only values on the evaluation stack. Saved settings, menu sliders
    // and checks deciding whether a track should keep playing stay untouched.
    private static void Scale(ILContext il, string field, Func<float, float> apply, bool requireMultiply = false)
    {
        var c = new ILCursor(il);
        while (c.TryGotoNext(MoveType.After, i => i.MatchLdsfld<Main>(field) &&
            (!requireMultiply || i.Next?.OpCode == OpCodes.Mul)))
            c.EmitDelegate(apply);
    }

    private void ScaleTracks(ILContext il)
    {
        Scale(il, nameof(Main.musicVolume), v => v * mix.Music, true);
        Scale(il, nameof(Main.ambientVolume), v => v * mix.Ambient);
    }

    private void ScaleActiveSounds(ILContext il)
    {
        Scale(il, nameof(Main.musicVolume), v => v * mix.Music);
        Scale(il, nameof(Main.soundVolume), v => v * mix.Effects);
        Scale(il, nameof(Main.ambientVolume), v => v * mix.Ambient);
    }

    private void ScaleLegacySounds(ILContext il)
    {
        Scale(il, nameof(Main.soundVolume), v => v * mix.Effects, true);
        Scale(il, nameof(Main.ambientVolume), v => v * mix.Ambient);
    }
}
