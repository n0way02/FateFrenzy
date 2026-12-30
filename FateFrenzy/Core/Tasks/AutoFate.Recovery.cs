using FateFrenzy.Core.External;
using FateFrenzy.Core.Game.Fates;
using FateFrenzy.Core.Ipc;
using FateFrenzy.Core.Modes;
using FateFrenzy.Core.Trading;
using FateFrenzy.Core.Zones;
using clib.Extensions;
using clib.TaskSystem;
using clib.Utils;
using Dalamud.Game.ClientState.Conditions;
using ECommons;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System.Numerics;
using System.Threading.Tasks;
using CSFateManager = FFXIVClientStructs.FFXIV.Client.Game.Fate.FateManager;

namespace FateFrenzy.Core.Tasks;

public sealed partial class AutoFate
{
    private async Task Revive()
    {
        DisableTextAdvance();
        try { ClearActiveCombatPreset(); } catch { /* best-effort */ }

        var startZoneId = Svc.ClientState.TerritoryType;
        var startPos = Svc.Objects.LocalPlayer?.Position;

        var waitForRaise = Svc.Party.Length > 1 && HasRaiserInParty();
        Status = waitForRaise ? "KO — waiting for raise" : "KO — returning to Home Point";
        Diag(waitForRaise
            ? "Party KO with raiser job present: waiting up to 5s for a raise."
            : "KO (solo or no raiser in party): returning to Home Point immediately.");

        var returningHome = !waitForRaise;
        if (!waitForRaise)
        {
            TriggerReturnHome();
        }
        else
        {
            var raiseDeadline = Environment.TickCount64 + Math.Min(RaiseWaitMs, 5_000);
            var accepted = false;
            var nextAcceptAttemptMs = 0L;
            while (Environment.TickCount64 < raiseDeadline)
            {
                if (CancelToken.IsCancellationRequested) return;
                if (!IsPlayerKO())
                {
                    Diag("Raised by another player.");
                    accepted = true;
                    break;
                }

                // Periodically try accepting an incoming raise prompt, but NEVER assume it succeeded
                // until IsPlayerKO() actually clears!
                var now = Environment.TickCount64;
                if (now >= nextAcceptAttemptMs)
                {
                    TryAcceptRaisePrompt();
                    nextAcceptAttemptMs = now + 400;
                }
                await NextFrame(15);
            }

            if (!accepted)
            {
                Status = "KO — returning to Home Point";
                Diag("No raise within 5s; returning to Home Point.");
                TriggerReturnHome();
                returningHome = true;
            }
        }

        await WaitForReviveOrTransition(reissueReturn: returningHome);

        // Revive can fail (window not ready, command dropped). Never chase a FATE while still
        // on the ground — bail and let the outer loop re-enter Unconscious and retry the release.
        if (IsPlayerKO())
        {
            Diag("Still KO after revive window; outer loop will retry.");
            return;
        }

        if (returnToFateId is { } retId
            && PublicEvent.GetFateById(retId) is { Progress: < 100 } retFate
            && Svc.ClientState.TerritoryType == zone.TerritoryId)
        {
            Status = "Returning to FATE";
            Diag($"Re-engaging FATE {retId} after revive.");
            await TryTeleportShortcut(retFate.Position, retId, retFate.Name);
        }
        else if (Svc.ClientState.TerritoryType != startZoneId && startPos is not null)
        {
            Diag($"Revived in {Svc.ClientState.TerritoryType}, expected {startZoneId}; outer loop will retarget.");
        }
    }

    private static bool HasRaiserInParty()
    {
        var selfName = Svc.Objects.LocalPlayer?.Name.TextValue ?? string.Empty;
        foreach (var member in Svc.Party)
        {
            if (member.CurrentHP == 0) continue;
            if (member.Name.TextValue.Equals(selfName, StringComparison.OrdinalIgnoreCase)) continue;
            // CNJ(6), WHM(24), ACN(26), SMN(27), SCH(28), AST(33), RDM(35), BLU(36), SGE(40)
            if (member.ClassJob.RowId is 6 or 24 or 26 or 27 or 28 or 33 or 35 or 36 or 40)
                return true;
        }
        return false;
    }

    private unsafe void TriggerReturnHome()
    {
        // 1. If the "Return to Home Point?" SelectYesno dialog is already open, click Yes directly!
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectYesno, out var yesno)
            && GenericHelpers.IsAddonReady(yesno))
        {
            try
            {
                var m = new AddonMaster.SelectYesno((nint)yesno);
                var txt = m.Text ?? "";
                if (txt.Contains("home point", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("return to", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("Heimatpunkt", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("point de retour", StringComparison.OrdinalIgnoreCase)
                    || txt.Contains("ホームポイント", StringComparison.Ordinal))
                {
                    m.Yes();
                    Diag("Clicked Yes on Return to Home Point SelectYesno.");
                    return;
                }
            }
            catch { }
        }

        // 2. Also dispatch the native Return-Home revive command.
        if (!TryExecuteReviveCommand(ReviveParamReturn))
            Diag("Return-home command dispatch failed.");
    }

    private static bool TryExecuteReviveCommand(int param)
    {
        try
        {
            GameMain.ExecuteCommand((int)ReviveCommandId, param, 0, 0, 0);
            return true;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[FateFrenzy] GameMain.ExecuteCommand revive failed");
            return false;
        }
    }

    private static bool TryAcceptRaisePrompt()
    {
        // No reliable raise-prompt addon check that's API-stable across patches; accept-attempt is a no-op
        // unless the prompt is showing, so we can spam it without side effects.
        return TryExecuteReviveCommand(ReviveParamAccept);
    }

    private async Task WaitForReviveOrTransition(bool reissueReturn)
    {
        var deadline = Environment.TickCount64 + ReleaseTransitionWaitMs;
        var nextReissueAt = Environment.TickCount64 + ReturnReissueMs;
        while (Environment.TickCount64 < deadline)
        {
            if (CancelToken.IsCancellationRequested) return;
            var stillKO = IsPlayerKO();
            var transitioning = Svc.Condition[ConditionFlag.BetweenAreas]
                             || Svc.Condition[ConditionFlag.BetweenAreas51];
            if (!stillKO && !transitioning)
            {
                await DelayMs(WeaknessSettleMs);
                return;
            }
            // The revive window isn't accepting input the instant Unconscious flips, so a single
            // Return fire can land on nothing. Keep re-issuing until the home teleport starts.
            if (reissueReturn && stillKO && !transitioning && Environment.TickCount64 >= nextReissueAt)
            {
                TriggerReturnHome();
                nextReissueAt = Environment.TickCount64 + ReturnReissueMs;
            }
            await DelayMs(RevivePollMs);
        }
        Diag("Revive transition timed out; outer loop will retry.");
    }

    private static bool IsPlayerKO() => Svc.Condition[ConditionFlag.Unconscious];

    // Explicit parent -> sequel FATE ID map (language-independent, avoids Location false positives).
    private static readonly Dictionary<uint, uint> KnownFollowUpIds = new()
    {
        [1950] = 1951, // Domo Arigato -> Mr. Roboto (Heritage Found)
    };

    // Fallback map for chain FATEs whose Lumina HasFollowUp flag is false or whose sequel uses a different Location ID.
    private static readonly Dictionary<string, string> KnownFollowUpNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Domo Arigato"] = "Mr. Roboto",
    };

    private void StartFollowUpWatch(uint parentFateId)
    {
        var sheet = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Fate>();
        var parent = sheet?.GetRowOrDefault(parentFateId);
        var parentName = parent?.Name.ExtractText() ?? string.Empty;
        if (parent?.HasFollowUp != true
            && !KnownFollowUpIds.ContainsKey(parentFateId)
            && !KnownFollowUpNames.ContainsKey(parentName))
            return;

        if (followUpFateId != parentFateId)
            Diag($"Watching for follow-up to FATE {parentFateId} ({parentName}) for {FollowUpWatchMs / 1000}s");
        followUpFateId = parentFateId;
        followUpWatchUntilMs = Environment.TickCount64 + FollowUpWatchMs;
    }

    private bool ShouldWaitForFollowUp()
    {
        if (followUpFateId is not { } fateId) return false;
        var sheet = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Fate>();
        var row = sheet?.GetRowOrDefault(fateId);
        if (row is null) { followUpFateId = null; return false; }

        var parentName = row.Value.Name.ExtractText();
        var locationId = row.Value.Location;
        var hasExplicitSequel = KnownFollowUpIds.TryGetValue(fateId, out var expectedSequelId);
        var hasNamedSequel = KnownFollowUpNames.TryGetValue(parentName, out var expectedSequelName);

        if (PublicEvent.Fates is { } fates)
        {
            PublicEvent? sequel = null;

            if (hasExplicitSequel)
                sequel = fates.FirstOrDefault(f => f.Id == expectedSequelId);

            if (sequel is null && hasNamedSequel)
                sequel = fates.FirstOrDefault(f => string.Equals(sheet?.GetRowOrDefault(f.Id)?.Name.ExtractText(), expectedSequelName, StringComparison.OrdinalIgnoreCase));

            // Only fall back to Location matching when we don't know the exact sequel ID/name,
            // so unrelated FATEs sharing the same sub-area Location never cancel the wait early.
            if (sequel is null && !hasExplicitSequel && !hasNamedSequel && locationId != 0)
                sequel = fates.FirstOrDefault(f => f.Id > fateId && sheet?.GetRowOrDefault(f.Id)?.Location == locationId);

            if (sequel is not null)
            {
                Diag($"Follow-up FATE {sequel.Id} ({sequel.Name}) detected for parent {fateId} ({parentName}); locking on");
                followUpFateId = null;
                if (!FateBlacklist.Contains(Plugin.Cfg, sequel) && !sessionStuckFateIds.Contains(sequel.Id))
                    returnToFateId = sequel.Id;
                return false;
            }
        }

        if (Environment.TickCount64 >= followUpWatchUntilMs)
        {
            Diag($"Follow-up watch timed out after {FollowUpWatchMs / 1000}s for parent {fateId} ({parentName}); resuming normal scan");
            followUpFateId = null;
            return false;
        }
        return true;
    }

    private async Task ActivateFate(PublicEvent fate)
    {
        Status = $"Activating {fate.Name}";
        Diag($"FATE {fate.Id} in Preparation, walking to MotivationNpc {fate.MotivationNpcId:X}");

        var npcDeadline = Environment.TickCount64 + NpcSpawnTimeoutMs;
        while (Environment.TickCount64 < npcDeadline)
        {
            if (CancelToken.IsCancellationRequested) return;
            // Re-resolve each frame: clib's getters NRE if the FATE despawns during the NPC-spawn wait.
            if (PublicEvent.GetFateById(fate.Id) is not { } live) return;
            fate = live;
            if (fate.State == FateState.Running) return;
            if (fate.MotivationNpc?.IsTargetable == true) break;
            await NextFrame(30);
        }

        if (PublicEvent.GetFateById(fate.Id) is not { } refreshed) return;
        fate = refreshed;
        if (fate.State == FateState.Running) return;
        var npc = fate.MotivationNpc;
        if (npc is null || !npc.IsTargetable)
        {
            Diag($"NPC for FATE {fate.Id} never spawned within {NpcSpawnTimeoutMs/1000}s; blacklisting for session");
            sessionStuckFateIds.Add(fate.Id);
            return;
        }

        try
        {
            var activateLabel = $"Activating {fate.Name}";
            var npcPos = npc.Position;
            var move = new MoveOp(o => o.Move(zone.TerritoryId, npcPos,
                MovementConfig.InteractRange,
                allowTeleportIfFaster: false,
                stopCondition: () => { Status = activateLabel; return fate.State == FateState.Running; },
                allowAethernetWithinTerritory: false));
            await RunCancellable(move, ActivateMoveWatchdogMs, $"activate-move-{fate.Id}");

            if (fate.State == FateState.Running) return;
            if (Svc.Condition[ConditionFlag.Mounted]) await DismountViaOp($"dismount-activate-{fate.Id}");

            var interact = new MoveOp(o => o.Interact(npc,
                waitUntil: () => fate.State == FateState.Running,
                skip: UiSkipOptions.Talk | UiSkipOptions.YesNo));
            await RunCancellable(interact, NpcSpawnTimeoutMs, $"activate-interact-{fate.Id}");

            // Clear the friendly start NPC target (EventNpc or friendly ally BattleNpc) as soon as the FATE activates.
            if (Svc.Targets.Target is not null && !FateMobScanner.IsHostileBattleNpc(Svc.Targets.Target))
                Svc.Targets.Target = null;

            // After talking to the start NPC (often standing on the outer rim of the FATE),
            // move into the center of the FATE ring so mobs spawn/render in range and combat begins immediately.
            var postFate = PublicEvent.GetFateById(fate.Id);
            var player = Svc.Objects.LocalPlayer;
            if (postFate is { State: FateState.Running }
                && postFate.Rule != PublicEvent.FateRule.Escort
                && player is not null
                && !Svc.Condition[ConditionFlag.InCombat])
            {
                var distToCenter = Vector3.Distance(player.Position, postFate.Position);
                var hasMobInReach = FateMobScanner.TryFindNearestMob(postFate.Id, player.Position, out _, out _, out var mobDist)
                                 && mobDist <= EngageReachMeters();

                if (distToCenter > 10f && !hasMobInReach)
                {
                    Diag($"Activated FATE {postFate.Id} ({postFate.Name}) from edge ({distToCenter:F0}m from center); moving to FATE center to engage mobs.");
                    var centerDest = postFate.Position.OnMesh();
                    var reachMeters = EngageReachMeters();
                    var centerOp = new MoveOp(o => o.MoveInZone(
                        centerDest,
                        MovementConfig.GroundMove.WithOptions(MovementOptions.Dismount).WithTolerance(4f),
                        stopCondition: () =>
                        {
                            var liveF = PublicEvent.GetFateById(postFate.Id);
                            if (liveF is not { State: FateState.Running }) return true;
                            if (Svc.Condition[ConditionFlag.InCombat]) return true;
                            var p = Svc.Objects.LocalPlayer;
                            if (p is null) return true;
                            if (FateMobScanner.TryFindNearestMob(postFate.Id, p.Position, out var foundMob, out _, out var d)
                                && d <= reachMeters)
                            {
                                if (Svc.Targets.Target is not Dalamud.Game.ClientState.Objects.Types.IBattleNpc && foundMob is not null)
                                    Svc.Targets.Target = foundMob;
                                return true;
                            }
                            return false;
                        }));
                    await RunCancellable(centerOp, EngageRepositionWatchdogMs, $"activate-center-{postFate.Id}",
                        StuckDetector.IdleStallAbort(StuckDetector.IdleStallTimeoutMs));
                }
            }
        }
        catch (Exception ex)
        {
            Diag($"ActivateFate caught: {ex.Message}");
        }
    }

    // BossMod navigates around terrain only when an obstacle map is active; regenerate if we engaged
    // without one (death-teleport return, follow-up, or a FATE that popped on us).
    private async Task EnsureObstacleMapForEngage(PublicEvent fate)
    {
        if (!BossModIPC.Instance.IsAvailable) return;
        if (!fate.IsOnMap) return;
        if (BossModIPC.Instance.HasTempObstacleMap()) return;
        await GenerateObstacleMap(fate);
    }

    private enum MoveStopReason { None, StuckRetry, StuckTeleport, StuckInCombat, HigherPriority, NpcSpawned, FateInvalid, LeftZone }

    private async Task GenerateObstacleMap(PublicEvent fate)
    {
        if (obstacleMapBlacklist.Contains(fate.Id)) return;
        if (Plugin.Cfg.RuntimeBadObstacleMaps.Contains(fate.Id)) return;
        if (!BossModIPC.Instance.IsAvailable) return;
        if (!NavmeshIPC.Instance.IsReady()) return;

        var safe = NavmeshIPC.Instance.NearestPointReachable(fate.Position, 5f, 5f);
        var anchor = safe ?? fate.Position;
        var margin = safe.HasValue ? Vector3.Distance(fate.Position, safe.Value) : 0f;
        var radius = Math.Max(fate.Radius + margin, 10f);

        if (!BossModIPC.Instance.GenerateObstacleMap(anchor, radius, writeToFile: false))
        {
            Diag($"Obstacle map generate IPC returned false for FATE {fate.Id}");
            return;
        }

        var deadline = Environment.TickCount64 + ObstacleMapGenTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (CancelToken.IsCancellationRequested) return;
            var status = BossModIPC.Instance.GetObstacleMapStatus();
            if (status is null) return;
            if (status == TaskStatus.RanToCompletion) break;
            if (status == TaskStatus.Faulted || status == TaskStatus.Canceled)
            {
                Diag($"Obstacle map generation {status} for FATE {fate.Id}");
                return;
            }
            await NextFrame();
        }

        if (BossModIPC.Instance.EvaluateTempMapQualityIsBad())
        {
            Diag($"Obstacle map quality too poor for FATE {fate.Id}; clearing and adding to runtime blacklist");
            Plugin.Cfg.RuntimeBadObstacleMaps.Add(fate.Id);
            BossModIPC.Instance.ClearTempObstacleMap();
        }
    }

}
