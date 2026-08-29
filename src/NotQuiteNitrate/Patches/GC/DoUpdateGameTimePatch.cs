using System;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.ModLoader;

namespace NotQuiteNitrate.Patches.GC;

/// <summary>
///     Main.DoUpdate allocates a GameTime and a TimeSpan every accepted tick.
///     GameTime's properties are settable, so a cached instance can be mutated
///     in place with identical semantics.
/// </summary>
internal sealed class DoUpdateGameTimePatch : ModSystem
{
    private static readonly GameTime cachedGameTime = new();
    private static MethodInfo? setTotalGameTime;
    private static MethodInfo? setElapsedGameTime;

    public override void OnModLoad()
    {
        base.OnModLoad();

        if (Main.dedServ)
        {
            return;
        }

        setTotalGameTime = typeof(GameTime).GetProperty(nameof(GameTime.TotalGameTime))!.SetMethod!;
        setElapsedGameTime = typeof(GameTime).GetProperty(nameof(GameTime.ElapsedGameTime))!.SetMethod!;

        var doUpdate = typeof(Main)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "DoUpdate");

        if (doUpdate is null)
        {
            throw new Exception("[NQN] Main.DoUpdate not found");
        }

        try
        {
            MonoModHooks.Modify(doUpdate, Apply);
        }
        catch (Exception e)
        {
            // Fail-soft: a version drift in the pattern must not disable the
            // whole mod - the game just keeps the vanilla allocations.
            ModContent.GetInstance<ModImpl>().Logger.Warn($"[NQN] DoUpdateGameTimePatch skipped: {e.Message}");
        }
    }

    private static void Apply(ILContext il)
    {
        var c = new ILCursor(il);

        // Vanilla: gameTime = new GameTime(gameTime.TotalGameTime, new TimeSpan(166666));
        // with a ref parameter the store is a stobj; the constant is emitted
        // as ldc.i4 + conv.i8 (Roslyn shortens small long constants), so the
        // sequence is located by walking back from newobj GameTime to the
        // get_TotalGameTime call instead of assuming the constant's form.
        if (!c.TryGotoNext(MoveType.Before, x => x.MatchNewobj<GameTime>()))
        {
            throw new Exception("newobj GameTime not found in Main.DoUpdate");
        }

        var getTotalIndex = -1;

        for (var i = c.Index - 1; i >= 0 && c.Index - i < 8; i--)
        {
            var instr = il.Instrs[i];

            if (instr.OpCode == OpCodes.Callvirt
                && instr.Operand is Mono.Cecil.MethodReference { Name: "get_TotalGameTime", DeclaringType: { FullName: "Microsoft.Xna.Framework.GameTime" } })
            {
                getTotalIndex = i;

                break;
            }
        }

        if (getTotalIndex < 0)
        {
            throw new Exception("get_TotalGameTime not found before newobj GameTime");
        }

        // Remove everything between the get_TotalGameTime call (inclusive of
        // the trailing newobj GameTime) — its [total TimeSpan] result stays on
        // the stack.
        c.Index = getTotalIndex + 1;

        while (c.Next is { } next && !next.MatchNewobj<GameTime>())
        {
            c.Remove();
        }

        c.Remove();

        var totalVar = new VariableDefinition(il.Import(typeof(TimeSpan)));
        il.Body.Variables.Add(totalVar);

        // Stack: [total]. Mutate the cached instance and leave it on the stack
        // for the original store (stobj through the ref parameter).
        c.Emit(OpCodes.Stloc, totalVar);
        c.Emit(OpCodes.Ldsfld, typeof(DoUpdateGameTimePatch).GetField(nameof(cachedGameTime), BindingFlags.NonPublic | BindingFlags.Static)!);
        c.Emit(OpCodes.Dup);
        c.Emit(OpCodes.Ldloc, totalVar);
        c.Emit(OpCodes.Callvirt, setTotalGameTime);
        c.Emit(OpCodes.Ldc_I4, 166666);
        c.Emit(OpCodes.Conv_I8);
        c.Emit(OpCodes.Newobj, typeof(TimeSpan).GetConstructor(new[] { typeof(long) })!);
        c.Emit(OpCodes.Callvirt, setElapsedGameTime);
    }
}
