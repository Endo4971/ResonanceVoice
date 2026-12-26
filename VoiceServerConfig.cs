using System.ComponentModel;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using ResonanceVoice.Core;
using Terraria;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice;

public sealed class VoiceServerConfig : ModConfig
{
    public static VoiceServerConfig Instance;
    public override ConfigScope Mode => ConfigScope.ServerSide;

    [DefaultValue(false)]
    public bool AllowHighBitrate;

    [DefaultValue(true)]
    public bool AllowRadio = true;

    [DefaultValue(true)]
    public bool AllowGhostVoice = true;

    [DefaultValue(true)]
    public bool RequireRadioHold = true;

    [DefaultValue(false)]
    public bool AutoDisableRadio;

    [DefaultValue(60)]
    [Range(5, 3600)]
    public int RadioIdleSeconds = 60;

    internal int RadioTimeoutMs => AllowRadio && AutoDisableRadio
        ? System.Math.Clamp(RadioIdleSeconds, 5, 3600) * 1000 : 0;

    [DefaultValue(true)]
    public bool AllowBroadcast = true;

    [DefaultValue(true)]
    public bool StormInterference = true;

    [DefaultValue(100), Range(0, 200), Slider, Increment(5)]
    public int StormStrength = 100;

    [DefaultValue(true)]
    public bool UnderwaterVoice = true;

    [DefaultValue(100), Range(0, 200), Slider, Increment(5)]
    public int UnderwaterVoiceStrength = 100;

    [DefaultValue(100), Range(0, 200), Slider, Increment(5)]
    public int BubbleVolume = 100;

    // Apply the old combined slider after tML populates missing fields with defaults.
    [JsonProperty("UnderwaterStrength")]
    private int? LegacyWaterStrength { get; set; }

    [OnDeserialized]
    private void MigrateWaterStrength(StreamingContext context)
    {
        if (LegacyWaterStrength is int old) {
            UnderwaterVoiceStrength = BubbleVolume = System.Math.Clamp(old, 0, 200);
            LegacyWaterStrength = null;
        }
    }

    [DefaultValue(true)]
    public bool CaveEcho = true;

    [DefaultValue(100), Range(0, 200), Slider, Increment(5)]
    public int CaveEchoStrength = 100;

    [DefaultValue(true)]
    public bool MonstersHearPlayers = true;

    [DefaultValue(true)]
    public bool LowHealthHallucinations = true;

    private static float Level(bool enabled, int percent) =>
        enabled ? System.Math.Clamp(percent, 0, 200) / 100f : 0f;

    internal float StormLevel => Level(StormInterference, StormStrength);
    internal float BubbleLevel => Level(UnderwaterVoice, BubbleVolume);
    internal float SceneLevel(VoiceScene scene) => scene switch {
        VoiceScene.Water => Level(UnderwaterVoice, UnderwaterVoiceStrength),
        VoiceScene.Cave => Level(CaveEcho, CaveEchoStrength),
        VoiceScene.Whisper => 1f,
        _ => 0f
    };

    // Wire route 0 is proximity speech. Display channel 0000 uses Broadcast.
    internal bool AllowsRoute(int route) => route == Nearby ||
        (AllowRadio && (route is > Nearby and <= MaxChannel || (route == Broadcast && AllowBroadcast)));

    // Unrestricted Opus uses constrained VBR. Under the server limit, even
    // a transient must fit into the 128 kbps budget for one 20 ms frame.
    internal int FrameLimit => AllowHighBitrate ? MaxBytes : StandardFrameBytes;

    public override bool AcceptClientChanges(ModConfig pendingConfig, int whoAmI, ref NetworkText message)
    {
        if ((uint)whoAmI < Main.maxPlayers && NetMessage.DoesPlayerSlotCountAsAHost(whoAmI))
            return true;
        message = NetworkText.FromKey("Mods.ResonanceVoice.HostOnly");
        return false;
    }

    public override void OnChanged()
    {
        if (!AllowRadio)
            ((ResonanceVoice)Mod).ClearRadioState();
        else if (!RequireRadioHold && Main.netMode == Terraria.ID.NetmodeID.Server)
            ((ResonanceVoice)Mod).ClearRadioHolds();
        if (Main.dedServ || Main.gameMenu) return;
        var voice = ModContent.GetInstance<VoiceSystem>();
        if (!AllowBroadcast) voice?.DisableBroadcast();
        if (!AllowRadio) voice?.DisableRadio();
    }
}
