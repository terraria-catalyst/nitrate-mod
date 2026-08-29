using System;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Nitrate.Optimizations;

/// <summary>
///     Captures and restores the full state of an active
///     <see cref="SpriteBatch" /> (FNA private fields, located by type so the
///     implementation survives renames), letting custom draws splice into an
///     open batch without disturbing what follows.
/// </summary>
internal static class SpriteBatchCapture
{
    public readonly record struct State(
        bool Begun,
        SpriteSortMode SortMode,
        BlendState Blend,
        SamplerState Sampler,
        DepthStencilState Depth,
        RasterizerState Rasterizer,
        Effect? Effect,
        FnaMatrix Transform
    );

    private static bool initialized;
    private static FieldInfo? beginCalled;
    private static FieldInfo? sortMode;
    private static FieldInfo? blendState;
    private static FieldInfo? samplerState;
    private static FieldInfo? depthStencilState;
    private static FieldInfo? rasterizerState;
    private static FieldInfo? effect;
    private static FieldInfo? transformMatrix;

    private static void Init()
    {
        if (initialized)
        {
            return;
        }

        initialized = true;

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;

        foreach (var field in typeof(SpriteBatch).GetFields(flags))
        {
            var type = field.FieldType;

            if (type == typeof(bool) && field.Name.Contains("begin", StringComparison.OrdinalIgnoreCase))
            {
                beginCalled = field;
            }
            else if (type == typeof(SpriteSortMode))
            {
                sortMode = field;
            }
            else if (type == typeof(BlendState))
            {
                blendState = field;
            }
            else if (type == typeof(SamplerState))
            {
                samplerState = field;
            }
            else if (type == typeof(DepthStencilState))
            {
                depthStencilState = field;
            }
            else if (type == typeof(RasterizerState))
            {
                rasterizerState = field;
            }
            else if (type == typeof(Effect))
            {
                effect = field;
            }
            else if (type == typeof(FnaMatrix))
            {
                transformMatrix = field;
            }
        }
    }

    public static State Capture(SpriteBatch spriteBatch)
    {
        Init();

        var begun = beginCalled?.GetValue(spriteBatch) as bool? ?? false;
        var sort = sortMode?.GetValue(spriteBatch) is SpriteSortMode mode ? mode : SpriteSortMode.Deferred;
        var blend = blendState?.GetValue(spriteBatch) as BlendState ?? BlendState.AlphaBlend;
        var sampler = samplerState?.GetValue(spriteBatch) as SamplerState ?? SamplerState.LinearClamp;
        var depth = depthStencilState?.GetValue(spriteBatch) as DepthStencilState ?? DepthStencilState.None;
        var rasterizer = rasterizerState?.GetValue(spriteBatch) as RasterizerState ?? RasterizerState.CullCounterClockwise;
        var effect = SpriteBatchCapture.effect?.GetValue(spriteBatch) as Effect;
        var transform = transformMatrix?.GetValue(spriteBatch) is FnaMatrix matrix ? matrix : FnaMatrix.Identity;

        return new(begun, sort, blend, sampler, depth, rasterizer, effect, transform);
    }

    public static void Restore(SpriteBatch spriteBatch, State state)
    {
        if (!state.Begun)
        {
            return;
        }

        spriteBatch.Begin(state.SortMode, state.Blend, state.Sampler, state.Depth, state.Rasterizer, state.Effect, state.Transform);
    }
}
