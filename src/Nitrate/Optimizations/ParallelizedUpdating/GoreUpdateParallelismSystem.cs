using System;
using JetBrains.Annotations;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Nitrate.API.Listeners;
using Nitrate.API.Threading;
using Terraria;
using Terraria.ModLoader;

namespace Nitrate.Optimizations;

/// <summary>
///     Rewrites the gore update loop to use parallelism since gore updating
///     (typically) isn't dependent on the states of other gore.
/// </summary>
/// <remarks>
///     The vanilla loop lives in <see cref="Main.DoUpdateInWorld" />, between
///     <c>SystemLoader.PreUpdateGores</c> and <c>PostUpdateGores</c>. The
///     parallel form preserves the vanilla per-gore error recovery (reset the
///     gore slot on exception) and defers thread-unsafe lighting calls to the
///     main thread via the watchdog, exactly like the dust update system.
/// </remarks>
[UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
internal sealed class GoreUpdateParallelismSystem : ModSystem
{
    public override void OnModLoad()
    {
        base.OnModLoad();

        IL_Main.DoUpdateInWorld += ParallelizeGoreUpdates;
    }

    private static void ParallelizeGoreUpdates(ILContext il)
    {
        ILCursor c = new(il);

        // Anchor: SystemLoader.PreUpdateGores() directly precedes the
        // "for (int m = 0; m < Main.maxGore; m++)" loop.
        if (!c.TryGotoNext(MoveType.After, x => x.MatchCallOrCallvirt(typeof(SystemLoader), nameof(SystemLoader.PreUpdateGores))))
        {
            throw new("Could not find PreUpdateGores call in Main.DoUpdateInWorld");
        }

        // Run the parallel gore update on the main thread, then skip the
        // vanilla sequential loop entirely by branching past it (branching
        // around the try/catch region from the outside is legal IL).
        c.EmitDelegate(ParallelUpdateGores);

        var afterLoop = il.DefineLabel();

        c.Emit(OpCodes.Br, afterLoop);

        var postUpdateCursor = c.Clone();

        if (!postUpdateCursor.TryGotoNext(MoveType.Before, x => x.MatchCallOrCallvirt(typeof(SystemLoader), nameof(SystemLoader.PostUpdateGores))))
        {
            throw new Exception("Could not find PostUpdateGores call in Main.DoUpdateInWorld");
        }

        postUpdateCursor.MarkLabel(afterLoop);
    }

    private static void ParallelUpdateGores()
    {
        // Skip the parallel dispatch entirely when no gore is active: an
        // empty For pass costs more than the vanilla inline scan it replaces.
        var anyActiveGore = false;

        for (var i = 0; i < Main.maxGore; i++)
        {
            if (Main.gore[i].active)
            {
                anyActiveGore = true;

                break;
            }
        }

        if (!anyActiveGore)
        {
            return;
        }

        ThreadUnsafeCallWatchdog.Enable();

        try
        {
            FasterParallel.For(
                0,
                Main.maxGore,
                (inclusive, exclusive, _) =>
                {
                    for (var m = inclusive; m < exclusive; m++)
                    {
                        try
                        {
                            Main.gore[m].Update();
                        }
                        catch
                        {
                            // Vanilla error recovery: reset the gore slot.
                            Main.gore[m] = new Gore();
                        }
                    }
                }
            );
        }
        finally
        {
            ThreadUnsafeCallWatchdog.Disable();
        }
    }
}
