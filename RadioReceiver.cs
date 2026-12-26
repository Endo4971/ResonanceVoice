using System;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria.GameContent;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.ObjectData;
using static ResonanceVoice.Core.VoiceRules;

namespace ResonanceVoice;

public sealed class RadioReceiver : ModItem
{
    public override void SetDefaults()
    {
        Item.DefaultToPlaceableTile(ModContent.TileType<RadioReceiverTile>());
        Item.width = Item.height = 32;
        Item.rare = ItemRarityID.Blue;
        Item.value = Item.sellPrice(silver: 3);
    }

    public override void AddRecipes() => CreateRecipe()
        .AddIngredient(ItemID.IronBar, 5)
        .AddIngredient(ItemID.Wood, 20)
        .AddTile(TileID.WorkBenches)
        .Register();
}

public class RadioReceiverTile : ModTile
{
    private bool Microphone => this is RadioMicrophoneTile;
    private ReceiverEntity Prototype => Microphone ? ModContent.GetInstance<RadioMicrophoneEntity>()
        : ModContent.GetInstance<ReceiverEntity>();
    private ModItem DeviceItem => Microphone ? ModContent.GetInstance<RadioMicrophone>()
        : ModContent.GetInstance<RadioReceiver>();
    public override void SetStaticDefaults()
    {
        Main.tileFrameImportant[Type] = true;
        Main.tileNoAttach[Type] = true;
        TileObjectData.newTile.CopyFrom(TileObjectData.Style2x2);
        TileObjectData.newTile.CoordinateHeights = new[] { 16, 16 };
        TileObjectData.newTile.HookPostPlaceMyPlayer =
            Prototype.Generic_HookPostPlaceMyPlayer;
        TileObjectData.addTile(Type);
        DustType = DustID.WoodFurniture;
        AddMapEntry(Microphone ? new Color(74, 207, 192) : new Color(211, 140, 72), DeviceItem.DisplayName);
    }

    public override void KillMultiTile(int i, int j, int frameX, int frameY) =>
        Prototype.Kill(i, j);

    private static ReceiverEntity FindBox(int i, int j)
    {
        Tile tile = Main.tile[i, j];
        return ReceiverEntity.At(i - tile.TileFrameX / 18 % 2, j - tile.TileFrameY / 18 % 2);
    }

    public override void PostDraw(int i, int j, SpriteBatch spriteBatch)
    {
        Tile tile = Main.tile[i, j];
        // The LED is inset in the tuning scale or microphone stand.
        if (tile.TileFrameX != 18 || tile.TileFrameY != 18 || tile.IsTileInvisible ||
            ReceiverEntity.At(i - 1, j - 1) is not ReceiverEntity device) return;
        int pad = Main.drawToScreen ? 0 : Main.offScreenRange;
        int x = i * 16 + (Microphone ? 2 : 8) - (int)Main.screenPosition.X + pad;
        int y = j * 16 + (Microphone ? 10 : 0) - (int)Main.screenPosition.Y + pad;
        var pixel = TextureAssets.MagicPixel.Value;
        bool on = Microphone ? device.CanTransmit : device.HasOutput;
        Color lens = on ? new Color(48, 222, 115) : new Color(233, 59, 51);
        spriteBatch.Draw(pixel, new Rectangle(x, y, 4, 4), lens * 0.38f);
        spriteBatch.Draw(pixel, new Rectangle(x, y + 1, 4, 2), lens);
        spriteBatch.Draw(pixel, new Rectangle(x, y + 1, 2, 1), Color.Lerp(lens, Color.White, 0.5f));
    }
    public override bool RightClick(int i, int j)
    {
        if (FindBox(i, j) is ReceiverEntity box)
            ModContent.GetInstance<VoiceSystem>().OpenReceiver(box);
        return true;
    }

    public override void MouseOver(int i, int j)
    {
        if (FindBox(i, j) is not ReceiverEntity box) return;
        Player player = Main.LocalPlayer;
        player.noThrow = 2;
        player.cursorItemIconEnabled = true;
        player.cursorItemIconID = DeviceItem.Type;
        player.cursorItemIconText = VoiceServerConfig.Instance.AllowRadio
            ? VoiceSystem.Text("Channel") + "  " + box.Channel.ToString("D4") + "   " + (box.Powered ? (Microphone ? VoiceSystem.Text("On") : box.Volume + "%") : VoiceSystem.Text("Off"))
            : VoiceSystem.RadioDisabledMessage;
    }
}

public class ReceiverEntity : ModTileEntity
{
    internal bool IsMicrophone => this is RadioMicrophoneEntity;
    internal int RadiusLimit => IsMicrophone ? 30 : MaxRadius;
    public ReceiverEntity() => RadiusTiles = IsMicrophone ? 12 : 30;
    internal const int MaxVolume = 200, MaxRadius = 90;
    internal int Volume { get; private set; } = 100;
    internal int RadiusTiles { get; private set; }
    internal bool Powered { get; private set; } = true;
    internal float Range => RadiusTiles * 16f;
    internal int Channel { get; private set; } = 1;
    internal Vector2 Center => new(Position.X * 16 + 16, Position.Y * 16 + 16);

    internal static ReceiverEntity At(int x, int y) =>
        ByPosition.TryGetValue(new Point16(x, y), out var entity) ? entity as ReceiverEntity : null;

    public override bool IsTileValidForEntity(int x, int y)
    {
        if (!WorldGen.InWorld(x, y, 1)) return false;
        Tile tile = Main.tile[x, y];
        return tile.HasTile && tile.TileType == (IsMicrophone ? ModContent.TileType<RadioMicrophoneTile>() : ModContent.TileType<RadioReceiverTile>()) &&
            tile.TileFrameX == 0 && tile.TileFrameY == 0;
    }

    internal bool WaveSideClear(int side)
    {
        // Position is the upper-left tile of the 2x2 case.
        int edge = Position.X + (side > 0 ? 1 : 0);
        for (int distance = 1; distance <= 2; distance++) {
            int x = edge + side * distance;
            for (int y = Position.Y; y <= Position.Y + 1; y++) {
                if (!WorldGen.InWorld(x, y, 0)) return false;
                Tile tile = Main.tile[x, y];
                if (tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] &&
                    !Main.tileSolidTop[tile.TileType]) return false;
            }
        }
        return true;
    }

    internal bool CanUse(Player player) => player.active && !player.dead &&
        Vector2.DistanceSquared(player.Center, Center) <= 10 * 16 * 10 * 16 &&
        At(Position.X, Position.Y) == this && IsTileValidForEntity(Position.X, Position.Y);

    internal bool HasOutput => !IsMicrophone && Powered && Volume > 0;
    internal bool CanTransmit => IsMicrophone && Powered && VoiceServerConfig.Instance.AllowsRoute(RadioRoute(Channel));

    internal bool PicksUp(Vector2 position) => CanTransmit &&
        Vector2.DistanceSquared(position, Center) <= Range * Range &&
        At(Position.X, Position.Y) == this && IsTileValidForEntity(Position.X, Position.Y);
    internal bool Matches(int route) => HasOutput && RadioMatches(route, RadioRoute(Channel)) &&
        VoiceServerConfig.Instance.AllowsRoute(RadioRoute(Channel));

    public override void SaveData(TagCompound tag)
    {
        tag["channel"] = Channel;
        tag["volume"] = Volume;
        tag["radius"] = RadiusTiles;
        tag["powered"] = Powered;
    }

    public override void LoadData(TagCompound tag)
    {
        Channel = tag.ContainsKey("channel") && tag.GetInt("channel") is >= 0 and <= MaxChannel
            ? tag.GetInt("channel") : 1;
        Volume = tag.ContainsKey("volume") ? Math.Clamp(tag.GetInt("volume"), 0, MaxVolume) : 100;
        RadiusTiles = tag.ContainsKey("radius") ? Math.Clamp(tag.GetInt("radius"), 1, RadiusLimit) : (IsMicrophone ? 12 : 30);
        Powered = !tag.ContainsKey("powered") || tag.GetBool("powered");
    }

    public override void NetSend(BinaryWriter writer)
    {
        writer.Write((ushort)Channel);
        writer.Write((byte)Volume);
        writer.Write((byte)RadiusTiles);
        writer.Write(Powered);
    }

    public override void NetReceive(BinaryReader reader)
    {
        int channel = reader.ReadUInt16(), volume = reader.ReadByte(), radius = reader.ReadByte();
        bool powered = reader.ReadBoolean();
        if (channel <= MaxChannel && volume <= MaxVolume && radius >= 1 && radius <= RadiusLimit) {
            (Channel, Volume, RadiusTiles, Powered) = (channel, volume, radius, powered);
            if (!IsMicrophone && Main.netMode == NetmodeID.MultiplayerClient)
                ModContent.GetInstance<VoiceSystem>()?.InvalidateWaveIndex();
        }
    }

    internal void Tune(Player player, int channel, int volume, int radius, bool powered)
    {
        if (channel < 0 || channel > MaxChannel || volume is < 0 or > MaxVolume || radius < 1 || radius > RadiusLimit ||
            !VoiceServerConfig.Instance.AllowRadio || (channel == 0 && !VoiceServerConfig.Instance.AllowBroadcast && (powered || Channel != 0)) ||
            !CanUse(player) || (Channel, Volume, RadiusTiles, Powered) == (channel, volume, radius, powered)) return;
        if (IsMicrophone) volume = 100;
        if (Main.netMode == NetmodeID.MultiplayerClient) {
            using var packet = Mod.GetPacket();
            packet.Write((byte)Core.Message.TuneBox);
            packet.Write(Position.X);
            packet.Write(Position.Y);
            packet.Write((ushort)channel);
            packet.Write((byte)volume);
            packet.Write((byte)radius);
            packet.Write(powered);
            packet.Send();
            return;
        }
        (Channel, Volume, RadiusTiles, Powered) = (channel, volume, radius, powered);
        if (Main.netMode == NetmodeID.Server)
            NetMessage.SendData(MessageID.TileEntitySharing, -1, -1, null, ID, Position.X, Position.Y);
    }
}
