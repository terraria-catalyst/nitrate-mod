using System;
using System.Diagnostics;
using Daybreak.Common.Rendering;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Nitrate.API.Listeners;
using Nitrate.API.Tiles;
using Nitrate.Core;
using Terraria;
using Terraria.GameContent;
using Terraria.GameContent.Drawing;
using Terraria.GameContent.Liquid;
using Terraria.Graphics.Capture;

namespace Nitrate.Optimizations;

internal sealed class TileChunkCollection : ChunkCollection
{
    private DynamicTileVisibilityListener.VisibilityType dynamicVisibilityTypes;

    public TileChunkCollection()
    {
        DynamicTileVisibilityListener.OnVisibilityChange += TrackTileVisibility;
    }

    public bool SolidLayer { get; init; }

    private static bool ContainsTooManyAnimatedPoints { get; set; }

    private static int CheckAnimatedPointsTimer { get; set; } = CheckAnimatedPointsDefaultTime;

    private static int CheckAnimatedPointsDefaultTime => 60 * 3 / 4;

    private static int ArbitraryAnimatedTileThreshold => 4096;

    public override void PopulateChunk(Point key)
    {
        if (!Loaded.TryGetValue(key, out var chunk))
        {
            return;
        }

        var target = chunk.RenderTarget;

        Vector2 chunkPositionWorld = new(key.X * ChunkSystem.ChunkSize, key.Y * ChunkSystem.ChunkSize);

        var sizeTiles = ChunkSystem.ChunkSize / 16;

        Point chunkPositionTile = new((int)chunkPositionWorld.X / 16, (int)chunkPositionWorld.Y / 16);

        // Tiles with frameX == -1 are not framed yet and would bake as
        // garbage (holes). Pre-scan BEFORE clearing the target: retry a
        // bounded number of times while keeping the previous content visible,
        // since WorldGen frames pending tiles within a few ticks and every
        // TileFrame re-invalidates the chunk for a fresh bake. The budget
        // counts bake attempts, not offending tiles (a single sync can leave
        // dozens of unframed tiles in one chunk).
        //
        // Only ACTIVE tiles count: WorldGen.KillTile permanently marks killed
        // (inactive) tiles with frameX == -1, and those must never trigger a
        // retry - they would keep chunks in the retry loop forever.
        //
        // AnimatedPoints must NOT be cleared during retries either: trees,
        // vines etc. are drawn every frame from them, and wiping them would
        // make background objects vanish until the bake succeeds.
        var hasUnframedTiles = false;

        for (var i = 0; i < sizeTiles && !hasUnframedTiles; i++)
        {
            for (var j = 0; j < sizeTiles; j++)
            {
                var scanTile = Framing.GetTileSafely(chunkPositionTile.X + i, chunkPositionTile.Y + j);

                if (scanTile.HasTile && scanTile.frameX == -1)
                {
                    hasUnframedTiles = true;

                    break;
                }
            }
        }

        if (hasUnframedTiles)
        {
            FailedPopulations.TryGetValue(key, out var attempts);

            if (attempts < 30)
            {
                FailedPopulations[key] = (byte)(attempts + 1);
                NeedsRePopulating.Add(key);

                return;
            }
        }

        FailedPopulations.Remove(key);

        chunk.AnimatedPoints.Clear();

        using (target.Scope(clearColor: Color.Transparent))
        {
            Main.tileBatch.Begin();

            Main.spriteBatch.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.PointClamp,
                DepthStencilState.None,
                RasterizerState.CullNone
            );

            for (var i = 0; i < sizeTiles; i++)
            {
                for (var j = 0; j < sizeTiles; j++)
                {
                    var tileX = chunkPositionTile.X + i;
                    var tileY = chunkPositionTile.Y + j;

                    if (!WorldGen.InWorld(tileX, tileY))
                    {
                        continue;
                    }

                    var tile = Framing.GetTileSafely(tileX, tileY);

                    // Unframed tiles bake as garbage; they are re-baked once
                    // WorldGen frames them (which raises TileFrame).
                    if (tile.frameX == -1)
                    {
                        continue;
                    }

                    if (!tile.HasTile || Main.instance.TilesRenderer.IsTileDrawLayerSolid(tile.type) != SolidLayer)
                    {
                        continue;
                    }

                    if (AnimatedTileRegistry.IsTilePossiblyAnimated(tile.TileType))
                    {
                        chunk.AnimatedPoints.Add(new AnimatedPoint(tileX, tileY, AnimatedPointType.AnimatedTile));
                    }
                    /*else if (IsTileDynamic(tile, tileX, tileY))
                    {
                        chunk.AnimatedPoints.Add(new AnimatedPoint(tileX, tileY, AnimatedPointType.AnimatedTile));
                    }*/
                    else
                    {
                        ModifiedTileDrawing.DrawSingleTile(false, SolidLayer, tileX, tileY, chunkPositionWorld);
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

    private static bool DetermineIfThereAreTooManyAnimatedPointsInView()
    {
        /*
        var totalPoints = Loaded.Values.Sum(x => x.AnimatedPoints.Count);
        // Main.NewText(totalPoints);
        ContainsTooManyAnimatedPoints = totalPoints > ArbitraryAnimatedTileThreshold;
        */
        Main.instance.TilesRenderer.GetScreenDrawArea(Main.screenPosition, new Vector2(Main.offScreenRange) + (Main.Camera.UnscaledPosition - Main.Camera.ScaledPosition), out var firstTileX, out var lastTileX, out var firstTileY, out var lastTileY);

        var animatedCount = 0;
        for (var x = firstTileX - 2; x <= lastTileX + 2; x++)
        {
            // Exclusive upper bound like vanilla: lastTileY is already clamped
            // to maxTilesY - 4, so an inclusive loop would read Main.tile at
            // exactly maxTilesY and throw at the bottom of the world.
            for (var y = firstTileY; y < lastTileY + 4; y++)
            {
                var tile = Main.tile[x, y];

                // Normally should check HasTile, but it's usually zero'd out which
                // returns false here, so I think it's fine.
                // I'd rather it just flag too many animated tiles.
                if (AnimatedTileRegistry.IsTilePossiblyAnimated(tile.TileType))
                {
                    if (++animatedCount > ArbitraryAnimatedTileThreshold)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public void DoRenderTiles(GraphicsDevice graphicsDevice, RenderTarget2D? screenSizeLightingBuffer, RenderTarget2D? screenSizeOverrideBuffer, WrapperShaderData<Assets.Effects.LightMapRenderer.Parameters> lightMapShader)
    {
        var startTimestamp = Stopwatch.GetTimestamp();

        if (SolidLayer && CheckAnimatedPointsTimer-- <= 0)
        {
            ContainsTooManyAnimatedPoints = DetermineIfThereAreTooManyAnimatedPointsInView();
            CheckAnimatedPointsTimer = CheckAnimatedPointsDefaultTime;
        }

        if (ContainsTooManyAnimatedPoints)
        {
            if (SolidLayer)
            {
                Main.instance.DrawTiles(solidLayer: true, forRenderTargets: false, intoRenderTargets: true);
            }
            else
            {
                Main.instance.DrawTiles(solidLayer: false, forRenderTargets: false, intoRenderTargets: true);
            }
        }
        else
        {
            var unscaledPosition = Main.Camera.UnscaledPosition;
            var offscreenRange = new Vector2(Main.drawToScreen ? 0 : Main.offScreenRange);

            if (!SolidLayer)
            {
                // Vanilla resets this at the start of the non-solid pass; the
                // per-cage flagging happens inside GetTileDrawData.
                Main.critterCage = false;
            }

            Main.instance.TilesRenderer.EnsureWindGridSize();
            Main.instance.TilesRenderer.ClearLegacyCachedDraws();

            Main.instance.TilesRenderer.ClearCachedTileDraws(SolidLayer);

            var martianWhite = (byte)(100f + 150f * Main.martianLight);
            Main.instance.TilesRenderer._martianGlow = new Color(martianWhite, martianWhite, martianWhite, 0);

            if (SolidLayer && !LiquidEdgeRenderer.Active)
            {
                ModifiedTileDrawing.DrawLiquidBehindTiles();
            }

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

                foreach (var tilePoint in chunk.AnimatedPoints)
                {
                    var tile = Framing.GetTileSafely(tilePoint.X, tilePoint.Y);

                    if (tilePoint.Type == AnimatedPointType.AnimatedTile)
                    {
                        if (!tile.HasTile)
                        {
                            continue;
                        }

                        if (!TextureAssets.Tile[tile.type].IsLoaded)
                        {
                            Main.instance.LoadTiles(tile.type);
                        }

                        ModifiedTileDrawing.DrawSingleTile(true, SolidLayer, tilePoint.X, tilePoint.Y, Main.screenPosition - offscreenRange);
                    }
                }
            }

            if (SolidLayer)
            {
                Main.instance.DrawTileCracks(1, Main.LocalPlayer.hitReplace);
                Main.instance.DrawTileCracks(1, Main.LocalPlayer.hitTile);
            }

            Main.instance.TilesRenderer.DrawSpecialTilesLegacy(unscaledPosition, offscreenRange);

            if (TileObject.objectPreview.Active && Main.LocalPlayer.cursorItemIconEnabled && Main.placementPreview && !CaptureManager.Instance.Active)
            {
                Main.instance.LoadTiles(TileObject.objectPreview.Type);
                TileObject.DrawPreview(Main.spriteBatch, TileObject.objectPreview, unscaledPosition - offscreenRange);
            }
        }

        TimeLogger.DrawTime(SolidLayer ? 0 : 1, (Stopwatch.GetTimestamp() - startTimestamp) * 1000.0 / Stopwatch.Frequency);
    }

    private void TrackTileVisibility(DynamicTileVisibilityListener.VisibilityType types)
    {
        dynamicVisibilityTypes = types;
    }

    public bool TryGetDynamicLighting(int x, int y, Color lightColor, ref Color color)
    {
        if (!WorldGen.InWorld(x, y))
        {
            return false;
        }

        var tile = Main.tile[x, y];

        if (dynamicVisibilityTypes == 0)
        {
            return false;
        }

        if (dynamicVisibilityTypes.HasFlag(DynamicTileVisibilityListener.VisibilityType.Dangersense))
        {
            if (Main.LocalPlayer.dangerSense && TileDrawing.IsTileDangerous(x, y, Main.LocalPlayer, tile, tile.TileType))
            {
                color = new Color(255, Math.Max(lightColor.G, (byte)50), Math.Max(lightColor.B, (byte)50));

                return true;
            }
        }

        if (dynamicVisibilityTypes.HasFlag(DynamicTileVisibilityListener.VisibilityType.Spelunker))
        {
            if (Main.LocalPlayer.findTreasure && Main.IsTileSpelunkable(x, y, tile.TileType, tile.TileFrameX, tile.TileFrameY))
            {
                color = new Color(Math.Max(lightColor.R, (byte)200), Math.Max(lightColor.G, (byte)170), lightColor.B);

                return true;
            }
        }

        if (dynamicVisibilityTypes.HasFlag(DynamicTileVisibilityListener.VisibilityType.BiomeSight))
        {
            var sightColor = Color.White;

            if (Main.IsTileBiomeSightable(x, y, tile.TileType, tile.TileFrameX, tile.TileFrameY, ref sightColor))
            {
                color = new Color(Math.Max(lightColor.R, sightColor.R), Math.Max(lightColor.G, sightColor.G), Math.Max(lightColor.B, sightColor.B));

                return true;
            }
        }

        return false;
    }
}
