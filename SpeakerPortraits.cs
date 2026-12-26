using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;

namespace ResonanceVoice;

// Render the four visible heads in Terraria's offscreen pass. Only the final
// sprite belongs to the HUD, using the same batch and transform as the row.
internal sealed class SpeakerPortraits : ARenderTargetContentByRequest
{
    internal const int Capacity = 4;
    private const int Cell = 56;
    private readonly Player[] requested = new Player[Capacity], rendered = new Player[Capacity];

    internal void Draw(Player player, int row, int centerX, int centerY)
    {
        requested[row] = player;
        Request();
        if (!IsReady || _target == null || _target.IsDisposed) return;
        // A speaker can move to another row between preparation and drawing.
        int slot = Array.IndexOf(rendered, player);
        if (slot < 0) return;
        Main.spriteBatch.Draw(_target, new Rectangle(centerX - 18, centerY - 18, 36, 36),
            new Rectangle(slot * Cell + 8, 8, 40, 40), Color.White);
    }

    protected override void HandleUseReqest(GraphicsDevice device, SpriteBatch batch)
    {
        PrepareARenderTarget_AndListenToEvents(ref _target, device, Cell * Capacity, Cell,
            RenderTargetUsage.PreserveContents);
        Array.Clear(rendered);
        device.SetRenderTarget(_target);
        try {
            device.Clear(Color.Transparent);
            batch.Begin(SpriteSortMode.Immediate, BlendState.AlphaBlend, SamplerState.PointClamp,
                DepthStencilState.None, RasterizerState.CullCounterClockwise);
            try {
                for (int i = 0; i < Capacity; i++) {
                    var player = requested[i];
                    if (player == null || !player.active) continue;
                    DrawFixedHead(player, new Vector2(i * Cell + Cell / 2, Cell / 2));
                    rendered[i] = player;
                }
            }
            finally { batch.End(); }
            _wasPrepared = true;
        }
        finally {
            Array.Clear(requested);
            device.SetRenderTarget(null);
        }
    }

    private static void DrawFixedHead(Player player, Vector2 center)
    {
        int direction = player.direction;
        float rotation = player.headRotation;
        try {
            player.direction = 1;
            player.headRotation = 0f;
            Main.PlayerRenderer.DrawPlayerHead(Main.Camera, player, center, 1f, 1f, Main.teamColor[player.team]);
        }
        finally {
            player.direction = direction;
            player.headRotation = rotation;
        }
    }

    internal void Release()
    {
        Main.ContentThatNeedsRenderTargets.Remove(this);
        _target?.Dispose();
        Reset();
        Array.Clear(requested);
        Array.Clear(rendered);
    }
}
