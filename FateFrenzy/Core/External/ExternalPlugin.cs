using FateFrenzy.Core.Ipc;
using ECommons.DalamudServices;

namespace FateFrenzy.Core.External;

public enum ExternalPlugin
{
    Vnavmesh,
    BossMod,
    TextAdvance,
    Lifestream,
    RotationSolver,
    WrathCombo,
}

public sealed record ExternalPluginInfo(
    string InternalName,
    string DisplayName,
    string RepoUrl,
    string Purpose,
    bool Required,
    // Alternate InternalNames (community forks with the same IPC surface).
    string[]? Aliases = null);

public static class ExternalPlugins
{
    public static readonly IReadOnlyDictionary<ExternalPlugin, ExternalPluginInfo> Catalog
        = new Dictionary<ExternalPlugin, ExternalPluginInfo>
    {
        [ExternalPlugin.Vnavmesh] = new(
            InternalName: "MappingTheRealm",
            DisplayName: "MappingTheRealm",
            RepoUrl: "https://love.puni.sh/ment.json",
            Purpose: "Pathfinding and movement to FATEs (official successor to vnavmesh; legacy vnavmesh is still supported).",
            Required: true,
            Aliases: ["vnavmesh"]),
        [ExternalPlugin.BossMod] = new(
            InternalName: "BossMod",
            DisplayName: "BossMod",
            RepoUrl: "https://puni.sh/api/repository/veyn",
            Purpose: "Auto-rotation, targeting, and AoE dodging during FATE combat (recommended; BossMod Reborn is also supported).",
            Required: false,
            Aliases: ["BossModReborn", "vbm"]),
        [ExternalPlugin.TextAdvance] = new(
            InternalName: "TextAdvance",
            DisplayName: "TextAdvance",
            RepoUrl: "https://raw.githubusercontent.com/NightmareXIV/MyDalamudPlugins/main/pluginmaster.json",
            Purpose: "Talk-skip during Collect FATE turn-ins (scoped, only enabled mid-Collect).",
            Required: true),
        [ExternalPlugin.Lifestream] = new(
            InternalName: "Lifestream",
            DisplayName: "Lifestream",
            RepoUrl: "https://raw.githubusercontent.com/NightmareXIV/MyDalamudPlugins/main/pluginmaster.json",
            Purpose: "Instance hopping, local aetheryte travel, and cross-world visits.",
            Required: false),
        [ExternalPlugin.RotationSolver] = new(
            InternalName: "RotationSolver",
            DisplayName: "Rotation Solver Reborn",
            RepoUrl: "https://raw.githubusercontent.com/FFXIV-CombatReborn/CombatRebornRepo/main/pluginmaster.json",
            Purpose: "Optional automated combat rotation solver.",
            Required: false,
            Aliases: ["RotationSolverReborn"]),
        [ExternalPlugin.WrathCombo] = new(
            InternalName: "WrathCombo",
            DisplayName: "Wrath Combo",
            RepoUrl: "https://love.puni.sh/ment.json",
            Purpose: "Optional automated combat rotation combo plugin (/wrath auto).",
            Required: false),
    };

    public static IEnumerable<ExternalPlugin> All => Catalog.Keys;

    public static bool IsInstalled(ExternalPlugin plugin)
    {
        var info = Catalog[plugin];
        var loadedByName = Svc.PluginInterface.InstalledPlugins.Any(p =>
            p.IsLoaded
            && (p.InternalName.Equals(info.InternalName, StringComparison.OrdinalIgnoreCase)
                || (info.Aliases is not null && info.Aliases.Any(a => p.InternalName.Equals(a, StringComparison.OrdinalIgnoreCase)))));
        if (loadedByName) return true;

        // Fallback to live IPC detection so forks / alternate InternalNames still work reliably.
        return plugin switch
        {
            ExternalPlugin.BossMod  => BossModIPC.Instance.IsAvailable,
            ExternalPlugin.Vnavmesh => NavmeshIPC.Instance.IsAvailable,
            _                       => false,
        };
    }

    public static bool IsRequiredForCurrentConfig(ExternalPlugin plugin)
    {
        if (Catalog[plugin].Required) return true;
        var cfg = Plugin.Cfg;
        return plugin switch
        {
            ExternalPlugin.BossMod        => cfg.RotationPlugin is "BossMod" or "BossModReborn"
                                          || cfg.DodgingPlugin is "BossMod" or "BossModReborn",
            ExternalPlugin.RotationSolver => cfg.RotationPlugin == "RotationSolver",
            ExternalPlugin.WrathCombo     => cfg.RotationPlugin == "Wrath",
            _                             => false,
        };
    }

    public static bool IsRelevantForCurrentConfig(ExternalPlugin plugin)
        => IsRequiredForCurrentConfig(plugin)
        || plugin == ExternalPlugin.Lifestream
        || IsInstalled(plugin);

    public static bool AllRequiredInstalled()
        => All.Where(IsRequiredForCurrentConfig).All(IsInstalled);

    // True when the user still has legacy vnavmesh loaded without MappingTheRealm.
    // Advisory only — vnavmesh remains supported while users migrate to MappingTheRealm.
    public static bool IsUsingLegacyVnavmeshOnly()
    {
        var hasMtr = Svc.PluginInterface.InstalledPlugins.Any(p =>
            p.IsLoaded && p.InternalName.Equals("MappingTheRealm", StringComparison.OrdinalIgnoreCase));
        if (hasMtr) return false;
        return Svc.PluginInterface.InstalledPlugins.Any(p =>
            p.IsLoaded && p.InternalName.Equals("vnavmesh", StringComparison.OrdinalIgnoreCase));
    }

    // Loaded in Dalamud but its own in-plugin toggle is off. Advisory only — AFG drives
    // TextAdvance via external control, so this never gates the grind, it only warns.
    public static bool IsInstalledButDisabled(ExternalPlugin plugin)
        => plugin == ExternalPlugin.TextAdvance
           && IsInstalled(plugin)
           && !TextAdvanceIPC.IsPluginEnabled();
}
