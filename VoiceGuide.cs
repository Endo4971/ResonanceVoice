using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace ResonanceVoice;

public sealed partial class VoiceSystem
{
    private enum GuidePage { None, FirstUse, Help, Audience }
    private GuidePage guide;
    private bool MicAllowed => prefs.VoiceConsent && guide != GuidePage.FirstUse;

    private void AcceptVoice()
    {
        if (prefs.VoiceConsent) return;
        guide = GuidePage.FirstUse;
        prefs.VoiceConsent = true;
        radioOn = false;
        if (!prefs.Save(Plugin)) Changed();
    }

    private void CloseGuide(bool showPanel)
    {
        guide = GuidePage.None;
        panel = showPanel;
        if (panel) audio.Refresh = true;
    }

    private void GuideFrame(string title)
    {
        Tile(x + 4, y + 6, W, H, Color.Black * 0.5f);
        Tile(x, y, W, H, Edge);
        Tile(x + 2, y + 2, W - 4, H - 4, Ink);
        Label(title, x + 20, y + 27, Mint, 1f, 281);
        Label(Mod.DisplayName, x + W - 20, y + 27, Dim, 0.81f, 174, 1);
        Box(x + 20, y + 51, W - 40, 1, Edge);
    }

    private void AudienceRow(int top, string title, string line, string detail, string[] icon)
    {
        int mid = y + top + (detail == null ? 25 : 36);
        Tile(x + 20, mid - 21, 42, 42, Face);
        if (icon == null) {
            Main.spriteBatch.Draw(TextureAssets.Item[ModContent.ItemType<RadioReceiver>()].Value,
                new Rectangle(x + 25, mid - 16, 32, 32), Color.White);
        }
        else MiniIcon(x + 41 - icon[0].Length / 2, mid - icon.Length / 2, icon, false, 1f);
        Label(title, x + 76, y + top + 12, icon == VoiceGlyph ? Mint : Amber, 0.88f, W - 96);
        Label(line, x + 76, y + top + 36, Light, 0.8f, W - 96);
        if (detail != null) Label(detail, x + 76, y + top + 59, Light, 0.8f, W - 96);
    }

    private void DrawConsent()
    {
        bool review = guide == GuidePage.Audience;
        GuideFrame(Text(review ? "GuideWho" : "ConsentTitle"));
        Label(Text("ConsentCapture"), x + 20, y + 74, Light, 0.84f, W - 40);
        Label(Text("ConsentProcessing"), x + 20, y + 98, Light, 0.84f, W - 40);
        Label(Text("ConsentServer"), x + 20, y + 122, Light, 0.84f, W - 40);

        AudienceRow(138, Text("Nearby"), Text("ConsentNear"), null, VoiceGlyph);
        AudienceRow(193, Text("Radio"), Text("ConsentRadio"), Text("ConsentBroadcast"), RadioGlyph);
        AudienceRow(268, ModContent.GetInstance<RadioReceiver>().DisplayName.Value,
            Text("ConsentBox"), Text("ConsentBoxAudience"), null);
        Label(Text("MicRelay"), x + W / 2, y + 353, Amber, 0.82f, W - 40, 0.5f);

        if (review) {
            if (Button(20, 397, W - 40, 34, Text("GuideBack"), true)) guide = GuidePage.Help;
            return;
        }
        Label(Text("ConsentOff"), x + W / 2, y + 377, Dim, 0.82f, W - 40, 0.5f);
        if (Button(20, 397, 225, 34, Text("ConsentLater"))) panel = false;
        else if (Button(259, 397, 225, 34, Text("ConsentAccept"), true)) AcceptVoice();
    }

    private void GuideRow(int mid, string key, string title, string description)
    {
        Tile(x + 20, y + mid - 16, 92, 32, Face);
        Label(key == "-" ? Text("GuideUnbound") : key, x + 66, y + mid, key == "-" ? Amber : Mint,
            0.86f, 82, 0.5f);
        Label(title, x + 126, y + mid - 12, Light, 0.85f, W - 146);
        Label(description, x + 126, y + mid + 11, Dim, 0.78f, W - 146);
    }

    private void DrawGuide()
    {
        bool first = guide == GuidePage.FirstUse;
        GuideFrame(Text("GuideTitle"));
        Label(Text("GuideNearby"), x + 20, y + 75, Light, 0.84f, W - 40);
        GuideRow(126, Key(Plugin.Panel), Text("Panel"), Text("GuidePanel"));
        GuideRow(181, Key(Plugin.Microphone), Text("Microphone"), Text("GuideMic"));
        if (Rules.AllowRadio) {
            GuideRow(236, Key(Plugin.Transmitter), Text("Radio"), Text(UseRadioHold ? "GuideHold" : "GuideToggle"));
            GuideRow(291, Key(Plugin.Headset), Text("Headset"), Text("GuideHeadset"));
            GuideRow(346, CurrentChannel.ToString("D4"), Text("GuideChannel"), Text("GuideEnter"));
        }
        else {
            GuideRow(236, Text("AudioTab"), Text("MicTest"), Text("TestHint"));
            GuideRow(291, Text("PlayersTab"), Text("NearbyVoices"), Text("PlayersHint"));
            Label(RadioDisabledMessage, x + W / 2, y + 346, Amber, 0.84f, W - 40, 0.5f);
        }
        if (first) {
            Label(Text("GuidePaused"), x + W / 2, y + 381, Amber, 0.78f, W - 40, 0.5f);
            if (Button(20, 401, 225, 32, Text("Panel"))) CloseGuide(true);
            else if (Button(259, 401, 225, 32, Text("GuideDone"), true)) CloseGuide(false);
        }
        else {
            if (Button(20, 397, 225, 34, Text("GuideWho"))) guide = GuidePage.Audience;
            else if (Button(259, 397, 225, 34, Text("GuideBack"), true)) CloseGuide(true);
        }
    }
}