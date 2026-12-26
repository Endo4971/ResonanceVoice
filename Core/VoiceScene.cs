using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace ResonanceVoice.Core;

internal enum VoiceScene : byte { Normal, Water, Cave, Whisper }

// The server selects the source acoustics and the weather at both radio endpoints.
internal static class SpeakerLocation
{
    // Terraria can keep dead set after a hardcore player becomes a ghost.
    internal static bool SpeechBlocked(Player player) =>
        player.ghost ? !VoiceServerConfig.Instance.AllowGhostVoice : player.dead;

    internal static bool CanTransmit(Player player, int route) =>
        !SpeechBlocked(player) && (!player.ghost || route == VoiceRules.Nearby) &&
        (route != VoiceRules.Nearby || !Silencer.Active(player));

    internal static bool InStorm(Player player)
    {
        if (player.dead || player.ghost) return false;
        // The biome flag also accounts for the reversed surface in remix worlds.
        if (player.ZoneSandstorm) return true;
        if (!Main.raining || Main.worldSurface <= 0 ||
            ((int)player.Center.Y >> 4) > Main.worldSurface) return false;

        // Snow turns precipitation into a blizzard. Use the server's weather
        // values for thunderstorms, not the local music selection or cloud alpha.
        return player.ZoneSnow || (Main.maxRaining >= 0.5f && System.Math.Abs(Main.windSpeedTarget) >= 0.4f);
    }

    internal static VoiceScene Detect(Player player, VoiceServerConfig rules)
    {
        if (player.ghost) return VoiceScene.Whisper;
        bool water = rules.SceneLevel(VoiceScene.Water) > 0 || rules.BubbleLevel > 0;
        bool cave = rules.SceneLevel(VoiceScene.Cave) > 0;
        if ((!water && !cave) || player.dead)
            return VoiceScene.Normal;
        // Sample the head, not Player.wet (which is true even for wet feet).
        Vector2 head = player.RotatedRelativePoint(player.MountedCenter -
            new Vector2(0, 12f * player.gravDir), false, false);
        int x = (int)head.X >> 4, y = (int)head.Y >> 4;
        if (!WorldGen.InWorld(x, y, 1)) return VoiceScene.Normal;
        Tile cell = Main.tile[x, y];
        if (cell.LiquidType == LiquidID.Water && cell.LiquidAmount > 0 &&
            head.Y >= (y + 1) * 16f - cell.LiquidAmount * (16f / 255f))
            return water ? VoiceScene.Water : VoiceScene.Normal;

        if (!cave || Main.worldSurface <= 0 || y <= Main.worldSurface ||
            y >= Main.UnderworldLayer || !WorldGen.InWorld(x, y, 6))
            return VoiceScene.Normal;
        return Sheltered(x, y) ? VoiceScene.Normal : VoiceScene.Cave;
    }

    private static bool Sheltered(int x, int y)
    {
        // Sample the room around the head, including gaps in ruined cabin walls.
        // Avoid Terraria's housing check: it requires valid NPC furniture and
        // would reject damaged cabins. A bare mine platform is not a room.
        int walls = 0, beams = 0, fittings = 0, roof = 0, floor = 0;
        for (int dy = -4; dy <= 4; dy++) {
            for (int dx = -4; dx <= 4; dx++) {
                Tile tile = Main.tile[x + dx, y + dy];
                ushort wall = tile.WallType;
                if (dx is >= -2 and <= 2 && dy is >= -2 and <= 2 &&
                    (Main.wallHouse[wall] || wall is WallID.Planked or WallID.Wood or WallID.BorealWood)) {
                    if (++walls >= 6) return true;
                }
                if (!tile.HasUnactuatedTile) continue;
                switch (tile.TileType) {
                    case TileID.WoodenBeam or TileID.BorealBeam or TileID.RichMahoganyBeam or TileID.MushroomBeam:
                        beams++;
                        break;
                    case TileID.ClosedDoor or TileID.OpenDoor or TileID.Chairs or TileID.Tables or
                         TileID.WorkBenches or TileID.Bookcases or TileID.Containers:
                        fittings++;
                        break;
                    case TileID.WoodBlock or TileID.BorealWood or TileID.RichMahogany or TileID.PalmWood or
                         TileID.Ebonwood or TileID.Shadewood or TileID.Pearlwood or TileID.AshWood or
                         TileID.GrayBrick or TileID.RedBrick:
                        if (dy < 0) roof++;
                        if (dy > 0) floor++;
                        break;
                }
            }
        }
        return (walls >= 2 && (beams >= 2 || fittings >= 2 || roof >= 3)) ||
            (roof >= 3 && (floor >= 3 || fittings >= 2 || beams >= 2)) ||
            (beams >= 3 && fittings >= 2);
    }
}
