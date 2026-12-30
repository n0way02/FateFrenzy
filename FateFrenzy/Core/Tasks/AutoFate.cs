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
using ECommons.Automation;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using System.Numerics;
using System.Threading.Tasks;
using CSFateManager = FFXIVClientStructs.FFXIV.Client.Game.Fate.FateManager;

namespace FateFrenzy.Core.Tasks;

public sealed partial class AutoFate(IReadOnlyList<ZoneInfo> zones, AutoFateSession session, int startIndex = 0) : AutoCommon
{
    private readonly IReadOnlyList<ZoneInfo> zones = zones;
    private readonly AutoFateSession session = session;
    private int zoneIndex = zones.Count == 0 ? 0 : Math.Clamp(startIndex, 0, zones.Count - 1);
    private ZoneInfo? togetherOverrideZone;
    private ZoneInfo zone => (Plugin.Instance.Together.ShouldFollowLeader ? togetherOverrideZone : null) ?? zones[zoneIndex];

    public int ZoneIndex => zoneIndex;

    private readonly HashSet<uint> sessionStuckFateIds = new();
    private static readonly HashSet<uint> obstacleMapBlacklist = new() { 1831, 1832, 1914, 1915 };

    private const int   HardStuckTimeoutMs = 3_000;
    private const float TeleportRetryProgressMeters = 3.0f;
    private const float TeleportShortcutMinSavingMeters = 300f;
    private const int   MoveToFateWatchdogMs = 60_000;
    // Slack on top of the in-move deadline so clib's own graceful 60s exit wins over the hard cancel
    // when it is following a path; the hard cancel only catches a wedge in a non-polling phase.
    private const int   MoveOpUnwindSlackMs = 10_000;
    private const int   DismountWatchdogMs = 30_000;
    private const int   MoveProgressLogMs = 15_000;
    private const int   FollowUpWatchMs = AfgConstants.FollowUpWaitMs;
    private const int   NpcSpawnTimeoutMs = 30_000;
    private const int   CollectExpiryTimeoutMs = 90_000;
    private const int   EngageStallTimeoutMs = 60_000;
    private const int   EngageOutOfCombatGraceMs = 30_000;
    private const float EngageMeleeReachMeters  = 2.5f;
    private const float EngageRangedReachMeters = 15f;
    private const float EngageApproachProgressMeters = 2f;
    private const int   EngageReachStallMs = 1500;
    private const int   EngageRepositionWatchdogMs = 25_000;
    private const float EngageMeleeApproachToleranceMeters  = 2.5f;
    private const float EngageRangedApproachToleranceMeters = 5f;
    private const int   MaxEngageRepositions = 10;
    private const int   CollectHandInThreshold = 10;
    // Cap on fighting off a mob that aggroed mid-travel, so an unkillable add can't park the run.
    private const int   CombatClearTimeoutMs = 30_000;
    private const int   RaiseWaitMs = 30_000;
    private const int   ReleaseTransitionWaitMs = 60_000;
    private const int   IdleWaitBeforeSwapMs = 10_000;
    private const int   IdleScanIntervalMs   = 1_000;
    private const int   MidPathRetargetIntervalMs = 1_500;
    // Retarget hysteresis: stops Progress ticks (ranked above Distance) from flip-flopping the target.
    private const float RetargetDistanceMarginMeters = 15f;
    private const float RetargetNearArrivalLockMeters = 20f;
    private const int   TeleportWatchdogMs = 60_000;
    private const int   ActivateMoveWatchdogMs = 60_000;
    private const int   NavmeshReadyWaitMs = 60_000;
    private const int   HeartbeatMs = 30_000;
    private const int   MaxConsecutiveStateErrors = 20;
    private const int   GemstoneSettleTimeoutMs = 2_500;
    // Obstacle-map generation poll deadline before proceeding without one.
    private const int   ObstacleMapGenTimeoutMs = 5_000;
    // WrongZone give-up ladder: rotate zones, then (single-zone) fault into auto-resume — never re-issue
    // an impossible teleport forever (the 2026-05-30 wedge).
    private const int   WrongZoneSwapAfterFailures  = 2;
    private const int   WrongZoneFaultAfterFailures = 3;
    // Never-stuck backstop: zero forward progress for this long in a non-idle state faults into auto-resume.
    private const int   NoProgressFaultMs = 300_000;

    private uint? lastStuckFateId;
    private int consecutiveStuckRetries;
    private uint? lastTeleportedFateId;
    private int consecutiveZoneTeleportFailures;
    private int successiveInstanceChanges;

    private uint? returnToFateId;          // FATE we died in; honor even if normal eligibility fails.
    private uint? followUpFateId;
    private long  followUpWatchUntilMs;
    private uint? waitForExpiryFateId;
    private long  waitForExpiryStartedAtMs;
    private long  zoneIdleSinceMs;
    private uint? abandonedFateId;

    private bool  rotationSolverArmed;
    private bool  wrathArmed;
    private string? lastDodgeMode;
    private float lastDodgeReach;

    private static readonly Random rng = new();
    private bool presetEnsured;

    // ExecuteCommand revive opcodes, per clib.Enums (CommandFlag.Revive + AgentReviveOp).
    private const uint ReviveCommandId   = (uint)clib.Enums.CommandFlag.Revive;        // 200
    private const int  ReviveParamReturn = (int)clib.Enums.AgentReviveOp.Return;        // 8 — return to home point
    private const int  ReviveParamAccept = (int)clib.Enums.AgentReviveOp.AcceptRevive;  // 5 — accept a raise
    private const int  ReturnReissueMs   = 1_500;
    private const int  RevivePollMs      = 250;
    private const int  WeaknessSettleMs  = 1_000;
    private const int  GemstoneSettlePollMs = 100;

    private enum GrindState
    {
        Idle,                 // Transient; player object not available, etc.
        WrongZone,            // Not in target territory.
        SwapZone,             // Rotate to next selected zone when the current one stays empty.
        AllDone,              // Stop condition met; return cleanly.
        Unconscious,          // Player KO'd, run revive.
        WaitingForFollowUp,   // Just finished a chain parent; hold briefly for sequel.
        WaitingForExpiry,     // Collect FATE complete; hold zone until row clears for rewards.
        CollectHandIn,        // Collect FATE at 100%; walk to NPC and deliver the items.
        BetweenFates,         // Have a target FATE; move (or activate prep NPC) and arrive.
        Engaging,             // CurrentFate is set; fight until it ends or we KO.
        WaitingForFates,      // No eligible FATE; idle-scan with optional zone swap.
        FollowLeaderSync,     // FATE Together: match Leader's World, Zone, and Instance.
        ExternalSync,         // External IPC run: match requested World / Instance before engaging.
        ChangeInstance,       // Switch instances when current is empty.
        BuyGysahlGreens,      // Teleport to Limsa and purchase Gysahl Greens.
    }

    private GrindState lastObservedState = GrindState.Idle;
    private long lastStateChangedAtMs;
    private long lastHeartbeatAtMs;

    private long noProgressSinceMs;
    private int  noProgressCompleted = -1;
    private uint noProgressTerritory;
    private Vector3 noProgressPos;

    protected override async Task Execute()
    {
        ErrorIf(zones.Count == 0, "No zones to grind.");
        NavmeshIPC.Instance.EnsureBridgeActive();
        var needsBossMod = Plugin.Cfg.RotationPlugin == "BossMod" || Plugin.Cfg.RotationPlugin == "BossModReborn" ||
                           Plugin.Cfg.DodgingPlugin == "BossMod" || Plugin.Cfg.DodgingPlugin == "BossModReborn";
        if (needsBossMod)
        {
            ErrorIf(
                !BossModIPC.Instance.IsAvailable && !ExternalPlugins.IsInstalled(ExternalPlugin.BossMod),
                "BossMod (or BossMod Reborn) is required but not installed or not loaded.");
        }

        Svc.Chat.Print($"[FateFrenzy] Starting {zone.Name}...");
        lastStateChangedAtMs = Environment.TickCount64;

        try
        {
            // Eat up front so the buff is live before the first FATE (food works anywhere out of combat).
            await EnsureConsumables();
            await RunStateMachine();
            Svc.Chat.Print($"[FateFrenzy] {zone.Name}: zone done.");
        }
        catch (Exception ex)
        {
            DisableTextAdvance();
            // A user Stop / run cancellation also unwinds through here; only flag a genuine fault so the
            // controller's bounded auto-resume can't be triggered by a deliberate stop.
            if (Plugin.Cfg.AutoResumeOnFault
             && !CancelToken.IsCancellationRequested
             && ex is not OperationCanceledException)
            {
                session.EndedWithFault = true;
                session.FaultResumeZoneIndex = zoneIndex;
            }
            var msg = ex.Message;
            var lastBracket = msg.LastIndexOf("] ");
            if (lastBracket >= 0) msg = msg[(lastBracket + 2)..];
            Svc.Chat.PrintError($"[FateFrenzy] {zone.Name} stopped: {msg}");
            throw;
        }
        finally
        {
            DisableTextAdvance();
        }
    }

    private async Task RunStateMachine()
    {
        var consecutiveErrors = 0;
        while (!CancelToken.IsCancellationRequested)
        {
          // Outside the try so its fault propagates (the catch below only swallows transient errors).
          GuardForwardProgress(lastObservedState);
          try
          {
            session.UpdateGemstones();

            if (!Svc.Condition[ConditionFlag.InCombat])
            {
                if (Plugin.Cfg.AutoRepair && RepairOps.NeedsRepair(Plugin.Cfg.AutoRepairThresholdPct))
                {
                    Diag($"Repair threshold tripped (lowest equipped at {RepairOps.LowestEquippedConditionPct():F0}% ≤ {Plugin.Cfg.AutoRepairThresholdPct}%); queueing out-of-combat repair hand-off.");
                    session.PendingRepair = true;
                    session.PendingRepairFromZone = zone;
                    return;
                }

                if (Plugin.Cfg.TradeOnCap && session.GemstoneCurrent >= Plugin.Cfg.TradeThreshold)
                {
                    if (TryQueueTrade()) return;
                }

                if (TryQueueMountAutomation()) return;
            }

            var state = ComputeState();

            if (state is not GrindState.WaitingForFates)
                zoneIdleSinceMs = 0;

            if (state != lastObservedState)
            {
                Diag($"State {lastObservedState} -> {state}");
                if (state != GrindState.WrongZone) consecutiveZoneTeleportFailures = 0;

                // When we leave Engaging, tear down the combat preset here rather than
                // trusting the EngageCurrentFate finally — the finally now intentionally
                // skips the teardown when the FATE is still running (to avoid BMRAI flicker).
                if (lastObservedState == GrindState.Engaging && state != GrindState.Engaging)
                    ClearActiveCombatPreset();

                lastObservedState = state;
                lastStateChangedAtMs = Environment.TickCount64;
            }

            if (Environment.TickCount64 - lastHeartbeatAtMs >= HeartbeatMs)
            {
                lastHeartbeatAtMs = Environment.TickCount64;
                LogHeartbeat(state);
            }

            switch (state)
            {
                case GrindState.AllDone:
                    Status = "Stop condition met";
                    Diag("Stop condition met; exiting");
                    session.CompletedByStopCondition = true;
                    return;

                case GrindState.Unconscious:
                    await Revive();
                    break;

                case GrindState.WrongZone:
                    await GoToZone();
                    break;

                case GrindState.SwapZone:
                    if (!await AdvanceZone())
                    {
                        Status = $"Waiting for FATEs in {zone.Name} (no other reachable zone)";
                        Diag("No other reachable zone to rotate to; continuing to wait here");
                    }
                    break;

                case GrindState.FollowLeaderSync:
                    await DoFollowLeaderSync();
                    break;

                case GrindState.ExternalSync:
                    await DoExternalSync();
                    break;

                case GrindState.ChangeInstance:
                    await DoChangeInstance();
                    break;

                case GrindState.BuyGysahlGreens:
                    await DoBuyGysahlGreens();
                    break;

                case GrindState.WaitingForFollowUp:
                    await TickFollowUpWait();
                    break;

                case GrindState.CollectHandIn:
                    await DoCollectHandIn();
                    break;

                case GrindState.WaitingForExpiry:
                    await TickExpiryWait();
                    break;

                case GrindState.BetweenFates:
                    if (await MoveAndArrive() is ExitReason.Quit) return;
                    break;

                case GrindState.Engaging:
                    if (await EngageCurrentFate() is ExitReason.Quit) return;
                    break;

                case GrindState.WaitingForFates:
                    await TickIdleScan();
                    break;

                case GrindState.Idle:
                default:
                    await NextFrame(30);
                    break;
            }

            // Hard safety net: guarantee the loop yields the framework thread at least once per
            // iteration. Some handlers can return synchronously (e.g. a FATE that ended the instant
            // we entered); without this a synchronous state could spin and freeze the game.
            await NextFrame();
            consecutiveErrors = 0;
          }
          catch (Exception ex) when (!CancelToken.IsCancellationRequested)
          {
            // One transient fault (e.g. a clib NRE on a despawned FATE) must not end the grind; back off
            // and retry. Only a long unbroken run of failures (a genuinely wedged state) surfaces and stops.
            consecutiveErrors++;
            Diag($"State machine caught {ex.GetType().Name} (#{consecutiveErrors}/{MaxConsecutiveStateErrors}): {ex.Message}");
            if (consecutiveErrors >= MaxConsecutiveStateErrors)
            {
                Diag("Too many consecutive state-machine errors; surfacing and stopping.");
                throw;
            }
            await NextFrame(30);
          }
        }
    }

    private void LogHeartbeat(GrindState state)
    {
        var player = Svc.Objects.LocalPlayer;
        var pos = player?.Position;
        var posStr = pos is { } p ? $"({p.X:F0},{p.Y:F0},{p.Z:F0})" : "?";
        var fate = PublicEvent.CurrentFate;
        var fateStr = fate is null ? "none" : $"{fate.Id}@{fate.Progress}%/{fate.State}";
        var inState = (Environment.TickCount64 - lastStateChangedAtMs) / 1000;
        var nav = NavmeshIPC.Instance;
        var navStr = $"run={nav.IsRunning()} busy={nav.IsBusy()}";
        Diag($"HEARTBEAT state={state} ({inState}s) terr={Svc.ClientState.TerritoryType} zone={zone.Name} pos={posStr} fate={fateStr} {navStr} cond={ConditionTag()} " +
             $"done={session.CompletedCount} ret={returnToFateId?.ToString() ?? "-"} followUp={followUpFateId?.ToString() ?? "-"} stuckBL={sessionStuckFateIds.Count}");

        if (state is not GrindState.Engaging and not GrindState.WaitingForFates && inState >= 180)
            Diag($"STALL WARNING: state {state} held {inState}s — see prior heartbeats for context.");
    }

    // Progress = a completed FATE, a territory change, or real movement. None for NoProgressFaultMs in a
    // state that shouldn't sit still (i.e. not fighting / idle-waiting) surfaces a fault for recovery.
    private void GuardForwardProgress(GrindState state)
    {
        var now = Environment.TickCount64;
        var terr = Svc.ClientState.TerritoryType;
        var pos = Svc.Objects.LocalPlayer?.Position ?? noProgressPos;

        var advanced = noProgressCompleted < 0
                    || session.CompletedCount != noProgressCompleted
                    || terr != noProgressTerritory
                    || Vector3.Distance(pos, noProgressPos) > StuckDetector.StuckMoveThresholdMeters
                    || state is GrindState.Engaging or GrindState.WaitingForFates;

        if (advanced)
        {
            noProgressCompleted = session.CompletedCount;
            noProgressTerritory = terr;
            noProgressPos = pos;
            noProgressSinceMs = now;
            return;
        }

        ErrorIf(now - noProgressSinceMs >= NoProgressFaultMs,
            $"No forward progress for {NoProgressFaultMs / 60000}m in state {state}; surfacing fault for recovery.");
    }

    private GrindState ComputeState()
    {
        if (waitForExpiryFateId is { } wid)
        {
            if (PublicEvent.GetFateById(wid) is null
             || Environment.TickCount64 - waitForExpiryStartedAtMs > CollectExpiryTimeoutMs)
            {
                if (Environment.TickCount64 - waitForExpiryStartedAtMs > CollectExpiryTimeoutMs)
                    Diag($"Collect expiry watch timed out for {wid}");
                waitForExpiryFateId = null;
            }
        }

        if (abandonedFateId is { } abandonedId && PublicEvent.GetFateById(abandonedId) is null)
            abandonedFateId = null;

        if (IsPlayerKO())
        {
            if (PublicEvent.CurrentFate is { Progress: < 100, Id: var dyingId })
                returnToFateId = dyingId;
            followUpFateId = null;
            return GrindState.Unconscious;
        }

        if (Plugin.Cfg.RelicModeEnabled)
        {
            if (AreAllRelicZonesComplete())
            {
                Status = "Stop condition met (Relic complete)";
                Diag("All selected relic zones are complete (3+ demiatmas); exiting");
                session.CompletedByStopCondition = true;
                return GrindState.AllDone;
            }

            if (IsRelicZoneComplete(zone.TerritoryId))
            {
                if (zones.Count > 1 || Plugin.Cfg.EnableWorldRotation)
                {
                    Diag($"Relic zone {zone.Name} ({zone.TerritoryId}) is complete (3+ demiatmas); swapping zone.");
                    return GrindState.SwapZone;
                }
                else
                {
                    Status = "Stop condition met (Relic zone complete)";
                    Diag($"Relic zone {zone.Name} ({zone.TerritoryId}) is complete (3+ demiatmas) and no other zones selected; exiting");
                    session.CompletedByStopCondition = true;
                    return GrindState.AllDone;
                }
            }
        }

        if (Plugin.Cfg.ActiveMode.Id == Core.Modes.SharedFatesMode.ModeId)
        {
            SharedFateTracker.EnsureRefreshed();

            if (SharedFateTracker.AreAllSelectedZonesComplete(Plugin.Cfg, zones))
            {
                Status = "Stop condition met (Shared FATEs maxed)";
                Diag("All selected Shared FATE zones have reached MAX rank; exiting");
                session.CompletedByStopCondition = true;
                return GrindState.AllDone;
            }

            if (SharedFateTracker.IsSharedFateZone(zone.TerritoryId) && SharedFateTracker.IsZoneComplete(zone.TerritoryId))
            {
                if (zones.Count > 1)
                {
                    Diag($"Shared FATE zone {zone.Name} ({zone.TerritoryId}) reached MAX rank; swapping to next incomplete zone.");
                    return GrindState.SwapZone;
                }
                else
                {
                    Status = "Stop condition met (Shared FATE zone maxed)";
                    Diag($"Shared FATE zone {zone.Name} ({zone.TerritoryId}) reached MAX rank and no other zones selected; exiting");
                    session.CompletedByStopCondition = true;
                    return GrindState.AllDone;
                }
            }
        }

        if (StopConditionMet())
            return GrindState.AllDone;

        if ((Plugin.Cfg.BuyGysahlGreens && GetGysahlGreensCount() == 0 && Plugin.Cfg.ChocoboStance != "None") || IsMerchantWindowOpen())
            return GrindState.BuyGysahlGreens;

        // FATE Together: followers sync World -> Zone -> Instance with the room Leader before picking FATEs.
        var together = Plugin.Instance.Together;
        if (together.ShouldFollowLeader && together.Leader is { } leaderSnap && !leaderSnap.InMaintenance)
        {
            // If we just accepted a Party Teleport Offer from the Leader, wait briefly for the cast/zoning
            // to complete so we don't fire a duplicate teleport of our own!
            if (Environment.TickCount64 - together.LastPartyTeleportAcceptedMs < 8_000)
            {
                Status = "Accepting Leader's teleport...";
                return GrindState.Idle;
            }

            // If we are ALREADY in the Leader's zone (e.g. arrived via Party Teleport Offer),
            // immediately sync togetherOverrideZone so WrongZone never teleports us back to the old zone!
            if (leaderSnap.TerritoryId != 0 && Svc.ClientState.TerritoryType == leaderSnap.TerritoryId
                && zone.TerritoryId != leaderSnap.TerritoryId)
            {
                var arrivedMatch = ZoneRegistry.Zones.FirstOrDefault(z => z.TerritoryId == leaderSnap.TerritoryId);
                if (arrivedMatch is not null)
                    togetherOverrideZone = arrivedMatch;
            }

            if (NeedsLeaderLocationSync(leaderSnap))
                return GrindState.FollowLeaderSync;
        }
        else if (Plugin.Cfg.TogetherEnabled && Plugin.Cfg.TogetherStopWhenLeaderStops
                 && together.IsConnected && !together.IsLeader
                 && together.Leader is { IsOnline: true, IsRunning: false })
        {
            Status = "Stop condition met (FATE Together Leader stopped)";
            Diag("FATE Together: Leader stopped; stopping follower as configured.");
            session.CompletedByStopCondition = true;
            return GrindState.AllDone;
        }

        if (session.IsExternalIpcRun && NeedsExternalWorldOrInstanceSync())
            return GrindState.ExternalSync;

        if (Svc.ClientState.TerritoryType != zone.TerritoryId)
            return GrindState.WrongZone;

        // External IPC single-FATE mode: lock strictly onto the requested FATE ID and stop once done or despawned.
        if (session.TargetSingleFateId is { } singleFateId)
        {
            if (session.SingleFateZoneArrivedMs == 0)
                session.SingleFateZoneArrivedMs = Environment.TickCount64;

            if (PublicEvent.CurrentFate is { State: FateState.Running } curSingle && curSingle.Id == singleFateId && abandonedFateId != curSingle.Id)
                return GrindState.Engaging;

            if (PublicEvent.GetFateById(singleFateId) is not null)
                return GrindState.BetweenFates;

            // Give the client up to 12s after arriving in the zone for FATE data to populate; if still absent, finish cleanly.
            if (Environment.TickCount64 - session.SingleFateZoneArrivedMs >= 12_000)
            {
                Status = $"Target FATE #{singleFateId} no longer active";
                Diag($"IPC RunSingleFate: FATE {singleFateId} not found in {zone.Name} after 12s; finishing cleanly.");
                session.CompletedByStopCondition = true;
                return GrindState.AllDone;
            }

            Status = $"Waiting for target FATE #{singleFateId}...";
            return GrindState.Idle;
        }

        // Only a Running CurrentFate means "fight it". A completed fate lingers non-Running for a
        // frame; routing that to Engaging (which returns instantly) would spin and freeze the game.
        if (PublicEvent.CurrentFate is { State: FateState.Running } current && abandonedFateId != current.Id)
        {
            // Collect FATE at 100%: hand in items while still Running, then wait for expiry rewards.
            if (current is { Rule: PublicEvent.FateRule.Collect, Progress: >= 100, Id: var cid })
            {
                if (!Svc.Condition[ConditionFlag.InCombat])
                {
                    var itemId = GetCollectItemId(current);
                    var hasItems = GetCollectItemCount(itemId) > 0;
                    if (hasItems)
                        return GrindState.CollectHandIn;

                    if (waitForExpiryFateId != cid)
                    {
                        waitForExpiryFateId = cid;
                        waitForExpiryStartedAtMs = Environment.TickCount64;
                    }
                    return GrindState.WaitingForExpiry;
                }
            }
            if (current.Progress >= 100)
                StartFollowUpWatch(current.Id);
            else if (followUpFateId == current.Id)
                followUpFateId = null;
            return GrindState.Engaging;
        }

        if (waitForExpiryFateId is not null)
            return GrindState.WaitingForExpiry;

        if (ShouldWaitForFollowUp())
            return GrindState.WaitingForFollowUp;

        if (returnToFateId is { } retId)
        {
            if (PublicEvent.GetFateById(retId) is { Progress: < 100 })
                return GrindState.BetweenFates;
            returnToFateId = null;
        }

        var player = Svc.Objects.LocalPlayer;
        if (player is null) return GrindState.Idle;

        // While following a FATE Together Leader, strictly follow the Leader's FATE (never pick a different FATE!).
        if (Plugin.Instance.Together.ShouldFollowLeader)
        {
            var followLeader = Plugin.Instance.Together.Leader;
            if (followLeader is { FateId: > 0 } && followLeader.TerritoryId == Svc.ClientState.TerritoryType
                && PublicEvent.GetFateById(followLeader.FateId) is not null)
            {
                return GrindState.BetweenFates;
            }
            Status = followLeader is null ? "Waiting for Leader..." : $"Waiting for {followLeader.PlayerName} to pick a FATE...";
            return GrindState.WaitingForFates;
        }

        if (FateScanner.PickNext(Plugin.Cfg, player.Position, sessionStuckFateIds, returnToFateId) is not null)
            return GrindState.BetweenFates;

        if (zoneIdleSinceMs == 0)
            zoneIdleSinceMs = Environment.TickCount64;

        var currentInstance = Svc.ClientState.Instance;
        if (currentInstance > 0 && Plugin.Cfg.NumberOfInstances > 1 && successiveInstanceChanges < Plugin.Cfg.NumberOfInstances)
        {
            if (Environment.TickCount64 - zoneIdleSinceMs >= 10000)
                return GrindState.ChangeInstance;
        }
        else
        {
            var canSwap = (Plugin.Cfg.SwapZonesWhenEmpty && zones.Count > 1) || Plugin.Cfg.EnableWorldRotation;
            if (canSwap && Environment.TickCount64 - zoneIdleSinceMs >= IdleWaitBeforeSwapMs)
                return GrindState.SwapZone;
        }

        return GrindState.WaitingForFates;
    }

    private enum ExitReason { Continue, Quit }

    private async Task GoToZone()
    {
        Status = $"Teleporting to {zone.Name}";
        Diag($"Off-zone (in {Svc.ClientState.TerritoryType}), teleporting to {zone.TerritoryId}");
        if (await TeleportToTerritory(zone.TerritoryId, zone.CentralLanding, "teleport-to-zone", TeleportWatchdogMs))
        {
            consecutiveZoneTeleportFailures = 0;
            session.UnreachableZoneIds.Remove(zone.TerritoryId);
            zoneIdleSinceMs = 0; // Reset idle timer for new zone!
            return;
        }
        if (CancelToken.IsCancellationRequested) return;

        consecutiveZoneTeleportFailures++;
        Warn($"Could not reach {zone.Name} (failure {consecutiveZoneTeleportFailures}); escalating to keep the run moving.");

        if (consecutiveZoneTeleportFailures >= WrongZoneSwapAfterFailures && zones.Count > 1)
        {
            session.UnreachableZoneIds.Add(zone.TerritoryId);
            Svc.Chat.PrintError($"[FateFrenzy] Could not teleport to {zone.Name} (aetherytes attuned?); skipping it for the rest of this run.");
            if (await AdvanceZone())
            {
                consecutiveZoneTeleportFailures = 0;
                return;
            }
        }

        ErrorIf(consecutiveZoneTeleportFailures >= WrongZoneFaultAfterFailures,
            $"Unable to reach {zone.Name} after {consecutiveZoneTeleportFailures} teleport attempts.");
    }

    private static string GetCurrentWorldName()
    {
        if (Svc.PlayerState != null && Svc.PlayerState.CurrentWorld.IsValid)
        {
            return Svc.PlayerState.CurrentWorld.Value.Name.ToString() ?? "";
        }
        if (Svc.Objects.LocalPlayer != null)
        {
            return Svc.Objects.LocalPlayer.CurrentWorld.Value.Name.ToString() ?? "";
        }
        return "";
    }

    private string? GetNextWorld()
    {
        if (!Plugin.Cfg.EnableWorldRotation || string.IsNullOrWhiteSpace(Plugin.Cfg.WorldRotationList))
            return null;

        var list = Plugin.Cfg.WorldRotationList.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Trim())
            .ToList();

        if (list.Count == 0) return null;

        var currentWorld = GetCurrentWorldName();
        if (string.IsNullOrWhiteSpace(currentWorld))
        {
            var idx = session.WorldRotationIndex % list.Count;
            session.WorldRotationIndex = (idx + 1) % list.Count;
            return list[idx];
        }

        var currentIdx = list.FindIndex(w => string.Equals(w, currentWorld, StringComparison.OrdinalIgnoreCase));
        if (currentIdx != -1)
        {
            var nextIdx = (currentIdx + 1) % list.Count;
            session.WorldRotationIndex = (nextIdx + 1) % list.Count;
            return list[nextIdx];
        }
        else
        {
            var nextIdx = session.WorldRotationIndex % list.Count;
            session.WorldRotationIndex = (nextIdx + 1) % list.Count;
            return list[nextIdx];
        }
    }

    private async Task<bool> AdvanceZone()
    {
        successiveInstanceChanges = 0;
        zoneIdleSinceMs = 0; // Reset idle timer for new zone/world context!

        if (zones.Count == 1 && Plugin.Cfg.EnableWorldRotation)
        {
            var nextWorld = GetNextWorld();
            if (nextWorld is not null)
            {
                var together = Plugin.Instance.Together;
                var broadcast = together.IsConnected && together.IsLeader;
                if (broadcast)
                {
                    together.PendingTargetWorld = nextWorld;
                    together.TriggerSyncNow();
                }

                try
                {
                    await LeavePartyBeforeWorldTravel("world-rotation");
                    Diag($"Single-zone: switching world to {nextWorld} via Lifestream");
                    Status = $"Switching world to {nextWorld}";
                    Chat.ExecuteCommand($"/li {nextWorld}");
                    await DelayMs(3000);

                    var start = Environment.TickCount64;
                    while (LifestreamIPC.IsBusy() && Environment.TickCount64 - start < 60000)
                    {
                        if (CancelToken.IsCancellationRequested) return false;
                        await DelayMs(1000);
                    }

                    while ((Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]) && Environment.TickCount64 - start < 60000)
                    {
                        if (CancelToken.IsCancellationRequested) return false;
                        await DelayMs(1000);
                    }
                    await DelayMs(2000);
                }
                finally
                {
                    if (broadcast)
                    {
                        together.PendingTargetWorld = "";
                        together.TriggerSyncNow();
                    }
                }
            }
            return true;
        }

        for (var step = 1; step < zones.Count; step++)
        {
            var candidateIndex = (zoneIndex + step) % zones.Count;
            if (session.UnreachableZoneIds.Contains(zones[candidateIndex].TerritoryId)) continue;
            if (IsRelicZoneComplete(zones[candidateIndex].TerritoryId)) continue;

            if (candidateIndex == 0 && Plugin.Cfg.EnableWorldRotation)
            {
                var nextWorld = GetNextWorld();
                if (nextWorld is not null)
                {
                    Diag($"Multi-zone wrap: switching world to {nextWorld} via Lifestream");
                    Status = $"Switching world to {nextWorld}";
                    Chat.ExecuteCommand($"/li {nextWorld}");
                    await DelayMs(3000);

                    var start = Environment.TickCount64;
                    while (LifestreamIPC.IsBusy() && Environment.TickCount64 - start < 60000)
                    {
                        if (CancelToken.IsCancellationRequested) return false;
                        await DelayMs(1000);
                    }

                    while ((Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]) && Environment.TickCount64 - start < 60000)
                    {
                        if (CancelToken.IsCancellationRequested) return false;
                        await DelayMs(1000);
                    }
                    await DelayMs(2000);
                }
            }

            zoneIndex = candidateIndex;
            sessionStuckFateIds.Clear();
            lastStuckFateId = null;
            consecutiveStuckRetries = 0;
            lastTeleportedFateId = null;
            return true;
        }
        return false;
    }

    private async Task TickIdleScan()
    {
        await EnsureConsumables();
        var swapPending = (Plugin.Cfg.SwapZonesWhenEmpty && zones.Count > 1) || Plugin.Cfg.EnableWorldRotation;
        var remainingSec = Math.Max(0L, IdleWaitBeforeSwapMs - (Environment.TickCount64 - zoneIdleSinceMs)) / 1000;
        Status = swapPending
            ? $"Waiting for FATEs in {zone.Name} (swapping in {remainingSec}s)"
            : $"Waiting for FATEs in {zone.Name}";
        await DelayMs(IdleScanIntervalMs);
    }

    private const int ConsumeItemWaitMs = 6_000;

    // Each item is bounded by a wall-clock deadline, so a use that never lands can't park the grind.
    private async Task EnsureConsumables()
    {
        if (Svc.Condition[ConditionFlag.InCombat]) return;
        if (IsPlayerKO()) return;

        await EnsureChocobo();

        var cfg = Plugin.Cfg;
        if (!cfg.AutoConsume || cfg.AutoConsumeItems.Count == 0) return;
        if (!FoodOps.AnyNeeded(cfg)) return;

        // Eating requires being grounded; dismount first if we're on a mount (e.g. Start pressed mounted).
        if (Svc.Condition[ConditionFlag.Mounted])
            await DismountViaOp("dismount-consume");
        if (Svc.Condition[ConditionFlag.Mounted] || Svc.Condition[ConditionFlag.InCombat]) return;

        var minSeconds = Math.Max(0, cfg.AutoConsumeMinMinutes) * 60f;
        foreach (var entry in cfg.AutoConsumeItems)
        {
            if (CancelToken.IsCancellationRequested) return;
            if (FoodOps.HasStatus(entry.StatusId, minSeconds)) continue;
            if (!FoodOps.IsAvailable(entry)) continue;

            Status = $"Consuming {entry.Name}";
            Diag($"Auto-consume: {entry.Name} (status {entry.StatusId} missing or under {cfg.AutoConsumeMinMinutes}m)");
            await WaitUntilTimed(() =>
            {
                if (FoodOps.HasStatus(entry.StatusId, minSeconds)) return true;
                if (Svc.Condition[ConditionFlag.InCombat]) return true; // combat started; re-apply later
                FoodOps.UseConsumable(entry);
                return false;
            }, ConsumeItemWaitMs, $"consume-{entry.ItemId}", checkFrames: 100);

            // Wait for the food cast to finish before moving on. Without this, PrepareForTeleport
            // can race the cast and get stuck waiting for Casting to clear, freezing teleports.
            if (!CancelToken.IsCancellationRequested)
                await WaitUntilTimed(
                    () => !Svc.Condition[ConditionFlag.Casting],
                    4_000, $"consume-cast-settle-{entry.ItemId}");
        }
    }

    private async Task TickFollowUpWait()
    {
        var remaining = Math.Max(0L, followUpWatchUntilMs - Environment.TickCount64);
        Status = $"Watching for follow-up FATE ({remaining / 1000 + 1}s)";
        await NextFrame(100);
    }

    // Walk to the collection NPC and deliver items when a Collect FATE hits 100%.
    private async Task DoCollectHandIn()
    {
        var fate = PublicEvent.CurrentFate;
        if (fate is null || fate.Rule != PublicEvent.FateRule.Collect)
            return;

        var fateId = fate.Id;
        await DoCollectHandInByCoordinate(fateId);

        // After hand-in, arm expiry watch so rewards settle before we move on.
        if (waitForExpiryFateId != fateId)
        {
            waitForExpiryFateId = fateId;
            waitForExpiryStartedAtMs = Environment.TickCount64;
        }
    }

    private bool NeedsExternalWorldOrInstanceSync()
    {
        if (!string.IsNullOrWhiteSpace(session.TargetWorldOverride))
        {
            var curWorld = GetCurrentWorldName();
            if (!string.IsNullOrEmpty(curWorld) && !curWorld.Equals(session.TargetWorldOverride, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        if (session.TargetInstanceOverride > 0
            && Svc.ClientState.TerritoryType == zone.TerritoryId
            && Svc.ClientState.Instance > 0
            && Svc.ClientState.Instance != (uint)session.TargetInstanceOverride)
        {
            return true;
        }

        return false;
    }

    private async Task DoExternalSync()
    {
        if (!string.IsNullOrWhiteSpace(session.TargetWorldOverride))
        {
            var curWorld = GetCurrentWorldName();
            if (!string.IsNullOrEmpty(curWorld) && !curWorld.Equals(session.TargetWorldOverride, StringComparison.OrdinalIgnoreCase))
            {
                var targetWorld = session.TargetWorldOverride;
                Status = $"Traveling to {targetWorld} (IPC)";
                Diag($"IPC ExternalSync: traveling to world {targetWorld} via Lifestream.");
                await LeavePartyBeforeWorldTravel("ipc-world-travel");
                await PrepareForTeleport("ipc-world-travel");
                if (CancelToken.IsCancellationRequested) return;

                Chat.ExecuteCommand($"/li {targetWorld}");
                await DelayMs(2500);

                var start = Environment.TickCount64;
                while (LifestreamIPC.IsBusy() && Environment.TickCount64 - start < 60_000 && !CancelToken.IsCancellationRequested)
                    await DelayMs(1000);
                while ((Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
                       && Environment.TickCount64 - start < 60_000 && !CancelToken.IsCancellationRequested)
                    await DelayMs(1000);

                await DelayMs(1500);
                session.SingleFateZoneArrivedMs = 0;
                return;
            }
        }

        if (session.TargetInstanceOverride > 0
            && Svc.ClientState.TerritoryType == zone.TerritoryId
            && Svc.ClientState.Instance > 0
            && Svc.ClientState.Instance != (uint)session.TargetInstanceOverride)
        {
            var targetInst = session.TargetInstanceOverride;
            Status = $"Switching to instance {targetInst} (IPC)";
            Diag($"IPC ExternalSync: switching to instance {targetInst} via /li {targetInst}.");
            await PrepareForTeleport("ipc-instance-change", dismountRequired: true);
            if (CancelToken.IsCancellationRequested) return;

            Chat.ExecuteCommand($"/li {targetInst}");
            await DelayMs(2000);

            var start = Environment.TickCount64;
            while ((LifestreamIPC.IsBusy() || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
                   && Environment.TickCount64 - start < 45_000 && !CancelToken.IsCancellationRequested)
                await DelayMs(500);

            await DelayMs(1500);
            session.SingleFateZoneArrivedMs = 0;
        }
    }

    private bool NeedsLeaderLocationSync(Core.Together.TogetherMemberSnapshot leader)
    {
        var curWorld = GetCurrentWorldName();
        var desiredWorld = !string.IsNullOrWhiteSpace(leader.TargetWorld) ? leader.TargetWorld : leader.CurrentWorld;
        if (!string.IsNullOrWhiteSpace(desiredWorld)
            && !string.IsNullOrWhiteSpace(curWorld)
            && !curWorld.Equals(desiredWorld, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (leader.TerritoryId != 0 && Svc.ClientState.TerritoryType != leader.TerritoryId)
        {
            var match = ZoneRegistry.Zones.FirstOrDefault(z => z.TerritoryId == leader.TerritoryId);
            if (match is not null)
            {
                ZoneStateReader.Refresh(match);
                if (match.Unlocked) return true;
            }
        }

        if (leader.InstanceNumber > 0 && Svc.ClientState.TerritoryType == leader.TerritoryId
            && Svc.ClientState.Instance > 0 && Svc.ClientState.Instance != leader.InstanceNumber)
        {
            return true;
        }

        return false;
    }

    private async Task DoFollowLeaderSync()
    {
        var leader = Plugin.Instance.Together.Leader;
        if (leader is null || !Plugin.Instance.Together.ShouldFollowLeader) return;

        // 1. World sync (uses TargetWorld as soon as Leader starts traveling so everyone arrives together!)
        var curWorld = GetCurrentWorldName();
        var desiredWorld = !string.IsNullOrWhiteSpace(leader.TargetWorld) ? leader.TargetWorld : leader.CurrentWorld;
        if (!string.IsNullOrWhiteSpace(desiredWorld)
            && !string.IsNullOrWhiteSpace(curWorld)
            && !curWorld.Equals(desiredWorld, StringComparison.OrdinalIgnoreCase))
        {
            Diag($"FATE Together: Leader is heading to/on {desiredWorld} (we are on {curWorld}); traveling now to arrive together.");
            await TravelToWorld(desiredWorld, "together-follow-world");
            return;
        }

        // 2. Zone sync
        if (leader.TerritoryId != 0 && Svc.ClientState.TerritoryType != leader.TerritoryId)
        {
            var match = ZoneRegistry.Zones.FirstOrDefault(z => z.TerritoryId == leader.TerritoryId);
            if (match is not null)
            {
                ZoneStateReader.Refresh(match);
                if (match.Unlocked)
                {
                    togetherOverrideZone = match;
                    Status = $"Following Leader to {match.Name}";
                    Diag($"FATE Together: teleporting to Leader's zone {match.Name} ({match.TerritoryId}).");
                    await TeleportToTerritory(match.TerritoryId, match.CentralLanding, "together-follow-zone", TeleportWatchdogMs);
                    return;
                }
                else
                {
                    Svc.Chat.PrintError($"[FateFrenzy] FATE Together: Leader moved to {match.Name}, which is locked on your character!");
                    await DelayMs(3000);
                    return;
                }
            }
        }

        // 3. Instance sync (keeps party intact — same world!)
        if (leader.InstanceNumber > 0 && Svc.ClientState.TerritoryType == leader.TerritoryId
            && Svc.ClientState.Instance > 0 && Svc.ClientState.Instance != leader.InstanceNumber)
        {
            Status = $"Following Leader to Instance {leader.InstanceNumber}";
            Diag($"FATE Together: switching from instance {Svc.ClientState.Instance} to Leader's instance {leader.InstanceNumber}.");
            await PrepareForTeleport("together-instance");
            Chat.ExecuteCommand($"/li {leader.InstanceNumber}");
            await DelayMs(2500);

            var deadline = Environment.TickCount64 + 45_000;
            while (LifestreamIPC.IsBusy() && Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
                await DelayMs(500);
        }
    }

    private async Task TickExpiryWait()
    {
        Status = "Waiting for Collect rewards";
        await NextFrame(60);
    }

    private bool IsRelicZoneComplete(uint territoryId)
    {
        if (!Plugin.Cfg.RelicModeEnabled) return false;
        return RelicItemResolver.IsComplete(territoryId);
    }

    private bool AreAllRelicZonesComplete()
    {
        if (!Plugin.Cfg.RelicModeEnabled) return false;
        var hasRelicZone = false;
        foreach (var z in zones)
        {
            if (RelicItemResolver.TerritoryToItemName.ContainsKey(z.TerritoryId))
            {
                hasRelicZone = true;
                if (!RelicItemResolver.IsComplete(z.TerritoryId))
                    return false;
            }
        }
        return hasRelicZone;
    }
}
