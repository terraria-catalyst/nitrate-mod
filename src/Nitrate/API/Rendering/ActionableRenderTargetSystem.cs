using System;
using System.Collections.Generic;
using JetBrains.Annotations;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;

namespace Nitrate.API.Rendering;

/// <summary>
///     Handles the registration of and rendering of render targets that deal
///     with decentralized, arbitrary actions.
/// </summary>
/// <remarks>
///     This system splits rendering logic into two parts: updating ([the
///     execution] of actions) that occurs in
///     <see cref="ModSystem.PostUpdateEverything" /> and rendering (drawing of
///     the render target), which occurs in a detour targeting
///     <see cref="Main.DrawProjectiles" /> (in post).
/// </remarks>
public static class ActionableRenderTargetSystem
{
    private sealed class DefaultActionableRenderTarget : IActionableRenderTarget
    {
        public List<Action> Actions { get; } = new();

        public RenderTarget2D RenderTarget { get; } = new(
            Main.graphics.GraphicsDevice,
            Main.screenWidth,
            Main.screenHeight,
            false,
            SurfaceFormat.Color,
            DepthFormat.None,
            0,
            RenderTargetUsage.PreserveContents
        );

        public void Finish()
        {
            Actions.Clear();
        }

        public IActionableRenderTarget ReinitForResize()
        {
            return new DefaultActionableRenderTarget();
        }

        public void Dispose()
        {
            RenderTarget.Dispose();
        }
    }

    [UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
    private sealed class ActionableRenderTargetSystemImpl : ModSystem
    {
        public override void Load()
        {
            base.Load();

            // Vanilla draw order: items < rain < gore < dust < liquids. Blit
            // targets registered as "before gore" right before Main.DrawGore
            // and the rest right after it, matching the vanilla layers.
            On_Main.DrawGore += DrawRenderTargets;
            Main.OnResolutionChanged += TargetsNeedResizing;
        }

        public override void Unload()
        {
            base.Unload();

            On_Main.DrawGore -= DrawRenderTargets;
            Main.OnResolutionChanged -= TargetsNeedResizing;

            Main.RunOnMainThread(
                () =>
                {
                    foreach (var target in targets.Values)
                    {
                        target.Dispose();
                    }
                }
            );
        }

        public override void PostUpdateEverything()
        {
            base.PostUpdateEverything();

            if (Main.gameMenu || Main.dedServ)
            {
                return;
            }

            var device = Main.graphics.GraphicsDevice;
            var bindings = device.GetRenderTargets();

            foreach (var target in targets.Values)
            {
                device.SetRenderTarget(target.RenderTarget);
                device.Clear(Color.Transparent);

                foreach (var action in target.Actions)
                {
                    action.Invoke();
                }

                target.Finish();
            }

            device.SetRenderTargets(bindings);
        }

        private static void DrawRenderTargets(On_Main.orig_DrawGore orig, Main self)
        {
            BlitTargets(beforeGoreTargets);
            orig(self);
            BlitTargets(afterGoreTargets);
        }

        private static void BlitTargets(List<string> ids)
        {
            if (ids.Count == 0)
            {
                return;
            }

            // Target contents are already in final screen space (each render
            // action applies its own vanilla transform), so blit 1:1.
            Main.spriteBatch.Begin(
                SpriteSortMode.Immediate,
                BlendState.AlphaBlend,
                SamplerState.PointClamp,
                DepthStencilState.None,
                RasterizerState.CullNone,
                null,
                Matrix.Identity
            );

            foreach (var id in ids)
            {
                Main.spriteBatch.Draw(targets[id].RenderTarget, Vector2.Zero, Color.White);
            }

            Main.spriteBatch.End();
        }

        private static void TargetsNeedResizing(FnaVector2 _)
        {
            Main.RunOnMainThread(
                () =>
                {
                    foreach (var id in targets.Keys)
                    {
                        var target = targets[id];
                        target.Dispose();
                        targets[id] = target.ReinitForResize();
                    }
                }
            );
        }
    }

    /// <summary>
    ///     The dictionary of render targets and their associated rendering
    ///     data.
    /// </summary>
    private static readonly Dictionary<string, IActionableRenderTarget> targets = new();
    private static readonly List<string> beforeGoreTargets = [];
    private static readonly List<string> afterGoreTargets = [];

    /// <summary>
    ///     Registers a default render target for use with a drawing action or
    ///     list of drawing actions.
    /// </summary>
    /// <param name="id">The ID of the render target and its layer.</param>
    /// <param name="beforeGore">
    ///     Whether the target should be drawn right before <see cref="Main.DrawGore" />
    ///     (vanilla rain layer) instead of right after it (vanilla dust layer).
    /// </param>
    public static void RegisterRenderTarget(string id, bool beforeGore = false)
    {
        RegisterRenderTarget(id, static () => new DefaultActionableRenderTarget(), beforeGore);
    }

    /// <summary>
    ///     Registers a render target for use with a drawing action or list of
    ///     drawing actions.
    /// </summary>
    /// <param name="id">The ID of the render target and its layer.</param>
    /// <param name="target">
    ///     A function returning the target to render (to be executed on the
    ///     main thread).
    /// </param>
    /// <param name="beforeGore">
    ///     Whether the target should be drawn right before <see cref="Main.DrawGore" />
    ///     (vanilla rain layer) instead of right after it (vanilla dust layer).
    /// </param>
    public static void RegisterRenderTarget(string id, Func<IActionableRenderTarget> target, bool beforeGore = false)
    {
        Main.RunOnMainThread(
            () =>
            {
                // Avoid leaking the previous target when an id is registered twice.
                if (targets.TryGetValue(id, out var existing))
                {
                    existing.Dispose();
                    beforeGoreTargets.Remove(id);
                    afterGoreTargets.Remove(id);
                }

                targets[id] = target();

                (beforeGore ? beforeGoreTargets : afterGoreTargets).Add(id);
            }
        );
    }

    /// <summary>
    ///     Queues a render action to be executed on the next rendering step.
    /// </summary>
    /// <param name="id">The ID of the render target to render to.</param>
    /// <param name="renderAction">The action to be executed.</param>
    public static void QueueRenderAction(string id, Action renderAction)
    {
        if (targets.TryGetValue(id, out var target))
        {
            target.Actions.Add(renderAction);
        }
    }
}
