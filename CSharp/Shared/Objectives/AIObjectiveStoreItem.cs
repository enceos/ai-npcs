using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

public class AIObjectiveStoreItem : AIObjective
{
    public override Identifier Identifier { get; set; } = "store_item".ToIdentifier();

    public override bool AllowInAnySub => false;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;

    public readonly Item Item;
    public int RequestedCount { get; }
    public int MovedCount { get; private set; }
    public string TargetLocationText { get; private set; } = "";
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";

    // Lua needs the complete destination breakdown to produce one factual
    // terminal report for an LLM-expanded multi-item STORE request. A single
    // objective may fill several containers before it completes.
    private sealed class TransferDestinationRecord
    {
        public string Location { get; }
        public int Count { get; set; }

        public TransferDestinationRecord(string location, int count)
        {
            Location = location;
            Count = count;
        }
    }

    private readonly List<TransferDestinationRecord> transferDestinations = new();
    public int TransferDestinationCount => transferDestinations.Count;

    public string GetTransferDestinationLocation(int index)
        => index >= 0 && index < transferDestinations.Count
            ? transferDestinations[index].Location
            : "";

    public int GetTransferDestinationMovedCount(int index)
        => index >= 0 && index < transferDestinations.Count
            ? transferDestinations[index].Count
            : 0;

    private readonly List<Item> ignoredContainers = new();
    private readonly string storeItemText;
    private readonly bool speakTarget;
    private int itemIndex;
    private Item targetContainer;
    private Item routeItem;
    private ItemInventory targetInventory;
    private AIObjectiveGoTo gotoObjective;
    private bool targetReported;
    private bool finished;
    private bool scanCompleted;

    private const float GoToCloseEnough = 100f;
    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();
    private static readonly Identifier CircuitBoxIdentifier = "circuitbox".ToIdentifier();
    private static readonly Identifier OxygenTankContainerTag = "oxygentankcontainer".ToIdentifier();
    private static readonly Identifier BatteryCellRechargerTag = "batterycellrecharger".ToIdentifier();
    private static readonly Identifier OxygenSourceTag = "oxygensource".ToIdentifier();
    private static readonly Identifier RefillableOxygenSourceTag = "refillableoxygensource".ToIdentifier();
    private static readonly Identifier MobileBatteryTag = "mobilebattery".ToIdentifier();

    public AIObjectiveStoreItem(Character character, Item item, AIObjectiveManager manager, int requestedCount, string storeItemText = "", bool speakTarget = true)
        : base(character, manager, 1f)
    {
        Item = item;
        RequestedCount = Math.Max(1, requestedCount);
        this.storeItemText = string.IsNullOrWhiteSpace(storeItemText) ? ItemText(item, includePosition: false) : storeItemText;
        this.speakTarget = speakTarget;

        SeedIgnoredCarriedContainers();
        LogStep($"created item={ItemText(Item)} requested={RequestedCount} ignoredCarriedContainers={ignoredContainers.Count} {CharacterStateText()}");
    }

    public override float GetPriority()
    {
        Priority = finished || Abandon ? 0f : 120f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return IsCompleted;
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon) { return; }

        if (MovedCount >= RequestedCount)
        {
            CompleteStore("requested count moved");
            return;
        }

        if (!IsItemStillCarried(Item))
        {
            if (CollectBatchItems().Count == 0)
            {
                if (MovedCount > 0)
                {
                    CompleteStore("no matching carried items remain after moving items");
                }
                else
                {
                    FailStore("item is no longer carried");
                }
                return;
            }
        }

        if (subObjectives.Any()) { return; }

        if (targetContainer == null || targetInventory == null || targetContainer.Removed)
        {
            if (!TryFindTargetContainer())
            {
                return;
            }
        }

        if (targetContainer == null || targetInventory == null)
        {
            if (MovedCount > 0)
            {
                CompleteStore("no more suitable containers after partial move");
            }
            else
            {
                FailStore("no suitable container");
            }
            return;
        }

        if (!IsTargetReachable())
        {
            IgnoreTargetAndContinue("unreachable target");
            return;
        }

        if (!TryAddGoToTarget())
        {
            TransferBatchIntoTarget();
        }

    }

    private bool TryFindTargetContainer()
    {
        if (scanCompleted)
        {
            targetContainer = null;
            targetInventory = null;
            routeItem = null;
            return true;
        }

        bool completed = character.FindItem(
            ref itemIndex,
            out Item foundContainer,
            ignoredItems: ignoredContainers,
            positionalReference: Item,
            customPriorityFunction: TargetPriority);

        if (!completed)
        {
            return false;
        }

        scanCompleted = true;
        targetContainer = foundContainer;
        targetInventory = targetContainer?.GetComponent<ItemContainer>()?.Inventory;
        routeItem = GetRouteItem(targetContainer);
        TargetLocationText = BuildTargetLocationText(targetContainer, routeItem);

        if (targetContainer == null || targetInventory == null)
        {
            LogFail($"scan completed without target item={ItemText(Item)} moved={MovedCount} ignored={ignoredContainers.Count} {CharacterStateText()}");
            return true;
        }

        int sameCount = CountSamePrefabItems(targetInventory);
        float selectedPriority = TargetPriority(targetContainer);
        LogStep($"target selected item={ItemText(Item)} target={ItemText(targetContainer)} route={ItemText(routeItem)} location={TargetLocationText} requested={RequestedCount} moved={MovedCount} sameCount={sameCount} priority={selectedPriority:0.0} {CharacterStateText()}");
        ReportTarget();
        return true;
    }

    private float TargetPriority(Item candidate)
    {
        if (candidate == null || candidate.Removed || candidate == Item) { return 0f; }
        if (candidate.HasTag(IgnoreByAITag)) { return 0f; }
        if (IsDisallowedStorage(candidate)) { return 0f; }
        if (IsCarriedByCharacter(candidate)) { return 0f; }
        if (!candidate.HasAccess(character)) { return 0f; }

        ItemContainer container = candidate.GetComponent<ItemContainer>();
        if (container?.Inventory == null) { return 0f; }
        if (!container.Inventory.CanBePut(Item)) { return 0f; }

        Item rootContainer = candidate.RootContainer ?? candidate;
        if (IsDisallowedStorage(rootContainer)) { return 0f; }
        if (rootContainer.GetComponent<Fabricator>() != null || rootContainer.GetComponent<Deconstructor>() != null) { return 0f; }
        if (IsCarriedByCharacter(rootContainer)) { return 0f; }

        int sameCount = CountSamePrefabItems(container.Inventory);
        bool shouldBeContained = container.ShouldBeContained(Item, out bool restrictionsDefined);
        if (!shouldBeContained) { return 0f; }
        bool preferred = Item.IsContainerPreferred(container, out bool preferencesDefined, out bool isSecondary);

        bool dedicatedPreferredStorage = IsDedicatedPreferredStorage(candidate);
        float priority = 0f;
        if (dedicatedPreferredStorage)
        {
            priority = 30000f;
        }
        else if (sameCount > 0)
        {
            priority = 20000f;
        }
        else if (restrictionsDefined)
        {
            priority = 10000f;
        }
        else if (preferred && preferencesDefined)
        {
            priority = isSecondary ? 7000f : 8500f;
        }
        else if (sameCount > 0)
        {
            priority = 5000f;
        }
        else if (!preferencesDefined)
        {
            priority = candidate.HasTag(Tags.FallbackLocker) ? 500f : 0f;
        }
        else if (preferencesDefined)
        {
            priority = candidate.HasTag(Tags.FallbackLocker) ? 100f : 0f;
        }

        if (priority <= 0f) { return 0f; }
        priority += Math.Min(sameCount, 200) * 25f;
        if (container.Inventory.HowManyCanBePut(Item.Prefab, Item.Condition) > 0)
        {
            priority += 5f;
        }
        return priority;
    }

    private bool IsDedicatedPreferredStorage(Item candidate)
    {
        if (candidate == null || Item == null) { return false; }
        if (IsOxygenTankItem(Item))
        {
            return candidate.HasTag(OxygenTankContainerTag);
        }
        if (IsMobileBatteryItem(Item))
        {
            return candidate.HasTag(BatteryCellRechargerTag);
        }
        return false;
    }

    // Circuit-box inventories are implementation details for wires and logic
    // components; they must never participate in general bot storage.
    private static bool IsDisallowedStorage(Item item)
    {
        return item?.Prefab?.Identifier == CircuitBoxIdentifier;
    }

    private static bool IsOxygenTankItem(Item item)
    {
        if (item?.Prefab == null) { return false; }
        string id = item.Prefab.Identifier.ToString().ToLowerInvariant();
        return id == "oxygentank" ||
            id == "oxygenitetank" ||
            id.Contains("oxygentank", StringComparison.Ordinal) ||
            item.HasTag(OxygenSourceTag) ||
            item.HasTag(RefillableOxygenSourceTag);
    }

    private static bool IsMobileBatteryItem(Item item)
    {
        if (item?.Prefab == null) { return false; }
        string id = item.Prefab.Identifier.ToString().ToLowerInvariant();
        return id == "batterycell" ||
            id == "fulguriumbatterycell" ||
            id.Contains("batterycell", StringComparison.Ordinal) ||
            item.HasTag(MobileBatteryTag);
    }

    private bool IsTargetReachable()
    {
        if (targetContainer == null || routeItem == null) { return false; }
        if (character?.AIController is not HumanAIController humanAI) { return true; }

        bool unreachable = humanAI.PathSteering.PathFinder.FindPath(
            character.SimPosition,
            routeItem.SimPosition,
            character.Submarine,
            errorMsgStr: $"AIObjectiveStoreItem ({character.DisplayName})",
            nodeFilter: node => node.Waypoint.CurrentHull != null).Unreachable;

        if (!unreachable) { return true; }

        ignoredContainers.Add(targetContainer);
        itemIndex = 0;
        scanCompleted = false;
        LogFail($"target unreachable ignored={ItemText(targetContainer)} route={ItemText(routeItem)} {CharacterStateText()}");
        targetContainer = null;
        targetInventory = null;
        routeItem = null;
        TargetLocationText = "";
        targetReported = false;
        return false;
    }

    private bool TryAddGoToTarget()
    {
        if (routeItem == null) { return false; }

        bool added = TryAddSubObjective(ref gotoObjective,
            () => new AIObjectiveGoTo(routeItem, character, objectiveManager)
            {
                CloseEnough = GoToCloseEnough,
                UseDistanceRelativeToAimSourcePos = false
            },
            onCompleted: () =>
            {
                LogStep($"goto completed target={ItemText(targetContainer)} route={ItemText(routeItem)} {CharacterStateText()}");
                RemoveSubObjective(ref gotoObjective);
                TransferBatchIntoTarget();
            },
            onAbandon: () =>
            {
                LogFail($"goto abandoned target={ItemText(targetContainer)} route={ItemText(routeItem)} {CharacterStateText()}");
                RemoveSubObjective(ref gotoObjective);
                IgnoreTargetAndContinue("goto abandoned");
            });

        if (added)
        {
            LogStep($"goto queued target={ItemText(targetContainer)} route={ItemText(routeItem)} closeEnough={GoToCloseEnough:0.0} {CharacterStateText()}");
        }
        return gotoObjective != null;
    }

    private void TransferBatchIntoTarget()
    {
        if (targetInventory == null || targetContainer == null)
        {
            IgnoreTargetAndContinue("missing target inventory");
            return;
        }
        if (IsDisallowedStorage(targetContainer) || IsDisallowedStorage(routeItem))
        {
            IgnoreTargetAndContinue("disallowed storage target");
            return;
        }

        List<Item> items = CollectBatchItems();
        if (items.Count == 0)
        {
            CompleteStore("no matching carried items remain");
            return;
        }

        int movedThisTarget = 0;
        string lastFailure = "none";
        foreach (Item item in items)
        {
            if (TryPutItemIntoTargetInventory(item, targetInventory, out string failure))
            {
                movedThisTarget++;
                MovedCount++;
                continue;
            }
            lastFailure = failure;
            break;
        }

        LogStep($"transfer target={ItemText(targetContainer)} movedThisTarget={movedThisTarget} movedTotal={MovedCount} requested={RequestedCount} queuedItems={items.Count} lastFailure={lastFailure} {CharacterStateText()}");

        if (movedThisTarget > 0)
        {
            RecordTransferDestination(TargetLocationText, movedThisTarget);
        }

        if (MovedCount >= RequestedCount || CollectBatchItems().Count == 0)
        {
            CompleteStore("transfer complete");
            return;
        }

        ignoredContainers.Add(targetContainer);
        itemIndex = 0;
        scanCompleted = false;
        targetContainer = null;
        targetInventory = null;
        routeItem = null;
        TargetLocationText = "";
        targetReported = false;

        if (movedThisTarget <= 0)
        {
            LogFail($"target rejected after zero transfer lastFailure={lastFailure}");
        }
    }

    private bool TryPutItemIntoTargetInventory(Item item, ItemInventory inventory, out string failure)
    {
        failure = "invalid item or inventory";
        if (item == null || item.Removed || inventory == null || item.Prefab == null) { return false; }

        try
        {
            if (inventory.TryPutItem(item, user: character))
            {
                failure = "none";
                return true;
            }
            failure = "TryPutItem(user) returned false";
        }
        catch (Exception ex)
        {
            failure = "TryPutItem(user) error=" + ex.Message;
        }

        for (int slot = 0; slot < inventory.Capacity; slot++)
        {
            try
            {
                if (inventory.HowManyCanBePut(item.Prefab, slot, item.Condition) <= 0) { continue; }
                if (inventory.TryPutItem(item, slot, allowSwapping: false, allowCombine: true, user: character))
                {
                    failure = "none";
                    return true;
                }
                failure = $"slot={slot} TryPutItem=false";
            }
            catch (Exception ex)
            {
                failure = $"slot={slot} error={ex.Message}";
            }
        }
        return false;
    }

    private List<Item> CollectBatchItems()
    {
        var result = new List<Item>();
        if (Item?.Prefab == null || character?.Inventory == null) { return result; }

        int needed = Math.Max(0, RequestedCount - MovedCount);
        if (needed <= 0) { return result; }

        void AddIfMatch(Item item)
        {
            if (result.Count >= needed) { return; }
            if (!IsStorableBatchMatch(item)) { return; }
            if (result.Contains(item)) { return; }
            result.Add(item);
        }

        AddIfMatch(Item);
        foreach (Item item in EnumerateCarriedItems())
        {
            AddIfMatch(item);
        }

        return result;
    }

    private IEnumerable<Item> EnumerateCarriedItems()
    {
        if (character?.Inventory == null) { yield break; }

        var seenItems = new HashSet<Item>();
        var seenInventories = new HashSet<ItemInventory>();
        var pending = new Stack<(ItemInventory Inventory, int Depth)>();

        List<Item> rootItems;
        try
        {
            rootItems = character.Inventory.AllItems.ToList();
        }
        catch
        {
            rootItems = new List<Item>();
        }

        foreach (Item item in rootItems)
        {
            if (item == null || !seenItems.Add(item)) { continue; }
            yield return item;

            ItemInventory nestedInventory = null;
            try { nestedInventory = item.OwnInventory; } catch { }
            if (nestedInventory != null)
            {
                pending.Push((nestedInventory, 1));
            }
        }

        while (pending.Count > 0)
        {
            (ItemInventory inventory, int depth) = pending.Pop();
            if (inventory == null || depth > 6 || !seenInventories.Add(inventory)) { continue; }

            List<Item> items;
            try
            {
                items = inventory.AllItems.ToList();
            }
            catch
            {
                continue;
            }

            foreach (Item item in items)
            {
                if (item == null || !seenItems.Add(item)) { continue; }
                yield return item;

                ItemInventory nestedInventory = null;
                try { nestedInventory = item.OwnInventory; } catch { }
                if (nestedInventory != null && depth < 6)
                {
                    pending.Push((nestedInventory, depth + 1));
                }
            }
        }

        Item leftHand = character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand);
        Item rightHand = character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand);
        if (leftHand != null && seenItems.Add(leftHand)) { yield return leftHand; }
        if (rightHand != null && seenItems.Add(rightHand)) { yield return rightHand; }
    }

    private bool IsStorableBatchMatch(Item item)
    {
        if (item == null || item.Removed || item.Prefab == null || Item?.Prefab == null) { return false; }
        if (item.HasTag(IgnoreByAITag)) { return false; }
        if (item.Prefab.Identifier != Item.Prefab.Identifier) { return false; }
        return IsItemStillCarried(item);
    }

    private int CountSamePrefabItems(ItemInventory inventory)
    {
        if (inventory == null || Item?.Prefab == null) { return 0; }
        int count = 0;
        foreach (Item storedItem in inventory.AllItems)
        {
            if (storedItem?.Prefab?.Identifier == Item.Prefab.Identifier)
            {
                count++;
            }
        }
        return count;
    }

    private void SeedIgnoredCarriedContainers()
    {
        if (character?.Inventory == null) { return; }

        void TryIgnore(Item item)
        {
            if (item == null || item == Item || item.Removed) { return; }
            if (item.GetComponent<ItemContainer>() == null) { return; }
            if (!ignoredContainers.Contains(item))
            {
                ignoredContainers.Add(item);
            }
        }

        foreach (Item item in EnumerateCarriedItems())
        {
            TryIgnore(item);
        }
    }

    private bool IsItemStillCarried(Item item)
    {
        if (item == null || item.Removed || character?.Inventory == null) { return false; }
        if (character.Inventory.AllItems.Contains(item)) { return true; }
        if (character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == item) { return true; }
        if (character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == item) { return true; }
        return item.GetRootInventoryOwner() == character;
    }

    private bool IsCarriedByCharacter(Item item)
    {
        if (item == null || character?.Inventory == null) { return false; }
        if (item.GetRootInventoryOwner() == character) { return true; }
        if (character.Inventory.AllItems.Contains(item)) { return true; }
        if (character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == item) { return true; }
        if (character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == item) { return true; }
        return false;
    }

    private static Item GetRouteItem(Item containerItem)
    {
        if (containerItem == null) { return null; }
        return containerItem.RootContainer ?? containerItem;
    }

    private static string BuildTargetLocationText(Item storageItem, Item routeTarget)
    {
        if (storageItem == null) { return "storage"; }
        string storageName = storageItem.Name.ToString();
        string routeName = routeTarget?.Name.ToString() ?? "";
        if (routeTarget != null && routeTarget != storageItem && !string.IsNullOrWhiteSpace(routeName) && routeName != storageName)
        {
            return $"{storageName} of {routeName}";
        }
        return storageName;
    }

    private void RecordTransferDestination(string location, int count)
    {
        if (count <= 0) { return; }
        location = string.IsNullOrWhiteSpace(location) ? "storage" : location;
        TransferDestinationRecord existing = transferDestinations.FirstOrDefault(
            entry => string.Equals(entry.Location, location, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.Count += count;
            return;
        }
        transferDestinations.Add(new TransferDestinationRecord(location, count));
    }

    private void ReportTarget()
    {
        if (!speakTarget || targetReported || string.IsNullOrWhiteSpace(TargetLocationText)) { return; }
        targetReported = true;
        string fallback = $"Storing {storeItemText} in {TargetLocationText}.";
        string meaning = $"I'm going to store {storeItemText} in {TargetLocationText}.";
        AI_NPCs.Plugin.QueueNaturalOrderReport(
            character,
            meaning,
            "store_smart_target",
            "Convey meaning: " + meaning + " Preserve the item name, quantity, and container names exactly. If this is nested storage, keep the location order as 'subcontainer of container'.",
            10.0,
            fallback);
    }

    private void IgnoreTargetAndContinue(string reason)
    {
        if (targetContainer != null && !ignoredContainers.Contains(targetContainer))
        {
            ignoredContainers.Add(targetContainer);
        }
        LogFail($"ignoring target reason={reason} target={ItemText(targetContainer)} route={ItemText(routeItem)} ignored={ignoredContainers.Count} {CharacterStateText()}");
        targetContainer = null;
        targetInventory = null;
        routeItem = null;
        TargetLocationText = "";
        targetReported = false;
        itemIndex = 0;
        scanCompleted = false;
        RemoveSubObjective(ref gotoObjective);
    }

    private void CompleteStore(string reason)
    {
        StatusText = reason;
        finished = true;
        IsCompleted = true;
        RemoveSubObjective(ref gotoObjective);
        LogStep($"completed reason={reason} moved={MovedCount}/{RequestedCount} {CharacterStateText()}");
    }

    private void FailStore(string reason)
    {
        FailureReason = reason;
        Abandon = true;
        RemoveSubObjective(ref gotoObjective);
        LogFail($"failed reason={reason} moved={MovedCount}/{RequestedCount} {CharacterStateText()}");
    }

    private string CharacterStateText()
    {
        string botName = character == null ? "nil" : character.Name.ToString();
        return $"bot={botName} hull={character?.CurrentHull?.ToString() ?? "nil"} sub={character?.Submarine?.ToString() ?? "nil"} pos={VecText(character?.WorldPosition ?? Vector2.Zero)}";
    }

    private static string ItemText(Item item, bool includePosition = true)
    {
        if (item == null) { return "nil"; }
        string text = $"{item.Name} id={item.ID} prefab={item.Prefab?.Identifier.ToString() ?? "nil"}";
        if (includePosition)
        {
            text += $" pos={VecText(item.WorldPosition)}";
        }
        return text;
    }

    private static string VecText(Vector2 value)
    {
        return $"({value.X:0.0},{value.Y:0.0})";
    }

    private void LogStep(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC StoreItem/C#/STEP] " + message);
    }

    private void LogFail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC StoreItem/C#/FAIL] " + message);
    }

    public override void Reset()
    {
        MovedCount = 0;
        StatusText = "";
        FailureReason = "";
        TargetLocationText = "";
        targetContainer = null;
        targetInventory = null;
        routeItem = null;
        itemIndex = 0;
        scanCompleted = false;
        targetReported = false;
        finished = false;
        transferDestinations.Clear();
        ignoredContainers.Clear();
        SeedIgnoredCarriedContainers();
        RemoveSubObjective(ref gotoObjective);
    }

    public override void OnAbandon()
    {
        LogFail($"abandoned moved={MovedCount}/{RequestedCount} reason={FailureReason} {CharacterStateText()}");
        RemoveSubObjective(ref gotoObjective);
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        RemoveSubObjective(ref gotoObjective);
        base.OnCompleted();
    }
}
