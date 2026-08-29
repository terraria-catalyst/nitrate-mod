using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using JetBrains.Annotations;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace Nitrate.Utilities;

/// <summary>
///     Optional debug instrumentation for Nitrate's systems: aggregates
///     per-section wall times and flushes an averaged summary every N
///     frames (one compact line to chat, full detail to the log).
///     Enabled via the DebugProfiler config option; all methods are
///     no-ops when disabled.
/// </summary>
internal static class NitrateDebugProfiler
{
    private sealed class Stats
    {
        public double TotalMs;
        public double MaxMs;
        public long Count;
    }

    private static readonly ConcurrentDictionary<string, Stats> stats = new();
    private static int frames;
    private static long lastTick;
    internal static long lastDoDrawEnd;

    public static bool Enabled => NitrateMod.Configuration.DebugProfiler;

    public static long Begin()
    {
        if (!Enabled)
        {
            return 0;
        }

        return Stopwatch.GetTimestamp();
    }

    public static void Record(string name, double ms)
    {
        if (!Enabled)
        {
            return;
        }

        var entry = stats.GetOrAdd(name, static _ => new());

        lock (entry)
        {
            entry.TotalMs += ms;
            entry.MaxMs = Math.Max(entry.MaxMs, ms);
            entry.Count++;
        }
    }

    public static void End(string name, long begin)
    {
        Record(name, (Stopwatch.GetTimestamp() - begin) * 1000.0 / Stopwatch.Frequency);
    }

    public static void TickFrame()
    {
        if (!Enabled)
        {
            frames = 0;
            return;
        }

        var flushInterval = Math.Clamp(NitrateMod.Configuration.DebugProfilerFlushIntervalFrames, 60, 3600);

        // True frame period: time between consecutive update-phase ticks.
        var now = Stopwatch.GetTimestamp();

        if (lastTick != 0)
        {
            Record("frame:total", (now - lastTick) * 1000.0 / Stopwatch.Frequency);
        }

        lastTick = now;

        if (++frames < flushInterval)
        {
            return;
        }

        frames = 0;

        if (stats.IsEmpty)
        {
            return;
        }

        List<(string Name, double Total, double Max, long Count)> rows = new();

        foreach (var pair in stats)
        {
            lock (pair.Value)
            {
                rows.Add((pair.Key, pair.Value.TotalMs, pair.Value.MaxMs, pair.Value.Count));
            }
        }

        rows.Sort(static (a, b) => b.Total.CompareTo(a.Total));

        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        var pauseMs = GC.GetTotalPauseDuration().TotalMilliseconds;

        StringBuilder log = new($"[Nitrate debug] sections over the last {flushInterval} frames (sorted by total):");

        foreach (var row in rows)
        {
            var count = Math.Max(1, row.Count);
            log.Append($"\n  {row.Name}: avg {row.Total / count:F2}ms, max {row.Max:F2}ms, calls {row.Count}");
        }

        log.Append($"\n  GC since start: pauses {pauseMs:F0}ms total, collections gen0={gen0} gen1={gen1} gen2={gen2}");

        ModContent.GetInstance<NitrateMod>().Logger.Info(log.ToString());

        StringBuilder chat = new("[Nitrate timings] ");

        foreach (var row in rows)
        {
            var count = Math.Max(1, row.Count);
            chat.Append($"{row.Name}={row.Total / count:F2}ms | ");
        }

        chat.Append($"GCpauses={pauseMs:F0}ms");
        Main.NewText(chat.ToString(), Color.Orange);
        stats.Clear();
    }
}

[UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
internal sealed class NitrateDebugProfilerFlushSystem : ModSystem
{
    public override void Load()
    {
        base.Load();

        // Whole-frame halves: whatever the section timings do not account for
        // lives in the difference between these and the observed frame time
        // (present/GPU/vsync) or inside un-instrumented vanilla/mod code.
        On_Main.Update += HookUpdate;
        On_Main.DoDraw += HookDoDraw;
    }

    public override void Unload()
    {
        base.Unload();

        On_Main.Update -= HookUpdate;
        On_Main.DoDraw -= HookDoDraw;
    }

    private static void HookUpdate(On_Main.orig_Update orig, Main self, GameTime gameTime)
    {
        var begin = NitrateDebugProfiler.Begin();

        // Gap between the end of the previous draw and this update: FNA
        // presents the swap chain after Main.Draw returns, so everything the
        // section timings miss (GPU wait / present / pacing) lands here.
        if (NitrateDebugProfiler.lastDoDrawEnd != 0)
        {
            NitrateDebugProfiler.Record("frame:gap", (begin - NitrateDebugProfiler.lastDoDrawEnd) * 1000.0 / Stopwatch.Frequency);
        }

        orig(self, gameTime);
        NitrateDebugProfiler.End("frame:update", begin);
        NitrateDebugProfiler.lastDoDrawEnd = Stopwatch.GetTimestamp();
    }

    private static void HookDoDraw(On_Main.orig_DoDraw orig, Main self, GameTime gameTime)
    {
        var begin = NitrateDebugProfiler.Begin();
        orig(self, gameTime);
        NitrateDebugProfiler.End("frame:draw", begin);
        NitrateDebugProfiler.lastDoDrawEnd = Stopwatch.GetTimestamp();
    }

    public override void PostUpdateEverything()
    {
        base.PostUpdateEverything();

        if (Main.gameMenu)
        {
            return;
        }

        NitrateDebugProfiler.TickFrame();
    }
}
