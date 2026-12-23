using FateFrenzy;
using FateFrenzy.Core.Tasks;
using FateFrenzy.Core.Zones;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace FateFrenzy.Windows.Sections;

internal static class ZonePicker
{
    private static ExpansionKind activeExpansion = ExpansionKind.DT;

    public static void Draw(Configuration cfg, AutoFateController controller)
    {
        SharedFateTracker.EnsureRefreshed();

        ImGui.BeginGroup();
        QueueStrip.Draw(cfg, controller);
        ImGui.Spacing();
        Divider();
        ImGui.Spacing();

        var expansions = Enum.GetValues<ExpansionKind>().Reverse().ToArray();
        var width = ImGui.GetContentRegionAvail().X;
        var btnWidth = (width / expansions.Length) - 4f * ImGuiHelpers.GlobalScale;

        for (int i = 0; i < expansions.Length; i++)
        {
            var exp = expansions[i];
            var zones = ZoneRegistry.ByExpansion(exp).ToArray();
            if (zones.Length == 0) continue;

            var territoryIds = zones.Select(z => z.TerritoryId).ToHashSet();
            var selected = cfg.SelectedZones.Count(territoryIds.Contains);
            var label = $"{exp.ShortName()} ({selected}/{zones.Length})";

            var isSelected = activeExpansion == exp;
            
            using (ImRaii.PushColor(ImGuiCol.Button, isSelected ? Styling.AccentViolet : Styling.CardBgSoft))
            using (ImRaii.PushColor(ImGuiCol.ButtonHovered, isSelected ? Styling.AccentVioletSoft : Styling.CardBgHover))
            using (ImRaii.PushColor(ImGuiCol.ButtonActive, isSelected ? Styling.AccentViolet : Styling.CardBg))
            using (ImRaii.PushColor(ImGuiCol.Text, isSelected ? Styling.TextStrong : Styling.TextSecondary))
            using (ImRaii.PushStyle(ImGuiStyleVar.FrameRounding, 6f * ImGuiHelpers.GlobalScale))
            {
                if (ImGui.Button($"{label}##btn_{exp}", new Vector2(btnWidth, 26f * ImGuiHelpers.GlobalScale)))
                {
                    activeExpansion = exp;
                }
            }

            if (i < expansions.Length - 1)
                ImGui.SameLine();
        }

        ImGui.Spacing();
        ImGui.Spacing();

        var activeZones = ZoneRegistry.ByExpansion(activeExpansion).ToArray();
        DrawExpansionContent(activeExpansion, activeZones, cfg, controller);
        ImGui.EndGroup();
        Tutorial.RegisterTarget("zone_picker");
    }

    private static void DrawExpansionContent(ExpansionKind exp, ZoneInfo[] zones, Configuration cfg, AutoFateController controller)
    {
        var territoryIds = zones.Select(z => z.TerritoryId).ToHashSet();
        var selected = cfg.SelectedZones.Count(territoryIds.Contains);

        DrawExpansionToolbar(exp, zones, territoryIds, selected, cfg, controller);
        ImGui.Spacing();

        var byId = ZoneRegistry.Zones.ToDictionary(z => z.TerritoryId);
        var queued = cfg.SelectedZones.Where(byId.ContainsKey).ToList();
        var positions = new Dictionary<uint, int>();
        for (var i = 0; i < queued.Count; i++) positions[queued[i]] = i + 1;

        using var list = ImRaii.Child($"##zlist_{exp}", new Vector2(-1, Layout.ZoneListHeight * ImGuiHelpers.GlobalScale), false);
        foreach (var zone in zones)
        {
            ZoneStateReader.Refresh(zone);
            DrawRow(zone, cfg, controller, positions.GetValueOrDefault(zone.TerritoryId));
        }
    }

    private static void DrawExpansionToolbar(
        ExpansionKind exp, ZoneInfo[] zones, HashSet<uint> territoryIds, int selected,
        Configuration cfg, AutoFateController controller)
    {
        var allSelected = selected == zones.Length;

        var rightLabel = allSelected ? "Clear all" : "Select all";
        var rightWidth = ImGui.CalcTextSize(rightLabel).X + ImGui.GetStyle().FramePadding.X * 2;

        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - rightWidth);

        using (ImRaii.Disabled(controller.Running))
        using (ImRaii.PushColor(ImGuiCol.Text, allSelected ? Styling.AccentRose : Styling.AccentVioletSoft))
            if (ImGui.SmallButton($"{rightLabel}##sel_{exp}"))
            {
                if (allSelected) cfg.SelectedZones.RemoveAll(territoryIds.Contains);
                else foreach (var id in territoryIds)
                    if (!cfg.SelectedZones.Contains(id)) cfg.SelectedZones.Add(id);
                cfg.SaveDebounced();
            }
    }

    private static void DrawRow(ZoneInfo zone, Configuration cfg, AutoFateController controller, int queuePos)
    {
        var sel = cfg.SelectedZones.Contains(zone.TerritoryId);
        var disabled = controller.Running || !zone.Unlocked;

        ImGui.Indent(6f);

        using (ImRaii.Disabled(disabled))
        {
            var b = sel;
            if (ImGui.Checkbox($"##z_{zone.TerritoryId}", ref b))
            {
                if (b && !cfg.SelectedZones.Contains(zone.TerritoryId))
                    cfg.SelectedZones.Add(zone.TerritoryId);
                else if (!b)
                    cfg.SelectedZones.Remove(zone.TerritoryId);
                cfg.SaveDebounced();
            }
        }

        if (disabled && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(controller.Running
                ? "Stop the runner to change zone selection."
                : zone.TerritoryId == 399
                    ? "Locked -- attune to the Idyllshire aetheryte first."
                    : "Locked -- attune an aetheryte in this zone first.");

        ImGui.SameLine();
        var nameColor = zone.Unlocked ? Styling.TextStrong : Styling.TextMuted;
        using (ImRaii.PushColor(ImGuiCol.Text, nameColor))
        {
            if (cfg.RelicModeEnabled && RelicItemResolver.TerritoryToItemName.ContainsKey(zone.TerritoryId))
            {
                var count = RelicItemResolver.GetItemCount(zone.TerritoryId);
                var displayCount = Math.Min(3, count);
                ImGui.TextUnformatted($"{zone.Name} ({displayCount}/3)");
            }
            else
            {
                ImGui.TextUnformatted(zone.Name);
            }
        }

        if (queuePos > 0)
        {
            ImGui.SameLine(0, 6f);
            using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentVioletSoft))
                ImGui.TextUnformatted($"#{queuePos}");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"Position {queuePos} in the grind order.");
        }

        if (SharedFateTracker.IsSharedFateZone(zone.TerritoryId)
            && SharedFateTracker.TryGetProgress(zone.TerritoryId, out var sf)
            && sf.IsLoaded)
        {
            ImGui.SameLine(0, 8f);
            var badgeCol = sf.IsMaxed ? Styling.AccentMint : Styling.AccentAmberSoft;
            using (ImRaii.PushColor(ImGuiCol.Text, badgeCol))
                ImGui.TextUnformatted($"[{sf.ShortBadge}]");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(sf.TooltipText);
        }

        DrawActiveFatePill(zone);

        ImGui.Unindent(6f);
    }

    private static void DrawActiveFatePill(ZoneInfo zone)
    {
        if (zone.ActiveFateCount <= 0) return;
        var pill = $"{zone.ActiveFateCount}";
        var w = ImGui.CalcTextSize(pill).X + 14f * ImGuiHelpers.GlobalScale;
        ImGui.SameLine(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX() - w);
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentAmber))
            ImGui.TextUnformatted(FontAwesomeIcon.Bolt.ToIconString());
        ImGui.SameLine(0, 4f);
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentAmber))
            ImGui.TextUnformatted(pill);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(zone.ActiveFateCount == 1
                ? "1 FATE active here right now."
                : $"{zone.ActiveFateCount} FATEs active here right now.");
    }

    private static void Divider()
    {
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var w = ImGui.GetContentRegionAvail().X;
        dl.AddLine(p, p + new Vector2(w, 0), ImGui.GetColorU32(Styling.Hairline));
        ImGui.Dummy(new Vector2(w, 1f));
    }
}
