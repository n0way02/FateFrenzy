using FateFrenzy.Core.Zones;

namespace FateFrenzy.Core.Modes;

internal sealed class SharedFatesMode : IFateGrindMode
{
    public const string ModeId = "shared_fates";

    public string Id => ModeId;
    public string DisplayName => "Shared FATEs";
    public string Description => "Auto-max Shared FATE ranks (66/66) across your selected expansion(s) (ShB, EW, DT).";

    public bool IsComplete(ModeContext ctx)
        => SharedFateTracker.AreAllSelectedZonesComplete(Plugin.Cfg, ctx.Zones);

    public string? GetRemainingDisplay(ModeContext ctx)
    {
        var (maxed, total, loaded) = SharedFateTracker.GetSelectedSummary(Plugin.Cfg);
        if (total == 0) return "No expansions selected";
        if (loaded == 0) return "Loading Shared FATEs...";
        return $"{maxed}/{total} zones MAX";
    }
}
