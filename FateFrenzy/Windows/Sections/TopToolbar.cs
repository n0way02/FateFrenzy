using System;
using System.Numerics;
using FateFrenzy.Core.External;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;

namespace FateFrenzy.Windows.Sections;

internal static class TopToolbar
{
    public static void DrawIconsInline(Plugin plugin)
    {
        var anyMissing = !ExternalPlugins.AllRequiredInstalled();

        var webLabel = FontAwesomeIcon.Globe.ToIconString();
        var statsLabel = FontAwesomeIcon.ChartLine.ToIconString();
        var plugLabel = FontAwesomeIcon.Plug.ToIconString();
        var bugLabel = FontAwesomeIcon.Bug.ToIconString();
        var notesLabel = FontAwesomeIcon.Star.ToIconString();
        var tutLabel = FontAwesomeIcon.QuestionCircle.ToIconString();
        var infoLabel = FontAwesomeIcon.InfoCircle.ToIconString();
        var gearLabel = FontAwesomeIcon.Cog.ToIconString();

        float btnW;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            btnW = ImGui.CalcTextSize(gearLabel).X + ImGui.GetStyle().FramePadding.X * 2;

        var spacingX = ImGui.GetStyle().ItemSpacing.X;
        var supportW = 76f;
        var supportH = MathF.Max(28f, ImGui.GetFrameHeight());
        var totalW = btnW * 8 + supportW + spacingX * 8;
        ImGui.SameLine(ImGui.GetContentRegionAvail().X + ImGui.GetCursorPosX() - totalW);

        var rowY = ImGui.GetCursorPosY();
        var iconYOffset = MathF.Max(0f, (supportH - ImGui.GetFrameHeight()) * 0.5f);

        ImGui.BeginGroup();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool webClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentBlue))
            webClicked = ImGui.Button(webLabel + "##webtracker");
        HoverTip("Web Tracker (Monitor FATEs online)\nhttps://n0wayplugins.discloud.app/tracker");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool statsClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            statsClicked = ImGui.Button(statsLabel + "##history");
        HoverTip("Run history");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool plugClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, anyMissing ? Styling.AccentRose : Styling.TextSecondary))
            plugClicked = ImGui.Button(plugLabel + "##deps");
        HoverTip(anyMissing ? "Required plugins missing" : "Dependencies");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool bugClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentRose))
            bugClicked = ImGui.Button(bugLabel + "##reportbug");
        HoverTip("Report a Bug / Suggest a Feature (GitHub Issues)");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool notesClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.BrandYellow))
            notesClicked = ImGui.Button(notesLabel + "##changelog");
        HoverTip("Update Notes / Changelog");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool tutClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentVioletSoft))
            tutClicked = ImGui.Button(tutLabel + "##tutorial");
        HoverTip("Interactive Guided Tutorial");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool infoClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            infoClicked = ImGui.Button(infoLabel + "##about");
        HoverTip("About");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY + iconYOffset);
        bool gearClicked;
        using (ImRaii.PushFont(UiBuilder.IconFont))
            gearClicked = ImGui.Button(gearLabel + "##gear");
        Tutorial.RegisterTarget("settings_btn");
        HoverTip("Settings");

        ImGui.SameLine();
        ImGui.SetCursorPosY(rowY);
        DrawSupportSplitPill(
            "FfSupport",
            new Vector2(supportW, supportH),
            "FateFrenzy is 100% free, but keeping routes, patches and the live FATE tracker server running takes time and money. Please consider supporting!",
            () => UrlActions.OpenInBrowser("https://www.patreon.com/cw/n0way02"),
            () => UrlActions.OpenInBrowser("https://ko-fi.com/n0way02"));
        ImGui.EndGroup();
        Tutorial.RegisterTarget("top_toolbar");

        if (webClicked) UrlActions.OpenInBrowser("https://n0wayplugins.discloud.app/tracker");
        if (statsClicked) plugin.ToggleHistoryUi();
        if (plugClicked) plugin.ToggleDependenciesUi();
        if (bugClicked) UrlActions.OpenInBrowser("https://github.com/n0way02/FateFrenzy/issues/new");
        if (notesClicked) plugin.ToggleChangelogUi();
        if (tutClicked) Tutorial.Start();
        if (infoClicked) plugin.ToggleAboutUi();
        if (gearClicked) plugin.ToggleConfigUi();
    }

    private static void DrawSupportSplitPill(string id, Vector2 size, string tooltipText, Action onPatreon, Action onKofi)
    {
        var pos = ImGui.GetCursorScreenPos();
        var halfH = MathF.Floor(size.Y * 0.5f);
        var botH = size.Y - halfH;
        var dl = ImGui.GetWindowDrawList();
        var rounding = MathF.Min(7f, halfH * 0.55f);

        ImGui.BeginGroup();
        var patreonClicked = ImGui.InvisibleButton($"##{id}_patreon", new Vector2(size.X, halfH));
        var patreonHovered = ImGui.IsItemHovered();
        var patreonActive = ImGui.IsItemActive();

        ImGui.SetCursorScreenPos(new Vector2(pos.X, pos.Y + halfH));
        var kofiClicked = ImGui.InvisibleButton($"##{id}_kofi", new Vector2(size.X, botH));
        var kofiHovered = ImGui.IsItemHovered();
        var kofiActive = ImGui.IsItemActive();
        ImGui.EndGroup();

        var patreonCol = patreonActive
            ? ImGui.GetColorU32(new Vector4(0.38f, 0.16f, 0.78f, 1f))
            : patreonHovered
                ? ImGui.GetColorU32(new Vector4(0.58f, 0.33f, 1.00f, 1f))
                : ImGui.GetColorU32(new Vector4(0.49f, 0.23f, 0.93f, 1f));

        var kofiCol = kofiActive
            ? ImGui.GetColorU32(new Vector4(0.84f, 0.70f, 0.04f, 1f))
            : kofiHovered
                ? ImGui.GetColorU32(new Vector4(1.00f, 0.90f, 0.30f, 1f))
                : ImGui.GetColorU32(new Vector4(0.96f, 0.82f, 0.09f, 1f));

        dl.AddRectFilled(pos, new Vector2(pos.X + size.X, pos.Y + halfH), patreonCol, rounding, ImDrawFlags.RoundCornersTop);
        dl.AddRectFilled(new Vector2(pos.X, pos.Y + halfH), new Vector2(pos.X + size.X, pos.Y + size.Y), kofiCol, rounding, ImDrawFlags.RoundCornersBottom);
        dl.AddLine(new Vector2(pos.X, pos.Y + halfH), new Vector2(pos.X + size.X, pos.Y + halfH), ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.22f)), 1f);

        var font = ImGui.GetFont();
        var fontSize = ImGui.GetFontSize() * 0.82f;
        var white = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f));
        var scaleRatio = fontSize / ImGui.GetFontSize();

        var pText = "Patreon";
        var pSize = ImGui.CalcTextSize(pText) * scaleRatio;
        dl.AddText(font, fontSize, new Vector2(pos.X + (size.X - pSize.X) * 0.5f, pos.Y + (halfH - pSize.Y) * 0.5f), white, pText);

        var kText = "Ko-Fi";
        var kSize = ImGui.CalcTextSize(kText) * scaleRatio;
        var darkText = ImGui.GetColorU32(new Vector4(0.09f, 0.04f, 0.15f, 1f));
        dl.AddText(font, fontSize, new Vector2(pos.X + (size.X - kSize.X) * 0.5f, pos.Y + halfH + (botH - kSize.Y) * 0.5f), darkText, kText);

        if (patreonHovered || kofiHovered)
        {
            ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(12f, 8f));
            ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 6f);
            ImGui.PushStyleColor(ImGuiCol.PopupBg, new Vector4(0.08f, 0.08f, 0.11f, 0.96f));
            ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(1f, 1f, 1f, 0.16f));
            ImGui.BeginTooltip();
            ImGui.TextUnformatted(tooltipText);
            ImGui.EndTooltip();
            ImGui.PopStyleColor(2);
            ImGui.PopStyleVar(2);
        }

        if (patreonClicked) onPatreon();
        if (kofiClicked) onKofi();
    }

    private static void HoverTip(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }
}
