using System;
using JetBrains.Annotations;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Nitrate.API.Rendering;
using Nitrate.API.Threading;
using Nitrate.Utilities;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.ModLoader;

namespace Nitrate.Optimizations;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
internal sealed class InstancedDustRenderer : AbstractInstancedParticleRenderer<ParticleInstance>
{
    private const string dust_target = "DustTarget";

    public InstancedDustRenderer() : base(Main.maxDust, dust_target)
    {
        InstanceParticleRenderer = new Lazy<Effect>(() => Mod.Assets.Request<Effect>("Assets/Effects/InstancedParticleRenderer", AssetRequestMode.ImmediateLoad).Value);
    }

    protected override Lazy<Effect> InstanceParticleRenderer { get; }

    public override void Load()
    {
        base.Load();

        // Prevent the original DrawDust method from running; we use an IL edit
        // instead of a detour to allow mods' detours to still run while
        // cancelling vanilla behavior.
        IL_Main.DrawDust += il =>
        {
            ILCursor c = new(il);
            c.Emit(OpCodes.Ret);
        };
    }

    protected override Texture2D MakeAtlas()
    {
        return TextureAssets.Dust.Value;
    }

    public override void PostUpdateDusts()
    {
        base.PostUpdateDusts();

        // Queued here (after the rain renderer's PreUpdateDusts action) so
        // within the shared render target rain draws first and dust over it,
        // matching vanilla layering.
        // With no active dust there is nothing to fill or draw: skip the
        // parallel fill and the drawing entirely. All dust spawning for the
        // frame already happened earlier in the update, so the scan misses
        // nothing but dust spawned by dust AI itself, which renders one
        // frame later.
        var anyActiveDust = false;

        for (var i = 0; i < Main.maxDust; i++)
        {
            if (Main.dust[i].active)
            {
                anyActiveDust = true;

                break;
            }
        }

        if (!anyActiveDust)
        {
            return;
        }

        ActionableRenderTargetSystem.QueueRenderAction(
            dust_target,
            () =>
            {
                var device = Main.graphics.GraphicsDevice;

                device.BlendState = BlendState.AlphaBlend;
                device.RasterizerState = RasterizerState.CullNone;
                device.DepthStencilState = DepthStencilState.None;

                // Vanilla Main.DrawDust renders with Main.Transform; the target
                // is blitted 1:1 afterwards, so zoom must be applied here.
                InstanceParticleRenderer.Value.Parameters["transformMatrix"].SetValue(Main.Transform);
                InstanceParticleRenderer.Value.Parameters["dustTexture"].SetValue(ParticleAtlas);

                SetInstanceData(out var activeCount);

                // Something has gone seriously wrong.
                if (VertexBuffer is null || IndexBuffer is null || activeCount == 0)
                {
                    return;
                }

                // Instanced render all particles.
                device.SetVertexBuffers(VertexBuffer, new VertexBufferBinding(InstanceBuffer, 0, 1));
                device.Indices = IndexBuffer;

                foreach (var pass in InstanceParticleRenderer.Value.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, VertexBuffer.VertexCount, 0, IndexBuffer.IndexCount / 3, activeCount);
                }
            }
        );
    }

    /// <summary>
    ///     Vanilla dust types whose <see cref="Main.DrawDust" /> body renders
    ///     motion trails (multiple sprites per dust) or otherwise cannot be
    ///     represented by a single instanced quad.
    /// </summary>
    private static bool HasVanillaTrail(Dust dust)
    {
        return (dust.type is >= 130 and <= 134)
            || dust.type == 278
            || (dust.fadeIn == 0f && ((dust.type is >= 219 and <= 223) || dust.type == 264 || dust.type == 226 || dust.type == 272));
    }

    private void SetInstanceData(out int activeCount)
    {
        // Vanilla culling rectangle from Main.DrawDust; dust outside of it is
        // deactivated.
        Rectangle rectangle = new((int)Main.screenPosition.X - 1000, (int)Main.screenPosition.Y - 1050, Main.screenWidth + 2000, Main.screenHeight + 2100);

        FasterParallel.For(
            0,
            Particles.Length,
            (inclusive, exclusive, _) =>
            {
                for (var i = inclusive; i < exclusive; i++)
                {
                    var dust = Main.dust[i];

                    // Instanced path only handles plain vanilla dust types:
                    // everything else (trail types, dyed/shader dust, colored
                    // dust, modded dust, beyond maxDustToDraw) falls back to
                    // the sprite batch pass below, matching vanilla.
                    if (dust.active
                        && i < Main.maxDustToDraw
                        && dust.type < DustID.Count
                        && dust.shader is null
                        && dust.color.PackedValue == 0
                        && !HasVanillaTrail(dust)
                        && ParticleAtlas is not null)
                    {
                        if (!new Rectangle((int)dust.position.X, (int)dust.position.Y, 4, 4).Intersects(rectangle))
                        {
                            dust.active = false;
                            Particles[i] = default;
                            continue;
                        }

                        float halfWidth = dust.frame.Width / 2f;
                        float halfHeight = dust.frame.Height / 2f;

                        FnaVector2 initialOffset = new(-halfWidth, -halfHeight);

                        var rotation = SimdMatrix.CreateRotationZ(dust.GetVisualRotation());
                        var offset = SimdMatrix.CreateTranslation(initialOffset.X, initialOffset.Y, 0);
                        var reset = SimdMatrix.CreateTranslation(-initialOffset.X, -initialOffset.Y, 0);

                        var rotationMatrix = offset * rotation * reset;

                        var scale = dust.type == 213 ? 1f : dust.GetVisualScale();

                        var world =
                            SimdMatrix.CreateScale(scale * dust.frame.Width, scale * dust.frame.Height, 1)
                          * rotationMatrix
                          * SimdMatrix.CreateTranslation(
                                dust.position.X - Main.screenPosition.X + initialOffset.X,
                                dust.position.Y - Main.screenPosition.Y + initialOffset.Y,
                                0
                            );

                        var uvX = (float)dust.frame.X / ParticleAtlas.Width;
                        var uvY = (float)dust.frame.Y / ParticleAtlas.Height;
                        var uvW = (float)(dust.frame.X + dust.frame.Width) / ParticleAtlas.Width;
                        var uvZ = (float)(dust.frame.Y + dust.frame.Height) / ParticleAtlas.Height;

                        // Vanilla: fullbright types sample white light.
                        var light = dust.type == 6 || dust.type == 15 || dust.type is >= 59 and <= 64
                            ? Color.White
                            : Lighting.GetColor((int)(dust.position.X + 4.0) / 16, (int)(dust.position.Y + 4.0) / 16);

                        var dustColor = dust.GetAlpha(light);

                        if (dustColor == Color.Black)
                        {
                            dust.active = false;
                            Particles[i] = default;
                            continue;
                        }

                        Particles[i] = new ParticleInstance(world, new Vector4(uvX, uvY, uvW, uvZ), dustColor.ToVector4());
                    }
                    else
                    {
                        Particles[i] = default;
                    }
                }
            }
        );

        // Compact active instances to the front so the GPU only processes real
        // particles instead of all maxDust slots.
        activeCount = 0;

        for (var i = 0; i < Particles.Length; i++)
        {
            if (Particles[i].World == default)
            {
                continue;
            }

            Particles[activeCount++] = Particles[i];
        }

        if (activeCount > 0)
        {
            InstanceBuffer?.SetData(Particles, 0, activeCount, SetDataOptions.Discard);
        }

        // Sprite batch pass for dust that vanilla draws with more than one
        // sprite or through a custom shader: trail types, dyed dust, colored
        // dust and modded dust.
        Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone, null, Main.Transform);
        for (var i = 0; i < Main.maxDustToDraw; i++)
        {
            var dust = Main.dust[i];

            if (!dust.active)
            {
                continue;
            }

            if (dust.type >= DustID.Count)
            {
                if (new Rectangle((int)dust.position.X, (int)dust.position.Y, 4, 4).Intersects(rectangle))
                {
                    var alpha = dust.GetAlpha(Lighting.GetColor((int)(dust.position.X + 4.0) / 16, (int)(dust.position.Y + 4.0) / 16));
                    var modDust = DustLoader.GetDust(dust.type);
                    if (modDust != null)
                    {
                        if (modDust.PreDraw(dust))
                        {
                            modDust.Draw(dust, alpha, dust.GetVisualScale());
                        }

                        if (alpha == Color.Black)
                        {
                            dust.active = false;
                        }
                    }
                }
                else
                {
                    dust.active = false;
                }
            }
            else if (dust.shader is not null || dust.color.PackedValue != 0 || HasVanillaTrail(dust))
            {
                DrawVanillaDust(dust);
            }
        }

        Main.spriteBatch.End();
        Main.pixelShader.CurrentTechnique.Passes[0].Apply();
    }

    /// <summary>
    ///     Faithful port of the per-dust body of vanilla <see cref="Main.DrawDust" />
    ///     for dust that cannot go through the instanced path.
    /// </summary>
    private static void DrawVanillaDust(Dust dust)
    {
        var spriteBatch = Main.spriteBatch;
        var texture = TextureAssets.Dust.Value;
        var scale = dust.GetVisualScale();
        float speed = Math.Abs(dust.velocity.X) + Math.Abs(dust.velocity.Y);
        speed *= 0.3f;
        speed *= 10f;

        if (speed > 10f)
        {
            speed = 10f;
        }

        if (dust.type is >= 130 and <= 134)
        {
            for (var j = 0; j < speed; j++)
            {
                var trailPosition = dust.position - dust.velocity * j;
                var trailScale = dust.scale * (1f - j / 10f);
                var trailColor = dust.GetAlpha(Lighting.GetColor((int)(dust.position.X + 4.0) / 16, (int)(dust.position.Y + 4.0) / 16));
                spriteBatch.Draw(texture, trailPosition - Main.screenPosition, dust.frame, trailColor, dust.rotation, new FnaVector2(4f, 4f), trailScale, SpriteEffects.None, 0f);
            }
        }
        else if (dust.type == 278)
        {
            speed = Math.Abs(dust.velocity.X) + Math.Abs(dust.velocity.Y);
            speed *= 0.3f;
            speed *= 10f;

            if (speed > 10f)
            {
                speed = 10f;
            }

            for (var k = 0; k < speed; k++)
            {
                var trailPosition = dust.position - dust.velocity * k;
                var trailScale = dust.scale * (1f - k / 10f);
                var trailColor = dust.GetAlpha(Lighting.GetColor((int)(dust.position.X + 4f) / 16, (int)(dust.position.Y + 4f) / 16));
                spriteBatch.Draw(texture, trailPosition - Main.screenPosition, dust.frame, trailColor, dust.rotation, new FnaVector2(4f, 4f), trailScale, SpriteEffects.None, 0f);
            }
        }
        else if (dust.type is >= 219 and <= 223 && dust.fadeIn == 0f)
        {
            speed = Math.Abs(dust.velocity.X) + Math.Abs(dust.velocity.Y);
            speed *= 0.3f;
            speed *= 10f;

            if (speed > 10f)
            {
                speed = 10f;
            }

            for (var l = 0; l < speed; l++)
            {
                var trailPosition = dust.position - dust.velocity * l;
                var trailScale = dust.scale * (1f - l / 10f);
                var trailColor = dust.GetAlpha(Lighting.GetColor((int)(dust.position.X + 4.0) / 16, (int)(dust.position.Y + 4.0) / 16));
                spriteBatch.Draw(texture, trailPosition - Main.screenPosition, dust.frame, trailColor, dust.rotation, new FnaVector2(4f, 4f), trailScale, SpriteEffects.None, 0f);
            }
        }
        else if (dust.type == 264 && dust.fadeIn == 0f)
        {
            speed = Math.Abs(dust.velocity.X) + Math.Abs(dust.velocity.Y);
            speed *= 10f;

            if (speed > 10f)
            {
                speed = 10f;
            }

            for (var m = 0; m < speed; m++)
            {
                var trailPosition = dust.position - dust.velocity * m;
                var trailScale = dust.scale * (1f - m / 10f);
                var trailColor = dust.GetAlpha(Lighting.GetColor((int)(dust.position.X + 4.0) / 16, (int)(dust.position.Y + 4.0) / 16)) * 0.3f;
                spriteBatch.Draw(texture, trailPosition - Main.screenPosition, dust.frame, trailColor, dust.rotation, new FnaVector2(5f), trailScale, SpriteEffects.None, 0f);
                trailColor = dust.GetColor(trailColor);
                spriteBatch.Draw(texture, trailPosition - Main.screenPosition, dust.frame, trailColor, dust.rotation, new FnaVector2(5f), trailScale, SpriteEffects.None, 0f);
            }
        }
        else if ((dust.type == 226 || dust.type == 272) && dust.fadeIn == 0f)
        {
            speed = Math.Abs(dust.velocity.X) + Math.Abs(dust.velocity.Y);
            speed *= 0.3f;
            speed *= 10f;

            if (speed > 10f)
            {
                speed = 10f;
            }

            for (var n = 0; n < speed; n++)
            {
                var trailPosition = dust.position - dust.velocity * n;
                var trailScale = dust.scale * (1f - n / 10f);
                var trailColor = dust.GetAlpha(Lighting.GetColor((int)(dust.position.X + 4.0) / 16, (int)(dust.position.Y + 4.0) / 16));
                spriteBatch.Draw(texture, trailPosition - Main.screenPosition, dust.frame, trailColor, dust.rotation, new FnaVector2(4f, 4f), trailScale, SpriteEffects.None, 0f);
            }
        }

        var lightColor = Lighting.GetColor((int)(dust.position.X + 4.0) / 16, (int)(dust.position.Y + 4.0) / 16);

        if (dust.type == 6 || dust.type == 15 || dust.type is >= 59 and <= 64)
        {
            lightColor = Color.White;
        }

        lightColor = dust.GetAlpha(lightColor);

        if (dust.type == 213)
        {
            scale = 1f;
        }

        var drawColor = lightColor;

        spriteBatch.Draw(texture, dust.position - Main.screenPosition, dust.frame, drawColor, dust.GetVisualRotation(), new FnaVector2(4f, 4f), scale, SpriteEffects.None, 0f);

        if (dust.color.PackedValue != 0)
        {
            var colorOverlay = dust.GetColor(lightColor);

            if (colorOverlay.PackedValue != 0)
            {
                spriteBatch.Draw(texture, dust.position - Main.screenPosition, dust.frame, colorOverlay, dust.GetVisualRotation(), new FnaVector2(4f, 4f), scale, SpriteEffects.None, 0f);
            }
        }

        if (lightColor == Color.Black)
        {
            dust.active = false;
        }
    }
}
