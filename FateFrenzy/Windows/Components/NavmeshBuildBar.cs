using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FateFrenzy.Core.External;
using FateFrenzy.Core.Ipc;
using System;
using System.Numerics;

namespace FateFrenzy.Windows.Components;

/// <summary>
/// Compact animated progress bar shown whenever MappingTheRealm (or legacy vnavmesh) is actively
/// building the current zone's navigation mesh. Automatically hides once the mesh is ready.
/// </summary>
internal static class NavmeshBuildBar
{
    public static void Draw()
    {
        var nav = NavmeshIPC.Instance;
        var rawProgress = nav.BuildProgress();
        var isReady = nav.IsReady();

        if (isReady && rawProgress < 0f)
            return;

        // Normalize 0..1 (defensively handle 0..100 if a provider ever reports percentage directly).
        var hasPct = rawProgress >= 0f;
        var pct = hasPct
            ? Math.Clamp(rawProgress > 1f ? rawProgress / 100f : rawProgress, 0f, 1f)
            : 0f;

        var scale = ImGuiHelpers.GlobalScale;
        var width = ImGui.GetContentRegionAvail().X;
        var barH = 10f * scale;
        var padX = 10f * scale;
        var padY = 7f * scale;
        var textH = ImGui.GetTextLineHeight();
        var totalH = padY * 2f + textH + 5f * scale + barH;

        var origin = ImGui.GetCursorScreenPos();
        var end = origin + new Vector2(width, totalH);
        var dl = ImGui.GetWindowDrawList();

        // Card container
        dl.AddRectFilled(origin, end, ImGui.GetColorU32(Styling.WithAlpha(Styling.CardBg, 0.94f)), 7f * scale);
        dl.AddRect(origin, end, ImGui.GetColorU32(Styling.WithAlpha(Styling.BrandYellow, 0.55f)), 7f * scale, ImDrawFlags.None, 1.2f);

        var engineName = ExternalPlugins.IsUsingLegacyVnavmeshOnly() ? "vnavmesh" : "MappingTheRealm";
        var leftLabel = $"Building route mesh ({engineName})…";
        var rightLabel = hasPct ? $"{pct * 100f:F0}%" : "…";

        // Icon + label
        var iconStr = FontAwesomeIcon.MapMarkedAlt.ToIconString();
        Vector2 iconSize;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            iconSize = ImGui.CalcTextSize(iconStr);

        var topY = origin.Y + padY;
        ImGui.SetCursorScreenPos(new Vector2(origin.X + padX, topY));
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.BrandYellow))
            ImGui.TextUnformatted(iconStr);

        ImGui.SetCursorScreenPos(new Vector2(origin.X + padX + iconSize.X + 6f * scale, topY));
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.TextStrong))
            ImGui.TextUnformatted(leftLabel);

        var rightSize = ImGui.CalcTextSize(rightLabel);
        ImGui.SetCursorScreenPos(new Vector2(end.X - padX - rightSize.X, topY));
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.BrandYellow))
            ImGui.TextUnformatted(rightLabel);

        // Progress bar track
        var barMin = new Vector2(origin.X + padX, topY + textH + 5f * scale);
        var barMax = new Vector2(end.X - padX, barMin.Y + barH);
        var barW = MathF.Max(1f, barMax.X - barMin.X);
        var radius = barH * 0.5f;

        dl.AddRectFilled(barMin, barMax, ImGui.GetColorU32(Styling.SliderBg), radius);

        if (hasPct)
        {
            var fillW = MathF.Max(barH, barW * pct);
            var fillMax = new Vector2(MathF.Min(barMax.X, barMin.X + fillW), barMax.Y);
            dl.AddRectFilledMultiColor(
                barMin,
                fillMax,
                ImGui.GetColorU32(Styling.BrandPurpleGlow),
                ImGui.GetColorU32(Styling.BrandYellow),
                ImGui.GetColorU32(Styling.BrandYellow),
                ImGui.GetColorU32(Styling.BrandPurpleGlow));
        }
        else
        {
            // Indeterminate sliding shimmer when build started without a numeric percentage yet
            var phase = (float)((ImGui.GetTime() * 0.75) % 1.0);
            var segW = barW * 0.30f;
            var segX = barMin.X + (barW - segW) * phase;
            dl.AddRectFilled(
                new Vector2(segX, barMin.Y),
                new Vector2(segX + segW, barMax.Y),
                ImGui.GetColorU32(Styling.BrandYellow),
                radius);
        }

        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(width, totalH));
        ImGui.Spacing();
    }
}
