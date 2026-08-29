using JetBrains.Annotations;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Nitrate.API.Threading;
using Terraria;
using Terraria.ModLoader;

namespace Nitrate.Optimizations;

/// <summary>
///     Rewrites the rain update method to use parallelism since rain updating
///     (typically) isn't dependent on the states of other rain.
/// </summary>
[UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
internal class RainUpdateParallelismSystem : ModSystem
{
    public override void OnModLoad()
    {
        base.OnModLoad();

        IL_Main.DrawRain += ParallelizeRain;
    }

    private static void ParallelizeRain(ILContext il)
    {
        ILCursor c = new(il);

        c.EmitDelegate(
            () =>
            {
                // Vanilla updates rain inside DrawRain every frame regardless
                // of Main.raining (leftover drops must keep falling), and only
                // updates active drops.
                FasterParallel.For(
                    0,
                    Main.maxRain,
                    (inclusive, exclusive, _) =>
                    {
                        for (var i = inclusive; i < exclusive; i++)
                        {
                            if (Main.rain[i].active)
                            {
                                Main.rain[i].Update();
                            }
                        }
                    }
                );
            }
        );

        c.Emit(OpCodes.Ret);
    }
}
