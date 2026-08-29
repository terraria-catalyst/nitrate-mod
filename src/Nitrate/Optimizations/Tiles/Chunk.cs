using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework.Graphics;

namespace Nitrate.Optimizations;

internal sealed class Chunk(RenderTarget2D renderTarget) : IDisposable
{
    public RenderTarget2D RenderTarget { get; } = renderTarget;

    public List<AnimatedPoint> AnimatedPoints { get; } = new();

    public void Dispose()
    {
        RenderTarget.Dispose();
    }
}
