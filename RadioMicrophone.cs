using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace ResonanceVoice;

public sealed class RadioMicrophone : ModItem
{
    public override void SetDefaults()
    {
        Item.DefaultToPlaceableTile(ModContent.TileType<RadioMicrophoneTile>());
        Item.width = Item.height = 32;
        Item.rare = ItemRarityID.Blue;
        Item.value = Item.sellPrice(silver: 3);
    }

    public override void AddRecipes() => CreateRecipe()
        .AddRecipeGroup(RecipeGroupID.IronBar, 5)
        .AddIngredient(ItemID.Wood, 20)
        .AddTile(TileID.WorkBenches)
        .Register();
}

// Same footprint, controls and save format as the speaker. Distinct entity
// types keep microphones out of the receiver count and audio output path.
public sealed class RadioMicrophoneTile : RadioReceiverTile { }
public sealed class RadioMicrophoneEntity : ReceiverEntity { }
