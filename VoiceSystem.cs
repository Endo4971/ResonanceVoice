using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria.DataStructures;
using Terraria.GameContent;
using ResonanceVoice.Audio;
using ResonanceVoice.Core;
using Terraria;
using Terraria.Audio;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice;

public sealed class VoicePlayer : ModPlayer
{
    private int breathBeforeUpdate;
    internal bool Silenced, ShowMuzzle;
    internal bool MouthCovered => Silenced || ShowMuzzle;

    public override void ResetEffects() => Silenced = ShowMuzzle = false;

    public override void PreUpdate()
    {
        if (Player.whoAmI == Main.myPlayer)
            breathBeforeUpdate = Player.breath;
    }

    // CheckDrowning clears the timer when breathing, but also on the tick
    // that consumes air. Exclude that tick and the empty-air damage cycle.
    internal byte UnderwaterAir =>
        Player.breathCD == 0 && Player.breath > 0 && Player.breath >= breathBeforeUpdate
            ? Wire.NoBubbles : Wire.AirDeficit(Player.breath, Player.breathMax);

    public override void OnEnterWorld() => ModContent.GetInstance<VoiceSystem>().Enter();

    public override void ProcessTriggers(TriggersSet triggersSet) =>
        ModContent.GetInstance<VoiceSystem>().HandleKeys();

    public override void Kill(double damage, int hitDirection, bool pvp, PlayerDeathReason damageSource)
    {
        ModContent.GetInstance<MonsterHearing>().Forget(Player.whoAmI);
        if (Main.netMode == NetmodeID.Server)
            ((ResonanceVoice)Mod).StopTransmission(Player.whoAmI);
        else
            ModContent.GetInstance<VoiceSystem>().StopSpeaker(Player.whoAmI);
    }

    public override void PlayerDisconnect()
    {
        ModContent.GetInstance<MonsterHearing>().Forget(Player.whoAmI);
        ((ResonanceVoice)Mod).Forget(Player.whoAmI);
        var voice = ModContent.GetInstance<VoiceSystem>();
        voice.ClearBadge(Player.whoAmI);
        voice.mouths[Player.whoAmI] = default;
    }
}

public sealed class RadioCommand : ModCommand
{
    public override CommandType Type => CommandType.Chat;
    public override string Command => "radio";
    public override string Usage => VoiceServerConfig.Instance.AllowBroadcast
        ? Language.GetTextValue("Mods.ResonanceVoice.Commands.Radio.Usage") : "/radio [1-9999]";
    public override string Description => Language.GetTextValue("Mods.ResonanceVoice.Commands.Radio.Description");

    public override void Action(CommandCaller caller, string input, string[] args)
    {
        var system = ModContent.GetInstance<VoiceSystem>();
        if (args.Length == 0)
            system.TogglePanel();
        else if (!VoiceServerConfig.Instance.AllowRadio)
            caller.Reply(VoiceSystem.RadioDisabledMessage, Color.Orange);
        else if (args.Length == 1 && ParseChannel(args[0]) is int channel && channel >= 0) {
            if (system.SetChannel(channel))
                caller.Reply(VoiceSystem.Text("ChannelReply") + " " + channel.ToString("D4"), Color.Aquamarine);
            else if (channel == 0)
                caller.Reply(VoiceSystem.BroadcastDisabledMessage, Color.Orange);
        }
        else
            caller.Reply(Usage, Color.Orange);
    }
}

public sealed partial class VoiceSystem : ModSystem
{
    private ResonanceVoice Plugin => (ResonanceVoice)Mod;
    private Preferences prefs;
    internal bool AnimateMouth => prefs?.AnimateMouth == true;
    internal float BoxWaveOpacity => prefs?.ShowBoxWaves == true ? (100 - prefs.BoxWaveTransparency) / 100f : 0f;
    internal float WaveOpacity => prefs?.ShowWaves == true ? (100 - prefs.WaveTransparency) / 100f : 0f;
    internal bool FilterActivity => (prefs?.DetectSpeech == true || prefs?.MuteNoise == true) && SileroModel.Failure == null;
    private readonly Dictionary<int, SpeechMouth> boxWaves = new();
    private long boxDrawUntil;
    internal void PulseBoxes(int route, long now)
    {
        boxWaves.TryGetValue(route, out var wave);
        wave.Hear(1, now, true);
        boxWaves[route] = wave;
        boxDrawUntil = now + 600;
    }

    internal int BoxWave(ReceiverEntity box, long now)
    {
        int route = RadioRoute(box.Channel);
        if (!box.Matches(route)) return -1;
        if (boxWaves.TryGetValue(route, out var wave) && wave.Wave(now) >= 0)
            return wave.Wave(now);
        return Rules.AllowBroadcast && boxWaves.TryGetValue(Broadcast, out wave) ? wave.Wave(now) : -1;
    }

    // Keep IDs, not entity references. A sync can replace an entity with the
    // same ID. Padding lets the camera pan without rescanning on every frame.
    private readonly List<int> waveReceivers = new();
    private Rectangle waveArea;
    private volatile bool waveIndexDirty = true;

    internal void InvalidateWaveIndex() => waveIndexDirty = true;

    private void ClearBoxWaves()
    {
        boxWaves.Clear();
        boxDrawUntil = 0;
        waveReceivers.Clear();
        waveIndexDirty = true;
    }

    private static Rectangle WaveView() => new((int)Main.screenPosition.X - 64,
        (int)Main.screenPosition.Y - 64, Main.screenWidth + 128, Main.screenHeight + 128);

    private List<int> WaveReceivers()
    {
        // First use, a newly synchronized radio, teleport or window resize.
        // Normal refreshes share the existing microphone scan every ten ticks.
        if (waveIndexDirty || !waveArea.Contains(WaveView()))
            ScanDevices(false);
        return waveReceivers;
    }

    private bool TryBoxWave(int id, long now, out ReceiverEntity box, out Vector2 center, out int active)
    {
        box = null;
        center = default;
        active = -1;
        if (!TileEntity.ByID.TryGetValue(id, out var entity) ||
            entity is not ReceiverEntity device || device.IsMicrophone) return false;
        center = device.Center - Main.screenPosition;
        if (center.X < -64 || center.X > Main.screenWidth + 64 ||
            center.Y < -64 || center.Y > Main.screenHeight + 64) return false;
        active = BoxWave(device, now);
        if (active < 0 || !device.IsTileValidForEntity(device.Position.X, device.Position.Y) ||
            Main.tile[device.Position.X, device.Position.Y].IsTileInvisible) return false;
        box = device;
        return true;
    }

    // Draw over the completed world, independently of cached tile sections.
    public override void PostDrawTiles()
    {
        long now = Environment.TickCount64;
        float opacity = BoxWaveOpacity;
        if (Main.gameMenu || opacity <= 0 || now >= boxDrawUntil || !Rules.AllowRadio) return;
        var batch = Main.spriteBatch;
        bool started = false;
        try {
            foreach (int id in WaveReceivers()) {
                if (!TryBoxWave(id, now, out var box, out var center, out int active)) continue;
                if (!started) {
                    batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
                        DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
                    started = true;
                }
                for (int side = -1; side <= 1; side += 2)
                    if (box.WaveSideClear(side))
                        DrawBoxWave(batch, (int)center.X, (int)center.Y + 5, side, active, opacity);
            }
        }
        finally { if (started) batch.End(); }
    }

    private static void DrawBoxWave(SpriteBatch batch, int centerX, int mid, int side, int active, float opacity)
    {
        var pixel = TextureAssets.MagicPixel.Value;
        for (int arc = 0; arc < 3; arc++) {
            int x = centerX - 1 + side * (20 + 4 * arc), half = arc + 2;
            Color ink = Color.White * (opacity * (arc == active ? 1f : 0.43f));
            Color edge = new Color(12, 12, 12) * (opacity * 0.8f);
            void Strip(int px, int py, int height)
            {
                batch.Draw(pixel, new Rectangle(px - 1, py, 1, height), edge);
                batch.Draw(pixel, new Rectangle(px, py, 2, height), ink);
                batch.Draw(pixel, new Rectangle(px + 2, py, 1, height), edge);
            }
            Strip(x, mid - half, half * 2);
            for (int k = 1; k <= arc + 1; k++) {
                Strip(x - side * k, mid - half - k - 1, k == 1 ? 2 : 1);
                Strip(x - side * k, mid + half + (k == 1 ? 0 : k), k == 1 ? 2 : 1);
            }
        }
    }

    private VoiceEngine audio;
    private bool panel, testing, radioOn;
    private enum ResetScope { None, Section, All }
    private ResetScope pendingReset;
    private long saveAt, nextTune, toastUntil;
    private long nextStatus;
    private VoiceStatus? lastStatus;
    private int lastSelected, lastReceiver = -1, route = Off, revision;
    private string toast, lastDeviceError;
    internal readonly SpeechMouth[] mouths = new SpeechMouth[Main.maxPlayers];
    private readonly long[] activity = new long[Main.maxPlayers];
    private readonly int[] heardOn = new int[Main.maxPlayers];


    private static VoiceServerConfig Rules => VoiceServerConfig.Instance;
    internal static string RadioDisabledMessage => Text("RadioDisabled");
    internal static string BroadcastDisabledMessage => Text("BroadcastDisabled");
    private bool broadcastSuspended;
    private int CurrentChannel => prefs.Channel == 0 && (broadcastSuspended || !Rules.AllowBroadcast) ? 1 : prefs.Channel;
    private int Receiver => Rules.AllowRadio && prefs.Listening ? RadioRoute(CurrentChannel) : 0;
    internal readonly AdaptiveBitrate Link = new();
    private int Bitrate => EffectiveBitrate(prefs.Bitrate == AutoBitrate ? Link.RateKbps : prefs.Bitrate,
        Rules.AllowHighBitrate);
    private static bool Multiplayer => Main.netMode == NetmodeID.MultiplayerClient;
    private static bool Focused => Main.hasFocus && !Main.gameMenu && !Main.ingameOptionsWindow;
    private static bool Typing => Main.drawingPlayerChat || Main.editSign || Main.editChest ||
                                  Main.blockInput || PlayerInput.WritingText;
    private const string UiPrefix = "Mods.ResonanceVoice.UI.";
    internal static string Text(string key) => Language.GetTextValue(UiPrefix + key);
    private static string Text(string key, params object[] args) =>
        Language.GetTextValue(UiPrefix + key, args);

    public override void Load()
    {
        if (!Main.dedServ) {
            StormRadio.Load(Mod.GetFileBytes("Audio/RadioStatic.bin"));
            HookTeamNames();
            On_Main.DrawPlayerChat += OffsetChat;
            Main.instance.Deactivated += CancelAlt;
            HookGameAudio();
        }
    }

    internal void Enter()
    {
        if (Main.dedServ || audio != null)
            return;
        Link.Reset();
        prefs = Preferences.Read(Plugin);
        guide = GuidePage.None;
        panel = !prefs.VoiceConsent;
        wasDown = true;
        broadcastSuspended = false;
        NativeSetup.Prepare(Plugin);
        audio = new VoiceEngine();
        lastReceiver = -1;
        lastStatus = null;
        page = 0;
        if (Multiplayer) {
            string key = Key(Plugin.Panel);
            Notify(Text("Panel") + "   " + (key == "-" ? "/radio" : key));
        }
        if (!Rules.AllowBroadcast) DisableBroadcast();
    }

    private void Leave()
    {
        if (portraits != null) {
            Main.QueueMainThreadAction(portraits.Release);
            portraits = null;
        }
        ClearBoxWaves();
        pickupNotice = null;
        Link.Reset();
        ((ResonanceVoice)Mod).ResetListeners();
        if (audio == null)
            return;
        calibration = null;
        audio.Dispose();
        audio = null;
        if (saveAt != 0)
            prefs.Save(Plugin);
        saveAt = toastUntil = nextTune = 0;
        tuningBox = null;
        channelInput = null;
        panel = testing = radioOn = false;
        guide = GuidePage.None;
        panelHold = holdMode = waitForRelease = false;
        consumeChannelEnter = false;
        radioAlt.Cancel();
        headsetAlt.Cancel();
        nextHoldRefresh = 0;
        heldChannel = Off;
        radioReleasedAt = null;
        pendingReset = ResetScope.None;
        Array.Clear(badges);
        Array.Clear(labelVisibleUntil);
        teamLabels.Clear();
        route = Off;
        mix = new();
        drag = null;
        Array.Clear(activity);
        Array.Clear(mouths);
    }

    private string pickupNotice;
    private readonly HashSet<int> pickupChannels = new();

    private void CheckMicrophones()
    {
        pickupNotice = null;
        if (!Rules.AllowRadio) return;
        bool listen = !Main.LocalPlayer.DeadOrGhost && !Silencer.Active(Main.LocalPlayer);
        if (listen || Environment.TickCount64 < boxDrawUntil) ScanDevices(listen);
    }

    private void ScanDevices(bool checkPickup)
    {
        waveIndexDirty = false;
        waveReceivers.Clear();
        waveArea = WaveView();
        waveArea.Inflate(256, 256);
        if (checkPickup) pickupChannels.Clear();
        int first = int.MaxValue;
        foreach (var pair in TileEntity.ByID) {
            if (pair.Value is not ReceiverEntity device) continue;
            if (!device.IsMicrophone) {
                var center = device.Center;
                if (waveArea.Contains((int)center.X, (int)center.Y))
                    waveReceivers.Add(pair.Key);
                continue;
            }
            if (!checkPickup || !device.PicksUp(Main.LocalPlayer.Center)) continue;
            pickupChannels.Add(device.Channel);
            first = Math.Min(first, device.Channel);
        }
        if (checkPickup && pickupChannels.Count > 0)
            pickupNotice = ModContent.GetInstance<RadioMicrophone>().DisplayName.Value + "  >  " +
                first.ToString("D4") + (pickupChannels.Count > 1 ? "  +" + (pickupChannels.Count - 1) : "");
    }

    public override void PostUpdateEverything()
    {
        if (Main.netMode == NetmodeID.Server) {
            if (Main.GameUpdateCount % 10 == 0) Plugin.RefreshBoxes();
            Plugin.UpdateAudience(Environment.TickCount64);
        }
        else if (Multiplayer && !Main.gameMenu && Main.GameUpdateCount % 10 == 0) CheckMicrophones();
    }

    public override void OnWorldUnload() => Leave();
    public override void Unload()
    {
        if (!Main.dedServ) {
            On_Main.DrawPlayerChat -= OffsetChat;
            Main.instance.Deactivated -= CancelAlt;
        }
        Leave();
        NativeSetup.Unload();
    }

    private void Notify(string message)
    {
        toast = message;
        toastUntil = Environment.TickCount64 + 2200;
    }

    private void Changed() => saveAt = Environment.TickCount64 + 500;

    private bool RestoreSection(int section)
    {
        var updated = prefs.WithSectionDefaults(section);
        if (!updated.Save(Plugin))
            return false;

        prefs = updated;
        saveAt = 0;
        drag = channelInput = null;
        if (section == 0) {
            radioOn = false;
            Array.Clear(badges);
            lastStatus = null;
            lastReceiver = -1;
            nextStatus = nextTune = 0;
        }
        if (section == 2)
            playerPage = 0;
        if (section is 0 or 1 or 2)
            revision++;
        return true;
    }

    private bool RestoreDefaults()
    {
        var defaults = new Preferences { VoiceConsent = prefs.VoiceConsent };
        if (!defaults.Save(Plugin))
            return false;

        prefs = defaults;
        saveAt = nextStatus = nextTune = 0;
        lastStatus = null;
        lastReceiver = -1;
        playerPage = 0;
        testing = radioOn = false;
        drag = channelInput = null;
        route = Off;
        revision++;
        mix = new();
        Array.Clear(badges);
        Array.Clear(activity);
        Array.Clear(mouths);
        return true;
    }

    internal void TogglePanel()
    {
        if (audio == null)
            return;
        if (tuningBox != null) {
            FinishChannel(false);
            return;
        }
        channelInput = null;
        pendingReset = ResetScope.None;
        if (calibration != null) CloseCalibration();
        guide = GuidePage.None;
        panel = !panel;
        drag = null;
        if (panel)
            audio.Refresh = true;
        else
            testing = false;
    }

    internal void DisableRadio()
    {
        ClearBoxWaves();
        pickupNotice = null;
        radioOn = false;
        tuningBox = null;
        channelInput = null;
        if (drag == "radio") drag = null;
        if (route > Nearby) route = Off;
        lastReceiver = -1;
        lastStatus = null;
        nextStatus = nextTune = 0;
        for (int slot = 0; slot < badges.Length; slot++) {
            if (badges[slot].Icon is not (Badge.Voice or Badge.MutedVoice))
                ClearBadge(slot);
            if (mouths[slot].Radio) mouths[slot] = default;
            if (heardOn[slot] != Nearby) activity[slot] = 0;
        }
        if (audio != null) Notify(RadioDisabledMessage);
    }

    internal void DisableBroadcast()
    {
        boxWaves.Remove(Broadcast);
        // Never start transmitting to a different audience after a rule change.
        // Keep the saved channel intact for the next server.
        if (prefs == null || prefs.Channel != 0 || broadcastSuspended) return;
        broadcastSuspended = true;
        if (holdMode && radioOn) waitForRelease = true;
        radioOn = false;
        if (route == Broadcast) route = Off;
        if (audio != null && Rules.AllowRadio) {
            ClearBadge(Main.myPlayer);
            Notify(Text("Retuned"));
        }
    }

    internal bool SetChannel(int channel)
    {
        if (!Rules.AllowRadio || channel < 0 || channel > MaxChannel ||
            (channel == 0 && !Rules.AllowBroadcast) || audio == null)
            return false;
        broadcastSuspended = false;
        if (prefs.Channel != channel) {
            prefs.Channel = channel;
            Changed();
        }
        return true;
    }

    private void EnableReceiverForSpeech(int channel)
    {
        if (channel > Nearby && !prefs.Listening && Rules.AllowsRoute(channel))
            ToggleHeadset();
    }

    private void ToggleHeadset()
    {
        if (!Rules.AllowRadio) {
            Notify(RadioDisabledMessage);
            return;
        }
        prefs.Listening = !prefs.Listening;
        ShowBadge(headset: true);
        Changed();
        Notify(Text("Radio") + " " + CurrentChannel.ToString("D4") +
            (prefs.Listening ? "   " + Text("Receiving") : "   " + Text("ReceiverOff")));
    }

    private readonly AltGesture radioAlt = new(), headsetAlt = new();

    private void CancelAlt(object sender, EventArgs args)
    {
        radioAlt.Cancel();
        headsetAlt.Cancel();
    }

    internal void HandleKeys()
    {
        if (audio == null || !Focused || Typing || channelInput != null)
            return;
        if (Plugin.Panel.JustPressed)
            TogglePanel();
        if (guide == GuidePage.FirstUse) return;
        if (!prefs.VoiceConsent && Plugin.Microphone.JustPressed) {
            panel = true;
            return;
        }
        if (calibration != null && Plugin.Microphone.JustPressed) {
            CloseCalibration();
            prefs.Muted = true;
            Changed();
            return;
        }
        if (calibration != null) return;
        if (Plugin.Headset.JustPressed && headsetAlt.Press(Plugin.Headset))
            ToggleHeadset();
        if (Plugin.Microphone.JustPressed) {
            prefs.Muted = !prefs.Muted;
            ShowBadge(headset: false);
            testing = false;
            if (prefs.Muted) {
                route = Off;
                audio.Update(new Controls(Off, Receiver, 0, prefs.Threshold, prefs.Leveling,
                    Bitrate, prefs.Mic, prefs.Speakers, revision, Environment.TickCount64,
                    false, prefs.EchoCancellation));
            }
            Changed();
            Notify(prefs.Muted ? Text("Muted") :
                prefs.Input == 0 ? Text("ZeroMic") :
                Text("Unmuted"));
        }

        if (!Main.LocalPlayer.DeadOrGhost && !UseRadioHold && Plugin.Transmitter.JustPressed && radioAlt.Press(Plugin.Transmitter))
            ToggleMode();
    }

    private bool UseRadioHold => Rules.RequireRadioHold || prefs.HoldRadio;

    private void ChangeRadioControl()
    {
        if (!Rules.AllowRadio || Rules.RequireRadioHold) return;
        prefs.HoldRadio = !prefs.HoldRadio;
        panelHold = false;
        Changed();
    }

    private bool panelHold, holdMode, waitForRelease;
    private long nextHoldRefresh;
    private int heldChannel = Off;
    private long? radioReleasedAt;

    private void UpdateRadioHold(bool down, bool allowed, long now)
    {
        bool useHold = Rules.AllowRadio && UseRadioHold;
        if (!useHold && !holdMode) return;
        holdMode = useHold;
        if (!down || !useHold) waitForRelease = false;
        else if (!allowed) waitForRelease = true;

        bool transmit = useHold && down && allowed && !waitForRelease;
        if (transmit) {
            heldChannel = CurrentChannel;
            radioReleasedAt = null;
        }
        else if (useHold && !down && allowed && radioOn && heldChannel == CurrentChannel) {
            // Only an actual release gets a grace period. Keep the same route
            // and server heartbeat, so the microphone and encoder stay open.
            radioReleasedAt ??= now;
            transmit = now - radioReleasedAt.Value < prefs.RadioReleaseTenths * 100L;
        }
        if (!transmit) {
            heldChannel = Off;
            radioReleasedAt = null;
        }
        if (radioOn == transmit) return;
        radioOn = transmit;
        if (!radioOn && route > Nearby) route = Off;
        radioTimeoutMs = 0;
        if (Rules.AllowRadio) ShowBadge(headset: false);
    }

    // A short-lived press report cannot stay active after a client stalls.
    private void SyncRadioHold(long now)
    {
        if (!Multiplayer) return;
        bool held = Rules.RequireRadioHold && holdMode && radioOn;
        if (held ? now < nextHoldRefresh : nextHoldRefresh == 0) return;
        Plugin.SendRadioHold(held);
        nextHoldRefresh = held ? now + 500 : 0;
    }

    private long radioIdleSince;
    private int radioTimeoutMs;

    // The host supplies the policy. The sending client knows which outgoing
    // packets contain speech, including the result of its own Silero detector.
    private void UpdateRadioIdle(long now, bool spoke)
    {
        int timeout = radioOn ? Rules.RadioTimeoutMs : 0;
        if (timeout == 0 || timeout != radioTimeoutMs || spoke) {
            radioTimeoutMs = timeout;
            radioIdleSince = now;
            return;
        }
        if (now - radioIdleSince < timeout) return;

        radioOn = false;
        if (holdMode) waitForRelease = true;
        radioTimeoutMs = 0;
        if (route > Nearby) route = Off;
        nextStatus = 0;
        ShowBadge(headset: false);
        SyncRadioHold(now);
        Notify(Text("RadioIdleNotice"));
    }

    internal void StopSpeaker(int slot)
    {
        if ((uint)slot >= activity.Length) return;
        activity[slot] = 0;
        mouths[slot] = default;
        ClearBadge(slot);
        if (slot != Main.myPlayer) return;
        route = Off;
        radioOn = panelHold = false;
        heldChannel = Off;
        radioReleasedAt = null;
        radioTimeoutMs = 0;
        radioAlt.Cancel();
        lastStatus = null;
    }

    private int SpeechRoute(Player speaker, bool test, bool canTalk)
    {
        bool radio = Rules.AllowRadio && radioOn && !speaker.DeadOrGhost;
        return SelectRoute(test, canTalk && !SpeakerLocation.SpeechBlocked(speaker) &&
            (radio || !Silencer.Active(speaker)), radio, CurrentChannel, prefs.Muted);
    }

    private void ToggleMode()
    {
        if (Main.LocalPlayer.DeadOrGhost) return;
        if (!Rules.AllowRadio) {
            Notify(RadioDisabledMessage);
            return;
        }
        if (UseRadioHold) return;
        radioOn = !radioOn;
        radioTimeoutMs = 0;
        ShowBadge(headset: false);
    }

    public override void UpdateUI(GameTime gameTime)
    {
        if (audio == null || Main.gameMenu)
            return;
        long now = Environment.TickCount64;
        ReadChannel();
        if (tuningBox != null) {
            Main.LocalPlayer.mouseInterface = true;
            PlayerInput.LockVanillaMouseScroll("ResonanceVoice");
        }
        if (Main.hideUI || Main.mapFullscreen)
            testing = false;
        if (!Focused) {
            testing = false;
            if (Main.ingameOptionsWindow)
                panel = false;
        }
        if (panel && Focused && !Main.hideUI && !Main.mapFullscreen)
            BlockMouse();

        if (calibration != null && (!Focused || !panel || Main.hideUI || Main.mapFullscreen))
            CloseCalibration();

        string deviceError = audio.InputError ?? audio.OutputError;
        if (deviceError != null && deviceError != lastDeviceError)
            Plugin.Logger.Warn("Voice audio error: " + deviceError);
        lastDeviceError = deviceError;

        int probe = Link.Poll(now, Multiplayer && prefs.Bitrate == AutoBitrate, Rules.AllowHighBitrate);
        if (probe != 0) Plugin.SendProbe(probe);

        // Poll every tick including chat and menus, where ProcessTriggers can be skipped.
        panelHold &= panel && page == 0 && Main.mouseLeft && !Main.hideUI && !Main.mapFullscreen &&
            pendingReset == ResetScope.None && Over(x + 16, y + 102, RadioControlWidth, 35);
        var keys = Keyboard.GetState();
        bool tab = keys.IsKeyDown(Keys.Tab);
        bool canUse = guide != GuidePage.FirstUse && Focused && !Typing && channelInput == null && tuningBox == null && calibration == null;
        bool altDown = AltGesture.AltDown(Plugin.Transmitter, keys);
        bool radioAvailable = !Main.LocalPlayer.DeadOrGhost;
        if (!radioAvailable && (radioOn || panelHold || radioReleasedAt.HasValue))
            StopSpeaker(Main.myPlayer);
        bool altToggle = radioAlt.Poll(altDown, tab, canUse && radioAvailable, now);
        if (headsetAlt.Poll(AltGesture.AltDown(Plugin.Headset, keys), tab, canUse, now))
            ToggleHeadset();
        if (altToggle && !UseRadioHold) ToggleMode();

        bool keyboardHold = Plugin.Transmitter.Current && (!radioAlt.OwnsPress || radioAlt.Held);
        UpdateRadioHold(panelHold || keyboardHold,
            Multiplayer && radioAvailable && canUse && (!radioAlt.Cancelled || panelHold) &&
            now >= resumeVoiceAt && !testing && MicAllowed &&
            !prefs.Muted && prefs.Input > 0 && !Main.mapFullscreen, now);
        SyncRadioHold(now);

        int receiver = Receiver;
        mix.Update(now, audio.LastVoice(prefs.DuckOwnVoice), prefs.MusicDuringSpeech, prefs.EffectsDuringSpeech, prefs.AmbientDuringSpeech);
        bool privateAudio = calibration != null || now < resumeVoiceAt;
        VoiceStatus status = OwnVoiceStatus(now);
        if (Multiplayer && (lastStatus == null || now >= nextTune || (status != lastStatus && now >= nextStatus))) {
            Plugin.SendStatus(status);
            lastStatus = status;
            nextStatus = now + 120;
        }
        int selected = RadioRoute(CurrentChannel);
        if (Multiplayer && (receiver != lastReceiver || selected != lastSelected || now >= nextTune)) {
            if (Rules.AllowRadio) Plugin.Tune(receiver, selected);
            lastSelected = selected;
            lastReceiver = receiver;
            nextTune = now + 10000;
        }
        route = !MicAllowed || privateAudio ? Off : SpeechRoute(Main.LocalPlayer, testing && Focused && panel,
            Multiplayer && Focused && tuningBox == null && !Typing && prefs.Input > 0);
        var fan = Main.LocalPlayer.GetModPlayer<FanPlayer>();
        if (Main.netMode == NetmodeID.SinglePlayer && route == Off &&
            (fan.Equipped || (Rules.MonstersHearPlayers && !Silencer.Active(Main.LocalPlayer))) &&
            MicAllowed && !privateAudio && !prefs.Muted && !testing && canUse && !Main.gamePaused &&
            !Main.LocalPlayer.DeadOrGhost && prefs.Input > 0)
            route = LocalActivity;
        var fx = prefs.Effects;
        if (fx.Noise == NoiseMode.Deep) {
            NativeSetup.PrepareDeep(Plugin);
            if (NativeSetup.DeepLoading || DeepFilter.Failure != null)
                fx = fx with { Noise = NoiseMode.Basic };
        }
        if (fx.Studio == StudioMode.Maximum) {
            NativeSetup.PrepareNova(Plugin);
            if (NativeSetup.NovaLoading || NovaRestorer.Failure != null)
                fx = fx with { Studio = StudioMode.Balanced };
        }
        if (fx.Noise == NoiseMode.Neural && RnNoise.LibraryPath == null)
            fx = fx with { Noise = NoiseMode.Basic };
        if ((Multiplayer || route is Test or LocalActivity) && (prefs.DetectSpeech || prefs.MuteNoise))
            NativeSetup.PrepareVad(Plugin);
        audio.Update(new Controls(route, receiver, prefs.Input, prefs.Threshold, prefs.Leveling,
            Bitrate, prefs.Mic, prefs.Speakers, revision, now,
            fx.Noise == NoiseMode.Basic, prefs.EchoCancellation) {
                Requested = Link.Request(route, now),
                Hallucination = Rules.LowHealthHallucinations && !Main.LocalPlayer.DeadOrGhost
                    ? WoundedHearing.Amount(Main.LocalPlayer.statLife, Main.LocalPlayer.statLifeMax2) : 0f,
                DetectSpeech = prefs.DetectSpeech, MuteNoise = prefs.MuteNoise,
                AdaptiveBuffer = prefs.AdaptiveBuffer,
                Consent = MicAllowed, Effects = fx, Calibration = calibration, FrameLimit = Rules.FrameLimit
            });

        while (audio.TryReport(out var report)) {
            if (Multiplayer && now - report.Time < 1000 && Main.player[report.Slot].active)
                Plugin.SendReception(report);
        }
        while (audio.TryCue(out var cue)) {
            if (!FilterActivity || now - cue.Time > 180 || !Main.player[cue.Slot].active ||
                !SpeakerLocation.CanTransmit(Main.player[cue.Slot], cue.RadioChannel)) continue;
            if (cue.RadioChannel > Nearby && (!Rules.AllowsRoute(cue.RadioChannel) ||
                (cue.Route != BoxAudio && !RadioMatches(cue.RadioChannel, receiver)))) continue;
            ShowActivity(cue);
        }

        if (route == Off || prefs.Input == 0)
            mouths[Main.myPlayer].CloseJaw();
        else if (route == Test)
            mouths[Main.myPlayer].Hear(audio.TestMouth, now, radioOn);
        if (route == LocalActivity) {
            byte localLevel = audio.LocalSpeech(now);
            if (localLevel > 0 && fan.Equipped) fan.Speak();
            MonsterHearing.Report(Main.LocalPlayer, localLevel);
        }
        bool spokeOnRadio = false;
        while (audio.TrySend(out Frame frame)) {
            if (MicAllowed && Multiplayer && !prefs.Muted && route >= 0 && frame.Route == route && prefs.Input > 0 &&
                frame.Data.Length <= Rules.FrameLimit && now - frame.Time < 150) {
                if (!frame.HideActivity) {
                    mouths[Main.myPlayer].Hear(frame.Mouth, frame.Time, route > Nearby);
                    if (route > Nearby) PulseBoxes(route, now);
                }
                EnableReceiverForSpeech(route);
                byte mouth = frame.HideActivity && (Rules.MonstersHearPlayers || fan.Equipped || Silencer.Active(Main.LocalPlayer))
                    ? (byte)0 : frame.Mouth;
                if (mouth > 0 && fan.Equipped) fan.Speak();
                Plugin.SendVoice(route, frame.Variants, mouth, prefs.Bitrate == AutoBitrate ? frame.CaptureTick : -1);
                if (route > Nearby && !frame.HideActivity && (FilterActivity || frame.Mouth != 0))
                    spokeOnRadio = true;
            }
        }

        if (Multiplayer) UpdateRadioIdle(now, spokeOnRadio);

        if (saveAt != 0 && now >= saveAt) {
            saveAt = 0;
            if (!prefs.Save(Plugin))
                Notify(Text("SaveFailed"));
        }
    }

    private void ShowActivity(SpeechCue cue)
    {
        mouths[cue.Slot].Hear(cue.Mouth, cue.Time, cue.ByRadio);
        if (cue.RadioChannel > Nearby) PulseBoxes(cue.RadioChannel, cue.Time);
        activity[cue.Slot] = cue.Time + 350;
        heardOn[cue.Slot] = cue.Route;
    }

    internal void ReceiveMumble(int slot, byte loudness)
    {
        if (audio == null || Main.gameMenu || !Rules.AllowRadio || slot == Main.myPlayer) return;
        var speaker = Main.player[slot];
        if (!speaker.active || speaker.DeadOrGhost) return;
        Vector2 delta = speaker.Center - Main.LocalPlayer.Center;
        if (delta.LengthSquared() >= Radius * Radius) return;
        float level = prefs.LocalVolume * prefs.PlayerLevel(speaker.name) / 10000f;
        if (level <= 0) return;
        var (left, right) = Stereo(Nearby, delta.X, delta.Length(), level);
        audio.Receive(new Frame(slot, MumbleAudio, Array.Empty<byte>(), left, right,
            Environment.TickCount64, loudness));
    }

    internal void Receive(int slot, int channel, byte[] data, byte mouth, ReceiverEntity box = null, VoiceScene scene = VoiceScene.Normal, bool storm = false, int captureTick = -1, byte airDeficit = 0)
    {
        if (audio == null || Main.gameMenu)
            return;
        var player = Main.player[slot];
        var delta = (box?.Center ?? player.Center) - Main.LocalPlayer.Center;
        if (!Rules.AllowsRoute(channel) || slot == Main.myPlayer || !SpeakerLocation.CanTransmit(player, channel)) return;
        bool whisper = scene == VoiceScene.Whisper;
        if (whisper != player.ghost || (whisper && (channel != Nearby || box != null ||
            !InWhisperRange(delta.LengthSquared())))) return;
        if (box != null) {
            if (delta.LengthSquared() >= box.Range * box.Range) return;
        }
        else if (!CanHear(channel, Receiver, delta.LengthSquared())) return;
        long now = Environment.TickCount64;
        // A radio transmission may arrive as nearby audio for a listener on another channel.
        bool byRadio = !whisper && (channel > Nearby || (Plugin.StatusFor(slot).GetValueOrDefault() & VoiceStatus.Radio) != 0);
        // Keep the original channel for receiver waves even when the mixer uses BoxAudio.
        int radioChannel = channel;
        if (!FilterActivity) {
            if (channel > Nearby) PulseBoxes(channel, now);
            mouths[slot].Hear(mouth, now, byRadio);
        }
        float level = (channel > 0 ? prefs.RadioVolume : prefs.LocalVolume) *
                      prefs.PlayerLevel(player.name) / 10000f;
        if (level <= 0)
            return;
        if (box != null) level *= box.Volume / 100f * (channel == Broadcast ? 0.5f : 1f);
        float range = whisper ? WhisperRadius : box?.Range ?? Radius;
        var (left, right) = Stereo(box == null ? channel : Nearby, delta.X, delta.Length() * (Radius / range),
            whisper ? level * WhisperGain : level);
        if (box != null) channel = BoxAudio;
        if (!FilterActivity) {
            activity[slot] = now + 350;
            heardOn[slot] = channel;
        }
        audio.Receive(new Frame(slot, channel, data, left, right, now, mouth) {
            CaptureTick = captureTick, Scene = scene, SceneStrength = Rules.SceneLevel(scene),
            BubbleVolume = scene == VoiceScene.Water ? Rules.BubbleLevel : 0f, AirDeficit = airDeficit,
            RadioChannel = radioChannel, ByRadio = byRadio, Storm = storm, StormStrength = Rules.StormLevel
        });
    }

    public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
    {
        int index = layers.FindIndex(layer => layer.Name == "Vanilla: Mouse Text");
        layers.Insert(index < 0 ? layers.Count : index, new LegacyGameInterfaceLayer(
            "ResonanceVoice: Radio", Draw, InterfaceScaleType.UI));
    }
}
