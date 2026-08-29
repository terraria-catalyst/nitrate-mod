using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using JetBrains.Annotations;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Nitrate.API.Threading;
using Nitrate.Utilities;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace Nitrate.Optimizations;

/// <summary>
///     Replaces the vanilla gore draw loops with GPU-instanced drawing: one
///     parallel instance fill per frame, one instanced draw per pass. Drawing
///     happens inline at the vanilla call sites (<see cref="Main.DrawGoreBehind" />
///     / <see cref="Main.DrawGore" />), so layering is preserved without any
///     extra render targets. Gore types whose textures are not (yet) in the
///     atlas are drawn with vanilla sprite batch calls as a fallback.
/// </summary>
[UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
internal sealed class InstancedGoreRenderer : ModSystem
{
    private GoreAtlas? atlas;
    private Effect? effect;
    private VertexBuffer? quadBuffer;
    private IndexBuffer? indexBuffer;
    private DynamicVertexBuffer? instanceBuffer;

    private readonly ParticleInstance[] backInstances = new ParticleInstance[Main.maxGore];
    private readonly ParticleInstance[] normalInstances = new ParticleInstance[Main.maxGore];
    private readonly int[] backPageOf = new int[Main.maxGore];
    private readonly int[] normalPageOf = new int[Main.maxGore];
    private readonly ParticleInstance[] sortedBack = new ParticleInstance[Main.maxGore];
    private readonly ParticleInstance[] sortedNormal = new ParticleInstance[Main.maxGore];
    private readonly List<(int Page, int Start, int Count)> backRanges = [];
    private readonly List<(int Page, int Start, int Count)> normalRanges = [];
    private readonly ConcurrentQueue<int> fallbackBackQueue = new();
    private readonly ConcurrentQueue<int> fallbackNormalQueue = new();
    private readonly List<int> fallbackBackList = [];
    private readonly List<int> fallbackNormalList = [];

    private int backCount;
    private int normalCount;
    private int filledFrame = -1;
    private bool hasBehind;
    private readonly HashSet<int> warnedGoreTypes = [];

    private static bool Enabled => Configuration.ExperimentalGoreRenderer && !Main.dedServ;

    public override void Load()
    {
        base.OnModLoad();

        if (Main.dedServ)
        {
            return;
        }

        Main.RunOnMainThread(
            () =>
            {
                var device = Main.graphics.GraphicsDevice;

                quadBuffer = new(device, typeof(VertexPositionTexture), ParticleRendererConstants.PARTICLE.Length, BufferUsage.None);
                quadBuffer.SetData(0, ParticleRendererConstants.PARTICLE, 0, ParticleRendererConstants.PARTICLE.Length, VertexPositionTexture.VertexDeclaration.VertexStride);

                indexBuffer = new(device, IndexElementSize.SixteenBits, ParticleRendererConstants.PARTICLE_INDICES.Length, BufferUsage.None);
                indexBuffer.SetData(0, ParticleRendererConstants.PARTICLE_INDICES, 0, ParticleRendererConstants.PARTICLE_INDICES.Length);

                instanceBuffer = new(device, ParticleRendererConstants.INSTANCE_DATA, Main.maxGore, BufferUsage.None);

                effect = Mod.Assets.Request<Effect>("Assets/Effects/InstancedParticleRenderer", AssetRequestMode.ImmediateLoad).Value;
            }
        );

        atlas = new();

        On_Main.DrawGoreBehind += HookGoreBehind;
        On_Main.DrawGore += HookGore;
    }

    public override void Unload()
    {
        base.Unload();

        On_Main.DrawGoreBehind -= HookGoreBehind;
        On_Main.DrawGore -= HookGore;

        Main.RunOnMainThread(
            () =>
            {
                quadBuffer?.Dispose();
                indexBuffer?.Dispose();
                instanceBuffer?.Dispose();
            }
        );

        atlas?.Dispose();
        effect = null;
    }

    private void HookGoreBehind(On_Main.orig_DrawGoreBehind orig, Main self)
    {
        if (!Enabled)
        {
            orig(self);

            return;
        }

        EnsureFilled();

        var batchState = SpriteBatchCapture.Capture(Main.spriteBatch);

        if (!batchState.Begun)
        {
            // Unexpected call-site state: defer to vanilla entirely.
            orig(self);

            return;
        }

        // The fallback draws below need the caller's batch back: restore it
        // immediately after the instanced pass. A failure mid-pass must still
        // restore the batch (finally), otherwise every subsequent vanilla draw
        // throws "Draw without Begin" and entire draw phases silently vanish.
        var ended = false;

        try
        {
            Main.spriteBatch.End();
            ended = true;

            DrawPass(backInstances, backPageOf, backCount, backRanges);
        }
        finally
        {
            if (ended)
            {
                SpriteBatchCapture.Restore(Main.spriteBatch, batchState);
            }
        }

        DrawFallbacks(fallbackBackList, behind: true);

        // The vanilla loop body has no side effects beyond drawing.
    }

    private void HookGore(On_Main.orig_DrawGore orig, Main self)
    {
        if (!Enabled)
        {
            orig(self);

            return;
        }

        EnsureFilled();

        // Vanilla marks behind gores encountered here so DrawBackGore knows
        // a second pass is needed.
        Main.drawBackGore = hasBehind;

        var batchState = SpriteBatchCapture.Capture(Main.spriteBatch);

        if (!batchState.Begun)
        {
            // Unexpected call-site state: defer to vanilla entirely.
            orig(self);

            return;
        }

        var ended = false;

        try
        {
            Main.spriteBatch.End();
            ended = true;

            DrawPass(normalInstances, normalPageOf, normalCount, normalRanges);
        }
        finally
        {
            if (ended)
            {
                SpriteBatchCapture.Restore(Main.spriteBatch, batchState);
            }
        }

        DrawFallbacks(fallbackNormalList, behind: false);
    }

    private void EnsureFilled()
    {
        var frame = (int)Main.GameUpdateCount;

        if (filledFrame == frame)
        {
            return;
        }

        filledFrame = frame;
        backCount = 0;
        normalCount = 0;
        hasBehind = false;
        fallbackBackList.Clear();
        fallbackNormalList.Clear();
        fallbackBackQueue.Clear();
        fallbackNormalQueue.Clear();

        // Lazy texture loading must stay on the main thread.
        for (var i = 0; i < Main.maxGore; i++)
        {
            var gore = Main.gore[i];

            if (gore.active && gore.type > 0)
            {
                try
                {
                    Main.instance.LoadGore(gore.type);
                    atlas!.EnsureQueued(gore.type);
                }
                catch (Exception e)
                {
                    WarnGoreType(gore.type, e);
                }
            }
        }

        try
        {
            atlas!.PackPending(8);
        }
        catch (Exception e)
        {
            // Failed packs simply leave their gore types on the vanilla
            // fallback path for this frame.
            Mod.Logger.Warn($"[Nitrate] Gore atlas packing failed, affected gore draws vanilla-style this frame: {e.Message}");
        }

        FasterParallel.For(0, Main.maxGore, FillRange);

        // Group instances by their packed page: each page is drawn as its own
        // instanced batch (one bound texture per batch).
        backRanges.Clear();
        normalRanges.Clear();

        var back = 0;
        var normal = 0;

        for (var page = 0; page < atlas!.PageCount; page++)
        {
            var backStart = back;
            var normalStart = normal;

            for (var i = 0; i < Main.maxGore; i++)
            {
                if (backPageOf[i] == page)
                {
                    sortedBack[back++] = backInstances[i];
                }

                if (normalPageOf[i] == page)
                {
                    sortedNormal[normal++] = normalInstances[i];
                }
            }

            if (back > backStart)
            {
                backRanges.Add((page, backStart, back - backStart));
            }

            if (normal > normalStart)
            {
                normalRanges.Add((page, normalStart, normal - normalStart));
            }
        }

        backCount = back;
        normalCount = normal;

        // Persistent per-frame fallback lists: the behind pass may be drawn
        // more than once per frame (captures re-draw it).
        while (fallbackBackQueue.TryDequeue(out var i))
        {
            fallbackBackList.Add(i);
        }

        while (fallbackNormalQueue.TryDequeue(out var i))
        {
            fallbackNormalList.Add(i);
        }

        hasBehind = backCount > 0 || fallbackBackList.Count > 0;
    }

    private void FillRange(int inclusive, int exclusive, object? _)
    {
        for (var i = inclusive; i < exclusive; i++)
        {
            backInstances[i] = default;
            normalInstances[i] = default;
            backPageOf[i] = -1;
            normalPageOf[i] = -1;

            var gore = Main.gore[i];

            if (!gore.active || gore.type <= 0)
            {
                continue;
            }

            // Per-gore isolation: a single failing gore (mod hooks are invoked
            // from these worker threads) must only remove itself from the
            // instanced path, never the whole pass.
            var behind = false;

            try
            {
                behind = GoreID.Sets.DrawBehind[gore.type]
                    || (GoreID.Sets.LiquidDroplet[gore.type] && (gore.frame < 7 || gore.frame > 9));

                if (!atlas!.TryGetEntry(gore.type, out var pageIndex, out var region))
                {
                    (behind ? fallbackBackQueue : fallbackNormalQueue).Enqueue(i);

                    continue;
                }

                var texture = TextureAssets.Gore[gore.type].Value;

                if (texture is null)
                {
                    (behind ? fallbackBackQueue : fallbackNormalQueue).Enqueue(i);

                    continue;
                }

                var framed = gore.Frame.ColumnCount > 1 || gore.Frame.RowCount > 1;
                var sourceRect = framed
                    ? gore.Frame.GetSourceRectangle(texture)
                    : new(0, 0, texture.Width, texture.Height);

                // The type-1217 offset applies only to the normal (framed) pass in
                // vanilla Main.DrawGore.
                var vector = framed && !behind && gore.type == 1217
                    ? new(0f, 4f)
                    : FnaVector2.Zero;

                vector += gore.drawOffset;

                var halfWidth = sourceRect.Width / 2f;
                var halfHeight = sourceRect.Height / 2f;

                var drawPosition = framed
                    ? new FnaVector2(
                        gore.position.X - Main.screenPosition.X + halfWidth,
                        gore.position.Y - Main.screenPosition.Y + halfHeight - 2f
                    ) + vector
                    : new FnaVector2(
                        gore.position.X - Main.screenPosition.X + texture.Width / 2f,
                        gore.position.Y - Main.screenPosition.Y + texture.Height / 2f
                    ) + vector;

                var lightX = (int)(gore.position.X + halfWidth) / 16;
                var lightY = (int)(gore.position.Y + halfHeight) / 16;

                var color = gore.GetAlpha(Lighting.GetColor(lightX, lightY));
                var world = BuildMatrix(gore, sourceRect.Width, sourceRect.Height, drawPosition);
                var uv = GetUv(region, sourceRect);
                var instance = new ParticleInstance(world, uv, color.ToVector4());

                if (behind)
                {
                    backInstances[i] = instance;
                    backPageOf[i] = pageIndex;
                }
                else
                {
                    normalInstances[i] = instance;
                    normalPageOf[i] = pageIndex;
                }
            }
            catch (Exception e)
            {
                // This gore draws vanilla-style (main thread) instead; the
                // rest of the pass continues instanced.
                (behind ? fallbackBackQueue : fallbackNormalQueue).Enqueue(i);
                WarnGoreType(gore.type, e);
            }
        }
    }

    private static SimdMatrix BuildMatrix(Gore gore, int width, int height, FnaVector2 center)
    {
        var halfWidth = width / 2f;
        var halfHeight = height / 2f;

        var rotation = SimdMatrix.CreateRotationZ(gore.rotation);
        var offset = SimdMatrix.CreateTranslation(-halfWidth, -halfHeight, 0);
        var reset = SimdMatrix.CreateTranslation(halfWidth, halfHeight, 0);

        return SimdMatrix.CreateScale(gore.scale * width, gore.scale * height, 1)
          * (offset * rotation * reset)
          * SimdMatrix.CreateTranslation(center.X, center.Y, 0);
    }

    private static Vector4 GetUv(Rectangle region, Rectangle sourceRect)
    {
        // UVs are page-local: each page is drawn as its own batch with its
        // own texture bound, so only the region offset within the page
        // matters.
        return new(
            (region.X + sourceRect.X) / (float)GoreAtlas.PageSize,
            (region.Y + sourceRect.Y) / (float)GoreAtlas.PageSize,
            (region.X + sourceRect.X + sourceRect.Width) / (float)GoreAtlas.PageSize,
            (region.Y + sourceRect.Y + sourceRect.Height) / (float)GoreAtlas.PageSize
        );
    }

    private void DrawPass(ParticleInstance[] instances, int[] pageOf, int count, List<(int Page, int Start, int Count)> ranges)
    {
        if (count == 0 || ranges.Count == 0 || instanceBuffer is null || quadBuffer is null || indexBuffer is null || effect is null || atlas is null || atlas.PageCount == 0)
        {
            return;
        }

        var device = Main.graphics.GraphicsDevice;

        device.BlendState = BlendState.AlphaBlend;
        device.SamplerStates[0] = SamplerState.LinearClamp;
        device.RasterizerState = RasterizerState.CullNone;
        device.DepthStencilState = DepthStencilState.None;

        // Positions are already final screen space (each instance matrix
        // applies the vanilla transform semantics).
        effect.Parameters["transformMatrix"].SetValue(FnaMatrix.Identity);

        device.SetVertexBuffers(quadBuffer, new VertexBufferBinding(instanceBuffer, 0, 1));
        device.Indices = indexBuffer;

        // One instanced batch per packed page (one bound texture per batch).
        foreach (var range in ranges)
        {
            effect.Parameters["dustTexture"].SetValue(atlas.GetPage(range.Page));

            instanceBuffer.SetData(instances, range.Start, range.Count, SetDataOptions.Discard);

            foreach (var pass in effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, quadBuffer.VertexCount, 0, indexBuffer.IndexCount / 3, range.Count);
            }
        }
    }

    private void DrawFallbacks(List<int> indices, bool behind)
    {
        if (indices.Count == 0)
        {
            return;
        }

        // Vanilla-style sprite batch draws for gore whose texture could not
        // be packed into the atlas.
        foreach (var i in indices)
        {
            var gore = Main.gore[i];

            if (!gore.active || gore.type <= 0)
            {
                continue;
            }

            try
            {
                var texture = TextureAssets.Gore[gore.type].Value;

                if (texture is null)
                {
                    continue;
                }

                var framed = gore.Frame.ColumnCount > 1 || gore.Frame.RowCount > 1;
                var sourceRect = framed
                    ? gore.Frame.GetSourceRectangle(texture)
                    : new(0, 0, texture.Width, texture.Height);

                var halfWidth = sourceRect.Width / 2f;
                var halfHeight = sourceRect.Height / 2f;

                var vector = framed && !behind && gore.type == 1217
                    ? new(0f, 4f)
                    : FnaVector2.Zero;

                vector += gore.drawOffset;

                var drawPosition = framed
                    ? new FnaVector2(
                        gore.position.X - Main.screenPosition.X + halfWidth,
                        gore.position.Y - Main.screenPosition.Y + halfHeight - 2f
                    ) + vector
                    : new FnaVector2(
                        gore.position.X - Main.screenPosition.X + texture.Width / 2f,
                        gore.position.Y - Main.screenPosition.Y + texture.Height / 2f
                    ) + vector;

                var lightX = (int)(gore.position.X + halfWidth) / 16;
                var lightY = (int)(gore.position.Y + halfHeight) / 16;

                var color = gore.GetAlpha(Lighting.GetColor(lightX, lightY));

                Main.spriteBatch.Draw(
                    texture,
                    drawPosition,
                    sourceRect,
                    color,
                    gore.rotation,
                    new(halfWidth, halfHeight),
                    gore.scale,
                    SpriteEffects.None,
                    0f
                );
            }
            catch (Exception e)
            {
                // A deterministically failing gore (bad data, throwing mod
                // hook) must not take the whole batch down with it.
                WarnGoreType(gore.type, e);
            }
        }
    }

    private void WarnGoreType(int type, Exception e)
    {
        lock (warnedGoreTypes)
        {
            if (!warnedGoreTypes.Add(type))
            {
                return;
            }
        }

        Mod.Logger.Warn($"[Nitrate] Gore type {type} fell back to vanilla drawing (instanced path failed): {e.Message}");
    }
}
