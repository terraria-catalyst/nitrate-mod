using System;
using System.Diagnostics;
using Daybreak.Common.Rendering;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Nitrate.API.Tiles;
using Nitrate.Core;
using Terraria;

namespace Nitrate.Optimizations;

internal sealed class WallChunkCollection : ChunkCollection
{
    public override bool ApplyOverride => false;

    public override void PopulateChunk(Point key)
    {
        if (!Loaded.TryGetValue(key, out var chunk))
        {
            return;
        }

        var target = chunk.RenderTarget;

        chunk.AnimatedPoints.Clear();

        var device = Main.graphics.GraphicsDevice;

        using (target.Scope(clearColor: Color.Transparent))
        {
            Vector2 chunkPositionWorld = new(key.X * ChunkSystem.ChunkSize, key.Y * ChunkSystem.ChunkSize);

            var sizeTiles = ChunkSystem.ChunkSize / 16;

            Point chunkPositionTile = new((int)chunkPositionWorld.X / 16, (int)chunkPositionWorld.Y / 16);

            Main.tileBatch.Begin();

            Main.spriteBatch.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.PointClamp,
                DepthStencilState.None,
                RasterizerState.CullNone
            );

            for (var i = -1; i < sizeTiles + 1; i++)
            {
                for (var j = -1; j < sizeTiles + 1; j++)
                {
                    var tileX = chunkPositionTile.X + i;
                    var tileY = chunkPositionTile.Y + j;

                    if (!WorldGen.InWorld(tileX, tileY))
                    {
                        continue;
                    }

                    var tile = Framing.GetTileSafely(tileX, tileY);

                    if (AnimatedTileRegistry.IsWallPossiblyAnimated(tile.WallType))
                    {
                        chunk.AnimatedPoints.Add(new AnimatedPoint(tileX, tileY, AnimatedPointType.AnimatedTile));
                    }
                    else
                    {
                        // Main.spriteBatch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(tileX * 16 - (int)chunkPositionWorld.X, tileY * 16 - (int)chunkPositionWorld.Y, 16, 16), Color.Yellow);
                        ModifiedTileDrawing.DrawSingleWall(false, tileX, tileY, chunkPositionWorld);
                    }
                }
            }

            Main.tileBatch.End();
            Main.spriteBatch.End();
        }
    }

    public override void DrawChunksToChunkTarget(GraphicsDevice device)
    {
        if (ScreenTarget is null)
        {
            return;
        }

        using (ScreenTarget.Scope(clearColor: Color.Transparent))
        {
            Main.spriteBatch.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.PointClamp,
                DepthStencilState.None,
                RasterizerState.CullNone,
                null
            );

            var screenPosition = Main.screenPosition;

            Rectangle screenArea = new((int)screenPosition.X, (int)screenPosition.Y, Main.screenWidth, Main.screenHeight);
            {
                screenArea.Inflate(40 * 16, 40 * 16);
            }

            foreach (var key in Loaded.Keys)
            {
                var chunk = Loaded[key];
                var target = chunk.RenderTarget;

                Rectangle chunkArea = new(key.X * ChunkSystem.ChunkSize, key.Y * ChunkSystem.ChunkSize, target.Width, target.Height);

                if (!chunkArea.Intersects(screenArea))
                {
                    continue;
                }

                // This should never happen, something catastrophic happened if it did.
                // The check here is because rendering disposed targets generally has strange behaviour and doesn't always throw exceptions.
                // Therefore this check needs to be made as it's more robust.
                if (target.IsDisposed)
                {
                    throw new Exception("Attempted to render a disposed chunk.");
                }

                Main.spriteBatch.Draw(target, new Vector2(chunkArea.X, chunkArea.Y) - screenPosition + new Vector2(Main.offScreenRange), Color.White);
            }

            Main.spriteBatch.End();
        }
    }

    public void DoRenderWalls(GraphicsDevice graphicsDevice, RenderTarget2D? screenSizeLightingBuffer, RenderTarget2D? screenSizeOverrideBuffer, WrapperShaderData<Assets.Effects.LightMapRenderer.Parameters> lightMapShader)
    {
        var startTimestamp = Stopwatch.GetTimestamp();

        var offscreenRange = new Vector2(Main.drawToScreen ? 0 : Main.offScreenRange);

        Main.tileBatch.End();
        using (Main.spriteBatch.Scope())
        {
            RemoveOutOfBoundsAndPopulate();
            DrawChunksToChunkTarget(graphicsDevice);
            RenderChunksWithLighting(screenSizeLightingBuffer, screenSizeOverrideBuffer, lightMapShader, offscreenRange);
        }

        Main.tileBatch.Begin();

        foreach (var key in Loaded.Keys)
        {
            var chunk = Loaded[key];

            foreach (var wallPoint in chunk.AnimatedPoints)
            {
                if (wallPoint.Type != AnimatedPointType.AnimatedTile)
                {
                    continue;
                }

                // ModifiedWallDrawing.DrawSingleWallMostlyUnmodified(wallPoint.X, wallPoint.Y, new Vector2(key.X * ChunkSystem.CHUNK_SIZE, key.Y * ChunkSystem.CHUNK_SIZE));
                // Main.spriteBatch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(wallPoint.X * 16 - (int)Main.screenPosition.X, wallPoint.Y * 16 - (int)Main.screenPosition.Y, 16, 16), Color.Red);
                ModifiedTileDrawing.DrawSingleWall(true, wallPoint.X, wallPoint.Y, Main.screenPosition - offscreenRange);
            }
        }

        TimeLogger.DrawTime(2, (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency);
    }
}
