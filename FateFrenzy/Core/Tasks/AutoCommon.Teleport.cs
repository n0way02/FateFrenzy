using FateFrenzy.Core.Game.Fates;
using FateFrenzy.Core.Ipc;
using FateFrenzy.Core.Zones;
using clib.TaskSystem;
using Dalamud.Game.ClientState.Conditions;
using ECommons;
using ECommons.Automation;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ECommons.DalamudServices;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using System;
using System.Numerics;
using System.Threading.Tasks;

namespace FateFrenzy.Core.Tasks;

public abstract partial class AutoCommon
{
    private const int TeleportCombatClearMs = 30_000;
    private const int DismountForTeleportMs = 30_000;
    private const int UnstickMoveMs = 20_000;
    private const int ZoneLoadSettleMs = 5_000;
    private const int ReturnHomePollMs = 250;
    private const int TeleportRetryBackoffMs = 2_000;

    // Compact condition snapshot for diagnostics — surfaces exactly which state blocks a teleport cast.
    internal static string ConditionTag()
    {
        var c = Svc.Condition;
        var tags = new List<string>(6);
        if (c[ConditionFlag.InCombat]) tags.Add("combat");
        if (c[ConditionFlag.Casting] || c[ConditionFlag.Casting87]) tags.Add("cast");
        if (c[ConditionFlag.Mounted] || c[ConditionFlag.RidingPillion]) tags.Add("mount");
        if (c[ConditionFlag.InFlight]) tags.Add("flight");
        if (c[ConditionFlag.Diving]) tags.Add("dive");
        if (c[ConditionFlag.Swimming]) tags.Add("swim");
        if (c[ConditionFlag.Jumping] || c[ConditionFlag.Jumping61]) tags.Add("jump");
        if (c[ConditionFlag.BeingMoved]) tags.Add("moved");
        if (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51]) tags.Add("zoning");
        if (c[ConditionFlag.Occupied33] || c[ConditionFlag.Occupied38] || c[ConditionFlag.Occupied39]) tags.Add("occupied");
        return tags.Count == 0 ? "grounded" : string.Join(",", tags);
    }

    // Teleport can be cast while mounted or flying in mid-air! Only diving or swimming actually
    // prevents casting Teleport in FFXIV, so we only need to relocate to dry ground from water.
    private static bool IsInWater()
        => Svc.Condition[ConditionFlag.Diving]
        || Svc.Condition[ConditionFlag.Swimming];

    // Hook overridden by AutoFate to arm/disarm the configured combat rotation plugin when clearing
    // stray aggro mobs that would otherwise block teleporting.
    protected virtual void SetAggroCombatActive(bool active) { }

    // Pre-teleport gate for every teleport entry path:
    // (1) stop any lingering vnav movement so the character is stationary (moving cancels Teleport);
    // (2) if InCombat, target & kill the aggroing mob(s) instead of sitting idle taking hits;
    // (3) wait for any active cast/zoning/Lifestream transition to finish;
    // (4) only relocate to ground if in water (Diving/Swimming) — NEVER land or dismount from flight!
    internal async Task PrepareForTeleport(string scope, bool dismountRequired = false)
    {
        NavmeshIPC.Instance.Stop();

        if (Svc.Condition[ConditionFlag.InCombat])
            await ClearAggroMobsBeforeTeleport(scope);
        if (CancelToken.IsCancellationRequested) return;

        if (Svc.Condition[ConditionFlag.Casting]
            || Svc.Condition[ConditionFlag.Casting87]
            || Svc.Condition[ConditionFlag.BetweenAreas]
            || Svc.Condition[ConditionFlag.BetweenAreas51]
            || LifestreamIPC.IsBusy())
        {
            Status = "Waiting for cast/teleport to clear";
            Diag($"{scope}: casting/zoning ({ConditionTag()}), waiting up to {TeleportCombatClearMs / 1000}s for a castable window");
            await WaitUntilTimed(
                () => !Svc.Condition[ConditionFlag.Casting]
                   && !Svc.Condition[ConditionFlag.Casting87]
                   && !Svc.Condition[ConditionFlag.BetweenAreas]
                   && !Svc.Condition[ConditionFlag.BetweenAreas51]
                   && !LifestreamIPC.IsBusy(),
                TeleportCombatClearMs, $"{scope}-wait-teleportable");
        }
        if (CancelToken.IsCancellationRequested) return;

        if (IsInWater()) await GroundForTeleport(scope);
        if (CancelToken.IsCancellationRequested) return;

        if (dismountRequired)
        {
            if (Svc.Condition[ConditionFlag.InFlight]) await GroundForTeleport(scope);
            if (CancelToken.IsCancellationRequested) return;
            if (Svc.Condition[ConditionFlag.Mounted])
            {
                Diag($"{scope}: dismounting before fallback teleport ({ConditionTag()})");
                await RunCancellable(new MoveOp(o => o.DismountNow()), DismountForTeleportMs, $"{scope}-dismount");
            }
        }
        else
        {
            // Brief settle so any momentum from flight/movement stops before casting Teleport mid-air.
            await DelayMs(300);
        }
    }

    // If a stray overworld mob aggroed the player before a teleport, target it and arm combat
    // so the bot kills it cleanly instead of standing still getting hit for 30s.
    private async Task ClearAggroMobsBeforeTeleport(string scope)
    {
        Status = "Clearing aggro mob before teleport";
        Diag($"{scope}: InCombat ({ConditionTag()}) before teleport; engaging aggroing mob(s)");

        if (Svc.Condition[ConditionFlag.Mounted])
        {
            await RunCancellable(new MoveOp(o => o.DismountNow()), DismountForTeleportMs, $"{scope}-aggro-dismount");
            if (CancelToken.IsCancellationRequested) return;
        }

        var armed = false;
        try
        {
            var deadline = Environment.TickCount64 + TeleportCombatClearMs;
            while (Svc.Condition[ConditionFlag.InCombat]
                   && Environment.TickCount64 < deadline
                   && !CancelToken.IsCancellationRequested)
            {
                var mob = FindNearestAggroMob();
                if (mob is not null)
                {
                    if (Svc.Targets.Target?.GameObjectId != mob.GameObjectId)
                        Svc.Targets.Target = mob;

                    if (!armed)
                    {
                        SetAggroCombatActive(true);
                        armed = true;
                    }
                }
                await DelayMs(250);
            }
        }
        finally
        {
            if (armed) SetAggroCombatActive(false);
        }
    }

    private static IBattleNpc? FindNearestAggroMob()
    {
        var player = Svc.Objects.LocalPlayer;
        if (player is null) return null;

        var playerId = player.GameObjectId;
        var playerPos = player.Position;
        IBattleNpc? bestTargetingMe = null;
        var bestTargetingMeDistSq = float.MaxValue;
        IBattleNpc? bestNearbyHostile = null;
        var bestNearbyDistSq = 25f * 25f;

        foreach (var obj in Svc.Objects)
        {
            if (obj is not IBattleNpc npc) continue;
            if (!FateMobScanner.IsHostileBattleNpc(npc)) continue;

            var distSq = Vector3.DistanceSquared(playerPos, npc.Position);
            if (npc.TargetObjectId == playerId)
            {
                if (distSq < bestTargetingMeDistSq)
                {
                    bestTargetingMeDistSq = distSq;
                    bestTargetingMe = npc;
                }
            }
            else if ((npc.StatusFlags & StatusFlags.InCombat) != 0 && distSq < bestNearbyDistSq)
            {
                bestNearbyDistSq = distSq;
                bestNearbyHostile = npc;
            }
        }

        return bestTargetingMe ?? bestNearbyHostile;
    }

    // Tracks whether the most recent direct Telepo->Teleport() call was rejected immediately by the client
    // (the signature of FFXIV's stuck "Another teleport is already underway." state).
    private bool lastDirectTeleportRejected;

    // Casts native FFXIV Telepo->Teleport directly (works while flying in mid-air or mounted!).
    // Returns true if the teleport completed cleanly; returns false so callers can fall back if needed.
    internal async Task<bool> TryDirectAetheryteTeleport(uint targetTerritoryId, uint aetheryteId, Vector3 aetherytePos, string scope, bool allowSameZone)
    {
        lastDirectTeleportRejected = false;
        if (aetheryteId == 0) return false;
        var startTerr = Svc.ClientState.TerritoryType;
        if (!allowSameZone && startTerr == targetTerritoryId) return true;

        var beforePos = Svc.Objects.LocalPlayer?.Position;
        NavmeshIPC.Instance.Stop();

        // If a leftover Aetheryte Ticket SelectYesno dialog is already open, handle it first so it doesn't block Telepo.
        if (IsAetheryteTicketYesnoOpen())
        {
            Diag($"{scope}: lingering Aetheryte Ticket SelectYesno detected before teleport; confirming.");
            TryConfirmReturnYesno();
            await DelayMs(600);
        }

        // Telepo->Teleport() still returns true even when FFXIV prints "Another teleport is already underway."
        // Listen briefly to chat during the cast-start window so we detect that error immediately and never
        // pile a duplicate clib fallback teleport on top of it.
        var sawAlreadyUnderway = false;
        void OnTeleportChat(Dalamud.Game.Chat.IHandleableChatMessage chat)
        {
            var text = chat.Message.TextValue;
            if (string.IsNullOrEmpty(text)) return;
            if (text.Contains("already underway", StringComparison.OrdinalIgnoreCase)
                || text.Contains("déjà en cours", StringComparison.OrdinalIgnoreCase)
                || text.Contains("wird bereits ausgeführt", StringComparison.OrdinalIgnoreCase)
                || text.Contains("テレポを実行中", StringComparison.Ordinal))
            {
                sawAlreadyUnderway = true;
            }
        }

        Svc.Chat.ChatMessage += OnTeleportChat;
        try
        {
            var issued = CastDirectTeleport(aetheryteId);
            if (!issued)
            {
                lastDirectTeleportRejected = true;
                Diag($"{scope}: direct Telepo({aetheryteId}) returned false ({ConditionTag()}) — teleport likely already underway");
                return false;
            }

            Diag($"{scope}: cast direct mid-air Teleport to aetheryte #{aetheryteId} ({ConditionTag()})");

            // Wait up to 3.5s for cast or zoning to begin. If an Aetheryte Ticket confirmation dialog pops up,
            // give user addons (e.g. YesAlready) 1s to handle it, then confirm automatically so Telepo never jams.
            var castWaitEnd = Environment.TickCount64 + 3_500;
            var ticketSeenAt = 0L;
            var started = false;
            while (Environment.TickCount64 < castWaitEnd && !CancelToken.IsCancellationRequested)
            {
                if (sawAlreadyUnderway)
                {
                    lastDirectTeleportRejected = true;
                    Diag($"{scope}: detected 'Another teleport is already underway' in chat ({ConditionTag()})");
                    return false;
                }

                if (Svc.Condition[ConditionFlag.Casting]
                    || Svc.Condition[ConditionFlag.Casting87]
                    || Svc.Condition[ConditionFlag.BetweenAreas]
                    || Svc.Condition[ConditionFlag.BetweenAreas51]
                    || (!allowSameZone && Svc.ClientState.TerritoryType == targetTerritoryId))
                {
                    started = true;
                    break;
                }

                if (IsAetheryteTicketYesnoOpen())
                {
                    if (ticketSeenAt == 0)
                    {
                        ticketSeenAt = Environment.TickCount64;
                    }
                    else if (Environment.TickCount64 - ticketSeenAt >= 1_000)
                    {
                        Diag($"{scope}: confirming Aetheryte Ticket SelectYesno prompt.");
                        TryConfirmReturnYesno();
                        ticketSeenAt = Environment.TickCount64 + 2_000;
                        castWaitEnd = Environment.TickCount64 + 3_500;
                    }
                }

                await DelayMs(100);
            }

            if (!started)
            {
                Diag($"{scope}: direct Telepo({aetheryteId}) did not begin casting ({ConditionTag()})");
                return false;
            }
        }
        finally
        {
            Svc.Chat.ChatMessage -= OnTeleportChat;
        }

        // Phase 1: Wait for the teleport cast bar itself to finish (or zoning to begin).
        var castDoneDeadline = Environment.TickCount64 + 15_000;
        while (Environment.TickCount64 < castDoneDeadline && !CancelToken.IsCancellationRequested)
        {
            if (!Svc.Condition[ConditionFlag.Casting] && !Svc.Condition[ConditionFlag.Casting87])
                break;
            await DelayMs(150);
        }

        // Phase 2: Post-cast gap! After Casting clears, FFXIV plays the white flash / consumes Aetheryte Ticket
        // and waits for the server zone-change packet (~1-3s) BEFORE BetweenAreas turns true. Waiting up to 6s
        // here prevents returning false prematurely and firing a duplicate clib teleport mid-transition!
        var transitionStartDeadline = Environment.TickCount64 + 6_000;
        while (Environment.TickCount64 < transitionStartDeadline && !CancelToken.IsCancellationRequested)
        {
            if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
                break;
            if (!allowSameZone && Svc.ClientState.TerritoryType == targetTerritoryId)
                break;
            if (allowSameZone && Svc.Objects.LocalPlayer is { } lp)
            {
                if (Vector3.Distance(lp.Position, aetherytePos) <= 40f
                    || (beforePos is not null && Vector3.Distance(lp.Position, beforePos.Value) >= 25f))
                    break;
            }
            await DelayMs(150);
        }

        // Phase 3: Wait for the area transition (loading screen) to finish completely.
        var zoneDoneDeadline = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < zoneDoneDeadline && !CancelToken.IsCancellationRequested)
        {
            if (!Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51])
                break;
            await DelayMs(200);
        }

        await DelayMs(800);

        if (!allowSameZone)
            return Svc.ClientState.TerritoryType == targetTerritoryId;

        var afterPos = Svc.Objects.LocalPlayer?.Position;
        if (afterPos is null) return false;
        var nearCrystal = Vector3.Distance(afterPos.Value, aetherytePos) <= 40f;
        var movedFar = beforePos is not null && Vector3.Distance(beforePos.Value, afterPos.Value) >= 25f;
        return nearCrystal || movedFar;
    }

    private static unsafe bool CastDirectTeleport(uint aetheryteId)
    {
        var telepo = Telepo.Instance();
        if (telepo is null) return false;
        telepo->UpdateAetheryteList();
        return telepo->Teleport(aetheryteId, 0);
    }

    // Walk (clib will fly/swim) to the nearest standable mesh point so a teleport can cast. Surfaces from
    // water and lands from flight; allowTeleportIfFaster:false keeps it from re-entering the broken teleport.
    private async Task GroundForTeleport(string scope)
    {
        var here = Svc.Objects.LocalPlayer?.Position;
        if (here is not { } pos) return;

        var safe = NavmeshIPC.Instance.NearestPointReachable(pos, 30f, 30f);
        if (safe is not { } dest)
        {
            Warn($"{scope}: off solid ground ({ConditionTag()}) with no reachable mesh point to relocate to; teleport may fail");
            return;
        }
        if (Vector3.Distance(pos, dest) < 2f) return;

        Status = "Returning to solid ground before teleport";
        Diag($"{scope}: off solid ground ({ConditionTag()}); relocating ~{Vector3.Distance(pos, dest):F0}m to a reachable point before teleport");
        var territory = Svc.ClientState.TerritoryType;
        var move = new MoveOp(o => o.Move(territory, dest, MovementConfig.Everything.WithTolerance(3f),
            allowTeleportIfFaster: false, stopCondition: null, allowAethernetWithinTerritory: false));
        await RunCancellable(move, UnstickMoveMs, $"{scope}-ground", StuckDetector.IdleStallAbort(StuckDetector.IdleStallTimeoutMs));
    }

    private const int  ReturnHomeWaitMs    = 30_000;
    private const int  ReturnHomeReissueMs = 3_000;
    private const uint ReturnGeneralActionId = 8; // "Return" — home-point teleport, a separate path from aetheryte Teleport.

    // Clears a stuck "another teleport is already underway" state, which silently blocks every new aetheryte
    // teleport (clib then spins on a cast that never starts). Return uses a different path that still fires,
    // and lands us in a city we can teleport out of. Returns true once we leave the starting territory.
    internal async Task<bool> TryReturnHome(string scope)
    {
        var startTerr = Svc.ClientState.TerritoryType;
        Diag($"{scope}: teleport not starting ({ConditionTag()}); casting Return to home aetheryte to clear a stuck teleport");
        Status = "Returning home to clear a stuck teleport";

        var deadline = Environment.TickCount64 + ReturnHomeWaitMs;
        var nextCastAt = 0L;
        var nextYesAt = 0L;
        var castAttempted = false;
        while (Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
        {
            if (Svc.ClientState.TerritoryType != startTerr)
            {
                await DelayMs(ZoneLoadSettleMs);
                return true;
            }

            if (castAttempted && IsReturnYesnoOpen())
            {
                if (Environment.TickCount64 >= nextYesAt)
                {
                    if (TryConfirmReturnYesno())
                    {
                        Diag($"{scope}: confirmed Return SelectYesno prompt");
                        nextYesAt = Environment.TickCount64 + 1_000;
                        nextCastAt = Environment.TickCount64 + ReturnHomeReissueMs;
                    }
                }
            }
            else if (Environment.TickCount64 >= nextCastAt
                && !Svc.Condition[ConditionFlag.Casting]
                && !Svc.Condition[ConditionFlag.Casting87]
                && !Svc.Condition[ConditionFlag.BetweenAreas]
                && !Svc.Condition[ConditionFlag.BetweenAreas51])
            {
                CastReturn();
                castAttempted = true;
                nextCastAt = Environment.TickCount64 + ReturnHomeReissueMs;
            }
            await DelayMs(ReturnHomePollMs);
        }
        if (Svc.ClientState.TerritoryType != startTerr) return true;
        Diag($"{scope}: Return home did not complete within {ReturnHomeWaitMs / 1000}s");
        return false;
    }

    private static unsafe void CastReturn()
    {
        var am = ActionManager.Instance();
        if (am is null) return;
        am->UseAction(ActionType.GeneralAction, ReturnGeneralActionId);
    }

    private static unsafe bool IsReturnYesnoOpen()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectYesno, out var addon)
        && GenericHelpers.IsAddonReady(addon);

    private static unsafe bool IsAetheryteTicketYesnoOpen()
    {
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectYesno, out var addon)) return false;
        if (!GenericHelpers.IsAddonReady(addon)) return false;
        var text = new AddonMaster.SelectYesno(addon).Text ?? string.Empty;
        return text.Contains("aetheryte ticket", StringComparison.OrdinalIgnoreCase)
            || text.Contains("billet de téléportation", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Ätheryten-Ticket", StringComparison.OrdinalIgnoreCase)
            || text.Contains("転送網利用券", StringComparison.Ordinal);
    }

    private static unsafe bool TryConfirmReturnYesno()
    {
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectYesno, out var addon)) return false;
        if (!GenericHelpers.IsAddonReady(addon)) return false;
        new AddonMaster.SelectYesno(addon).Yes();
        return true;
    }

    // Resilient cross-zone teleport. clib's TeleportTo can accept the teleport yet never start casting
    // (a brief post-FATE/combat teleport lock), then spin until a watchdog fires. IdleStallAbort catches
    // that in ~8s; we retry with a short backoff so the lock can clear, instead of failing the whole
    // operation on one slow timeout. Returns true once we are in the target territory.
    internal async Task<bool> TeleportToTerritory(uint territoryId, Vector3 dest, string label, int perAttemptTimeoutMs, int attempts = 4)
    {
        if (territoryId == 399)
        {
            if (Svc.ClientState.TerritoryType == 399) return true;

            Status = "Traveling to The Dravanian Hinterlands (/li prologue gate)";
            Diag($"Teleporting to The Dravanian Hinterlands (399) via '/li prologue gate'");
            await PrepareForTeleport($"{label}-hinterlands-gate");
            if (CancelToken.IsCancellationRequested) return false;

            Chat.ExecuteCommand("/li prologue gate");
            await DelayMs(1000);

            var start = Environment.TickCount64;
            while (Environment.TickCount64 - start < 90000 && !CancelToken.IsCancellationRequested)
            {
                if (Svc.ClientState.TerritoryType == 399 && !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51] && !LifestreamIPC.IsBusy())
                {
                    break;
                }
                await DelayMs(500);
            }
            await DelayMs(1500);
            return Svc.ClientState.TerritoryType == 399;
        }
        if (territoryId == 1252 || territoryId == 1346)
        {
            var crystals = ZoneAetherytes.InTerritory(territoryId);
            if (crystals.Length > 0)
            {
                var targetCrystal = crystals[0];
                Status = $"Teleporting to {targetCrystal.Name}";
                Diag($"Teleporting to local exploration zone {territoryId} via /li tp {targetCrystal.Name}");
                await PrepareForTeleport($"{label}-local-tp");
                if (CancelToken.IsCancellationRequested) return false;

                Chat.ExecuteCommand($"/li tp {targetCrystal.Name}");
                await DelayMs(1000);

                var start = Environment.TickCount64;
                while (Svc.Condition[ConditionFlag.Casting] && Environment.TickCount64 - start < 30000)
                {
                    if (CancelToken.IsCancellationRequested) return false;
                    await DelayMs(500);
                }

                while ((Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]) && Environment.TickCount64 - start < 90000)
                {
                    if (CancelToken.IsCancellationRequested) return false;
                    await DelayMs(500);
                }
                await DelayMs(1000);
                return Svc.ClientState.TerritoryType == territoryId;
            }
        }

        var returnedHome = false;
        for (var i = 1; i <= attempts && !CancelToken.IsCancellationRequested; i++)
        {
            if (Svc.ClientState.TerritoryType == territoryId) return true;

            // Attempt 1+: cast native Telepo directly (works while flying in mid-air, no landing/dismount!).
            var directRejected = false;
            if (ZoneAetherytes.TryFindNearest(territoryId, dest, out var directAetheryte) && directAetheryte.Id != 0)
            {
                await PrepareForTeleport($"{label}#{i}", dismountRequired: false);
                if (CancelToken.IsCancellationRequested) break;
                if (await TryDirectAetheryteTeleport(territoryId, directAetheryte.Id, directAetheryte.Position, $"{label}#{i}", allowSameZone: false))
                    return true;
                directRejected = lastDirectTeleportRejected;
            }

            // If FFXIV rejected Telepo->Teleport immediately ("Another teleport is already underway"),
            // don't pile a duplicate clib o.Teleport on top of it — wait briefly or clear via Return right away!
            if (directRejected)
            {
                if (!returnedHome)
                {
                    Diag($"{label}#{i}: direct Telepo was rejected; skipping duplicate clib teleport and clearing via Return home.");
                    returnedHome = true;
                    await TryReturnHome(label);
                    continue;
                }
                await DelayMs(TeleportRetryBackoffMs);
                continue;
            }

            // Fallback: clib Teleport (requires grounded/dismounted)
            await PrepareForTeleport($"{label}#{i}-clib", dismountRequired: true);
            if (CancelToken.IsCancellationRequested) break;
            var op = new MoveOp(o => o.Teleport(territoryId, dest, allowSameZoneTeleport: false));
            await RunCancellable(op, perAttemptTimeoutMs, $"{label}#{i}", StuckDetector.IdleStallAbort(StuckDetector.IdleStallTimeoutMs));
            if (Svc.ClientState.TerritoryType == territoryId) return true;
            if (op.Fault is not null) Diag($"{label}#{i} teleport faulted: {op.Fault.Message}");

            // After two stalled attempts the teleport is almost certainly blocked by one "already underway";
            // Return home (a separate path) clears it, and the next attempt teleports from the home city.
            if (!returnedHome && i >= 2)
            {
                returnedHome = true;
                await TryReturnHome(label);
            }
            else
            {
                await DelayMs(TeleportRetryBackoffMs);
            }
        }
        return Svc.ClientState.TerritoryType == territoryId;
    }

    internal async Task<bool> TeleportToLocalCrystal(uint territoryId, string crystalName, Vector3 crystalPosition)
    {
        var player = Svc.Objects.LocalPlayer;
        if (player is null) return false;

        await PrepareForTeleport($"local-teleport-{crystalName}");
        if (CancelToken.IsCancellationRequested) return false;

        var crystals = ZoneAetherytes.InTerritory(territoryId);
        var nearAnyCrystal = false;
        foreach (var c in crystals)
        {
            var playerPosFlat = new Vector3(player.Position.X, 0, player.Position.Z);
            var crystalPosFlat = new Vector3(c.Position.X, 0, c.Position.Z);
            if (Vector3.Distance(playerPosFlat, crystalPosFlat) <= 25f)
            {
                nearAnyCrystal = true;
                break;
            }
        }

        if (!nearAnyCrystal)
        {
            Diag($"Far from local crystals. Casting Return first...");
            NavmeshIPC.Instance.Stop();
            CastReturn();
            await DelayMs(1500);

            var returnStart = Environment.TickCount64;
            while (Svc.Condition[ConditionFlag.Casting] && Environment.TickCount64 - returnStart < 30000)
            {
                if (CancelToken.IsCancellationRequested) return false;
                await DelayMs(500);
            }

            while ((Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]) && Environment.TickCount64 - returnStart < 60000)
            {
                if (CancelToken.IsCancellationRequested) return false;
                await DelayMs(500);
            }
            await DelayMs(1000);
        }

        Diag($"Using Lifestream local aethernet command: /li {crystalName}");
        Chat.ExecuteCommand($"/li {crystalName}");
        await DelayMs(500);

        var start = Environment.TickCount64;
        while (LifestreamIPC.IsBusy() && Environment.TickCount64 - start < 45000)
        {
            if (CancelToken.IsCancellationRequested) return false;
            await DelayMs(500);
        }

        while ((Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]) && Environment.TickCount64 - start < 45000)
        {
            if (CancelToken.IsCancellationRequested) return false;
            await DelayMs(500);
        }

        await DelayMs(1000);
        return true;
    }
}
