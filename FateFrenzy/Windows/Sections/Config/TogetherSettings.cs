using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FateFrenzy.Windows.Components;

namespace FateFrenzy.Windows.Sections.Config;

internal static class TogetherSettings
{
    private static string joinCodeInput = string.Empty;

    public static void Draw(Configuration cfg)
    {
        var together = Plugin.Instance.Together;
        var scale = ImGuiHelpers.GlobalScale;

        // 1. ROOM CONNECTION & MANAGEMENT
        using (SettingsGroup.Begin("FATE Together — Co-Op Room (2 to 8 Players)"))
        {
            if (together.IsConnected || together.IsPendingApproval)
            {
                var roleLabel = together.IsPendingApproval
                    ? "PENDING APPROVAL"
                    : together.IsLeader ? "LEADER (GUIDE)" : "FOLLOWING LEADER";
                var badgeCol = together.IsPendingApproval
                    ? Styling.BrandYellow
                    : together.IsLeader ? Styling.AccentMint : Styling.AccentVioletSoft;

                // Row 1: Room Code + Copy + Leave Room (compact so it never clips)
                ImGui.AlignTextToFramePadding();
                using (ImRaii.PushColor(ImGuiCol.Text, Styling.TextDim))
                    ImGui.TextUnformatted("Room Code:");
                ImGui.SameLine(0, 8f * scale);
                using (ImRaii.PushColor(ImGuiCol.Text, Styling.BrandYellow))
                    ImGui.TextUnformatted(together.ActiveRoomCode);

                ImGui.SameLine(0, 10f * scale);
                if (ImGui.SmallButton("Copy Code##tog_copy"))
                    ImGui.SetClipboardText(together.ActiveRoomCode);

                ImGui.SameLine(0, 8f * scale);
                using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.55f, 0.14f, 0.22f, 0.85f)))
                using (ImRaii.PushColor(ImGuiCol.ButtonHovered, Styling.AccentRose))
                {
                    if (ImGui.SmallButton("Leave Room##tog_leave"))
                        _ = together.LeaveRoomAsync();
                }

                // Row 2: Role badge + Permanent badge
                Styling.VSpace(3f);
                using (ImRaii.PushColor(ImGuiCol.Text, badgeCol))
                    ImGui.TextUnformatted($"[{roleLabel}]");

                if (together.IsPermanent)
                {
                    ImGui.SameLine(0, 8f * scale);
                    using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentMint))
                        ImGui.TextUnformatted("★ PERMANENT");
                }

                Styling.VSpace(4f);
                using (ImRaii.PushColor(ImGuiCol.Text, Styling.TextSecondary))
                    ImGui.TextWrapped(together.StatusMessage);
            }
            else
            {
                SettingsRow.Note("Create a room and share the Room Code with your friend(s) — or paste their code below to join! Up to 8 players can grind the exact same FATEs together.");
                Styling.VSpace(4f);
                var perm = cfg.TogetherPermanentRoom;
                if (ImGui.Checkbox("Permanent Room (keeps code & members across logouts and server restarts)##tog_perm", ref perm))
                {
                    cfg.TogetherPermanentRoom = perm;
                    cfg.SaveDebounced();
                }
                Styling.VSpace(6f);

                using (ImRaii.PushColor(ImGuiCol.Button, Styling.BrandYellow))
                using (ImRaii.PushColor(ImGuiCol.ButtonHovered, Styling.BrandYellowSoft))
                using (ImRaii.PushColor(ImGuiCol.Text, new Vector4(0.08f, 0.03f, 0.14f, 1f)))
                {
                    if (ImGui.Button("Create New Room##tog_create", new Vector2(160f * scale, 28f * scale)))
                    {
                        _ = together.CreateRoomAsync().ContinueWith(t =>
                        {
                            if (t.Result && !string.IsNullOrEmpty(together.ActiveRoomCode))
                                ImGui.SetClipboardText(together.ActiveRoomCode);
                        });
                    }
                }

                ImGui.SameLine(0, 12f * scale);
                ImGui.SetNextItemWidth(170f * scale);
                ImGui.InputTextWithHint("##tog_join_input", "FF-XXXX-XXXX", ref joinCodeInput, 20);
                ImGui.SameLine(0, 6f * scale);
                if (ImGui.Button("Join Room##tog_join", new Vector2(105f * scale, 28f * scale)))
                {
                    var code = joinCodeInput.Trim();
                    if (!string.IsNullOrEmpty(code))
                        _ = together.JoinRoomAsync(code);
                }

                if (!string.IsNullOrEmpty(together.StatusMessage) && together.StatusMessage != "Not in a room")
                {
                    Styling.VSpace(4f);
                    using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentAmber))
                        ImGui.TextUnformatted(together.StatusMessage);
                }
            }
        }

        // 2. LIVE MEMBER LIST & PENDING APPROVALS
        if (together.IsConnected)
        {
            var members = together.Members;
            using (SettingsGroup.Begin($"Room Members ({members.Count}/8)"))
            {
                foreach (var m in members)
                {
                    var dotCol = !m.IsOnline ? Styling.TextMuted
                        : m.IsKO ? Styling.AccentRose
                        : m.InMaintenance ? Styling.BrandYellow
                        : m.IsRunning ? Styling.AccentMint
                        : Styling.TextSecondary;

                    using (ImRaii.PushColor(ImGuiCol.Text, dotCol))
                        ImGui.TextUnformatted("●");
                    ImGui.SameLine(0, 6f * scale);

                    var prefix = m.IsLeader ? "★ " : "";
                    using (ImRaii.PushColor(ImGuiCol.Text, m.IsLeader ? Styling.BrandYellow : Styling.TextStrong))
                        ImGui.TextUnformatted($"{prefix}{m.PlayerName}");

                    if (together.IsLeader && !m.IsLeader)
                    {
                        ImGui.SameLine(0, 10f * scale);
                        using (ImRaii.PushColor(ImGuiCol.Text, Styling.AccentRose))
                        {
                            if (ImGui.SmallButton($"Kick##tog_kick_{m.MemberKey}"))
                                _ = together.ManageMemberAsync(m.MemberKey, approve: false, kick: true);
                        }
                    }

                    var instStr = m.InstanceNumber > 0 ? $" (Inst {m.InstanceNumber})" : "";
                    var stateStr = m.IsKO ? "KO"
                        : m.InMaintenance ? $"Maintenance ({m.Phase})"
                        : m.IsRunning ? (!string.IsNullOrEmpty(m.FateName) ? $"FATE: {m.FateName}" : m.Phase)
                        : "Idle";
                    ImGui.Indent(16f * scale);
                    using (ImRaii.PushColor(ImGuiCol.Text, Styling.TextDim))
                        ImGui.TextWrapped($"{m.CurrentWorld} · {m.ZoneName}{instStr} · {stateStr}");
                    ImGui.Unindent(16f * scale);
                    Styling.VSpace(2f);
                }
            }

            var pending = together.PendingMembers;
            if (together.IsLeader && pending.Count > 0)
            {
                using (SettingsGroup.Begin($"Pending Join Requests ({pending.Count})"))
                {
                    foreach (var p in pending)
                    {
                        ImGui.AlignTextToFramePadding();
                        using (ImRaii.PushColor(ImGuiCol.Text, Styling.TextStrong))
                            ImGui.TextUnformatted($"{p.PlayerName} ({p.HomeWorld})");
                        ImGui.SameLine(0, 10f * scale);
                        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.14f, 0.56f, 0.32f, 0.90f)))
                        {
                            if (ImGui.SmallButton($"Approve##tog_ok_{p.MemberKey}"))
                                _ = together.ManageMemberAsync(p.MemberKey, approve: true);
                        }
                        ImGui.SameLine(0, 6f * scale);
                        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.55f, 0.14f, 0.22f, 0.85f)))
                        {
                            if (ImGui.SmallButton($"Reject##tog_no_{p.MemberKey}"))
                                _ = together.ManageMemberAsync(p.MemberKey, approve: false);
                        }
                    }
                }
            }
        }

        // 3. CO-OP BEHAVIOR SETTINGS
        using (SettingsGroup.Begin("Behavior & Party Handling"))
        {
            SettingsRow.Draw("Auto-Party with Group",
                "Automatically accepts party invites from room partners (even if Auto-Decline is enabled), leaves party cleanly before World Travel (since FFXIV blocks World Visit in party), and Leader auto-reinvites everyone on the new world.",
                SettingsControls.ToggleWidth,
                () => SettingsControls.DrawToggle(cfg, () => cfg.TogetherAutoParty, v => cfg.TogetherAutoParty = v, "##tog_autoparty"),
                SettingsRow.ToggleHeight);

            SettingsRow.Draw("Accept Leader's Teleport offers",
                "When the Leader teleports and FFXIV pops up 'Accept Teleport to ...?', ON = click Yes (free ride to Leader's aetheryte), OFF = automatically click No and teleport yourself.",
                SettingsControls.ToggleWidth,
                () => SettingsControls.DrawToggle(cfg, () => cfg.TogetherAcceptPartyTeleport, v => cfg.TogetherAcceptPartyTeleport = v, "##tog_accepttp"),
                SettingsRow.ToggleHeight);

            SettingsRow.Draw("Require Leader Approval",
                "When you are the room Leader, new players joining with your Room Code must be manually approved before entering.",
                SettingsControls.ToggleWidth,
                () => SettingsControls.DrawToggle(cfg, () => cfg.TogetherRequireApproval, v => cfg.TogetherRequireApproval = v, "##tog_approval"),
                SettingsRow.ToggleHeight);

            SettingsRow.Draw("Stop when Leader stops",
                "If you are following a Leader and they stop their grind, stop your grind too instead of taking over as Leader.",
                SettingsControls.ToggleWidth,
                () => SettingsControls.DrawToggle(cfg, () => cfg.TogetherStopWhenLeaderStops, v => cfg.TogetherStopWhenLeaderStops = v, "##tog_stopleader"),
                SettingsRow.ToggleHeight);
        }
    }
}
