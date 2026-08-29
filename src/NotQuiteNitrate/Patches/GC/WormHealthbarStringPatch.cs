using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.ModLoader;

namespace NotQuiteNitrate.Patches.GC;

/// <summary>
///     Main.DrawInterface_Healthbar_Worm formats an int to a string for every
///     segment of the Old One's Army health bar each frame. Values repeat
///     heavily, so the formatted strings are cached.
/// </summary>
internal sealed class WormHealthbarStringPatch : ModSystem
{
    private static readonly Dictionary<int, string> cache = new();

    public override void OnModLoad()
    {
        base.OnModLoad();

        if (Main.dedServ)
        {
            return;
        }

        var method = typeof(Main)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "DrawInterface_Healthbar_Worm");

        if (method is null)
        {
            throw new("[NQN] Main.DrawInterface_Healthbar_Worm not found");
        }

        var intToString = typeof(int).GetMethod(nameof(int.ToString), Type.EmptyTypes)!;
        var cachedInt = typeof(WormHealthbarStringPatch).GetMethod(nameof(CachedInt), BindingFlags.NonPublic | BindingFlags.Static)!;

        try
        {
            MonoModHooks.Modify(
                method,
                il =>
                {
                    var c = new ILCursor(il);
                    var count = 0;

                    // int.ToString() is invoked via ldloca (address-of the value
                    // type) followed by the call; both are replaced with ldloc +
                    // the cached formatter taking the int by value.
                    while (c.TryGotoNext(MoveType.Before, x => x.MatchCall(intToString)))
                    {
                        c.Index--;

                        if (c.Next?.OpCode != OpCodes.Ldloca && c.Next?.OpCode != OpCodes.Ldloca_S)
                        {
                            throw new("[NQN] Worm healthbar: unexpected pattern before int.ToString()");
                        }

                        var variable = (VariableDefinition)c.Next!.Operand!;
                        c.Remove();
                        c.Remove();
                        c.Emit(OpCodes.Ldloc, variable);
                        c.Emit(OpCodes.Call, cachedInt);

                        count++;
                    }

                    if (count == 0)
                    {
                        throw new("[NQN] Worm healthbar: no int.ToString() calls found");
                    }
                }
            );
        }
        catch (Exception e)
        {
            // Fail-soft: a version drift in the pattern must not disable the
            // whole mod - the game just keeps the vanilla allocations.
            ModContent.GetInstance<ModImpl>().Logger.Warn($"[NQN] WormHealthbarStringPatch skipped: {e.Message}");
        }
    }

    private static string CachedInt(int value)
    {
        if (cache.Count > 65536)
        {
            cache.Clear();
        }

        if (!cache.TryGetValue(value, out var text))
        {
            cache[value] = text = value.ToString();
        }

        return text;
    }
}
