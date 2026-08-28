using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Nitrate.Core;
using Terraria;

namespace Nitrate.Optimizations;

internal abstract class ChunkCollection
{
    // Reusable buffer for chunk keys pending unloading, avoids per-frame
    // allocations and lets us safely mutate Loaded while iterating it.
    private static readonly List<Point> unload_buffer = new();

    protected readonly Dictionary<Point, byte> FailedPopulations = new();

    public readonly HashSet<Point> NeedsPopulating = new();
    protected readonly HashSet<Point> NeedsRePopulating = new();
    public Dictionary<Point, Chunk> Loaded { get; } = new();

    public RenderTarget2D? ScreenTarget { get; set; }

    public virtual bool ApplyOverride => Main.LocalPlayer.dangerSense || Main.LocalPlayer.findTreasure || Main.LocalPlayer.biomeSight;

    public virtual void LoadChunk(Point key)
    {
        if (NeedsPopulating.Contains(key))
        {
            return;
        }

        RenderTarget2D target = new(
            Main.graphics.GraphicsDevice,
            ChunkSystem.ChunkSize,
            ChunkSystem.ChunkSize,
            false,
            SurfaceFormat.Color,
            DepthFormat.None,
            0,
            RenderTargetUsage.PreserveContents
        );

        Loaded[key] = new Chunk(target);
        NeedsPopulating.Add(key);
    }

    public virtual void UnloadChunk(Point key)
    {
        Loaded[key].Dispose();
        NeedsPopulating.Remove(key);
    }

    public abstract void PopulateChunk(Point key);

    public abstract void DrawChunksToChunkTarget(GraphicsDevice device);

    public virtual void RenderChunksWithLighting(RenderTarget2D? screenSizeLightingBuffer, RenderTarget2D? screenSizeOverrideBuffer, WrapperShaderData<Assets.Effects.LightMapRenderer.Parameters> lightMapShader, Vector2 offscreenRange)
    {
        if (ScreenTarget is null || screenSizeLightingBuffer is null)
        {
            return;
        }

        lightMapShader.Parameters.lightMap = screenSizeLightingBuffer;
        lightMapShader.Parameters.applyOverride = ApplyOverride;

        // If not set it will default to being empty which will not apply any override colors.
        if (screenSizeOverrideBuffer is not null)
        {
            lightMapShader.Parameters.overrideMap = screenSizeOverrideBuffer;
        }

        lightMapShader.Parameters.size = new Vector2(screenSizeLightingBuffer.Width, screenSizeLightingBuffer.Height);
        lightMapShader.Parameters.tileTargetSize = new Vector2(Main.instance.tileTarget.Width, Main.instance.tileTarget.Height);

        var targetSizeDiff = ScreenTarget.Size() - screenSizeLightingBuffer.Size() * 16;

        var scenePosOffset = Main.sceneTilePos + offscreenRange;
        scenePosOffset = (scenePosOffset / 16f).Floor() * 16;

		lightMapShader.Parameters.offset = -(scenePosOffset - Main.screenPosition) + targetSizeDiff / 2;

		lightMapShader.Apply();

		Main.spriteBatch.Begin(
            SpriteSortMode.Immediate,
            BlendState.AlphaBlend,
            SamplerState.PointClamp,
            DepthStencilState.None,
            RasterizerState.CullNone,
            lightMapShader.Shader
        );

        Main.spriteBatch.Draw(ScreenTarget, Vector2.Zero, Color.White);
        Main.spriteBatch.End();
    }

    public virtual void DisposeAllChunks()
    {
        var loadedCopy = Loaded.Values;

        // Capture a copy that wasn't cleared to avoid memory leaks.
        Main.RunOnMainThread(
            () =>
            {
                foreach (var chunk in loadedCopy)
                {
                    chunk.Dispose();
                }

                ScreenTarget?.Dispose();
                ScreenTarget = null;
            }
        );

        Loaded.Clear();
        NeedsPopulating.Clear();
    }

    public virtual void RemoveOutOfBoundsAndPopulate()
    {
        Rectangle screenArea = new((int)Main.screenPosition.X, (int)Main.screenPosition.Y, Main.screenWidth, Main.screenHeight);
        {
            screenArea.Inflate(40 * 16, 40 * 16);
        }

        // Chunk coordinates are incremented by 1 in each direction per chunk; 1 unit in chunk coordinates is equal to CHUNK_SIZE.
        // Chunk coordinates of the top-leftmost visible chunk.
        var topX = (int)Math.Floor((double)screenArea.X / ChunkSystem.ChunkSize) - ChunkSystem.ChunkOffscreenBuffer;
        var topY = (int)Math.Floor((double)screenArea.Y / ChunkSystem.ChunkSize) - ChunkSystem.ChunkOffscreenBuffer;

        // Chunk coordinates of the bottom-rightmost visible chunk.
        var bottomX = (int)Math.Floor((double)(screenArea.X + screenArea.Width) / ChunkSystem.ChunkSize) + ChunkSystem.ChunkOffscreenBuffer;
        var bottomY = (int)Math.Floor((double)(screenArea.Y + screenArea.Height) / ChunkSystem.ChunkSize) + ChunkSystem.ChunkOffscreenBuffer;

        // Make sure all chunks onscreen as well as the buffer are loaded.
        for (var x = topX; x <= bottomX; x++)
        {
            for (var y = topY; y <= bottomY; y++)
            {
                Point chunkKey = new(x, y);

                if (!Loaded.ContainsKey(chunkKey))
                {
                    LoadChunk(chunkKey);
                }
            }
        }

        RemoveOutOfBoundsAndPopulate(topX, bottomX, topY, bottomY);
    }

    public virtual void RemoveOutOfBoundsAndPopulate(int topX, int bottomX, int topY, int bottomY)
    {
        // Collect keys to unload first: mutating Loaded while iterating it
        // would throw InvalidOperationException.
        unload_buffer.Clear();

        foreach (var key in Loaded.Keys)
        {
            if ((key.X >= topX && key.X <= bottomX && key.Y >= topY && key.Y <= bottomY) || NeedsPopulating.Contains(key))
            {
                continue;
            }

            unload_buffer.Add(key);
        }

        foreach (var key in unload_buffer)
        {
            UnloadChunk(key);
            Loaded.Remove(key);
            FailedPopulations.Remove(key);
        }

        unload_buffer.Clear();

        foreach (var key in NeedsPopulating)
        {
            PopulateChunk(key);
        }

        foreach (var key in NeedsPopulating)
        {
            // This chunk was freshly and successfully populated: reset any
            // earlier failure counter so a later frameX == -1 (e.g. world
            // sync) can retry repopulation again. Setting 6 here permanently
            // disabled the retry mechanism.
            if (!NeedsRePopulating.Contains(key))
            {
                FailedPopulations.Remove(key);
            }
        }

        NeedsPopulating.Clear();

        foreach (var key in NeedsRePopulating)
        {
            NeedsPopulating.Add(key);
        }

        NeedsRePopulating.Clear();
    }

    /// <summary>
    ///     Clears all per-world tracking state so stale keys from a previous
    ///     world cannot leak into a newly loaded one.
    /// </summary>
    public virtual void ResetWorldCaches()
    {
        NeedsPopulating.Clear();
        NeedsRePopulating.Clear();
        FailedPopulations.Clear();
    }
}
