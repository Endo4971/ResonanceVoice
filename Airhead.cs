using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ResonanceVoice.Core;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.GameContent.ItemDropRules;
using Terraria.ID;
using Terraria.ModLoader;

namespace ResonanceVoice;

public sealed class Airhead : ModItem
{
    public override void SetDefaults()
    {
        Item.width = Item.height = 32;
        Item.accessory = true;
        Item.hasVanityEffects = true;
        Item.rare = ItemRarityID.Blue;
        Item.value = Item.sellPrice(silver: 20);
    }

    public override void UpdateAccessory(Player player, bool hideVisual)
    {
        var fan = player.GetModPlayer<FanPlayer>();
        fan.Equipped = true;
        fan.Visible = !hideVisual;
    }

    public override void UpdateVanity(Player player) => player.GetModPlayer<FanPlayer>().Visible = true;
}

public sealed class AirheadDrop : GlobalNPC
{
    public override void ModifyNPCLoot(NPC npc, NPCLoot npcLoot)
    {
        // Color variants such as Green Slime and Pinky share Blue Slime's type.
        if (npc.type is NPCID.BlueSlime or NPCID.MotherSlime or NPCID.LavaSlime or NPCID.DungeonSlime
            or NPCID.CorruptSlime or NPCID.Slimer or NPCID.IlluminantSlime or NPCID.IceSlime
            or NPCID.Crimslime or NPCID.SpikedIceSlime or NPCID.SpikedJungleSlime or NPCID.UmbrellaSlime
            or NPCID.RainbowSlime or NPCID.SlimeMasked or NPCID.SlimeRibbonWhite or NPCID.SlimeRibbonYellow
            or NPCID.SlimeRibbonGreen or NPCID.SlimeRibbonRed or NPCID.SandSlime or NPCID.GoldenSlime
            or NPCID.ShimmerSlime)
            npcLoot.Add(ItemDropRule.Common(ModContent.ItemType<Airhead>(), 20));
    }
}

// Terraria Overhaul stores the smoothed tilt on its ModPlayer and only copies it
// to Player.headRotation during selected draw passes. Read that value on the
// simulation tick as well. No hard dependency or change to the character pose.
public sealed class FanHeadSource : ModSystem
{
    private ModPlayer template;
    private FieldInfo tilt;
    private Func<bool> enabled;

    private ModPlayer imvTemplate;
    private FieldInfo imvHead, imvBody;
    private Func<string> lookingMode;

    private void BindMovementVisuals()
    {
        if (!ModLoader.TryGetMod("LookMod", out var mod) ||
            !mod.TryFind<ModPlayer>("LookModPlayer", out var part)) return;

        var head = part.GetType().GetField("finalHeadRotation");
        var body = part.GetType().GetField("finalFullRotation");
        if (head?.FieldType != typeof(float) || body?.FieldType != typeof(float)) return;

        // Mod.GetConfig uses Single() when the config name is absent in a newer build.
        object config;
        try { config = mod.GetConfig("IMVConfigClient"); }
        catch (InvalidOperationException) { return; }
        var getter = config?.GetType().GetProperty("lookingType")?.GetMethod;
        if (getter?.ReturnType != typeof(string)) return;
        lookingMode = getter.CreateDelegate<Func<string>>(config);
        imvTemplate = part;
        imvHead = head;
        imvBody = body;
    }

    public override void PostSetupContent()
    {
        BindMovementVisuals();
        if (!ModLoader.TryGetMod("TerrariaOverhaul", out var overhaul) ||
            !overhaul.TryFind<ModPlayer>("PlayerHeadRotation", out var part)) return;

        var type = part.GetType();
        var field = type.GetField("headRotation", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        var option = type.GetField("EnablePlayerHeadRotation", BindingFlags.Static | BindingFlags.Public)?.GetValue(null);
        var getter = option?.GetType().GetProperty("Value")?.GetMethod;
        if (field?.FieldType != typeof(float) || getter?.ReturnType != typeof(bool)) return;
        enabled = getter.CreateDelegate<Func<bool>>(option);
        template = part;
        tilt = field;
    }

    internal bool TryRotation(Player player, out float radians)
    {
        radians = 0f;
        // IMV saves both angles in ModifyDrawInfo. The body angle already includes
        // the lean, so do not add Player.fullRotation to that snapshot again.
        bool havePose = false;
        float body = player.fullRotation;
        if (imvTemplate != null && !player.sleeping.isSleeping &&
            player.TryGetModPlayer(imvTemplate, out var visual) &&
            imvHead.GetValue(visual) is float head && float.IsFinite(head) &&
            imvBody.GetValue(visual) is float lean && float.IsFinite(lean)) {
            body = lean;
            if (lookingMode() is "Standard" or "Clamped") {
                radians = head + body;
                return true;
            }
            havePose = true;
        }

        if (template != null && enabled() && player.TryGetModPlayer(template, out var part) &&
            tilt.GetValue(part) is float value && float.IsFinite(value)) {
            radians = value + body;
            return true;
        }
        radians = body;
        return havePose;
    }
}

public sealed class FanPlayer : ModPlayer
{
    internal bool Equipped, Visible;
    private const float Range = 14 * 16f;
    private const float StrongWind = 0.06f * 1.37f;
    private int speechTicks, syncCooldown;
    private float power, phase;
    private byte aim, sentAim;
    private int headSampleTicks;
    private int aimCooldown, refreshAim;
    internal Vector2 Direction => axis * Player.direction;
    private Vector2 axis = Vector2.UnitX;
    internal int RotorFrame => (int)phase;

    public override void ResetEffects() => Equipped = Visible = false;

    public override void UpdateDead() => Stop();

    public override void PlayerDisconnect() => Stop();

    private void Stop()
    {
        speechTicks = syncCooldown = 0;
        phase = power = 0;
        aim = sentAim = 0;
        axis = Vector2.UnitX;
        headSampleTicks = 0;
        aimCooldown = refreshAim = 0;
    }

    // Called locally for speech, or on the server after validating a voice frame.
    // Listeners may have muted the speaker, so air movement has its own short pulse.
    internal void Speak()
    {
        if (!Equipped || !Player.active || Player.DeadOrGhost) return;
        speechTicks = 14;
        if (Main.netMode != NetmodeID.Server || syncCooldown > 0) return;
        syncCooldown = 6;
        SendFan(true);
    }

    // One turn in 256 steps. Exact cardinals prevent a vertical gust from drifting
    // sideways or horizontal wind from accidentally counteracting gravity.
    internal void SetAim(byte angle)
    {
        if (!Equipped || Player.DeadOrGhost || aim == angle) return;
        aim = angle;
        axis = angle switch {
            0 => Vector2.UnitX, 64 => Vector2.UnitY,
            128 => -Vector2.UnitX, 192 => -Vector2.UnitY,
            _ => (angle * (MathHelper.TwoPi / 256f)).ToRotationVector2()
        };
    }

    // Some movement mods set headRotation only in ModifyDrawInfo. Observe it
    // during the world draw, without changing the player or the head sprite.
    internal void ObserveHead()
    {
        ApplyRotation(Player.headRotation + Player.fullRotation);
        headSampleTicks = 5;
    }

    private void ApplyRotation(float rotation)
    {
        if (!float.IsFinite(rotation)) return;
        SetAim(unchecked((byte)(int)MathF.Round(rotation * (256f / MathHelper.TwoPi))));
    }

    private void UpdateAim()
    {
        if (Main.netMode != NetmodeID.Server) {
            if (Player.whoAmI != Main.myPlayer) return;
            if (ModContent.GetInstance<FanHeadSource>().TryRotation(Player, out float rotation))
                ApplyRotation(rotation);
            else if (headSampleTicks > 0)
                headSampleTicks--;
            else
                ApplyRotation(Player.headRotation + Player.fullRotation);
            if (Main.netMode == NetmodeID.SinglePlayer) return;
        }
        if (refreshAim > 0) refreshAim--;
        if (aimCooldown > 0) aimCooldown--;
        // Coalesce turns to at most 15 per second. Refresh for new observers.
        if (aimCooldown == 0 && (sentAim != aim || (aim != 0 && refreshAim == 0))) SendFan(false);
    }

    private void SendFan(bool pulse)
    {
        sentAim = aim;
        aimCooldown = 4;
        refreshAim = 60;
        using var packet = Mod.GetPacket();
        if (Main.netMode == NetmodeID.MultiplayerClient) {
            packet.Write((byte)Message.Fan);
            packet.Write(aim);
            packet.Send();
            return;
        }
        packet.Write((byte)Message.Fan);
        packet.Write((byte)Player.whoAmI);
        packet.Write(aim);
        packet.Write(pulse);
        foreach (var target in Main.ActivePlayers) {
            if (target != Player && Netplay.Clients[target.whoAmI].State == 10 &&
                Vector2.DistanceSquared(target.Center, Player.Center) < 2400f * 2400f)
                packet.Send(target.whoAmI);
        }
    }

    private Vector2 Origin => Player.RotatedRelativePoint(Player.MountedCenter -
        new Vector2(0, 12 * Player.gravDir), false, false);

    internal bool Reaches(Entity target)
    {
        if (target == Player || !target.active || !Equipped || power <= 0 || Player.DeadOrGhost) return false;
        Vector2 origin = Origin;
        Vector2 direction = Direction;
        float distance = Vector2.Dot(target.Center - origin, direction);
        if (distance <= 0 || distance > Range) return false;
        // Check the nearest point of the hitbox to the wind axis, including
        // characters whose head, but not center, intersects a diagonal stream.
        Vector2 center = origin + direction * distance;
        Vector2 hit = Vector2.Clamp(center, target.position, target.BottomRight - Vector2.One);
        float radius = 12 + distance * 0.14f;
        return Vector2.DistanceSquared(hit, center) <= radius * radius &&
            Collision.CanHitLine(origin, 1, 1, hit, 1, 1);
    }

    private static float PushAxis(float speed, float amount, float force, float resistance)
    {
        if (Math.Abs(amount) < 0.0001f) return speed;
        int sign = Math.Sign(amount);
        float cap = 3.3f * Math.Abs(amount);
        if (speed * sign >= cap) return speed;
        return sign * Math.Min(cap, speed * sign + force * Math.Abs(amount) + resistance);
    }

    private static void Push(Entity target, Vector2 wind, float drag, float gravity)
    {
        if (wind == Vector2.Zero) return;
        float force = StrongWind * (target.velocity.Y == 0 ? 1 : 1.5f);
        target.velocity.X = PushAxis(target.velocity.X, wind.X, force,
            target.velocity.X * wind.X >= 0 ? drag : 0);
        // Cancel this tick's gravity only when blowing against it. Gravity would
        // otherwise overwhelm the sandstorm acceleration even at full power.
        target.velocity.Y = PushAxis(target.velocity.Y, wind.Y, force,
            wind.Y * gravity < 0 ? Math.Abs(gravity) : 0);
    }

    public override void PreUpdateMovement()
    {
        // Each client simulates its own character. Normal position sync carries it
        // back to the server; no client can send a target or an arbitrary velocity.
        if (Player.whoAmI != Main.myPlayer || Player.DeadOrGhost || Player.isLockedToATile ||
            Player.grappling[0] >= 0 || Player.pulley) return;
        Vector2 wind = Vector2.Zero;
        foreach (var source in Main.ActivePlayers) {
            if (source == Player) continue;
            var fan = source.GetModPlayer<FanPlayer>();
            if (fan.Reaches(Player)) wind += fan.power * fan.Direction;
        }
        if (wind.LengthSquared() > 1f) wind.Normalize();
        Push(Player, wind, Player.controlLeft || Player.controlRight ? 0 : Player.runSlowdown,
            Player.gravity * Player.gravDir);
    }

    public override void PostUpdate()
    {
        if (!Equipped || Player.DeadOrGhost) {
            Stop();
            return;
        }
        UpdateAim();
        if (syncCooldown > 0) syncCooldown--;
        power = Math.Clamp(power + (speechTicks > 0 ? 0.09f : -0.055f), 0f, 1f);
        if (speechTicks > 0) speechTicks--;
        if (power <= 0) return;
        phase = (phase + power * 3.2f) % 24f;

        if (!Main.dedServ && Main.GameUpdateCount % 2 == 0 && !Player.invis) {
            Vector2 origin = Origin;
            Vector2 axis = Direction;
            Vector2 side = new(-axis.Y, axis.X);
            var start = origin + 12 * axis + side * Main.rand.Next(-9, 10);
            if (Collision.CanHitLine(origin, 1, 1, start, 1, 1))
                Dust.NewDustPerfect(start, ModContent.DustType<FanGust>(),
                    axis * (5f + 5f * power) + side * Main.rand.NextFloat(-1.2f, 1.2f),
                    Scale: power);
        }

        if (Main.netMode == NetmodeID.MultiplayerClient) return;
        foreach (var npc in Main.ActiveNPCs) {
            if (npc.boss || npc.knockBackResist <= 0 || npc.dontTakeDamage || npc.realLife >= 0 || !Reaches(npc))
                continue;
            Vector2 previous = npc.velocity;
            Push(npc, Direction * (power * Math.Min(npc.knockBackResist, 1f)), 0.22f,
                npc.noGravity ? 0f : npc.gravity);
            if (previous != npc.velocity && Main.GameUpdateCount % 10 == 0) npc.netUpdate = true;
        }
    }

    public override void HideDrawLayers(PlayerDrawSet drawInfo)
    {
        if (!Visible || Player.DeadOrGhost) return;
        PlayerDrawLayers.HairBack.Hide();
        PlayerDrawLayers.HeadBack.Hide();
        PlayerDrawLayers.Head.Hide();
        PlayerDrawLayers.FaceAcc.Hide();
    }
}

public sealed class FanHeadLayer : PlayerDrawLayer
{
    public override bool IsHeadLayer => true;
    public override Transformation Transform => PlayerDrawLayers.TorsoGroup;
    public override Position GetDefaultPosition() => new Between(PlayerDrawLayers.Head, PlayerDrawLayers.FinchNest);

    protected override void Draw(ref PlayerDrawSet info)
    {
        var p = info.drawPlayer;
        if (!p.TryGetModPlayer<FanPlayer>(out var fan) || p.DeadOrGhost) return;
        if (fan.Equipped && !Main.gameMenu && !info.headOnlyRender && info.shadow == 0f &&
            p.whoAmI == Main.myPlayer && p == Main.LocalPlayer)
            fan.ObserveHead();
        if (!fan.Visible || p.invis || p.bodyFrame.Height <= 0) return;
        int row = p.bodyFrame.Y / p.bodyFrame.Height;
        if ((uint)row >= Main.OffsetsPlayerHeadgear.Length) return;
        var texture = ModContent.Request<Texture2D>("ResonanceVoice/AirheadRotor",
            ReLogic.Content.AssetRequestMode.ImmediateLoad).Value;
        var top = (info.Position - Main.screenPosition + new Vector2(p.width / 2 - p.bodyFrame.Width / 2,
            p.height - p.bodyFrame.Height + 4)).Floor() + p.headPosition;
        float y = 4 + Main.OffsetsPlayerHeadgear[row].Y;
        if ((info.playerEffect & SpriteEffects.FlipVertically) != 0) y = p.bodyFrame.Height - 32 - y;
        var offset = new Vector2((p.bodyFrame.Width - 32) / 2, y);
        info.DrawDataCache.Add(new DrawData(texture, top + info.headVect,
            new Rectangle(0, 32 * fan.RotorFrame, 32, 32), info.colorArmorHead,
            p.headRotation, info.headVect - offset, 1f, info.playerEffect, 0f));
    }
}

public sealed class FanGust : ModDust
{
    public override string Texture => "ResonanceVoice/Airhead";

    public override bool Update(Dust dust)
    {
        dust.position += dust.velocity;
        dust.alpha += 12;
        if (dust.alpha >= 255 || Collision.SolidCollision(dust.position, 2, 2)) dust.active = false;
        return false;
    }

    public override bool PreDraw(Dust dust)
    {
        var ink = new Color(172, 239, 245) * ((255 - dust.alpha) / 255f * dust.scale * 0.65f);
        var unit = TextureAssets.MagicPixel.Value;
        float angle = dust.velocity.ToRotation();
        for (int i = 0; i < 3; i++)
            Main.spriteBatch.Draw(unit, dust.position - Main.screenPosition - dust.velocity * (0.5f * i),
                new Rectangle(0, 0, 1, 1), ink * (1 - 0.3f * i), angle, Vector2.Zero,
                new Vector2(dust.velocity.Length() * 0.5f, i == 0 ? 2 : 1), SpriteEffects.None, 0f);
        return false;
    }
}