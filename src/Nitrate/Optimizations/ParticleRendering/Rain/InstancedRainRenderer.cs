using System;
using JetBrains.Annotations;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Nitrate.API.Rendering;
using Nitrate.API.Threading;
using Nitrate.Utilities;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace Nitrate.Optimizations.Rain;

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
internal class InstancedRainRenderer : AbstractInstancedParticleRenderer<ParticleInstance>
{
    // Rain composites into the shared dust target so the whole particle pass
    // costs a single full-screen render target and a single blit per frame.
    private const string rain_target = "DustTarget";

    public InstancedRainRenderer() : base(Main.maxRain, rain_target)
    {
        InstanceParticleRenderer = new Lazy<Effect>(() => Mod.Assets.Request<Effect>("Assets/Effects/InstancedParticleRenderer", AssetRequestMode.ImmediateLoad).Value);
    }

    protected override Lazy<Effect> InstanceParticleRenderer { get; }

    // The dust renderer registers the shared target; this renderer only
    // queues actions into it (before the dust action, so rain stays behind).
    protected override bool RegistersRenderTarget => false;

    protected override Texture2D MakeAtlas()
    {
        return TextureAssets.Rain.Value;
    }

    /// <summary>
    ///     Cheap main-thread scan mirroring vanilla's per-frame rain loop cost
    ///     (a 6000-slot boolean pass); gates the parallel update and render
    ///     paths so an empty rain set pays nothing beyond the scan itself.
    /// </summary>
    internal static bool AnyActiveRain()
    {
        for (var i = 0; i < Main.maxRain; i++)
        {
            if (Main.rain[i].active)
            {
                return true;
            }
        }

        return false;
    }

    public override void PreUpdateDusts()
    {
        base.PreUpdateDusts();

        // Vanilla keeps drawing leftover drops after Main.raining turns off,
        // so the gate is on actual drops rather than the flag. With no rain
        // at all, skip the parallel fill and the drawing entirely.
        if (!AnyActiveRain())
        {
            return;
        }

        ActionableRenderTargetSystem.QueueRenderAction(
            rain_target,
            () =>
            {
                var device = Main.graphics.GraphicsDevice;

                device.BlendState = BlendState.AlphaBlend;
                device.RasterizerState = RasterizerState.CullNone;
                device.DepthStencilState = DepthStencilState.None;

                // Vanilla Main.DrawRain runs under a parameterless
                // spriteBatch.Begin() (identity transform), so rain is never
                // zoomed. The render target is blitted 1:1 afterwards.
                InstanceParticleRenderer.Value.Parameters["transformMatrix"].SetValue(Matrix.Identity);
                InstanceParticleRenderer.Value.Parameters["dustTexture"].SetValue(ParticleAtlas);

                SetInstanceData(out var activeCount);

                // Instanced render all particles.
                if (VertexBuffer is not null && IndexBuffer is not null && activeCount > 0)
                {
                    device.SetVertexBuffers(VertexBuffer, new VertexBufferBinding(InstanceBuffer, 0, 1));
                    device.Indices = IndexBuffer;

                    foreach (var pass in InstanceParticleRenderer.Value.CurrentTechnique.Passes)
                    {
                        pass.Apply();
                        device.DrawInstancedPrimitives(PrimitiveType.TriangleList, 0, 0, VertexBuffer.VertexCount, 0, IndexBuffer.IndexCount / 3, activeCount);
                    }
                }

                // Vanilla uses a per-rain texture for modded water styles,
                // which cannot live in the shared atlas: draw those the
                // vanilla way (identity transform, linear sampling).
                Main.spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.LinearClamp, DepthStencilState.None, RasterizerState.CullNone, null, Matrix.Identity);
                for (var i = 0; i < Main.maxRain; i++)
                {
                    var rain = Main.rain[i];

                    if (!rain.active || rain.waterStyle < 15)
                    {
                        continue;
                    }

                    var texture = LoaderManager.Get<WaterStylesLoader>().Get(rain.waterStyle).GetRainTexture().Value;

                    if (texture is null)
                    {
                        continue;
                    }

                    var color = Lighting.GetColor((int)(rain.position.X + 4f) >> 4, (int)(rain.position.Y + 4f) >> 4) * 0.85f;

                    if (Main.shimmerAlpha > 0f)
                    {
                        color *= 1f - Main.shimmerAlpha;
                    }

                    Main.spriteBatch.Draw(texture, rain.position - Main.screenPosition, new Rectangle(rain.type * 4, 0, 2, 40), color, rain.rotation, Vector2.Zero, rain.scale, SpriteEffects.None, 0f);
                }

                Main.spriteBatch.End();
            }
        );
    }

    private void SetInstanceData(out int activeCount)
    {
        FasterParallel.For(
            0,
            Particles.Length,
            (inclusive, exclusive, _) =>
            {
                for (var i = inclusive; i < exclusive; i++)
                {
                    var rain = Main.rain[i];

                    // Something has gone seriously wrong if the atlas is null.
                    if (rain.active && rain.waterStyle < 15 && ParticleAtlas is not null)
                    {
                        Rectangle frame = new(rain.type * 4, 0, 2, 40);

                        // Vanilla draws rain with origin Vector2.Zero: the
                        // streak rotates around its top-left corner and the
                        // position is the top-left of the frame.
                        var rotation = SimdMatrix.CreateRotationZ(rain.rotation);

                        var world =
                            SimdMatrix.CreateScale(rain.scale * frame.Width, rain.scale * frame.Height, 1)
                          * rotation
                          * SimdMatrix.CreateTranslation(
                                rain.position.X - Main.screenPosition.X,
                                rain.position.Y - Main.screenPosition.Y,
                                0
                            );

                        var uvX = (float)frame.X / ParticleAtlas.Width;
                        var uvY = (float)frame.Y / ParticleAtlas.Height;
                        var uvW = (float)(frame.X + frame.Width) / ParticleAtlas.Width;
                        var uvZ = (float)(frame.Y + frame.Height) / ParticleAtlas.Height;

                        var color = Lighting.GetColor((int)(rain.position.X + 4f) >> 4, (int)(rain.position.Y + 4f) >> 4) * 0.85f;

                        if (Main.shimmerAlpha > 0f)
                        {
                            color *= 1f - Main.shimmerAlpha;
                        }

                        Particles[i] = new ParticleInstance(world, new Vector4(uvX, uvY, uvW, uvZ), color.ToVector4());
                    }
                    else
                    {
                        Particles[i] = default;
                    }
                }
            }
        );

        // Compact active instances to the front so the GPU only processes real
        // particles instead of all maxRain slots.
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
    }
}
