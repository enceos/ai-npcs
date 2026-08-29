using Barotrauma;
using Barotrauma.Extensions;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

public static class AILootLedger
{
    private sealed class LootRecord
    {
        public Item Item;
        public readonly string Source;
        public readonly string PrefabIdentifier;
        public readonly string Name;

        public LootRecord(Item item, string source)
        {
            Item = item;
            Source = source ?? "";
            PrefabIdentifier = item.Prefab?.Identifier.Value ?? "";
            Name = item.Name ?? item.Prefab?.Name.Value ?? PrefabIdentifier;
        }
    }

    private static readonly Dictionary<ushort, List<LootRecord>> RecordsByCharacter = new();
    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();

    public static bool RecordItem(Character character, Item item, string source)
    {
        if (!IsRecordable(character, item)) { return false; }

        List<LootRecord> records = GetRecords(character, create: true);
        PruneRecords(character, records);
        ushort itemId = item.ID;
        if (records.Any(r => r.Item == item || r.Item.ID == itemId)) { return false; }

        records.Add(new LootRecord(item, source));
        return true;
    }

    public static int RecordNewInventoryItems(Character character, IEnumerable<ushort> previousItemIds, string source)
    {
        if (character?.Inventory == null) { return 0; }

        HashSet<ushort> previous = previousItemIds != null ? new HashSet<ushort>(previousItemIds) : new HashSet<ushort>();
        int added = 0;
        foreach (Item item in GetCurrentInventoryItems(character))
        {
            if (item == null || previous.Contains(item.ID)) { continue; }
            if (RecordItem(character, item, source)) { added++; }
        }
        return added;
    }

    public static List<ushort> SnapshotInventoryItemIds(Character character)
    {
        return GetCurrentInventoryItems(character).Select(i => i.ID).Distinct().ToList();
    }

    public static List<Item> GetItems(Character character)
    {
        List<LootRecord> records = GetRecords(character, create: false);
        if (records == null) { return new List<Item>(); }

        PruneRecords(character, records);
        return records.Select(r => r.Item).Where(item => IsInCharacterInventory(character, item)).Distinct().ToList();
    }

    public static void RemoveItem(Character character, Item item)
    {
        List<LootRecord> records = GetRecords(character, create: false);
        if (records == null || item == null) { return; }

        ushort itemId = item.ID;
        records.RemoveAll(r => r.Item == item || r.Item.ID == itemId);
    }

    public static void Clear(Character character)
    {
        if (character == null) { return; }
        RecordsByCharacter.Remove(character.ID);
    }

    public static int Count(Character character)
    {
        List<LootRecord> records = GetRecords(character, create: false);
        if (records == null) { return 0; }

        PruneRecords(character, records);
        return records.Count;
    }

    public static string Summary(Character character)
    {
        List<LootRecord> records = GetRecords(character, create: false);
        if (records == null) { return "no recorded loot"; }

        PruneRecords(character, records);
        if (records.Count == 0) { return "no recorded loot"; }

        return string.Join(", ", records
            .GroupBy(r => string.IsNullOrWhiteSpace(r.Name) ? r.PrefabIdentifier : r.Name)
            .Select(g => $"{g.Count()} {g.Key}"));
    }

    private static List<LootRecord> GetRecords(Character character, bool create)
    {
        if (character == null) { return null; }

        if (!RecordsByCharacter.TryGetValue(character.ID, out List<LootRecord> records) && create)
        {
            records = new List<LootRecord>();
            RecordsByCharacter[character.ID] = records;
        }
        return records;
    }

    private static void PruneRecords(Character character, List<LootRecord> records)
    {
        if (records == null) { return; }

        List<Item> currentItems = GetCurrentInventoryItems(character)
            .Where(item => item?.Prefab != null && !item.Removed && !item.HasTag(IgnoreByAITag))
            .ToList();
        HashSet<ushort> claimedItemIds = new();
        var reconciledRecords = new List<LootRecord>();

        foreach (LootRecord record in records)
        {
            if (record == null || string.IsNullOrWhiteSpace(record.PrefabIdentifier)) { continue; }

            Item exactItem = record.Item;
            if (exactItem?.Prefab != null &&
                !exactItem.Removed &&
                !exactItem.HasTag(IgnoreByAITag) &&
                !claimedItemIds.Contains(exactItem.ID) &&
                IsInCharacterInventory(character, exactItem))
            {
                record.Item = exactItem;
                claimedItemIds.Add(exactItem.ID);
                reconciledRecords.Add(record);
                continue;
            }

            Item replacement = currentItems.FirstOrDefault(item =>
                !claimedItemIds.Contains(item.ID) &&
                item.Prefab?.Identifier.Value == record.PrefabIdentifier);
            if (replacement == null) { continue; }

            record.Item = replacement;
            claimedItemIds.Add(replacement.ID);
            reconciledRecords.Add(record);
        }

        records.Clear();
        records.AddRange(reconciledRecords);
    }

    private static bool IsRecordable(Character character, Item item)
    {
        return character?.Inventory != null &&
            item?.Prefab != null &&
            !item.Removed &&
            !item.HasTag(IgnoreByAITag) &&
            IsInCharacterInventory(character, item);
    }

    private static bool IsInCharacterInventory(Character character, Item item)
    {
        if (character?.Inventory == null || item == null || item.Removed) { return false; }

        foreach (Item inventoryItem in GetCurrentInventoryItems(character))
        {
            if (inventoryItem == item) { return true; }
        }
        return false;
    }

    private static IEnumerable<Item> GetCurrentInventoryItems(Character character)
    {
        if (character?.Inventory == null) { yield break; }

        HashSet<Item> seen = new();
        HashSet<ItemInventory> seenInventories = new();

        List<Item> rootItems = null;
        try
        {
            rootItems = character.Inventory.AllItems.ToList();
        }
        catch
        {
        }

        if (rootItems != null)
        {
            foreach (Item item in rootItems)
            {
                if (item == null || !seen.Add(item)) { continue; }
                yield return item;

                ItemInventory nestedInventory = null;
                try
                {
                    nestedInventory = item.OwnInventory;
                }
                catch
                {
                }

                if (nestedInventory == null) { continue; }
                foreach (Item nestedItem in GetInventoryItemsRecursive(nestedInventory, seen, seenInventories, 1))
                {
                    yield return nestedItem;
                }
            }
        }

        Item leftHand = null;
        Item rightHand = null;
        try
        {
            leftHand = character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand);
            rightHand = character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand);
        }
        catch
        {
        }

        if (leftHand != null && seen.Add(leftHand)) { yield return leftHand; }
        if (rightHand != null && seen.Add(rightHand)) { yield return rightHand; }
    }

    private static IEnumerable<Item> GetInventoryItemsRecursive(ItemInventory inventory, HashSet<Item> seenItems, HashSet<ItemInventory> seenInventories, int depth)
    {
        if (inventory == null || seenItems == null || seenInventories == null || depth > 6) { yield break; }
        if (!seenInventories.Add(inventory)) { yield break; }

        List<Item> items = null;
        try
        {
            items = inventory.AllItems.ToList();
        }
        catch
        {
        }

        if (items == null) { yield break; }

        foreach (Item item in items)
        {
            if (item == null || !seenItems.Add(item)) { continue; }
            yield return item;

            ItemInventory nestedInventory = null;
            try
            {
                nestedInventory = item.OwnInventory;
            }
            catch
            {
            }

            if (nestedInventory == null) { continue; }
            foreach (Item nestedItem in GetInventoryItemsRecursive(nestedInventory, seenItems, seenInventories, depth + 1))
            {
                yield return nestedItem;
            }
        }
    }
}
