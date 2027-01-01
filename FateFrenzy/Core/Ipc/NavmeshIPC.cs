using Dalamud.Plugin.Ipc;
using ECommons.Automation;
using ECommons.DalamudServices;
using System;
using System.Linq;
using System.Numerics;

namespace FateFrenzy.Core.Ipc;

using MtrMeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

// Re-subscribes because clib's own wrapper is internal.
// Supports both legacy vnavmesh and MappingTheRealm (MTR) natively, and automatically enables
// MTR's legacy vnavmesh IPC bridge ("/mtr vnavipc on") when vnavmesh is disabled so clib moves cleanly.
internal sealed class NavmeshIPC
{
    private static NavmeshIPC? instance;
    public static NavmeshIPC Instance => instance ??= new NavmeshIPC();

    // BuildProgress idle sentinel: -1 = no build running.
    private const float BuildIdle = -1f;
    private const long BridgeRetryCooldownMs = 8_000;

    // Legacy vnavmesh IPC (also provided by MTR's LegacyNavigationIpc bridge)
    private readonly ICallGateSubscriber<bool> pathIsRunning;
    private readonly ICallGateSubscriber<bool> simpleMovePathfindInProgress;
    private readonly ICallGateSubscriber<bool> navPathfindInProgress;
    private readonly ICallGateSubscriber<bool> navIsReady;
    private readonly ICallGateSubscriber<float> navBuildProgress;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> nearestPointReachable;
    private readonly ICallGateSubscriber<object> pathStop;

    // Native MappingTheRealm (MTR) IPC
    private readonly ICallGateSubscriber<bool> mtrIsReady;
    private readonly ICallGateSubscriber<MtrMeshStatus> mtrGetMeshStatus;
    private readonly ICallGateSubscriber<bool> mtrIsMoving;
    private readonly ICallGateSubscriber<bool> mtrIsPathfinding;
    private readonly ICallGateSubscriber<Vector3, float, float, Vector3?> mtrNearestPoint;
    private readonly ICallGateSubscriber<object> mtrStop;

    private long lastBridgeCommandMs;

    private NavmeshIPC()
    {
        pathIsRunning                = Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning");
        simpleMovePathfindInProgress = Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress");
        navPathfindInProgress        = Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.PathfindInProgress");
        navIsReady                   = Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
        navBuildProgress             = Svc.PluginInterface.GetIpcSubscriber<float>("vnavmesh.Nav.BuildProgress");
        nearestPointReachable        = Svc.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPointReachable");
        pathStop                     = Svc.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop");

        mtrIsReady       = Svc.PluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsReady");
        mtrGetMeshStatus = Svc.PluginInterface.GetIpcSubscriber<MtrMeshStatus>("MappingTheRealm.GetMeshStatus");
        mtrIsMoving      = Svc.PluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsMoving");
        mtrIsPathfinding = Svc.PluginInterface.GetIpcSubscriber<bool>("MappingTheRealm.IsPathfinding");
        mtrNearestPoint  = Svc.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>("MappingTheRealm.GetNearestPointOnMesh");
        mtrStop          = Svc.PluginInterface.GetIpcSubscriber<object>("MappingTheRealm.Stop");
    }

    public bool IsMoveBridgeReady
        => navIsReady.HasFunction || pathIsRunning.HasFunction;

    public bool IsAvailable
        => mtrIsReady.HasFunction
        || mtrGetMeshStatus.HasFunction
        || navIsReady.HasFunction
        || pathIsRunning.HasFunction;

    private static bool IsPluginLoaded(string internalName)
        => Svc.PluginInterface.InstalledPlugins.Any(p =>
            p.IsLoaded && p.InternalName.Equals(internalName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// If MappingTheRealm is loaded, legacy vnavmesh is NOT loaded, and the vnavmesh.* IPC bridge
    /// is currently inactive (so clib cannot move), automatically send "/mtr vnavipc on" (throttled).
    /// </summary>
    public void EnsureBridgeActive()
    {
        if (navIsReady.HasFunction && pathIsRunning.HasFunction) return;
        if (!IsPluginLoaded("MappingTheRealm") || IsPluginLoaded("vnavmesh")) return;

        var now = Environment.TickCount64;
        if (now - lastBridgeCommandMs < BridgeRetryCooldownMs) return;
        lastBridgeCommandMs = now;

        Svc.Log.Info("[FateFrenzy] MappingTheRealm detected with vnavmesh disabled and bridge off; running '/mtr vnavipc on'.");
        _ = Svc.Framework.RunOnFrameworkThread(() =>
        {
            try { Chat.ExecuteCommand("/mtr vnavipc on"); }
            catch (Exception ex) { Svc.Log.Warning(ex, "[NavmeshIPC] Failed to send '/mtr vnavipc on'"); }
        });
    }

    // True once the current zone's navmesh is fully built and queryable; obstacle-map/pathfind IPC throw
    // "navmesh creation is in progress" while false.
    public bool IsReady()
    {
        EnsureBridgeActive();

        if (mtrGetMeshStatus.HasFunction)
        {
            try
            {
                var status = mtrGetMeshStatus.InvokeFunc();
                // Wait until both MTR mesh AND the legacy vnavmesh IPC bridge (used by clib) are up,
                // otherwise clib stalls and triggers repeated same-aetheryte teleports or silent move faults!
                if (!IsMoveBridgeReady) return false;

                // Reject stale mesh status from the PREVIOUS zone right after a teleport (e.g. FATE zone -> Mor Dhona)!
                var currentTerritory = Svc.ClientState.TerritoryType;
                if (currentTerritory != 0 && status.TerritoryId != 0 && status.TerritoryId != currentTerritory)
                    return false;

                // Also verify the legacy bridge itself reports Nav.IsReady == true so clib's MoveTo won't fault!
                if (navIsReady.HasFunction)
                {
                    try { if (!navIsReady.InvokeFunc()) return false; }
                    catch { return false; }
                }

                if (status.GroundReady && status.FlightReady) return true;
                if (status.GroundReady && !status.IsBuilding) return true;
                if (status.IsBuilding) return false;
            }
            catch (Exception ex) { Svc.Log.Warning(ex, "[NavmeshIPC] MappingTheRealm.GetMeshStatus failed"); }
        }

        if (mtrIsReady.HasFunction)
        {
            return IpcGate.Invoke(true, mtrIsReady.InvokeFunc, true, "[NavmeshIPC] MappingTheRealm.IsReady failed");
        }

        return IpcGate.Invoke(navIsReady.HasFunction, navIsReady.InvokeFunc, true, "[NavmeshIPC] IsReady failed");
    }

    // 0..1 while a build is in progress; -1 when idle/complete (or indeterminate). User-facing progress hint only.
    public float BuildProgress()
    {
        if (mtrGetMeshStatus.HasFunction)
        {
            try
            {
                var status = mtrGetMeshStatus.InvokeFunc();
                if (status.GroundReady && status.FlightReady) return BuildIdle;
                if (!status.IsBuilding) return BuildIdle;
                return status.Progress > 0.001f ? status.Progress : BuildIdle;
            }
            catch (Exception ex) { Svc.Log.Warning(ex, "[NavmeshIPC] MappingTheRealm.GetMeshStatus(progress) failed"); }
        }

        return IpcGate.Invoke(navBuildProgress.HasFunction, navBuildProgress.InvokeFunc, BuildIdle, "[NavmeshIPC] BuildProgress failed");
    }

    public bool IsRunning()
    {
        if (pathIsRunning.HasFunction)
            return IpcGate.Invoke(true, pathIsRunning.InvokeFunc, false, "[NavmeshIPC] IsRunning failed");
        if (mtrIsMoving.HasFunction)
            return IpcGate.Invoke(true, mtrIsMoving.InvokeFunc, false, "[NavmeshIPC] MappingTheRealm.IsMoving failed");
        return false;
    }

    public bool IsBusy()
    {
        if (IsRunning()) return true;
        if (simpleMovePathfindInProgress.HasFunction)
        {
            try { if (simpleMovePathfindInProgress.InvokeFunc()) return true; }
            catch (Exception ex) { Svc.Log.Warning(ex, "[NavmeshIPC] PathfindInProgress(SimpleMove) failed"); }
        }
        if (navPathfindInProgress.HasFunction)
        {
            try { if (navPathfindInProgress.InvokeFunc()) return true; }
            catch (Exception ex) { Svc.Log.Warning(ex, "[NavmeshIPC] PathfindInProgress(Nav) failed"); }
        }
        if (mtrIsPathfinding.HasFunction)
        {
            try { if (mtrIsPathfinding.InvokeFunc()) return true; }
            catch (Exception ex) { Svc.Log.Warning(ex, "[NavmeshIPC] MappingTheRealm.IsPathfinding failed"); }
        }
        return false;
    }

    public Vector3? NearestPointReachable(Vector3 position, float halfExtentXZ = 5f, float halfExtentY = 5f)
    {
        if (nearestPointReachable.HasFunction)
            return IpcGate.Invoke(true,
                () => nearestPointReachable.InvokeFunc(position, halfExtentXZ, halfExtentY),
                (Vector3?)null, "[NavmeshIPC] NearestPointReachable failed");

        if (mtrNearestPoint.HasFunction)
            return IpcGate.Invoke(true,
                () => mtrNearestPoint.InvokeFunc(position, halfExtentXZ, halfExtentY),
                (Vector3?)null, "[NavmeshIPC] MappingTheRealm.GetNearestPointOnMesh failed");

        return null;
    }

    public void Stop()
    {
        if (pathStop.HasAction)
            IpcGate.Run(true, pathStop.InvokeAction, "[NavmeshIPC] Stop failed");
        if (mtrStop.HasAction)
            IpcGate.Run(true, mtrStop.InvokeAction, "[NavmeshIPC] MappingTheRealm.Stop failed");
    }
}
