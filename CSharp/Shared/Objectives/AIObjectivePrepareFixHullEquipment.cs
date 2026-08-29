using Barotrauma;
using Barotrauma.Items.Components;
using System;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// FIX_HULL preflight. The constructor performs the read-only exterior welding
/// reach scan. Act cannot acquire or refuel equipment unless that scan passed.
/// </summary>
public sealed class AIObjectivePrepareFixHullEquipment : AIObjective
{
    public override Identifier Identifier { get; set; } = "prepare_fix_hull".ToIdentifier();
    public override bool AllowInAnySub => true;
    public override bool AllowOutsideSubmarine => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool ForceRun => true;

    public Submarine TargetSubmarine { get; private set; }
    public float PreparedWeldingReach { get; private set; } = ExteriorHullRepairScanner.DefaultWeldingReach;
    public int DamagedSectionCount { get; private set; }
    public int ReachableSectionCount { get; private set; }
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";
    public string OutcomeCode { get; private set; } = "";
    public bool ReachabilityPreflightPassed { get; private set; }

    private AIObjectiveGetItem getWeldingTool;
    private AIObjectiveContainItem refuelObjective;
    private bool equipmentReady;

    public AIObjectivePrepareFixHullEquipment(
        Character character,
        AIObjectiveManager objectiveManager,
        float priorityModifier)
        : this(character, objectiveManager, preferredTarget: null, priorityModifier)
    {
    }

    public AIObjectivePrepareFixHullEquipment(
        Character character,
        AIObjectiveManager objectiveManager,
        Submarine preferredTarget = null,
        float priorityModifier = 1f)
        : base(character, objectiveManager, priorityModifier)
    {
        // A welder already carried by the bot gives us the exact vanilla reach
        // without equipping, refueling, moving, or otherwise mutating inventory.
        RepairTool carriedRepairTool = character?.Inventory?
            .FindItemByTag("weldingequipment".ToIdentifier(), true)?
            .GetComponent<RepairTool>();
        if (IsExteriorWeldingTool(carriedRepairTool))
        {
            PreparedWeldingReach = AIObjectiveFixLeak.CalculateReach(carriedRepairTool, character);
        }

        TargetSubmarine = preferredTarget ??
            ExteriorHullRepairScanner.ResolveTargetSubmarine(character, PreparedWeldingReach);

        // Ordering is deliberate: nothing below this point can create an item
        // objective until an outside stand-off within welding reach is confirmed.
        // Piercing repair beams do not require a clear collision ray.
        ExteriorHullRepairScanner.Result preflight = ExteriorHullRepairScanner.Scan(
            TargetSubmarine,
            character,
            PreparedWeldingReach);
        DamagedSectionCount = preflight.DamagedSectionCount;
        ReachableSectionCount = preflight.ReachableSectionCount;
        if (!preflight.HasReachableDamage)
        {
            string outcome = preflight.TotalDamagedSectionCount == 0
                ? "no_damage"
                : preflight.ExteriorSectionCount == 0
                    ? "no_exterior_damage"
                    : "unreachable";
            Fail(preflight.FailureReason, outcome);
            return;
        }

        ReachabilityPreflightPassed = true;
        Log($"reachability preflight passed target={TargetSubmarine?.Info?.Name ?? "unknown"} " +
            $"damaged={DamagedSectionCount} reachable={ReachableSectionCount}");
    }

    public override float GetPriority()
    {
        Priority = Abandon || IsCompleted ? 0f : 120f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = equipmentReady;
        return IsCompleted;
    }

    public override void Act(float deltaTime)
    {
        if (Abandon || equipmentReady || !ReachabilityPreflightPassed) { return; }

        Item weldingTool = character.Inventory.FindItemByTag("weldingequipment".ToIdentifier(), true);
        RepairTool repairTool = weldingTool?.GetComponent<RepairTool>();
        if (weldingTool == null || !character.HeldItems.Contains(weldingTool))
        {
            TryAddSubObjective(
                ref getWeldingTool,
                () => new AIObjectiveGetItem(
                    character,
                    "weldingequipment".ToIdentifier(),
                    objectiveManager,
                    equip: true,
                    spawnItemIfNotFound: character.TeamID == CharacterTeamType.FriendlyNPC)
                {
                    SpeakIfFails = false,
                    ItemFilter = item => IsExteriorWeldingTool(item?.GetComponent<RepairTool>())
                },
                onCompleted: () => RemoveSubObjective(ref getWeldingTool),
                onAbandon: () => Fail("no underwater-capable welding tool could be acquired", "no_welder"));
            return;
        }

        if (!IsExteriorWeldingTool(repairTool))
        {
            Fail("the equipped welding tool cannot repair structures underwater", "invalid_welder");
            return;
        }

        ItemContainer fuelContainer = weldingTool.GetComponent<ItemContainer>();
        if (weldingTool.OwnInventory != null &&
            !weldingTool.OwnInventory.AllItems.Any(item => item.HasTag(Tags.WeldingFuel) && item.Condition > 0f))
        {
            if (fuelContainer == null)
            {
                Fail("the welding tool has no usable fuel container", "invalid_welder");
                return;
            }

            TryAddSubObjective(
                ref refuelObjective,
                () => new AIObjectiveContainItem(
                    character,
                    Tags.WeldingFuel,
                    fuelContainer,
                    objectiveManager,
                    spawnItemIfNotFound: character.TeamID == CharacterTeamType.FriendlyNPC)
                {
                    RemoveExisting = true
                },
                onCompleted: () => RemoveSubObjective(ref refuelObjective),
                onAbandon: () => Fail("no welding fuel could be acquired", "no_fuel"));
            return;
        }

        PreparedWeldingReach = AIObjectiveFixLeak.CalculateReach(repairTool, character);
        ExteriorHullRepairScanner.Result confirmed = ExteriorHullRepairScanner.Scan(
            TargetSubmarine,
            character,
            PreparedWeldingReach);
        DamagedSectionCount = confirmed.DamagedSectionCount;
        ReachableSectionCount = confirmed.ReachableSectionCount;
        if (!confirmed.HasReachableDamage)
        {
            string outcome = confirmed.TotalDamagedSectionCount == 0
                ? "no_damage"
                : confirmed.ExteriorSectionCount == 0
                    ? "no_exterior_damage"
                    : "unreachable";
            Fail(confirmed.FailureReason, outcome);
            return;
        }

        equipmentReady = true;
        OutcomeCode = "ready";
        StatusText = "Exterior hull target and welding equipment are ready.";
        Log($"equipment ready reach={PreparedWeldingReach:0} reachable={ReachableSectionCount}");
    }

    public override void Reset()
    {
        base.Reset();
        getWeldingTool = null;
        refuelObjective = null;
        equipmentReady = false;
    }

    private static bool IsExteriorWeldingTool(RepairTool repairTool)
        => repairTool != null &&
           repairTool.StructureFixAmount > 0f &&
           (repairTool.UsableIn == RepairTool.UseEnvironment.Water ||
            repairTool.UsableIn == RepairTool.UseEnvironment.Both);

    private void Fail(string reason, string outcome)
    {
        if (Abandon) { return; }
        FailureReason = string.IsNullOrWhiteSpace(reason) ? "FIX_HULL preflight failed" : reason;
        OutcomeCode = outcome;
        Priority = 0f;
        Log($"preflight failed outcome={outcome} reason={FailureReason}");
        Abandon = true;
    }

    private static void Log(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            DebugConsole.NewMessage($"[AI NPCs][FIX_HULL][PREP] {message}", Microsoft.Xna.Framework.Color.Cyan);
        }
    }
}
