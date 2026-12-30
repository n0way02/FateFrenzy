<p align="center">
  <img src="FateFrenzy/Images/Icon.png" alt="FateFrenzy Icon" width="128" height="128" />
</p>

<h1 align="center">FateFrenzy</h1>

<p align="center">
  <strong>Automated FATE Farming, Bicolor Gemstone Vouchers, Mount Exchange &amp; Live Web Telemetry for FFXIV</strong><br/>
  Tick your zones and let FateFrenzy teleport, navigate, fight, swap instances, exchange vouchers, and list mounts automatically.
</p>

<p align="center">
  <a href="https://n0wayplugins.discloud.app"><img src="https://img.shields.io/badge/Hub-n0way_Plugins-6410C9?style=for-the-badge" alt="n0way Plugins Hub" /></a>
  <img src="https://img.shields.io/badge/Dalamud-API_15-FFE600?style=for-the-badge" alt="API 15" />
  <a href="https://discord.gg/GPPtXCNzDT"><img src="https://img.shields.io/badge/Discord-Frenzy_Plugins-5865F2?style=for-the-badge&logo=discord&logoColor=white" alt="Discord" /></a>
  <a href="https://ko-fi.com/n0way02"><img src="https://img.shields.io/badge/Support-Ko--fi-FF5E5B?style=for-the-badge&logo=ko-fi&logoColor=white" alt="Ko-fi" /></a>
  <a href="https://www.patreon.com/cw/n0way02"><img src="https://img.shields.io/badge/Support-Patreon-FF424D?style=for-the-badge&logo=patreon&logoColor=white" alt="Patreon" /></a>
  <a href="https://github.com/n0way02/FateFrenzy/issues/new"><img src="https://img.shields.io/badge/Report-Issue-24292F?style=for-the-badge&logo=github&logoColor=white" alt="Report Issue" /></a>
</p>

---

## Features

- **Hands-Free FATE Grinding:** Select zones across Dawntrail, Endwalker, Shadowbringers, and earlier expansions. Automatically teleports, flies to active FATEs via `vnavmesh`, syncs level, summons your Chocobo companion, and fights in a loop.
- **Lifestream & Instance Hopping:** Seamlessly switches zones, instances, and worlds when a zone runs dry.
- **Bicolor Gemstone Automation:** Automatically exchanges Bicolor Gemstones for Turali / Endwalker Vouchers at your configured threshold, supports multi-character voucher trading, and automates Mount Whistle exchange at Edelina.
- **Smart Market Board Pricing:** Integrates with Universalis to list mounts at your target price, only undercutting when a valid competitor is strictly lower while respecting your floor price.
- **Live Web Tracker & Discord Alerts:** Real-time telemetry dashboard at [n0wayplugins.discloud.app/tracker](https://n0wayplugins.discloud.app/tracker) with live GPS map, session history, whisper (`/tell`) alerts, and anti-AFK/party invite protection.

---

## Installation

1. In-game, type `/xlsettings` and open the **Experimental** tab.
2. Under **Custom Plugin Repositories**, add:
   ```
   https://n0wayplugins.discloud.app/repo.json
   ```
3. Click **`+`** and **Save**.
4. Open `/xlplugins`, search for **FateFrenzy**, and install!

---

## Commands

| Command | Description |
| --- | --- |
| `/fatefrenzy` or `/ff` | Open or close the FateFrenzy window |

---

## Support & More Plugins

## Developer IPC / API

FateFrenzy exposes a Dalamud IPC API (`v1.0`) so external plugins and scripts (e.g. rare/world-boss FATE radars, Hunt plugins, or SomethingNeedDoing Lua scripts) can query state or dispatch targeted FATE runs **without modifying the user's saved configuration**.

### Available Endpoints

| Endpoint | Signature | Description |
| :--- | :--- | :--- |
| `FateFrenzy.GetApiVersion` | `Func<(int Major, int Minor)>` | Returns `(1, 0)`. |
| `FateFrenzy.IsRunning` | `Func<bool>` | Whether FateFrenzy is currently running (or paused). |
| `FateFrenzy.IsPaused` | `Func<bool>` | Whether the current run is paused. |
| `FateFrenzy.GetPhase` | `Func<string>` | Current phase (`Idle`, `Grinding`, `Trading`, `Repairing`, `Humanizing`, etc.). |
| `FateFrenzy.GetStatus` | `Func<string>` | Live human-readable status string. |
| `FateFrenzy.GetCurrentFateId` | `Func<uint>` | Active FATE ID the player is currently inside (`0` if none). |
| `FateFrenzy.RunSingleFate` | `Func<uint, uint, bool>` | `(territoryId, fateId)` — teleports to the zone, completes that exact FATE, and stops cleanly. |
| `FateFrenzy.RunSingleFateAt` | `Func<string, uint, uint, int, bool>` | `(worldName, territoryId, fateId, instance)` — travels to World/Zone/Instance, completes that FATE, and stops cleanly. |
| `FateFrenzy.StartZones` | `Func<uint[], int, bool>` | `(territoryIds, maxFates)` — farms the given territories up to `maxFates` (`0` = user's active mode). |
| `FateFrenzy.Stop` | `Action` | Stops the current run. |
| `FateFrenzy.Pause` | `Action` | Pauses the current run. |
| `FateFrenzy.Resume` | `Action` | Resumes a paused run. |
| `FateFrenzy.OnFateCompleted` | `Action<uint, uint>` *(event)* | Fired when a FATE finishes: `(fateId, territoryId)`. |
| `FateFrenzy.OnRunFinished` | `Action<bool, string>` *(event)* | Fired when a run ends: `(completedByGoal, reason)`. |

### C# Example
```csharp
var runSingle = PluginInterface.GetIpcSubscriber<string, uint, uint, int, bool>("FateFrenzy.RunSingleFateAt");
bool started = runSingle.InvokeFunc("Behemoth", 1191, 1951, 1); // World, TerritoryId, FateId, Instance
```

Part of the **[n0way Plugins](https://n0wayplugins.discloud.app)** collection. If you enjoy FateFrenzy, consider supporting development on **[Ko-fi](https://ko-fi.com/n0way02)** or **[Patreon](https://www.patreon.com/cw/n0way02)**, and join our **[Frenzy Plugins Discord](https://discord.gg/GPPtXCNzDT)**!
