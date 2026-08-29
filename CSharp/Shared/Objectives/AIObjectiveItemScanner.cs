using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

public class AIObjectiveItemScanner : AIObjective
{
    public override Identifier Identifier { get; set; } = "item_scanner".ToIdentifier();

    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => false;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;

    public int ResultCount => results.Count;
    public int ScannedCount { get; private set; }
    public int MatchedCount { get; private set; }
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";

    private const int DefaultItemsPerFrame = 40;
    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();
    private static readonly Identifier MobileContainerTag = "mobilecontainer".ToIdentifier();

    private readonly string target;
    private readonly string targetType;
    private readonly int maxResults;
    private readonly float range;
    private readonly bool allowIllegitimate;
    private readonly bool includeAmmo;
    private readonly bool useInventory;
    private readonly bool exactMatchOnly;
    private readonly bool illegitimateOnly;
    private readonly bool excludeDeconstructorInventories;
    private readonly Submarine requiredSubmarine;
    private readonly int itemsPerFrame;
    private readonly List<string> identifierFilters;
    private readonly SearchText search;
    private bool collectStoreLootSnapshot;
    private bool filterStoreLootSnapshot;
    private HashSet<string> storeLootSnapshotPrefabIdentifiers = new(StringComparer.OrdinalIgnoreCase);
    private bool collectTaggedContainerSources;
    private List<string> taggedContainerSourceFilters = new();
    private bool collectLootNearbySnapshot;
    private bool collectLootInteriorSnapshot;
    private bool collectCraftIngredientSnapshot;
    private bool lootNearbyCorpseOnly;
    private float lootSnapshotRange = 1f;
    private HashSet<ushort> lootTargetSubmarineIds = new();
    private float craftIngredientSnapshotRange = 1f;
    private List<string> craftIngredientSnapshotFilters = new();

    private readonly List<Candidate> phaseCandidates = new();
    private readonly List<Candidate> results = new();
    private readonly Dictionary<string, int> rejectCounts = new();
    private List<Item> itemSnapshot = new();
    private int itemSnapshotIndex;
    private bool broadPhase;
    private bool finished;
    private string exactMatchIdentifier = "";
    private bool loggedFirstAct;
    private float heartbeatTimer;
    private int actTicks;
    private int interestingRejectLogs;
    private int identifierCandidateLogs;

    public AIObjectiveItemScanner(
        Character character,
        AIObjectiveManager manager,
        string target,
        string targetType,
        string identifierCsv,
        int maxResults,
        float range,
        bool allowIllegitimate,
        bool includeAmmo,
        bool useInventory,
        bool exactMatchOnly,
        bool illegitimateOnly,
        Submarine requiredSubmarine,
        bool excludeDeconstructorInventories,
        int itemsPerFrame)
        : base(character, manager, 1f)
    {
        this.target = target ?? "";
        this.targetType = targetType ?? "";
        this.maxResults = Math.Max(1, maxResults);
        this.range = Math.Max(1f, range);
        this.allowIllegitimate = allowIllegitimate;
        this.includeAmmo = includeAmmo;
        this.useInventory = useInventory;
        this.exactMatchOnly = exactMatchOnly;
        this.illegitimateOnly = illegitimateOnly;
        this.requiredSubmarine = requiredSubmarine;
        this.excludeDeconstructorInventories = excludeDeconstructorInventories;
        this.itemsPerFrame = ClampItemsPerFrame(itemsPerFrame);
        identifierFilters = ParseIdentifierCsv(identifierCsv);
        search = SearchText.Create(this.target, this.targetType);
        ResetEnumerator();
        LogStep($"created target={this.target} type={this.targetType} identifiers={string.Join("|", identifierFilters)} max={this.maxResults} range={this.range:0.0} useInventory={this.useInventory} requiredSub={requiredSubmarine?.ToString() ?? "nil"} excludeDeconstructor={this.excludeDeconstructorInventories} itemsPerFrame={this.itemsPerFrame} snapshot={itemSnapshot?.Count ?? 0} character={character?.Name ?? "nil"} charSub={character?.Submarine?.ToString() ?? "nil"} hull={character?.CurrentHull?.DisplayName ?? "nil"}");
    }

    // Legacy STORE_LOOT snapshot overload. Keep it available so Lua can safely
    // fall back to a full snapshot while a stale C# assembly is still loaded.
    public AIObjectiveItemScanner(
        Character character,
        AIObjectiveManager manager,
        Submarine requiredSubmarine,
        int itemsPerFrame)
        : this(
            character,
            manager,
            "",
            "",
            "",
            int.MaxValue,
            1f,
            true,
            true,
            true,
            false,
            false,
            requiredSubmarine,
            false,
            itemsPerFrame)
    {
        collectStoreLootSnapshot = true;
        LogStep($"STORE_LOOT snapshot mode enabled requiredSub={requiredSubmarine?.ToString() ?? "nil"} itemsPerFrame={this.itemsPerFrame}");
    }

    // STORE_LOOT only needs storage-bearing items and items whose prefabs are in
    // the current loot ledger. Filtering here keeps thousands of irrelevant item
    // userdata objects out of Lua's more expensive reverse-index pass.
    public AIObjectiveItemScanner(
        Character character,
        AIObjectiveManager manager,
        Submarine requiredSubmarine,
        string prefabIdentifierCsv,
        int itemsPerFrame)
        : this(character, manager, requiredSubmarine, itemsPerFrame)
    {
        storeLootSnapshotPrefabIdentifiers = new HashSet<string>(
            ParseIdentifierCsv(prefabIdentifierCsv),
            StringComparer.OrdinalIgnoreCase);
        filterStoreLootSnapshot = storeLootSnapshotPrefabIdentifiers.Count > 0;
        LogStep($"STORE_LOOT snapshot filter enabled={filterStoreLootSnapshot} prefabs={storeLootSnapshotPrefabIdentifiers.Count}");
    }

    // Reusable service-order mode for finding placed container devices by tag.
    // This intentionally has a distinct signature and branch from STORE_LOOT's
    // snapshot overloads so their collection and filtering behavior is unchanged.
    public AIObjectiveItemScanner(
        Character character,
        AIObjectiveManager manager,
        Submarine requiredSubmarine,
        string scanMode,
        string sourceTagCsv,
        int itemsPerFrame)
        : this(
            character,
            manager,
            "",
            "",
            "",
            int.MaxValue,
            1f,
            true,
            true,
            true,
            false,
            false,
            requiredSubmarine,
            false,
            itemsPerFrame)
    {
        if (!string.Equals(scanMode, "tagged_container_sources", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Unsupported item scanner mode: " + (scanMode ?? "nil"), nameof(scanMode));
        }

        taggedContainerSourceFilters = ParseIdentifierCsv(sourceTagCsv);
        if (taggedContainerSourceFilters.Count <= 0)
        {
            throw new ArgumentException("Tagged container source mode requires at least one source tag.", nameof(sourceTagCsv));
        }

        collectTaggedContainerSources = true;
        LogStep($"tagged container source mode enabled tags={string.Join("|", taggedContainerSourceFilters)} requiredSub={requiredSubmarine?.ToString() ?? "nil"}");
    }

    // LOOT, LOOT_INTERIOR, and CRAFT ingredient gathering use dedicated coarse
    // snapshots instead of sending every world item through Lua userdata. The
    // authoritative reservation, condition, inventory-chain, location, and
    // recipe validation remains in Lua.
    public AIObjectiveItemScanner(
        Character character,
        AIObjectiveManager manager,
        string scanMode,
        string scanArgument,
        float scanRange,
        int itemsPerFrame)
        : this(
            character,
            manager,
            "",
            "",
            "",
            int.MaxValue,
            1f,
            true,
            true,
            true,
            false,
            false,
            null,
            false,
            itemsPerFrame)
    {
        if (string.Equals(scanMode, "craft_ingredient_snapshot", StringComparison.OrdinalIgnoreCase))
        {
            collectCraftIngredientSnapshot = true;
            craftIngredientSnapshotFilters = ParseIdentifierCsv(scanArgument);
            if (craftIngredientSnapshotFilters.Count <= 0)
            {
                throw new ArgumentException("CRAFT ingredient snapshot requires at least one identifier or tag.", nameof(scanArgument));
            }
            craftIngredientSnapshotRange = Math.Max(1f, scanRange);
        }
        else if (string.Equals(scanMode, "loot_nearby_snapshot", StringComparison.OrdinalIgnoreCase))
        {
            collectLootNearbySnapshot = true;
            lootNearbyCorpseOnly = string.Equals(scanArgument, "corpses", StringComparison.OrdinalIgnoreCase);
            lootSnapshotRange = Math.Max(1f, scanRange);
        }
        else if (string.Equals(scanMode, "loot_interior_snapshot", StringComparison.OrdinalIgnoreCase))
        {
            collectLootInteriorSnapshot = true;
            lootTargetSubmarineIds = ParseEntityIdCsv(scanArgument);
            if (lootTargetSubmarineIds.Count <= 0)
            {
                throw new ArgumentException("LOOT_INTERIOR snapshot requires at least one target submarine ID.", nameof(scanArgument));
            }
        }
        else
        {
            throw new ArgumentException("Unsupported loot item scanner mode: " + (scanMode ?? "nil"), nameof(scanMode));
        }

        LogStep($"snapshot mode={scanMode} argument={scanArgument ?? ""} " +
                $"range={(collectCraftIngredientSnapshot ? craftIngredientSnapshotRange : lootSnapshotRange):0.0} " +
                $"targetSubs={lootTargetSubmarineIds.Count} filters={craftIngredientSnapshotFilters.Count} " +
                $"itemsPerFrame={this.itemsPerFrame}");
    }

    public Item GetResult(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].Item : null;
    }

    public float GetResultDistance(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].Distance : 0f;
    }

    public float GetResultScore(int zeroBasedIndex)
    {
        return zeroBasedIndex >= 0 && zeroBasedIndex < results.Count ? results[zeroBasedIndex].MatchScore : 0f;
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

        if (itemSnapshot == null)
        {
            ResetEnumerator();
        }

        actTicks++;
        if (!loggedFirstAct)
        {
            loggedFirstAct = true;
            LogStep($"first act target={target} identifiers={string.Join("|", identifierFilters)} snapshot={itemSnapshot?.Count ?? 0} itemsPerFrame={itemsPerFrame} activePriority={Priority:0.0} charSub={character?.Submarine?.ToString() ?? "nil"} hull={character?.CurrentHull?.DisplayName ?? "nil"}");
        }

        int processed = 0;
        while (processed < itemsPerFrame && !finished)
        {
            processed++;
            if (itemSnapshotIndex >= itemSnapshot.Count)
            {
                CompletePhase();
                break;
            }

            Item item = itemSnapshot[itemSnapshotIndex++];
            ScannedCount++;
            try
            {
                TryAddCandidate(item);
            }
            catch (Exception ex)
            {
                Reject("candidate_exception_" + ex.GetType().Name, item, true);
                if (interestingRejectLogs <= 12)
                {
                    LogFail($"candidate exception target={target} identifiers={string.Join("|", identifierFilters)} item={ItemText(item)} error={ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        heartbeatTimer += deltaTime;
        if (!finished && heartbeatTimer >= 1.0f)
        {
            heartbeatTimer = 0f;
            LogStep($"heartbeat target={target} type={targetType} identifiers={string.Join("|", identifierFilters)} tick={actTicks} index={itemSnapshotIndex}/{itemSnapshot?.Count ?? 0} scanned={ScannedCount} matched={MatchedCount} phaseCandidates={phaseCandidates.Count} phase={(broadPhase ? "broad" : "strict")} rejects={RejectSummary()} charSub={character?.Submarine?.ToString() ?? "nil"} hull={character?.CurrentHull?.DisplayName ?? "nil"}");
        }
    }

    private static int ClampItemsPerFrame(int value)
    {
        if (value <= 0) { value = DefaultItemsPerFrame; }
        value = (int)Math.Round(value / 10.0) * 10;
        return Math.Clamp(value, 10, 1000);
    }

    private void CompletePhase()
    {
        DisposeEnumerator();

        if (collectTaggedContainerSources || collectStoreLootSnapshot || collectCraftIngredientSnapshot ||
            collectLootNearbySnapshot || collectLootInteriorSnapshot)
        {
            FinishScan();
            return;
        }

        if (identifierFilters.Count > 0 || phaseCandidates.Count > 0 || exactMatchOnly || broadPhase)
        {
            FinishScan();
            return;
        }

        broadPhase = true;
        ResetEnumerator();
        LogStep($"strict phase found no candidates; starting broad phase target={target} type={targetType} scanned={ScannedCount}");
    }

    private void FinishScan()
    {
        if (collectTaggedContainerSources)
        {
            results.Clear();
            results.AddRange(phaseCandidates);
            StatusText = $"scanned={ScannedCount} collected={results.Count} mode=tagged_container_sources tags={string.Join("|", taggedContainerSourceFilters)} rejects={RejectSummary()}";
            finished = true;
            IsCompleted = true;
            LogStep($"completed {StatusText}");
            return;
        }

        if (collectStoreLootSnapshot)
        {
            results.Clear();
            results.AddRange(phaseCandidates);
            StatusText = $"scanned={ScannedCount} collected={results.Count} mode=store_loot_snapshot rejects={RejectSummary()}";
            finished = true;
            IsCompleted = true;
            LogStep($"completed {StatusText}");
            return;
        }

        if (collectCraftIngredientSnapshot)
        {
            results.Clear();
            results.AddRange(phaseCandidates.OrderByDescending(candidate => candidate.Distance));
            StatusText = $"scanned={ScannedCount} collected={results.Count} mode=craft_ingredient_snapshot " +
                         $"filters={craftIngredientSnapshotFilters.Count} rejects={RejectSummary()}";
            finished = true;
            IsCompleted = true;
            LogStep($"completed {StatusText}");
            return;
        }

        if (collectLootNearbySnapshot || collectLootInteriorSnapshot)
        {
            results.Clear();
            results.AddRange(phaseCandidates);
            string mode = collectLootNearbySnapshot ? "loot_nearby_snapshot" : "loot_interior_snapshot";
            StatusText = $"scanned={ScannedCount} collected={results.Count} mode={mode} rejects={RejectSummary()}";
            finished = true;
            IsCompleted = true;
            LogStep($"completed {StatusText}");
            return;
        }

        IEnumerable<Candidate> finalCandidates = phaseCandidates;
        if (!string.IsNullOrWhiteSpace(exactMatchIdentifier))
        {
            finalCandidates = finalCandidates.Where(c => ItemIdentifier(c.Item) == exactMatchIdentifier);
        }

        results.Clear();
        foreach (Candidate candidate in finalCandidates
            .OrderByDescending(c => c.MatchScore)
            .ThenByDescending(c => c.IsWeaponOrTool ? c.Quality : -1)
            .ThenByDescending(c => c.IsEquipment ? c.Price : -1)
            .ThenByDescending(c => c.Distance)
            .Take(maxResults))
        {
            results.Add(candidate);
        }

        StatusText = $"scanned={ScannedCount} matched={MatchedCount} results={results.Count} phase={(broadPhase ? "broad" : "strict")} exact={exactMatchIdentifier} rejects={RejectSummary()}";
        finished = true;
        IsCompleted = true;
        LogStep($"completed {StatusText} selected={ItemText(results.Count > 0 ? results[0].Item : null)}");
    }

    private void TryAddCandidate(Item item)
    {
        if (collectCraftIngredientSnapshot)
        {
            TryAddCraftIngredientSnapshotCandidate(item);
            return;
        }

        if (collectLootNearbySnapshot || collectLootInteriorSnapshot)
        {
            TryAddLootSnapshotCandidate(item);
            return;
        }

        if (collectTaggedContainerSources)
        {
            if (item == null) { Reject("nil_item"); return; }
            if (item.Removed) { Reject("removed", item); return; }
            if (item.Prefab == null) { Reject("no_prefab", item); return; }
            if (item.HasTag(IgnoreByAITag)) { Reject("ignorebyai", item); return; }
            if (item.Submarine == null) { Reject("no_submarine", item); return; }
            if (requiredSubmarine != null && item.Submarine != requiredSubmarine)
            {
                Reject("wrong_required_submarine", item);
                return;
            }
            if (!IdentifierOrTagMatches(item, taggedContainerSourceFilters))
            {
                Reject("source_tag_mismatch", item);
                return;
            }
            if (!HasContainerInventory(item))
            {
                Reject("source_has_no_inventory", item);
                return;
            }

            MatchedCount++;
            phaseCandidates.Add(new Candidate { Item = item });
            return;
        }

        if (collectStoreLootSnapshot)
        {
            if (item == null) { Reject("nil_item"); return; }
            if (item.Removed) { Reject("removed", item); return; }
            if (item.Prefab == null) { Reject("no_prefab", item); return; }
            if (requiredSubmarine != null && item.Submarine != requiredSubmarine)
            {
                Reject("wrong_required_submarine", item);
                return;
            }
            if (filterStoreLootSnapshot && !ShouldCollectStoreLootSnapshotItem(item))
            {
                Reject("store_loot_irrelevant", item);
                return;
            }

            MatchedCount++;
            phaseCandidates.Add(new Candidate { Item = item });
            return;
        }

        if (!TryScoreCandidate(item, out Candidate candidate)) { return; }
        MatchedCount++;
        phaseCandidates.Add(candidate);
    }

    private void TryAddCraftIngredientSnapshotCandidate(Item item)
    {
        if (item == null) { Reject("nil_item"); return; }
        if (item.Removed) { Reject("removed", item); return; }
        if (item.Prefab == null) { Reject("no_prefab", item); return; }
        if (item.HasTag(IgnoreByAITag)) { Reject("ignorebyai", item); return; }

        // Reject almost every world item before component, inventory-owner, or
        // search-profile work. CRAFT supplies the union of all missing recipe
        // identifiers and tags, so unrelated entities need no further analysis.
        if (!IdentifierOrTagMatches(item, craftIngredientSnapshotFilters))
        {
            Reject("craft_identifier_mismatch", item);
            return;
        }

        var pickable = item.GetComponent<Pickable>();
        var projectile = item.GetComponent<Projectile>();
        var holdable = item.GetComponent<Holdable>();
        var wire = item.GetComponent<Wire>();
        if (pickable == null) { Reject("not_pickable", item); return; }
        if (pickable.IsAttached) { Reject("pickable_attached", item); return; }
        if (holdable?.IsAttached == true) { Reject("holdable_attached", item); return; }
        if (wire?.Connections != null && wire.Connections.Any(connection => connection != null))
        {
            Reject("connected_wire", item);
            return;
        }
        if (pickable is Door) { Reject("door", item); return; }
        if (projectile != null &&
            item.ParentInventory is ItemInventory parentInventory &&
            parentInventory.Container?.DrawInventory == false)
        {
            Reject("hidden_projectile_inventory", item);
            return;
        }

        object rootOwner = item.GetRootInventoryOwner();
        if (ReferenceEquals(rootOwner, character)) { Reject("owned_by_character_excluded", item); return; }
        if (!item.HasAccess(character)) { Reject("no_access", item); return; }
        if (character.IsItemTakenBySomeoneElse(item)) { Reject("taken_by_someone_else", item); return; }
        if (item.Illegitimate) { Reject("illegitimate_not_allowed", item); return; }
        if (item.Submarine == null) { Reject("no_submarine", item); return; }
        if (!character.IsOnFriendlyTeam(item.Submarine.TeamID)) { Reject("not_friendly_submarine", item); return; }

        float distance = AIObjective.GetDistanceFactor(
            character.WorldPosition,
            item.WorldPosition,
            0.0f,
            5.0f,
            craftIngredientSnapshotRange,
            1.0f);
        if (distance <= 0f) { Reject("out_of_range", item); return; }

        MatchedCount++;
        phaseCandidates.Add(new Candidate
        {
            Item = item,
            Distance = distance,
            MatchScore = 100f
        });
    }

    private void TryAddLootSnapshotCandidate(Item item)
    {
        if (item == null) { Reject("nil_item"); return; }
        if (item.Removed) { Reject("removed", item); return; }
        if (item.Prefab == null) { Reject("no_prefab", item); return; }
        if (item.HasTag(IgnoreByAITag)) { Reject("ignorebyai", item); return; }

        var pickable = item.GetComponent<Pickable>();
        var projectile = item.GetComponent<Projectile>();
        var holdable = item.GetComponent<Holdable>();
        var wire = item.GetComponent<Wire>();
        if (pickable == null) { Reject("not_pickable", item); return; }
        if (pickable.IsAttached) { Reject("pickable_attached", item); return; }
        if (holdable?.IsAttached == true) { Reject("holdable_attached", item); return; }
        if (wire?.Connections != null && wire.Connections.Any(c => c != null)) { Reject("connected_wire", item); return; }
        if (pickable is Door) { Reject("door", item); return; }
        if (projectile != null &&
            item.ParentInventory is ItemInventory parentInventory &&
            parentInventory.Container?.DrawInventory == false)
        {
            Reject("hidden_projectile_inventory", item);
            return;
        }

        object rootOwner;
        try
        {
            rootOwner = item.GetRootInventoryOwner();
        }
        catch
        {
            Reject("root_owner_error", item);
            return;
        }
        if (ReferenceEquals(rootOwner, character)) { Reject("owned_by_character", item); return; }

        if (collectLootNearbySnapshot)
        {
            bool corpseInventory = rootOwner is Character ownerCharacter && ownerCharacter.IsDead;
            bool looseContainerInventory = rootOwner is Item rootItem && IsLooseLootContainer(rootItem);
            bool looseItem = item.ParentInventory == null &&
                (rootOwner == null || ReferenceEquals(rootOwner, item));
            if (lootNearbyCorpseOnly)
            {
                if (!corpseInventory) { Reject("nearby_scope", item); return; }
            }
            else if (!corpseInventory && !looseContainerInventory && !looseItem)
            {
                Reject("nearby_location_kind", item);
                return;
            }

            // Range is deliberately rechecked in Lua after the incremental scan.
            // A submarine can move significantly while several thousand items are
            // being inspected, so filtering here could omit loot that entered the
            // requested radius before the snapshot completed.
        }
        else
        {
            if (rootOwner is Character ownerCharacter && !ownerCharacter.IsDead)
            {
                Reject("living_character", item);
                return;
            }
            Submarine ownerSubmarine = LootOwnerSubmarine(item, rootOwner);
            // Keep ambiguous ownership for Lua's source-container fallback. Only
            // reject a structure when C# can identify it definitively.
            if (ownerSubmarine != null && !lootTargetSubmarineIds.Contains(ownerSubmarine.ID))
            {
                Reject("wrong_target_submarine", item);
                return;
            }
        }

        MatchedCount++;
        phaseCandidates.Add(new Candidate { Item = item });
    }

    private static bool IsLooseLootContainer(Item item)
    {
        if (item == null || item.ParentInventory != null || !item.HasTag(MobileContainerTag)) { return false; }
        try
        {
            return item.GetComponent<ItemContainer>() != null;
        }
        catch
        {
            return false;
        }
    }

    private static Submarine LootOwnerSubmarine(Item item, object rootOwner)
    {
        if (rootOwner is Character ownerCharacter)
        {
            return ownerCharacter.Submarine ?? ownerCharacter.CurrentHull?.Submarine;
        }
        if (rootOwner is Item ownerItem)
        {
            return ownerItem.Submarine;
        }
        return item?.Submarine;
    }

    private bool TryScoreCandidate(Item item, out Candidate candidate)
    {
        candidate = default;
        if (item == null) { return Reject("nil_item"); }
        if (item.Removed) { return Reject("removed", item); }
        if (item.Prefab == null) { return Reject("no_prefab", item); }
        if (item.HasTag(IgnoreByAITag)) { return Reject("ignorebyai", item); }
        if (excludeDeconstructorInventories && IsInsideDeconstructorInventory(item)) { return Reject("inside_deconstructor", item); }

        bool identifierFilterActive = identifierFilters.Count > 0;
        if (identifierFilterActive && !IdentifierOrTagMatches(item, identifierFilters))
        {
            return Reject("identifier_mismatch", item);
        }
        if (identifierFilterActive) { LogIdentifierCandidate(item); }

        var pickable = item.GetComponent<Pickable>();
        var projectile = item.GetComponent<Projectile>();
        var holdable = item.GetComponent<Holdable>();
        var wire = item.GetComponent<Wire>();

        if (pickable == null) { return Reject("not_pickable", item); }
        if (pickable.IsAttached) { return Reject("pickable_attached", item); }
        if (holdable?.IsAttached == true) { return Reject("holdable_attached", item); }
        if (wire?.Connections != null && wire.Connections.Any(c => c != null)) { return Reject("connected_wire", item); }
        if (pickable is Door) { return Reject("door", item); }

        if (projectile != null &&
            item.ParentInventory is ItemInventory parentInventory &&
            parentInventory.Container?.DrawInventory == false)
        {
            return Reject("hidden_projectile_inventory", item);
        }

        float matchScore;
        if (identifierFilterActive)
        {
            matchScore = 100f;
        }
        else
        {
            var profile = ItemSearchProfile.Create(item);
            bool isAmmo = profile.HasTag("handheldammo");
            bool ammoRequested = search.AllTokens.Any(t => t is "bullet" or "ammo" or "round" or "shell" or "magazine");
            if (string.IsNullOrWhiteSpace(target) || target == "unknown") { return Reject("empty_target", item); }

            bool targetMatch = false;
            bool typeMatch = false;
            bool strictMatch = false;
            if (broadPhase)
            {
                if (!includeAmmo && isAmmo) { return Reject("ammo_excluded_broad", item); }
                targetMatch = profile.MatchesTokens(search.TargetTokens);
                typeMatch = search.TypeTokens.Count > 0 && profile.MatchesTokens(search.TypeTokens);
                if (!targetMatch && !typeMatch) { return Reject("broad_token_mismatch", item); }
                matchScore = 0f;
                if (targetMatch) { matchScore += Math.Max(search.TargetTokens.Count, 1); }
                if (typeMatch) { matchScore += Math.Max(search.TypeTokens.Count, 1); }
            }
            else
            {
                strictMatch = profile.MatchesTokens(search.AllTokens);
                if (!includeAmmo && isAmmo && !strictMatch) { return Reject("ammo_excluded_strict", item); }
                if (!strictMatch) { return Reject("strict_token_mismatch", item); }
                matchScore = Math.Max(search.AllTokens.Count, 1) + 10f;
            }

            if (isAmmo && !ammoRequested)
            {
                matchScore -= 0.5f;
            }

            if (exactMatchOnly && profile.Id != search.NormalizedTarget)
            {
                return Reject("exact_match_mismatch", item);
            }

            string previousExact = exactMatchIdentifier;
            if (!string.IsNullOrWhiteSpace(targetType) && targetType != "unknown")
            {
                if (profile.PrefabNameOnly == search.SpacedTargetType ||
                    profile.CompactName == search.CombinedTargetType ||
                    profile.CompactId == search.CombinedTargetType)
                {
                    exactMatchIdentifier = ItemIdentifier(item);
                }
            }
            else if (profile.PrefabNameOnly == search.NormalizedTarget || profile.Id == search.NormalizedTarget)
            {
                exactMatchIdentifier = ItemIdentifier(item);
            }
            if (previousExact != exactMatchIdentifier && !string.IsNullOrWhiteSpace(exactMatchIdentifier))
            {
                LogStep($"exact filter locked identifier={exactMatchIdentifier} by={ItemText(item)}");
            }
        }

        var rootOwner = item.GetRootInventoryOwner();
        if (useInventory)
        {
            if (rootOwner == character)
            {
                candidate = BuildCandidate(item, 1f, matchScore);
                return true;
            }
        }
        else if (rootOwner == character)
        {
            return Reject("owned_by_character_excluded", item, identifierFilters.Count > 0);
        }

        if (!item.HasAccess(character)) { return Reject("no_access", item, identifierFilters.Count > 0); }
        if (character.IsItemTakenBySomeoneElse(item)) { return Reject("taken_by_someone_else", item, identifierFilters.Count > 0); }
        if (item.Illegitimate && !allowIllegitimate) { return Reject("illegitimate_not_allowed", item, identifierFilters.Count > 0); }
        if (!item.Illegitimate && illegitimateOnly) { return Reject("not_illegitimate", item, identifierFilters.Count > 0); }
        if (illegitimateOnly && item.Prefab.DefaultPrice != null && item.Prefab.DefaultPrice.Price < 125) { return Reject("illegitimate_price_too_low", item, identifierFilters.Count > 0); }
        if (item.Submarine == null) { return Reject("no_submarine", item, identifierFilters.Count > 0); }
        if (requiredSubmarine != null && item.Submarine != requiredSubmarine) { return Reject("wrong_required_submarine", item, identifierFilters.Count > 0); }
        if (item.Illegitimate && item.Submarine.TeamID == character.TeamID) { return Reject("friendly_illegitimate", item, identifierFilters.Count > 0); }
        if (!character.IsOnFriendlyTeam(item.Submarine.TeamID)) { return Reject("not_friendly_submarine", item, identifierFilters.Count > 0); }

        float distance = AIObjective.GetDistanceFactor(character.WorldPosition, item.WorldPosition, 0.0f, 5.0f, range, 1.0f);
        if (distance <= 0f) { return Reject("out_of_range", item, identifierFilters.Count > 0); }

        candidate = BuildCandidate(item, distance, matchScore);
        return true;
    }

    private bool Reject(string reason, Item item = null, bool interesting = false)
    {
        if (!rejectCounts.ContainsKey(reason))
        {
            rejectCounts[reason] = 0;
        }
        rejectCounts[reason]++;

        if (interesting && interestingRejectLogs < 12)
        {
            interestingRejectLogs++;
            LogStep($"interesting reject reason={reason} item={ItemText(item)} loc={ItemLocationText(item)} root={OwnerText(SafeRootInventoryOwner(item))} hasAccess={SafeBool(() => item != null && item.HasAccess(character))} taken={SafeBool(() => item != null && character.IsItemTakenBySomeoneElse(item))} illegitimate={item?.Illegitimate.ToString() ?? "nil"} itemSub={item?.Submarine?.ToString() ?? "nil"} charSub={character?.Submarine?.ToString() ?? "nil"} teamOk={SafeBool(() => item != null && item.Submarine != null && character.IsOnFriendlyTeam(item.Submarine.TeamID))}");
        }

        return false;
    }

    private void LogIdentifierCandidate(Item item)
    {
        if (identifierCandidateLogs >= 12) { return; }
        identifierCandidateLogs++;
        LogStep($"identifier candidate seen filter={string.Join("|", identifierFilters)} item={ItemText(item)} loc={ItemLocationText(item)} root={OwnerText(SafeRootInventoryOwner(item))} hasAccess={SafeBool(() => item != null && item.HasAccess(character))} taken={SafeBool(() => item != null && character.IsItemTakenBySomeoneElse(item))} itemSub={item?.Submarine?.ToString() ?? "nil"} charSub={character?.Submarine?.ToString() ?? "nil"}");
    }

    private string RejectSummary()
    {
        if (rejectCounts.Count <= 0) { return "none"; }
        return string.Join(",",
            rejectCounts
                .OrderByDescending(kv => kv.Value)
                .ThenBy(kv => kv.Key)
                .Take(8)
                .Select(kv => $"{kv.Key}:{kv.Value}"));
    }

    private static object SafeRootInventoryOwner(Item item)
    {
        try
        {
            return item?.GetRootInventoryOwner();
        }
        catch
        {
            return null;
        }
    }

    private static string SafeBool(Func<bool> getter)
    {
        try
        {
            return getter() ? "true" : "false";
        }
        catch (Exception ex)
        {
            return "error:" + ex.GetType().Name;
        }
    }

    private static string OwnerText(object owner)
    {
        return owner switch
        {
            Character c => "character=" + c.Name,
            Item i => "item=" + ItemText(i),
            Submarine s => "submarine=" + s,
            null => "nil",
            _ => owner.ToString()
        };
    }

    private static string ItemLocationText(Item item)
    {
        if (item == null) { return "nil"; }
        string parent = "world";
        if (item.ParentInventory != null)
        {
            object container = GetReflectedMember(item.ParentInventory, "Container");
            var containerItem = GetReflectedMember(container, "Item") as Item ?? GetReflectedMember(container, "item") as Item;
            parent = containerItem != null ? "container=" + ItemText(containerItem) : "inventory=" + item.ParentInventory;
        }
        return $"{parent} sub={item.Submarine?.ToString() ?? "nil"} pos=({item.WorldPosition.X:0.0},{item.WorldPosition.Y:0.0})";
    }

    private Candidate BuildCandidate(Item item, float distance, float matchScore)
    {
        var profile = ItemSearchProfile.Create(item);
        var category = item.Prefab?.Category ?? MapEntityCategory.None;
        float price = 0f;
        if (item.Prefab?.DefaultPrice != null)
        {
            price = item.Prefab.DefaultPrice.Price;
        }
        return new Candidate
        {
            Item = item,
            Distance = distance,
            MatchScore = matchScore,
            IsWeaponOrTool = profile.HasTag("weapon") || profile.HasTag("tool"),
            IsEquipment = (category & MapEntityCategory.Equipment) != 0,
            Quality = item.Quality,
            Price = price
        };
    }

    private bool IdentifierOrTagMatches(Item item, List<string> filters)
    {
        string itemId = ItemIdentifier(item);
        foreach (string filter in filters)
        {
            if (string.IsNullOrWhiteSpace(filter)) { continue; }
            if (string.Equals(itemId, filter, StringComparison.OrdinalIgnoreCase)) { return true; }
            var identifier = filter.ToIdentifier();
            if (item.HasTag(identifier)) { return true; }
            if (item.Prefab?.Tags != null && item.Prefab.Tags.Any(tag =>
                string.Equals(tag.Value, filter, StringComparison.OrdinalIgnoreCase) ||
                NormalizeToken(tag.Value) == NormalizeToken(filter)))
            {
                return true;
            }
        }
        return false;
    }

    private bool ShouldCollectStoreLootSnapshotItem(Item item)
    {
        string prefabIdentifier = ItemIdentifier(item);
        if (storeLootSnapshotPrefabIdentifiers.Contains(prefabIdentifier) ||
            (string.IsNullOrWhiteSpace(prefabIdentifier) &&
             storeLootSnapshotPrefabIdentifiers.Contains(item?.Name?.ToString() ?? "")))
        {
            return true;
        }

        // OwnInventory covers ordinary cabinets and nested containers. Retain the
        // component fallback to mirror Lua's storage discovery on modded items.
        try
        {
            if (item?.OwnInventory != null) { return true; }
        }
        catch { }
        try
        {
            return item?.GetComponent<ItemContainer>()?.Inventory != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasContainerInventory(Item item)
    {
        try
        {
            if (item?.OwnInventory != null) { return true; }
        }
        catch { }
        try
        {
            return item?.GetComponent<ItemContainer>()?.Inventory != null;
        }
        catch
        {
            return false;
        }
    }

    private bool IsInsideDeconstructorInventory(Item item)
    {
        if (item?.ParentInventory == null) { return false; }
        object container = GetReflectedMember(item.ParentInventory, "Container");
        var containerItem = GetReflectedMember(container, "Item") as Item ?? GetReflectedMember(container, "item") as Item;
        return containerItem?.GetComponent<Deconstructor>() != null;
    }

    private static object GetReflectedMember(object instance, string name)
    {
        if (instance == null || string.IsNullOrWhiteSpace(name)) { return null; }
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type type = instance.GetType();
        return type.GetProperty(name, flags)?.GetValue(instance) ??
               type.GetField(name, flags)?.GetValue(instance);
    }

    private void ResetEnumerator()
    {
        DisposeEnumerator();
        try
        {
            itemSnapshot = Item.ItemList.ToList();
            itemSnapshotIndex = 0;
        }
        catch (Exception ex)
        {
            FailureReason = "item snapshot failed: " + ex.Message;
            itemSnapshot = new List<Item>();
            itemSnapshotIndex = 0;
            LogFail(FailureReason);
        }
    }

    private void DisposeEnumerator()
    {
        itemSnapshot?.Clear();
        itemSnapshotIndex = 0;
    }

    private static List<string> ParseIdentifierCsv(string csv)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(csv)) { return result; }
        foreach (string part in csv.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string value = NormalizeIdentifierFilter(part);
            if (!string.IsNullOrWhiteSpace(value) && !result.Contains(value))
            {
                result.Add(value);
            }
        }
        return result;
    }

    private static HashSet<ushort> ParseEntityIdCsv(string csv)
    {
        var result = new HashSet<ushort>();
        if (string.IsNullOrWhiteSpace(csv)) { return result; }
        foreach (string part in csv.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (ushort.TryParse(part.Trim(), out ushort id))
            {
                result.Add(id);
            }
        }
        return result;
    }

    private static string NormalizeIdentifierFilter(string value)
    {
        return string.IsNullOrWhiteSpace(value) ? "" : value.Trim().ToLowerInvariant();
    }

    private static string ItemIdentifier(Item item)
    {
        return item?.Prefab?.Identifier.ToString() ?? "";
    }

    private static string NormalizeText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return ""; }
        string text = value.ToLowerInvariant();
        var chars = text.Select(ch => char.IsLetterOrDigit(ch) ? ch : ' ').ToArray();
        text = new string(chars);
        while (text.Contains("  ", StringComparison.Ordinal))
        {
            text = text.Replace("  ", " ", StringComparison.Ordinal);
        }
        return text.Trim();
    }

    private static string NormalizeToken(string value)
    {
        value = NormalizeText(value);
        if (value.EndsWith("ies", StringComparison.Ordinal) && value.Length > 4)
        {
            value = value[..^3] + "y";
        }
        else if (value.EndsWith("s", StringComparison.Ordinal) && value.Length > 3)
        {
            value = value[..^1];
        }
        return value;
    }

    private static List<string> BuildTokens(string target, string targetType)
    {
        var tokens = new List<string>();
        void Add(string value)
        {
            value = NormalizeText(value);
            if (string.IsNullOrWhiteSpace(value) || value is "unknown" or "nil") { return; }
            foreach (string word in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                string token = NormalizeToken(word);
                if (!string.IsNullOrWhiteSpace(token) && token != "any")
                {
                    tokens.Add(token);
                }
            }
        }
        Add(target);
        Add(targetType);
        return tokens;
    }

    private static string ItemText(Item item)
    {
        return item == null ? "nil" : $"{item.Name} id={item.ID} prefab={ItemIdentifier(item)} pos=({item.WorldPosition.X:0.0},{item.WorldPosition.Y:0.0})";
    }

    private void LogStep(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC ItemScanner/C#/STEP] " + message);
    }

    private void LogFail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC ItemScanner/C#/FAIL] " + message);
    }

    public override void Reset()
    {
        phaseCandidates.Clear();
        results.Clear();
        rejectCounts.Clear();
        ScannedCount = 0;
        MatchedCount = 0;
        StatusText = "";
        FailureReason = "";
        exactMatchIdentifier = "";
        broadPhase = false;
        finished = false;
        loggedFirstAct = false;
        heartbeatTimer = 0f;
        actTicks = 0;
        interestingRejectLogs = 0;
        identifierCandidateLogs = 0;
        ResetEnumerator();
    }

    public override void OnAbandon()
    {
        DisposeEnumerator();
        LogFail($"abandoned scanned={ScannedCount} matched={MatchedCount} results={results.Count} reason={FailureReason}");
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        DisposeEnumerator();
        base.OnCompleted();
    }

    private readonly struct Candidate
    {
        public Item Item { get; init; }
        public float Distance { get; init; }
        public float MatchScore { get; init; }
        public bool IsWeaponOrTool { get; init; }
        public bool IsEquipment { get; init; }
        public float Quality { get; init; }
        public float Price { get; init; }
    }

    private readonly struct SearchText
    {
        public List<string> TargetTokens { get; init; }
        public List<string> TypeTokens { get; init; }
        public List<string> AllTokens { get; init; }
        public string NormalizedTarget { get; init; }
        public string NormalizedType { get; init; }
        public string CombinedTargetType { get; init; }
        public string SpacedTargetType { get; init; }

        public static SearchText Create(string target, string targetType)
        {
            string normalizedTarget = NormalizeToken(target);
            string normalizedType = NormalizeToken(targetType);
            return new SearchText
            {
                TargetTokens = BuildTokens(target, ""),
                TypeTokens = BuildTokens(targetType, ""),
                AllTokens = BuildTokens(target, targetType),
                NormalizedTarget = normalizedTarget,
                NormalizedType = normalizedType,
                CombinedTargetType = normalizedTarget + normalizedType,
                SpacedTargetType = NormalizeText(normalizedTarget + " " + normalizedType)
            };
        }
    }

    private readonly struct ItemSearchProfile
    {
        public string Name { get; init; }
        public string Id { get; init; }
        public string CompactName { get; init; }
        public string CompactId { get; init; }
        public string PrefabNameOnly { get; init; }
        public HashSet<string> Tags { get; init; }

        public static ItemSearchProfile Create(Item item)
        {
            string prefabName = item?.Prefab?.Name.Value ?? "";
            string itemName = item?.Name.ToString() ?? "";
            string identifier = ItemIdentifier(item);
            string name = NormalizeText(prefabName + " " + itemName);
            string id = NormalizeText(identifier);
            var tags = new HashSet<string>();
            if (item?.Prefab?.Tags != null)
            {
                foreach (Identifier tag in item.Prefab.Tags)
                {
                    string normalized = NormalizeToken(tag.Value);
                    if (!string.IsNullOrWhiteSpace(normalized))
                    {
                        tags.Add(normalized);
                    }
                }
            }
            return new ItemSearchProfile
            {
                Name = name,
                Id = id,
                CompactName = name.Replace(" ", "", StringComparison.Ordinal),
                CompactId = id.Replace(" ", "", StringComparison.Ordinal),
                PrefabNameOnly = NormalizeText(prefabName),
                Tags = tags
            };
        }

        public bool HasTag(string tag)
        {
            return Tags != null && Tags.Contains(NormalizeToken(tag));
        }

        public bool MatchesTokens(List<string> tokens)
        {
            if (tokens == null || tokens.Count == 0) { return false; }
            foreach (string token in tokens)
            {
                if (!MatchesToken(token)) { return false; }
            }
            return true;
        }

        private bool MatchesToken(string rawToken)
        {
            string token = NormalizeToken(rawToken);
            if (string.IsNullOrWhiteSpace(token)) { return false; }
            if (token is "bullet" or "ammo" or "round")
            {
                if (HasTag("handheldammo") || HasTag("ammo")) { return true; }
                return ContainsAny(Name, "bullet", "round", "ammo", "shell", "magazine") ||
                       ContainsAny(Id, "bullet", "round", "ammo", "shell", "magazine");
            }
            return Name.Contains(token, StringComparison.Ordinal) ||
                   Id.Contains(token, StringComparison.Ordinal) ||
                   CompactName.Contains(token, StringComparison.Ordinal) ||
                   CompactId.Contains(token, StringComparison.Ordinal) ||
                   HasTag(token);
        }

        private static bool ContainsAny(string text, params string[] needles)
        {
            return needles.Any(needle => text.Contains(needle, StringComparison.Ordinal));
        }
    }
}
