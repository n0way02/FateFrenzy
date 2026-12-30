using System;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin.Services;
using ECommons;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;

namespace FateFrenzy.Core.Game.Watchers;

// Auto-declines incoming player party invites while a grind run is active.
// Detects invites directly from InfoProxyPartyInvite (so it works even if the user never clicked
// the notification icon to open SelectYesno!), declines natively via InfoProxyInvitedList.RespondToInvitation,
// and also handles the 2-step SelectYesno confirmation ("Join party?" -> No, then "Decline invitation?" -> Yes)
// if a dialog is already open or needs UI confirmation.
internal sealed unsafe class PartyInviteWatcher : IDisposable
{
    private const string SelectYesnoAddon = AfgConstants.AddonNames.SelectYesno;

    private static readonly Random rng = new();

    private enum DeclineStage
    {
        Idle,
        WaitingDelay,
        VerifyingNativeDecline,
        WaitingConfirmDialog,
        WaitingConfirmClick,
    }

    private DeclineStage stage = DeclineStage.Idle;
    private uint trackedInviteTime;
    private uint lastNotifiedInviteTime;
    private long lastPartnerAcceptAttemptTick;
    private long nextActionTick;
    private long stageTimeoutTick;
    private uint firstDialogAddonId;
    private uint confirmDialogAddonId;
    private bool replySentForCurrentInvite;
    private string inviterName = "";
    private string inviterWorld = "";

    public PartyInviteWatcher()
    {
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, SelectYesnoAddon, OnSelectYesnoSetup);
        Svc.Framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        Svc.Framework.Update -= OnUpdate;
        Svc.AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, SelectYesnoAddon, OnSelectYesnoSetup);
    }

    private void ResetState()
    {
        stage = DeclineStage.Idle;
        trackedInviteTime = 0;
        nextActionTick = 0;
        stageTimeoutTick = 0;
        firstDialogAddonId = 0;
        confirmDialogAddonId = 0;
        replySentForCurrentInvite = false;
    }

    private void OnSelectYesnoSetup(AddonEvent type, AddonArgs args)
    {
        var addon = (AtkUnitBase*)args.Addon.Address;
        if (addon is null) return;

        // If we clicked "No" on the first party invite SelectYesno, FFXIV opens a SECOND SelectYesno
        // asking to confirm declining the invitation ("Decline the party invitation? [Yes] [No]").
        if (stage == DeclineStage.WaitingConfirmDialog && addon->Id != firstDialogAddonId)
        {
            var agent = AgentPartyInvite.Instance();
            var isAgentConfirm = agent is not null && agent->ConfirmAddonId == addon->Id;
            if (isAgentConfirm || LooksLikeDeclineConfirmDialog(addon))
            {
                confirmDialogAddonId = addon->Id;
                nextActionTick = Environment.TickCount64 + rng.Next(280, 580);
                stage = DeclineStage.WaitingConfirmClick;
                Svc.Log.Debug($"[FateFrenzy] Party invite: captured 2nd confirmation SelectYesno (id={addon->Id}).");
            }
        }
    }

    private void OnUpdate(IFramework _)
    {
        if (!Svc.ClientState.IsLoggedIn)
        {
            ResetState();
            lastNotifiedInviteTime = 0;
            return;
        }

        var cfg = Plugin.Cfg;
        var running = Plugin.Instance.Controller.Running && !Plugin.Instance.Controller.Paused;
        var wantDecline = running && cfg.DeclinePartyInvites;
        var wantNotify = running && cfg.DiscordNotificationsEnabled && cfg.DiscordNotifyOnPartyInvite;
        // Only auto-accept FATE Together party invites when the plugin is actively Running (after clicking START).
        var wantTogetherAccept = running && cfg.TogetherEnabled && cfg.TogetherAutoParty && Plugin.Instance.Together.IsConnected;

        var proxy = InfoProxyPartyInvite.Instance();
        var currentInviteTime = proxy is not null ? proxy->InviteTime : 0u;

        // If no incoming invite is active anymore, clear everything cleanly.
        if (currentInviteTime == 0)
        {
            if (stage != DeclineStage.Idle)
            {
                // Invite just cleared while we were declining -> send optional reply if not sent yet.
                if (wantDecline && cfg.DeclineInviteReply && !replySentForCurrentInvite
                    && (stage == DeclineStage.VerifyingNativeDecline || stage == DeclineStage.WaitingConfirmDialog || stage == DeclineStage.WaitingConfirmClick))
                {
                    replySentForCurrentInvite = true;
                    SendReply();
                }
                ResetState();
            }
            lastNotifiedInviteTime = 0;
            return;
        }

        if (!wantDecline && !wantNotify && !wantTogetherAccept)
        {
            if (stage != DeclineStage.Idle) ResetState();
            return;
        }

        var now = Environment.TickCount64;

        // Step 1: Detect incoming party invite directly from InfoProxyPartyInvite (works even when minimized in notifications!).
        if (wantTogetherAccept && stage == DeclineStage.Idle)
        {
            CaptureInviter(proxy!);
            if (!string.IsNullOrWhiteSpace(inviterName) && Plugin.Instance.Together.IsPairedPartner(inviterName))
            {
                if (now - lastPartnerAcceptAttemptTick < 800) return;
                lastPartnerAcceptAttemptTick = now;

                // 1) If the party invite SelectYesno dialog is currently open on screen, click Yes directly.
                if (GenericHelpers.TryGetAddonByName<AtkUnitBase>(SelectYesnoAddon, out var yesno) && GenericHelpers.IsAddonReady(yesno))
                {
                    var ym = new AddonMaster.SelectYesno(yesno);
                    var text = ym.Text ?? string.Empty;
                    if (text.Contains("join", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("party", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("Gruppe", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("équipe", StringComparison.OrdinalIgnoreCase)
                        || text.Contains("パーティ", StringComparison.Ordinal))
                    {
                        ym.Yes();
                        Svc.Log.Info($"[FateFrenzy] FATE Together: clicked Yes on party invite dialog from {DisplayName()}.");
                        return;
                    }
                }

                // 2) Native InfoProxyPartyInvite accept — works even when the invite is minimized to the notification tray!
                // Do NOT set lastNotifiedInviteTime here so we keep retrying every 800ms until InviteTime clears.
                try
                {
                    var accepted = proxy->RespondToInvitation(inviterName, true);
                    Svc.Log.Info($"[FateFrenzy] FATE Together: native accept party invite from partner {DisplayName()} (accepted={accepted}).");
                    if (accepted)
                        Svc.Chat.Print($"[FateFrenzy] FATE Together: accepted party invite from {inviterName}!");
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, $"[FateFrenzy] FATE Together: failed to accept invite from {DisplayName()}.");
                }
                return;
            }
        }

        if (stage == DeclineStage.Idle && currentInviteTime != lastNotifiedInviteTime)
        {
            CaptureInviter(proxy!);
            if (string.IsNullOrWhiteSpace(inviterName))
                return; // Wait 1 frame for InviterName to finish populating

            // Never decline a paired FATE Together partner even if Auto-Decline is enabled!
            if (cfg.TogetherEnabled && cfg.TogetherAutoParty && Plugin.Instance.Together.IsPairedPartner(inviterName))
                return;

            lastNotifiedInviteTime = currentInviteTime;

            if (wantNotify)
            {
                FateFrenzy.Core.External.DiscordWebhookService.SendPartyInviteAlert(inviterName, inviterWorld);
            }

            if (wantDecline)
            {
                var lo = Math.Max(0, cfg.DeclineInviteDelayMinSec);
                var hi = Math.Max(lo, cfg.DeclineInviteDelayMaxSec);
                var delayMs = (lo == hi ? lo : rng.Next(lo, hi + 1)) * 1000;

                trackedInviteTime = currentInviteTime;
                replySentForCurrentInvite = false;
                nextActionTick = now + delayMs;
                stage = DeclineStage.WaitingDelay;
                Svc.Log.Info($"[FateFrenzy] Party invite from {DisplayName()} detected; declining in ~{delayMs / 1000}s.");
            }
            return;
        }

        if (!wantDecline)
        {
            ResetState();
            return;
        }

        // Step 2: Execute state machine for declining.
        switch (stage)
        {
            case DeclineStage.WaitingDelay:
            {
                if (now < nextActionTick) return;
                TryNativeDecline(proxy!);
                break;
            }

            case DeclineStage.VerifyingNativeDecline:
            {
                if (now < nextActionTick) return;

                // Native RespondToInvitation didn't clear InviteTime (or dialog is still open) -> fall back to 2-step SelectYesno UI click!
                if (TryClickFirstDialogNo())
                {
                    stage = DeclineStage.WaitingConfirmDialog;
                    stageTimeoutTick = now + 4000;
                }
                else if (now >= stageTimeoutTick)
                {
                    Svc.Log.Warning($"[FateFrenzy] Party invite from {DisplayName()}: could not decline via native API or SelectYesno.");
                    ResetState();
                }
                break;
            }

            case DeclineStage.WaitingConfirmDialog:
            {
                // Poll in case PostSetup fired on the same frame or was missed.
                if (TryFindConfirmSelectYesno(out var confirmAddon))
                {
                    confirmDialogAddonId = confirmAddon->Id;
                    nextActionTick = now + rng.Next(250, 500);
                    stage = DeclineStage.WaitingConfirmClick;
                    return;
                }

                if (now >= stageTimeoutTick)
                {
                    Svc.Log.Debug("[FateFrenzy] Party invite: 2nd confirm dialog never appeared; resetting.");
                    ResetState();
                }
                break;
            }

            case DeclineStage.WaitingConfirmClick:
            {
                if (now < nextActionTick) return;
                ClickSecondConfirmYes();
                break;
            }
        }
    }

    private void TryNativeDecline(InfoProxyPartyInvite* proxy)
    {
        var who = DisplayName();
        var now = Environment.TickCount64;

        try
        {
            // Close any open party invite SelectYesno first or let RespondToInvitation handle it cleanly.
            var responded = !string.IsNullOrEmpty(inviterName) && proxy->RespondToInvitation(inviterName, false);
            Svc.Log.Info($"[FateFrenzy] Declined party invite from {who} (native RespondToInvitation={responded}).");

            // If the invite SelectYesno was manually opened, close it so it doesn't linger.
            var agent = AgentPartyInvite.Instance();
            if (responded && agent is not null && agent->ConfirmAddonId != 0
                && GenericHelpers.TryGetAddonByName<AtkUnitBase>(SelectYesnoAddon, out var openYesno)
                && openYesno->Id == agent->ConfirmAddonId)
            {
                openYesno->Close(true);
            }

            if (responded && Plugin.Cfg.DeclineInviteReply && !replySentForCurrentInvite)
            {
                replySentForCurrentInvite = true;
                SendReply();
            }

            // Wait briefly to confirm InviteTime clears; if it doesn't, fall back to 2-step UI clicks.
            stage = DeclineStage.VerifyingNativeDecline;
            nextActionTick = now + 600;
            stageTimeoutTick = now + 2500;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[FateFrenzy] Party invite: native RespondToInvitation threw; falling back to UI clicks.");
            stage = DeclineStage.VerifyingNativeDecline;
            nextActionTick = now + 100;
            stageTimeoutTick = now + 2500;
        }
    }

    private bool TryClickFirstDialogNo()
    {
        var agent = AgentPartyInvite.Instance();
        if (agent is null || agent->ConfirmAddonId == 0) return false;

        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(SelectYesnoAddon, out var addon)
            || !GenericHelpers.IsAddonReady(addon)
            || addon->Id != agent->ConfirmAddonId)
        {
            return false;
        }

        try
        {
            firstDialogAddonId = addon->Id;
            new AddonMaster.SelectYesno((nint)addon).No();
            Svc.Log.Info($"[FateFrenzy] Party invite (UI step 1/2): clicked No on SelectYesno (id={addon->Id}).");
            return true;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[FateFrenzy] Party invite: UI step 1 (No) threw.");
            return false;
        }
    }

    private bool TryFindConfirmSelectYesno(out AtkUnitBase* addon)
    {
        addon = null;
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(SelectYesnoAddon, out var candidate)
            || !GenericHelpers.IsAddonReady(candidate))
        {
            return false;
        }

        if (candidate->Id == firstDialogAddonId) return false;

        var agent = AgentPartyInvite.Instance();
        if ((agent is not null && agent->ConfirmAddonId == candidate->Id) || LooksLikeDeclineConfirmDialog(candidate))
        {
            addon = candidate;
            return true;
        }

        return false;
    }

    private void ClickSecondConfirmYes()
    {
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(SelectYesnoAddon, out var addon)
            || !GenericHelpers.IsAddonReady(addon)
            || (confirmDialogAddonId != 0 && addon->Id != confirmDialogAddonId))
        {
            ResetState();
            return;
        }

        try
        {
            new AddonMaster.SelectYesno((nint)addon).Yes();
            Svc.Log.Info($"[FateFrenzy] Party invite (UI step 2/2): confirmed decline with Yes for {DisplayName()}.");
            if (Plugin.Cfg.DeclineInviteReply && !replySentForCurrentInvite)
            {
                replySentForCurrentInvite = true;
                SendReply();
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[FateFrenzy] Party invite: UI step 2 (Yes) threw.");
        }

        ResetState();
    }

    private static bool LooksLikeDeclineConfirmDialog(AtkUnitBase* addon)
    {
        try
        {
            var text = new AddonMaster.SelectYesno((nint)addon).Text ?? "";
            return text.Contains("decline", StringComparison.OrdinalIgnoreCase)
                || text.Contains("ablehnen", StringComparison.OrdinalIgnoreCase)
                || text.Contains("refuser", StringComparison.OrdinalIgnoreCase)
                || text.Contains("辞退", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void SendReply()
    {
        var body = (Plugin.Cfg.DeclineInviteReplyMessage ?? "").Trim();
        if (body.Length == 0) return;

        body = body.Replace("{name}", inviterName).Replace("{world}", inviterWorld);

        var line = body.StartsWith('/')
            ? body
            : Plugin.Cfg.DeclineInviteReplyChannel switch
            {
                PartyInviteReplyChannel.Tell => BuildTell(body),
                PartyInviteReplyChannel.Yell => $"/yell {body}",
                _ => $"/say {body}",
            };

        try { Chat.SendMessage(line); }
        catch (Exception ex) { Svc.Log.Warning(ex, $"[FateFrenzy] Party invite: reply send threw for '{line}'."); }
    }

    private string BuildTell(string body)
    {
        if (string.IsNullOrEmpty(inviterName)) return $"/say {body}";
        var target = string.IsNullOrEmpty(inviterWorld) ? inviterName : $"{inviterName}@{inviterWorld}";
        return $"/tell {target} {body}";
    }

    private void CaptureInviter(InfoProxyPartyInvite* proxy)
    {
        inviterName = "";
        inviterWorld = "";
        try
        {
            inviterName = proxy->InviterName.ToString();
            var world = Svc.Data.GetExcelSheet<World>().GetRowOrDefault(proxy->InviterWorldId);
            inviterWorld = world?.Name.ExtractText() ?? "";
        }
        catch (Exception ex)
        {
            Svc.Log.Debug($"[FateFrenzy] Party invite: failed to read inviter info: {ex.Message}");
        }
    }

    private string DisplayName()
        => string.IsNullOrEmpty(inviterName) ? "a player"
         : string.IsNullOrEmpty(inviterWorld) ? inviterName
         : $"{inviterName}@{inviterWorld}";
}
