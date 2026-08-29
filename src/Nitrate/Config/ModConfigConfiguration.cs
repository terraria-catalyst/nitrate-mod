using System.ComponentModel;
using JetBrains.Annotations;
using Nitrate.API.Config;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace Nitrate.Config;

internal sealed class ModConfigConfiguration : IConfiguration
{
    /// <summary>
    ///     The <see cref="ModConfig" /> implementation of Nitrate's
    ///     <see cref="IConfiguration" />.
    /// </summary>
    [UsedImplicitly(ImplicitUseKindFlags.InstantiatedWithFixedConstructorSignature)]
    private sealed class NitrateConfig : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ClientSide;

        [DefaultValue(true)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool ExperimentalTileRenderer { get; set; }

        [DefaultValue(false)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool ExperimentalTileRendererWarning { get; set; }

        [DefaultValue(true)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool UsesNewLaserRulerRendering { get; set; }

        [DefaultValue(true)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool UsesAsyncSceneMetrics { get; set; }

        [DefaultValue(true)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool UsesFasterPylonSystem { get; set; }

        [DefaultValue(true)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool ExperimentalGoreRenderer { get; set; }

        [DefaultValue(false)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool DebugProfiler { get; set; }

        [DefaultValue(300)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public int DebugProfilerFlushIntervalFrames { get; set; }

        /*[DefaultValue(true)]
        [UsedImplicitly(ImplicitUseKindFlags.Access | ImplicitUseKindFlags.Assign)]
        public bool FasterCursor { get; set; }*/
    }

    private static NitrateConfig Config => ModContent.GetInstance<NitrateConfig>();

    bool IConfiguration.UsesExperimentalTileRenderer
    {
        get => Config.ExperimentalTileRenderer;
        set => Config.ExperimentalTileRenderer = value;
    }

    bool IConfiguration.DisabledExperimentalTileRendererWarning
    {
        get => Config.ExperimentalTileRendererWarning;
        set => Config.ExperimentalTileRendererWarning = value;
    }

    bool IConfiguration.UsesNewLaserRulerRendering
    {
        get => Config.UsesNewLaserRulerRendering;
        set => Config.UsesNewLaserRulerRendering = value;
    }

    bool IConfiguration.UsesAsyncSceneMetrics
    {
        get => Config.UsesAsyncSceneMetrics;
        set => Config.UsesAsyncSceneMetrics = value;
    }

    bool IConfiguration.UsesFasterPylonSystem
    {
        get => Config.UsesFasterPylonSystem;
        set => Config.UsesFasterPylonSystem = value;
    }

    bool IConfiguration.ExperimentalGoreRenderer => Config.ExperimentalGoreRenderer;

    bool IConfiguration.DebugProfiler => Config.DebugProfiler;

    int IConfiguration.DebugProfilerFlushIntervalFrames => Config.DebugProfilerFlushIntervalFrames;
}
