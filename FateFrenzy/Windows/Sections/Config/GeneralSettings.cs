using FateFrenzy.Windows.Components;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;

namespace FateFrenzy.Windows.Sections.Config;

internal static class GeneralSettings
{
    private static string newAfterRunCmd = "";

    public static void Draw(Configuration cfg)
    {
        DrawWindowGroup(cfg);
        DrawBehaviorGroup(cfg);
        DrawTerminationGroup(cfg);
        DrawCombatGroup(cfg);
        DrawMultiZoneGroup(cfg);
        DrawChocoboGroup(cfg);
        DrawRelicGroup(cfg);
        DrawWebTrackerGroup(cfg);
    }

    private static void DrawWindowGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Window");

        SettingsRow.Draw("Open on login",
            "Pop the main window automatically the next time you log in.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AutoShowOnLogin, v => cfg.AutoShowOnLogin = v, "##gen_autoshow"),
            SettingsRow.ToggleHeight);

        SettingsRow.Draw("Live FATE tracker popout",
            "Show the live FATE tracker as a small overlay window so you can keep it visible while the main window is closed.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.ShowLivePopout, v =>
            {
                cfg.ShowLivePopout = v;
                Plugin.Instance.LiveFateWindow.IsOpen = v;
            }, "##gen_popout"),
            SettingsRow.ToggleHeight);
    }

    private static void DrawBehaviorGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Behavior");

        SettingsRow.Draw("Swap zones when empty",
            "When the current zone runs out of eligible FATEs, jump to the next zone in your priority order.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.SwapZonesWhenEmpty, v => cfg.SwapZonesWhenEmpty = v, "##gen_swap"),
            SettingsRow.ToggleHeight);

        SettingsRow.Draw("Auto-pause in content",
            "Pause the run while you are inside a duty, trial, raid, or any other instanced content, then resume it once you are back outside. Your zones, goal, and session stats are kept, and paused time does not count toward a time-based goal.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AutoPauseInContent, v => cfg.AutoPauseInContent = v, "##gen_autopause"),
            SettingsRow.ToggleHeight);

        SettingsRow.Draw("Auto-resume on fault",
            "If the grind hits an unrecoverable error and stops, automatically restart it (up to 3 times in 5 minutes) instead of ending the run. Leave off if you want faults to surface.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AutoResumeOnFault, v => cfg.AutoResumeOnFault = v, "##gen_autoresume"),
            SettingsRow.ToggleHeight);

        SettingsRow.Draw("Auto-relogin on disconnect",
            "Automatically dismiss disconnect error popups, click Start on the Title Screen, and log back into your character when disconnected.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AutoReloginOnDisconnect, v => cfg.AutoReloginOnDisconnect = v, "##gen_autorelogin_dc"),
            SettingsRow.ToggleHeight);

        SettingsRow.Draw("Auto-login on game launch",
            "Automatically log into your character when the game launches at the Title Screen. Combined with 'Auto-resume after disconnect', FATEs will start automatically.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AutoLoginOnLaunch, v => cfg.AutoLoginOnLaunch = v, "##gen_autologin_launch"),
            SettingsRow.ToggleHeight);

        if (cfg.AutoReloginOnDisconnect || cfg.AutoLoginOnLaunch)
        {
            SettingsRow.DrawBlock("Target character & server",
                "Server and character name to log into on launch (or fallback after disconnect). On disconnect relogin, FateFrenzy also prioritizes the exact character that was logged in.",
                () =>
                {
                    var scale = ImGuiHelpers.GlobalScale;
                    var world = cfg.AutoLoginWorldName ?? string.Empty;
                    ImGui.SetNextItemWidth(150f * scale);
                    if (ImGui.InputTextWithHint("##gen_autologin_world", "Server (e.g. Behemoth)", ref world, 64))
                    {
                        cfg.AutoLoginWorldName = world;
                        cfg.SaveDebounced();
                    }

                    ImGui.SameLine();
                    var charName = cfg.AutoLoginCharacterName ?? string.Empty;
                    ImGui.SetNextItemWidth(200f * scale);
                    if (ImGui.InputTextWithHint("##gen_autologin_char", "Character Name", ref charName, 64))
                    {
                        cfg.AutoLoginCharacterName = charName;
                        cfg.SaveDebounced();
                    }

                    var local = ECommons.DalamudServices.Svc.Objects.LocalPlayer;
                    if (local is not null)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button("Use current##gen_autologin_use_cur"))
                        {
                            cfg.AutoLoginCharacterName = local.Name.TextValue;
                            cfg.AutoLoginWorldName = local.HomeWorld.ValueNullable?.Name.ExtractText() ?? string.Empty;
                            cfg.Save();
                        }
                    }
                });
        }

        SettingsRow.Draw("Auto-resume after disconnect",
            "Automatically dismiss FFXIV disconnect error popups to return to the Title Screen, and automatically resume grinding once you log back in (requires EasyLogin/AutoLogin or XIVLauncher Auto-Login).",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AutoResumeAfterDisconnect, v => cfg.AutoResumeAfterDisconnect = v, "##gen_autoresume_dc"),
            SettingsRow.ToggleHeight);

        if (FateFrenzy.Core.External.ExternalPlugins.IsInstalled(FateFrenzy.Core.External.ExternalPlugin.TextAdvance))
        {
            SettingsRow.Draw("Keep TextAdvance on when stopping",
                "By default, stopping FateFrenzy disables TextAdvance (the same way it was disabled at startup). Enable this option to leave TextAdvance running after the plugin stops.",
                SettingsControls.ToggleWidth,
                () => SettingsControls.DrawToggle(cfg, () => cfg.KeepTextAdvanceOnStop, v => cfg.KeepTextAdvanceOnStop = v, "##gen_keep_textadv"),
                SettingsRow.ToggleHeight);
        }
    }

    private static void DrawTerminationGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Loop Termination & After-Run Commands");
        var scale = ImGuiHelpers.GlobalScale;

        SettingsRow.Draw("Enable loop termination",
            "Automatically stop the FATE grind when any checked termination condition below is met (all off by default).",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.TerminationEnabled, v => cfg.TerminationEnabled = v, "##term_enable"),
            SettingsRow.ToggleHeight);

        using (Dalamud.Interface.Utility.Raii.ImRaii.Disabled(!cfg.TerminationEnabled))
        {
            SettingsRow.DrawBlock("Termination conditions",
                "Stop the run cleanly (and trigger your After-Run action / commands) when any enabled condition is reached.",
                () =>
                {
                    var stopLvl = cfg.StopAtLevelEnabled;
                    if (ImGui.Checkbox("Stop Looping @ Level##term_stoplvl", ref stopLvl))
                    {
                        cfg.StopAtLevelEnabled = stopLvl;
                        cfg.SaveDebounced();
                    }
                    if (stopLvl)
                    {
                        ImGui.SameLine(0, 10f * scale);
                        ImGui.SetNextItemWidth(90f * scale);
                        var lvl = cfg.StopAtLevel;
                        if (ImGui.InputInt("##term_lvlval", ref lvl, 1, 5))
                        {
                            cfg.StopAtLevel = Math.Clamp(lvl, 1, 100);
                            cfg.SaveDebounced();
                        }
                    }

                    var noRested = cfg.StopWhenNoRestedXp;
                    if (ImGui.Checkbox("Stop When No Rested XP##term_rested", ref noRested))
                    {
                        cfg.StopWhenNoRestedXp = noRested;
                        cfg.SaveDebounced();
                    }

                    var invFull = cfg.StopWhenInventoryFull;
                    if (ImGui.Checkbox("Stop Looping when Inventory is full##term_invfull", ref invFull))
                    {
                        cfg.StopWhenInventoryFull = invFull;
                        cfg.SaveDebounced();
                    }
                });
        }

        SettingsRow.Draw("Execute Commands (After Run)",
            "Run a list of custom slash commands in order once the grind finishes its stop condition (supports /wait <seconds> between commands).",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AfterRunExecuteCommands, v => cfg.AfterRunExecuteCommands = v, "##afterrun_exec_cmds"),
            SettingsRow.ToggleHeight);

        if (cfg.AfterRunExecuteCommands || cfg.AfterRun == AfterRunAction.ExecuteCommands)
        {
            SettingsRow.DrawBlock("After-run slash commands",
                "Enter commands starting with / (e.g. /autoduty start, /li home, /wait 3). They execute in order from top to bottom.",
                () =>
                {
                    var addBtnW = 108f * scale;
                    var availW = ImGui.GetContentRegionAvail().X;
                    ImGui.SetNextItemWidth(Math.Max(140f * scale, availW - addBtnW - 8f * scale));
                    var submitted = ImGui.InputTextWithHint(
                        "##afterrun_cmd_input",
                        "enter command starting with /",
                        ref newAfterRunCmd,
                        256,
                        ImGuiInputTextFlags.EnterReturnsTrue);

                    ImGui.SameLine(0, 8f * scale);
                    if ((ImGui.Button("Add Command##afterrun_cmd_add", new System.Numerics.Vector2(addBtnW, 0)) || submitted))
                    {
                        var trimmed = (newAfterRunCmd ?? string.Empty).Trim();
                        if (!string.IsNullOrEmpty(trimmed))
                        {
                            if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
                            cfg.AfterRunCommands.Add(trimmed);
                            cfg.SaveDebounced();
                            newAfterRunCmd = "";
                        }
                    }

                    if (cfg.AfterRunCommands.Count > 0)
                    {
                        Styling.VSpace(4f);
                        for (var i = 0; i < cfg.AfterRunCommands.Count; i++)
                        {
                            var cmd = cfg.AfterRunCommands[i];
                            ImGui.PushID(i);

                            using (Dalamud.Interface.Utility.Raii.ImRaii.Disabled(i == 0))
                            {
                                if (ImGui.SmallButton("^##up"))
                                {
                                    (cfg.AfterRunCommands[i - 1], cfg.AfterRunCommands[i]) = (cfg.AfterRunCommands[i], cfg.AfterRunCommands[i - 1]);
                                    cfg.SaveDebounced();
                                }
                            }
                            ImGui.SameLine(0, 4f * scale);
                            using (Dalamud.Interface.Utility.Raii.ImRaii.Disabled(i == cfg.AfterRunCommands.Count - 1))
                            {
                                if (ImGui.SmallButton("v##dn"))
                                {
                                    (cfg.AfterRunCommands[i + 1], cfg.AfterRunCommands[i]) = (cfg.AfterRunCommands[i], cfg.AfterRunCommands[i + 1]);
                                    cfg.SaveDebounced();
                                }
                            }
                            ImGui.SameLine(0, 6f * scale);
                            using (Dalamud.Interface.Utility.Raii.ImRaii.PushColor(ImGuiCol.Text, Styling.AccentRose))
                            {
                                if (ImGui.SmallButton("×##del"))
                                {
                                    cfg.AfterRunCommands.RemoveAt(i);
                                    cfg.SaveDebounced();
                                    ImGui.PopID();
                                    break;
                                }
                            }
                            ImGui.SameLine(0, 8f * scale);
                            ImGui.TextUnformatted(cmd);

                            ImGui.PopID();
                        }
                    }
                });
        }
    }

    private static void DrawCombatGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Combat Solver");

        var rotationOptions = new SettingsControls.Choices.Choice[]
        {
            new("BossMod", "BossMod (Original / veyn) — activates your BossMod autorotation preset (recommended)"),
            new("BossModReborn", "BossMod Reborn (BMR) — activates your BMR autorotation preset"),
            new("RotationSolver", "Rotation Solver Reborn (RSR) — toggles /rotation auto on/off"),
            new("Wrath", "Wrath Combo — automatically toggles /wrath auto on/off in combat"),
            new("Any", "Let Dalamud process whatever rotation plugin is currently running")
        };

        var selectedRotation = cfg.RotationPlugin switch
        {
            "BossMod" => 0,
            "BossModReborn" => 1,
            "RotationSolver" => 2,
            "Wrath" => 3,
            _ => 4
        };

        SettingsRow.Draw("Rotation plugin",
            "Choose which rotation/combat solver plugin FateFrenzy should automatically manage when engaging in combat.",
            SettingsControls.RowComboWidth,
            () => SettingsControls.Choices.DrawCombo("##gen_rotation", rotationOptions, selectedRotation, idx =>
            {
                cfg.RotationPlugin = idx switch
                {
                    0 => "BossMod",
                    1 => "BossModReborn",
                    2 => "RotationSolver",
                    3 => "Wrath",
                    _ => "Any"
                };
                cfg.SaveDebounced();
            }));

        var dodgingOptions = new SettingsControls.Choices.Choice[]
        {
            new("BossMod", "Use original BossMod (veyn) for active AoE dodging (recommended)"),
            new("BossModReborn", "Use BossMod Reborn (BMR) for active AoE dodging"),
            new("None", "Disable automated dodging helper")
        };

        var selectedDodging = cfg.DodgingPlugin switch
        {
            "BossMod" => 0,
            "BossModReborn" => 1,
            _ => 2
        };

        SettingsRow.Draw("AoE Dodging",
            "Select which dodging engine to use for active AoE and mechanic dodging.",
            SettingsControls.RowComboWidth,
            () => SettingsControls.Choices.DrawCombo("##gen_dodging", dodgingOptions, selectedDodging, idx =>
            {
                cfg.DodgingPlugin = idx switch
                {
                    0 => "BossMod",
                    1 => "BossModReborn",
                    _ => "None"
                };
                cfg.SaveDebounced();
            }));
    }

    private static void DrawMultiZoneGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Zone & World Rotation");

        SettingsRow.Draw("Change instances",
            "Cycle instances (Instance 1, 2, 3, etc.) in the zone if no FATEs are found, before swapping zones.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.NumberOfInstances > 1, v =>
            {
                cfg.NumberOfInstances = v ? 3 : 1;
            }, "##gen_changeinstances"),
            SettingsRow.ToggleHeight);

        if (cfg.NumberOfInstances > 1)
        {
            SettingsRow.Draw("Number of instances",
                "Max number of instances to rotate through in the zone.",
                SettingsControls.RowSliderWidth,
                () => SettingsControls.DrawIntSlider(cfg, "##gen_numinstances", () => cfg.NumberOfInstances, v => cfg.NumberOfInstances = v, 1, 9));
        }

        SettingsRow.Draw("World Rotation",
            "When cycling through all selected zones, automatically hop to the next world in the rotation list when returning to the first zone.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.EnableWorldRotation, v => cfg.EnableWorldRotation = v, "##gen_worldrot"),
            SettingsRow.ToggleHeight);

        if (cfg.EnableWorldRotation)
        {
            SettingsRow.Draw("World list",
                "Comma-separated list of worlds to cycle through.",
                SettingsControls.RowComboWidth,
                () =>
                {
                    var str = cfg.WorldRotationList;
                    ImGui.SetNextItemWidth(SettingsControls.RowComboWidth * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
                    if (ImGui.InputText("##gen_worldlist", ref str, 256))
                    {
                        cfg.WorldRotationList = str;
                        cfg.SaveDebounced();
                    }
                });
        }
    }

    private static void DrawChocoboGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Chocobo Companion");

        var stanceOptions = new SettingsControls.Choices.Choice[]
        {
            new("None", "Do not summon the chocobo companion"),
            new("Healer", "Summon chocobo in Healer stance (recommended)"),
            new("Attacker", "Summon chocobo in Attacker stance"),
            new("Defender", "Summon chocobo in Defender stance"),
            new("Free", "Summon chocobo in Free stance"),
            new("Follow", "Summon chocobo in Follow stance")
        };

        var selectedStance = cfg.ChocoboStance switch
        {
            "Healer" => 1,
            "Attacker" => 2,
            "Defender" => 3,
            "Free" => 4,
            "Follow" => 5,
            _ => 0
        };

        SettingsRow.Draw("Chocobo Stance",
            "Choose the combat stance for your summoned Chocobo companion. Setting this to 'None' disables summoning.",
            SettingsControls.RowComboWidth,
            () => SettingsControls.Choices.DrawCombo("##gen_chocobostance", stanceOptions, selectedStance, idx =>
            {
                cfg.ChocoboStance = idx switch
                {
                    1 => "Healer",
                    2 => "Attacker",
                    3 => "Defender",
                    4 => "Free",
                    5 => "Follow",
                    _ => "None"
                };
                cfg.SaveDebounced();
            }));

        if (cfg.ChocoboStance != "None")
        {
            SettingsRow.Draw("Auto-buy Gysahl Greens",
                "Automatically teleport to Bango Zango in Limsa Lominsa to buy more Gysahl Greens if you run out, then return to farming.",
                SettingsControls.ToggleWidth,
                () => SettingsControls.DrawToggle(cfg, () => cfg.BuyGysahlGreens, v => cfg.BuyGysahlGreens = v, "##gen_buygreens"),
                SettingsRow.ToggleHeight);
        }
    }

    private static void DrawRelicGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Dawntrail Relic Weapon");

        SettingsRow.Draw("Dawntrail Relic Mode",
            "Automatically monitors your inventory for Patch 7.25 Relic FATE items (Azurite, Verdigris, Malachite, Realgar, Caput Mortuum, and Orpiment Demiatmas). The plugin will automatically skip maps once you have collected 3 of their corresponding stones, and stop once all selected relic zones are completed.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.RelicModeEnabled, v => cfg.RelicModeEnabled = v, "##gen_relic"),
            SettingsRow.ToggleHeight);
    }

    private static void DrawWebTrackerGroup(Configuration cfg)
    {
        using var group = SettingsGroup.Begin("Web Tracker & Remote Control");

        SettingsRow.Draw("Allow Remote Control from Web Tracker",
            "Lets you remotely Start, Stop, Pause, Teleport (/li home, /li inn, etc.), and tweak zones/modes from your verified Web Tracker account. Strictly restricted to characters verified on your own account.",
            SettingsControls.ToggleWidth,
            () => SettingsControls.DrawToggle(cfg, () => cfg.AllowRemoteControl, v => cfg.AllowRemoteControl = v, "##gen_remote"),
            SettingsRow.ToggleHeight);

        SettingsRow.Draw("Online FATE Dashboard",
            "Monitor and control your FATEs online in real time from any browser: https://n0wayplugins.discloud.app/tracker",
            SettingsControls.RowComboWidth,
            () =>
            {
                if (ImGui.Button("Open Tracker Website##gen_webtracker", new System.Numerics.Vector2(SettingsControls.RowComboWidth * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale, 0)))
                {
                    UrlActions.OpenInBrowser("https://n0wayplugins.discloud.app/tracker");
                }
            },
            SettingsRow.ToggleHeight);
    }
}