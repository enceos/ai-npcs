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

public class AIObjectiveRefuelReactor : AIObjective
{
    public override Identifier Identifier { get; set; } = "refuel_reactor".ToIdentifier();

    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;

    public Item ReactorItem { get; private set; }
    public Submarine TargetSubmarine => ReactorItem?.Submarine;
    public Item LoadedFuelRod { get; private set; }
    public Item RemovedFuelRod { get; private set; }
    public bool NeedsFuel { get; private set; }
    public bool NoRefuelSlotAvailable { get; private set; }
    public bool ReadyToRun { get; private set; }
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";

    private ItemInventory reactorInventory;
    private Item selectedFuelRod;
    private AIObjectiveGoTo gotoObjective;
    private bool finished;

    private const float MinimumUsableFuelPercentage = 20f;
    private const float GoToCloseEnough = 80f;
    private const float InteractionDistance = 140f;
    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();

    public AIObjectiveRefuelReactor(Character character, AIObjectiveManager manager, float priorityModifier = 1f)
        : base(character, manager, priorityModifier)
    {
        BuildPlan();
    }

    public override float GetPriority()
    {
        Priority = finished || Abandon || NeedsFuel || NoRefuelSlotAvailable ? 0f : 120f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return IsCompleted;
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon || NeedsFuel || NoRefuelSlotAvailable || !ReadyToRun) { return; }

        if (!ValidateTargets())
        {
            Fail("reactor or fuel rod became unavailable");
            return;
        }

        if (subObjectives.Any()) { return; }

        if (!IsCloseEnoughToReactor())
        {
            TryAddGoToReactor();
            return;
        }

        RemoveSubObjective(ref gotoObjective);
        Refuel();
    }

    private void BuildPlan()
    {
        ReadyToRun = false;
        NeedsFuel = false;
        NoRefuelSlotAvailable = false;
        RemovedFuelRod = null;
        LoadedFuelRod = null;
        FailureReason = "";
        StatusText = "";

        if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient)
        {
            FailureReason = "server authority required";
            Abandon = true;
            return;
        }

        ReactorItem = FindNearestReactor();
        reactorInventory = ReactorItem?.OwnInventory;
        if (ReactorItem == null)
        {
            FailureReason = "no accessible reactor";
            Abandon = true;
            LogFail($"plan failed reason={FailureReason} {CharacterStateText()}");
            return;
        }
        if (reactorInventory == null)
        {
            FailureReason = "reactor has no fuel inventory";
            Abandon = true;
            LogFail($"plan failed reason={FailureReason} reactor={ItemText(ReactorItem)} {CharacterStateText()}");
            return;
        }

        Item replaceableRod = FindLowestDepletedInstalledRod();
        int emptySlot = FindFirstEmptySlot();
        if (replaceableRod == null && emptySlot < 0)
        {
            NoRefuelSlotAvailable = true;
            StatusText = "reactor has no depleted rods or empty fuel slots";
            finished = true;
            LogStep($"plan complete without transfer reason={StatusText} reactor={ReactorStateText()} {CharacterStateText()}");
            return;
        }

        selectedFuelRod = FindBestCarriedFuelRod();
        if (selectedFuelRod == null)
        {
            NeedsFuel = true;
            StatusText = "usable fuel rod required";
            LogStep($"plan waiting for GET reason={StatusText} reactor={ReactorStateText()} {CharacterStateText()}");
            return;
        }

        if (replaceableRod == null && FindCompatibleEmptyFuelSlot(selectedFuelRod) < 0)
        {
            FailureReason = "reactor has no compatible empty fuel slot";
            Abandon = true;
            LogFail($"plan failed reason={FailureReason} fuel={ItemText(selectedFuelRod)} reactor={ReactorStateText()} {CharacterStateText()}");
            return;
        }

        ReadyToRun = true;
        LogStep($"plan ready reactor={ReactorStateText()} fuel={ItemText(selectedFuelRod)} replace={ItemText(replaceableRod)} {CharacterStateText()}");
    }

    private Item FindNearestReactor()
    {
        Submarine targetSubmarine = character?.CurrentHull?.Submarine ?? character?.Submarine ?? Submarine.MainSub;
        if (targetSubmarine == null) { return null; }

        Item best = null;
        float bestDistance = float.MaxValue;
        foreach (Item item in Item.ItemList)
        {
            if (item == null || item.Removed || item.Submarine != targetSubmarine) { continue; }
            if (item.HasTag(IgnoreByAITag) || item.Condition <= 0f) { continue; }
            if (item.GetComponent<Reactor>() == null || item.OwnInventory == null) { continue; }
            if (!item.HasAccess(character)) { continue; }

            float distance = Vector2.DistanceSquared(character.WorldPosition, item.WorldPosition);
            if (distance >= bestDistance) { continue; }
            best = item;
            bestDistance = distance;
        }
        return best;
    }

    private bool ValidateTargets()
    {
        if (ReactorItem == null || ReactorItem.Removed || ReactorItem.OwnInventory == null) { return false; }
        reactorInventory = ReactorItem.OwnInventory;
        if (!IsUsableFuelRod(selectedFuelRod) || !IsCarriedByCharacter(selectedFuelRod))
        {
            selectedFuelRod = FindBestCarriedFuelRod();
        }
        return selectedFuelRod != null;
    }

    private Item FindLowestDepletedInstalledRod()
    {
        return EnumerateInstalledFuelRods()
            .Where(item => item.Condition <= 0f)
            .OrderBy(item => item.ConditionPercentage)
            .ThenBy(item => item.ID)
            .FirstOrDefault();
    }

    private int FindFirstEmptySlot()
    {
        if (reactorInventory == null) { return -1; }
        for (int slot = 0; slot < reactorInventory.Capacity; slot++)
        {
            try
            {
                if (reactorInventory.GetItemAt(slot) == null) { return slot; }
            }
            catch { }
        }
        return -1;
    }

    private int FindCompatibleEmptyFuelSlot(Item fuelRod)
    {
        if (reactorInventory == null || fuelRod?.Prefab == null) { return -1; }
        for (int slot = 0; slot < reactorInventory.Capacity; slot++)
        {
            try
            {
                if (reactorInventory.GetItemAt(slot) != null) { continue; }
                if (reactorInventory.HowManyCanBePut(fuelRod.Prefab, slot, fuelRod.Condition) > 0) { return slot; }
            }
            catch { }
        }
        return -1;
    }

    private IEnumerable<Item> EnumerateInstalledFuelRods()
    {
        if (reactorInventory == null) { yield break; }
        List<Item> items;
        try { items = reactorInventory.AllItems.ToList(); }
        catch { yield break; }

        foreach (Item item in items)
        {
            if (item == null || item.Removed || item.HasTag(IgnoreByAITag)) { continue; }
            if (item.HasTag(Tags.ReactorFuel)) { yield return item; }
        }
    }

    private Item FindBestCarriedFuelRod()
    {
        return EnumerateCarriedItems()
            .Where(IsUsableFuelRod)
            .OrderByDescending(item => item.ConditionPercentage)
            .ThenByDescending(item => item.Condition)
            .ThenBy(item => item.ID)
            .FirstOrDefault();
    }

    private static bool IsUsableFuelRod(Item item)
    {
        return item != null &&
            !item.Removed &&
            !item.HasTag(IgnoreByAITag) &&
            item.HasTag(Tags.ReactorFuel) &&
            item.ConditionPercentage >= MinimumUsableFuelPercentage;
    }

    private IEnumerable<Item> EnumerateCarriedItems()
    {
        if (character?.Inventory == null) { yield break; }

        var seenItems = new HashSet<Item>();
        var seenInventories = new HashSet<ItemInventory>();
        var pending = new Stack<(ItemInventory Inventory, int Depth)>();

        List<Item> rootItems;
        try { rootItems = character.Inventory.AllItems.ToList(); }
        catch { rootItems = new List<Item>(); }

        foreach (Item item in rootItems)
        {
            if (item == null || !seenItems.Add(item)) { continue; }
            yield return item;
            if (item.OwnInventory != null) { pending.Push((item.OwnInventory, 1)); }
        }

        while (pending.Count > 0)
        {
            (ItemInventory inventory, int depth) = pending.Pop();
            if (inventory == null || depth > 6 || !seenInventories.Add(inventory)) { continue; }

            List<Item> items;
            try { items = inventory.AllItems.ToList(); }
            catch { continue; }

            foreach (Item item in items)
            {
                if (item == null || !seenItems.Add(item)) { continue; }
                yield return item;
                if (item.OwnInventory != null && depth < 6)
                {
                    pending.Push((item.OwnInventory, depth + 1));
                }
            }
        }

        Item rightHand = character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand);
        Item leftHand = character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand);
        if (rightHand != null && seenItems.Add(rightHand)) { yield return rightHand; }
        if (leftHand != null && seenItems.Add(leftHand)) { yield return leftHand; }
    }

    private bool IsCarriedByCharacter(Item item)
    {
        if (item == null || item.Removed || character?.Inventory == null) { return false; }
        if (item.GetRootInventoryOwner() == character) { return true; }
        if (character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == item) { return true; }
        if (character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == item) { return true; }
        return character.Inventory.AllItems.Contains(item);
    }

    private bool IsCloseEnoughToReactor()
    {
        try
        {
            if (character.CanInteractWith(ReactorItem, false)) { return true; }
        }
        catch { }
        return Vector2.DistanceSquared(character.WorldPosition, ReactorItem.WorldPosition) <= InteractionDistance * InteractionDistance;
    }

    private void TryAddGoToReactor()
    {
        if (gotoObjective != null) { return; }

        bool added = TryAddSubObjective(ref gotoObjective,
            () => new AIObjectiveGoTo(ReactorItem, character, objectiveManager)
            {
                CloseEnough = GoToCloseEnough,
                UseDistanceRelativeToAimSourcePos = false
            },
            onCompleted: () =>
            {
                LogStep($"goto completed reactor={ItemText(ReactorItem)} {CharacterStateText()}");
                RemoveSubObjective(ref gotoObjective);
            },
            onAbandon: () =>
            {
                LogFail($"goto abandoned reactor={ItemText(ReactorItem)} {CharacterStateText()}");
                RemoveSubObjective(ref gotoObjective);
                Fail("could not reach reactor");
            });

        if (added)
        {
            LogStep($"goto queued reactor={ItemText(ReactorItem)} closeEnough={GoToCloseEnough:0.0} {CharacterStateText()}");
        }
    }

    private void Refuel()
    {
        if (GameMain.NetworkMember != null && GameMain.NetworkMember.IsClient)
        {
            Fail("server authority required");
            return;
        }

        Item depletedRod = FindLowestDepletedInstalledRod();
        bool inserted;

        if (depletedRod != null)
        {
            inserted = TrySwapFuelRod(selectedFuelRod, depletedRod);
        }
        else
        {
            int emptySlot = FindCompatibleEmptyFuelSlot(selectedFuelRod);
            if (emptySlot < 0)
            {
                Fail("reactor no longer has a depleted rod or compatible empty fuel slot");
                return;
            }
            inserted = TryInsertFuelRod(selectedFuelRod, emptySlot);
        }

        if (!inserted || !IsInReactorInventory(selectedFuelRod))
        {
            Fail("reactor rejected the fuel rod");
            return;
        }

        LoadedFuelRod = selectedFuelRod;
        if (depletedRod != null && RemovedFuelRod == null)
        {
            LogFail($"reactor refueled but depleted rod could not be moved to bot inventory depleted={ItemText(depletedRod)} {CharacterStateText()}");
        }
        Complete("reactor refueled");
    }

    private bool TryInsertFuelRod(Item fuelRod, int slot)
    {
        if (reactorInventory == null || fuelRod == null || slot < 0 || slot >= reactorInventory.Capacity) { return false; }
        try
        {
            if (reactorInventory.GetItemAt(slot) != null)
            {
                LogFail($"empty fuel slot became occupied slot={slot} item={ItemText(fuelRod)} reactor={ItemText(ReactorItem)}");
                return false;
            }
            if (reactorInventory.HowManyCanBePut(fuelRod.Prefab, slot, fuelRod.Condition) <= 0) { return false; }
            bool inserted = reactorInventory.TryPutItem(fuelRod, slot, allowSwapping: false, allowCombine: false, user: character);
            if (inserted)
            {
                LogStep($"inserted one fuel rod into empty slot={slot} item={ItemText(fuelRod)} reactor={ItemText(ReactorItem)}");
            }
            return inserted;
        }
        catch (Exception ex)
        {
            LogFail($"empty-slot fuel insert error slot={slot} error={ex.Message} item={ItemText(fuelRod)}");
            return false;
        }
    }

    private bool TrySwapFuelRod(Item fuelRod, Item depletedRod)
    {
        int slot = FindInventorySlot(reactorInventory, depletedRod);
        if (slot < 0)
        {
            LogFail($"could not locate depleted rod slot depleted={ItemText(depletedRod)} reactor={ItemText(ReactorItem)}");
            return false;
        }

        try
        {
            bool swapped = reactorInventory.TryPutItem(fuelRod, slot, allowSwapping: true, allowCombine: false, user: character);
            if (!swapped || !IsInReactorInventory(fuelRod))
            {
                LogFail($"fuel swap returned false slot={slot} fresh={ItemText(fuelRod)} depleted={ItemText(depletedRod)}");
                return false;
            }
        }
        catch (Exception ex)
        {
            LogFail($"fuel swap error slot={slot} error={ex.Message} fresh={ItemText(fuelRod)} depleted={ItemText(depletedRod)}");
            return false;
        }

        if (IsCarriedByCharacter(depletedRod) || TryMoveItemToCharacter(depletedRod, fuelRod))
        {
            RemovedFuelRod = depletedRod;
        }
        LogStep($"swapped reactor fuel slot={slot} fresh={ItemText(fuelRod)} depleted={ItemText(depletedRod)} displacedCarried={IsCarriedByCharacter(depletedRod)}");
        return true;
    }

    private static int FindInventorySlot(ItemInventory inventory, Item item)
    {
        if (inventory == null || item == null) { return -1; }
        for (int slot = 0; slot < inventory.Capacity; slot++)
        {
            try
            {
                if (inventory.GetItemAt(slot) == item) { return slot; }
            }
            catch { }
        }
        return -1;
    }

    private bool TryMoveItemToCharacter(Item item, Item protectedItem)
    {
        if (item == null || item.Removed || character?.Inventory == null) { return false; }
        if (IsCarriedByCharacter(item)) { return true; }

        try
        {
            if (character.Inventory.TryPutItem(item, user: character) && IsCarriedByCharacter(item)) { return true; }
        }
        catch { }

        foreach (Item carriedContainer in EnumerateCarriedItems().ToList())
        {
            if (carriedContainer == null || carriedContainer == item || carriedContainer == protectedItem) { continue; }
            ItemInventory inventory = carriedContainer.OwnInventory;
            if (inventory == null || inventory == reactorInventory) { continue; }
            try
            {
                if (inventory.TryPutItem(item, user: character) && IsCarriedByCharacter(item)) { return true; }
            }
            catch { }
        }

        if (TryPutInHand(item, protectedItem, InvSlotType.RightHand)) { return true; }
        if (TryPutInHand(item, protectedItem, InvSlotType.LeftHand)) { return true; }
        return false;
    }

    private bool TryPutInHand(Item item, Item protectedItem, InvSlotType slot)
    {
        Item held = character.Inventory.GetItemInLimbSlot(slot);
        if (held != null && held != protectedItem)
        {
            try { held.Unequip(character); } catch { }
            held = character.Inventory.GetItemInLimbSlot(slot);
        }
        if (held != null) { return false; }

        try
        {
            return character.Inventory.TryPutItem(item, character, new[] { slot }, createNetworkEvent: true, ignoreCondition: false) &&
                IsCarriedByCharacter(item);
        }
        catch { return false; }
    }

    private bool IsInReactorInventory(Item item)
    {
        if (item == null || reactorInventory == null) { return false; }
        if (item.ParentInventory == reactorInventory) { return true; }
        try { return reactorInventory.AllItems.Contains(item); }
        catch { return false; }
    }

    private void Complete(string reason)
    {
        StatusText = reason;
        finished = true;
        IsCompleted = true;
        ReadyToRun = false;
        RemoveSubObjective(ref gotoObjective);
        LogStep($"completed reason={reason} loaded={ItemText(LoadedFuelRod)} removed={ItemText(RemovedFuelRod)} reactor={ReactorStateText()} {CharacterStateText()}");
    }

    private void Fail(string reason)
    {
        FailureReason = reason;
        ReadyToRun = false;
        RemoveSubObjective(ref gotoObjective);
        Abandon = true;
        LogFail($"failed reason={reason} fuel={ItemText(selectedFuelRod)} reactor={ReactorStateText()} {CharacterStateText()}");
    }

    private string ReactorStateText()
    {
        if (ReactorItem == null || reactorInventory == null) { return "nil"; }
        string rods = string.Join(",", EnumerateInstalledFuelRods().Select(item => $"{item.Name}#{item.ID}:{item.ConditionPercentage:0.0}%"));
        return $"{ItemText(ReactorItem)} capacity={reactorInventory.Capacity} rods=[{rods}]";
    }

    private string CharacterStateText()
    {
        string botName = character == null ? "nil" : character.Name.ToString();
        return $"bot={botName} hull={character?.CurrentHull?.ToString() ?? "nil"} sub={character?.Submarine?.ToString() ?? "nil"} pos={VecText(character?.WorldPosition ?? Vector2.Zero)}";
    }

    private static string ItemText(Item item)
    {
        if (item == null) { return "nil"; }
        return $"{item.Name} id={item.ID} prefab={item.Prefab?.Identifier.ToString() ?? "nil"} condition={item.ConditionPercentage:0.0}% pos={VecText(item.WorldPosition)}";
    }

    private static string VecText(Vector2 value)
    {
        return $"({value.X:0.0},{value.Y:0.0})";
    }

    private void LogStep(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC RefuelReactor/C#/STEP] " + message);
    }

    private void LogFail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC RefuelReactor/C#/FAIL] " + message);
    }

    public override void Reset()
    {
        RemoveSubObjective(ref gotoObjective);
        finished = false;
        Abandon = false;
        BuildPlan();
    }

    public override void OnAbandon()
    {
        RemoveSubObjective(ref gotoObjective);
        LogFail($"abandoned reason={FailureReason} reactor={ReactorStateText()} {CharacterStateText()}");
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        RemoveSubObjective(ref gotoObjective);
        base.OnCompleted();
    }
}
