using System;
using System.IO;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace ResonanceVoice;

// Aggregate 20 ms voice frames. Scan monsters at most six times per second,
// independent of how many people receive a transmission.
public sealed class MonsterHearing : ModSystem
{
    private readonly byte[] peaks = new byte[Main.maxPlayers];
    private bool pending;

    internal static void Report(Player player, byte level)
    {
        if (Main.netMode == NetmodeID.MultiplayerClient || level is < 1 or > 3 ||
            !VoiceServerConfig.Instance.MonstersHearPlayers || !player.active ||
            player.DeadOrGhost || Silencer.Active(player)) return;
        var system = ModContent.GetInstance<MonsterHearing>();
        int slot = player.whoAmI;
        system.peaks[slot] = Math.Max(system.peaks[slot], level);
        system.pending = true;
    }

    internal void Forget(int slot) => peaks[slot] = 0;

    public override void OnWorldUnload()
    {
        Array.Clear(peaks);
        pending = false;
    }

    public override void PreUpdateNPCs()
    {
        if (!pending || Main.GameUpdateCount % 10 != 0) return;
        Listen();
    }

    private void Listen()
    {
        pending = false;
        Span<(int slot, float radius)> sources = stackalloc (int, float)[Main.maxPlayers];
        int count = 0;
        for (int i = 0; i < peaks.Length; i++) {
            byte level = peaks[i];
            if (level == 0) continue;
            peaks[i] = 0;
            var p = Main.player[i];
            if (!p.active || p.DeadOrGhost || Silencer.Active(p)) continue;
            float radius = level switch { 1 => 12, 2 => 24, _ => 40 };
            sources[count++] = (i, radius * 16f);
        }
        if (count == 0 || Main.netMode == NetmodeID.MultiplayerClient ||
            !VoiceServerConfig.Instance.MonstersHearPlayers) return;

        foreach (var npc in Main.ActiveNPCs) {
            if (!HeardVoice.Eligible(npc) || !npc.TryGetGlobalNPC(out HeardVoice hearing)) continue;
            int best = -1;
            float score = 1f;
            foreach (var (slot, radius) in sources[..count]) {
                float d2 = Vector2.DistanceSquared(npc.Center, Main.player[slot].Center);
                if (d2 > radius * radius) continue;
                // Favour a nearby voice, but let a louder one carry farther.
                float relative = d2 / (radius * radius);
                if (slot == hearing.Target) relative *= 0.75f;
                if (relative > score) continue;
                score = relative;
                best = slot;
            }
            if (best >= 0) hearing.Alert(npc, best);
        }
    }
}

public sealed class HeardVoice : GlobalNPC
{
    private const int Memory = 150;
    public override bool InstancePerEntity => true;
    internal int Target { get; private set; } = -1;
    private byte ticks;
    private int sinceSync;

    public override void Load() => On_NPC.TargetClosest += ChooseTarget;

    internal static bool Eligible(NPC npc) =>
        npc.active && !npc.boss && !npc.friendly && !npc.townNPC && !npc.immortal &&
        !npc.dontTakeDamage && npc.realLife < 0 && npc.damage > 0 && npc.CanBeChasedBy();

    internal void Alert(NPC npc, int slot)
    {
        if (Target != slot || sinceSync >= 90) {
            if (Main.netMode == NetmodeID.Server) npc.netUpdate = true;
            sinceSync = 0;
        }
        Target = slot;
        ticks = Memory;
    }

    private bool Valid(NPC npc) =>
        ticks > 0 && Target >= 0 && VoiceServerConfig.Instance.MonstersHearPlayers &&
        Eligible(npc) && Main.player[Target].active && !Main.player[Target].DeadOrGhost;

    // Many vanilla enemies call TargetClosest again inside AI. Keep the chosen
    // target for that call without moving the NPC or replacing its movement AI.
    private static void ChooseTarget(On_NPC.orig_TargetClosest orig, NPC npc, bool faceTarget)
    {
        if (npc.TryGetGlobalNPC(out HeardVoice heard) && heard.Valid(npc))
            heard.Focus(npc, faceTarget);
        else
            orig(npc, faceTarget);
    }

    private void Focus(NPC npc, bool face)
    {
        npc.target = Target;
        var player = Main.player[Target];
        npc.targetRect = player.Hitbox;
        if (!face) return;
        npc.direction = player.Center.X >= npc.Center.X ? 1 : -1;
        npc.directionY = player.Center.Y >= npc.Center.Y ? 1 : -1;
    }

    public override bool PreAI(NPC npc)
    {
        if (Target < 0) return true;
        if (!Valid(npc)) {
            Target = -1;
            ticks = 0;
            if (Main.netMode == NetmodeID.Server) npc.netUpdate = true;
            if (Eligible(npc)) npc.TargetClosest();
            return true;
        }
        Focus(npc, true);
        sinceSync++;
        return true;
    }

    public override void PostAI(NPC npc)
    {
        if (ticks > 0) ticks--;
    }

    public override void SendExtraAI(NPC npc, BitWriter bits, BinaryWriter writer)
    {
        bits.WriteBit(ticks > 0);
        if (ticks == 0) return;
        writer.Write((byte)Target);
        writer.Write(ticks);
    }

    public override void ReceiveExtraAI(NPC npc, BitReader bits, BinaryReader reader)
    {
        bool heard = bits.ReadBit();
        Target = heard ? reader.ReadByte() : -1;
        ticks = heard ? reader.ReadByte() : (byte)0;
        if (Target >= Main.maxPlayers) {
            Target = -1;
            ticks = 0;
        }
    }
}
