using clib.TaskSystem;
using Dalamud.Game.ClientState.Conditions;
using ECommons;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using FateFrenzy.Core.External;
using FateFrenzy.Core.Game.Ops;
using FateFrenzy.Core.Ipc;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace FateFrenzy.Core.Tasks;

public sealed class AutoMountExchange : AutoCommon
{
    private const uint MorDhonaTerritoryId = 156;
    private const uint EdelinaEnpcBaseId = 1036913;

    // Mor Dhona (Territory 156, SizeFactor 100) Revenant's Toll — Edelina at Map (X: 22.1, Y: 4.8)
    // World X = (22.1 - 1.0) * 50.0 - 1024 = 31.0f
    // World Y = 31.0f (Revenant's Toll ground elevation)
    // World Z = (4.8 - 1.0) * 50.0 - 1024 = -834.0f
    private static readonly Vector3 EdelinaFallbackWorldPos = new(31.0f, 31.0f, -834.0f);

    private const int TeleportWatchdogMs = 60_000;
    private const int MoveWatchdogMs = 120_000;
    private const int InteractWaitMs = 15_000;
    private const int ShopOpenWaitMs = 15_000;
    private const int SubmenuWaitMs = 15_000;
    private const int ShopListPopulateWaitMs = 5_000;
    private const int ExchangeWaitMs = 25_000;
    private const int SettleDelayMs = 500;

    public bool ExchangeSuccess { get; private set; }
    internal static long LastFailedAtMs { get; set; }

    protected override async Task Execute()
    {
        var targetItemId = Plugin.Cfg.MountTargetItemId;       // 43590 (Ty'aitya Whistle)
        var targetVoucherId = Plugin.Cfg.MountTargetVoucherId; // 43961 (Turali Bicolor Gemstone Voucher)
        const int RequiredVouchers = 500; // Whistle exchange is strictly 500 vouchers

        var currentVouchers = CurrentVoucherCount(targetVoucherId);
        if (currentVouchers < RequiredVouchers)
        {
            Diag($"AutoMountExchange aborted: has {currentVouchers} vouchers, strictly needs {RequiredVouchers}.");
            return;
        }

        Diag($"AutoMountExchange starting: target whistle {targetItemId}, vouchers={currentVouchers}");
        Svc.Chat.Print($"[FateFrenzy] Exchanging {RequiredVouchers} vouchers for Ty'aitya Whistle at Edelina in Mor Dhona...");

        await ReviveIfDead();

        // 1. Travel to Mor Dhona
        if (Svc.ClientState.TerritoryType != MorDhonaTerritoryId)
        {
            var reached = false;
            await RunWithStatusPinned("Teleporting to Mor Dhona",
                async () => reached = await TeleportToTerritory(MorDhonaTerritoryId, EdelinaFallbackWorldPos, "mount-teleport", TeleportWatchdogMs));

            if (!reached && Svc.Condition[ConditionFlag.Unconscious])
            {
                await ReviveIfDead();
                await RunWithStatusPinned("Teleporting to Mor Dhona (retry)",
                    async () => reached = await TeleportToTerritory(MorDhonaTerritoryId, EdelinaFallbackWorldPos, "mount-teleport-retry", TeleportWatchdogMs));
            }

            ErrorIf(!reached, $"Could not reach Mor Dhona (still in {Svc.ClientState.TerritoryType}); aborting mount exchange.");
        }

        await WaitForNavmeshReady(60_000);
        if (CancelToken.IsCancellationRequested) return;

        // 2. Travel to Edelina with retries & explicit move.Fault handling (Mor Dhona supports flying!)
        Dalamud.Game.ClientState.Objects.Types.IGameObject? npc = null;
        for (var attempt = 1; attempt <= 3 && !CancelToken.IsCancellationRequested; attempt++)
        {
            await WaitForNavmeshReady(60_000);
            if (CancelToken.IsCancellationRequested) return;

            npc = RepairOps.FindNearestObjectByBaseId(EdelinaEnpcBaseId)
               ?? Svc.Objects.FirstOrDefault(o => o.Name.ToString().Equals("Edelina", StringComparison.OrdinalIgnoreCase));
            var rawPos = npc?.Position ?? EdelinaFallbackWorldPos;
            var targetPos = NavmeshIPC.Instance.NearestPointReachable(rawPos, 20f, 40f) ?? rawPos;
            var dist = Vector3.Distance(Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero, targetPos);

            if (npc != null && dist <= 3.2f)
                break;

            var moveCfg = dist > 14f
                ? MovementConfig.Everything.WithTolerance(2.5f)
                : MovementConfig.GroundMove.WithTolerance(2.0f);

            MoveOp? move = null;
            await RunWithStatusPinned($"Moving to Edelina ({attempt}/3)", async () =>
            {
                move = new MoveOp(o => o.Move(MorDhonaTerritoryId, targetPos,
                    moveCfg,
                    allowTeleportIfFaster: false,
                    stopCondition: null,
                    allowAethernetWithinTerritory: false));
                await RunCancellable(move, MoveWatchdogMs, $"mount-walk#{attempt}", StuckDetector.IdleStallAbort(StuckDetector.IdleStallTimeoutMs));
            });

            if (move?.Fault is not null)
                Warn($"AutoMountExchange move#{attempt} faulted: {move.Fault.Message}");

            npc = RepairOps.FindNearestObjectByBaseId(EdelinaEnpcBaseId)
               ?? Svc.Objects.FirstOrDefault(o => o.Name.ToString().Equals("Edelina", StringComparison.OrdinalIgnoreCase));

            if (npc != null && Vector3.Distance(Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero, npc.Position) <= 4.0f)
                break;

            Diag($"AutoMountExchange attempt {attempt}/3 did not reach Edelina yet (npcFound={npc != null}, dist={(npc != null ? Vector3.Distance(Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero, npc.Position) : -1f):F1}m); retrying...");
            await DelayMs(1500);
        }

        // 3. Final check & dismount before interacting with Edelina
        npc ??= RepairOps.FindNearestObjectByBaseId(EdelinaEnpcBaseId)
             ?? Svc.Objects.FirstOrDefault(o => o.Name.ToString().Equals("Edelina", StringComparison.OrdinalIgnoreCase));
        ErrorIf(npc is null, "Could not find Edelina in Revenant's Toll.");

        if (Svc.Condition[ConditionFlag.Mounted])
            await RunCancellable(new MoveOp(o => o.DismountNow()), 15_000, "mount-dismount");

        if (Vector3.Distance(Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero, npc!.Position) > 3.0f)
        {
            var step = new MoveOp(o => o.Move(MorDhonaTerritoryId, npc.Position,
                MovementConfig.GroundMove.WithTolerance(2.0f),
                allowTeleportIfFaster: false,
                stopCondition: null,
                allowAethernetWithinTerritory: false));
            await RunCancellable(step, 15_000, "mount-approach");
        }

        var armedTextAdvance = false;
        try
        {
            // Arm TextAdvance (if installed) with talkSkip + requestFill + requestHandin so the
            // Hand Over (Request) window after selecting Ty'aitya Whistle is filled and handed in cleanly.
            armedTextAdvance = TryEnableTextAdvance();

            Status = "Interacting with Edelina";
            var interact = new MoveOp(o => o.Interact(npc!,
                waitUntil: () => AnyEdelinaShopOpen() || ShopInteraction.SelectIconStringOpen() || IsSelectStringOpen(),
                skip: UiSkipOptions.Talk));
            await RunCancellable(interact, InteractWaitMs, "mount-interact");

            ErrorIf(!await WaitUntilTimed(
                    () => AnyEdelinaShopOpen() || ShopInteraction.SelectIconStringOpen() || IsSelectStringOpen() || IsTalkOpen(),
                    ShopOpenWaitMs, "wait-edelina-menu"),
                "Edelina did not open a menu within timeout; aborting.");

            // 5. Navigate Edelina's menu ("Bicolor Gemstone Vouchers") until ShopExchangeItem / ShopExchangeCurrency opens
            if (!AnyEdelinaShopOpen())
            {
                Status = "Opening Bicolor Gemstone Vouchers";
                await NavigateEdelinaMenu(targetVoucherId);
            }

            ErrorIf(!AnyEdelinaShopOpen(),
                "Could not open Edelina's voucher exchange shop.");

            // Allow 1-2 frames for ShopExchangeItem's AtkComponentList item renderers to populate text
            await DelayMs(350);

            // 6. Select & purchase Ty'aitya Whistle (handles both ShopExchangeItem and ShopExchangeCurrency)
            var vouchersBefore = CurrentVoucherCount(targetVoucherId);
            var whistleBefore = CurrentWhistleCount(targetItemId);

            Status = "Selecting Mount Whistle";
            var bought = false;
            var loggedShopDump = false;
            var selectDeadline = Environment.TickCount64 + ShopListPopulateWaitMs;
            while (Environment.TickCount64 < selectDeadline && !CancelToken.IsCancellationRequested)
            {
                if (ShopInteraction.ShopExchangeCurrencyOpen())
                {
                    bought = ShopInteraction.BuyFromCurrencyShop(targetItemId, 1);
                    if (!bought)
                        bought = BuyFromAddonByName(AfgConstants.AddonNames.ShopExchangeCurrency, targetItemId, logDump: !loggedShopDump);
                    loggedShopDump = true;
                }
                else if (IsShopExchangeItemOpen())
                {
                    bought = BuyFromAddonByName("ShopExchangeItem", targetItemId, logDump: !loggedShopDump);
                    loggedShopDump = true;
                }

                if (bought) break;
                await DelayMs(250);
            }

            ErrorIf(!bought,
                $"Mount Whistle (ID {targetItemId}) not found in Edelina's shop.");

            // 7. Complete confirmation dialogs & Hand Over (Request) until whistle is in inventory
            Status = "Handing over vouchers";
            await WaitForExchangeCompletion(targetItemId, targetVoucherId, vouchersBefore, whistleBefore);

            Status = "Closing shop";
            CloseAllEdelinaMenus();
            await DelayMs(SettleDelayMs);

            var whistleAfter = CurrentWhistleCount(targetItemId);
            if (whistleAfter > whistleBefore)
            {
                ExchangeSuccess = true;
                Svc.Chat.Print("[FateFrenzy] Mount Whistle acquired successfully! Preparing Retainer listing...");
            }
            else
            {
                Diag("Mount Whistle not detected in inventory after exchange attempt.");
            }
        }
        finally
        {
            if (!ExchangeSuccess)
                CloseAllEdelinaMenus();
            if (armedTextAdvance)
                DisableTextAdvance();
        }
    }

    private bool TryEnableTextAdvance()
    {
        if (!ExternalPlugins.IsInstalled(ExternalPlugin.TextAdvance)) return false;
        try
        {
            var ok = TextAdvanceIPC.EnableExternalControl(
                AfgConstants.TextAdvanceCallerName,
                talkSkip: true,
                requestFill: true,
                requestHandin: true);
            Diag($"TextAdvance external control armed for mount exchange (ok={ok}).");
            return ok;
        }
        catch (Exception ex)
        {
            Warn($"TextAdvance enable failed: {ex.Message}");
            return false;
        }
    }

    private void DisableTextAdvance()
    {
        try
        {
            TextAdvanceIPC.DisableExternalControl(AfgConstants.TextAdvanceCallerName);
        }
        catch (Exception ex)
        {
            Warn($"TextAdvance disable failed: {ex.Message}");
        }
    }

    private async Task WaitForExchangeCompletion(uint targetItemId, uint targetVoucherId, int vouchersBefore, int whistleBefore)
    {
        var deadline = Environment.TickCount64 + ExchangeWaitMs;
        var lastActionAt = Environment.TickCount64;
        var lastClickAt = 0L;
        var lastTalkAt = 0L;
        var loggedRequestOpen = false;
        var reclickCount = 0;

        while (Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
        {
            if (CurrentWhistleCount(targetItemId) > whistleBefore)
                return;

            var now = Environment.TickCount64;
            var handledDialog = false;

            if (IsShopExchangeItemDialogOpen())
            {
                handledDialog = true;
                lastActionAt = now;
                if (now - lastClickAt >= 700)
                {
                    Diag("ShopExchangeItemDialog open — clicking Exchange.");
                    ClickShopExchangeItemDialog();
                    lastClickAt = now;
                }
            }
            else if (IsShopExchangeCurrencyDialogOpen())
            {
                handledDialog = true;
                lastActionAt = now;
                if (now - lastClickAt >= 700)
                {
                    Diag("ShopExchangeCurrencyDialog open — clicking Exchange.");
                    ClickShopExchangeCurrencyDialog();
                    lastClickAt = now;
                }
            }
            else if (ShopInteraction.SelectYesnoOpen())
            {
                handledDialog = true;
                lastActionAt = now;
                if (now - lastClickAt >= 700)
                {
                    Diag("SelectYesno open — clicking Yes.");
                    ShopInteraction.ClickSelectYesno();
                    lastClickAt = now;
                }
            }
            else if (IsRequestOpen())
            {
                handledDialog = true;
                lastActionAt = now;
                if (!loggedRequestOpen)
                {
                    Diag("Request (Hand Over) window open — letting TextAdvance fill & hand over vouchers.");
                    loggedRequestOpen = true;
                }
                if (now - lastClickAt >= 800 && TryClickRequestHandOver())
                {
                    Diag("Request Hand Over button enabled — clicking Hand Over.");
                    lastClickAt = now;
                }
            }
            else if (IsTalkOpen())
            {
                handledDialog = true;
                lastActionAt = now;
                if (now - lastTalkAt >= 400)
                {
                    ClickTalk();
                    lastTalkAt = now;
                }
            }

            // If no confirm/request dialog appeared for 3s while ShopExchangeItem is still open and vouchers unchanged,
            // retry selecting the whistle once (up to 2 retries total) in case the first click landed mid-transition.
            if (!handledDialog
                && reclickCount < 2
                && now - lastActionAt >= 3_000
                && CurrentVoucherCount(targetVoucherId) >= vouchersBefore
                && AnyEdelinaShopOpen())
            {
                reclickCount++;
                Diag($"No confirm/Request dialog after 3s; retrying shop click (attempt #{reclickCount + 1}).");
                if (IsShopExchangeItemOpen())
                    BuyFromAddonByName("ShopExchangeItem", targetItemId, logDump: false);
                else if (ShopInteraction.ShopExchangeCurrencyOpen())
                    BuyFromAddonByName(AfgConstants.AddonNames.ShopExchangeCurrency, targetItemId, logDump: false);
                lastActionAt = now;
            }

            await DelayMs(200);
        }
    }

    private static bool AnyEdelinaShopOpen()
        => ShopInteraction.ShopExchangeCurrencyOpen() || IsShopExchangeItemOpen();

    private static unsafe bool IsShopExchangeItemOpen()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeItem", out var addon) && GenericHelpers.IsAddonReady(addon);

    private static unsafe bool IsShopExchangeItemDialogOpen()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeItemDialog", out var addon) && GenericHelpers.IsAddonReady(addon);

    private static unsafe bool IsShopExchangeCurrencyDialogOpen()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeCurrencyDialog", out var addon) && GenericHelpers.IsAddonReady(addon);

    private static unsafe bool IsRequestOpen()
        => GenericHelpers.TryGetAddonByName<AddonRequest>("Request", out var addon) && GenericHelpers.IsAddonReady(&addon->AtkUnitBase);

    private static unsafe bool IsTalkOpen()
        => GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var addon) && GenericHelpers.IsAddonReady(&addon->AtkUnitBase);

    private static unsafe void ClickShopExchangeItemDialog()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeItemDialog", out var itemDlg) && GenericHelpers.IsAddonReady(itemDlg))
        {
            var master = new AddonMaster.ShopExchangeItemDialog(itemDlg);
            if (master.ExchangeButton != null && master.ExchangeButton->IsEnabled)
                master.Exchange();
            else
                Callback.Fire(itemDlg, true, 0);
        }
    }

    private static unsafe void ClickShopExchangeCurrencyDialog()
    {
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeCurrencyDialog", out var curDlg) && GenericHelpers.IsAddonReady(curDlg))
        {
            var master = new AddonMaster.ShopExchangeCurrencyDialog(curDlg);
            if (master.ExchangeButton != null && master.ExchangeButton->IsEnabled)
                master.Exchange();
            else
                Callback.Fire(curDlg, true, 0);
        }
    }

    private static unsafe bool TryClickRequestHandOver()
    {
        if (!GenericHelpers.TryGetAddonByName<AddonRequest>("Request", out var reqAddon) || !GenericHelpers.IsAddonReady(&reqAddon->AtkUnitBase))
            return false;

        var master = new AddonMaster.Request(reqAddon);
        if (master.HandOverButton != null && master.IsHandOverEnabled)
        {
            master.HandOver();
            return true;
        }
        return false;
    }

    private static unsafe void ClickTalk()
    {
        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && GenericHelpers.IsAddonReady(&talk->AtkUnitBase))
        {
            new AddonMaster.Talk(talk).Click();
        }
    }

    private static string NormalizeShopName(string s)
        => s.Replace('\u2019', '\'').Replace('\u2018', '\'').Trim();

    private static unsafe bool FindTextInUldManager(AtkUldManager* uld, string targetItemName, out string matchedText, int depth = 0)
    {
        matchedText = string.Empty;
        if (uld == null || depth > 2) return false;

        for (var j = 0; j < uld->NodeListCount; j++)
        {
            var child = uld->NodeList[j];
            if (child == null) continue;

            if (child->Type == NodeType.Text)
            {
                var text = NormalizeShopName(((AtkTextNode*)child)->NodeText.ToString());
                if (!string.IsNullOrEmpty(text) && text.Contains(targetItemName, StringComparison.OrdinalIgnoreCase))
                {
                    matchedText = text;
                    return true;
                }
            }
            else if (depth < 2 && child->Type == NodeType.Component)
            {
                var compNode = (AtkComponentNode*)child;
                if (compNode->Component != null)
                {
                    if (FindTextInUldManager(&compNode->Component->UldManager, targetItemName, out matchedText, depth + 1))
                        return true;
                }
            }
        }
        return false;
    }

    private static unsafe bool TryFindInListsRecursive(AtkUldManager* uld, string addonName, string targetItemName, AtkUnitBase* addon, List<string> seenEntries, int depth = 0)
    {
        if (uld == null || depth > 5) return false;

        for (var n = 0; n < uld->NodeListCount; n++)
        {
            var node = uld->NodeList[n];
            if (node == null || node->Type != NodeType.Component) continue;
            var compNode = (AtkComponentNode*)node;
            if (compNode->Component == null) continue;

            var compType = compNode->Component->GetComponentType();
            if (compType is ComponentType.List or ComponentType.TreeList)
            {
                var list = (AtkComponentList*)compNode->Component;
                var maxRows = Math.Min(list->ListLength, list->AllocatedItemRendererListLength);
                if (maxRows > 0 && list->ItemRendererList != null)
                {
                    for (var row = 0; row < maxRows; row++)
                    {
                        var renderer = list->ItemRendererList[row].AtkComponentListItemRenderer;
                        if (renderer == null) continue;

                        var rowUld = &renderer->AtkComponentButton.AtkComponentBase.UldManager;
                        if (FindTextInUldManager(rowUld, targetItemName, out var matchedText))
                        {
                            var itemIndex = renderer->ListItemIndex >= 0 ? renderer->ListItemIndex : row;
                            Svc.Log.Info($"[FateFrenzy] {addonName} ({compType}, depth={depth}): found '{matchedText}' at row={row} (ListItemIndex={itemIndex}), firing Callback(0, {itemIndex}, 1).");
                            Callback.Fire(addon, true, 0, itemIndex, 1);
                            return true;
                        }

                        // Collect first text per row for diagnostics
                        if (seenEntries.Count < 20 && TryGetFirstText(rowUld, out var sample))
                            seenEntries.Add($"[{row}:{renderer->ListItemIndex}] {sample}");
                    }
                }
            }
            else if (depth < 5)
            {
                if (TryFindInListsRecursive(&compNode->Component->UldManager, addonName, targetItemName, addon, seenEntries, depth + 1))
                    return true;
            }
        }

        return false;
    }

    private static unsafe bool TryGetFirstText(AtkUldManager* uld, out string text, int depth = 0)
    {
        text = string.Empty;
        if (uld == null || depth > 2) return false;

        for (var j = 0; j < uld->NodeListCount; j++)
        {
            var child = uld->NodeList[j];
            if (child == null) continue;
            if (child->Type == NodeType.Text)
            {
                var t = NormalizeShopName(((AtkTextNode*)child)->NodeText.ToString());
                if (!string.IsNullOrEmpty(t))
                {
                    text = t;
                    return true;
                }
            }
            else if (depth < 2 && child->Type == NodeType.Component)
            {
                var comp = (AtkComponentNode*)child;
                if (comp->Component != null && TryGetFirstText(&comp->Component->UldManager, out text, depth + 1))
                    return true;
            }
        }
        return false;
    }

    private static unsafe bool BuyFromAddonByName(string addonName, uint targetItemId, bool logDump)
    {
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(addonName, out var addon) || !GenericHelpers.IsAddonReady(addon))
            return false;

        var itemSheet = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        var rawTargetName = itemSheet?.GetRowOrDefault(targetItemId)?.Name.ExtractText() ?? "Ty'aitya Whistle";
        var targetItemName = NormalizeShopName(rawTargetName);

        // 1. Recursive scan of ALL AtkComponentList / TreeList nodes in the addon
        var seenListEntries = new List<string>();
        if (TryFindInListsRecursive(&addon->UldManager, addonName, targetItemName, addon, seenListEntries))
            return true;

        // 2. Universal AtkValues scan by exact ItemId (UInt) — no hardcoded offsets!
        //    When we find targetItemId at AtkValues[m], count contiguous valid item IDs before m to get the 0-based row index.
        if (itemSheet != null && addon->AtkValuesCount > 0)
        {
            for (var i = 0; i < addon->AtkValuesCount; i++)
            {
                var val = addon->AtkValues[i];
                if (val.Type == AtkValueType.UInt && val.UInt == targetItemId)
                {
                    var row = 0;
                    for (var back = i - 1; back >= 0 && row < 100; back--)
                    {
                        var prev = addon->AtkValues[back];
                        if (prev.Type != AtkValueType.UInt || prev.UInt < 100) break;
                        var prevItem = itemSheet.GetRowOrDefault(prev.UInt);
                        if (prevItem is null || string.IsNullOrEmpty(prevItem.Value.Name.ExtractText())) break;
                        row++;
                    }
                    Svc.Log.Info($"[FateFrenzy] {addonName} (AtkValues UInt): found ItemId={targetItemId} at AtkValues[{i}] -> row={row}, firing Callback(0, {row}, 1).");
                    Callback.Fire(addon, true, 0, row, 1);
                    return true;
                }
            }
        }

        // 3. Universal AtkValues scan by String containing targetItemName — no hardcoded offsets!
        var seenStrings = new List<string>();
        for (var i = 0; i < addon->AtkValuesCount; i++)
        {
            var val = addon->AtkValues[i];
            if (val.Type is AtkValueType.String or AtkValueType.ConstString or AtkValueType.ManagedString
                && val.String.Value != null)
            {
                var str = NormalizeShopName(Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)val.String.Value).TextValue);
                if (string.IsNullOrEmpty(str)) continue;

                if (seenStrings.Count < 25)
                    seenStrings.Add($"[{i}]='{str}'");

                if (str.Contains(targetItemName, StringComparison.OrdinalIgnoreCase))
                {
                    // Count how many consecutive shop item names precede index i (handles both stride=1 and structured blocks)
                    var row = 0;
                    for (var back = i - 1; back >= 0 && row < 100; back--)
                    {
                        var prev = addon->AtkValues[back];
                        if (prev.Type is not (AtkValueType.String or AtkValueType.ConstString or AtkValueType.ManagedString) || prev.String.Value == null)
                            break;
                        var prevStr = NormalizeShopName(Dalamud.Memory.MemoryHelper.ReadSeStringNullTerminated((nint)prev.String.Value).TextValue);
                        if (string.IsNullOrEmpty(prevStr)) break;
                        row++;
                    }

                    Svc.Log.Info($"[FateFrenzy] {addonName} (AtkValues String): found '{str}' at AtkValues[{i}] -> row={row}, firing Callback(0, {row}, 1).");
                    Callback.Fire(addon, true, 0, row, 1);
                    return true;
                }
            }
        }

        if (logDump)
        {
            Svc.Log.Warning($"[FateFrenzy] {addonName} dump (target='{targetItemName}', id={targetItemId}, AtkValuesCount={addon->AtkValuesCount}, Nodes={addon->UldManager.NodeListCount}): "
                + $"ListEntries=[{string.Join(", ", seenListEntries)}] | AtkStrings=[{string.Join(", ", seenStrings)}]");
        }

        return false;
    }

    private static unsafe void CloseAllEdelinaMenus()
    {
        if (GenericHelpers.TryGetAddonByName<AddonRequest>("Request", out var req) && GenericHelpers.IsAddonReady(&req->AtkUnitBase))
            new AddonMaster.Request(req).Cancel();
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeItemDialog", out var itemDlg) && GenericHelpers.IsAddonReady(itemDlg))
            new AddonMaster.ShopExchangeItemDialog(itemDlg).Cancel();
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeCurrencyDialog", out var curDlg) && GenericHelpers.IsAddonReady(curDlg))
            new AddonMaster.ShopExchangeCurrencyDialog(curDlg).Cancel();

        ShopInteraction.CloseShop();

        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>("ShopExchangeItem", out var itemShop) && GenericHelpers.IsAddonReady(itemShop))
            Callback.Fire(itemShop, true, -1);
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectIconString, out var iconStr) && GenericHelpers.IsAddonReady(iconStr))
            Callback.Fire(iconStr, true, -1);
        if (GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectString, out var str) && GenericHelpers.IsAddonReady(str))
            Callback.Fire(str, true, -1);
    }

    private static unsafe bool IsSelectStringOpen()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectString, out var addon) && GenericHelpers.IsAddonReady(addon);

    private async Task NavigateEdelinaMenu(uint targetVoucherId)
    {
        // Edelina's menu: Purchase Luxuries (0), Bicolor Gemstone Vouchers (1), Small Talk (2), Nothing (3).
        // Prefer "Turali" first if a dedicated Turali entry exists, then "Bicolor" / "Voucher".
        var preferTurali = targetVoucherId == 43961;
        var deadline = Environment.TickCount64 + SubmenuWaitMs;
        var lastClickAt = 0L;

        while (Environment.TickCount64 < deadline && !CancelToken.IsCancellationRequested)
        {
            if (AnyEdelinaShopOpen()) return;

            var now = Environment.TickCount64;
            if (IsTalkOpen())
            {
                if (now - lastClickAt >= 350)
                {
                    ClickTalk();
                    lastClickAt = now;
                }
            }
            else if (now - lastClickAt >= 600)
            {
                if (TryClickEdelinaMenuOption(preferTurali))
                    lastClickAt = now;
            }

            await DelayMs(150);
        }
    }

    private unsafe bool TryClickEdelinaMenuOption(bool preferTurali)
    {
        if (ShopInteraction.SelectIconStringOpen()
            && GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectIconString, out var iconAddon)
            && GenericHelpers.IsAddonReady(iconAddon))
        {
            var master = new AddonMaster.SelectIconString(iconAddon);
            var idx = FindVoucherMenuIndex(master.Entries.Select(e => e.Text).ToArray(), preferTurali);
            if (idx >= 0)
            {
                Diag($"Edelina SelectIconString: selecting [{idx}] '{master.Entries[idx].Text}'.");
                master.Entries[idx].Select();
                return true;
            }
        }
        else if (IsSelectStringOpen()
            && GenericHelpers.TryGetAddonByName<AtkUnitBase>(AfgConstants.AddonNames.SelectString, out var strAddon)
            && GenericHelpers.IsAddonReady(strAddon))
        {
            var master = new AddonMaster.SelectString(strAddon);
            var idx = FindVoucherMenuIndex(master.Entries.Select(e => e.Text).ToArray(), preferTurali);
            if (idx >= 0)
            {
                Diag($"Edelina SelectString: selecting [{idx}] '{master.Entries[idx].Text}'.");
                master.Entries[idx].Select();
                return true;
            }
        }
        return false;
    }

    private int FindVoucherMenuIndex(string[] entries, bool preferTurali)
    {
        if (entries.Length == 0) return -1;

        Diag($"Edelina menu options ({entries.Length}): {string.Join(" | ", entries.Select((t, i) => $"[{i}] {t}"))}");

        if (preferTurali)
        {
            for (var i = 0; i < entries.Length; i++)
            {
                if (!string.IsNullOrEmpty(entries[i]) && entries[i].Contains("Turali", StringComparison.OrdinalIgnoreCase))
                    return i;
            }
        }

        for (var i = 0; i < entries.Length; i++)
        {
            if (!string.IsNullOrEmpty(entries[i])
                && (entries[i].Contains("Bicolor", StringComparison.OrdinalIgnoreCase)
                    || entries[i].Contains("Voucher", StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return -1;
    }

    private static unsafe int CurrentVoucherCount(uint voucherItemId)
    {
        var im = InventoryManager.Instance();
        return im != null ? im->GetInventoryItemCount(voucherItemId, false, false, false) : 0;
    }

    private static unsafe int CurrentWhistleCount(uint itemId)
    {
        var im = InventoryManager.Instance();
        return im != null ? im->GetInventoryItemCount(itemId, false, false, false) : 0;
    }

    private async Task ReviveIfDead()
    {
        if (Svc.Condition[ConditionFlag.Unconscious])
        {
            try
            {
                GameMain.ExecuteCommand(200, 8, 0, 0, 0);
            }
            catch { }

            var deadline = Environment.TickCount64 + 30000;
            while (Environment.TickCount64 < deadline)
            {
                if (CancelToken.IsCancellationRequested) return;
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
    }
}
