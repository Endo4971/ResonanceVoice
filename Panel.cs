using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using ReLogic.Graphics;
using ResonanceVoice.Core;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.ModLoader;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice;

public sealed partial class VoiceSystem
{
    private const int W = 504;
    private const int H = 448;
    private static readonly Color Ink = new(19, 26, 44), Edge = new(63, 88, 117),
        Face = new(38, 53, 80), Light = new(238, 246, 255), Dim = new(165, 190, 214),
        Mint = new(95, 235, 195), Amber = new(255, 200, 113), Coral = new(255, 130, 115);
    private string channelInput;
    private KeyboardState lastKeyboard;
    private int page, playerPage, x, y;
    private string drag;
    private bool wasDown, clicked;

    private static string Key(ModKeybind bind)
    {
        var keys = bind.GetAssignedKeys();
        return keys.Count == 0 ? "-" : keys[0] switch {
            "OemOpenBrackets" => "[", "OemCloseBrackets" => "]", "OemTilde" => Text("Tilde"),
            "OemComma" => Text("Comma"),
            "LeftControl" => "L Ctrl", "LeftAlt" => "L Alt", "RightAlt" => "R Alt",
            _ => keys[0]
        };
    }

    private static void Box(int x, int y, int w, int h, Color color)
    {
        if (w > 0 && h > 0)
            Main.spriteBatch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(x, y, w, h), color);
    }

    private static void Tile(int x, int y, int w, int h, Color color)
    {
        Box(x + 3, y, w - 6, h, color);
        Box(x + 1, y + 1, 2, h - 2, color);
        Box(x + w - 3, y + 1, 2, h - 2, color);
        Box(x, y + 3, 1, h - 6, color);
        Box(x + w - 1, y + 3, 1, h - 6, color);
    }

    // Draw plain text so player and device names cannot inject chat formatting.
    private static void Label(string text, int x, int centerY, Color color, float scale = 0.85f,
                              int width = 0, float anchor = 0)
    {
        if (string.IsNullOrEmpty(text))
            return;
        var font = FontAssets.MouseText.Value;
        // Fit the visible glyphs, including accents and CJK overhangs. Font
        // line spacing includes blank space and can exceed a button's height.
        if (text.AsSpan().IndexOfAny('\r', '\n') >= 0)
            text = text.Replace('\r', ' ').Replace('\n', ' ');
        float pen = 0, left = float.MaxValue, right = float.MinValue;
        int top = int.MaxValue, bottom = int.MinValue;
        for (int i = 0; i < text.Length; i++) {
            if (!font.SpriteCharacters.TryGetValue(text[i], out var glyph))
                glyph = font.DefaultCharacterData;
            var k = glyph.Kerning;
            pen += i == 0 ? Math.Max(0, k.X) : font.CharacterSpacing + k.X;
            if (text[i] != ' ') {
                float start = pen + glyph.Padding.X;
                left = Math.Min(left, start);
                right = Math.Max(right, start + glyph.Glyph.Width);
                top = Math.Min(top, glyph.Padding.Y);
                bottom = Math.Max(bottom, glyph.Padding.Y + glyph.Glyph.Height);
            }
            pen += k.Y + k.Z;
        }
        if (right <= left || bottom <= top) return;
        float length = right - left;
        if (width > 0)
            scale = Math.Min(scale, (width - 2) / length);
        // Reserve two pixels for the shadow in the tightest rows (22 px).
        scale = Math.Min(scale, 18f / (bottom - top));
        Vector2 position = new(MathF.Round(x + 1 - 2 * anchor - (left + length * anchor) * scale),
            MathF.Round(centerY - 1 - (top + bottom) * 0.5f * scale));
        Main.spriteBatch.DrawString(font, text, position + Vector2.UnitY * 2, Color.Black * 0.65f,
            0, Vector2.Zero, scale, 0, 0);
        Main.spriteBatch.DrawString(font, text, position, color, 0, Vector2.Zero, scale, 0, 0);
    }

    private static bool Over(int left, int top, int width, int height) =>
        new Rectangle(left, top, width, height).Contains(Main.mouseX, Main.mouseY);

    private void BlockMouse()
    {
        if (drag != null || Over((Main.screenWidth - W) / 2, (Main.screenHeight - 448) / 2, W, H)) {
            Main.LocalPlayer.mouseInterface = true;
            PlayerInput.LockVanillaMouseScroll("ResonanceVoice");
        }
    }

    private bool Button(int left, int top, int width, int height, string title,
                        bool selected = false, float size = 0.83f)
    {
        left += x;
        top += y;
        bool hover = Over(left, top, width, height);
        Color bg = selected ? new Color(26, 82, 83) : Face;
        Tile(left, top, width, height, hover ? Color.Lerp(bg, Light, 0.16f) : bg);
        if (selected || hover)
            Box(left + 4, top + height - 2, width - 8, 2, selected ? Mint : Dim);
        Label(title, left + width / 2, top + height / 2, selected ? Mint : Light, size, width - 12, 0.5f);
        return clicked && hover;
    }

    private int Slider(int top, string id, string title, int value, int min = 0, int max = 400,
                       string suffix = "%", bool highlight = false, int column = 0)
    {
        bool compact = column != 0;
        int left = compact ? x + column + 106 : x + 201;
        int w = compact ? 76 : 207, mid = y + top + 17;
        bool hover = Over(left - 6, mid - 14, w + 12, 28);
        if (clicked && hover)
            drag = id;
        if (drag == id) {
            int next = (int)MathF.Round(min + Math.Clamp((Main.mouseX - left) / (float)w, 0, 1) * (max - min));
            if (next != value) {
                value = next;
                if (value == 0 && (id is "input" or "near" or "radio" || id.StartsWith("p", StringComparison.Ordinal)))
                    revision++;
                if (tuningBox == null) Changed();
            }
        }

        int fill = (int)MathF.Round(w * (value - min) / (float)(max - min));
        string display = id == "radioRelease" ? (value / 10f).ToString("0.0") + suffix :
            id == "gate" && value == min ? Text("Off") : value + suffix;
        Label(title, x + (compact ? column + 2 : 20), mid, highlight ? Mint : Light, compact ? 0.76f : 0.86f, compact ? 95 : 164);
        Tile(left, mid - 4, w, 8, Face);
        Box(left, mid - 3, fill, 6, Mint);
        Tile(left + fill - 5, mid - 9, 10, 18, hover || drag == id ? Amber : Light);
        Label(display, x + (compact ? column + 232 : W - 20), mid, !compact && value == 0 && min == 0 ? Coral : Mint, compact ? 0.76f : 0.86f, compact ? 42 : 62, 1);
        return value;
    }

    private static string SectionTitle(int section) => section switch {
        0 => Text("RadioTab"),
        1 => Text("AudioTab"),
        2 => Text("PlayersTab"),
        3 => Text("DuckingTab"),
        _ => Text("EnhanceTab")
    };

    private bool Draw()
    {
        if (audio == null || Main.gameMenu || Main.ingameOptionsWindow || Main.mapFullscreen)
            return true;
        long now = Environment.TickCount64;
        clicked = Main.mouseLeft && !wasDown && Focused && (!Typing || channelInput != null);
        wasDown = Main.mouseLeft;
        if (!wasDown || !Focused)
            drag = null;
        if (!Main.hideUI)
            DrawModeBadge(now);
        if (!Main.hideUI)
            DrawStatus(now);
        if (tuningBox != null && !Main.hideUI) {
            DrawReceiver();
            return true;
        }
        if (!panel || Main.hideUI)
            return true;

        x = (Main.screenWidth - W) / 2;
        y = (Main.screenHeight - 448) / 2;
        BlockMouse();
        if (!prefs.VoiceConsent || guide == GuidePage.Audience) {
            DrawConsent();
            return true;
        }
        if (guide != GuidePage.None) {
            DrawGuide();
            return true;
        }
        if (clicked && channelInput != null && !Over(x + 108, y + 144, 82, 35))
            FinishChannel(true);
        Tile(x + 4, y + 7, W, H, Color.Black * 0.45f);
        Tile(x, y, W, H, Edge);
        Tile(x + 2, y + 2, W - 4, H - 4, Ink);
        for (int i = 0; i < 7; i++) {
            int height = 4 + (i * 7 % 5) * 4;
            Box(x + 20 + i * 5, y + 27 - height / 2, 3, height, Mint);
        }
        Label("Resonance Voice Pro", x + 66, y + 26, Light, 1.07f, 148);
        Label(Multiplayer ? Text("Online") : Text("Solo"),
            x + W - 93, y + 26, Multiplayer ? Mint : Amber, 0.71f, 72, 1);
        if (Button(W - 49, 11, 32, 30, "X")) {
            TogglePanel();
            return true;
        }

        if (calibration != null) {
            CalibrationPage();
            return true;
        }
        if (pendingReset != ResetScope.None) {
            ResetPrompt();
            return true;
        }

        if (Button(W - 87, 11, 32, 30, "?", false, 1f)) {
            guide = GuidePage.Help;
            return true;
        }
        if (Button(222, 11, 110, 30, Text("ResetSection"), false, 0.78f)) {
            pendingReset = ResetScope.Section;
            return true;
        }

        for (int i = 0; i < 5; i++) {
            string title = SectionTitle(i);
            if (Button(16 + i * 81, 53, i == 4 ? 148 : 77, 34, title, page == i)) {
                page = i;
                clicked = false;
                testing = false;
            }
        }
        if (page == 0)
            RadioPage();
        else if (page == 1)
            AudioPage();
        else if (page == 3)
            SpeechPage();
        else if (page == 4)
            EnhancementPage();
        else
            PlayersPage(now);

        Box(x + 18, y + H - 43, W - 36, 1, Edge);
        string info = page switch {
            0 when Over(x + 16, y + 272, W - 32, 34) => Text("WaveAlpha") + "   0–100%",
            0 when Over(x + 16, y + 370, W - 32, 34) => Text("IconAlphaHelp"),
            0 when Over(x + 16, y + 340, W - 32, 28) =>
                Text("BadgeHelp"),
            0 when SpeakerLocation.SpeechBlocked(Main.LocalPlayer) => VoiceLockMessage,
            0 when ProximitySilenced && !Rules.AllowRadio => Text("SilencedNearby"),
            0 when Main.LocalPlayer.ghost => Text("WhisperHint"),
            0 when !Rules.AllowRadio => Text("NearbyOnly"),
            0 when Rules.AllowRadio && Over(x + 176, y + 102, RadioControlWidth, 35) =>
                Text(Rules.RequireRadioHold ? "RadioControlLocked" : "RadioControlHint"),
            0 when Rules.AllowRadio && UseRadioHold && Over(x + 256, y + 242, 232, 30) => Text("RadioReleaseHint"),
            0 when Rules.AllowRadio && UseRadioHold && Over(x + 16, y + 102, RadioControlWidth, 35) => Text("HoldRadioHint"),
            0 when !Rules.AllowBroadcast && channelInput == null => Text("ChannelLimit"),
            0 when !Rules.AllowBroadcast => Text("ChannelLimitEdit"),
            0 when channelInput == null && CurrentChannel == 0 => Text("BroadcastHint"),
            0 => channelInput == null ? Text("ChannelHint")
                : Text("ChannelEdit"),
            1 when Over(x + 256, y + 212, 232, 30) => Text("AutoBitrateHint"),
            1 when !Rules.AllowHighBitrate && !testing => Text("BitrateLimit"),
            1 => Text("TestHint"),
            4 => EnhancementHint(),
            3 when SileroModel.Failure != null && (prefs.DetectSpeech || prefs.MuteNoise) => Text("VadMissing"),
            3 when Over(x + 16, y + 346, W - 32, 30) => Text("AdaptiveBufferHint"),
            3 when Over(x + 16, y + 274, W - 32, 30) => Text("VadHint"),
            3 when Over(x + 16, y + 310, W - 32, 30) => Text("MuteNoiseHint"),
            3 => Text("DuckingHint"),
            _ => Text("PlayersHint")
        };
        if (Over(x + W - 87, y + 11, 32, 30)) info = Text("GuideTitle");
        string error = ErrorText();
        if (now < toastUntil) info = toast;
        bool heavy = page == 4 && prefs.Effects.Studio == StudioMode.Maximum;
        Label(error ?? info, x + W / 2, y + H - 23, error != null ? Coral : heavy ? Amber : Dim, 0.77f, W - 38, 0.5f);
        return true;
    }

    private string ErrorText() =>
        audio.InputError != null ? Text("InputError") :
        audio.OutputError != null ? Text("OutputError") : null;

    private ReceiverEntity tuningBox;
    private int boxVolume, boxRadius;
    private bool boxPower;

    internal void OpenReceiver(ReceiverEntity box)
    {
        if (audio == null || !box.CanUse(Main.LocalPlayer)) return;
        if (!Rules.AllowRadio) {
            Main.NewText(RadioDisabledMessage, Amber);
            return;
        }
        if (panel) TogglePanel();
        tuningBox = box;
        boxVolume = box.Volume;
        boxRadius = box.RadiusTiles;
        boxPower = box.Powered;
        drag = null;
        channelInput = "";
        lastKeyboard = Keyboard.GetState();
        PlayerInput.WritingText = true;
        wasDown = true;
    }

    private void DrawReceiver()
    {
        x = (Main.screenWidth - W) / 2;
        y = (Main.screenHeight - 274) / 2;
        Tile(x + 4, y + 5, W, 274, Color.Black * 0.5f);
        Tile(x, y, W, 274, Edge);
        Tile(x + 2, y + 2, W - 4, 270, Ink);
        ModItem device = tuningBox.IsMicrophone ? ModContent.GetInstance<RadioMicrophone>() : ModContent.GetInstance<RadioReceiver>();
        Main.instance.LoadItem(device.Type);
        Main.spriteBatch.Draw(TextureAssets.Item[device.Type].Value,
            new Rectangle(x + 16, y + 8, 32, 32), Color.White);
        Label(device.DisplayName.Value, x + 60, y + 26, Light, 1f, 244);
        if (Button(346, 10, 140, 30, Text(boxPower ? "On" : "Off"), boxPower))
            boxPower = !boxPower;
        Box(x + 16, y + 48, W - 32, 1, Edge);
        Label(Text("Channel"), x + 18, y + 80, Dim, 0.9f, 154);
        Tile(x + 362, y + 60, 124, 40, Mint);
        Tile(x + 364, y + 62, 120, 36, Ink);
        string digits = channelInput.Length == 0 ? tuningBox.Channel.ToString("D4") : channelInput.PadRight(4, '_');
        Label(digits, x + 424, y + 80, channelInput.Length == 0 ? Dim : Mint, 1.12f, 108, 0.5f);
        if (tuningBox.IsMicrophone)
            Label(Text("MicRelay"), x + 18, y + 125, Dim, 0.82f, W - 36);
        else
            boxVolume = Slider(110, "boxVolume", Text("BoxVolume"), boxVolume, 0, ReceiverEntity.MaxVolume);
        boxRadius = Slider(149, "boxRadius", Text("BoxRadius"), boxRadius, 1, tuningBox.RadiusLimit, "");
        bool blocked = !Rules.AllowBroadcast && (boxPower || tuningBox.Channel != 0) &&
            (channelInput.Length == 0 ? tuningBox.Channel : ParseChannel(channelInput)) == 0;
        Label(Text(blocked ? "BroadcastDisabled" : "ChannelEdit"), x + W / 2, y + 202,
            blocked ? Amber : Dim, 0.8f, W - 36, 0.5f);
        if (Button(16, 226, 232, 32, Text("Cancel"))) FinishChannel(false);
        else if (Button(256, 226, 232, 32, Text("Apply"), !blocked) && !blocked) FinishChannel(true);
    }

    private void FinishChannel(bool apply)
    {
        if (tuningBox != null) {
            if (apply) {
                int value = string.IsNullOrEmpty(channelInput) ? tuningBox.Channel : ParseChannel(channelInput);
                if (value == 0 && !Rules.AllowBroadcast && (boxPower || tuningBox.Channel != 0)) return;
                tuningBox.Tune(Main.LocalPlayer, value, boxVolume, boxRadius, boxPower);
            }
            drag = null;
            tuningBox = null;
            channelInput = null;
            return;
        }
        if (apply && !string.IsNullOrEmpty(channelInput)) {
            int number = ParseChannel(channelInput);
            if (number < 0)
                Notify(Rules.AllowBroadcast ? Text("ChannelRange")
                    : Text("LimitedRange"));
            else if (!SetChannel(number) && number == 0)
                Notify(BroadcastDisabledMessage);
        }
        channelInput = null;
    }

    private bool consumeChannelEnter;

    public override void PostUpdateInput()
    {
        // The vanilla Enter handler runs after this hook, even if UpdateUI
        // already closed the channel field. Consume only this key press.
        if (channelInput != null || consumeChannelEnter) Main.chatRelease = false;
        consumeChannelEnter = false;
    }

    private void ReadChannel()
    {
        if (channelInput == null)
            return;
        if (!Rules.AllowRadio || (tuningBox != null ? !tuningBox.CanUse(Main.LocalPlayer) : !panel || page != 0) || !Focused || Main.hideUI || Main.mapFullscreen ||
            Main.drawingPlayerChat || Main.editSign || Main.editChest) {
            FinishChannel(false);
            return;
        }
        PlayerInput.WritingText = true;
        KeyboardState keys = Keyboard.GetState();
        bool Pressed(Keys k) => keys.IsKeyDown(k) && lastKeyboard.IsKeyUp(k);
        if (Pressed(Keys.Escape))
            FinishChannel(false);
        else {
            if (Pressed(Keys.Back) && channelInput.Length > 0)
                channelInput = channelInput[..^1];
            if (Pressed(Keys.Delete))
                channelInput = "";
            for (int i = 0; i < 10 && channelInput.Length < 4; i++)
                if (Pressed(Keys.D0 + i) || Pressed(Keys.NumPad0 + i))
                    channelInput += (char)('0' + i);
            if (Pressed(Keys.Enter)) {
                consumeChannelEnter = true;
                FinishChannel(true);
            }
        }
        lastKeyboard = keys;
    }

    private void DrawAudience(int left, int mid, bool editing = false)
    {
        int channel = RadioRoute(CurrentChannel);
        int count = Multiplayer && !editing ? Plugin.AudienceFor(channel) : -1;
        int devices = Multiplayer && !editing ? Plugin.BoxesFor(channel) : -1;
        MiniIcon(left, mid - 6, HeadsetGlyph, false, count > 0 ? 1f : 0.6f);
        Label(count < 0 ? "-" : count.ToString(), left + 18, mid, count > 0 ? Mint : Dim, 0.82f, 30);
        // The audience counts receiving radios even when no device editor is open.
        int receiverType = ModContent.ItemType<RadioReceiver>();
        Main.instance.LoadItem(receiverType);
        Main.spriteBatch.Draw(TextureAssets.Item[receiverType].Value,
            new Rectangle(left + 51, mid - 11, 20, 20), Color.White * (devices > 0 ? 1f : 0.65f));
        Label(devices < 0 ? "-" : devices.ToString(), left + 76, mid,
            devices > 0 ? Amber : Dim, 0.82f, 43);
    }

    private const int RadioControlWidth = 152;

    private static string VoiceLockMessage => Text(Main.LocalPlayer.ghost ? "GhostMuted" : "RespawnMute");
    private static string DeadVoiceMode => SpeakerLocation.SpeechBlocked(Main.LocalPlayer)
        ? VoiceLockMessage : Text("Whisper");

    private void RadioControls()
    {
        bool hover = Over(x + 108, y + 144, 82, 35);
        if (clicked && hover) {
            channelInput = "";
            lastKeyboard = Keyboard.GetState();
            PlayerInput.WritingText = true;
        }
        bool editing = channelInput != null;
        Label(Text("Channel"), x + 20, y + 161, Light, 0.85f, 83);
        Tile(x + 108, y + 144, 82, 35, editing ? Mint : hover ? Dim : Edge);
        Tile(x + 110, y + 146, 78, 31, new Color(10, 36, 44));
        string digits = editing ? channelInput.PadRight(4, '_') : CurrentChannel.ToString("D4");
        Label(digits, x + 149, y + 161, digits == "0000" ? Amber : Mint, 1.12f, 70, 0.5f);
        DrawAudience(x + 197, y + 161, editing);
        string mode = radioOn ? Text("Radio") + " " + CurrentChannel.ToString("D4") : Text("Nearby");
        string rx = Text("Headset") + "  " + Key(Plugin.Headset);
        if (Main.LocalPlayer.DeadOrGhost) {
            Tile(x + 16, y + 102, RadioControlWidth, 35, Ink);
            Label(DeadVoiceMode, x + 92, y + 119,
                Amber, 0.85f, RadioControlWidth - 10, 0.5f);
        }
        else if (UseRadioHold) {
            if (Button(16, 102, RadioControlWidth, 35, Text("HoldRadio") + "   " + Key(Plugin.Transmitter), radioOn))
                panelHold = true;
        }
        else if (Button(16, 102, RadioControlWidth, 35, mode + "   " + Key(Plugin.Transmitter), radioOn))
            ToggleMode();
        if (Rules.RequireRadioHold) {
            Tile(x + 176, y + 102, RadioControlWidth, 35, Ink);
            Label(Text("RadioHoldForced"), x + 252, y + 119, Amber, 0.82f, RadioControlWidth - 12, 0.5f);
        }
        else if (Button(176, 102, RadioControlWidth, 35, Text(prefs.HoldRadio ? "RadioHoldMode" : "RadioToggleMode"), prefs.HoldRadio))
            ChangeRadioControl();
        if (Button(336, 102, RadioControlWidth, 35, rx + "   " + (prefs.Listening ? Text("On") :
            Text("Off")), prefs.Listening))
            ToggleHeadset();

    }

    private void RadioPage()
    {
        if (Rules.AllowRadio)
            RadioControls();
        else {
            Tile(x + 16, y + 102, W - 32, 35, Face);
            Label(Main.LocalPlayer.DeadOrGhost ? DeadVoiceMode : RadioDisabledMessage, x + W / 2, y + 119, Amber, 0.95f, W - 48, 0.5f);
            Label(Text("Proximity"), x + 20, y + 161, Mint, 0.95f, 220);
        }

        string hudTitle = Rules.AllowRadio ? Text("RadioHud") : Text("Speakers");
        if (Button(Rules.AllowRadio ? 324 : 256, 144, Rules.AllowRadio ? 164 : 232, 35, hudTitle, prefs.Hud)) {
            prefs.Hud = !prefs.Hud;
            Changed();
        }

        prefs.Input = Slider(182, "input", (prefs.Muted ? Text("MicMuted") :
            Text("Microphone")) + "   " + Key(Plugin.Microphone), prefs.Input);
        prefs.LocalVolume = Slider(212, "near", Text("NearbyVoices"), prefs.LocalVolume);
        if (Rules.AllowRadio && UseRadioHold) {
            prefs.RadioVolume = Slider(242, "radio", Text("Radio"), prefs.RadioVolume, column: 16);
            prefs.RadioReleaseTenths = Slider(242, "radioRelease", Text("RadioRelease"), prefs.RadioReleaseTenths,
                0, Preferences.MaxRadioReleaseTenths, " " + Text("SecondsShort"), column: 256);
        }
        else if (Rules.AllowRadio)
            prefs.RadioVolume = Slider(242, "radio", Text("Radio"), prefs.RadioVolume);
        else {
            Box(x + 20, y + 259, W - 40, 1, Edge);
            Box(x + W / 2 - 70, y + 247, 140, 24, Ink);
            Label(Text("Display"), x + W / 2, y + 259, Dim, 0.82f, 128, 0.5f);
        }
        prefs.WaveTransparency = Slider(272, "waveAlpha", Text("VoiceWaves"),
            prefs.WaveTransparency, 0, 100, column: 16);
        prefs.BoxWaveTransparency = Slider(272, "boxWaveAlpha", Text("BoxWaves"),
            prefs.BoxWaveTransparency, 0, 100, column: 256);
        if (Button(16, 306, 152, 28, Text("VoiceWaves") +
            (prefs.ShowWaves ? "   " + Text("On") : "   " + Text("Off")), prefs.ShowWaves)) {
            prefs.ShowWaves = !prefs.ShowWaves;
            Changed();
        }
        if (Button(336, 306, 152, 28, Text("BoxWaves") +
            (prefs.ShowBoxWaves ? "   " + Text("On") : "   " + Text("Off")), prefs.ShowBoxWaves)) {
            prefs.ShowBoxWaves = !prefs.ShowBoxWaves;
            Changed();
        }
        if (Button(176, 306, 152, 28, Text("Mouth") +
            (prefs.AnimateMouth ? "   " + Text("On") : "   " + Text("Off")), prefs.AnimateMouth)) {
            prefs.AnimateMouth = !prefs.AnimateMouth;
            Changed();
        }

        BadgeStyleButton(16, Text("MyIcons"), true, ref prefs.OwnBadges);
        BadgeStyleButton(256, Text("OthersIcons"), false, ref prefs.OtherBadges);
        string alpha = Text("IconAlpha");
        prefs.OwnBadgeTransparency = Slider(370, "ownAlpha", alpha, prefs.OwnBadgeTransparency, 0, 100, column: 16);
        prefs.OtherBadgeTransparency = Slider(370, "otherAlpha", alpha, prefs.OtherBadgeTransparency, 0, 100, column: 256);
    }

    private void BadgeStyleButton(int left, string title, bool self, ref BadgeStyle style)
    {
        string label = style switch {
            BadgeStyle.Persistent => Text("Always"),
            BadgeStyle.Popup => Text("Popup"),
            _ => Text("IconsOff")
        };
        if (!Button(left, 340, 232, 28, title + "   " + label, style != BadgeStyle.Off, 0.78f))
            return;
        style = style switch {
            BadgeStyle.Persistent => BadgeStyle.Popup,
            BadgeStyle.Popup => BadgeStyle.Off,
            _ => BadgeStyle.Persistent
        };
        for (int slot = 0; slot < badges.Length; slot++)
            if ((slot == Main.myPlayer) == self)
                ClearBadge(slot);
        Changed();
    }

    private void TestMicrophone(int top)
    {
        if (Button(16, top, 204, 36, testing ? Text("StopTest") :
            Text("MicTest"), testing)) {
            if (prefs.Muted)
                Notify(Text("UnmuteFirst"));
            else
                testing = !testing;
        }
        if (Button(338, top, 150, 36, Text("Calibrate"))) {
            testing = false;
            calibration = NewCalibration();
        }
        for (int i = 0; i < 10; i++) {
            Color c = i > 8 ? Coral : i > 6 ? Amber : Mint;
            Box(x + 230 + 10 * i, y + top + 8, 8, 20, i < 10 * MathF.Sqrt(audio.Peak) ? c : Face);
        }
    }

    private void AudioPage()
    {
        TestMicrophone(101);
        prefs.Input = Slider(141, "input", Text("Microphone"), prefs.Input);
        prefs.Threshold = Slider(175, "gate", Text("Gate"), prefs.Threshold, -70, -25, " " + Text("Db"));
        if (Button(16, 212, 232, 30, Text("Leveling"), prefs.Leveling)) {
            prefs.Leveling = !prefs.Leveling;
            Changed();
        }
        bool automatic = prefs.Bitrate == AutoBitrate;
        string rates = Bitrate.ToString();
        if (automatic) {
            var mask = VoiceEncoders.Resolve(Bitrate, Link.Request(route, Environment.TickCount64));
            if ((mask & Quality.Primary) == 0) rates = "";
            if ((mask & Quality.Medium) != 0) rates += rates.Length == 0 ? "64" : "/64";
            if ((mask & Quality.Low) != 0) rates += rates.Length == 0 ? "32" : "/32";
        }
        string rate = (automatic ? Text("AutoBitrate") + "  " : "") + rates + " " + Text("Kbps");
        if (Button(256, 212, 232, 30, "Opus    " + rate, automatic)) {
            prefs.Bitrate = NextBitrate(automatic ? AutoBitrate : Bitrate, Rules.AllowHighBitrate);
            Link.Reset();
            Changed();
        }
        var noise = prefs.Effects.Noise;
        if (Button(16, 249, 232, 31, Text("Denoiser") + "   " + NoiseLabel(noise) + "   >", noise != NoiseMode.Off)) {
            prefs.Customize(prefs.Effects with { Noise = NextNoise(noise) });
            Changed();
        }
        if (Button(256, 249, 232, 31, Text("Echo") +
            (prefs.EchoCancellation ? "   " + Text("On") : "   " + Text("Off")), prefs.EchoCancellation)) {
            prefs.EchoCancellation = !prefs.EchoCancellation;
            Changed();
        }
        prefs.Mic = DeviceButton(287, Text("Input"), prefs.Mic, audio.Inputs);
        prefs.Speakers = DeviceButton(327, Text("Output"), prefs.Speakers, audio.Outputs);
        if (Button(16, 370, 232, 28, Text("DuckingLink"))) {
            testing = false;
            page = 3;
        }
        if (Button(256, 370, 232, 28, Text("ResetSettings")))
            pendingReset = ResetScope.All;
    }

    private void ResetPrompt()
    {
        int center = x + W / 2;
        void Line(string message, int top, Color color, float scale = 0.87f) =>
            Label(message, center, y + top, color, scale, W - 44, 0.5f);

        void MicWarning(int top)
        {
            if (Rules.AllowRadio)
                Line(Text("MicAndReceiverOn"), top, Amber);
            else
                Line(Text("MicOnlyOn"), top, Amber);
        }
        bool all = pendingReset == ResetScope.All;
        if (all) {
            Line(Text("ResetAllPrompt"), 95, Amber, 1f);
            Line(Text("ResetLineOne"), 145, Light);
            Line(Text("ResetLineTwo"), 171, Light);
            MicWarning(223);
            if (Rules.AllowRadio)
                Line(Text("ResetChannel"), 249, Light);
        }
        else {
            string title = SectionTitle(page);
            Line(Text("ResetPrompt", title), 95, Amber, 1f);
            switch (page) {
                case 0:
                    Line(Text("ResetRadio"), 145, Light);
                    Line(Text("ResetVolumes"), 175, Light);
                    MicWarning(232);
                    break;
                case 1:
                    Line(Text("ResetAudio"), 145, Light);
                    Line(Text("ResetGate"), 175, Light);
                    Line(Text("KeepProfile"), 232, Dim);
                    break;
                case 2:
                    Line(Text("ResetPlayers"), 145, Light);
                    Line(Text("IncludeOffline"), 175, Light);
                    Line(Text("UnmutePlayers"), 232, Amber);
                    break;
                case 3:
                    Line(Text("ResetDuckingOne"), 145, Light);
                    Line(Text("ResetDuckingTwo"), 175, Light);
                    Line(Text("ResetSelfDucking"), 232, Dim);
                    break;
                case 4:
                    Line(Text("ResetProfile"), 145, Light);
                    Line(Text("ResetStudio"), 175, Light);
                    Line(Text("ClearProfiles"), 232, Amber);
                    break;
            }
        }
        Line(Text("KeepKeys"), 296, Dim);
        if (Button(16, 351, 232, 40, Text("Cancel"), true)) {
            pendingReset = ResetScope.None;
            return;
        }
        if (Button(256, 351, 232, 40, all ? Text("ResetAll") : Text("ResetSection"))) {
            pendingReset = ResetScope.None;
            bool saved = all ? RestoreDefaults() : RestoreSection(page);
            Notify(saved ? Text("ResetDone") :
                Text("ResetError"));
        }
    }

    private void SpeechPage()
    {
        Label(Text("GameVolume"),
            x + W / 2, y + 111, Light, 0.95f, W - 36, 0.5f);
        prefs.MusicDuringSpeech = Slider(128, "duckMusic", Text("Music"), prefs.MusicDuringSpeech, 0, 100);
        prefs.DuckMusic = prefs.MusicDuringSpeech < 100;
        prefs.EffectsDuringSpeech = Slider(164, "duckFx", Text("Effects"), prefs.EffectsDuringSpeech, 0, 100);
        prefs.AmbientDuringSpeech = Slider(200, "duckNature", Text("Ambient"), prefs.AmbientDuringSpeech, 0, 100);
        if (Button(16, 238, W - 32, 30, Text("DuckSelf") +
            (prefs.DuckOwnVoice ? "   " + Text("On") : "   " + Text("Off")), prefs.DuckOwnVoice)) {
            prefs.DuckOwnVoice = !prefs.DuckOwnVoice;
            Changed();
        }
        if (Button(16, 274, W - 32, 30, Text("VadDuck") +
            (prefs.DetectSpeech ? "   " + Text("On") : "   " + Text("Off")), prefs.DetectSpeech)) {
            prefs.DetectSpeech = !prefs.DetectSpeech;
            Changed();
        }
        if (Button(16, 310, W - 32, 30, Text("MuteNoise") +
            (prefs.MuteNoise ? "   " + Text("On") : "   " + Text("Off")), prefs.MuteNoise)) {
            prefs.MuteNoise = !prefs.MuteNoise;
            Changed();
        }
        if (Button(16, 346, W - 32, 30, Text("AdaptiveBuffer") +
            (prefs.AdaptiveBuffer ? "   " + Text("On") : "   " + Text("Off")), prefs.AdaptiveBuffer)) {
            prefs.AdaptiveBuffer = !prefs.AdaptiveBuffer;
            Changed();
        }
        Label(Text("DefaultVolumes"),
            x + W / 2, y + 390, Dim, 0.85f, W - 36, 0.5f);
    }

    private string DeviceButton(int top, string title, string current, string[] options)
    {
        Label(title, x + 20, y + top + 18, Dim, 0.85f, 75);
        string name = current.Length == 0 ? Text("DefaultDevice") : current;
        if (Button(100, top, W - 116, 36, name + "   >")) {
            Changed();
            return options[(Array.IndexOf(options, current) + 1) % options.Length];
        }
        return current;
    }

    private void PlayersPage(long now)
    {
        int total = 0;
        foreach (var player in Main.ActivePlayers) {
            if (player.whoAmI == Main.myPlayer)
                continue;
            int row = total++ - playerPage * 6;
            if (row is < 0 or >= 6)
                continue;
            string name = player.name;
            int level = prefs.PlayerLevel(name);
            int updated = Slider(103 + row * 42, "p" + player.whoAmI, name, level, 0, 300, "%",
                                 activity[player.whoAmI] > now);
            if (updated != level)
                prefs.Players[name] = updated;
        }

        if (total == 0) {
            Label(Text("EmptyPlayers"),
                x + W / 2, y + 233, Dim, 0.91f, W - 44, 0.5f);
            return;
        }
        int pages = (total + 5) / 6;
        playerPage = Math.Min(playerPage, pages - 1);
        if (Button(16, 361, 65, 32, "<"))
            playerPage = (playerPage + pages - 1) % pages;
        Label((playerPage + 1) + " / " + pages, x + W / 2, y + 377, Dim, 0.85f, 150, 0.5f);
        if (Button(W - 81, 361, 65, 32, ">"))
            playerPage = (playerPage + 1) % pages;
    }

    private void OffsetChat(On_Main.orig_DrawPlayerChat orig, Main self)
    {
        int shift = audio == null || Main.hideUI || Main.gameMenu || Main.mapFullscreen ||
            Main.ingameOptionsWindow ? 0 : DrawStatus(Environment.TickCount64, true);
        if (shift == 0) {
            orig(self);
            return;
        }

        // Only translate the vanilla chat pass. Keep item links under the pointer.
        var batch = Main.spriteBatch;
        int oldMouse = Main.mouseX, oldWidth = Main.screenWidth;
        batch.End();
        batch.Begin(Microsoft.Xna.Framework.Graphics.SpriteSortMode.Deferred, null, null, null, null, null, Matrix.CreateTranslation(shift, 0, 0) * Main.UIScaleMatrix);
        try {
            Main.mouseX -= shift;
            Main.screenWidth -= shift;
            orig(self);
        }
        finally {
            Main.mouseX = oldMouse;
            Main.screenWidth = oldWidth;
            batch.End();
            batch.Begin(Microsoft.Xna.Framework.Graphics.SpriteSortMode.Deferred, null, null, null, null, null, Main.UIScaleMatrix);
        }
    }

    private SpeakerPortraits portraits;

    private int DrawStatus(long now, bool measure = false)
    {
        int top = Main.screenHeight - 62, offset = 0, shown = 0;
        void Line(string message, Color color, int width, Player speaker = null, bool audience = false)
        {
            int space = panel ? (Main.screenWidth - W) / 2 - 26 : Main.screenWidth - 36;
            if (space < 164) return;
            if (audience && space < 218) {
                // Keep both counts legible next to the open panel.
                if (measure) { offset = Math.Max(offset, 172); return; }
                top -= 24;
                Tile(18, top, 164, 52, Ink * 0.93f);
                Box(22, top + 5, 3, 42, color);
                Label(message, 33, top + 14, color, 0.8f, 139);
                DrawAudience(33, top + 37);
                top -= 31;
                return;
            }
            int modeWidth = 0;
            if (speaker != null) {
                var font = FontAssets.MouseText.Value;
                modeWidth = Math.Clamp((int)MathF.Ceiling(font.MeasureString(message).X * 0.76f) + 6, 28, 72);
                int nameWidth = (int)MathF.Ceiling(font.MeasureString(speaker.name).X * 0.8f);
                width = Math.Clamp(68 + nameWidth + modeWidth, width, 270);
            }
            width = Math.Min(width, space);
            offset = Math.Max(offset, width + 8);
            if (measure)
                return;
            int height = speaker == null ? 28 : 34;
            top -= height - 28;
            int mid = top + height / 2;
            Tile(18, top, width, height, Ink * 0.93f);
            Box(22, top + 5, 3, height - 10, color);
            if (speaker == null) {
                Label(message, 33, mid, color, 0.8f, width - (audience ? 150 : 25));
                if (audience) DrawAudience(18 + width - 126, mid);
            }
            else {
                if (portraits == null) {
                    portraits = new SpeakerPortraits();
                    Main.ContentThatNeedsRenderTargets.Add(portraits);
                }
                portraits.Draw(speaker, shown, 44, mid - 5);
                Label(speaker.name, 63, mid, Light, 0.8f, width - 63 - modeWidth);
                Label(message, 18 + width - 10, mid, color, 0.76f, modeWidth, 1f);
            }
            top -= 31;
        }
        if (!panel && now < toastUntil)
            Line(toast, Mint, 286);
        if (!panel && ErrorText() is string error)
            Line(error, Coral, 405);
        if ((!MicAllowed || prefs.Muted) && (Multiplayer || panel))
            Line(Text("MutedStatus"), Coral, 196);
        else if (testing)
            Line(Text("Monitor"), Amber, 165);
        else if (Multiplayer && SpeakerLocation.SpeechBlocked(Main.LocalPlayer))
            Line(VoiceLockMessage, Coral, 245);
        else if (Multiplayer && ProximitySilenced)
            Line(Text("SilencedNearby"), Amber, 248);
        else if (route == LocalActivity) {
            string source = Main.LocalPlayer.GetModPlayer<FanPlayer>().Equipped
                ? ModContent.GetInstance<Airhead>().DisplayName.Value : Text("Nearby");
            Line("MIC   " + source, audio.Sending ? Mint : Amber, 196);
        }
        else if (route >= 0) {
            string mode = Main.LocalPlayer.ghost ? Text("Whisper") : route == Broadcast ? Text("All") : route > 0 ? Text("Radio") + " " + route.ToString("D4") : Text("Nearby");
            Line((audio.Sending ? "TX   " : "MIC   ") + mode, audio.Sending ? Coral : Amber, 172);
        }
        if (Multiplayer && Rules.AllowRadio && pickupNotice != null && route >= 0)
            Line(pickupNotice, Amber, 290);
        if (Multiplayer && Rules.AllowRadio && prefs.Hud && !testing)
            Line((prefs.Listening ? "RX   " : Text("Off") + "   ") + CurrentChannel.ToString("D4"),
                prefs.Listening ? Mint : Dim, 248, audience: true);

        if (!Multiplayer || !prefs.Hud)
            return offset;
        foreach (var player in Main.ActivePlayers) {
            int id = player.whoAmI;
            if (activity[id] < now || SpeakerLocation.SpeechBlocked(player) || !(heardOn[id] == BoxAudio ? Rules.AllowRadio : Rules.AllowsRoute(heardOn[id])) || (heardOn[id] > 0 && !RadioMatches(heardOn[id], Receiver)))
                continue;
            string mode = player.ghost ? Text("Whisper") : heardOn[id] == Broadcast ? Text("All") : heardOn[id] == BoxAudio ? Text("Radio") : heardOn[id] > 0 ? "RX" : Text("Near");
            Line(mode, heardOn[id] != Nearby ? Amber : Mint, 190, player);
            if (++shown == SpeakerPortraits.Capacity)
                break;
        }
        return offset;
    }
}
