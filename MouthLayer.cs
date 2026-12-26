using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace ResonanceVoice;

public sealed class MouthLayer : PlayerDrawLayer
{
    public override bool IsHeadLayer => true;
    public override Position GetDefaultPosition() => new AfterParent(PlayerDrawLayers.Head);

    protected override void Draw(ref PlayerDrawSet info)
    {
        Player p = info.drawPlayer;
        if (p.dead || p.ghost || p.invis || !p.TryGetModPlayer<VoicePlayer>(out var gear))
            return;

        bool live = !Main.gameMenu && !info.headOnlyRender && info.shadow == 0 && p.active &&
            (uint)p.whoAmI < Main.maxPlayers && Main.player[p.whoAmI] == p;
        if (!live && !gear.ShowMuzzle) return;
        var voice = ModContent.GetInstance<VoiceSystem>();
        var speech = live ? voice.mouths[p.whoAmI] : default;
        long now = Environment.TickCount64;
        int pose = live && !gear.MouthCovered && voice.AnimateMouth ? speech.Pose(now) : 0;
        float opacity = live ? voice.WaveOpacity : 0;
        int wave = opacity > 0 ? speech.Wave(now) : -1;
        if (!gear.ShowMuzzle && wave < 0 && pose == 0)
            return;

        // Insert immediately after the real skin, below helmets, hair and face
        // accessories. A full replacement head has no skin entry to attach to.
        var cache = info.DrawDataCache;
        var skin = TextureAssets.Players[info.skinVar, 0].Value;
        var helmet = p.head > 0 && p.head < TextureAssets.ArmorHead.Length
            ? TextureAssets.ArmorHead[p.head]?.Value : null;
        int covered = -1;
        for (int i = cache.Count - 1; i >= 0; --i) {
            var head = cache[i];
            if (head.sourceRect is not Rectangle frame || frame.Height <= 0)
                continue;
            if (head.texture != skin) {
                if (helmet != null && head.texture == helmet && frame.Size() == p.bodyFrame.Size())
                    covered = i;
                continue;
            }
            int row = frame.Y / frame.Height;
            if ((uint)row >= Main.OffsetsPlayerHeadgear.Length)
                return;

            int y = 24 + (int)Main.OffsetsPlayerHeadgear[row].Y;
            if (gear.ShowMuzzle) {
                var texture = ModContent.Request<Texture2D>("ResonanceVoice/SilencerMask",
                    ReLogic.Content.AssetRequestMode.ImmediateLoad).Value;
                Vector2 offset = MuzzleOffset(frame, head.effect, y);
                cache.Insert(i + 1, new DrawData(texture, head.position, null, head.color,
                    head.rotation, head.origin - offset, head.scale, head.effect, 0f));
            }
            DrawWave(cache, head, frame, y + 1, wave, speech.Radio, opacity);
            if (pose == 0)
                return;
            Color shade = head.color;
            Color inside = new Color(shade.R / 4, shade.G / 10, shade.B / 6, (int)shade.A);
            // In profile the mouth runs from one visible corner to the
            // silhouette just below the nose. Part mirrors the whole profile.
            const int edge = 28;
            int corner = pose == 1 ? 25 : 24;
            var opening = new Rectangle(corner, y, edge - corner, pose);
            cache.Insert(++i, Part(head, frame, opening, inside));
            if (pose >= 2) {
                // Move the lower lip with the jaw, leaving the top edge level.
                var lip = new Color(shade.R * 3 / 4, shade.G * 2 / 3, shade.B * 2 / 3, (int)shade.A);
                var outline = new Color(shade.R / 5, shade.G / 5, shade.B / 5, (int)shade.A);
                cache.Insert(++i, Part(head, frame, new Rectangle(24, opening.Bottom, 2, 1), lip));
                cache.Insert(++i, Part(head, frame, new Rectangle(26, opening.Bottom, 2, 1), outline));
                if (pose == 3)
                    cache.Insert(++i, Part(head, frame, new Rectangle(22, opening.Bottom + 1, 4, 1), outline));
            }
            return;
        }
        // A closed helmet can replace the face entirely. Anchor only the wave.
        if (covered >= 0 && p.bodyFrame.Height > 0) {
            int row = p.bodyFrame.Y / p.bodyFrame.Height;
            if ((uint)row < Main.OffsetsPlayerHeadgear.Length)
                DrawWave(cache, cache[covered], p.bodyFrame, 25 + (int)Main.OffsetsPlayerHeadgear[row].Y, wave, speech.Radio, opacity);
        }
    }

    // The 32px accessory is centered on the same 40x56 frame as the face.
    // Preserve the skin's pivot for inverted gravity, walking and head tilts.
    internal static Vector2 MuzzleOffset(Rectangle frame, SpriteEffects effects, int mouthY)
    {
        int top = mouthY - 20;
        if ((effects & SpriteEffects.FlipVertically) != 0) top = frame.Height - 32 - top;
        return new Vector2((frame.Width - 32) / 2, top);
    }

    private static void DrawWave(System.Collections.Generic.List<DrawData> cache,
        DrawData head, Rectangle frame, int center, int active, bool radio, float opacity)
    {
        if (active < 0)
            return;
        Color highlight = radio ? new Color(255, 187, 35) : new Color(56, 230, 202);
        Color shadow = new Color(8, 17, 25) * (0.78f * opacity);
        // Keep the outline outside the colored pixels. Stacked translucent
        // strips would make the curves darker than the selected opacity.
        void Segment(int left, int top, int height, Color ink)
        {
            cache.Add(Part(head, frame, new Rectangle(left - 1, top, 1, height), shadow));
            cache.Add(Part(head, frame, new Rectangle(left, top, 2, height), ink));
            cache.Add(Part(head, frame, new Rectangle(left + 2, top, 1, height), shadow));
        }
        for (int arc = 0; arc < 3; arc++) {
            int x = 34 + arc * 5;
            int half = 2 + arc;
            Color ink = (arc == active ? highlight : new Color(149, 156, 161) * 0.88f) * opacity;
            Segment(x, center - half, 2 * half, ink);
            for (int step = 1; step <= arc + 1; step++) {
                int top = half + 2 * step;
                Segment(x - step, center - top, 2, ink);
                Segment(x - step, center + top - 2, 2, ink);
            }
            int radius = half + 2 * (arc + 1);
            cache.Add(Part(head, frame, new Rectangle(x - arc - 2, center - radius - 1, 4, 1), shadow));
            cache.Add(Part(head, frame, new Rectangle(x - arc - 2, center + radius, 4, 1), shadow));
        }
    }

    private static DrawData Part(DrawData head, Rectangle frame, Rectangle area, Color color)
    {
        int x = (head.effect & SpriteEffects.FlipHorizontally) != 0 ? frame.Width - area.Right : area.X;
        int y = (head.effect & SpriteEffects.FlipVertically) != 0 ? frame.Height - area.Bottom : area.Y;
        Vector2 size = new(area.Width, area.Height);
        // Preserve the head pivot for gravity, sitting and full-body rotation.
        Vector2 pivot = (head.origin - new Vector2(x, y)) / size;
        return new DrawData(TextureAssets.MagicPixel.Value, head.position, new Rectangle(0, 0, 1, 1),
            color, head.rotation, pivot, head.scale * size, SpriteEffects.None, 0f);
    }
}
