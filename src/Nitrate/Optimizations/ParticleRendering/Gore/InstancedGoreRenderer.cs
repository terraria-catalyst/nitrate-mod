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
    private readonly ConcurrentQueue<int> fallbackBackQueue = new();
    private readonly ConcurrentQueue<int> fallbackNormalQueue = new();
    private readonly List<int> fallbackBackList = [];
    private readonly List<int> fallbackNormalList = [];

    private int backCount;
    private int normalCount;
    private int filledFrame = -1;
    private bool hasBehind;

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

        Main.spriteBatch.End();

        DrawPass(backInstances, backCount);
        DrawFallbacks(fallbackBackList, behind: true);

        SpriteBatchCapture.Restore(Main.spriteBatch, batchState);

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

        Main.spriteBatch.End();

        DrawPass(normalInstances, normalCount);
        DrawFallbacks(fallbackNormalList, behind: false);

        SpriteBatchCapture.Restore(Main.spriteBatch, batchState);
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
                Main.instance.LoadGore(gore.type);
                atlas!.EnsureQueued(gore.type);
            }
        }

        atlas!.PackPending(8);

        FasterParallel.For(0, Main.maxGore, FillRange);

        var back = 0;

        for (var i = 0; i < backInstances.Length; i++)
        {
            if (backInstances[i].World != default)
            {
                backInstances[back++] = backInstances[i];
            }
        }

        backCount = back;

        var normal = 0;

        for (var i = 0; i < normalInstances.Length; i++)
        {
            if (normalInstances[i].World != default)
            {
                normalInstances[normal++] = normalInstances[i];
            }
        }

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

            var gore = Main.gore[i];

            if (!gore.active || gore.type <= 0)
            {
                continue;
            }

            var behind = GoreID.Sets.DrawBehind[gore.type]
                || (GoreID.Sets.LiquidDroplet[gore.type] && (gore.frame < 7 || gore.frame > 9));

            if (!atlas!.IsPacked(gore.type))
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
            var uv = GetUv(sourceRect);
            var instance = new ParticleInstance(world, uv, color.ToVector4());

            if (behind)
            {
                backInstances[i] = instance;
            }
            else
            {
                normalInstances[i] = instance;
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

    private static Vector4 GetUv(Rectangle sourceRect)
    {
        // Single-page atlas: regions are already absolute page coordinates.
        return new(
            sourceRect.X / (float)GoreAtlas.PageSize,
            sourceRect.Y / (float)GoreAtlas.PageSize,
            (sourceRect.X + sourceRect.Width) / (float)GoreAtlas.PageSize,
            (sourceRect.Y + sourceRect.Height) / (float)GoreAtlas.PageSize
        );
    }

    private void DrawPass(ParticleInstance[] instances, int count)
    {
        if (count == 0 || instanceBuffer is null || quadBuffer is null || indexBuffer is null || effect is null || atlas?.Page is null)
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
        effect.Parameters["dustTexture"].SetValue(atlas.Page);

        instanceBuffer.SetData(instances, 0, count, SetDataOptions.Discard);

        device.SetVertexBuffers(quadBuffer, new VertexBufferBinding(instanceBuffer, 0, 1));
        device.Indices = indexBuffer;

        foreach (var pass in effect.CurrentTechnique.Passes)
        {
            pass.Apply();
            device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, quadBuffer.VertexCount, 0, indexBuffer.IndexCount / 3, count);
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
    }
}
