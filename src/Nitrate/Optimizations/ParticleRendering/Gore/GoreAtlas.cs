using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;

namespace Nitrate.Optimizations;

/// <summary>
///     A dynamic multi-page atlas for gore textures. Textures are packed
///     whole, so SpriteFrame source rectangles map onto the packed region
///     with a constant offset; textures that do not fit fall back to
///     vanilla-style sprite batch drawing. Instances are grouped by their
///     packed page so each page is drawn as one instanced batch.
/// </summary>
internal sealed class GoreAtlas : IDisposable
{
    private readonly record struct PackedEntry(Asset<Texture2D> Source, int PageIndex, Rectangle Region);

    internal const int PageSize = 2048;

    private readonly ConcurrentDictionary<int, PackedEntry> packed = new();
    private readonly ConcurrentDictionary<int, byte> pending = new();
    private readonly HashSet<int> oversize = [];
    private readonly List<Texture2D> pages = [];

    private int cursorX;
    private int cursorY;
    private int rowHeight;
    private bool disposed;

    /// <summary>
    ///     The number of atlas pages allocated. Each page is drawn as its own
    ///     instanced batch (instances are grouped by page).
    /// </summary>
    public int PageCount => pages.Count;

    public Texture2D GetPage(int index)
    {
        return pages[index];
    }

    /// <summary>
    ///     Marks a gore type for packing if it is not packed yet.
    /// </summary>
    public void EnsureQueued(int type)
    {
        if (!packed.ContainsKey(type) && !oversize.Contains(type))
        {
            pending.TryAdd(type, 0);
        }
    }

    /// <summary>
    ///     Whether the given gore type can be drawn through the atlas.
    /// </summary>
    public bool IsPacked(int type)
    {
        return packed.ContainsKey(type);
    }

    /// <summary>
    ///     Packs up to <paramref name="budget" /> queued textures. Must be
    ///     called on the main thread (texture data transfers).
    /// </summary>
    public void PackPending(int budget)
    {
        if (disposed)
        {
            return;
        }

        while (budget-- > 0)
        {
            var type = -1;

            foreach (var key in pending.Keys)
            {
                type = key;

                break;
            }

            if (type < 0 || !pending.TryRemove(type, out _))
            {
                break;
            }

            if (oversize.Contains(type) || packed.ContainsKey(type))
            {
                continue;
            }

            if (!Pack(type))
            {
                oversize.Add(type);
            }
        }
    }

    public bool TryGetEntry(int type, out int pageIndex, out Rectangle region)
    {
        if (packed.TryGetValue(type, out var entry))
        {
            pageIndex = entry.PageIndex;
            region = entry.Region;
            return true;
        }

        pageIndex = -1;
        region = default;
        return false;
    }

    private bool Pack(int type)
    {
        var asset = TextureAssets.Gore[type];

        if (asset.State == AssetState.NotLoaded)
        {
            Main.Assets.Request<Texture2D>(asset.Name, AssetRequestMode.ImmediateLoad);
        }

        var texture = asset.Value;

        if (texture is null)
        {
            return false;
        }

        var width = texture.Width;
        var height = texture.Height;

        if (width <= 0 || height <= 0 || width > PageSize || height > PageSize)
        {
            return false;
        }

        // Shelf packing with a 1px gutter against linear-sampling bleeding.
        if (pages.Count == 0)
        {
            pages.Add(new(Main.graphics.GraphicsDevice, PageSize, PageSize));
        }

        if (cursorX + width > PageSize)
        {
            cursorX = 0;
            cursorY += rowHeight + 1;
            rowHeight = 0;
        }

        if (cursorY + height > PageSize)
        {
            pages.Add(new(Main.graphics.GraphicsDevice, PageSize, PageSize));
            cursorX = 0;
            cursorY = 0;
            rowHeight = 0;
        }

        var pageIndex = pages.Count - 1;
        var page = pages[pageIndex];
        var region = new Rectangle(cursorX, cursorY, width, height);
        cursorX += width + 1;
        rowHeight = Math.Max(rowHeight, height);

        var scratch = ArrayPool<int>.Shared.Rent(width * height);

        try
        {
            texture.GetData(0, texture.Bounds, scratch, 0, width * height);
            page.SetData(0, region, scratch, 0, width * height);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(scratch);
        }

        packed[type] = new(asset, pageIndex, region);

        return true;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;

        foreach (var page in pages)
        {
            page.Dispose();
        }

        pages.Clear();
        packed.Clear();
        oversize.Clear();
    }
}
