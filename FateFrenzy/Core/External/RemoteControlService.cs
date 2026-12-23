using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ECommons.Automation;
using ECommons.DalamudServices;
using Dalamud.Game.ClientState.Conditions;
using FateFrenzy.Core.Game.Player;
using FateFrenzy.Core.Modes;
using FateFrenzy.Core.Zones;

namespace FateFrenzy.Core.External;

/// <summary>
/// Polls the FateFrenzy Web Tracker for owner-authenticated remote commands (Start, Stop, Pause,
/// Resume, Safe TP commands like /li home, and Quick Config updates) and sends back live config
/// snapshots and execution ACKs. Can be toggled off anytime in General -> Web Tracker.
/// </summary>
internal sealed class RemoteControlService : IDisposable
{
    private const string PollUrl = "https://n0wayplugins.discloud.app/api/remote/poll";
    private const string AckUrl  = "https://n0wayplugins.discloud.app/api/remote/ack";
    private const int PollIntervalMs = 3500;

    private static readonly Regex SafeTpRegex = new(
        @"^\/(li|lifestream|tp|teleport|return|logout)(\s+[a-zA-Z0-9 '\-_.]+)?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly CancellationTokenSource cts = new();
    private readonly Task workerTask;

    public RemoteControlService()
    {
        workerTask = Task.Run(() => PollLoopAsync(cts.Token));
    }

    public void Dispose()
    {
        try { cts.Cancel(); } catch { }
        try { workerTask.Wait(500); } catch { }
        cts.Dispose();
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollIntervalMs, ct);

                if (!Plugin.Cfg.AllowRemoteControl || !Svc.ClientState.IsLoggedIn)
                    continue;

                string? playerName = null;
                string? serverName = null;
                object? snapshot = null;

                await Svc.Framework.RunOnFrameworkThread(() =>
                {
                    var local = Svc.Objects.LocalPlayer;
                    if (local is null) return;
                    playerName = local.Name.TextValue;
                    serverName = local.HomeWorld.ValueNullable?.Name.ExtractText();
                    if (string.IsNullOrWhiteSpace(playerName) || string.IsNullOrWhiteSpace(serverName)) return;

                    var cfg = Plugin.Cfg;
                    var ctrl = Plugin.Instance.Controller;
                    var gearsets = ClassSwitcher.EnumerateAllGearsets()
                        .Select(g => new
                        {
                            index = (int)g.UserIndex,
                            job = g.JobAbbr,
                            level = g.Level,
                            name = g.Name,
                            isCombat = g.IsCombat,
                            isCurrent = g.IsCurrent,
                        })
                        .ToArray();

                    snapshot = new
                    {
                        running = ctrl.Running,
                        paused = ctrl.Paused,
                        phase = ctrl.Phase.ToString(),
                        status = ctrl.Status,
                        modeId = cfg.ActiveMode.Id,
                        selectedZones = cfg.SelectedZones.ToArray(),
                        targetGemstoneCount = cfg.TargetGemstoneCount,
                        targetFateCount = cfg.TargetFateCount,
                        targetMinutes = cfg.TargetMinutes,
                        sharedFateIncludeShB = cfg.SharedFateIncludeShB,
                        sharedFateIncludeEW = cfg.SharedFateIncludeEW,
                        sharedFateIncludeDT = cfg.SharedFateIncludeDT,
                        relicModeEnabled = cfg.RelicModeEnabled,
                        humanizerEnabled = cfg.HumanizerEnabled,
                        autoRepair = cfg.AutoRepair,
                        tradeOnCap = cfg.TradeOnCap,
                        afterRun = (int)cfg.AfterRun,
                        gearsets,
                    };
                });

                if (string.IsNullOrWhiteSpace(playerName) || string.IsNullOrWhiteSpace(serverName) || snapshot is null)
                    continue;

                var bodyJson = JsonSerializer.Serialize(new
                {
                    playerName,
                    serverName,
                    configSnapshot = snapshot,
                });

                using var req = new StringContent(bodyJson, Encoding.UTF8, "application/json");
                using var resp = await Http.PostAsync(PollUrl, req, ct);
                if (!resp.IsSuccessStatusCode) continue;

                var respText = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(respText);
                if (!doc.RootElement.TryGetProperty("commands", out var cmdsEl) || cmdsEl.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var cmd in cmdsEl.EnumerateArray())
                {
                    var id = cmd.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    var action = cmd.TryGetProperty("action", out var actEl) ? actEl.GetString() ?? "" : "";
                    var payload = cmd.TryGetProperty("payload", out var payEl) ? payEl.Clone() : default;

                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(action))
                        continue;

                    // If the command is /xlkill, send ACK first so the web tracker sees confirmation before the process exits!
                    var isKillCmd = action == "chat_command"
                        && payload.ValueKind == JsonValueKind.Object
                        && payload.TryGetProperty("command", out var killEl)
                        && string.Equals((killEl.GetString() ?? "").Trim(), "/xlkill", StringComparison.OrdinalIgnoreCase);

                    if (isKillCmd)
                        await SendAckAsync(playerName, serverName, id, true, "Executing /xlkill (closing game)...", ct);

                    var (ok, message) = await ExecuteCommandAsync(action, payload);
                    if (!isKillCmd)
                        await SendAckAsync(playerName, serverName, id, ok, message, ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Svc.Log.Debug($"[FateFrenzy] RemoteControl poll error: {ex.Message}");
            }
        }
    }

    private static async Task<(bool Ok, string Message)> ExecuteCommandAsync(string action, JsonElement payload)
    {
        var ok = false;
        var msg = "Unknown command";

        try
        {
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                var cfg = Plugin.Cfg;
                var ctrl = Plugin.Instance.Controller;

                switch (action)
                {
                    case "start":
                    {
                        if (ctrl.Running)
                        {
                            if (ctrl.Paused)
                            {
                                ctrl.TogglePause();
                                ok = true;
                                msg = "Resumed paused FATE grind.";
                            }
                            else
                            {
                                ok = true;
                                msg = "Already running.";
                            }
                            return;
                        }

                        if (cfg.ActiveMode.Id == SharedFatesMode.ModeId && cfg.SelectedZones.Count == 0)
                            SharedFateTracker.SyncSelectedZones(cfg);

                        var zonesToRun = ZoneSelection.ResolveStartList(cfg);
                        if (zonesToRun.Count == 0)
                        {
                            ok = false;
                            msg = "No zones selected in FateFrenzy.";
                            return;
                        }

                        ctrl.RunAll(zonesToRun);
                        ok = true;
                        msg = $"Started grinding ({zonesToRun.Count} zone(s)).";
                        Svc.Chat.Print($"[FateFrenzy] Remote: {msg}");
                        return;
                    }

                    case "stop":
                    {
                        ctrl.Stop();
                        ok = true;
                        msg = "Stopped FATE grind.";
                        Svc.Chat.Print("[FateFrenzy] Remote: stopped FATE grind.");
                        return;
                    }

                    case "pause":
                    {
                        if (!ctrl.Running) { ok = false; msg = "Not currently running."; return; }
                        if (!ctrl.Paused) ctrl.TogglePause();
                        ok = true;
                        msg = "Paused FATE grind.";
                        Svc.Chat.Print("[FateFrenzy] Remote: paused.");
                        return;
                    }

                    case "resume":
                    {
                        if (!ctrl.Running) { ok = false; msg = "Not currently running."; return; }
                        if (ctrl.Paused) ctrl.TogglePause();
                        ok = true;
                        msg = "Resumed FATE grind.";
                        Svc.Chat.Print("[FateFrenzy] Remote: resumed.");
                        return;
                    }

                    case "tp":
                    {
                        var cmdText = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("command", out var cEl)
                            ? (cEl.GetString() ?? "").Trim()
                            : "";

                        if (string.IsNullOrEmpty(cmdText) || cmdText.Length > 90 || !SafeTpRegex.IsMatch(cmdText))
                        {
                            ok = false;
                            msg = "Blocked unsafe or invalid teleport command.";
                            return;
                        }

                        var stopFirst = payload.ValueKind != JsonValueKind.Object
                            || !payload.TryGetProperty("stopFirst", out var sfEl)
                            || sfEl.ValueKind != JsonValueKind.False;

                        if (stopFirst && ctrl.Running)
                            ctrl.Stop();

                        Chat.ExecuteCommand(cmdText);
                        ok = true;
                        msg = $"Executed '{cmdText}'.";
                        Svc.Chat.Print($"[FateFrenzy] Remote: {msg}");
                        return;
                    }

                    case "equip_gearset":
                    {
                        if (payload.ValueKind != JsonValueKind.Object
                            || !payload.TryGetProperty("gearsetIndex", out var gIdxEl)
                            || !gIdxEl.TryGetInt32(out var idxInt)
                            || idxInt < 1 || idxInt > 100)
                        {
                            ok = false;
                            msg = "Invalid gearset index.";
                            return;
                        }

                        if (Svc.Condition[ConditionFlag.InCombat])
                        {
                            ok = false;
                            msg = "Cannot switch gearset while in combat.";
                            return;
                        }

                        var gsIndex = (byte)idxInt;
                        if (!ClassSwitcher.IsValidUserIndex(gsIndex))
                        {
                            ok = false;
                            msg = $"Gearset #{gsIndex} does not exist.";
                            return;
                        }

                        var jobName = ClassSwitcher.JobNameForUserIndex(gsIndex);
                        if (ClassSwitcher.TryEquipUserIndex(gsIndex))
                        {
                            ok = true;
                            msg = $"Switched to Gearset #{gsIndex} ({jobName}).";
                            Svc.Chat.Print($"[FateFrenzy] Remote: {msg}");
                        }
                        else
                        {
                            ok = false;
                            msg = $"Game refused gearset #{gsIndex} ({jobName}) — check mount/casting/combat.";
                        }
                        return;
                    }

                    case "chat_command":
                    {
                        var cmdText = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("command", out var cmdEl)
                            ? (cmdEl.GetString() ?? "").Trim()
                            : "";

                        if (string.IsNullOrEmpty(cmdText) || !cmdText.StartsWith('/') || cmdText.Length > 250 || cmdText.Contains('\r') || cmdText.Contains('\n'))
                        {
                            ok = false;
                            msg = "Invalid slash command.";
                            return;
                        }

                        var stopFirst = payload.ValueKind == JsonValueKind.Object
                            && payload.TryGetProperty("stopFirst", out var sfEl)
                            && sfEl.ValueKind == JsonValueKind.True;

                        if (stopFirst && ctrl.Running)
                            ctrl.Stop();

                        Chat.ExecuteCommand(cmdText);
                        ok = true;
                        msg = $"Executed '{cmdText}'.";
                        Svc.Chat.Print($"[FateFrenzy] Remote: {msg}");
                        return;
                    }

                    case "update_config":
                    {
                        if (payload.ValueKind != JsonValueKind.Object)
                        {
                            ok = false;
                            msg = "Invalid config payload.";
                            return;
                        }

                        if (payload.TryGetProperty("modeId", out var mEl) && mEl.ValueKind == JsonValueKind.String)
                        {
                            var newMode = mEl.GetString();
                            if (!string.IsNullOrEmpty(newMode) && FateGrindModes.GetById(newMode) is not null)
                                cfg.ModeId = newMode;
                        }

                        if (payload.TryGetProperty("targetGemstoneCount", out var gEl) && gEl.TryGetInt32(out var gVal))
                            cfg.TargetGemstoneCount = Math.Clamp(gVal, 1, AfgConstants.BicolorCap);

                        if (payload.TryGetProperty("targetFateCount", out var fEl) && fEl.TryGetInt32(out var fVal))
                            cfg.TargetFateCount = Math.Clamp(fVal, 1, 9999);

                        if (payload.TryGetProperty("targetMinutes", out var tEl) && tEl.TryGetInt32(out var tVal))
                            cfg.TargetMinutes = Math.Clamp(tVal, 1, 1440);

                        var sfChanged = false;
                        if (payload.TryGetProperty("sharedFateIncludeShB", out var shbEl) && (shbEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                        { cfg.SharedFateIncludeShB = shbEl.GetBoolean(); sfChanged = true; }
                        if (payload.TryGetProperty("sharedFateIncludeEW", out var ewEl) && (ewEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                        { cfg.SharedFateIncludeEW = ewEl.GetBoolean(); sfChanged = true; }
                        if (payload.TryGetProperty("sharedFateIncludeDT", out var dtEl) && (dtEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                        { cfg.SharedFateIncludeDT = dtEl.GetBoolean(); sfChanged = true; }

                        if (payload.TryGetProperty("relicModeEnabled", out var rEl) && (rEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                            cfg.RelicModeEnabled = rEl.GetBoolean();

                        if (payload.TryGetProperty("humanizerEnabled", out var hEl) && (hEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                            cfg.HumanizerEnabled = hEl.GetBoolean();

                        if (payload.TryGetProperty("autoRepair", out var repEl) && (repEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                            cfg.AutoRepair = repEl.GetBoolean();

                        if (payload.TryGetProperty("tradeOnCap", out var trEl) && (trEl.ValueKind is JsonValueKind.True or JsonValueKind.False))
                            cfg.TradeOnCap = trEl.GetBoolean();

                        if (payload.TryGetProperty("afterRun", out var arEl) && arEl.TryGetInt32(out var arVal) && Enum.IsDefined(typeof(AfterRunAction), arVal))
                            cfg.AfterRun = (AfterRunAction)arVal;

                        if (payload.TryGetProperty("selectedZones", out var zEl) && zEl.ValueKind == JsonValueKind.Array)
                        {
                            var validIds = ZoneRegistry.Zones.Select(z => z.TerritoryId).ToHashSet();
                            var nextZones = new List<uint>();
                            foreach (var item in zEl.EnumerateArray())
                            {
                                if (item.TryGetUInt32(out var zid) && validIds.Contains(zid) && !nextZones.Contains(zid))
                                    nextZones.Add(zid);
                            }
                            cfg.SelectedZones = nextZones;
                        }
                        else if (sfChanged && cfg.ActiveMode.Id == SharedFatesMode.ModeId)
                        {
                            SharedFateTracker.SyncSelectedZones(cfg);
                        }

                        cfg.Save();
                        ok = true;
                        msg = $"Config updated ({cfg.ActiveMode.DisplayName}, {cfg.SelectedZones.Count} zone(s)).";
                        Svc.Chat.Print($"[FateFrenzy] Remote: {msg}");
                        return;
                    }
                }
            });
        }
        catch (Exception ex)
        {
            ok = false;
            msg = $"Error: {ex.Message}";
            Svc.Log.Warning(ex, $"[FateFrenzy] Remote command '{action}' failed.");
        }

        return (ok, msg);
    }

    private static async Task SendAckAsync(string playerName, string serverName, string commandId, bool ok, string message, CancellationToken ct)
    {
        try
        {
            var ackJson = JsonSerializer.Serialize(new
            {
                playerName,
                serverName,
                commandId,
                ok,
                message,
            });
            using var content = new StringContent(ackJson, Encoding.UTF8, "application/json");
            using var _ = await Http.PostAsync(AckUrl, content, ct);
        }
        catch { }
    }
}
