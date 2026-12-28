using FateFrenzy.Core;
using FateFrenzy.Core.Modes;
using FateFrenzy.Core.Trading;
using FateFrenzy.Core.Zones;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using System.Numerics;

namespace FateFrenzy.Windows.Sections;

// Body of the "Run until" step: the stop-condition selector, its target, and the compact "Then" action.
// The START hero lives in MainWindow; this section no longer owns it.
internal static class GoalSummary
{
    private static readonly Dictionary<string, (FontAwesomeIcon Icon, string Label)> stopVisuals = new()
    {
        [MaxGemstonesMode.ModeId] = (FontAwesomeIcon.Gem,       "Gemstones"),
        [RunCountMode.ModeId]     = (FontAwesomeIcon.ListOl,    "FATEs"),
        [TimeBoxedMode.ModeId]    = (FontAwesomeIcon.Stopwatch, "Time"),
        [SharedFatesMode.ModeId]  = (FontAwesomeIcon.Trophy,    "Shared FATEs"),
        [FollowLeaderMode.ModeId] = (FontAwesomeIcon.Users,     "Follow Leader"),
        [EndlessMode.ModeId]      = (FontAwesomeIcon.Infinity,  "Endless"),
    };

    private static string quickJoinCode = "";

    public static void Draw(Configuration cfg)
    {
        ImGui.BeginGroup();
        DrawSelector(cfg);
        ImGui.Spacing();
        DrawTargetRow(cfg);

        if (cfg.ActiveMode.Id != EndlessMode.ModeId)
            DrawThenRow(cfg);
        ImGui.EndGroup();
        Tutorial.RegisterTarget("goal_summary");
    }

    private static readonly AfterRunAction[] afterRunOrder =
        [AfterRunAction.StayLoggedIn, AfterRunAction.ReturnToInn, AfterRunAction.Logout, AfterRunAction.CloseGame, AfterRunAction.ExecuteCommands];

    private static void DrawThenRow(Configuration cfg)
    {
        ImGui.AlignTextToFramePadding();
        Caption("Then");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(220f * ImGuiHelpers.GlobalScale);
        using (var combo = ImRaii.Combo("##afterrun", AfterRunLabel(cfg.AfterRun)))
        {
            if (combo)
            {
                foreach (var a in afterRunOrder)
                {
                    if (ImGui.Selectable(AfterRunLabel(a), a == cfg.AfterRun))
                    {
                        cfg.AfterRun = a;
                        cfg.SaveDebounced();
                    }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(AfterRunTooltip(a));
                }
            }
        }

        if (cfg.AfterRun == AfterRunAction.ExecuteCommands || cfg.AfterRunExecuteCommands)
        {
            ImGui.SameLine(0, 8f * ImGuiHelpers.GlobalScale);
            if (ImGui.SmallButton($"Edit commands ({cfg.AfterRunCommands.Count})##edit_afterrun_cmds"))
            {
                Plugin.Instance.ConfigWindow.SelectTabByName("General");
                Plugin.Instance.ConfigWindow.IsOpen = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Configure your After-Run slash commands in Settings -> General.");
        }
    }

    private static string AfterRunLabel(AfterRunAction a) => a switch
    {
        AfterRunAction.StayLoggedIn    => "Stay where you are",
        AfterRunAction.ReturnToInn     => "Return to the inn",
        AfterRunAction.Logout          => "Log out to title",
        AfterRunAction.CloseGame       => "Close the game",
        AfterRunAction.ExecuteCommands => "Execute custom commands",
        _                              => a.ToString(),
    };

    private static string AfterRunTooltip(AfterRunAction a) => a switch
    {
        AfterRunAction.StayLoggedIn    => "Just stop. You're left standing wherever the last FATE ended.",
        AfterRunAction.ReturnToInn     => "Travel to your Grand Company city and enter the inn room.",
        AfterRunAction.Logout          => "Log out to the title screen.",
        AfterRunAction.CloseGame       => "Close FFXIV entirely (via XIVLauncher's /xlkill).",
        AfterRunAction.ExecuteCommands => "Run your configured custom slash commands in order (Settings -> General).",
        _                              => "",
    };

    private static void DrawSelector(Configuration cfg)
    {
        var modes = FateGrindModes.All;
        var activeId = cfg.ActiveMode.Id;
        var avail = ImGui.GetContentRegionAvail().X;
        var gap = 6f * ImGuiHelpers.GlobalScale;
        var segW = (avail - gap * (modes.Count - 1)) / modes.Count;
        var segH = ImGui.GetFrameHeight() * 1.3f;

        for (var i = 0; i < modes.Count; i++)
        {
            if (i > 0) ImGui.SameLine(0, gap);
            var mode = modes[i];
            var (icon, label) = stopVisuals.TryGetValue(mode.Id, out var v)
                ? v
                : (FontAwesomeIcon.Flag, mode.DisplayName);

            if (DrawSegment(icon, label, mode.Id == activeId, new Vector2(segW, segH)))
            {
                cfg.ModeId = mode.Id;
                if (mode.Id == SharedFatesMode.ModeId)
                {
                    if (!SharedFateTracker.HasAnyExpansionSelected(cfg))
                        cfg.SharedFateIncludeDT = true;
                    SharedFateTracker.EnsureRefreshed(force: true);
                    SharedFateTracker.SyncSelectedZones(cfg);
                }
                cfg.SaveDebounced();
            }
        }
    }

    private static bool DrawSegment(FontAwesomeIcon icon, string label, bool selected, Vector2 size)
    {
        var origin = ImGui.GetCursorScreenPos();
        var end = origin + size;
        var dl = ImGui.GetWindowDrawList();
        var hovered = ImGui.IsMouseHoveringRect(origin, end);

        var bg = selected ? Vector4.Lerp(Styling.CardBg, Styling.AccentViolet, 0.22f)
            : hovered ? Styling.CardBgHover : Styling.CardBgSoft;
        var border = selected ? Styling.AccentViolet
            : hovered ? Styling.AccentViolet * 0.5f : Styling.BorderDim;
        var textColor = selected ? Styling.TextStrong : Styling.TextSecondary;

        dl.AddRectFilled(origin, end, ImGui.GetColorU32(bg), 6f);
        dl.AddRect(origin, end, ImGui.GetColorU32(border), 6f, ImDrawFlags.None, selected ? 2f : 1f);

        var iconStr = icon.ToIconString();
        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            iconSize = ImGui.CalcTextSize(iconStr);
        var labelSize = ImGui.CalcTextSize(label);
        var innerGap = 6f * ImGuiHelpers.GlobalScale;
        var startX = origin.X + (size.X - (iconSize.X + innerGap + labelSize.X)) * 0.5f;
        var midY = origin.Y + size.Y * 0.5f;

        ImGui.SetCursorScreenPos(new Vector2(startX, midY - iconSize.Y * 0.5f));
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, textColor))
            ImGui.TextUnformatted(iconStr);

        ImGui.SetCursorScreenPos(new Vector2(startX + iconSize.X + innerGap, midY - labelSize.Y * 0.5f));
        using (ImRaii.PushColor(ImGuiCol.Text, textColor))
            ImGui.TextUnformatted(label);

        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(size);

        if (hovered)
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left)) return true;
        }
        return false;
    }

    private static void DrawTargetRow(Configuration cfg)
    {
        ImGui.AlignTextToFramePadding();
        switch (cfg.ActiveMode.Id)
        {
            case MaxGemstonesMode.ModeId:
            {
                Caption("Stop at");
                ImGui.SameLine();
                ImGui.SetNextItemWidth(90);
                var target = cfg.TargetGemstoneCount;
                if (ImGui.InputInt("##gemcnt", ref target, 50, 250))
                {
                    cfg.TargetGemstoneCount = Math.Clamp(target, 1, AfgConstants.BicolorCap);
                    cfg.SaveDebounced();
                }
                ImGui.SameLine();
                Dim($"gems  ·  have {GemstoneCatalog.CurrentWalletCount()}");
                break;
            }
            case RunCountMode.ModeId:
            {
                Caption("Stop after");
                ImGui.SameLine();
                ImGui.SetNextItemWidth(80);
                var count = cfg.TargetFateCount;
                if (ImGui.InputInt("##cnt", ref count, 5, 25))
                {
                    cfg.TargetFateCount = Math.Clamp(count, 1, 9999);
                    cfg.SaveDebounced();
                }
                ImGui.SameLine();
                Dim("FATEs");
                break;
            }
            case TimeBoxedMode.ModeId:
            {
                Caption("Stop after");
                ImGui.SameLine();
                ImGui.SetNextItemWidth(80);
                var mins = cfg.TargetMinutes;
                if (ImGui.InputInt("##mins", ref mins, 5, 30))
                {
                    cfg.TargetMinutes = Math.Clamp(mins, 1, 1440);
                    cfg.SaveDebounced();
                }
                ImGui.SameLine();
                Dim("minutes");
                break;
            }
            case SharedFatesMode.ModeId:
            {
                SharedFateTracker.EnsureRefreshed();
                var scale = ImGuiHelpers.GlobalScale;
                var changed = false;

                Caption("Expansions");
                ImGui.SameLine(0, 8f * scale);
                var shb = cfg.SharedFateIncludeShB;
                if (ImGui.Checkbox("ShB##sf_shb", ref shb)) { cfg.SharedFateIncludeShB = shb; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Include Shadowbringers Shared FATE zones (6 zones, Rank 3 MAX)");

                ImGui.SameLine(0, 10f * scale);
                var ew = cfg.SharedFateIncludeEW;
                if (ImGui.Checkbox("EW##sf_ew", ref ew)) { cfg.SharedFateIncludeEW = ew; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Include Endwalker Shared FATE zones (6 zones, Rank 3 MAX)");

                ImGui.SameLine(0, 10f * scale);
                var dt = cfg.SharedFateIncludeDT;
                if (ImGui.Checkbox("DT##sf_dt", ref dt)) { cfg.SharedFateIncludeDT = dt; changed = true; }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("Include Dawntrail Shared FATE zones (6 zones, Rank 4 MAX)");

                if (changed)
                {
                    SharedFateTracker.SyncSelectedZones(cfg);
                    cfg.SaveDebounced();
                }

                var (maxed, total, loaded) = SharedFateTracker.GetSelectedSummary(cfg);
                var summaryTxt = total == 0
                    ? "pick 1-3 expansions"
                    : loaded == 0
                        ? "loading..."
                        : $"{maxed}/{total} zones MAX";
                var summaryCol = total > 0 && maxed == total && loaded == total
                    ? Styling.AccentMint
                    : Styling.AccentAmber;

                ImGui.SameLine(0, 12f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, summaryCol))
                    ImGui.TextUnformatted($"·  {summaryTxt}");

                ImGui.SameLine(0, 10f * scale);
                if (ImGui.SmallButton("Sync Zones##sf_sync"))
                    SharedFateTracker.SyncSelectedZones(cfg);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Fill your zone queue above with all unlocked, non-MAX zones from your checked expansion(s).");

                ImGui.SameLine(0, 4f * scale);
                using (ImRaii.PushFont(UiBuilder.IconFont))
                {
                    if (ImGui.SmallButton($"{FontAwesomeIcon.Sync.ToIconString()}##sf_ref"))
                        SharedFateTracker.EnsureRefreshed(force: true);
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("Refresh live Shared FATE progress.");
                break;
            }
            case FollowLeaderMode.ModeId:
            {
                var together = Plugin.Instance.Together;
                var scale = ImGuiHelpers.GlobalScale;
                if (together.IsConnected)
                {
                    var leaderName = together.Leader?.PlayerName ?? "Leader";
                    var roleText = together.IsLeader
                        ? $"Room {together.ActiveRoomCode}  ·  You are Leader ({together.Members.Count}/8)"
                        : $"Room {together.ActiveRoomCode}  ·  Following {leaderName} ({together.Members.Count}/8) — no zones needed!";
                    using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentMint))
                        ImGui.TextUnformatted(roleText);
                }
                else
                {
                    Caption("Room Code");
                    ImGui.SameLine(0, 8f * scale);
                    ImGui.SetNextItemWidth(135f * scale);
                    ImGui.InputTextWithHint("##fl_roomcode", "FF-XXXX-XXXX", ref quickJoinCode, 20);
                    ImGui.SameLine(0, 6f * scale);
                    if (ImGui.SmallButton("Join Room##fl_join"))
                    {
                        var c = quickJoinCode.Trim();
                        if (!string.IsNullOrEmpty(c))
                            _ = together.JoinRoomAsync(c);
                    }
                    ImGui.SameLine(0, 8f * scale);
                    Dim(together.IsPendingApproval ? "Awaiting approval..." : "Enter Leader's code (no zones needed)");
                }
                break;
            }
            default:
                Dim("Rotates the selected zones until you press Stop.");
                break;
        }
    }

    private static void Caption(string text)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.TextSecondary))
            ImGui.TextUnformatted(text);
    }

    private static void Dim(string text)
    {
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.TextDim))
            ImGui.TextUnformatted(text);
    }
}
