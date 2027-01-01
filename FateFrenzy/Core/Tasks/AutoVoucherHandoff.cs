using clib.TaskSystem;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using ECommons;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.GameHelpers;
using FateFrenzy.Core.Game.Ops;
using FateFrenzy.Core.Ipc;
using FateFrenzy.Core.VoucherTrading;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace FateFrenzy.Core.Tasks;

public sealed class AutoVoucherHandoff(string partnerName) : AutoCommon
{
    private readonly string partnerName = partnerName;

    private const uint MorDhonaTerritoryId = 156;

    // Mor Dhona (Territory 156, SizeFactor 100) Revenant's Toll — flat walkable floor right outside Edelina
    // Map (X: 22.1, Y: 4.8) -> World X = 31.0f, Y = 31.0f, Z = -834.0f (same verified floor as AutoMountExchange)
    private static readonly Vector3 MeetingSpotWorldPos = new(31.0f, 31.0f, -834.0f);

    private const int TeleportWatchdogMs = 60_000;
    private const int MoveWatchdogMs = 120_000;
    private const int PartnerWaitMs = 300_000; // 5 min — allows partner to finish an active FATE + world travel + TP
    private const int TradeTimeoutMs = 90_000;
    private const float TradeApproachMaxDist = 2.4f;

    // Signature matches Dropbox's working OfferItemTrade hook:
    // SafeOfferItemTrade(tradeAddress, slot, type)
    [UnmanagedFunctionPointer(CallingConvention.ThisCall)]
    private delegate void OfferItemTradeDelegate(nint agentTrade, ushort slot, InventoryType type);
    private static OfferItemTradeDelegate? offerItemTrade;
    private static bool sigScanned;

    private static void EnsureSigScan()
    {
        if (sigScanned) return;
        sigScanned = true;
        try
        {
            var addr = Svc.SigScanner.ScanText("48 89 6C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 83 B9 ?? ?? ?? ?? ?? 41 8B F0");
            if (addr != nint.Zero)
            {
                offerItemTrade = Marshal.GetDelegateForFunctionPointer<OfferItemTradeDelegate>(addr);
                Svc.Log.Info("[FateFrenzy] OfferItemTrade function scanned successfully.");
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[FateFrenzy] Could not scan OfferItemTrade signature.");
        }
    }

    protected override async Task Execute()
    {
        EnsureSigScan();
        var isSupplier = Plugin.Cfg.MountRole == MountAutomationRole.Supplier;
        var voucherId = Plugin.Cfg.MountTargetVoucherId;
        var initialVouchers = CurrentVoucherCount(voucherId);
        var transferQty = Math.Max(Plugin.Cfg.MountSupplierThreshold, initialVouchers);

        Diag($"AutoVoucherHandoff started with partner '{partnerName}' at Mor Dhona (near Edelina). Role: {Plugin.Cfg.MountRole}, Current vouchers: {initialVouchers}");

        try
        {
            // Safety: revive if KO and wait out any residual combat before attempting world travel / teleport
            await EnsureSafeToTravel();
            if (CancelToken.IsCancellationRequested) return;

            // 0. Ensure BOTH characters are on the same World (Master Seller's Home World) BEFORE travelling to Mor Dhona
            var meetingWorld = ResolveMeetingWorld(isSupplier);
            if (!string.IsNullOrEmpty(meetingWorld))
            {
                var curWorld = Svc.Objects.LocalPlayer?.CurrentWorld.ValueNullable?.Name.ToString() ?? string.Empty;
                if (!curWorld.Equals(meetingWorld, StringComparison.OrdinalIgnoreCase))
                {
                    Svc.Chat.Print($"[FateFrenzy] Traveling to meeting world '{meetingWorld}' before meeting {partnerName} in Mor Dhona...");
                    var arrived = false;
                    await RunWithStatusPinned($"Traveling to {meetingWorld}",
                        async () => arrived = await TravelToWorld(meetingWorld, "handoff-world-travel"));

                    if (!arrived && Svc.Condition[ConditionFlag.Unconscious])
                    {
                        await ReviveIfDead();
                        await RunWithStatusPinned($"Traveling to {meetingWorld} (retry)",
                            async () => arrived = await TravelToWorld(meetingWorld, "handoff-world-travel-retry"));
                    }

                    ErrorIf(!arrived, $"Could not travel to meeting world '{meetingWorld}' within timeout.");
                }
            }

            Svc.Chat.Print($"[FateFrenzy] Travelling to Mor Dhona to trade vouchers with {partnerName}...");

            // 1. Travel to Mor Dhona (with KO recovery retry)
            if (Svc.ClientState.TerritoryType != MorDhonaTerritoryId)
            {
                await EnsureSafeToTravel();
                var reached = false;
                await RunWithStatusPinned("Teleporting to Mor Dhona",
                    async () => reached = await TeleportToTerritory(MorDhonaTerritoryId, MeetingSpotWorldPos, "handoff-teleport", TeleportWatchdogMs));

                if (!reached && Svc.Condition[ConditionFlag.Unconscious])
                {
                    await ReviveIfDead();
                    await RunWithStatusPinned("Teleporting to Mor Dhona (retry)",
                        async () => reached = await TeleportToTerritory(MorDhonaTerritoryId, MeetingSpotWorldPos, "handoff-teleport-retry", TeleportWatchdogMs));
                }

                ErrorIf(!reached, $"Could not reach Mor Dhona (still in {Svc.ClientState.TerritoryType}).");
            }

            await WaitForNavmeshReady(60_000);
            if (CancelToken.IsCancellationRequested) return;

            // Dismount before walking so we stay on foot and ready for /trade
            if (Svc.Condition[ConditionFlag.Mounted])
                await RunCancellable(new MoveOp(o => o.DismountNow()), 15_000, "handoff-dismount");

            // 2. Resolve standable ground position near Edelina in Revenant's Toll (generous vertical range)
            var floorPos = NavmeshIPC.Instance.NearestPointReachable(MeetingSpotWorldPos, 20f, 40f) ?? MeetingSpotWorldPos;

            // If partner is ALREADY in Mor Dhona render range, walk straight to them instead of the meeting spot!
            var earlyPartner = FindPartnerObject();
            if (earlyPartner != null)
            {
                Diag($"Partner '{partnerName}' already visible in Mor Dhona ({Vector3.Distance(earlyPartner.Position, Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero):F1}m away); walking directly to partner.");
                await ApproachPartnerIfNeeded(earlyPartner, TradeApproachMaxDist);
            }
            else if (Vector3.Distance(Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero, floorPos) > 3.0f)
            {
                for (var attempt = 1; attempt <= 2 && !CancelToken.IsCancellationRequested; attempt++)
                {
                    if (FindPartnerObject() != null) break;
                    if (Vector3.Distance(Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero, floorPos) <= 3.5f) break;

                    MoveOp? move = null;
                    await RunWithStatusPinned("Moving to Mor Dhona meeting spot", async () =>
                    {
                        var cfgMove = Vector3.Distance(Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero, floorPos) > 14f
                            ? MovementConfig.Everything.WithTolerance(2.5f)
                            : MovementConfig.GroundMove.WithTolerance(2.0f);
                        move = new MoveOp(o => o.Move(MorDhonaTerritoryId, floorPos,
                            cfgMove,
                            allowTeleportIfFaster: false,
                            stopCondition: () => FindPartnerObject() != null,
                            allowAethernetWithinTerritory: false));
                        await RunCancellable(move, MoveWatchdogMs, $"handoff-meeting-walk#{attempt}", StuckDetector.IdleStallAbort(StuckDetector.IdleStallTimeoutMs));
                    });
                    if (move?.Fault is not null)
                    {
                        Warn($"AutoVoucherHandoff meeting move#{attempt} faulted: {move.Fault.Message}");
                        await WaitForNavmeshReady(30_000);
                        await DelayMs(1000);
                    }
                }
            }

            // 3. Signal heartbeat that we are in Mor Dhona and ready for trade
            SharedAccountCoordinator.Heartbeat(isReadyForTrade: true);

            // 4. Wait for partner to arrive in Mor Dhona (generous 5-min window for late arrivals finishing a FATE)
            Status = $"Waiting for {partnerName} in Mor Dhona";
            var deadline = Environment.TickCount64 + PartnerWaitMs;
            IPlayerCharacter? partnerObj = null;

            while (Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
            {
                SharedAccountCoordinator.Heartbeat(isReadyForTrade: true);
                partnerObj = FindPartnerObject();

                // As soon as partner is visible ANYWHERE in Mor Dhona render range, break and walk to them!
                if (partnerObj != null)
                {
                    var dist = Vector3.Distance(partnerObj.Position, Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero);
                    Diag($"Partner '{partnerName}' detected in Mor Dhona at {dist:F1}m; approaching for trade.");
                    break;
                }

                await DelayMs(1000);
            }

            if (partnerObj == null)
            {
                Diag($"Partner '{partnerName}' did not arrive in Mor Dhona within {PartnerWaitMs / 1000}s; aborting.");
                return;
            }

            // 5. Walk right up to partner on foot (even if they are across Revenant's Toll)
            await ApproachPartnerIfNeeded(partnerObj, TradeApproachMaxDist);

            // 6. Initiate / Wait for Trade window — continuously re-approaching if partner moves or stopped > 2.4m away!
            // Let Supplier initiate trade first to avoid both accounts spamming /trade simultaneously
            var tradeDeadline = Environment.TickCount64 + TradeTimeoutMs;
            var startedWaitingAt = Environment.TickCount64;

            Status = isSupplier ? $"Initiating trade with {partnerName}" : $"Waiting for {partnerName} to initiate trade";

            while (Environment.TickCount64 < tradeDeadline && !CancelToken.IsCancellationRequested)
            {
                if (Svc.Condition[ConditionFlag.TradeOpen]) break;

                SharedAccountCoordinator.Heartbeat(isReadyForTrade: true);

                // Always re-resolve live partner object so Position & Address are never stale
                partnerObj = FindPartnerObject();
                if (partnerObj == null)
                {
                    Status = $"Waiting for {partnerName} to come into range";
                    await DelayMs(1000);
                    continue;
                }

                var dist = Vector3.Distance(partnerObj.Position, Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero);
                if (dist > TradeApproachMaxDist)
                {
                    Diag($"Partner '{partnerName}' is {dist:F1}m away (> {TradeApproachMaxDist:F1}m); walking closer for trade.");
                    await ApproachPartnerIfNeeded(partnerObj, TradeApproachMaxDist);
                    continue;
                }

                // Close enough (<= 2.4m)! Ensure dismounted before /trade
                if (Svc.Condition[ConditionFlag.Mounted])
                {
                    await RunCancellable(new MoveOp(o => o.DismountNow()), 10_000, "handoff-trade-dismount");
                    await DelayMs(400);
                }

                var shouldSendTrade = isSupplier || (Environment.TickCount64 - startedWaitingAt >= 12_000);
                if (shouldSendTrade)
                {
                    if (Svc.Targets.Target?.Address != partnerObj.Address)
                        Svc.Targets.Target = partnerObj;
                    await DelayMs(200);
                    Chat.SendMessage("/trade <t>");
                    await DelayMs(2000);
                }
                else
                {
                    await DelayMs(1000);
                }
            }

            if (!Svc.Condition[ConditionFlag.TradeOpen])
            {
                Diag("Trade window did not open within timeout.");
                return;
            }

            Status = "Trade window open — executing exchange";
            await DelayMs(1500);

            // 7. Trade flow logic
            if (isSupplier)
            {
                Status = "Offering vouchers into trade...";
                var offered = await OfferVouchersIntoTrade(voucherId, transferQty);
                if (!offered)
                {
                    Diag("No vouchers could be offered into trade; cancelling trade.");
                    CancelTrade();
                    return;
                }

                await DelayMs(1000);

                // Supplier locks in offer once items are placed in trade slots
                Status = "Locking in trade offer...";
                ClickTradeAddonButton();
                await DelayMs(1000);

                var selfLockDeadline = Environment.TickCount64 + 10_000;
                while (!TradeDetectionManager.SelfReadyForTrade && Environment.TickCount64 < selfLockDeadline && Svc.Condition[ConditionFlag.TradeOpen])
                {
                    ClickTradeAddonButton();
                    await DelayMs(1000);
                }

                // Wait for partner (MasterSeller) to lock in
                Status = "Waiting for partner to lock trade...";
                var waitPartnerDeadline = Environment.TickCount64 + 40_000;
                while (!TradeDetectionManager.PartnerReadyForTrade && Environment.TickCount64 < waitPartnerDeadline && Svc.Condition[ConditionFlag.TradeOpen] && !CancelToken.IsCancellationRequested)
                {
                    await DelayMs(500);
                }

                if (!TradeDetectionManager.PartnerReadyForTrade)
                {
                    Diag("Partner did not lock in trade within timeout; cancelling.");
                    CancelTrade();
                    return;
                }

                // Both have locked in! Confirm trade
                Status = "Confirming trade...";
                var waitConfirmDeadline = Environment.TickCount64 + 20_000;
                while (Svc.Condition[ConditionFlag.TradeOpen] && Environment.TickCount64 < waitConfirmDeadline && !CancelToken.IsCancellationRequested)
                {
                    if (ShopInteraction.SelectYesnoOpen())
                    {
                        Diag("Clicking Yes on trade confirmation dialog.");
                        ShopInteraction.ClickSelectYesno();
                        await DelayMs(1000);
                    }
                    else
                    {
                        ClickTradeAddonButton();
                        await DelayMs(1000);
                    }
                }
            }
            else
            {
                // MasterSeller side: MUST NOT click Trade until partner has offered items and locked in!
                Status = "Awaiting vouchers from supplier...";
                var waitOfferDeadline = Environment.TickCount64 + 60_000;
                while (Svc.Condition[ConditionFlag.TradeOpen] && Environment.TickCount64 < waitOfferDeadline && !CancelToken.IsCancellationRequested)
                {
                    if (TradeDetectionManager.PartnerReadyForTrade)
                    {
                        Diag("Partner is ready with trade offer (PartnerReadyForTrade == true).");
                        break;
                    }
                    await DelayMs(500);
                }

                if (!TradeDetectionManager.PartnerReadyForTrade)
                {
                    Diag("Partner never locked in trade offer within timeout; cancelling.");
                    CancelTrade();
                    return;
                }

                // MasterSeller locks in offer
                Status = "Locking in trade offer...";
                ClickTradeAddonButton();
                await DelayMs(1000);

                var selfLockDeadline = Environment.TickCount64 + 10_000;
                while (!TradeDetectionManager.SelfReadyForTrade && Environment.TickCount64 < selfLockDeadline && Svc.Condition[ConditionFlag.TradeOpen])
                {
                    ClickTradeAddonButton();
                    await DelayMs(1000);
                }

                // Both have locked in! Confirm trade
                Status = "Confirming trade...";
                var finalizeDeadline = Environment.TickCount64 + 20_000;
                while (Svc.Condition[ConditionFlag.TradeOpen] && Environment.TickCount64 < finalizeDeadline && !CancelToken.IsCancellationRequested)
                {
                    if (ShopInteraction.SelectYesnoOpen())
                    {
                        Diag("Clicking Yes on trade confirmation dialog.");
                        ShopInteraction.ClickSelectYesno();
                        await DelayMs(1000);
                    }
                    else
                    {
                        ClickTradeAddonButton();
                        await DelayMs(1000);
                    }
                }
            }

            // Wait for trade window to close
            var closeDeadline = Environment.TickCount64 + 5000;
            while (Svc.Condition[ConditionFlag.TradeOpen] && Environment.TickCount64 < closeDeadline)
            {
                await DelayMs(200);
            }

            // Wait for inventory update if we are MasterSeller
            if (Plugin.Cfg.MountRole is MountAutomationRole.MasterSeller or MountAutomationRole.Solo)
            {
                var waitDeadline = Environment.TickCount64 + 4000;
                while (CurrentVoucherCount(voucherId) < 500 && Environment.TickCount64 < waitDeadline)
                {
                    await DelayMs(300);
                }
            }

            var finalVouchers = CurrentVoucherCount(voucherId);
            Svc.Chat.Print($"[FateFrenzy] Voucher trade with {partnerName} finished! Vouchers: before={initialVouchers}, after={finalVouchers}.");
            if (Plugin.Cfg.MountRole is MountAutomationRole.MasterSeller or MountAutomationRole.Solo && finalVouchers >= 500)
            {
                Svc.Chat.Print("[FateFrenzy] Reached 500 vouchers! Proceeding directly to Edelina for Mount Exchange.");
            }
            await DelayMs(1000);
        }
        finally
        {
            SharedAccountCoordinator.Heartbeat(isReadyForTrade: false);
        }
    }

    private IPlayerCharacter? FindPartnerObject()
    {
        var cleanName = partnerName.Split('@', 2)[0].Trim();
        if (string.IsNullOrEmpty(cleanName)) return null;

        return Svc.Objects.OfType<IPlayerCharacter>()
            .FirstOrDefault(p => p.Name.ToString().Equals(cleanName, StringComparison.OrdinalIgnoreCase));
    }

    private async Task ApproachPartnerIfNeeded(IPlayerCharacter partner, float maxDist)
    {
        var localPos = Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero;
        if (Vector3.Distance(partner.Position, localPos) <= maxDist)
            return;

        if (Svc.Condition[ConditionFlag.Mounted])
            await RunCancellable(new MoveOp(o => o.DismountNow()), 15_000, "handoff-approach-dismount");

        Status = $"Walking to {partnerName}";
        var targetPos = NavmeshIPC.Instance.NearestPointReachable(partner.Position, 5f, 10f) ?? partner.Position;
        var approach = new MoveOp(o => o.Move(MorDhonaTerritoryId, targetPos,
            MovementConfig.GroundMove.WithTolerance(1.5f),
            allowTeleportIfFaster: false,
            stopCondition: () =>
            {
                if (Svc.Condition[ConditionFlag.TradeOpen]) return true;
                var live = FindPartnerObject();
                var me = Svc.Objects.LocalPlayer;
                return live != null && me != null && Vector3.Distance(live.Position, me.Position) <= 1.8f;
            },
            allowAethernetWithinTerritory: false));
        await RunCancellable(approach, 30_000, "approach-partner", StuckDetector.IdleStallAbort(StuckDetector.IdleStallTimeoutMs));
    }

    private async Task EnsureSafeToTravel()
    {
        await ReviveIfDead();

        if (!Svc.Condition[ConditionFlag.InCombat]) return;

        Status = "Waiting for combat to end before traveling";
        Diag("InCombat detected before voucher handoff travel; waiting for combat to clear.");
        var combatDeadline = Environment.TickCount64 + 60_000;
        while (Svc.Condition[ConditionFlag.InCombat] && Environment.TickCount64 < combatDeadline && !CancelToken.IsCancellationRequested)
        {
            if (Svc.Condition[ConditionFlag.Unconscious])
            {
                await ReviveIfDead();
                return;
            }
            await DelayMs(500);
        }
    }

    private async Task ReviveIfDead()
    {
        if (!Svc.Condition[ConditionFlag.Unconscious]) return;

        Diag("Character is unconscious; reviving before continuing voucher handoff.");
        try
        {
            GameMain.ExecuteCommand(200, 8, 0, 0, 0);
        }
        catch { }

        var deadline = Environment.TickCount64 + 30_000;
        while (Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
        {
            var stillKO = Svc.Condition[ConditionFlag.Unconscious];
            var transitioning = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
            if (!stillKO && !transitioning)
            {
                await DelayMs(1000);
                break;
            }
            await DelayMs(250);
        }
    }

    private readonly struct VoucherSlotInfo(InventoryType bag, ushort slot, int quantity)
    {
        public readonly InventoryType Bag = bag;
        public readonly ushort Slot = slot;
        public readonly int Quantity = quantity;
    }

    private static unsafe List<VoucherSlotInfo> FindVoucherSlots(uint voucherId)
    {
        var list = new List<VoucherSlotInfo>();
        var im = InventoryManager.Instance();
        if (im == null) return list;

        InventoryType[] bags = [
            InventoryType.Inventory1,
            InventoryType.Inventory2,
            InventoryType.Inventory3,
            InventoryType.Inventory4
        ];

        foreach (var bag in bags)
        {
            var container = im->GetInventoryContainer(bag);
            if (container == null) continue;

            for (ushort slot = 0; slot < container->Size; slot++)
            {
                var item = container->GetInventorySlot(slot);
                if (item != null && item->ItemId == voucherId && item->Quantity > 0)
                {
                    list.Add(new VoucherSlotInfo(bag, slot, item->Quantity));
                }
            }
        }
        return list;
    }

    private static unsafe nint GetTradeAgent()
    {
        var agentModule = UIModule.Instance()->GetAgentModule();
        if (agentModule == null) return nint.Zero;

        var tradeAgent = agentModule->GetAgentByInternalId(AgentId.Trade);
        if (tradeAgent == null)
            tradeAgent = agentModule->GetAgentByInternalId((AgentId)36);

        // Dropbox Memory.SafeOfferItemTrade passes AgentTrade + 40 (the OfferItemTrade interface offset)
        return tradeAgent != null ? (nint)tradeAgent + 40 : nint.Zero;
    }

    private static unsafe bool TrySubmitInputNumeric(int quantity)
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("InputNumeric", out var numAddon) && GenericHelpers.IsAddonReady(numAddon))
        {
            Callback.Fire(numAddon, true, quantity);
            return true;
        }
        return false;
    }

    private async Task<bool> OfferVouchersIntoTrade(uint voucherId, int transferQty)
    {
        EnsureSigScan();
        if (offerItemTrade == null)
        {
            Svc.Log.Error("[FateFrenzy] Could not offer vouchers: offerItemTrade function pointer is null.");
            return false;
        }

        var slots = FindVoucherSlots(voucherId);
        if (slots.Count == 0)
        {
            Diag($"No vouchers (ID {voucherId}) found in bags.");
            return false;
        }

        var remainingToOffer = transferQty;
        var anyOffered = false;

        foreach (var slotInfo in slots)
        {
            if (remainingToOffer <= 0) break;

            var offerQty = Math.Min(slotInfo.Quantity, remainingToOffer);
            Diag($"Offering {offerQty}x vouchers from bag {slotInfo.Bag} slot {slotInfo.Slot} into trade.");
            await Svc.Framework.RunOnTick(() =>
            {
                var tradeAgent = GetTradeAgent();
                if (tradeAgent != nint.Zero)
                    offerItemTrade(tradeAgent, slotInfo.Slot, slotInfo.Bag);
            });
            await DelayMs(300);

            // If the item stack in this slot is > 1, FFXIV opens the InputNumeric addon
            if (slotInfo.Quantity > 1)
            {
                var numericDeadline = Environment.TickCount64 + 4000;
                var submitted = false;
                while (Environment.TickCount64 < numericDeadline && !CancelToken.IsCancellationRequested)
                {
                    var ok = false;
                    await Svc.Framework.RunOnTick(() => ok = TrySubmitInputNumeric(offerQty));
                    if (ok)
                    {
                        Diag($"InputNumeric open: submitted quantity {offerQty} via Callback.");
                        submitted = true;
                        await DelayMs(600);
                        break;
                    }
                    await DelayMs(100);
                }

                if (!submitted)
                {
                    Diag("InputNumeric dialog was not detected or ready within timeout.");
                }
            }

            remainingToOffer -= offerQty;
            anyOffered = true;
            await DelayMs(500);
        }

        return anyOffered;
    }

    private static unsafe void ClickTradeAddonButton()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("Trade", out var addon) && GenericHelpers.IsAddonReady(addon))
        {
            if (addon->UldManager.NodeListCount > 3 && addon->UldManager.NodeList[3] != null)
            {
                var tradeBtn = (AtkComponentButton*)addon->UldManager.NodeList[3]->GetComponent();
                if (tradeBtn != null && !tradeBtn->IsEnabled) return;
            }
            Callback.Fire(addon, true, 0);
        }
    }

    private static unsafe void CancelTrade()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("Trade", out var addon) && GenericHelpers.IsAddonReady(addon))
        {
            Callback.Fire(addon, true, 1);
        }
    }

    private static unsafe int CurrentVoucherCount(uint voucherItemId)
    {
        var im = InventoryManager.Instance();
        return im != null ? im->GetInventoryItemCount(voucherItemId, false, false, false) : 0;
    }

    private string ResolveMeetingWorld(bool isSupplier)
    {
        // Always meet on Master Seller's Home World so Master Seller is already home for Retainer listing afterwards.
        if (!isSupplier)
        {
            return Svc.Objects.LocalPlayer?.HomeWorld.ValueNullable?.Name.ToString() ?? string.Empty;
        }

        var partners = SharedAccountCoordinator.GetActivePartners(Plugin.Cfg.MountPartnerNames);
        var master = partners.FirstOrDefault(p => p.CharacterName.Equals(partnerName, StringComparison.OrdinalIgnoreCase))
                  ?? partners.FirstOrDefault(p => p.Role == MountAutomationRole.MasterSeller);

        if (master != null && !string.IsNullOrEmpty(master.WorldName))
            return master.WorldName;

        return Svc.Objects.LocalPlayer?.HomeWorld.ValueNullable?.Name.ToString() ?? string.Empty;
    }
}
