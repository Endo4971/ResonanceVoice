using System;
using Microsoft.Xna.Framework;
using Terraria;
using ResonanceVoice.Core;

namespace ResonanceVoice;

public sealed partial class VoiceSystem
{
    private const int BadgeDuration = 2000;
    private readonly (Badge Icon, long Until)[] badges = new (Badge, long)[Main.maxPlayers];

    internal void ClearBadge(int slot)
    {
        if ((uint)slot < badges.Length)
            badges[slot] = default;
    }

    internal void ReceiveBadge(int slot, Badge badge)
    {
        if (prefs?.OtherBadges == BadgeStyle.Popup)
            badges[slot] = (badge, Environment.TickCount64 + BadgeDuration);
    }

    private bool ProximitySilenced => Silencer.Active(Main.LocalPlayer) &&
        (!Rules.AllowRadio || !radioOn || Main.LocalPlayer.DeadOrGhost);

    // The local player never receives a network copy of their own status.
    private VoiceStatus OwnVoiceStatus(long now) =>
        (radioOn && !Main.LocalPlayer.DeadOrGhost ? VoiceStatus.Radio : 0) |
        (calibration != null || now < resumeVoiceAt || SpeakerLocation.SpeechBlocked(Main.LocalPlayer) || ProximitySilenced || !MicAllowed || prefs.Muted || prefs.Input == 0 ? VoiceStatus.Muted : 0) |
        (Receiver != 0 ? VoiceStatus.Listening : 0);

    private void ShowBadge(bool headset)
    {
        bool muted = prefs.Muted || prefs.Input == 0 || ProximitySilenced;
        Badge icon = headset ? (prefs.Listening ? Badge.Listening : Badge.Deafened)
            : radioOn ? (muted ? Badge.MutedRadio : Badge.Radio)
            : (muted ? Badge.MutedVoice : Badge.Voice);
        // Each viewer chooses the display style independently.
        if (prefs.OwnBadges == BadgeStyle.Popup)
            badges[Main.myPlayer] = (icon, panel ? -1 : Environment.TickCount64 + BadgeDuration);
        if (Multiplayer)
            Plugin.SendBadge(icon);
    }
    // Pixel art drawn in UI coordinates. The panel covers the player's head,
    // so a click in the panel starts the timer when it closes.
    private static readonly string[] VoiceGlyph = {
        ".....wwwwwwww.................",
        "...wwwwwwwwwwww...............",
        "..wwwwwwwwwwwwww..............",
        ".wwwwwwwwwwwwwwww.............",
        ".wwwwwwwwwwwwwwww.............",
        "wwwwwwwwwwwwwwwww.............",
        "wwwwwwwwwwwwwwwww.............",
        "wwwwwwwwwwwwwwwww.............",
        "wwwwwwwwwwwwwwwww.............",
        "wwwwwwwwwwwwwwwww.............",
        ".wwwwwwwwwwwwwwww.............",
        ".wwwwwwwwwwwwwwwww.......mm...",
        "..wwwwwwwwwwwwwwwww...mm..mm..",
        "..wwwwwwwwwwwwwwwwwmm..mm..mm.",
        "..wwwwwwwwwwwwww....mm..mm..mm",
        "...wwwwwwwwwwwwww...mm..mm..mm",
        "...wwwwwwwwwww......mm..mm..mm",
        "...wwwwwwwwwwwwww...mm..mm..mm",
        "...wwwwwwwwwwwww....mm..mm..mm",
        "...wwwwwwwwwwwww....mm..mm..mm",
        "...wwwwwwwwwwwwww..mm..mm..mm.",
        "...wwwwwwwwwwwww......mm..mm..",
        "...wwwwwwwwwwww..........mm...",
        "...wwwwwwww...................",
        "..wwwwwwww....................",
        "..wwwwwwww...................."
    };
    private static readonly string[] HeadsetGlyph = {
        "....wwwww....",
        "..wwwwwwwww..",
        ".www.....www.",
        ".ww.......ww.",
        "ww.........ww",
        "ww.........ww",
        "ww.mm...mm.ww",
        "wwmmm...mmmww",
        "wwmmm...mmmww",
        "wwmmm...mmmww",
        ".wmmm...mmmw.",
        "..mmm...mmm..",
        "...mm...mm..."
    };
    private static readonly string[] RadioGlyph = {
        "..aa..........",
        "..aa..........",
        "..aa..........",
        "..aa..........",
        "..aa..........",
        "..aa..........",
        ".aaaa.........",
        ".aaaaaaaaaaaa.",
        "aaaaa....aaaaa",
        "aaaaaaaaaaaaaa",
        "aaa........aaa",
        "aaaaaaaaaaaaaa",
        "aa..........aa",
        "aaaaaaaaaaaaaa",
        "aa..........aa",
        "aa..........aa",
        "aa..........aa",
        "aaaaaaaaaaaaaa",
        ".aaaaaaaaaaaa.",
        ".a..aa..aa..a.",
        ".aaaaaaaaaaaa.",
        ".a..aa..aa..a.",
        ".aaaaaaaaaaaa.",
        ".a..aa..aa..a.",
        ".aaaaaaaaaaaa.",
        ".a..aa..aa..a.",
        ".aaaaaaaaaaaa.",
        "..aaaaaaaaaa.."
    };
    private void DrawModeBadge(long now)
    {
        foreach (var player in Main.ActivePlayers) {
            int slot = player.whoAmI;
            bool self = slot == Main.myPlayer;
            BadgeStyle style = self ? prefs.OwnBadges : prefs.OtherBadges;
            float opacity = prefs.BadgeOpacity(self);
            if (style == BadgeStyle.Off || opacity <= 0)
                continue;
            bool ally = !self && player.team != 0 && player.team == Main.LocalPlayer.team;
            if (player.dead || player.ghost || (!self && !ally && player.invis))
                continue;

            // Terraria draws team names before this interface layer. When no
            // label is visible, fall back to the same pair over the head.
            bool named = ally && Main.GameUpdateCount < labelVisibleUntil[slot];
            bool persistent = style == BadgeStyle.Persistent;
            if (persistent && named)
                continue;
            var (icon, until) = badges[slot];
            if (!persistent) {
                if (until == 0) continue;
                if (until == -1) {
                    if (panel) continue;
                    badges[slot].Until = until = now + BadgeDuration;
                }
                if (until <= now) {
                    ClearBadge(slot);
                    continue;
                }
            }

            bool inverted = player.gravDir < 0;
            bool flipped = Main.LocalPlayer.gravDir < 0;
            int direction = inverted != flipped ? 1 : -1;
            Vector2 head = Utils.ToScreenPosition((inverted ? player.Bottom : player.Top) + Vector2.UnitY * player.gfxOffY);
            if (flipped) head.Y = Main.screenHeight - head.Y;
            int cx = (int)MathF.Round(head.X);
            if (cx < -20 || cx > Main.screenWidth + 20 || head.Y < -100 || head.Y > Main.screenHeight + 100)
                continue;

            int clearance = (player.chatOverhead.timeLeft > 0 || player.emoteTime > 0 ? 30 : 0)
                + (named ? 26 : 0);
            head.Y += direction * clearance;
            if (persistent) {
                VoiceStatus? status = self ? OwnVoiceStatus(now) : Plugin.StatusFor(slot);
                if (status.HasValue)
                    DrawSmallStatus(cx - 19, (int)MathF.Round(head.Y) + direction * 22 - 8, status.Value, opacity);
            }
            else {
                DrawBadge(cx, head.Y, direction, icon, until - now, opacity);
            }
        }
    }

    private static void DrawBadge(int cx, float headY, int direction, Badge icon, long remaining, float opacity)
    {
        bool headsetBadge = icon is Badge.Listening or Badge.Deafened;
        bool radio = icon is Badge.Radio or Badge.MutedRadio;
        bool crossed = icon is Badge.Deafened or Badge.MutedVoice or Badge.MutedRadio;
        opacity *= Math.Clamp(remaining / 300f, 0f, 1f);
        float rise = Math.Clamp((BadgeDuration - remaining) / 140f, 0, 1);
        int cy = (int)MathF.Round(headY + direction * (32 + 5 * rise));
        if (cy < -24 || cy > Main.screenHeight + 24)
            return;
        Color accent = headsetBadge ? (crossed ? Coral : Mint) : radio ? Amber : Mint;
        Tile(cx - 20, cy - 18, 40, 36, accent * opacity);
        Tile(cx - 18, cy - 16, 36, 32, Ink * opacity);
        for (int i = 0; i < 3; i++)
            Box(cx - 5 + i * 2, cy - direction * (18 + i * 2) - 1, 10 - i * 4, 2, accent * opacity);

        var glyph = headsetBadge ? HeadsetGlyph : radio ? RadioGlyph : VoiceGlyph;
        int pixel = glyph == HeadsetGlyph ? 2 : 1;
        int left = cx - glyph[0].Length * pixel / 2;
        for (int row = 0; row < glyph.Length; row++) {
            for (int col = 0; col < glyph[row].Length; col++) {
                char mark = glyph[row][col];
                if (mark == '.')
                    continue;
                Color c = mark == 'w' ? Light : mark == 'a' ? Amber : Mint;
                int start = col;
                while (col + 1 < glyph[row].Length && glyph[row][col + 1] == mark)
                    ++col;
                Box(left + start * pixel, cy - glyph.Length * pixel / 2 + row * pixel, (col - start + 1) * pixel, pixel, c * opacity);
            }
        }

        if (crossed) {
            for (int i = -7; i <= 7; i++)
                Box(cx + i * 2 - 2, cy - i * 2 - 2, 5, 5, Ink * opacity);
            for (int i = -7; i <= 7; i++)
                Box(cx + i * 2 - 1, cy - i * 2 - 1, 3, 3, Coral * opacity);
        }
    }
}
