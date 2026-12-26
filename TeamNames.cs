using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using ResonanceVoice.Core;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.UI;

namespace ResonanceVoice;

public sealed partial class VoiceSystem
{
    private readonly ulong[] labelVisibleUntil = new ulong[Main.maxPlayers];
    private readonly List<(int Slot, Vector2 Position)> teamLabels = new();

    private void HookTeamNames()
    {
        IL_NewMultiplayerClosePlayersOverlay.Draw += ModernNames;
        IL_LegacyMultiplayerClosePlayersOverlay.Draw += LegacyNames;
    }

    // Use the same filtered player and final label coordinates as Terraria.
    // The modern renderer collects both types of labels before starting its UI batch.
    private void ModernNames(ILContext il)
    {
        var c = new ILCursor(il);
        int player = -1, position = -1;
        c.GotoNext(i => i.MatchLdloc(out player), i => i.MatchLdfld<Player>("name"));
        c.GotoNext(i => i.MatchLdloca(out position), i => i.MatchLdloca(out _),
            i => i.MatchLdloca(out _), i => i.Operand is MethodReference m && m.Name == "GetDistance");
        foreach (bool distant in new[] { true, false }) {
            string cache = distant ? "PlayerOffScreenCache" : "PlayerOnScreenCache";
            c.GotoNext(MoveType.After, i => i.OpCode == OpCodes.Newobj &&
                i.Operand is MethodReference m && m.DeclaringType.Name == cache,
                i => i.Operand is MethodReference add && add.Name == "Add");
            c.EmitLdloc(player);
            c.EmitLdloc(position);
            c.EmitDelegate<Action<Player, Vector2>>((p, pos) =>
                teamLabels.Add((p.whoAmI, distant ? pos - new Vector2(0, 40) : pos)));
        }
        c.GotoNext(MoveType.After, i => i.Operand is MethodReference m && m.Name == "Begin");
        c.EmitDelegate<Action>(() => {
            foreach (var label in teamLabels)
                DrawTeamStatus(label.Slot, label.Position);
            teamLabels.Clear();
        });
    }

    private void LegacyNames(ILContext il)
    {
        var c = new ILCursor(il);
        int slot = -1, position = -1;
        c.GotoNext(i => i.MatchLdloc(out slot), i => i.OpCode == OpCodes.Ldelem_Ref,
            i => i.MatchLdfld<Player>("name"));
        c.GotoNext(MoveType.After, i => i.Operand is MethodReference m && m.Name == "MeasureString",
            i => i.MatchStloc(out position));
        foreach (bool distant in new[] { true, false }) {
            string method = distant ? "DrawColorCodedStringWithShadow" : "DrawPlayerName";
            c.GotoNext(MoveType.After, i => i.Operand is MethodReference m && m.Name == method);
            c.EmitLdloc(slot);
            c.EmitLdloc(position);
            c.EmitDelegate<Action<int, Vector2>>((id, pos) =>
                DrawTeamStatus(id, distant ? pos - new Vector2(0, 40) : pos));
        }
    }

    private static readonly string[] SmallVoice = {
        "..wwww.......", ".wwwwww......", "wwwwwww......", "wwwwwww....m.",
        "wwwwwwww.m..m", ".wwwwwwww.m.m", ".wwwwww...m.m", "..wwwwww..m.m",
        "..wwwww..m..m", "..wwwwww...m.", "..wwwww......", "..ww.........", ".www........."
    };
    private static readonly string[] SmallRadio = {
        "...a.........", "...a.........", "...a.........", "..aaaaaaaaa..",
        "..aa.....aa..", "..aaaaaaaaa..", "..a.wwwww.a..", "..a.wwwww.a..",
        "..aaaaaaaaa..", "...a.a.a.a...", "...aaaaaaa...", "...a.a.a.a...", "...aaaaaaa..."
    };

    private void DrawTeamStatus(int slot, Vector2 pos)
    {
        var p = Main.player[slot];
        if (prefs == null || Main.hideUI || slot == Main.myPlayer || p.team == 0 ||
            p.team != Main.LocalPlayer.team || p.dead || p.ghost)
            return;
        labelVisibleUntil[slot] = Main.GameUpdateCount + 3;
        if (prefs.OtherBadges != BadgeStyle.Persistent || Plugin.StatusFor(slot) is not VoiceStatus status)
            return;
        int width = (int)MathF.Ceiling(FontAssets.MouseText.Value.MeasureString(p.name).X);
        int x = (int)pos.X + width + 5;
        if (x + 40 > Main.screenWidth)
            x = (int)pos.X - 44;
        DrawSmallStatus(x, (int)pos.Y + 1, status, prefs.BadgeOpacity(false));
    }

    private static void DrawSmallStatus(int x, int y, VoiceStatus status, float opacity)
    {
        if (opacity <= 0) return;
        bool radio = (status & VoiceStatus.Radio) != 0;
        Tile(x, y, 39, 17, Ink * (0.94f * opacity));
        Box(x + 19, y + 3, 1, 11, Light * (0.35f * opacity));
        MiniIcon(x + 3, y + 2, radio ? SmallRadio : SmallVoice, (status & VoiceStatus.Muted) != 0, opacity);
        MiniIcon(x + 23, y + 2, HeadsetGlyph, (status & VoiceStatus.Listening) == 0, opacity);
    }

    private static void MiniIcon(int x, int y, string[] glyph, bool crossed, float opacity)
    {
        for (int row = 0; row < glyph.Length; row++) {
            string line = glyph[row];
            for (int i = 0; i < line.Length; i++) {
                char mark = line[i];
                if (mark == '.') continue;
                int start = i;
                while (i + 1 < line.Length && line[i + 1] == mark) i++;
                Box(x + start, y + row, i - start + 1, 1, (mark == 'w' ? Light : mark == 'a' ? Amber : Mint) * opacity);
            }
        }
        if (crossed)
            for (int i = 0; i < 13; i++)
                Box(x + i - 1, y + 12 - i, 3, 1, Coral * opacity);
    }
}
