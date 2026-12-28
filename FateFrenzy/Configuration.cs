using FateFrenzy.Core.Modes;
using Dalamud.Configuration;
using ECommons.Throttlers;

namespace FateFrenzy;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }

    public bool AutoShowOnLogin { get; set; } = false;
    public bool RelicModeEnabled { get; set; } = false;

    // Auto-Max Shared FATEs (60/60) mode — user can choose any combination of 1, 2, or all 3 expansions.
    public bool SharedFateAutoMaxEnabled { get; set; } = false;
    public bool SharedFateIncludeShB { get; set; } = false;
    public bool SharedFateIncludeEW { get; set; } = false;
    public bool SharedFateIncludeDT { get; set; } = true;

    public List<uint> SelectedZones { get; set; } = [];

    // Legacy enum for migration; ModeId is the source of truth.
    public GrindMode Mode { get; set; } = GrindMode.MaxGemstones;
    public string ModeId { get; set; } = "";

    [Newtonsoft.Json.JsonIgnore]
    public IFateGrindMode ActiveMode
    {
        get
        {
            if (string.IsNullOrEmpty(ModeId))
                ModeId = FateGrindModes.IdForLegacy(Mode);
            return FateGrindModes.GetById(ModeId) ?? FateGrindModes.Default;
        }
    }

    public int TargetFateCount { get; set; } = 30;
    public int TargetGemstoneCount { get; set; } = 1500;
    public int TargetMinutes { get; set; } = 60;

    public string CombatPresetName { get; set; } = Core.AfgConstants.BundledCombatPresetName;

    public string RotationPlugin { get; set; } = "RotationSolver"; // Any / Wrath / RotationSolver / BossMod / BossModReborn
    public string DodgingPlugin { get; set; } = "BossModReborn"; // Any / BossMod / BossModReborn / None

    public bool EnableMultiZone { get; set; } = false;
    public bool EnableWorldRotation { get; set; } = false;
    public string WorldRotationList { get; set; } = "Halicarnassus, Cuchulainn, Golem, Kraken, Maduin, Marilith, Rafflesia, Seraph";
    public string BlacklistedZones { get; set; } = "";
    public string BlacklistedFates { get; set; } = "";
    public int NumberOfInstances { get; set; } = 3;

    public string ChocoboStance { get; set; } = "Healer"; // Healer / Attacker / Defender / Free / Follow / None
    public bool BuyGysahlGreens { get; set; } = true;

    public int MinTimeRemainingSec { get; set; } = 120;
    public int MaxProgressPct { get; set; } = 90;

    public bool SwapZonesWhenEmpty { get; set; } = true;
    public bool ShowLivePopout { get; set; } = false;

    // Auto-restart on fault, bounded by MaxConsecutiveStateErrors.
    public bool AutoResumeOnFault { get; set; } = true;

    public bool AutoResumeAfterDisconnect { get; set; } = true;
    public bool WasRunningBeforeDisconnect { get; set; } = false;
    public bool AutoReloginOnDisconnect { get; set; } = false;
    public bool AutoLoginOnLaunch { get; set; } = false;
    public string AutoLoginWorldName { get; set; } = "";
    public string AutoLoginCharacterName { get; set; } = "";

    public bool AutoPauseInContent { get; set; } = true;

    public HashSet<uint> BlacklistedFateIds { get; set; } = [1831, 1832, 1914, 1915];

    // Per-FateType blacklist (augments BlacklistedFateIds); key is (int)FateType for stability.
    public Dictionary<int, HashSet<uint>> BlacklistedTypeIds { get; set; } = [];

    public HashSet<int> SkippedFateRules { get; set; } = [];
    public List<FateSortEntry> FateSortOrder { get; set; } = [];

    // Runtime-only; FATEs with bad obstacle maps mid-run (cleared on reload).
    [Newtonsoft.Json.JsonIgnore]
    public HashSet<uint> RuntimeBadObstacleMaps { get; set; } = [];

    public uint TargetTradeItemId { get; set; } = 0;
    public bool TradeOnCap { get; set; } = false;
    // Game-imposed Bicolor cap is 1500.
    public int TradeThreshold { get; set; } = 1500;
    public AfterTradeAction AfterTrade { get; set; } = AfterTradeAction.Resume;

    // What to do once the run's stop condition is met (never fires on manual Stop or a fault).
    public AfterRunAction AfterRun { get; set; } = AfterRunAction.StayLoggedIn;

    // AutoDuty-style Loop Termination & After-Run Slash Commands (all disabled by default).
    public bool TerminationEnabled { get; set; } = false;
    public bool StopAtLevelEnabled { get; set; } = false;
    public int StopAtLevel { get; set; } = 100;
    public bool StopWhenNoRestedXp { get; set; } = false;
    public bool StopWhenInventoryFull { get; set; } = false;
    public bool AfterRunExecuteCommands { get; set; } = false;
    public List<string> AfterRunCommands { get; set; } = [];

    public GemstoneSpendMode SpendMode { get; set; } = GemstoneSpendMode.SpendAll;
    public int SpendGemsAmount { get; set; } = 1000;
    public int BuyQuantityAmount { get; set; } = 10;
    public int KeepGemstonesReserve { get; set; } = 0;

    public bool ApplyClassOnStart { get; set; } = false;
    public List<ClassQueueEntry> ClassQueue { get; set; } = [];
    public AfterClassQueueDone AfterClassQueueDone { get; set; } = AfterClassQueueDone.KeepGrindingOnLast;

    public bool AutoRepair { get; set; } = false;
    public int AutoRepairThresholdPct { get; set; } = 20;
    public RepairMode RepairMode { get; set; } = RepairMode.SelfThenNpc;
    // Preferred repair NPC; null uses the GC mender.
    public RepairNpc? PreferredRepairNpc { get; set; } = null;

    public bool GmAlertStopRun { get; set; } = true;
    public bool GmAlertToast { get; set; } = false;
    public bool GmAlertChat { get; set; } = false;
    public bool GmAlertSound { get; set; } = false;
    public int GmAlertBeepCount { get; set; } = 3;
    public int GmAlertBeepDurationMs { get; set; } = 250;
    public int GmAlertBeepFrequencyHz { get; set; } = 900;
    public bool GmAlertKillGame { get; set; } = false;
    public List<string> GmAlertCommands { get; set; } = [];

    public bool HumanizerEnabled { get; set; } = false;
    public int HumanizerFatesBeforeBreak { get; set; } = 20;
    public int HumanizerBreakMinMinutes { get; set; } = 5;
    public int HumanizerBreakMaxMinutes { get; set; } = 10;
    public int HumanizerPauseMinSec { get; set; } = 3;
    public int HumanizerPauseMaxSec { get; set; } = 8;
    public int HumanizerWanderMinMeters { get; set; } = 25;
    public int HumanizerWanderMaxMeters { get; set; } = 80;
    // TerritoryIds from Core.Zones.CityCatalog; defaults to every expansion's main hub.
    public HashSet<uint> HumanizerCities { get; set; } = [129, 132, 1185, 1205];

    public bool AutoConsume { get; set; } = false;
    // 0 = only re-eat once Well Fed has fully worn off.
    public int AutoConsumeMinMinutes { get; set; } = 3;
    public List<ConsumableEntry> AutoConsumeItems { get; set; } = [];

    public bool DeclinePartyInvites { get; set; } = false;
    public int DeclineInviteDelayMinSec { get; set; } = 2;
    public int DeclineInviteDelayMaxSec { get; set; } = 6;
    public bool DeclineInviteReply { get; set; } = false;
    public PartyInviteReplyChannel DeclineInviteReplyChannel { get; set; } = PartyInviteReplyChannel.Tell;
    public string DeclineInviteReplyMessage { get; set; } = "";

    public bool CompletedTutorial { get; set; } = false;
    public string TutorialLanguage { get; set; } = "en";

    // PetFrenzy-style Update Notes / Changelog
    public bool AutoShowChangelogOnUpdate { get; set; } = true;
    public string LastSeenChangelogVersion { get; set; } = "";

    // Remote Control from Web Tracker (strictly owner-verified characters only)
    public bool AllowRemoteControl { get; set; } = true;

    // FATE Together (Co-Op Group Rooms, 2-8 players)
    public bool TogetherEnabled { get; set; } = false;
    public string TogetherRoomCode { get; set; } = "";
    public string TogetherMemberToken { get; set; } = "";
    public bool TogetherRequireApproval { get; set; } = false;
    public bool TogetherPermanentRoom { get; set; } = true;
    public bool TogetherPreferLeader { get; set; } = false;
    public bool TogetherAutoParty { get; set; } = true;
    public bool TogetherAcceptPartyTeleport { get; set; } = true;
    public bool TogetherStopWhenLeaderStops { get; set; } = false;

    // When false (default), stopping the plugin disables TextAdvance (original behaviour).
    // When true, TextAdvance state is left untouched on stop.
    public bool KeepTextAdvanceOnStop { get; set; } = false;

    // Mount Auto-Exchange & Retainer Market Seller
    public bool MountAutomationEnabled { get; set; } = false;
    public MountAutomationRole MountRole { get; set; } = MountAutomationRole.Solo;
    public uint MountTargetVoucherId { get; set; } = 43961; // Turali Bicolor Gemstone Voucher
    public uint MountTargetItemId { get; set; } = 43590; // Ty'aitya Whistle
    public int MountSupplierThreshold { get; set; } = 250;
    public int MountBuyerThreshold { get; set; } = 500;
    public string MountPartnerNames { get; set; } = "";
    public long MountInitialPrice { get; set; } = 65000000;
    public long MountFloorPrice { get; set; } = 50000000;
    public long MountUndercutAmount { get; set; } = 1;
    public int MountUndercutCheckIntervalMinutes { get; set; } = 30;
    public int MountRetainerIndex { get; set; } = 0;
    public bool MountUsePrivateInn { get; set; } = true;

    // Discord Webhook Notifications
    public bool DiscordNotificationsEnabled { get; set; } = false;
    public string DiscordWebhookUrl { get; set; } = "";
    public bool DiscordNotifyOnTell { get; set; } = true;
    public bool DiscordNotifyOnPartyInvite { get; set; } = true;
    public bool DiscordNotifyOnGmAlert { get; set; } = true;
    public bool DiscordNotifyOnGoalReached { get; set; } = true;
    public bool DiscordNotifyOnRunStopped { get; set; } = false;

    public void Save()
    {
        try
        {
            Plugin.PluginInterface.SavePluginConfig(this);
        }
        catch (Exception ex)
        {
            ECommons.DalamudServices.Svc.Log.Warning(ex, "[FateFrenzy] Failed to save plugin config (Dalamud ReliableFileStorage transient error); continuing safely.");
        }
    }

    public void SaveDebounced()
    {
        if (EzThrottler.Throttle(Core.AfgConstants.ThrottleKeys.Save, Core.AfgConstants.SaveThrottleMs))
            Save();
    }
}
