using System;
using System.Collections.Generic;
using System.Linq;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace FateFrenzy.Core.Zones;

public readonly record struct ZoneSharedFateProgress(
    uint TerritoryId,
    uint AchievementId,
    byte CurrentRank,
    byte MaxRank,
    uint TotalCompleted,
    uint TotalRequired,
    bool IsLoaded,
    bool HasExactCount)
{
    public bool IsMaxed => IsLoaded && ((MaxRank > 0 && CurrentRank >= MaxRank) || TotalCompleted >= TotalRequired);

    public string ShortBadge
    {
        get
        {
            if (!IsLoaded) return "";
            if (IsMaxed) return "MAX";
            return HasExactCount
                ? $"R{CurrentRank} {TotalCompleted}/{TotalRequired}"
                : $"R{CurrentRank}";
        }
    }

    public string TooltipText
    {
        get
        {
            if (!IsLoaded) return "Shared FATE progress loading...";
            if (IsMaxed) return $"Shared FATE Rank {MaxRank}/{MaxRank} (MAXED — {TotalRequired}/{TotalRequired} FATEs)";
            if (!HasExactCount) return $"Shared FATE incomplete (Rank < {MaxRank}) — loading exact FATE count...";
            var remaining = TotalRequired > TotalCompleted ? TotalRequired - TotalCompleted : 0;
            return $"Shared FATE Rank {CurrentRank}/{MaxRank} — {TotalCompleted}/{TotalRequired} FATEs ({remaining} left for MAX)";
        }
    }
}

/// <summary>
/// Reads live Shared FATE progress (ShB / EW / DT) silently in the background via FFXIV's
/// Achievement system ("Free Market Friend: <Zone>" achievements, 66 FATEs each).
/// Never requires opening the Shared FATE window and never hangs on loading.
/// </summary>
internal static class SharedFateTracker
{
    private const uint RequiredFatesForMax = 66;

    // Exact verified TerritoryTypeId -> "Free Market Friend: <Zone>" Achievement RowId + MaxRank
    private static readonly Dictionary<uint, (uint AchievementId, byte MaxRank, ExpansionKind Expansion)> ZoneMap = new()
    {
        // Shadowbringers (Rank 1: 0-5, Rank 2: 6-65, Rank 3 MAX: 66)
        [813]  = (2343, 3, ExpansionKind.ShB), // Lakeland
        [814]  = (2344, 3, ExpansionKind.ShB), // Kholusia
        [815]  = (2345, 3, ExpansionKind.ShB), // Amh Araeng
        [816]  = (2346, 3, ExpansionKind.ShB), // Il Mheg
        [817]  = (2347, 3, ExpansionKind.ShB), // The Rak'tika Greatwood
        [818]  = (2348, 3, ExpansionKind.ShB), // The Tempest

        // Endwalker (Rank 1: 0-5, Rank 2: 6-65, Rank 3 MAX: 66)
        [956]  = (3022, 3, ExpansionKind.EW),  // Labyrinthos
        [957]  = (3023, 3, ExpansionKind.EW),  // Thavnair
        [958]  = (3024, 3, ExpansionKind.EW),  // Garlemald
        [959]  = (3025, 3, ExpansionKind.EW),  // Mare Lamentorum
        [960]  = (3027, 3, ExpansionKind.EW),  // Ultima Thule
        [961]  = (3026, 3, ExpansionKind.EW),  // Elpis

        // Dawntrail (Rank 1: 0-5, Rank 2: 6-25, Rank 3: 26-65, Rank 4 MAX: 66)
        [1187] = (3559, 4, ExpansionKind.DT),  // Urqopacha
        [1188] = (3560, 4, ExpansionKind.DT),  // Kozama'uka
        [1189] = (3561, 4, ExpansionKind.DT),  // Yak T'el
        [1190] = (3562, 4, ExpansionKind.DT),  // Shaaloani
        [1191] = (3563, 4, ExpansionKind.DT),  // Heritage Found
        [1192] = (3564, 4, ExpansionKind.DT),  // Living Memory
    };

    public static readonly uint[] ShbTerritories = [813, 814, 815, 816, 817, 818];
    public static readonly uint[] EwTerritories  = [956, 957, 958, 959, 960, 961];
    public static readonly uint[] DtTerritories  = [1187, 1188, 1189, 1190, 1191, 1192];

    private static readonly Dictionary<uint, ZoneSharedFateProgress> Cache = new();
    private static readonly Queue<uint> ProgressQueue = new();
    private static readonly HashSet<uint> QueuedSet = new();

    private static long lastBitmapRequestMs;
    private static long lastProgressRequestMs;
    private static long lastBitmapSyncMs;
    private static uint activeProgressTerritory;
    private static uint activeProgressAchievementId;
    private static bool forceRefreshPending;

    private const long BitmapRequestCooldownMs = 3000;
    private const long BitmapSyncIntervalMs = 500;
    private const long ProgressRequestSpacingMs = 280;
    private const long ProgressTimeoutMs = 2500;

    public static bool IsSharedFateZone(uint territoryId) => ZoneMap.ContainsKey(territoryId);

    public static bool HasAnyExpansionSelected(Configuration cfg) =>
        cfg.SharedFateIncludeShB || cfg.SharedFateIncludeEW || cfg.SharedFateIncludeDT;

    public static IReadOnlyList<uint> GetTerritoriesForSelectedExpansions(Configuration cfg)
    {
        var result = new List<uint>(18);
        if (cfg.SharedFateIncludeDT)  result.AddRange(DtTerritories);
        if (cfg.SharedFateIncludeEW)  result.AddRange(EwTerritories);
        if (cfg.SharedFateIncludeShB) result.AddRange(ShbTerritories);
        return result;
    }

    public static void RequestRefreshSoon(uint? prioritizeTerritory = null)
    {
        forceRefreshPending = true;
        if (prioritizeTerritory is { } tid && ZoneMap.ContainsKey(tid))
        {
            EnqueueProgressQuery(tid);
        }
    }

    public static void ClearCache()
    {
        Cache.Clear();
        ProgressQueue.Clear();
        QueuedSet.Clear();
        lastBitmapRequestMs = 0;
        lastProgressRequestMs = 0;
        lastBitmapSyncMs = 0;
        activeProgressTerritory = 0;
        activeProgressAchievementId = 0;
        forceRefreshPending = false;
    }

    public static unsafe void EnsureRefreshed(bool force = false)
    {
        if (!Svc.ClientState.IsLoggedIn) return;

        var ach = Achievement.Instance();
        if (ach == null) return;

        var now = Environment.TickCount64;
        if (force)
        {
            forceRefreshPending = true;
            ProgressQueue.Clear();
            QueuedSet.Clear();
            activeProgressTerritory = 0;
            activeProgressAchievementId = 0;
        }

        // Step 1: Ensure the main CompletedAchievements bitmap is loaded from the server.
        if (!ach->IsLoaded())
        {
            if (now - lastBitmapRequestMs >= BitmapRequestCooldownMs)
            {
                try
                {
                    ach->RequestCompletedAchievements();
                    lastBitmapRequestMs = now;
                }
                catch { }
            }
            return;
        }

        // Step 2: Sync instant MAX / incomplete status for all 18 zones from the completion bitmap.
        if (forceRefreshPending || Cache.Count < ZoneMap.Count || now - lastBitmapSyncMs >= BitmapSyncIntervalMs)
        {
            lastBitmapSyncMs = now;
            foreach (var (territoryId, meta) in ZoneMap)
            {
                var completed = ach->IsComplete((int)meta.AchievementId);
                if (completed)
                {
                    Cache[territoryId] = new ZoneSharedFateProgress(
                        territoryId,
                        meta.AchievementId,
                        meta.MaxRank,
                        meta.MaxRank,
                        RequiredFatesForMax,
                        RequiredFatesForMax,
                        IsLoaded: true,
                        HasExactCount: true);
                }
                else
                {
                    if (!Cache.TryGetValue(territoryId, out var existing) || !existing.IsLoaded || existing.IsMaxed)
                    {
                        Cache[territoryId] = new ZoneSharedFateProgress(
                            territoryId,
                            meta.AchievementId,
                            1,
                            meta.MaxRank,
                            0,
                            RequiredFatesForMax,
                            IsLoaded: true,
                            HasExactCount: false);
                        EnqueueProgressQuery(territoryId);
                    }
                    else if (forceRefreshPending)
                    {
                        EnqueueProgressQuery(territoryId);
                    }
                }
            }
            forceRefreshPending = false;
        }

        // Step 3: Check if an in-flight RequestAchievementProgress response has arrived.
        if (activeProgressTerritory != 0)
        {
            if (ach->ProgressRequestState == Achievement.AchievementState.Loaded
                && ach->ProgressAchievementId == activeProgressAchievementId)
            {
                if (ZoneMap.TryGetValue(activeProgressTerritory, out var meta))
                {
                    var current = ach->ProgressCurrent;
                    var max = ach->ProgressMax > 0 ? ach->ProgressMax : RequiredFatesForMax;
                    var rank = ComputeRank(current, meta.MaxRank);
                    Cache[activeProgressTerritory] = new ZoneSharedFateProgress(
                        activeProgressTerritory,
                        meta.AchievementId,
                        rank,
                        meta.MaxRank,
                        current,
                        max,
                        IsLoaded: true,
                        HasExactCount: true);
                }
                activeProgressTerritory = 0;
                activeProgressAchievementId = 0;
            }
            else if (now - lastProgressRequestMs >= ProgressTimeoutMs)
            {
                // Timed out — don't block the queue
                activeProgressTerritory = 0;
                activeProgressAchievementId = 0;
            }
            else
            {
                return;
            }
        }

        // Step 4: Dispatch the next exact-count query for an incomplete zone.
        if (ProgressQueue.Count > 0 && now - lastProgressRequestMs >= ProgressRequestSpacingMs)
        {
            var nextTid = ProgressQueue.Dequeue();
            QueuedSet.Remove(nextTid);

            if (ZoneMap.TryGetValue(nextTid, out var meta) && !ach->IsComplete((int)meta.AchievementId))
            {
                try
                {
                    ach->RequestAchievementProgress(meta.AchievementId);
                    activeProgressTerritory = nextTid;
                    activeProgressAchievementId = meta.AchievementId;
                    lastProgressRequestMs = now;
                }
                catch
                {
                    activeProgressTerritory = 0;
                    activeProgressAchievementId = 0;
                }
            }
        }
    }

    private static void EnqueueProgressQuery(uint territoryId)
    {
        if (QueuedSet.Add(territoryId))
            ProgressQueue.Enqueue(territoryId);
    }

    private static byte ComputeRank(uint completedFates, byte maxRank)
    {
        if (completedFates >= RequiredFatesForMax) return maxRank;
        if (maxRank == 4)
        {
            // Dawntrail: R1 (0-5), R2 (6-25), R3 (26-65), R4 (66)
            if (completedFates >= 26) return 3;
            if (completedFates >= 6) return 2;
            return 1;
        }
        // ShB / EW: R1 (0-5), R2 (6-65), R3 (66)
        return completedFates >= 6 ? (byte)2 : (byte)1;
    }

    public static bool TryGetProgress(uint territoryId, out ZoneSharedFateProgress progress)
    {
        if (Cache.TryGetValue(territoryId, out progress))
            return true;

        progress = new ZoneSharedFateProgress(territoryId, 0, 0, 0, 0, RequiredFatesForMax, IsLoaded: false, HasExactCount: false);
        return false;
    }

    public static bool IsZoneComplete(uint territoryId)
        => TryGetProgress(territoryId, out var p) && p.IsMaxed;

    public static bool AreAllSelectedZonesComplete(Configuration cfg, IReadOnlyList<ZoneInfo> activeZones)
    {
        var tracked = activeZones.Where(z => IsSharedFateZone(z.TerritoryId)).ToList();
        if (tracked.Count == 0) return false;

        var loadedAny = false;
        foreach (var z in tracked)
        {
            if (!TryGetProgress(z.TerritoryId, out var p) || !p.IsLoaded)
                return false;
            loadedAny = true;
            if (!p.IsMaxed)
                return false;
        }
        return loadedAny;
    }

    public static (int Maxed, int Total, int Loaded) GetSelectedSummary(Configuration cfg)
    {
        var ids = GetTerritoriesForSelectedExpansions(cfg);
        var maxed = 0;
        var loaded = 0;
        foreach (var id in ids)
        {
            if (TryGetProgress(id, out var p) && p.IsLoaded)
            {
                loaded++;
                if (p.IsMaxed) maxed++;
            }
        }
        return (maxed, ids.Count, loaded);
    }

    /// <summary>
    /// Populates cfg.SelectedZones with all unlocked, non-maxed Shared FATE zones from the
    /// user's chosen expansion(s) (1, 2, or all 3 of ShB / EW / DT).
    /// </summary>
    public static int SyncSelectedZones(Configuration cfg)
    {
        EnsureRefreshed();

        var byId = ZoneRegistry.Zones.ToDictionary(z => z.TerritoryId);
        var wanted = GetTerritoriesForSelectedExpansions(cfg);

        cfg.SelectedZones.Clear();
        foreach (var id in wanted)
        {
            if (!byId.TryGetValue(id, out var info)) continue;
            ZoneStateReader.Refresh(info);
            if (!info.Unlocked) continue;
            if (IsZoneComplete(id)) continue;
            cfg.SelectedZones.Add(id);
        }

        cfg.SaveDebounced();
        return cfg.SelectedZones.Count;
    }
}
