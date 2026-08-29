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

/// <summary>
/// Repairs damaged systems in the beacon, wreck, or other non-home interior
/// where the bot is currently standing.
///
/// Lua owns command routing, optional natural-language reports, and continuation
/// of the parsed order queue. This objective owns target rescans, vanilla repair
/// subobjectives, tool preparation, cancellation, and cleanup. It never calls an
/// AI provider, so enabling this behavior cannot add Player2/API token usage.
/// </summary>
public class AIObjectiveRepairOffHomeInterior : AIObjective
{
    /// <summary>
    /// Vanilla AIObjectiveRepairItem allows friendly submarines, but a neutral
    /// wreck is neither the home nor a friendly submarine. Each subobjective
    /// evaluates that rule independently, so the override must live on the
    /// repair-item child rather than only on this parent objective.
    /// </summary>
    private sealed class RepairItemInAnySubObjective : AIObjectiveRepairItem
    {
        public override bool AllowInAnySub => true;

        public RepairItemInAnySubObjective(
            Character character,
            Item item,
            AIObjectiveManager manager,
            float priorityModifier = 1f,
            bool isPriority = false)
            : base(character, item, manager, priorityModifier, isPriority)
        {
        }
    }

    public override Identifier Identifier { get; set; } = "repair_off_home_interior".ToIdentifier();

    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => !Abandon;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;

    public Submarine TargetSubmarine { get; }
    public Item CurrentTarget { get; private set; }
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";
    public string OutcomeCode { get; private set; } = "";
    public int RepairedCount { get; private set; }
    public int LastScannedCount { get; private set; }
    public int LastBrokenCount { get; private set; }
    public int LastMatchedCount { get; private set; }
    public int LastUnusableCount { get; private set; }

    private const float BrokenConditionThreshold = 80f;
    private const float PriorityWhileActive = 120f;
    private const int MaximumNestedInventoryDepth = 6;

    private static readonly Identifier DoorTag = "door".ToIdentifier();
    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();
    private static readonly Identifier MultitoolTag = "multitool".ToIdentifier();
    private static readonly Identifier RepairPackTag = "repairpack".ToIdentifier();
    private static readonly Identifier ElectricalRepairToolTag = "electricalrepairtool".ToIdentifier();
    private static readonly Identifier MechanicalRepairToolTag = "mechanicalrepairtool".ToIdentifier();
    private static readonly Identifier ScrewdriverTag = "screwdriver".ToIdentifier();
    private static readonly Identifier ScrewdriverItemTag = "screwdriveritem".ToIdentifier();
    private static readonly Identifier WrenchTag = "wrench".ToIdentifier();
    private static readonly Identifier WrenchItemTag = "wrenchitem".ToIdentifier();

    private static readonly HashSet<string> GenericTargets = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "all",
        "everything",
        "systems",
        "system",
        "components",
        "component",
        "items",
        "item",
        "objects",
        "object",
        "room",
        "interior",
        "here",
        "repair",
        "repairs",
        "damaged",
        "broken"
    };
    private sealed class TargetClaim
    {
        public WeakReference<AIObjectiveRepairOffHomeInterior> Owner { get; }

        public TargetClaim(AIObjectiveRepairOffHomeInterior owner)
        {
            Owner = new WeakReference<AIObjectiveRepairOffHomeInterior>(owner);
        }
    }

    private static readonly object TargetClaimsLock = new();
    private static readonly ConditionalWeakTable<Item, TargetClaim> TargetClaims = new();

    private readonly string target;
    private readonly string targetType;
    private readonly bool filteredTarget;
    private readonly HashSet<Item> skippedTargets = new();

    private RepairItemInAnySubObjective repairObjective;
    private Item claimedTarget;
    private string pendingFailureReason;
    private bool finished;

    public AIObjectiveRepairOffHomeInterior(
        Character character,
        AIObjectiveManager manager,
        Submarine targetSubmarine,
        string target = "",
        string targetType = "",
        float priorityModifier = 1f)
        : base(character, manager, priorityModifier)
    {
        TargetSubmarine = targetSubmarine;

        string normalizedTarget = NormalizeSearchText(target);
        string normalizedTargetType = NormalizeSearchText(targetType);
        // Generic words are stripped independently. "system reactor" therefore
        // targets reactors instead of letting the word "system" broaden the scan.
        this.target = IsGenericToken(normalizedTarget) ? "" : normalizedTarget;
        this.targetType = IsGenericToken(normalizedTargetType) ? "" : normalizedTargetType;
        filteredTarget = !string.IsNullOrEmpty(this.target) || !string.IsNullOrEmpty(this.targetType);

        if (character == null || manager == null)
        {
            Fail("repair objective manager is unavailable");
            return;
        }
        if (TargetSubmarine == null)
        {
            Fail("repair interior is unavailable");
            return;
        }

        LogStep(
            $"created targetSub={SubmarineText(TargetSubmarine)} " +
            $"target={SearchText(this.target)} type={SearchText(this.targetType)} " +
            CharacterStateText());
    }

    public override float GetPriority()
    {
        Priority = finished || Abandon ? 0f : PriorityWhileActive;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return IsCompleted;
    }

    public override void Update(float deltaTime)
    {
        // A repair child may be busy in its own get-item, refuel, or go-to
        // objective, which prevents the parent's Act method from running. Guard
        // the active chain here, but defer Fail until Act: firing the Lua terminal
        // callback while AIObjective.Update is iterating subobjectives can mutate
        // that list inside List.ForEach.
        if (!finished &&
            !Abandon &&
            repairObjective != null &&
            string.IsNullOrEmpty(pendingFailureReason))
        {
            pendingFailureReason = ActiveRepairInvalidReason();
            if (!string.IsNullOrEmpty(pendingFailureReason))
            {
                LogFail(
                    $"repair chain canceled before update reason={pendingFailureReason} " +
                    $"item={ItemText(CurrentTarget)} {CharacterStateText()}");
                CleanupActiveRepair();
            }
        }

        base.Update(deltaTime);
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon) { return; }

        if (!string.IsNullOrEmpty(pendingFailureReason))
        {
            string reason = pendingFailureReason;
            pendingFailureReason = null;
            Fail(reason);
            return;
        }

        if (character.LockHands)
        {
            Fail("bot is handcuffed and cannot continue repairs");
            return;
        }

        if (!ValidateInterior())
        {
            Fail("bot is no longer inside that structure");
            return;
        }

        if (repairObjective != null || subObjectives.Any()) { return; }

        Item nextTarget = FindNextTarget(
            out int scanned,
            out int broken,
            out int matched,
            out int unusable);

        LastScannedCount = scanned;
        LastBrokenCount = broken;
        LastMatchedCount = matched;
        LastUnusableCount = unusable;

        LogStep(
            $"scan sub={SubmarineText(TargetSubmarine)} scanned={scanned} broken={broken} " +
            $"matched={matched} unusable={unusable} skipped={skippedTargets.Count} " +
            $"selected={ItemText(nextTarget)}");

        if (nextTarget == null)
        {
            if (broken > 0 && filteredTarget && matched == 0)
            {
                if (RepairedCount > 0)
                {
                    Complete($"I finished repairing {TargetOrType()} in this interior.");
                }
                else
                {
                    Fail($"I could not find a broken {TargetOrType()} in this interior.");
                }
            }
            else if (broken > 0)
            {
                if (RepairedCount > 0)
                {
                    Complete(
                        "I repaired what I could, but couldn't reach every remaining broken system in this interior.",
                        "partial");
                }
                else
                {
                    Fail("I couldn't reach any broken systems in this interior.");
                }
            }
            else
            {
                Complete(
                    RepairedCount > 0
                        ? "I finished repairing the broken systems in this interior."
                        : "All broken systems in this interior are already repaired.");
            }
            return;
        }

        QueueRepair(nextTarget);
    }

    private string ActiveRepairInvalidReason()
    {
        if (character == null || character.Removed || character.IsDead)
        {
            return "bot can no longer repair that structure";
        }
        if (character.LockHands)
        {
            return "bot is handcuffed and cannot continue repairs";
        }
        if (CurrentTarget == null || CurrentTarget.Removed)
        {
            return "repair target is no longer available";
        }
        if (!ValidateInterior())
        {
            return "bot is no longer inside that structure";
        }
        return "";
    }

    private void QueueRepair(Item item)
    {
        if (!TryClaimTarget(item))
        {
            LogStep($"repair target claimed by another objective item={ItemText(item)}");
            return;
        }

        Item queuedItem = item;
        try
        {
            CurrentTarget = item;

            // Vanilla AIObjectiveRepairItem owns pathing, repair interaction, aim,
            // required-item acquisition, repair-tool use, and its own cleanup.
            // We only supplement its tool preparation for nested carried containers.
            PrepareRepairTools(item);

            bool added = TryAddSubObjective(
                ref repairObjective,
                () =>
                {
                    RepairItemInAnySubObjective objective = new(
                        character,
                        queuedItem,
                        objectiveManager,
                        priorityModifier: 1f,
                        isPriority: true)
                    {
                        BasePriority = PriorityWhileActive
                    };
                    objective.AbortCondition = _ => queuedItem.Removed || !ValidateInterior();
                    return objective;
                },
                onCompleted: () =>
                {
                    bool repairedByCharacter = false;
                    try
                    {
                        repairedByCharacter =
                            queuedItem.Repairables?.Any(r => r?.CurrentFixer == character) == true;
                    }
                    catch { }

                    bool actuallyRepaired =
                        !queuedItem.Removed &&
                        queuedItem.IsFullCondition &&
                        repairedByCharacter;
                    LogStep(
                        $"repair child completed item={ItemText(queuedItem)} " +
                        $"fullCondition={(!queuedItem.Removed && queuedItem.IsFullCondition)} " +
                        $"repairedByCharacter={repairedByCharacter} {CharacterStateText()}");
                    StopRepairingTarget(queuedItem);
                    if (actuallyRepaired)
                    {
                        RepairedCount++;
                    }
                    else
                    {
                        // Vanilla may complete its child when another fixer takes
                        // responsibility. Do not count that as our completed work.
                        skippedTargets.Add(queuedItem);
                    }
                    ReleaseTargetClaim(queuedItem);
                    RemoveSubObjective(ref repairObjective);
                    CurrentTarget = null;
                },
                onAbandon: () =>
                {
                    LogFail($"repair abandoned item={ItemText(queuedItem)} {CharacterStateText()}");
                    skippedTargets.Add(queuedItem);
                    StopRepairingTarget(queuedItem);
                    ReleaseTargetClaim(queuedItem);
                    RemoveSubObjective(ref repairObjective);
                    CurrentTarget = null;
                });

            if (!added)
            {
                skippedTargets.Add(queuedItem);
                StopRepairingTarget(queuedItem);
                ReleaseTargetClaim(queuedItem);
                RemoveSubObjective(ref repairObjective);
                CurrentTarget = null;
                LogFail($"could not queue repair item={ItemText(queuedItem)} {CharacterStateText()}");
                return;
            }

            LogStep($"repair queued item={ItemText(queuedItem)} {CharacterStateText()}");
        }
        catch (Exception ex)
        {
            skippedTargets.Add(queuedItem);
            CleanupActiveRepair();
            LogFail(
                $"repair initialization failed item={ItemText(queuedItem)} " +
                $"error={ex.Message} {CharacterStateText()}");
        }
    }

    private Item FindNextTarget(
        out int scanned,
        out int broken,
        out int matched,
        out int unusable)
    {
        scanned = 0;
        broken = 0;
        matched = 0;
        unusable = 0;

        Item bestItem = null;
        float bestDistanceSquared = float.MaxValue;
        float bestCondition = 100f;

        foreach (Item item in Item.RepairableItems)
        {
            if (item == null || item.Removed) { continue; }
            scanned++;

            if (item.HasTag(DoorTag)) { continue; }
            if (!BelongsToTargetInterior(item)) { continue; }
            if (item.ConditionPercentage >= BrokenConditionThreshold) { continue; }
            if (item.IsClaimedByBallastFlora) { continue; }
            broken++;

            if (!TargetMatches(item)) { continue; }
            matched++;

            if (skippedTargets.Contains(item)) { continue; }
            if (IsClaimedByAnother(item))
            {
                unusable++;
                continue;
            }
            if (item.Repairables == null || item.Repairables.Count == 0) { continue; }

            // Reuse the vanilla repair scanner's character-sensitive viability
            // rules (IgnoreByAI, interaction, fire/enemy hazards, connected
            // submarines, outposts, and ballast flora) before queueing a child.
            bool viable = false;
            try
            {
                viable =
                    character?.AIController is HumanAIController humanAI &&
                    AIObjectiveRepairItems.ViableForRepair(item, character, humanAI);
            }
            catch (Exception ex)
            {
                LogFail($"viability check error item={ItemText(item)} error={ex.Message}");
            }
            if (!viable)
            {
                unusable++;
                continue;
            }

            float distanceSquared = Vector2.DistanceSquared(character.WorldPosition, item.WorldPosition);
            float condition = item.ConditionPercentage;
            if (bestItem == null ||
                distanceSquared < bestDistanceSquared ||
                (Math.Abs(distanceSquared - bestDistanceSquared) < 0.001f && condition < bestCondition))
            {
                bestItem = item;
                bestDistanceSquared = distanceSquared;
                bestCondition = condition;
            }
        }

        return bestItem;
    }

    private bool ValidateInterior()
    {
        if (character == null || character.Removed || character.IsDead) { return false; }
        if (TargetSubmarine == null || TargetSubmarine.Removed) { return false; }
        if (character.Submarine != TargetSubmarine || character.CurrentHull == null) { return false; }
        return true;
    }

    private bool BelongsToTargetInterior(Item item)
    {
        if (item.Submarine == TargetSubmarine) { return true; }
        try
        {
            return TargetSubmarine.IsEntityFoundOnThisSub(item, includingConnectedSubs: false);
        }
        catch
        {
            return false;
        }
    }

    private bool TargetMatches(Item item)
    {
        if (!filteredTarget) { return true; }
        if (item?.Prefab == null) { return false; }

        string name = NormalizeSearchText(item.Name);
        string identifier = NormalizeSearchText(item.Prefab.Identifier.ToString());
        bool targetFound = ContainsSearch(name, identifier, target);
        bool typeFound = ContainsSearch(name, identifier, targetType);

        // Target and type are alternative classifier hints. Requiring both here
        // would reject valid item names when only one hint survives normalization.
        return targetFound || typeFound;
    }

    private void PrepareRepairTools(Item repairItem)
    {
        if (repairItem?.Repairables == null || character?.Inventory == null) { return; }

        foreach (Repairable repairable in repairItem.Repairables)
        {
            if (repairable == null) { continue; }
            if (HasRequiredItems(repairable)) { continue; }

            bool equippedExactRequirement = false;
            if (repairable.RequiredItems != null &&
                repairable.RequiredItems.TryGetValue(
                    RelatedItem.RelationType.Equipped,
                    out List<RelatedItem> requiredItems))
            {
                foreach (RelatedItem requiredItem in requiredItems)
                {
                    if (requiredItem == null) { continue; }
                    Item candidate = FindBestCarriedTool(item => requiredItem.MatchesItem(item));
                    if (candidate == null) { continue; }
                    equippedExactRequirement |= TryEquipTool(candidate, "exact requirement");
                    if (HasRequiredItems(repairable)) { break; }
                }
            }

            if (!HasRequiredItems(repairable))
            {
                Item fallback = FindBestCarriedTool(item => MatchesSkillFallback(item, repairable));
                if (fallback != null)
                {
                    TryEquipTool(fallback, equippedExactRequirement ? "skill fallback after exact match" : "skill fallback");
                }
            }
        }
    }

    private bool HasRequiredItems(Repairable repairable)
    {
        try { return repairable.HasRequiredItems(character, false); }
        catch { return false; }
    }

    private Item FindBestCarriedTool(Func<Item, bool> predicate)
    {
        Item best = null;
        float bestScore = float.MinValue;

        foreach (Item item in EnumerateCarriedItems())
        {
            if (item == null || item.Removed || item.Condition <= 0f) { continue; }
            if (item.HasTag(IgnoreByAITag)) { continue; }

            bool matches;
            try { matches = predicate(item); }
            catch (Exception ex)
            {
                LogFail($"tool matcher error tool={ItemText(item)} error={ex.Message}");
                continue;
            }
            if (!matches) { continue; }

            float score = item.Prefab?.AddedRepairSpeedMultiplier ?? 0f;
            if (item.HasTag(MultitoolTag) || item.HasTag(RepairPackTag)) { score += 0.25f; }
            if (IsHeld(item)) { score += 1f; }
            if (best == null || score > bestScore || (Math.Abs(score - bestScore) < 0.001f && item.ID < best.ID))
            {
                best = item;
                bestScore = score;
            }
        }

        return best;
    }

    private IEnumerable<Item> EnumerateCarriedItems()
    {
        if (character?.Inventory == null) { yield break; }

        HashSet<Item> seenItems = new();
        HashSet<ItemInventory> seenInventories = new();
        Stack<(ItemInventory Inventory, int Depth)> pending = new();

        List<Item> rootItems;
        try { rootItems = character.Inventory.AllItems.ToList(); }
        catch { rootItems = new List<Item>(); }

        foreach (Item item in rootItems)
        {
            if (item == null || !seenItems.Add(item)) { continue; }
            yield return item;
            if (item.OwnInventory != null)
            {
                pending.Push((item.OwnInventory, 1));
            }
        }

        while (pending.Count > 0)
        {
            (ItemInventory inventory, int depth) = pending.Pop();
            if (inventory == null ||
                depth > MaximumNestedInventoryDepth ||
                !seenInventories.Add(inventory))
            {
                continue;
            }

            List<Item> nestedItems;
            try { nestedItems = inventory.AllItems.ToList(); }
            catch { continue; }

            foreach (Item item in nestedItems)
            {
                if (item == null || !seenItems.Add(item)) { continue; }
                yield return item;
                if (item.OwnInventory != null && depth < MaximumNestedInventoryDepth)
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

    private bool MatchesSkillFallback(Item item, Repairable repairable)
    {
        bool electrical = false;
        bool mechanical = false;

        if (repairable.RequiredSkills != null)
        {
            foreach (Skill skill in repairable.RequiredSkills)
            {
                string identifier = NormalizeSearchText(skill?.Identifier.ToString());
                electrical |= identifier.Contains("electrical", StringComparison.Ordinal);
                mechanical |= identifier.Contains("mechanical", StringComparison.Ordinal);
            }
        }

        if (item.HasTag(MultitoolTag) || item.HasTag(RepairPackTag)) { return true; }
        if (electrical &&
            (item.HasTag(ElectricalRepairToolTag) ||
             item.HasTag(ScrewdriverTag) ||
             item.HasTag(ScrewdriverItemTag)))
        {
            return true;
        }
        if (mechanical &&
            (item.HasTag(MechanicalRepairToolTag) ||
             item.HasTag(WrenchTag) ||
             item.HasTag(WrenchItemTag)))
        {
            return true;
        }

        // If the repairable does not expose a useful skill identifier, retain
        // the Lua workflow's generic electrical-or-mechanical fallback.
        return !electrical && !mechanical &&
            (item.HasTag(ElectricalRepairToolTag) ||
             item.HasTag(MechanicalRepairToolTag) ||
             item.HasTag(ScrewdriverTag) ||
             item.HasTag(ScrewdriverItemTag) ||
             item.HasTag(WrenchTag) ||
             item.HasTag(WrenchItemTag));
    }

    private bool TryEquipTool(Item tool, string reason)
    {
        if (tool == null || tool.Removed || character?.Inventory == null) { return false; }
        if (IsHeld(tool)) { return true; }

        bool requested = false;
        if (character.AIController is HumanAIController humanAI)
        {
            try
            {
                requested = humanAI.TakeItem(
                    tool,
                    character.Inventory,
                    true,
                    false,
                    true,
                    true,
                    true);
            }
            catch (Exception ex)
            {
                LogFail($"tool TakeItem error reason={reason} tool={ItemText(tool)} error={ex.Message}");
            }
        }

        if (!IsHeld(tool))
        {
            foreach (InvSlotType slot in new[] { InvSlotType.RightHand, InvSlotType.LeftHand })
            {
                try
                {
                    if (character.Inventory.TryPutItem(
                        tool,
                        character,
                        new[] { slot },
                        createNetworkEvent: true,
                        ignoreCondition: false) &&
                        IsHeld(tool))
                    {
                        requested = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    LogFail($"tool hand transfer error reason={reason} slot={slot} tool={ItemText(tool)} error={ex.Message}");
                }
            }
        }

        bool equipped = IsHeld(tool);
        if (equipped)
        {
            LogStep($"tool equipped reason={reason} tool={ItemText(tool)}");
        }
        else
        {
            LogFail($"tool equip failed reason={reason} requested={requested} tool={ItemText(tool)}");
        }
        return equipped;
    }

    private bool IsHeld(Item item)
    {
        if (item == null || character?.Inventory == null) { return false; }
        return character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == item ||
               character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == item;
    }

    private void Complete(string reason, string outcomeCode = "success")
    {
        StatusText = reason ?? "";
        FailureReason = "";
        OutcomeCode = outcomeCode;
        finished = true;
        IsCompleted = true;
        CleanupActiveRepair();
        LogStep($"completed reason={StatusText} repaired={RepairedCount} {CharacterStateText()}");
    }

    private void Fail(string reason)
    {
        FailureReason = reason ?? "repair failed";
        StatusText = "";
        OutcomeCode = "failure";
        CleanupActiveRepair();
        Abandon = true;
        LogFail($"failed reason={FailureReason} repaired={RepairedCount} {CharacterStateText()}");
    }

    public void Cancel(string reason = "repair order canceled")
    {
        if (finished || Abandon) { return; }
        Fail(reason);
    }

    private void CleanupActiveRepair()
    {
        Item activeTarget = CurrentTarget;
        if (repairObjective != null)
        {
            repairObjective.Abandon = true;
        }
        StopRepairingTarget(activeTarget);
        ReleaseTargetClaim(activeTarget);
        RemoveSubObjective(ref repairObjective);
        CurrentTarget = null;
        character?.AIController?.SteeringManager?.Reset();
    }

    private void StopRepairingTarget(Item targetItem)
    {
        if (targetItem?.Repairables != null && character != null)
        {
            foreach (Repairable repairable in targetItem.Repairables)
            {
                if (repairable?.CurrentFixer != character) { continue; }
                try { repairable.StopRepairing(character); }
                catch { }
            }
        }
        if (character?.SelectedItem == targetItem)
        {
            character.SelectedItem = null;
        }
    }

    private string TargetOrType()
    {
        if (!string.IsNullOrWhiteSpace(target)) { return target; }
        if (!string.IsNullOrWhiteSpace(targetType)) { return targetType; }
        return "system";
    }

    private bool TryClaimTarget(Item item)
    {
        if (item == null || item.Removed) { return false; }
        lock (TargetClaimsLock)
        {
            if (TargetClaims.TryGetValue(item, out TargetClaim claim) &&
                claim.Owner.TryGetTarget(out AIObjectiveRepairOffHomeInterior owner) &&
                owner != null &&
                owner != this &&
                !owner.finished &&
                !owner.Abandon &&
                owner.CurrentTarget == item)
            {
                return false;
            }

            TargetClaims.Remove(item);
            TargetClaims.Add(item, new TargetClaim(this));
            claimedTarget = item;
            return true;
        }
    }

    private bool IsClaimedByAnother(Item item)
    {
        if (item == null) { return false; }
        lock (TargetClaimsLock)
        {
            if (!TargetClaims.TryGetValue(item, out TargetClaim claim))
            {
                return false;
            }
            if (!claim.Owner.TryGetTarget(out AIObjectiveRepairOffHomeInterior owner) ||
                owner == null ||
                owner.finished ||
                owner.Abandon ||
                owner.CurrentTarget != item)
            {
                TargetClaims.Remove(item);
                return false;
            }
            return owner != this;
        }
    }

    private void ReleaseTargetClaim(Item item)
    {
        if (item == null)
        {
            item = claimedTarget;
        }
        if (item == null) { return; }

        lock (TargetClaimsLock)
        {
            if (TargetClaims.TryGetValue(item, out TargetClaim claim) &&
                claim.Owner.TryGetTarget(out AIObjectiveRepairOffHomeInterior owner) &&
                owner == this)
            {
                TargetClaims.Remove(item);
            }
            if (claimedTarget == item)
            {
                claimedTarget = null;
            }
        }
    }

    private static bool IsGenericToken(string value)
    {
        return string.IsNullOrWhiteSpace(value) || GenericTargets.Contains(value);
    }

    private static bool ContainsSearch(string name, string identifier, string token)
    {
        if (string.IsNullOrEmpty(token)) { return false; }
        return name.Contains(token, StringComparison.Ordinal) ||
               identifier.Contains(token, StringComparison.Ordinal);
    }

    private static string NormalizeSearchText(object value)
    {
        return value?.ToString()?.Trim().ToLowerInvariant() ?? "";
    }

    private static string SearchText(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "<any>" : value;
    }

    private string CharacterStateText()
    {
        string botName = character == null ? "nil" : character.Name.ToString();
        return $"bot={botName} hull={character?.CurrentHull?.ToString() ?? "nil"} " +
               $"sub={SubmarineText(character?.Submarine)} " +
               $"pos={VecText(character?.WorldPosition ?? Vector2.Zero)}";
    }

    private static string SubmarineText(Submarine submarine)
    {
        if (submarine == null) { return "nil"; }
        return $"{submarine.Info?.Name ?? submarine.ToString()} pos={VecText(submarine.WorldPosition)}";
    }

    private static string ItemText(Item item)
    {
        if (item == null) { return "nil"; }
        return $"{item.Name} id={item.ID} prefab={item.Prefab?.Identifier.ToString() ?? "nil"} " +
               $"condition={item.ConditionPercentage:0.0}% pos={VecText(item.WorldPosition)}";
    }

    private static string VecText(Vector2 value)
    {
        return $"({value.X:0.0},{value.Y:0.0})";
    }

    private static void LogStep(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC RepairOffHome/C#/STEP] " + message);
        }
    }

    private static void LogFail(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC RepairOffHome/C#/FAIL] " + message);
        }
    }

    public override void Reset()
    {
        CleanupActiveRepair();
        base.Reset();
        skippedTargets.Clear();
        StatusText = "";
        FailureReason = "";
        OutcomeCode = "";
        RepairedCount = 0;
        LastScannedCount = 0;
        LastBrokenCount = 0;
        LastMatchedCount = 0;
        LastUnusableCount = 0;
        pendingFailureReason = null;
        finished = false;
        Abandon = false;
    }

    public override void OnAbandon()
    {
        LogFail($"abandoned reason={FailureReason} current={ItemText(CurrentTarget)} {CharacterStateText()}");
        CleanupActiveRepair();
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        CleanupActiveRepair();
        base.OnCompleted();
    }
}
