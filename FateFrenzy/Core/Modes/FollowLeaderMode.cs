namespace FateFrenzy.Core.Modes;

internal sealed class FollowLeaderMode : IFateGrindMode
{
    public const string ModeId = "follow_leader";

    public string Id => ModeId;
    public string DisplayName => "Follow Leader";
    public string Description => "Follow your FATE Together room Leader across worlds, zones, instances, and FATEs — no zone selection required.";

    public bool IsComplete(ModeContext ctx) => false;

    public string? GetRemainingDisplay(ModeContext ctx)
    {
        var together = Plugin.Instance.Together;
        if (!together.IsConnected) return "Not in a room";
        if (together.IsLeader) return $"Leading ({together.Members.Count}/8)";
        return $"Following {together.Leader?.PlayerName ?? "Leader"}";
    }
}
