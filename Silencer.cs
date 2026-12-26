using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace ResonanceVoice;

public sealed class Silencer : ModItem
{
    public override void SetDefaults()
    {
        Item.width = Item.height = 32;
        Item.accessory = true;
        Item.hasVanityEffects = true;
        Item.rare = ItemRarityID.Blue;
        Item.value = Item.sellPrice(silver: 10);
    }

    public override void AddRecipes() => CreateRecipe()
        .AddIngredient(ItemID.Silk, 5)
        .AddRecipeGroup(RecipeGroupID.IronBar, 2)
        .AddTile(TileID.Anvils)
        .Register();

    public override void UpdateAccessory(Player player, bool hideVisual)
    {
        var voice = player.GetModPlayer<VoicePlayer>();
        voice.Silenced = true;
        voice.ShowMuzzle |= !hideVisual;
    }

    public override void UpdateVanity(Player player) =>
        player.GetModPlayer<VoicePlayer>().ShowMuzzle = true;

    internal static bool Active(Player player) =>
        player.TryGetModPlayer<VoicePlayer>(out var voice) && voice.Silenced;
}
