using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using clib.Utils;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using ECommons;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using FateFrenzy.Core.Modes;
using FateFrenzy.Core.Tasks;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace FateFrenzy.Core.Together;

public sealed class TogetherMemberSnapshot
{
    public string MemberKey { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public string HomeWorld { get; set; } = "";
    public ushort HomeWorldId { get; set; }
    public string ContentId { get; set; } = "0";
    public string CurrentWorld { get; set; } = "";
    public string TargetWorld { get; set; } = "";
    public uint TerritoryId { get; set; }
    public string ZoneName { get; set; } = "";
    public int InstanceNumber { get; set; }
    public uint FateId { get; set; }
    public string FateName { get; set; } = "";
    public float FateX { get; set; }
    public float FateY { get; set; }
    public float FateZ { get; set; }
    public long ScheduledStartAtMs { get; set; }
    public string Phase { get; set; } = "Idle";
    public bool IsRunning { get; set; }
    public bool IsKO { get; set; }
    public bool InMaintenance { get; set; }
    public bool InParty { get; set; }
    public bool PreferLeader { get; set; }
    public bool IsLeader { get; set; }
    public bool IsOnline { get; set; }
    public uint HumanizeCityId { get; set; }
    public long HumanizeUntilTs { get; set; }
}

public sealed class TogetherPendingMember
{
    public string MemberKey { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public string HomeWorld { get; set; } = "";
}

/// <summary>
/// Manages FATE Together co-op rooms (2 to 8 players) via the FateFrenzy relay server (100% RAM).
/// Handles room creation/join/leave, leader election & failover, optional leader approval,
/// live World/Zone/Instance/FATE synchronization, and automatic party re-invite after world travel.
/// </summary>
internal sealed class FateTogetherService : IDisposable
{
    private const string BaseUrl = "https://n0wayplugins.discloud.app/api/together";
    private const int SyncIntervalMs = 1500;
    private const long InviteCooldownMs = 6_000;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly CancellationTokenSource cts = new();
    private readonly SemaphoreSlim wakeSync = new(0, 1);
    private readonly Task syncTask;
    private readonly object stateLock = new();
    private readonly Dictionary<string, long> lastInviteSentMs = new(StringComparer.OrdinalIgnoreCase);

    private string lastKnownPlayerName = "";
    private string lastKnownHomeWorld = "";
    private string lastKnownCurrentWorld = "";
    private ushort lastKnownHomeWorldId;
    private string lastKnownContentId = "0";
    private uint lastKnownTerritoryId;
    private string lastKnownZoneName = "";
    private uint lastKnownInstance;
    private int autoInviteInFlight;
    private long lastSyncErrorLogMs;
    private long lastAutoRejoinAttemptMs;

    private bool isConnected;
    private bool isPendingApproval;
    private bool isLeader;
    private bool isPermanent;
    private string activeRoomCode = "";
    private string statusMessage = "Not in a room";
    private TogetherMemberSnapshot? leader;
    private List<TogetherMemberSnapshot> members = [];
    private List<TogetherPendingMember> pendingMembers = [];

    // Runtime hints updated by AutoFate / AutoHumanize
    public uint CurrentTargetFateId { get; set; }
    public string CurrentTargetFateName { get; set; } = "";
    public Vector3 CurrentTargetFatePos { get; set; }
    public long ScheduledStartAtMs { get; set; }
    public string PendingTargetWorld { get; set; } = "";
    public long LastPartyTeleportAcceptedMs { get; set; }
    public uint ActiveHumanizeCityId { get; set; }
    public long ActiveHumanizeUntilTs { get; set; }

    public void TriggerSyncNow()
    {
        try { if (wakeSync.CurrentCount == 0) wakeSync.Release(); } catch { }
    }

    public bool IsConnected { get { lock (stateLock) return isConnected; } }
    public bool IsPendingApproval { get { lock (stateLock) return isPendingApproval; } }
    public bool IsLeader { get { lock (stateLock) return isLeader; } }
    public bool IsPermanent { get { lock (stateLock) return isPermanent; } }
    public string ActiveRoomCode { get { lock (stateLock) return activeRoomCode; } }
    public string StatusMessage { get { lock (stateLock) return statusMessage; } }
    public TogetherMemberSnapshot? Leader { get { lock (stateLock) return leader; } }
    public IReadOnlyList<TogetherMemberSnapshot> Members { get { lock (stateLock) return members.ToArray(); } }
    public IReadOnlyList<TogetherPendingMember> PendingMembers { get { lock (stateLock) return pendingMembers.ToArray(); } }

    public bool ShouldFollowLeader
    {
        get
        {
            var followMode = Plugin.Cfg.ActiveMode.Id == FollowLeaderMode.ModeId;
            if (!Plugin.Cfg.TogetherEnabled && !followMode) return false;
            lock (stateLock)
                return isConnected && !isLeader && leader is { IsOnline: true, IsRunning: true, InMaintenance: false };
        }
    }

    public bool HasActiveFollowersOnZone(uint territoryId)
    {
        lock (stateLock)
        {
            if (!isConnected || !isLeader) return false;
            return members.Any(m => !m.IsLeader && m.IsOnline && m.IsRunning && !m.InMaintenance && m.TerritoryId == territoryId);
        }
    }

    public FateTogetherService()
    {
        EnsureMemberToken();
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, AfgConstants.AddonNames.SelectYesno, OnPartyTeleportOffer);
        syncTask = Task.Run(() => SyncLoopAsync(cts.Token));
    }

    public void Dispose()
    {
        Svc.AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, AfgConstants.AddonNames.SelectYesno, OnPartyTeleportOffer);
        try { cts.Cancel(); } catch { }
        try { syncTask.Wait(400); } catch { }
        wakeSync.Dispose();
        cts.Dispose();
    }

    private unsafe void OnPartyTeleportOffer(AddonEvent type, AddonArgs args)
    {
        if (!Plugin.Instance.Controller.Running || Plugin.Instance.Controller.Paused) return;
        var cfg = Plugin.Cfg;
        if (!cfg.TogetherEnabled && cfg.ActiveMode.Id != FollowLeaderMode.ModeId) return;
        if (!IsConnected || IsLeader) return;

        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon is null) return;

        try
        {
            var master = new AddonMaster.SelectYesno((nint)addon);
            var text = master.Text ?? "";
            var isPartyTeleportOffer =
                text.Contains("Accept Teleport", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Teleport to ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Teleport nach ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("téléportation vers ", StringComparison.OrdinalIgnoreCase)
                || text.Contains("へのテレポ", StringComparison.Ordinal);

            if (!isPartyTeleportOffer) return;

            var leaderSnap = Leader;
            var isCityHubTeleport =
                text.Contains("Limsa", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Gridania", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Ul'dah", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Tuliyollal", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Solution Nine", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Sharlayan", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Radz-at-Han", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Crystarium", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Eulmore", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Kugane", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Foundation", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Idyllshire", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Rhalgr", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Mor Dhona", StringComparison.OrdinalIgnoreCase);

            var leaderInMaintenance = leaderSnap is null || leaderSnap.InMaintenance || !leaderSnap.IsRunning;
            var leaderHumanizing = string.Equals(leaderSnap?.Phase, "Humanizing", StringComparison.OrdinalIgnoreCase);

            // Never accept a party teleport if the Leader is trading gemstones / repairing / idle,
            // or teleporting to a city hub (except during a synchronized Humanizer break).
            if (cfg.TogetherAcceptPartyTeleport && !leaderInMaintenance && (!isCityHubTeleport || leaderHumanizing))
            {
                LastPartyTeleportAcceptedMs = Environment.TickCount64;
                master.Yes();
                Svc.Log.Info($"[FateFrenzy] FATE Together: accepted party teleport offer ('{text}').");
            }
            else
            {
                master.No();
                Svc.Log.Info($"[FateFrenzy] FATE Together: declined party teleport offer ('{text}', maintenance={leaderInMaintenance}, cityHub={isCityHubTeleport}).");
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[FateFrenzy] FATE Together: party teleport offer handler error: {ex.Message}");
        }
    }

    private static string EnsureMemberToken()
    {
        var cfg = Plugin.Cfg;
        if (string.IsNullOrWhiteSpace(cfg.TogetherMemberToken))
        {
            cfg.TogetherMemberToken = Guid.NewGuid().ToString("N");
            cfg.Save();
        }
        return cfg.TogetherMemberToken;
    }

    public bool IsPairedPartner(string playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName) || !Plugin.Cfg.TogetherEnabled) return false;
        lock (stateLock)
        {
            if (!isConnected) return false;
            return members.Any(m => m.PlayerName.Equals(playerName, StringComparison.OrdinalIgnoreCase));
        }
    }

    private static async Task<(string Name, string HomeWorld)?> GetLocalIdentityAsync()
    {
        string? name = null;
        string? world = null;
        await Svc.Framework.RunOnFrameworkThread(() =>
        {
            var lp = Svc.Objects.LocalPlayer;
            if (lp is null) return;
            name = lp.Name.TextValue;
            world = lp.HomeWorld.ValueNullable?.Name.ExtractText();
        });
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(world)) return null;
        return (name!, world!);
    }

    public async Task<bool> CreateRoomAsync()
    {
        var id = await GetLocalIdentityAsync();
        if (id is null)
        {
            SetStatus("Log in with a character first.");
            return false;
        }

        try
        {
            var cfg = Plugin.Cfg;
            var token = EnsureMemberToken();
            var payload = new
            {
                playerName = id.Value.Name,
                homeWorld = id.Value.HomeWorld,
                memberToken = token,
                requireApproval = cfg.TogetherRequireApproval,
                preferLeader = cfg.TogetherPreferLeader,
                isPermanent = cfg.TogetherPermanentRoom,
            };

            var resp = await PostJsonAsync($"{BaseUrl}/create", payload, cts.Token);
            if (resp is null) { SetStatus("Server unreachable."); return false; }

            using var doc = JsonDocument.Parse(resp);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() : "Failed to create room.";
                SetStatus(err ?? "Failed to create room.");
                return false;
            }

            ApplyRoomElement(root.GetProperty("room"));
            cfg.TogetherEnabled = true;
            cfg.TogetherRoomCode = ActiveRoomCode;
            cfg.Save();
            Svc.Chat.Print($"[FateFrenzy] FATE Together room created: {ActiveRoomCode}");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Error: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> JoinRoomAsync(string roomCode)
    {
        var code = (roomCode ?? "").Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(code))
        {
            SetStatus("Enter a room code first.");
            return false;
        }

        var id = await GetLocalIdentityAsync();
        if (id is null)
        {
            SetStatus("Log in with a character first.");
            return false;
        }

        try
        {
            var cfg = Plugin.Cfg;
            var token = EnsureMemberToken();
            var payload = new
            {
                roomCode = code,
                playerName = id.Value.Name,
                homeWorld = id.Value.HomeWorld,
                memberToken = token,
                preferLeader = cfg.TogetherPreferLeader,
            };

            var resp = await PostJsonAsync($"{BaseUrl}/join", payload, cts.Token);
            if (resp is null) { SetStatus("Server unreachable."); return false; }

            using var doc = JsonDocument.Parse(resp);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
            {
                var err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() : "Could not join room.";
                SetStatus(err ?? "Could not join room.");
                return false;
            }

            cfg.TogetherEnabled = true;
            cfg.TogetherRoomCode = code;
            cfg.Save();

            if (root.TryGetProperty("pending", out var pEl) && pEl.GetBoolean())
            {
                lock (stateLock)
                {
                    isConnected = false;
                    isPendingApproval = true;
                    activeRoomCode = code;
                    statusMessage = $"Waiting for Leader approval in {code}...";
                }
                Svc.Chat.Print($"[FateFrenzy] FATE Together: requested to join {code} (awaiting approval).");
                return true;
            }

            ApplyRoomElement(root.GetProperty("room"));
            Svc.Chat.Print($"[FateFrenzy] Joined FATE Together room {code}!");
            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Error: {ex.Message}");
            return false;
        }
    }

    public async Task LeaveRoomAsync()
    {
        var code = ActiveRoomCode;
        if (string.IsNullOrEmpty(code)) code = Plugin.Cfg.TogetherRoomCode;

        var id = await GetLocalIdentityAsync();
        if (id is not null && !string.IsNullOrEmpty(code))
        {
            try
            {
                await PostJsonAsync($"{BaseUrl}/leave", new
                {
                    roomCode = code,
                    playerName = id.Value.Name,
                    homeWorld = id.Value.HomeWorld,
                    memberToken = EnsureMemberToken(),
                }, CancellationToken.None);
            }
            catch { }
        }

        lock (stateLock)
        {
            isConnected = false;
            isPendingApproval = false;
            isLeader = false;
            activeRoomCode = "";
            leader = null;
            members = [];
            pendingMembers = [];
            statusMessage = "Left room";
        }

        Plugin.Cfg.TogetherEnabled = false;
        Plugin.Cfg.TogetherRoomCode = "";
        Plugin.Cfg.Save();
    }

    public async Task ManageMemberAsync(string targetMemberKey, bool approve, bool kick = false)
    {
        var id = await GetLocalIdentityAsync();
        var code = ActiveRoomCode;
        if (id is null || string.IsNullOrEmpty(code)) return;

        try
        {
            var resp = await PostJsonAsync($"{BaseUrl}/approve", new
            {
                roomCode = code,
                playerName = id.Value.Name,
                homeWorld = id.Value.HomeWorld,
                memberToken = EnsureMemberToken(),
                targetMemberKey,
                approve,
                kick,
            }, cts.Token);

            if (resp is null) return;
            using var doc = JsonDocument.Parse(resp);
            if (doc.RootElement.TryGetProperty("ok", out var okEl) && okEl.GetBoolean()
                && doc.RootElement.TryGetProperty("room", out var roomEl))
            {
                ApplyRoomElement(roomEl);
            }
        }
        catch { }
    }

    private static float SafeFloat(float v) => float.IsFinite(v) ? v : 0f;

    private async Task SyncLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await wakeSync.WaitAsync(SyncIntervalMs, ct);

                var cfg = Plugin.Cfg;
                var code = (cfg.TogetherRoomCode ?? "").Trim().ToUpperInvariant();
                if (!cfg.TogetherEnabled || string.IsNullOrEmpty(code) || !Svc.ClientState.IsLoggedIn)
                    continue;

                object? statePayload = null;
                string? playerName = null;
                string? homeWorld = null;
                string? currentWorld = null;

                // Never let a busy game frame (e.g. navmesh build or heavy loading screen) stall the heartbeat!
                var frameTask = Svc.Framework.RunOnFrameworkThread(() =>
                {
                    var lp = Svc.Objects.LocalPlayer;
                    var ctrl = Plugin.Instance.Controller;
                    var phase = ctrl.Phase;
                    var isRunning = ctrl.Running && !ctrl.Paused;
                    var inMaintenance = phase is AutoPhase.Trading or AutoPhase.Repairing;

                    if (lp is not null)
                    {
                        var name = lp.Name.TextValue;
                        var hw = lp.HomeWorld.ValueNullable?.Name.ExtractText() ?? "";
                        var cw = lp.CurrentWorld.ValueNullable?.Name.ExtractText() ?? hw;
                        if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(hw))
                        {
                            lastKnownPlayerName = name;
                            lastKnownHomeWorld = hw;
                            lastKnownCurrentWorld = cw;
                            lastKnownHomeWorldId = (ushort)lp.HomeWorld.RowId;
                            lastKnownContentId = Svc.PlayerState.ContentId.ToString();
                        }

                        var tid = Svc.ClientState.TerritoryType;
                        var zoneName = Svc.Data.GetExcelSheet<TerritoryType>()?.GetRowOrDefault(tid)?.PlaceName.ValueNullable?.Name.ExtractText() ?? "";
                        lastKnownTerritoryId = tid;
                        lastKnownZoneName = zoneName;
                        lastKnownInstance = Svc.ClientState.Instance;

                        var curFate = PublicEvent.CurrentFate;
                        var fateId = curFate is { State: FFXIVClientStructs.FFXIV.Client.Game.Fate.FateState.Running } ? curFate.Id : CurrentTargetFateId;
                        var fateName = curFate is { State: FFXIVClientStructs.FFXIV.Client.Game.Fate.FateState.Running } ? curFate.Name : CurrentTargetFateName;
                        var fatePos = curFate is { State: FFXIVClientStructs.FFXIV.Client.Game.Fate.FateState.Running } ? curFate.Position : CurrentTargetFatePos;

                        playerName = lastKnownPlayerName;
                        homeWorld = lastKnownHomeWorld;
                        currentWorld = lastKnownCurrentWorld;

                        statePayload = new
                        {
                            currentWorld,
                            targetWorld = PendingTargetWorld,
                            homeWorldId = lastKnownHomeWorldId,
                            contentId = lastKnownContentId,
                            territoryId = tid,
                            zoneName,
                            instanceNumber = lastKnownInstance,
                            fateId,
                            fateName,
                            fateX = SafeFloat(fatePos.X),
                            fateY = SafeFloat(fatePos.Y),
                            fateZ = SafeFloat(fatePos.Z),
                            scheduledStartAtMs = ScheduledStartAtMs,
                            phase = phase.ToString(),
                            isRunning,
                            isKO = Svc.Condition[ConditionFlag.Unconscious] || lp.CurrentHp == 0,
                            inMaintenance,
                            inParty = Svc.Party.Length > 1,
                            preferLeader = cfg.TogetherPreferLeader,
                            requireApproval = cfg.TogetherRequireApproval,
                            humanizeCityId = phase == AutoPhase.Humanizing ? ActiveHumanizeCityId : 0u,
                            humanizeUntilTs = phase == AutoPhase.Humanizing ? ActiveHumanizeUntilTs : 0L,
                        };
                    }
                    else if (!string.IsNullOrWhiteSpace(lastKnownPlayerName) && !string.IsNullOrWhiteSpace(lastKnownHomeWorld))
                    {
                        // During teleports, zone loads, or world travel, LocalPlayer is temporarily null.
                        // Keep sending a heartbeat with our last known identity so the server NEVER marks the Leader offline!
                        playerName = lastKnownPlayerName;
                        homeWorld = lastKnownHomeWorld;
                        currentWorld = lastKnownCurrentWorld;

                        statePayload = new
                        {
                            currentWorld,
                            targetWorld = PendingTargetWorld,
                            homeWorldId = lastKnownHomeWorldId,
                            contentId = lastKnownContentId,
                            territoryId = lastKnownTerritoryId,
                            zoneName = lastKnownZoneName,
                            instanceNumber = lastKnownInstance,
                            fateId = CurrentTargetFateId,
                            fateName = CurrentTargetFateName,
                            fateX = SafeFloat(CurrentTargetFatePos.X),
                            fateY = SafeFloat(CurrentTargetFatePos.Y),
                            fateZ = SafeFloat(CurrentTargetFatePos.Z),
                            scheduledStartAtMs = ScheduledStartAtMs,
                            phase = "Loading",
                            isRunning,
                            isKO = false,
                            inMaintenance,
                            inParty = Svc.Party.Length > 1,
                            preferLeader = cfg.TogetherPreferLeader,
                            requireApproval = cfg.TogetherRequireApproval,
                            humanizeCityId = 0u,
                            humanizeUntilTs = 0L,
                        };
                    }
                });

                var completed = await Task.WhenAny(frameTask, Task.Delay(1500, ct));
                if (completed != frameTask)
                {
                    // Game frame is stalled (e.g. heavy zone load / navmesh build) — still send cached heartbeat!
                    if (!string.IsNullOrWhiteSpace(lastKnownPlayerName) && !string.IsNullOrWhiteSpace(lastKnownHomeWorld))
                    {
                        var ctrl = Plugin.Instance.Controller;
                        playerName = lastKnownPlayerName;
                        homeWorld = lastKnownHomeWorld;
                        currentWorld = lastKnownCurrentWorld;
                        statePayload = new
                        {
                            currentWorld,
                            targetWorld = PendingTargetWorld,
                            homeWorldId = lastKnownHomeWorldId,
                            contentId = lastKnownContentId,
                            territoryId = lastKnownTerritoryId,
                            zoneName = lastKnownZoneName,
                            instanceNumber = lastKnownInstance,
                            fateId = CurrentTargetFateId,
                            fateName = CurrentTargetFateName,
                            fateX = SafeFloat(CurrentTargetFatePos.X),
                            fateY = SafeFloat(CurrentTargetFatePos.Y),
                            fateZ = SafeFloat(CurrentTargetFatePos.Z),
                            scheduledStartAtMs = ScheduledStartAtMs,
                            phase = "Loading",
                            isRunning = ctrl.Running && !ctrl.Paused,
                            isKO = false,
                            inMaintenance = ctrl.Phase is AutoPhase.Trading or AutoPhase.Repairing,
                            inParty = false,
                            preferLeader = cfg.TogetherPreferLeader,
                            requireApproval = cfg.TogetherRequireApproval,
                            humanizeCityId = 0u,
                            humanizeUntilTs = 0L,
                        };
                    }
                }
                else
                {
                    // Observe any exception from frameTask safely
                    await frameTask;
                }

                if (statePayload is null || string.IsNullOrWhiteSpace(playerName) || string.IsNullOrWhiteSpace(homeWorld))
                    continue;

                var resp = await PostJsonAsync($"{BaseUrl}/sync", new
                {
                    roomCode = code,
                    playerName,
                    homeWorld,
                    memberToken = EnsureMemberToken(),
                    state = statePayload,
                }, ct);

                if (string.IsNullOrWhiteSpace(resp) || resp.TrimStart()[0] != '{')
                    continue;

                using var doc = JsonDocument.Parse(resp);
                var root = doc.RootElement;
                if (!root.TryGetProperty("ok", out var okEl) || !okEl.GetBoolean())
                {
                    var err = root.TryGetProperty("error", out var eEl) ? eEl.GetString() : "Disconnected";
                    lock (stateLock)
                    {
                        isConnected = false;
                        isPendingApproval = false;
                        statusMessage = err ?? "Disconnected";
                    }

                    // Auto-rejoin if temporarily pruned or after a brief server hiccup (throttled to every 6s)
                    var nowMs = Environment.TickCount64;
                    if (nowMs - lastAutoRejoinAttemptMs > 6_000
                        && err is not null
                        && !err.Contains("token mismatch", StringComparison.OrdinalIgnoreCase))
                    {
                        lastAutoRejoinAttemptMs = nowMs;
                        try
                        {
                            var joinResp = await PostJsonAsync($"{BaseUrl}/join", new
                            {
                                roomCode = code,
                                playerName,
                                homeWorld,
                                memberToken = EnsureMemberToken(),
                                preferLeader = cfg.TogetherPreferLeader,
                            }, ct);
                            if (!string.IsNullOrWhiteSpace(joinResp) && joinResp.TrimStart()[0] == '{')
                            {
                                using var joinDoc = JsonDocument.Parse(joinResp);
                                if (joinDoc.RootElement.TryGetProperty("ok", out var jOk) && jOk.GetBoolean()
                                    && joinDoc.RootElement.TryGetProperty("room", out var jRoom))
                                {
                                    ApplyRoomElement(jRoom);
                                    Svc.Log.Info($"[FateFrenzy] FATE Together: automatically reconnected to room {code}.");
                                }
                            }
                        }
                        catch { }
                    }
                    continue;
                }

                if (root.TryGetProperty("pending", out var pendEl) && pendEl.GetBoolean())
                {
                    lock (stateLock)
                    {
                        isConnected = false;
                        isPendingApproval = true;
                        activeRoomCode = code;
                        statusMessage = $"Waiting for Leader approval in {code}...";
                    }
                    continue;
                }

                if (root.TryGetProperty("room", out var roomEl))
                {
                    ApplyRoomElement(roomEl);
                    if (cfg.TogetherAutoParty && IsLeader
                        && Plugin.Instance.Controller.Running && !Plugin.Instance.Controller.Paused
                        && !string.IsNullOrEmpty(currentWorld)
                        && Interlocked.CompareExchange(ref autoInviteInFlight, 1, 0) == 0)
                    {
                        var invPlayer = playerName!;
                        var invWorld = currentWorld!;
                        _ = Task.Run(async () =>
                        {
                            try { await TryAutoInvitePartnersOnSameWorldAsync(invPlayer, invWorld); }
                            finally { Interlocked.Exchange(ref autoInviteInFlight, 0); }
                        });
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                var nowMs = Environment.TickCount64;
                if (nowMs - lastSyncErrorLogMs > 15_000)
                {
                    lastSyncErrorLogMs = nowMs;
                    Svc.Log.Warning($"[FateFrenzy] FATE Together sync error: {ex.Message}");
                }
            }
        }
    }

    private async Task TryAutoInvitePartnersOnSameWorldAsync(string myName, string myCurrentWorld)
    {
        var partners = Members
            .Where(m => m.IsOnline
                     && !m.InMaintenance
                     && !m.InParty
                     && !m.PlayerName.Equals(myName, StringComparison.OrdinalIgnoreCase)
                     && m.CurrentWorld.Equals(myCurrentWorld, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (partners.Length == 0) return;

        await Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (Svc.Condition[ConditionFlag.BetweenAreas]
                || Svc.Condition[ConditionFlag.BetweenAreas51]
                || Svc.Condition[ConditionFlag.BoundByDuty]
                || Svc.Party.Length >= 8)
            {
                return;
            }

            var now = Environment.TickCount64;
            var partyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pm in Svc.Party)
                partyNames.Add(pm.Name.TextValue);

            foreach (var p in partners)
            {
                if (partyNames.Contains(p.PlayerName)) continue;
                if (lastInviteSentMs.TryGetValue(p.PlayerName, out var lastMs) && now - lastMs < InviteCooldownMs)
                    continue;

                lastInviteSentMs[p.PlayerName] = now;
                try
                {
                    unsafe
                    {
                        var proxy = InfoProxyPartyInvite.Instance();
                        if (proxy is not null)
                        {
                            var sent = false;
                            if (ulong.TryParse(p.ContentId, out var cid) && cid > 0 && p.HomeWorldId > 0)
                            {
                                sent = proxy->InviteToParty(cid, p.PlayerName, p.HomeWorldId);
                                if (!sent)
                                    sent = proxy->InviteToPartyContentId(cid, p.HomeWorldId);
                                Svc.Log.Info($"[FateFrenzy] FATE Together: native party invite ({p.PlayerName}, cid={cid}, homeWorld={p.HomeWorldId}) -> {sent}.");
                            }

                            if (!sent)
                            {
                                // Fallback: find partner in nearby Svc.Objects and invite by name + HomeWorldId
                                foreach (var obj in Svc.Objects)
                                {
                                    if (obj is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter pc
                                        && pc.Name.TextValue.Equals(p.PlayerName, StringComparison.OrdinalIgnoreCase))
                                    {
                                        var hwId = (ushort)pc.HomeWorld.RowId;
                                        sent = proxy->InviteToParty(0, pc.Name.TextValue, hwId);
                                        Svc.Log.Info($"[FateFrenzy] FATE Together: nearby native InviteToParty({pc.Name.TextValue}, homeWorld={hwId}) -> {sent}.");
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Svc.Log.Debug($"[FateFrenzy] FATE Together: native party invite failed: {ex.Message}");
                }
                break; // one invite per tick
            }
        });
    }

    private static string GetStr(JsonElement el, string prop, string fallback = "")
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? fallback) : fallback;

    private static bool GetBool(JsonElement el, string prop, bool fallback = false)
        => el.TryGetProperty(prop, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return fallback;
    }

    private static uint GetUInt(JsonElement el, string prop, uint fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && uint.TryParse(v.GetString(), out var s)) return s;
        return fallback;
    }

    private static ushort GetUShort(JsonElement el, string prop, ushort fallback = 0)
        => (ushort)Math.Clamp(GetUInt(el, prop, fallback), 0u, ushort.MaxValue);

    private static long GetLong(JsonElement el, string prop, long fallback = 0)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
        return fallback;
    }

    private static float GetFloat(JsonElement el, string prop, float fallback = 0f)
    {
        if (!el.TryGetProperty(prop, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetSingle(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && float.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)) return s;
        return fallback;
    }

    private void ApplyRoomElement(JsonElement roomEl)
    {
        var code = GetStr(roomEl, "roomCode");
        var leadFlag = GetBool(roomEl, "isLeader");
        var permFlag = GetBool(roomEl, "isPermanent");

        // Parse members defensively element-by-element so a newly joined member with null/partial fields
        // can NEVER throw a JsonException and stall the Leader's sync loop!
        var memList = new List<TogetherMemberSnapshot>();
        if (roomEl.TryGetProperty("members", out var mEl) && mEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in mEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                memList.Add(new TogetherMemberSnapshot
                {
                    MemberKey = GetStr(item, "memberKey"),
                    PlayerName = GetStr(item, "playerName"),
                    HomeWorld = GetStr(item, "homeWorld"),
                    HomeWorldId = GetUShort(item, "homeWorldId"),
                    ContentId = item.TryGetProperty("contentId", out var cidEl)
                        ? (cidEl.ValueKind == JsonValueKind.String ? (cidEl.GetString() ?? "0")
                           : cidEl.ValueKind == JsonValueKind.Number ? cidEl.GetRawText() : "0")
                        : "0",
                    CurrentWorld = GetStr(item, "currentWorld"),
                    TargetWorld = GetStr(item, "targetWorld"),
                    TerritoryId = GetUInt(item, "territoryId"),
                    ZoneName = GetStr(item, "zoneName"),
                    InstanceNumber = GetInt(item, "instanceNumber"),
                    FateId = GetUInt(item, "fateId"),
                    FateName = GetStr(item, "fateName"),
                    FateX = GetFloat(item, "fateX"),
                    FateY = GetFloat(item, "fateY"),
                    FateZ = GetFloat(item, "fateZ"),
                    ScheduledStartAtMs = GetLong(item, "scheduledStartAtMs"),
                    Phase = GetStr(item, "phase", "Idle"),
                    IsRunning = GetBool(item, "isRunning"),
                    IsKO = GetBool(item, "isKO"),
                    InMaintenance = GetBool(item, "inMaintenance"),
                    InParty = GetBool(item, "inParty"),
                    PreferLeader = GetBool(item, "preferLeader"),
                    IsLeader = GetBool(item, "isLeader"),
                    IsOnline = GetBool(item, "isOnline"),
                    HumanizeCityId = GetUInt(item, "humanizeCityId"),
                    HumanizeUntilTs = GetLong(item, "humanizeUntilTs"),
                });
            }
        }

        var pendList = new List<TogetherPendingMember>();
        if (roomEl.TryGetProperty("pendingMembers", out var pEl) && pEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                pendList.Add(new TogetherPendingMember
                {
                    MemberKey = GetStr(item, "memberKey"),
                    PlayerName = GetStr(item, "playerName"),
                    HomeWorld = GetStr(item, "homeWorld"),
                });
            }
        }

        var leadSnap = memList.FirstOrDefault(m => m.IsLeader);

        lock (stateLock)
        {
            isConnected = true;
            isPendingApproval = false;
            isLeader = leadFlag;
            isPermanent = permFlag;
            activeRoomCode = code;
            leader = leadSnap;
            members = memList;
            pendingMembers = pendList;
            statusMessage = leadFlag
                ? $"Room {code} • Leader ({memList.Count}/8)"
                : $"Room {code} • Following {leadSnap?.PlayerName ?? "Leader"} ({memList.Count}/8)";
        }
    }

    private void SetStatus(string msg)
    {
        lock (stateLock) statusMessage = msg;
    }

    private static async Task<string?> PostJsonAsync(string url, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync(url, content, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }
}
