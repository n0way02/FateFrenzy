using FFXIVClientStructs.FFXIV.Client.Game;
using System.Collections.Generic;

namespace FateFrenzy.Core.Tasks;

internal static class RelicItemResolver
{
    // Verified Patch 7.25 Phantom Weapon Demiatma Item IDs (language-independent — works on EN/JP/DE/FR/CN/KR clients!)
    public static readonly Dictionary<uint, uint> TerritoryToItemId = new()
    {
        { 1187, 47744 }, // Urqopacha      -> Azurite Demiatma
        { 1188, 47745 }, // Kozama'uka     -> Verdigris Demiatma
        { 1189, 47746 }, // Yak T'el       -> Malachite Demiatma
        { 1190, 47747 }, // Shaaloani      -> Realgar Demiatma
        { 1191, 47748 }, // Heritage Found -> Caput Mortuum Demiatma
        { 1192, 47749 }, // Living Memory  -> Orpiment Demiatma
    };

    public static readonly Dictionary<uint, string> TerritoryToItemName = new()
    {
        { 1187, "Azurite Demiatma" },       // Urqopacha
        { 1188, "Verdigris Demiatma" },     // Kozama'uka
        { 1189, "Malachite Demiatma" },     // Yak T'el
        { 1190, "Realgar Demiatma" },       // Shaaloani
        { 1191, "Caput Mortuum Demiatma" }, // Heritage Found
        { 1192, "Orpiment Demiatma" }       // Living Memory
    };

    public static unsafe bool IsComplete(uint territoryId)
    {
        return GetItemCount(territoryId) >= 3;
    }

    public static unsafe int GetItemCount(uint territoryId)
    {
        if (!TerritoryToItemId.TryGetValue(territoryId, out var itemId) || itemId == 0) return 0;
        var im = InventoryManager.Instance();
        return im is null ? 0 : im->GetInventoryItemCount(itemId);
    }
}
