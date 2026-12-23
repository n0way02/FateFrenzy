using FateFrenzy.Core.Ipc;
using clib.TaskSystem;
using Dalamud.Game.ClientState.Conditions;
using ECommons.Automation;
using ECommons.DalamudServices;
using System;
using System.Threading.Tasks;

namespace FateFrenzy.Core.Tasks;

public abstract partial class AutoCommon : TaskBase
{
    protected void Diag(string message) => Svc.Log.Info($"{AfgConstants.LogPrefix} {message}");

    protected void Warn(string message) => Svc.Log.Warning($"{AfgConstants.LogPrefix} {message}");

    protected void Trace(string message) => Svc.Log.Debug($"{AfgConstants.LogPrefix} {message}");

    // Pins Status every frame to override clib's internal coordinate strings during teleport/aethernet.
    protected async Task RunWithStatusPinned(string label, Func<Task> work)
    {
        Status = label;
        void Pin(object _) => Status = label;
        Svc.Framework.Update += Pin;
        try { await work(); }
        finally { Svc.Framework.Update -= Pin; }
    }

    private const int DelayPollFrames = 2;

    protected async Task DelayMs(int milliseconds)
    {
        var deadline = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (CancelToken.IsCancellationRequested) return;
            await NextFrame(DelayPollFrames);
        }
    }

    protected async Task<bool> WaitUntilTimed(Func<bool> condition, int timeoutMs, string scope, int checkFrames = 30)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var threw = false;
        while (Environment.TickCount64 < deadline)
        {
            if (CancelToken.IsCancellationRequested) return false;
            bool ok;
            try { ok = condition(); }
            catch (Exception ex)
            {
                if (!threw) { Warn($"WaitUntilTimed '{scope}' condition threw (treating as unsatisfied; will retry until timeout): {ex.Message}"); threw = true; }
                ok = false;
            }
            if (ok) return true;
            await NextFrame(checkFrames);
        }
        Diag($"WAIT TIMEOUT: '{scope}' not satisfied within {timeoutMs / 1000}s");
        return false;
    }

    // Holds until vnavmesh finishes building the current zone's navmesh, surfacing a loading hint. After a
    // teleport the destination mesh is still building; obstacle-map/pathfind IPC issued now races it and
    // faults. pollFrames lets each caller keep its own cadence.
    protected async Task WaitForNavmeshReady(int timeoutMs, int pollFrames = 120)
    {
        if (NavmeshIPC.Instance.IsReady()) return;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!NavmeshIPC.Instance.IsReady())
        {
            if (CancelToken.IsCancellationRequested) return;
            if (Environment.TickCount64 >= deadline)
            {
                Diag($"WAIT TIMEOUT: navmesh not ready within {timeoutMs / 1000}s; proceeding anyway");
                return;
            }
            var progress = NavmeshIPC.Instance.BuildProgress();
            Status = progress is >= 0f and <= 1f
                ? $"Please wait — navmesh is loading ({progress * 100f:F0}%)"
                : "Please wait — navmesh is loading…";
            await NextFrame(pollFrames);
        }
    }

    /// <summary>
    /// FFXIV blocks World Visit while in a party. Leave the party cleanly before invoking Lifestream.
    /// (FATE Together will automatically re-invite group members once they arrive on the new world.)
    /// </summary>
    internal async Task LeavePartyBeforeWorldTravel(string scope)
    {
        if (Svc.Party.Length <= 1) return;

        Diag($"{scope}: leaving party ({Svc.Party.Length} members) before world travel.");
        Status = "Leaving party for world travel";
        Chat.ExecuteCommand("/leave");

        var deadline = Environment.TickCount64 + 4000;
        while (Svc.Party.Length > 1 && Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
            await DelayMs(200);
    }

    internal async Task<bool> TravelToWorld(string targetWorldName, string scope, int timeoutMs = 180_000)
    {
        if (string.IsNullOrWhiteSpace(targetWorldName)) return true;

        static bool IsOnWorld(string world)
        {
            var cur = Svc.Objects.LocalPlayer?.CurrentWorld.ValueNullable?.Name.ToString();
            return !string.IsNullOrEmpty(cur) && cur.Equals(world, StringComparison.OrdinalIgnoreCase);
        }

        if (IsOnWorld(targetWorldName))
        {
            Diag($"{scope}: already on target world '{targetWorldName}'.");
            return true;
        }

        // If we are the FATE Together Leader, broadcast the destination world immediately so followers start traveling too!
        var together = Plugin.Instance.Together;
        var broadcastTarget = together.IsConnected && together.IsLeader;
        if (broadcastTarget)
        {
            together.PendingTargetWorld = targetWorldName;
            together.TriggerSyncNow();
        }

        try
        {
            for (var attempt = 1; attempt <= 2 && !CancelToken.IsCancellationRequested; attempt++)
            {
                var currentWorld = Svc.Objects.LocalPlayer?.CurrentWorld.ValueNullable?.Name.ToString() ?? "?";
                Status = $"Traveling to world {targetWorldName}";
                Diag($"{scope}#{attempt}: currently on '{currentWorld}', traveling to '{targetWorldName}' via '/li {targetWorldName}'.");

                await LeavePartyBeforeWorldTravel(scope);
                await PrepareForTeleport($"{scope}-world#{attempt}");
                if (CancelToken.IsCancellationRequested) return false;

                Chat.ExecuteCommand($"/li {targetWorldName}");
                await DelayMs(1500);

                var deadline = Environment.TickCount64 + timeoutMs;
                while (Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
                {
                    var zoning = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
                    if (!zoning && !LifestreamIPC.IsBusy() && Svc.Objects.LocalPlayer is not null && IsOnWorld(targetWorldName))
                    {
                        await DelayMs(1500);
                        Diag($"{scope}: arrived on world '{targetWorldName}'.");
                        return true;
                    }
                    await DelayMs(500);
                }

                if (IsOnWorld(targetWorldName))
                {
                    await DelayMs(1500);
                    return true;
                }

                Warn($"{scope}#{attempt}: did not arrive on world '{targetWorldName}' within {timeoutMs / 1000}s.");
                await DelayMs(2000);
            }

            return IsOnWorld(targetWorldName);
        }
        finally
        {
            if (broadcastTarget)
            {
                together.PendingTargetWorld = "";
                together.TriggerSyncNow();
            }
        }
    }
}
