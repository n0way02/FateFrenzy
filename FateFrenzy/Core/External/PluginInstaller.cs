using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using ECommons.DalamudServices;
using ECommons.Reflection;

namespace FateFrenzy.Core.External;

/// <summary>
/// Reliable 1-click plugin installer using Dalamud's internal PluginManager (API 14/15+):
/// - Serializes installs so multi-plugin "Install Missing" never races on ThirdRepoList/PluginManager.
/// - Enables existing disabled repos/plugins instead of failing.
/// - Awaits SetPluginReposFromConfigAsync + WaitForReposAsync before reading PluginManager.AvailablePlugins.
/// - Invokes InstallPluginAsync(manifest, false, PluginLoadReason.Installer) and LoadAsync(..., inSafeMode: false, default).
/// </summary>
public static class PluginInstaller
{
    private static readonly HashSet<ExternalPlugin> InFlight = [];
    private static readonly SemaphoreSlim InstallGate = new(1, 1);

    public static bool IsInstalling(ExternalPlugin plugin)
    {
        lock (InFlight) return InFlight.Contains(plugin);
    }

    public static async Task<bool> Install(ExternalPlugin plugin)
    {
        lock (InFlight)
        {
            if (!InFlight.Add(plugin)) return false;
        }

        await InstallGate.WaitAsync();
        try
        {
            var info = ExternalPlugins.Catalog[plugin];
            Svc.Log.Info($"[FateFrenzy] Installing/enabling {info.DisplayName} ({info.InternalName}) from {info.RepoUrl}");

            var pm = DalamudReflector.GetPluginManager();
            if (pm is null)
            {
                Svc.Log.Warning("[FateFrenzy] Could not resolve Dalamud PluginManager.");
                return false;
            }

            // 1. Already installed in Dalamud (exact InternalName, just disabled/unloaded) -> enable & load directly!
            var existing = FindLocalPlugin(pm, info);
            if (existing is not null)
            {
                Svc.Log.Info($"[FateFrenzy] {info.DisplayName} ({info.InternalName}) is already installed; enabling/loading...");
                var okExisting = await EnsureLoadedAsync(pm, existing, info.DisplayName);
                if (okExisting)
                    Svc.Chat.Print($"[FateFrenzy] Enabled {info.DisplayName}!");
                return okExisting;
            }

            // 2. Ensure custom repository exists AND is enabled, save config on framework thread, and AWAIT repo reload!
            var repoChanged = false;
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                repoChanged = EnsureRepoAddedAndEnabled(info.RepoUrl);
                if (repoChanged)
                    DalamudReflector.SaveDalamudConfig();
            });
            if (repoChanged)
            {
                await ReloadReposAsync(pm);
            }
            else
            {
                await WaitForReposAsync(pm);
            }

            // 3. Look up RemotePluginManifest directly from PluginManager.AvailablePlugins
            var manifest = FindAvailableManifest(pm, info);
            if (manifest is null)
            {
                // Force a full repo refresh once in case master cache was stale
                await ReloadReposAsync(pm);
                manifest = FindAvailableManifest(pm, info);
            }

            if (manifest is null)
            {
                // Fallback to ECommons GetPluginMaster if AvailablePlugins didn't contain it
                var masterPlugins = await DalamudReflector.GetPluginMaster(info.RepoUrl);
                manifest = masterPlugins?.FirstOrDefault(m => MatchesManifest(m, info));
            }

            if (manifest is null)
            {
                Svc.Log.Warning($"[FateFrenzy] Could not find '{info.InternalName}' in Dalamud repositories ({info.RepoUrl}).");
                Svc.Chat.PrintError($"[FateFrenzy] Could not find {info.DisplayName} in repo {info.RepoUrl}.");
                return false;
            }

            // 4. Invoke PluginManager.InstallPluginAsync(RemotePluginManifest, bool useTesting, PluginLoadReason)
            var installMethod = pm.GetType()
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(m => m.Name == "InstallPluginAsync")
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault(m =>
                {
                    var ps = m.GetParameters();
                    return ps.Length >= 1 && ps[0].ParameterType.IsInstanceOfType(manifest);
                });

            if (installMethod is null)
            {
                Svc.Log.Warning("[FateFrenzy] Could not find compatible InstallPluginAsync overload on PluginManager.");
                return false;
            }

            var parameters = installMethod.GetParameters();
            var args = new object?[parameters.Length];
            for (var i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                if (i == 0)
                    args[i] = manifest;
                else if (p.ParameterType == typeof(bool))
                    args[i] = false; // useTesting = false
                else if (p.ParameterType == typeof(PluginLoadReason))
                    args[i] = PluginLoadReason.Installer;
                else if (p.ParameterType == typeof(CancellationToken))
                    args[i] = CancellationToken.None;
                else if (p.HasDefaultValue)
                    args[i] = p.DefaultValue;
                else
                    args[i] = p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
            }

            if (installMethod.Invoke(pm, args) is not Task taskObj)
            {
                Svc.Log.Warning("[FateFrenzy] InstallPluginAsync did not return a Task.");
                return false;
            }

            await taskObj;

            var localPlugin = taskObj.GetFoP("Result") ?? FindLocalPlugin(pm, info);
            if (localPlugin is null)
            {
                Svc.Log.Warning($"[FateFrenzy] {info.DisplayName} install finished but LocalPlugin was null.");
                return false;
            }

            var loaded = await EnsureLoadedAsync(pm, localPlugin, info.DisplayName);
            if (loaded)
            {
                Svc.Log.Info($"[FateFrenzy] {info.DisplayName} installed and enabled!");
                Svc.Chat.Print($"[FateFrenzy] Installed and enabled {info.DisplayName}!");
            }
            else
            {
                Svc.Log.Warning($"[FateFrenzy] {info.DisplayName} installed, but could not verify loaded state.");
            }
            return loaded;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[FateFrenzy] PluginInstaller.Install threw");
            return false;
        }
        finally
        {
            InstallGate.Release();
            lock (InFlight) InFlight.Remove(plugin);
        }
    }

    private static bool EnsureRepoAddedAndEnabled(string repoUrl)
    {
        try
        {
            var conf = DalamudReflector.GetService("Dalamud.Configuration.Internal.DalamudConfiguration");
            if (conf?.GetFoP("ThirdRepoList") is not IList repoList)
            {
                if (!DalamudReflector.HasRepo(repoUrl))
                {
                    DalamudReflector.AddRepo(repoUrl, true);
                    return true;
                }
                return false;
            }

            foreach (var r in repoList)
            {
                if (r is null) continue;
                var url = (r.GetFoP("Url") as string)?.Trim();
                if (string.Equals(url, repoUrl.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    if (r.GetFoP("IsEnabled") is false)
                    {
                        r.SetFoP("IsEnabled", true);
                        Svc.Log.Info($"[FateFrenzy] Re-enabled existing custom repo: {repoUrl}");
                        return true;
                    }
                    return false;
                }
            }

            var repoType = Svc.PluginInterface.GetType().Assembly.GetType("Dalamud.Configuration.ThirdPartyRepoSettings");
            if (repoType is not null)
            {
                var entry = Activator.CreateInstance(repoType);
                if (entry is not null)
                {
                    entry.SetFoP("Url", repoUrl);
                    entry.SetFoP("IsEnabled", true);
                    repoList.Add(entry);
                    Svc.Log.Info($"[FateFrenzy] Added custom repo: {repoUrl}");
                    return true;
                }
            }

            if (!DalamudReflector.HasRepo(repoUrl))
            {
                DalamudReflector.AddRepo(repoUrl, true);
                Svc.Log.Info($"[FateFrenzy] Added custom repo via ECommons fallback: {repoUrl}");
                return true;
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[FateFrenzy] EnsureRepoAddedAndEnabled failed for {repoUrl}");
        }
        return false;
    }

    private static async Task ReloadReposAsync(object pm)
    {
        try
        {
            var setMethod = pm.GetType().GetMethod("SetPluginReposFromConfigAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (setMethod is not null)
            {
                var ps = setMethod.GetParameters();
                var args = ps.Length == 1 && ps[0].ParameterType == typeof(bool) ? new object[] { true } : Array.Empty<object>();
                if (setMethod.Invoke(pm, args) is Task t)
                    await t;
            }
            await WaitForReposAsync(pm);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[FateFrenzy] ReloadReposAsync failed");
        }
    }

    private static async Task WaitForReposAsync(object pm)
    {
        try
        {
            var waitMethod = pm.GetType().GetMethod("WaitForReposAsync", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (waitMethod is not null && waitMethod.GetParameters().Length == 0 && waitMethod.Invoke(pm, null) is Task t)
                await t;
        }
        catch (Exception ex)
        {
            Svc.Log.Debug(ex, "[FateFrenzy] WaitForReposAsync failed");
        }
    }

    private static object? FindAvailableManifest(object pm, ExternalPluginInfo info)
    {
        try
        {
            if (pm.GetFoP("AvailablePlugins") is not IEnumerable available) return null;
            object? fallbackMatch = null;

            foreach (var item in available)
            {
                if (item is null || !MatchesManifest(item, info)) continue;

                // Prefer exact match from the catalog's configured RepoUrl if present
                var repoUrl = (item.GetFoP("EffectiveRepoUrl") as string)
                           ?? (item.GetFoP("RepoUrl") as string)
                           ?? string.Empty;
                if (repoUrl.Equals(info.RepoUrl, StringComparison.OrdinalIgnoreCase))
                    return item;

                fallbackMatch ??= item;
            }

            return fallbackMatch;
        }
        catch (Exception ex)
        {
            Svc.Log.Debug(ex, "[FateFrenzy] FindAvailableManifest failed");
            return null;
        }
    }

    // Match strictly by exact target InternalName (not Aliases!) so installing MappingTheRealm
    // does not accidentally treat legacy vnavmesh as already installed.
    private static bool MatchesManifest(object manifest, ExternalPluginInfo info)
    {
        var name = manifest.GetFoP("InternalName") as string;
        return !string.IsNullOrEmpty(name)
            && name.Equals(info.InternalName, StringComparison.OrdinalIgnoreCase);
    }

    private static object? FindLocalPlugin(object pm, ExternalPluginInfo info)
    {
        try
        {
            if (pm.GetFoP("InstalledPlugins") is not IEnumerable list) return null;
            foreach (var item in list)
            {
                if (item is null) continue;
                if (MatchesManifest(item, info))
                    return item;
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Debug(ex, "[FateFrenzy] FindLocalPlugin failed");
        }
        return null;
    }

    private static async Task<bool> EnsureLoadedAsync(object pm, object localPlugin, string displayName)
    {
        try
        {
            if (localPlugin.GetFoP("IsLoaded") is true) return true;

            // Mark wanted in active Dalamud profile if LocalPlugin exposes a profile/enable flag,
            // and invoke LoadAsync on the framework thread (matching Questionable/Dalamud installer flow).
            Task? loadTask = null;
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                try
                {
                    // Ensure plugin is not marked banned/disabled in its state if setter exists
                    var setWanted = localPlugin.GetType().GetMethod("SetWanted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (setWanted is not null)
                    {
                        var sp = setWanted.GetParameters();
                        if (sp.Length == 1 && sp[0].ParameterType == typeof(bool))
                            setWanted.Invoke(localPlugin, [true]);
                    }
                }
                catch { }

                var loadMethod = localPlugin.GetType()
                    .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Where(m => m.Name == "LoadAsync")
                    .OrderByDescending(m => m.GetParameters().Length)
                    .FirstOrDefault();

                if (loadMethod is not null)
                {
                    var ps = loadMethod.GetParameters();
                    var args = new object?[ps.Length];
                    for (var i = 0; i < ps.Length; i++)
                    {
                        var p = ps[i];
                        if (p.ParameterType == typeof(PluginLoadReason))
                            args[i] = PluginLoadReason.Installer;
                        else if (p.ParameterType == typeof(bool))
                            args[i] = false; // inSafeMode = false
                        else if (p.ParameterType == typeof(CancellationToken))
                            args[i] = CancellationToken.None;
                        else if (p.HasDefaultValue)
                            args[i] = p.DefaultValue;
                        else
                            args[i] = p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
                    }

                    loadTask = loadMethod.Invoke(localPlugin, args) as Task;
                }
            });

            if (loadTask is not null)
                await loadTask;

            // Save Dalamud config so the newly enabled state persists across restarts.
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                try { DalamudReflector.SaveDalamudConfig(); } catch { }
            });

            return localPlugin.GetFoP("IsLoaded") is true;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[FateFrenzy] EnsureLoadedAsync failed for {displayName}");
            return localPlugin.GetFoP("IsLoaded") is true;
        }
    }
}
