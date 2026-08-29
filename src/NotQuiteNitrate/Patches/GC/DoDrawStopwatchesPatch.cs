using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.ModLoader;

namespace NotQuiteNitrate.Patches.GC;

/// <summary>
///     Main.DoDraw allocates two Stopwatch instances every frame for the draw
///     and map budgets. Both are created, started and read within a single
///     call, so they can be cached and Restart()-ed, removing two heap
///     allocations per frame.
/// </summary>
internal sealed class DoDrawStopwatchesPatch : ModSystem
{
    private static readonly Stopwatch firstWatch = new();
    private static readonly Stopwatch secondWatch = new();
    private static FieldInfo? firstWatchField;
    private static FieldInfo? secondWatchField;

    public override void OnModLoad()
    {
        base.OnModLoad();

        if (Main.dedServ)
        {
            return;
        }

        var doDraw = typeof(Main)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "DoDraw");

        if (doDraw is null)
        {
            throw new("[NQN] Main.DoDraw not found");
        }

        try
        {
            MonoModHooks.Modify(
                doDraw,
                static il =>
                {
                    var c = new ILCursor(il);
                    var occurrence = 0;

                    while (c.TryGotoNext(MoveType.Before, x => x.MatchNewobj<Stopwatch>()))
                    {
                        if (occurrence > 1)
                        {
                            throw new("[NQN] DoDraw: more Stopwatch allocations than expected");
                        }

                        c.Remove();

                        var field = occurrence == 0
                            ? firstWatchField ??= typeof(DoDrawStopwatchesPatch).GetField(nameof(firstWatch), BindingFlags.NonPublic | BindingFlags.Static)!
                            : secondWatchField ??= typeof(DoDrawStopwatchesPatch).GetField(nameof(secondWatch), BindingFlags.NonPublic | BindingFlags.Static)!;

                        c.Emit(OpCodes.Ldsfld, field);
                        c.Emit(OpCodes.Dup);
                        c.Emit(OpCodes.Callvirt, typeof(Stopwatch).GetMethod(nameof(Stopwatch.Restart), Type.EmptyTypes)!);

                        occurrence++;
                    }

                    if (occurrence != 2)
                    {
                        throw new($"[NQN] DoDraw: expected 2 Stopwatch allocations, found {occurrence}");
                    }
                }
            );
        }
        catch (Exception e)
        {
            // Fail-soft: a version drift in the pattern must not disable the
            // whole mod - the game just keeps the vanilla allocations.
            ModContent.GetInstance<ModImpl>().Logger.Warn($"[NQN] DoDrawStopwatchesPatch skipped: {e.Message}");
        }
    }
}
