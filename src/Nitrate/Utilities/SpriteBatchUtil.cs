using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace Nitrate.Utilities;

internal static class SpriteBatchUtil
{
    public readonly struct SpriteBatchSnapshot(
        SpriteSortMode sortMode, BlendState blendState, SamplerState samplerState, DepthStencilState depthStencilState,
        RasterizerState rasterizerState, Effect? effect, FnaMatrix transformMatrix)
    {
        public SpriteSortMode SortMode { get; } = sortMode;

        public BlendState BlendState { get; } = blendState;

        public SamplerState SamplerState { get; } = samplerState;

        public DepthStencilState DepthStencilState { get; } = depthStencilState;

        public RasterizerState RasterizerState { get; } = rasterizerState;

        public Effect? Effect { get; } = effect;

        public FnaMatrix TransformMatrix { get; } = transformMatrix;
    }

    private sealed class TemporaryRestartContext(
        SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, SpriteBatchSnapshot snapshot) : IDisposable
    {
        public void Dispose()
        {
            spriteBatch.End();
            graphicsDevice.SetRenderTarget(null);

            spriteBatch.Begin(
                snapshot.SortMode,
                snapshot.BlendState,
                snapshot.SamplerState,
                snapshot.DepthStencilState,
                snapshot.RasterizerState,
                snapshot.Effect,
                snapshot.TransformMatrix
            );
        }
    }

    public static bool TryEnd(this SpriteBatch spriteBatch, out SpriteBatchSnapshot snapshot)
    {
        if (!spriteBatch.beginCalled)
        {
            snapshot = default(SpriteBatchSnapshot);

            return false;
        }

        snapshot = new(
            spriteBatch.sortMode,
            spriteBatch.blendState,
            spriteBatch.samplerState,
            spriteBatch.depthStencilState,
            spriteBatch.rasterizerState,
            spriteBatch.customEffect,
            spriteBatch.transformMatrix
        );

        spriteBatch.End();

        return true;
    }

    public static IDisposable BeginDrawingToRenderTarget(this SpriteBatch spriteBatch, GraphicsDevice graphicsDevice, RenderTarget2D renderTarget2D)
    {
        spriteBatch.TryEnd(out var snapshot);

        graphicsDevice.SetRenderTarget(renderTarget2D);
        graphicsDevice.Clear(Color.Transparent);

        spriteBatch.Begin(
            snapshot.SortMode,
            snapshot.BlendState,
            snapshot.SamplerState,
            snapshot.DepthStencilState,
            snapshot.RasterizerState,
            snapshot.Effect,
            snapshot.TransformMatrix
        );

        return new TemporaryRestartContext(spriteBatch, graphicsDevice, snapshot);
    }

    public static void BeginWithSnapshot(this SpriteBatch spriteBatch, SpriteBatchSnapshot snapshot)
    {
        spriteBatch.Begin(
            snapshot.SortMode,
            snapshot.BlendState,
            snapshot.SamplerState,
            snapshot.DepthStencilState,
            snapshot.RasterizerState,
            snapshot.Effect,
            snapshot.TransformMatrix
        );
    }
}
