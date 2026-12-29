using System;
using clib.Utils;
using Dalamud.Plugin.Ipc;
using ECommons.DalamudServices;

namespace FateFrenzy.Core.Ipc;

/// <summary>
/// Public Dalamud IPC API exposed by FateFrenzy so external plugins and scripts (e.g. rare FATE radars,
/// Hunt/Faloop listeners, SND Lua scripts) can query state, start/stop runs, or dispatch a single target FATE
/// without mutating the user's saved FateFrenzy configuration.
/// </summary>
internal sealed class FateFrenzyIpcProvider : IDisposable
{
    public const int ApiMajor = 1;
    public const int ApiMinor = 0;

    private readonly ICallGateProvider<(int Major, int Minor)> getApiVersion;
    private readonly ICallGateProvider<bool> isRunning;
    private readonly ICallGateProvider<bool> isPaused;
    private readonly ICallGateProvider<string> getPhase;
    private readonly ICallGateProvider<string> getStatus;
    private readonly ICallGateProvider<uint> getCurrentFateId;

    private readonly ICallGateProvider<uint, uint, bool> runSingleFate;
    private readonly ICallGateProvider<string, uint, uint, int, bool> runSingleFateAt;
    private readonly ICallGateProvider<uint[], int, bool> startZones;
    private readonly ICallGateProvider<object?> stop;
    private readonly ICallGateProvider<object?> pause;
    private readonly ICallGateProvider<object?> resume;

    private readonly ICallGateProvider<uint, uint, object?> onFateCompleted;
    private readonly ICallGateProvider<bool, string, object?> onRunFinished;

    public FateFrenzyIpcProvider()
    {
        var pi = Plugin.PluginInterface;

        getApiVersion = pi.GetIpcProvider<(int, int)>("FateFrenzy.GetApiVersion");
        getApiVersion.RegisterFunc(() => (ApiMajor, ApiMinor));

        isRunning = pi.GetIpcProvider<bool>("FateFrenzy.IsRunning");
        isRunning.RegisterFunc(() => Plugin.Instance.Controller.Running);

        isPaused = pi.GetIpcProvider<bool>("FateFrenzy.IsPaused");
        isPaused.RegisterFunc(() => Plugin.Instance.Controller.Paused);

        getPhase = pi.GetIpcProvider<string>("FateFrenzy.GetPhase");
        getPhase.RegisterFunc(() => Plugin.Instance.Controller.Phase.ToString());

        getStatus = pi.GetIpcProvider<string>("FateFrenzy.GetStatus");
        getStatus.RegisterFunc(() => Plugin.Instance.Controller.Status);

        getCurrentFateId = pi.GetIpcProvider<uint>("FateFrenzy.GetCurrentFateId");
        getCurrentFateId.RegisterFunc(() => PublicEvent.CurrentFate?.Id ?? 0u);

        runSingleFate = pi.GetIpcProvider<uint, uint, bool>("FateFrenzy.RunSingleFate");
        runSingleFate.RegisterFunc((territoryId, fateId) =>
            Plugin.Instance.Controller.RunSingleFate(territoryId, fateId, worldName: null, instance: 0));

        runSingleFateAt = pi.GetIpcProvider<string, uint, uint, int, bool>("FateFrenzy.RunSingleFateAt");
        runSingleFateAt.RegisterFunc((worldName, territoryId, fateId, instance) =>
            Plugin.Instance.Controller.RunSingleFate(territoryId, fateId, worldName, instance));

        startZones = pi.GetIpcProvider<uint[], int, bool>("FateFrenzy.StartZones");
        startZones.RegisterFunc((territoryIds, maxFates) =>
            Plugin.Instance.Controller.RunExternalZones(territoryIds, maxFates));

        stop = pi.GetIpcProvider<object?>("FateFrenzy.Stop");
        stop.RegisterAction(() =>
        {
            _ = Svc.Framework.RunOnFrameworkThread(() => Plugin.Instance.Controller.Stop());
        });

        pause = pi.GetIpcProvider<object?>("FateFrenzy.Pause");
        pause.RegisterAction(() =>
        {
            _ = Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (Plugin.Instance.Controller.Running && !Plugin.Instance.Controller.Paused)
                    Plugin.Instance.Controller.TogglePause();
            });
        });

        resume = pi.GetIpcProvider<object?>("FateFrenzy.Resume");
        resume.RegisterAction(() =>
        {
            _ = Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (Plugin.Instance.Controller.Running && Plugin.Instance.Controller.Paused)
                    Plugin.Instance.Controller.TogglePause();
            });
        });

        onFateCompleted = pi.GetIpcProvider<uint, uint, object?>("FateFrenzy.OnFateCompleted");
        onRunFinished = pi.GetIpcProvider<bool, string, object?>("FateFrenzy.OnRunFinished");

        Svc.Log.Info($"[FateFrenzy] IPC API v{ApiMajor}.{ApiMinor} registered.");
    }

    public void NotifyFateCompleted(uint fateId, uint territoryId)
    {
        try { onFateCompleted.SendMessage(fateId, territoryId); }
        catch (Exception ex) { Svc.Log.Debug($"[FateFrenzy] IPC OnFateCompleted send error: {ex.Message}"); }
    }

    public void NotifyRunFinished(bool completedByGoal, string reason)
    {
        try { onRunFinished.SendMessage(completedByGoal, reason); }
        catch (Exception ex) { Svc.Log.Debug($"[FateFrenzy] IPC OnRunFinished send error: {ex.Message}"); }
    }

    public void Dispose()
    {
        getApiVersion.UnregisterFunc();
        isRunning.UnregisterFunc();
        isPaused.UnregisterFunc();
        getPhase.UnregisterFunc();
        getStatus.UnregisterFunc();
        getCurrentFateId.UnregisterFunc();

        runSingleFate.UnregisterFunc();
        runSingleFateAt.UnregisterFunc();
        startZones.UnregisterFunc();
        stop.UnregisterAction();
        pause.UnregisterAction();
        resume.UnregisterAction();
    }
}
