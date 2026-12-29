using FateFrenzy.Core.External;
using FateFrenzy.Core.Game.Fates;
using FateFrenzy.Core.Game.Ops;
using FateFrenzy.Core.Ipc;
using FateFrenzy.Core.Modes;
using FateFrenzy.Core.Trading;
using FateFrenzy.Core.Zones;
using clib.Extensions;
using clib.TaskSystem;
using clib.Utils;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using System;
using System.Numerics;
using System.Threading.Tasks;
using CSFateManager = FFXIVClientStructs.FFXIV.Client.Game.Fate.FateManager;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace FateFrenzy.Core.Tasks;

public sealed partial class AutoFate
{
    private async Task<ExitReason> MoveAndArrive()
    {
        var player = Svc.Objects.LocalPlayer;
        if (player is null) { await NextFrame(); return ExitReason.Continue; }

        await EnsureConsumables();
        if (CancelToken.IsCancellationRequested) return ExitReason.Quit;

        PublicEvent? fate = null;
        var together = Plugin.Instance.Together;
        if (session.TargetSingleFateId is { } singleTargetId)
        {
            fate = PublicEvent.GetFateById(singleTargetId);
            if (fate is null)
            {
                await DelayMs(400);
                return ExitReason.Continue;
            }
            Diag($"IPC RunSingleFate: targeting FATE {fate.Id} ({fate.Name}).");
        }
        else if (together.ShouldFollowLeader)
        {
            var leaderSnap = together.Leader;
            if (leaderSnap is null || leaderSnap.InMaintenance)
            {
                Status = "Waiting for Leader...";
                await DelayMs(800);
                return ExitReason.Continue;
            }

            if (leaderSnap.TerritoryId != Svc.ClientState.TerritoryType)
                return ExitReason.Continue; // let FollowLeaderSync handle zone travel

            if (leaderSnap.FateId == 0)
            {
                Status = $"Waiting for {leaderSnap.PlayerName} to pick a FATE...";
                together.CurrentTargetFateId = 0;
                together.CurrentTargetFateName = "";
                await DelayMs(600);
                return ExitReason.Continue;
            }

            var leaderFate = PublicEvent.GetFateById(leaderSnap.FateId);
            if (leaderFate is null)
            {
                Status = $"Waiting for Leader's FATE ({leaderSnap.FateName})...";
                await DelayMs(600);
                return ExitReason.Continue;
            }

            fate = leaderFate;
            Diag($"FATE Together: strictly following Leader's FATE {fate.Id} ({fate.Name}).");
        }
        else
        {
            fate = FateScanner.PickNext(Plugin.Cfg, player.Position, sessionStuckFateIds, returnToFateId);
        }

        if (fate is null)
        {
            together.CurrentTargetFateId = 0;
            together.CurrentTargetFateName = "";
            return ExitReason.Continue;
        }

        together.CurrentTargetFateId = fate.Id;
        together.CurrentTargetFateName = fate.Name;
        together.CurrentTargetFatePos = fate.Position;

        // Synchronized FATE Departure: when Leader picks a FATE with followers on the same zone,
        // broadcast a 2.5s scheduled departure so the whole group flies out together at the same time!
        if (together.IsConnected && together.IsLeader && together.HasActiveFollowersOnZone(Svc.ClientState.TerritoryType))
        {
            var departAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 2500;
            together.ScheduledStartAtMs = departAt;
            together.TriggerSyncNow();
            Status = $"Syncing departure to {fate.Name}...";
            while (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < departAt && !CancelToken.IsCancellationRequested)
                await DelayMs(100);
        }
        else if (together.ShouldFollowLeader && together.Leader is { ScheduledStartAtMs: > 0 } schedLeader
                 && schedLeader.FateId == fate.Id)
        {
            var waitMs = schedLeader.ScheduledStartAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (waitMs > 0 && waitMs <= 5000)
            {
                Status = $"Syncing departure with {schedLeader.PlayerName}...";
                await DelayMs((int)waitMs);
            }
        }

        // Snapshot id/name while the handle is fresh: a LeftZone move ends in another territory where the
        // clib PublicEvent getters would NRE on the now-despawned handle, and the blacklist below must land.
        var pickedId = fate.Id;
        var pickedName = fate.Name;
        Status = $"Moving to {fate.Name}";
        Diag($"Picked FATE {fate.Id} ({fate.Name}) at {fate.Position}");

        var moveResult = await MoveToFate(fate);
        if (CancelToken.IsCancellationRequested) return ExitReason.Quit;

        if (moveResult is MoveStopReason.HigherPriority)
            return ExitReason.Continue;

        // Teleport can't fire in combat, and the FATE is still reachable — fight free, don't blacklist.
        if (moveResult == MoveStopReason.StuckInCombat)
        {
            await ClearBlockingCombat();
            return ExitReason.Continue;
        }

        if (moveResult is MoveStopReason.LeftZone)
        {
            lastTeleportedFateId = null;
            lastStuckFateId = null;
            consecutiveStuckRetries = 0;
            sessionStuckFateIds.Add(pickedId);
            Diag($"FATE {pickedId} ({pickedName}) left {zone.Name} despite an in-zone-only route; blacklisting for this session");
            return ExitReason.Continue;
        }

        if (lastTeleportedFateId == fate.Id && moveResult is not MoveStopReason.None and not MoveStopReason.NpcSpawned)
        {
            Diag($"Still stuck after teleport recovery for FATE {fate.Id} ({fate.Name}); blacklisting for this session");
            sessionStuckFateIds.Add(fate.Id);
            lastTeleportedFateId = null;
            lastStuckFateId = null;
            consecutiveStuckRetries = 0;
            return ExitReason.Continue;
        }

        if (moveResult == MoveStopReason.StuckRetry)
        {
            if (lastStuckFateId == fate.Id) consecutiveStuckRetries++;
            else { lastStuckFateId = fate.Id; consecutiveStuckRetries = 1; }

            if (consecutiveStuckRetries >= 2)
            {
                Diag($"Repeated stuck on FATE {fate.Id} ({fate.Name}); escalating to teleport");
                moveResult = MoveStopReason.StuckTeleport;
            }
            else
            {
                Diag($"Stuck en route to FATE {fate.Id} ({fate.Name}); retrying from current position");
                return ExitReason.Continue;
            }
        }

        if (moveResult == MoveStopReason.StuckTeleport)
        {
            if (Svc.Condition[ConditionFlag.InCombat])
            {
                Diag($"Stuck-teleport for FATE {fate.Id} but in combat; clearing aggro before teleporting (teleport is blocked in combat)");
                await ClearBlockingCombat();
                return ExitReason.Continue;
            }
            if (await TryTeleportToFate(fate))
            {
                lastTeleportedFateId = fate.Id;
                lastStuckFateId = null;
                consecutiveStuckRetries = 0;
                return ExitReason.Continue;
            }
            sessionStuckFateIds.Add(fate.Id);
            lastTeleportedFateId = null;
            lastStuckFateId = null;
            consecutiveStuckRetries = 0;
            Diag($"Teleport recovery failed for FATE {fate.Id}; blacklisting for this session");
            return ExitReason.Continue;
        }

        if (lastStuckFateId == fate.Id) { lastStuckFateId = null; consecutiveStuckRetries = 0; }
        if (lastTeleportedFateId == fate.Id) lastTeleportedFateId = null;

        // clib's PublicEvent getters deref a freed FateContext* and throw NRE; re-resolve before reading
        // native fields. A null handle means the FATE finished/expired mid-move (incl. MoveStopReason.FateInvalid).
        var arrived = PublicEvent.GetFateById(fate.Id);
        if (arrived is null) return ExitReason.Continue;
        fate = arrived;

        // Boss/event FATEs must be activated via their NPC before they go Running.
        if (FateScanner.AwaitsNpcStart(fate))
            await ActivateFate(fate);

        if (returnToFateId == fate.Id && fate.State == FateState.Running)
            returnToFateId = null;

        return ExitReason.Continue;
    }

    private async Task<ExitReason> EngageCurrentFate()
    {
        var fate = PublicEvent.CurrentFate;
        if (fate is null) return ExitReason.Continue;
        var fateId = fate.Id;

        var preset = Plugin.Cfg.CombatPresetName;
        EnsureCombatPreset(preset);
        SyncToFate(fateId);
        AssertPresetActive(preset);

        await EnsureObstacleMapForEngage(fate);

        // The FATE can end during obstacle-map generation; re-resolve before reading native fields so a
        // freed FateContext* can't NRE (same hazard as the engage loop below, which re-resolves each tick).
        if (PublicEvent.GetFateById(fateId) is not { } live)
        {
            StartFollowUpWatch(fateId);
            return ExitReason.Continue;
        }
        fate = live;
        Status = $"Engaging {fate.Name}";

        var lastProgress = fate.Progress;
        var lastProgressAtMs = Environment.TickCount64;
        var lastInCombatAtMs = Environment.TickCount64;
        var collectTextAdvanceArmed = false;
        // Only an entry that fought the fate while Running may book the completion — guards against
        // a re-entry during the lingering 100% frame double-counting.
        var sawRunning = false;
        var reach = new EngageReachTracker(EngageReachMeters());

        try
        {
            while (!CancelToken.IsCancellationRequested)
            {
                var refreshed = PublicEvent.GetFateById(fateId);
                if (refreshed is null || refreshed.State != FateState.Running) break;
                if (IsPlayerKO()) break;
                fate = refreshed;
                sawRunning = true;

                TargetForlornIfPresent();
                ClearNonCombatTargetDuringEngage(fateId);

                if (Svc.Condition[ConditionFlag.InCombat])
                    lastInCombatAtMs = Environment.TickCount64;

                if (fate.Progress != lastProgress)
                {
                    lastProgress = fate.Progress;
                    lastProgressAtMs = Environment.TickCount64;
                }
                else if (Environment.TickCount64 - lastProgressAtMs > EngageStallTimeoutMs
                      && Environment.TickCount64 - lastInCombatAtMs > EngageOutOfCombatGraceMs)
                {
                    Diag($"EngageFate stalled: no progress in {EngageStallTimeoutMs/1000}s and out of combat {EngageOutOfCombatGraceMs/1000}s on FATE {fateId}; bailing");
                    break;
                }

                if (Svc.Condition[ConditionFlag.Mounted])
                {
                    // Dismount without tearing down the combat preset — BMRAI must stay active
                    // so the rotation continues as soon as the player lands. Calling Clear here
                    // was the root cause of the on→off flicker seen in chat.
                    await DismountViaOp($"dismount-engage-{fateId}");
                }

                // Ensure the preset is (or stays) active after any dismount or external change.
                AssertPresetActive(preset);

                SyncToFate(fateId);

                if (fate.Rule == PublicEvent.FateRule.Collect && !collectTextAdvanceArmed)
                {
                    EnableTextAdvanceForCollect();
                    collectTextAdvanceArmed = true;
                }

                // Hit collect threshold or FATE 100% with items: finish current mob, stop combat, and hand in by coordinate.
                if (fate.Rule == PublicEvent.FateRule.Collect)
                {
                    var collectItemId = GetCollectItemId(fate);
                    var collectCount = GetCollectItemCount(collectItemId);
                    if (collectCount >= CollectHandInThreshold || (fate.Progress >= 100 && collectCount > 0))
                    {
                        Diag($"Collect FATE {fateId}: holding {collectCount} items (threshold {CollectHandInThreshold}). Finishing current mob and heading to NPC.");

                        // 1. Finish current mob being attacked
                        await FinishCurrentCombatTarget();

                        // 2. Pause combat AI while we walk to the NPC
                        ClearActiveCombatPreset();
                        Svc.Targets.Target = null;
                        NavmeshIPC.Instance.Stop();

                        // 3. Hand in items to NPC by coordinate
                        await DoCollectHandInByCoordinate(fateId);

                        // 4. Evaluate if FATE is still running or completed
                        var afterFate = PublicEvent.GetFateById(fateId);
                        if (afterFate is null || afterFate.Progress >= 100 || afterFate.State != FateState.Running)
                        {
                            Diag($"Collect FATE {fateId} ended or hit 100% after hand-in.");
                            break;
                        }

                        // Re-arm rotation/dodging AI for the next combat wave.
                        // Reset lastDodgeMode so EnableDodgingAI re-sends all commands cleanly
                        // instead of thinking they are already active (they were just cleared above).
                        lastDodgeMode = null;
                        lastDodgeReach = 0f;
                        Diag($"Collect FATE {fateId} continuing ({afterFate.Progress}%). Resuming combat.");
                        AssertPresetActive(preset);
                    }
                }

                if (await TickEngagementWatchdog(fateId, fate, reach)) break;

                await NextFrame(30);
            }
        }
        finally
        {
            // Only tear down the combat preset when the FATE is truly over.
            // If it is still Running (e.g. we exited due to a stall timeout, a reposition
            // blacklist, or a brief GetFateById null) the state machine will immediately
            // re-enter EngageCurrentFate — clearing here just produces the BMRAI off→on
            // flicker that the user sees in chat. Leave the preset active so combat
            // continues seamlessly. ClearActiveCombatPreset is still called by:
            //   • AutoFate.Recovery  when the player dies
            //   • ClearBlockingCombat when stuck in combat during travel
            //   • The normal FATE-ended path below (via OnFateEnded / state transition)
            var fateStillRunning = !CancelToken.IsCancellationRequested
                                && PublicEvent.GetFateById(fateId) is { State: FateState.Running };
            if (!fateStillRunning)
                ClearActiveCombatPreset();
            if (collectTextAdvanceArmed) DisableTextAdvance();
        }

        var finalProgress = PublicEvent.GetFateById(fateId)?.Progress ?? lastProgress;
        var ended = sawRunning && (PublicEvent.GetFateById(fateId) is null || finalProgress >= 100);
        if (ended)
        {
            session.CompletedCount++;
            session.FatesSinceLastBreak++;
            zone.CompletedThisRun++;
            await SettleGemstoneReward();
            session.UpdateExp();
            Diag($"FATE {fateId} done (session total: {session.CompletedCount}, wallet {session.GemstoneCurrent}g)");
            Plugin.Instance.IpcProvider?.NotifyFateCompleted(fateId, zone.TerritoryId);
            StartFollowUpWatch(fateId);

            if (AdvanceClassQueueIfCapHit()) return ExitReason.Quit;

            if (Plugin.Cfg.AutoRepair
                && RepairOps.NeedsRepair(Plugin.Cfg.AutoRepairThresholdPct))
            {
                Diag($"Repair threshold tripped (lowest equipped at {RepairOps.LowestEquippedConditionPct():F0}% ≤ {Plugin.Cfg.AutoRepairThresholdPct}%); queueing repair hand-off.");
                session.PendingRepair = true;
                session.PendingRepairFromZone = zone;
                return ExitReason.Quit;
            }

            if (Plugin.Cfg.TradeOnCap && session.GemstoneCurrent >= Plugin.Cfg.TradeThreshold)
            {
                if (TryQueueTrade()) return ExitReason.Quit;
            }

            if (TryQueueMountAutomation()) return ExitReason.Quit;

            if (Plugin.Cfg.HumanizerEnabled
             && Plugin.Cfg.HumanizerCities.Count > 0
             && session.FatesSinceLastBreak >= Math.Max(1, Plugin.Cfg.HumanizerFatesBeforeBreak))
            {
                Diag($"Humanizer threshold {Plugin.Cfg.HumanizerFatesBeforeBreak} reached (counter {session.FatesSinceLastBreak}); queueing break hand-off.");
                session.PendingHumanize = true;
                session.PendingHumanizeFromZone = zone;
                return ExitReason.Quit;
            }
        }

        return ExitReason.Continue;
    }

    private async Task FinishCurrentCombatTarget()
    {
        if (Svc.Targets.Target is not IBattleNpc target || target.IsDead || target.CurrentHp == 0)
            return;

        Diag($"Finishing current mob {target.Name} (HP: {target.CurrentHp}/{target.MaxHp}) before hand-in...");
        var deadline = Environment.TickCount64 + 15_000;
        while (Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
        {
            if (target is null || target.IsDead || target.CurrentHp == 0)
                break;

            if (Svc.Targets.Target is not IBattleNpc currentTarget || currentTarget.EntityId != target.EntityId)
                break;

            await NextFrame(10);
        }
        Diag("Finished current mob or target changed.");
    }

    private static float EngageReachMeters()
    {
        var player = Svc.Objects.LocalPlayer;
        if (player is null) return EngageRangedReachMeters;

        var role = player.ClassJob.Value.Role;
        return role is RoleTank or RoleMelee ? EngageMeleeReachMeters : EngageRangedReachMeters;
    }

    private async Task<bool> TickEngagementWatchdog(uint fateId, PublicEvent fate, EngageReachTracker reach)
    {
        if (Svc.Condition[ConditionFlag.Mounted]) return false;
        if (StuckDetector.IsPositionFrozenLegit()) return false;
        if (Svc.Objects.LocalPlayer is not { } player) return false;
        if (player.IsCasting) return false;

        // If in combat, BMRAI/RSR is normally handling movement — EXCEPT when a Forlorn spawns
        // (Forlorn never runs to you!) or when a melee/tank is stuck throwing ranged filler from
        // afar (e.g. VBM AI off). In those cases, walk into melee range without consuming the
        // out-of-combat abandon budget.
        if (Svc.Condition[ConditionFlag.InCombat])
        {
            if (reach.Meters <= EngageMeleeReachMeters
                && Svc.Targets.Target is IBattleNpc combatTarget
                && IsValidFateTarget(combatTarget, fateId, fate.Position, fate.Radius))
            {
                var edgeDist = MathF.Max(0f, Vector3.Distance(player.Position, combatTarget.Position) - combatTarget.HitboxRadius);
                var chaseThreshold = IsForlorn(combatTarget) ? 3.5f : 6.5f;
                if (edgeDist > chaseThreshold)
                {
                    if (IsForlorn(combatTarget) || reach.Stalled(edgeDist))
                    {
                        await RepositionToFateMob(fateId, fate.Name, combatTarget.Position, edgeDist, reach,
                            movingToCenter: false, allowWhileInCombat: true, trackedTargetAddress: combatTarget.Address);
                        reach.Restart();
                        Status = $"Engaging {fate.Name}";
                    }
                    return false;
                }
            }

            reach.Restart();
            return false;
        }

        Vector3 targetPos;
        float targetDistance;
        var movingToCenterFallback = false;

        if (Svc.Targets.Target is IBattleNpc targetNpc && IsValidFateTarget(targetNpc, fateId, fate.Position, fate.Radius))
        {
            targetPos = targetNpc.Position;
            targetDistance = Vector3.Distance(player.Position, targetNpc.Position);
        }
        else if (FateMobScanner.TryFindNearestMob(fateId, player.Position, out var nearestMob, out var mobPos, out var mobDistance))
        {
            // Explicitly acquire target so both BossMod Reborn and Rotation Solver Reborn engage immediately.
            if (nearestMob is not null && Svc.Targets.Target?.Address != nearestMob.Address)
                Svc.Targets.Target = nearestMob;

            targetPos = mobPos;
            targetDistance = mobDistance;
        }
        else if (fate.Rule != PublicEvent.FateRule.Escort)
        {
            // No FATE mob detected nearby (e.g. standing on the edge of the FATE or next to the start NPC).
            // If we are far from the center (> 8m), walk inward to fate.Position so mobs enter range.
            var distToCenter = Vector3.Distance(player.Position, fate.Position);
            if (distToCenter <= 8f)
            {
                // Already standing near the center waiting for the next wave; don't waste reposition budget.
                reach.Restart();
                return false;
            }

            targetPos = fate.Position;
            targetDistance = distToCenter;
            movingToCenterFallback = true;
        }
        else
        {
            reach.Restart();
            return false;
        }

        if (!reach.Stalled(targetDistance)) return false;

        var fateName = fate.Name;

        if (reach.Repositions >= MaxEngageRepositions)
        {
            Diag($"FATE {fateId} ({fateName}) unreachable: still {targetDistance:F0}m from target after {MaxEngageRepositions} repositions (all out of combat); abandoning and blacklisting for this session");
            abandonedFateId = fateId;
            sessionStuckFateIds.Add(fateId);
            return true;
        }

        await RepositionToFateMob(fateId, fateName, targetPos, targetDistance, reach, movingToCenterFallback);
        reach.Restart();
        Status = $"Engaging {fateName}";
        return false;
    }

    private async Task RepositionToFateMob(
        uint fateId,
        string fateName,
        Vector3 mobPos,
        float mobDistance,
        EngageReachTracker reach,
        bool movingToCenter = false,
        bool allowWhileInCombat = false,
        nint trackedTargetAddress = 0)
    {
        if (!allowWhileInCombat)
            reach.CountReposition();

        Status = movingToCenter ? $"Moving to center of {fateName}" : $"Closing on {fateName}";
        Diag(allowWhileInCombat
            ? $"Melee target is {mobDistance:F1}m away while in combat on FATE {fateId} ({fateName}); closing into melee range."
            : movingToCenter
                ? $"No mobs in range on FATE {fateId} ({fateName}) while {mobDistance:F0}m from center; moving inward to center (attempt {reach.Repositions}/{MaxEngageRepositions})"
                : $"Engagement stalled on FATE {fateId} ({fateName}): nearest target {mobDistance:F0}m away (reach {reach.Meters:F0}m) with no approach in {EngageReachStallMs / 1000.0:F1}s; re-pathing with vnav (attempt {reach.Repositions}/{MaxEngageRepositions})");

        var dest = mobPos.OnMesh();
        var tolerance = movingToCenter
            ? 4f
            : reach.Meters <= EngageMeleeReachMeters
                ? EngageMeleeApproachToleranceMeters
                : EngageRangedApproachToleranceMeters;
        var config = MovementConfig.GroundMove.WithOptions(MovementOptions.Dismount).WithTolerance(tolerance);
        var reachMeters = reach.Meters;

        bool InRangeOrGone()
        {
            var activeFate = PublicEvent.GetFateById(fateId);
            if (activeFate is not { State: FateState.Running }) return true;
            if (Svc.Objects.LocalPlayer is not { } moving) return true;
            if (!allowWhileInCombat && Svc.Condition[ConditionFlag.InCombat]) return true;

            if (Svc.Targets.Target is IBattleNpc targetNpc && IsValidFateTarget(targetNpc, fateId, activeFate.Position, activeFate.Radius))
            {
                if (trackedTargetAddress != 0 && targetNpc.Address != trackedTargetAddress)
                    return true;
                var edgeDist = MathF.Max(0f, Vector3.Distance(moving.Position, targetNpc.Position) - targetNpc.HitboxRadius);
                return edgeDist <= reachMeters + 0.5f;
            }

            if (allowWhileInCombat)
                return true;

            if (FateMobScanner.TryFindNearestMob(fateId, moving.Position, out var liveMob, out _, out var live)
                && live <= reachMeters)
            {
                if (liveMob is not null && !FateMobScanner.IsHostileBattleNpc(Svc.Targets.Target))
                    Svc.Targets.Target = liveMob;
                return true;
            }

            return false;
        }

        var op = new MoveOp(o => o.MoveInZone(dest, config, InRangeOrGone));
        await RunCancellable(op, EngageRepositionWatchdogMs, $"engage-reposition-{fateId}",
            StuckDetector.IdleStallAbort(StuckDetector.IdleStallTimeoutMs));

        if (op.Fault is { } fault)
            Diag($"Reposition for FATE {fateId} faulted: {fault.Message}");
    }

    private static bool IsForlorn(IBattleNpc npc)
    {
        var name = npc.Name.ToString();
        return name.Equals("Forlorn Maiden", StringComparison.OrdinalIgnoreCase)
            || name.Equals("The Forlorn", StringComparison.OrdinalIgnoreCase);
    }

    private static unsafe bool IsValidFateTarget(IBattleNpc targetNpc, uint fateId, Vector3 fatePos, float fateRadius)
    {
        if (!FateMobScanner.IsHostileBattleNpc(targetNpc)) return false;

        var name = targetNpc.Name.ToString();
        if (name.Equals("Forlorn Maiden", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("The Forlorn", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var native = (CSGameObject*)targetNpc.Address;
        if (native->FateId == fateId) return true;

        if (Vector3.Distance(targetNpc.Position, fatePos) <= fateRadius + 10f)
        {
            return true;
        }

        return false;
    }

    private sealed class EngageReachTracker(float reachMeters)
    {
        private float anchorDistance = float.MaxValue;
        private long stalledSinceMs = Environment.TickCount64;

        public float Meters { get; } = reachMeters;
        public int Repositions { get; private set; }

        public bool Stalled(float nearestDistance)
        {
            var now = Environment.TickCount64;

            if (nearestDistance <= Meters)
            {
                anchorDistance = nearestDistance;
                stalledSinceMs = now;
                Repositions = 0;
                return false;
            }

            if (nearestDistance + EngageApproachProgressMeters < anchorDistance)
            {
                anchorDistance = nearestDistance;
                stalledSinceMs = now;
                return false;
            }

            if (nearestDistance > anchorDistance) anchorDistance = nearestDistance;

            return now - stalledSinceMs >= EngageReachStallMs;
        }

        public void CountReposition() => Repositions++;

        public void Restart()
        {
            anchorDistance = float.MaxValue;
            stalledSinceMs = Environment.TickCount64;
        }
    }

    private async Task SettleGemstoneReward()
    {
        if (!GemstoneCatalog.TryCurrentWalletCount(out var before)) { session.UpdateGemstones(); return; }

        var deadline = Environment.TickCount64 + GemstoneSettleTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (CancelToken.IsCancellationRequested) break;
            if (GemstoneCatalog.TryCurrentWalletCount(out var now) && now != before) break;
            await DelayMs(GemstoneSettlePollMs);
        }

        session.UpdateGemstones();
    }

    private bool TryQueueTrade()
    {
        var targetId = GemstoneCatalog.EnsurePersistedTarget();
        if (targetId == 0)
        {
            Diag("Trade-on-cap skipped: EnsurePersistedTarget returned 0 (no gem catalog item maps to a registered Bicolor trader).");
            return false;
        }

        var target = GemstoneCatalog.FindById(targetId);
        if (target is null)
        {
            Diag($"Trade-on-cap skipped: saved target id {targetId} is not in the gem catalog (was the item removed or renamed?).");
            return false;
        }

        var qty = GemstoneCatalog.ComputeBuyQuantity(session.GemstoneCurrent, target.CostPerOne);
        if (qty <= 0)
        {
            Diag($"Trade-on-cap skipped: spend mode {Plugin.Cfg.SpendMode} with {Plugin.Cfg.KeepGemstonesReserve}g reserve buys 0× {target.ItemName} ({target.CostPerOne}g each, wallet {session.GemstoneCurrent}g).");
            return false;
        }

        var trader = GemstoneTrader.PickForItem(targetId, zone.TerritoryId, zone.Expansion);
        if (trader is null)
        {
            Diag($"Trade-on-cap skipped: no registered Bicolor trader sells {target.ItemName}. Pick a different item in /ff config → Trader.");
            return false;
        }

        Diag($"Gemstone threshold {Plugin.Cfg.TradeThreshold}g reached: queueing auto-trade for {qty}× {target.ItemName} at {trader.Name} (territory {trader.TerritoryId}).");
        session.PendingTradeFromZone = zone;
        return true;
    }

    private static void ClearNonCombatTargetDuringEngage(uint fateId)
    {
        var current = Svc.Targets.Target;
        if (current is null) return;
        if (FateMobScanner.IsHostileBattleNpc(current)) return;

        // Drop leftover friendly/EventNpc/ally BattleNpc target (e.g. FATE starter/defense NPC)
        // and acquire the nearest hostile FATE mob if available.
        var player = Svc.Objects.LocalPlayer;
        if (player is not null && FateMobScanner.TryFindNearestMob(fateId, player.Position, out var mob, out _, out _) && mob is not null)
        {
            Svc.Targets.Target = mob;
        }
        else
        {
            Svc.Targets.Target = null;
        }
    }

    private static void TargetForlornIfPresent()
    {
        var player = Svc.Objects.LocalPlayer;
        if (player is null) return;

        foreach (var obj in Svc.Objects)
        {
            if (obj is not Dalamud.Game.ClientState.Objects.Types.IBattleNpc battleNpc) continue;
            if (!battleNpc.IsTargetable) continue;
            if (battleNpc.CurrentHp == 0) continue;

            var name = battleNpc.Name.ToString();
            if (name.Equals("Forlorn Maiden", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("The Forlorn", StringComparison.OrdinalIgnoreCase))
            {
                if (Svc.Targets.Target?.Address != battleNpc.Address)
                {
                    Svc.Targets.Target = battleNpc;
                    Svc.Chat.Print("[FateFrenzy] Found Forlorn! Target switched.");
                    break;
                }
            }
        }
    }

}
