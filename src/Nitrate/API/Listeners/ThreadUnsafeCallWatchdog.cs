using System;
using System.Collections.Concurrent;
using JetBrains.Annotations;
using Terraria;
using Terraria.ModLoader;

namespace Nitrate.API.Listeners;

/// <summary>
///     A static, toggleable watchdog that hooks into various unsafe methods to
///     suspend their execution until the watchdog is disabled.
/// </summary>
/// <remarks>
///     Deferred calls are stored as struct records instead of closures:
///     dust AI can issue hundreds of <c>AddLight</c> calls per frame and a
///     closure per call is measurable garbage.
/// </remarks>
public static class ThreadUnsafeCallWatchdog
{
    private readonly record struct DeferredLight(int I, int J, float A, float B, float C, bool Torch);

    [UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
    private sealed class ThreadUnsafeCallWatchdogImpl : ModSystem
    {
        public override void Load()
        {
            base.Load();

            On_Lighting.AddLight_int_int_int_float += On_LightingOnAddLight_int_int_int_float;
            On_Lighting.AddLight_int_int_float_float_float += AddLight_int_int_float_float_float;
        }

        private static void On_LightingOnAddLight_int_int_int_float(On_Lighting.orig_AddLight_int_int_int_float orig, int i, int j, int torchId, float lightAmount)
        {
            if (Enabled)
            {
                deferred_lights.Enqueue(new DeferredLight(i, j, torchId, lightAmount, 0, Torch: true));

                return;
            }

            orig(i, j, torchId, lightAmount);
        }

        private static void AddLight_int_int_float_float_float(On_Lighting.orig_AddLight_int_int_float_float_float orig, int i, int j, float r, float g, float b)
        {
            if (Enabled)
            {
                deferred_lights.Enqueue(new DeferredLight(i, j, r, g, b, Torch: false));

                return;
            }

            orig(i, j, r, g, b);
        }
    }

    private static readonly ConcurrentQueue<DeferredLight> deferred_lights = new();

    /// <summary>
    ///     Whether the watchdog is currently enabled.
    /// </summary>
    public static bool Enabled { get; private set; }

    /// <summary>
    ///     Enables the watchdog.
    /// </summary>
    public static void Enable()
    {
        Enabled = true;
        deferred_lights.Clear();
    }

    /// <summary>
    ///     Disables the watchdog and executes all pending actions.
    /// </summary>
    public static void Disable()
    {
        // Disabled first so replayed calls pass straight through the hooks.
        Enabled = false;

        while (deferred_lights.TryDequeue(out var light))
        {
            if (light.Torch)
            {
                Lighting.AddLight(light.I, light.J, (int)light.A, light.B);
            }
            else
            {
                Lighting.AddLight(light.I, light.J, light.A, light.B, light.C);
            }
        }
    }
}
