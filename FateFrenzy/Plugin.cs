using FateFrenzy.Core;
using FateFrenzy.Core.Debug;
using FateFrenzy.Core.Game.Watchers;
using FateFrenzy.Core.Stats;
using FateFrenzy.Core.Tasks;
using FateFrenzy.Core.Zones;
using FateFrenzy.Windows;
using clib;
using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace FateFrenzy;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    internal static Plugin Instance { get; private set; } = null!;

    internal Configuration Configuration { get; }
    internal static Configuration Cfg { get; private set; } = null!;
    internal WindowSystem WindowSystem { get; } = new("FateFrenzy");
    internal RunHistory History { get; }
    internal AutoFateController Controller { get; }
    private readonly GmAlertWatcher gmAlertWatcher;
    private readonly PartyInviteWatcher partyInviteWatcher;
    private readonly DutyWatcher dutyWatcher;
    private readonly DiscordChatWatcher discordChatWatcher;
    private readonly AutoLoginWatcher autoLoginWatcher;
    private readonly FateFrenzy.Core.External.RemoteControlService remoteControlService;
    internal FateFrenzy.Core.Together.FateTogetherService Together { get; }
    internal FateFrenzy.Core.Ipc.FateFrenzyIpcProvider IpcProvider { get; }

    private readonly MainWindow mainWindow;
    private readonly ConfigWindow configWindow;
    private readonly AboutWindow aboutWindow;
    private readonly DependenciesWindow dependenciesWindow;
    private readonly RunHistoryWindow runHistoryWindow;
    internal MainWindow MainWindow => mainWindow;
    internal ConfigWindow ConfigWindow => configWindow;
    internal ChangelogWindow ChangelogWindow { get; }
    internal LiveFateWindow LiveFateWindow { get; }

    private readonly EventHandler<UnobservedTaskExceptionEventArgs> unobservedTaskHandler;
    private bool isAutoResumePending = false;
    private long loginTime = 0;

    public Plugin()
    {
        Instance = this;

        ECommonsMain.Init(PluginInterface, this);
        CLibMain.Init(PluginInterface, this, CLibModule.Automation);

        unobservedTaskHandler = OnUnobservedTaskException;
        TaskScheduler.UnobservedTaskException += unobservedTaskHandler;

        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        Cfg = Configuration;
        History = new RunHistory();
        Controller = new AutoFateController();
        gmAlertWatcher = new GmAlertWatcher();
        partyInviteWatcher = new PartyInviteWatcher();
        dutyWatcher = new DutyWatcher();
        discordChatWatcher = new DiscordChatWatcher();
        autoLoginWatcher = new AutoLoginWatcher();
        remoteControlService = new FateFrenzy.Core.External.RemoteControlService();
        Together = new FateFrenzy.Core.Together.FateTogetherService();
        IpcProvider = new FateFrenzy.Core.Ipc.FateFrenzyIpcProvider();

        mainWindow = new MainWindow(this);
        configWindow = new ConfigWindow(this);
        aboutWindow = new AboutWindow();
        dependenciesWindow = new DependenciesWindow();
        runHistoryWindow = new RunHistoryWindow();
        ChangelogWindow = new ChangelogWindow();
        LiveFateWindow = new LiveFateWindow(this) { IsOpen = Configuration.ShowLivePopout };

        WindowSystem.AddWindow(mainWindow);
        WindowSystem.AddWindow(configWindow);
        WindowSystem.AddWindow(aboutWindow);
        WindowSystem.AddWindow(dependenciesWindow);
        WindowSystem.AddWindow(runHistoryWindow);
        WindowSystem.AddWindow(ChangelogWindow);
        WindowSystem.AddWindow(LiveFateWindow);

        CommandManager.AddHandler(AfgConstants.PrimaryCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggle the FateFrenzy window. /fatefrenzy config | stats | deps | about | pause (pause or resume the run) | target (dump current target's BaseId)."
        });
        CommandManager.AddHandler(AfgConstants.AliasCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Alias for /fatefrenzy."
        });

        PluginInterface.UiBuilder.Draw += OnDrawUi;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        Svc.Framework.Update += OnFrameworkUpdate;
    }

    // vnavmesh/BossMod run their obstacle-map and pathfind IPC on fire-and-forget Tasks we never get a
    // handle to (we only see a TaskStatus), so we can't ObserveLeak them. When one faults — e.g. a bitmap
    // build issued while the zone navmesh is still creating — its exception reaches the finalizer as
    // unobserved and gets rethrown as log noise. Mark only those (matched by the vnavmesh stack) observed.
    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        if (e.Observed) return;
        if (e.Exception.ToString().Contains("Navmesh.IPCProvider"))
        {
            e.SetObserved();
            Log.Debug($"[FateFrenzy] Observed vnavmesh IPC task fault: {e.Exception.GetBaseException().Message}");
        }
    }

    public void Dispose()
    {
        Controller.StopTelemetry();

        TaskScheduler.UnobservedTaskException -= unobservedTaskHandler;

        Svc.Framework.Update -= OnFrameworkUpdate;

        PluginInterface.UiBuilder.Draw -= OnDrawUi;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;

        WindowSystem.RemoveAllWindows();
        mainWindow.Dispose();
        configWindow.Dispose();
        aboutWindow.Dispose();
        dependenciesWindow.Dispose();
        runHistoryWindow.Dispose();
        ChangelogWindow.Dispose();
        LiveFateWindow.Dispose();

        CommandManager.RemoveHandler(AfgConstants.PrimaryCommand);
        CommandManager.RemoveHandler(AfgConstants.AliasCommand);

        gmAlertWatcher.Dispose();
        partyInviteWatcher.Dispose();
        dutyWatcher.Dispose();
        discordChatWatcher.Dispose();
        autoLoginWatcher.Dispose();
        remoteControlService.Dispose();
        Together.Dispose();
        IpcProvider.Dispose();

        CLibMain.Dispose();
        ECommonsMain.Dispose();
    }

    private void OnCommand(string command, string args)
    {
        var trimmed = args.Trim();
        if (trimmed.Equals("config", StringComparison.OrdinalIgnoreCase))
            ToggleConfigUi();
        else if (trimmed.Equals("about", StringComparison.OrdinalIgnoreCase))
            ToggleAboutUi();
        else if (trimmed.Equals("deps", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("dependencies", StringComparison.OrdinalIgnoreCase))
            ToggleDependenciesUi();
        else if (trimmed.Equals("stats", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("history", StringComparison.OrdinalIgnoreCase))
            ToggleHistoryUi();
        else if (trimmed.Equals("changelog", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("notes", StringComparison.OrdinalIgnoreCase))
            ToggleChangelogUi();
        else if (trimmed.Equals("tutorial", StringComparison.OrdinalIgnoreCase))
        {
            mainWindow.IsOpen = true;
            Tutorial.Start();
        }
        else if (trimmed.Equals("pause", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("resume", StringComparison.OrdinalIgnoreCase))
            Controller.TogglePause();
        else if (trimmed.Equals("target", StringComparison.OrdinalIgnoreCase))
            TargetDumper.Dump();
        else if (trimmed.Equals("start", StringComparison.OrdinalIgnoreCase))
        {
            _ = Svc.Framework.RunOnFrameworkThread(() =>
            {
                var zonesToRun = ZoneSelection.ResolveStartList(Configuration);
                if (zonesToRun.Count > 0)
                {
                    Log.Info("[FateFrenzy] Start command received. Running FATE grind...");
                    Controller.RunAll(zonesToRun);
                }
                else
                {
                    ECommons.DalamudServices.Svc.Chat.PrintError("[FateFrenzy] Cannot start: no zones selected in configuration.");
                }
            });
        }
        else if (trimmed.Equals("stop", StringComparison.OrdinalIgnoreCase))
        {
            _ = Svc.Framework.RunOnFrameworkThread(() =>
            {
                Log.Info("[FateFrenzy] Stop command received. Stopping FATE grind...");
                Controller.Stop();
            });
        }
        else
            ToggleMainUi();
    }

    public void ToggleMainUi() => mainWindow.Toggle();
    public void ToggleConfigUi() => configWindow.Toggle();
    public void ToggleAboutUi() => aboutWindow.Toggle();
    public void ToggleDependenciesUi() => dependenciesWindow.Toggle();
    public void ToggleHistoryUi() => runHistoryWindow.Toggle();
    public void ToggleChangelogUi() => ChangelogWindow.Toggle();

    private void OnDrawUi()
    {
        Tutorial.BeginFrame();
        WindowSystem.Draw();
        Tutorial.Draw(this);
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        var isLoggedIn = Svc.ClientState.IsLoggedIn;

        if (!isLoggedIn)
        {
            SharedFateTracker.ClearCache();
            if (Controller.SessionSnapshot is not null)
            {
                Log.Warning("[FateFrenzy] Player logged out while session was active! Aborting tasks.");
                clib.Services.Svc.Automation.Stop();
                Controller.AbortOnDisconnect();
            }
            isAutoResumePending = false;
        }
        else // isLoggedIn is true
        {
            FateFrenzy.Core.VoucherTrading.SharedAccountCoordinator.Heartbeat();

            if (Configuration.AutoResumeAfterDisconnect && Svc.Objects.LocalPlayer is not null && Controller.SessionSnapshot is null && !Controller.WasStoppedManually)
            {
                if (!isAutoResumePending)
                {
                    Log.Info("[FateFrenzy] Player character loaded. Starting 10-second auto-resume timer...");
                    isAutoResumePending = true;
                    loginTime = Environment.TickCount64;
                }
                else
                {
                    if (Environment.TickCount64 - loginTime >= 10000)
                    {
                        isAutoResumePending = false;
                        var zonesToRun = ZoneSelection.ResolveStartList(Configuration);
                        Log.Info($"[FateFrenzy] Auto-resume resolving selected zones. Found: {zonesToRun.Count} zone(s) selected.");
                        if (zonesToRun.Count > 0)
                        {
                            Log.Info("[FateFrenzy] Auto-starting after login/startup...");
                            Controller.RunAll(zonesToRun);
                        }
                        else
                        {
                            Log.Warning("[FateFrenzy] Auto-resume aborted: no zones selected in configuration.");
                            Controller.WasStoppedManually = true; // prevent infinite loop
                        }
                    }
                }
            }
            else
            {
                isAutoResumePending = false;
            }
        }
    }
}
