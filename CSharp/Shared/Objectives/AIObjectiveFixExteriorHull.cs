using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Persistent active FIX_HULL task. It follows the target submarine's generated
/// exterior waypoint graph, approaches each confirmed section, and repairs it
/// through RepairTool.Use so normal fuel, skill, networking, and talent behavior
/// remain authoritative.
/// </summary>
public sealed class AIObjectiveFixExteriorHull : AIObjective
{
    public override Identifier Identifier { get; set; } = "fix_exterior_hull".ToIdentifier();
    public override bool AllowInAnySub => true;
    public override bool AllowOutsideSubmarine => true;
    public override bool KeepDivingGearOn => true;
    public override bool KeepDivingGearOnAlsoWhenInactive => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool ForceRun => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;

    public Submarine TargetSubmarine { get; }
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";
    public string OutcomeCode { get; private set; } = "";
    public int RepairedSectionCount { get; private set; }
    public int RemainingDamagedSectionCount { get; private set; }

    private const float WaypointArrivalDistance = 85f;
    private const float ApproachArrivalDistance = 32f;
    private const float TargetStallTimeout = 12f;
    private const float SkipDuration = 8f;

    private ExteriorHullRepairScanner.Target currentTarget;
    private readonly List<WayPoint> route = new();
    private int routeIndex;
    private float currentTargetBestDamage = float.MaxValue;
    private float targetStallTimer;
    private readonly Dictionary<string, float> skippedTargets = new();
    private AIObjectivePrepareFixHullEquipment prepareObjective;
    private AIObjectiveDive diveObjective;
    private bool prepareCompleted;
    private bool prepareAbandoned;
    private bool diveCompleted;
    private bool diveAbandoned;
    private bool finished;

    public AIObjectiveFixExteriorHull(
        Character character,
        AIObjectiveManager objectiveManager,
        Submarine targetSubmarine,
        float priorityModifier = 1f)
        : base(character, objectiveManager, priorityModifier)
    {
        TargetSubmarine = targetSubmarine;
        if (TargetSubmarine == null)
        {
            Fail("no target structure was selected", "no_target");
        }
        else
        {
            Log($"created target={TargetSubmarine.Info?.Name ?? "unknown"}");
        }
    }

    public override float GetPriority()
    {
        Priority = Abandon || IsCompleted ? 0f : 120f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return finished;
    }

    public override void Update(float deltaTime)
    {
        if (!Abandon && !IsCompleted)
        {
            TickSkipTimers(Math.Max(0f, deltaTime));
            TickSubobjectiveTransitions();
        }
        base.Update(deltaTime);
    }

    public override void Act(float deltaTime)
    {
        if (Abandon || IsCompleted) { return; }
        if (TargetSubmarine.Removed)
        {
            Fail("the target structure is no longer present", "target_removed");
            return;
        }

        RepairTool repairTool = GetReadyRepairTool();
        if (repairTool == null)
        {
            QueueEquipmentPreparation();
            return;
        }

        if (character.CurrentHull != null)
        {
            QueueDive();
            return;
        }

        if (prepareObjective != null || diveObjective != null) { return; }

        float reach = AIObjectiveFixLeak.CalculateReach(repairTool, character);
        HashSet<string> skipped = skippedTargets.Keys.ToHashSet();
        ExteriorHullRepairScanner.Result scan = ExteriorHullRepairScanner.Scan(
            TargetSubmarine,
            character,
            reach,
            skipped);
        RemainingDamagedSectionCount = scan.DamagedSectionCount;

        if (!scan.HasDamage)
        {
            Complete();
            return;
        }
        if (!scan.HasReachableDamage)
        {
            // If every target is only temporarily skipped, let the cooldown run
            // rather than turning a short navigation stall into terminal failure.
            ExteriorHullRepairScanner.Result unfiltered = ExteriorHullRepairScanner.Scan(
                TargetSubmarine,
                character,
                reach);
            if (unfiltered.HasReachableDamage && skippedTargets.Count > 0) { return; }
            Fail(scan.FailureReason, "unreachable");
            return;
        }

        if (!IsCurrentTargetValid(scan))
        {
            SelectTarget(scan);
        }
        if (currentTarget == null) { return; }

        if (routeIndex < route.Count)
        {
            Vector2 waypointPosition = route[routeIndex].WorldPosition;
            if (Vector2.DistanceSquared(character.WorldPosition, waypointPosition) <=
                WaypointArrivalDistance * WaypointArrivalDistance)
            {
                routeIndex++;
            }
            else
            {
                SteerToward(waypointPosition, deltaTime);
                return;
            }
        }

        Vector2 approach = currentTarget.ApproachWorldPosition;
        float distanceToApproach = Vector2.Distance(character.WorldPosition, approach);
        if (distanceToApproach > ApproachArrivalDistance)
        {
            SteerToward(approach, deltaTime);
            TrackStall(deltaTime);
            return;
        }

        character.AIController.SteeringManager.Reset();
        if (!ExteriorHullRepairScanner.IsWithinWeldingReach(
                currentTarget,
                repairTool.Item.WorldPosition,
                reach))
        {
            // The submarine and held tool can move after the route was built.
            // Range alone controls firing; collision order does not matter for
            // a piercing repair beam. Return to the live stand-off if needed.
            SteerToward(approach, deltaTime);
            TrackStall(deltaTime);
            return;
        }

        AimAndRepair(repairTool, deltaTime);
        // A stall expires the active target and clears currentTarget. Stop this
        // frame immediately so the completion check below cannot dereference the
        // target that TrackStall just retired.
        if (!TrackStall(deltaTime)) { return; }
        // Stay on the section after the breach is sealed and until Barotrauma's
        // structural damage value reaches literal zero (100% section health).
        if (currentTarget.Structure.SectionDamage(currentTarget.SectionIndex) <= 0f)
        {
            RepairedSectionCount++;
            Log($"section repaired key={currentTarget.Key} total={RepairedSectionCount}");
            ClearCurrentTarget();
        }
    }

    private RepairTool GetReadyRepairTool()
    {
        Item item = character.Inventory.FindItemByTag("weldingequipment".ToIdentifier(), true);
        RepairTool repairTool = item?.GetComponent<RepairTool>();
        if (item == null || repairTool == null || !character.HeldItems.Contains(item)) { return null; }
        if (repairTool.StructureFixAmount <= 0f ||
            (repairTool.UsableIn != RepairTool.UseEnvironment.Water &&
             repairTool.UsableIn != RepairTool.UseEnvironment.Both))
        {
            return null;
        }
        if (item.OwnInventory != null &&
            !item.OwnInventory.AllItems.Any(contained => contained.HasTag(Tags.WeldingFuel) && contained.Condition > 0f))
        {
            return null;
        }
        return repairTool;
    }

    private void QueueEquipmentPreparation()
    {
        if (prepareObjective != null) { return; }
        prepareCompleted = false;
        prepareAbandoned = false;
        TryAddSubObjective(
            ref prepareObjective,
            () => new AIObjectivePrepareFixHullEquipment(character, objectiveManager, TargetSubmarine),
            onCompleted: () => prepareCompleted = true,
            onAbandon: () => prepareAbandoned = true);
    }

    private void QueueDive()
    {
        if (diveObjective != null) { return; }
        diveCompleted = false;
        diveAbandoned = false;
        TryAddSubObjective(
            ref diveObjective,
            () => new AIObjectiveDive(character, objectiveManager, 1f),
            onCompleted: () => diveCompleted = true,
            onAbandon: () => diveAbandoned = true);
    }

    private void TickSubobjectiveTransitions()
    {
        if (prepareCompleted)
        {
            prepareCompleted = false;
            RemoveSubObjective(ref prepareObjective);
            ClearCurrentTarget();
        }
        else if (prepareAbandoned)
        {
            string reason = prepareObjective?.FailureReason ?? "equipment preparation failed";
            prepareAbandoned = false;
            RemoveSubObjective(ref prepareObjective);
            Fail(reason, "equipment_failed");
        }

        if (diveCompleted)
        {
            diveCompleted = false;
            RemoveSubObjective(ref diveObjective);
            if (character.CurrentHull != null)
            {
                Fail("DIVE completed while the bot was still inside", "dive_incomplete");
            }
            ClearCurrentTarget();
        }
        else if (diveAbandoned)
        {
            string reason = diveObjective?.FailureReason ?? "DIVE failed";
            diveAbandoned = false;
            RemoveSubObjective(ref diveObjective);
            Fail(reason, "dive_failed");
        }
    }

    private bool IsCurrentTargetValid(ExteriorHullRepairScanner.Result scan)
        => currentTarget != null && scan.ReachableTargets.Any(target => target.Key == currentTarget.Key);

    private void SelectTarget(ExteriorHullRepairScanner.Result scan)
    {
        currentTarget = scan.ReachableTargets
            .OrderBy(target => Vector2.DistanceSquared(character.WorldPosition, target.ApproachWorldPosition))
            .FirstOrDefault();
        route.Clear();
        routeIndex = 0;
        targetStallTimer = 0f;
        currentTargetBestDamage = currentTarget?.Damage ?? float.MaxValue;
        if (currentTarget == null) { return; }

        route.AddRange(ExteriorHullRepairScanner.BuildExteriorRoute(
            TargetSubmarine,
            character.WorldPosition,
            currentTarget.ApproachWaypoint));
        if (route.Count == 0)
        {
            SkipCurrentTarget("no connected exterior waypoint route");
            return;
        }
        Log($"target selected key={currentTarget.Key} routeNodes={route.Count} damage={currentTarget.Damage:0.0}");
    }

    private void AimAndRepair(RepairTool repairTool, float deltaTime)
    {
        character.CursorPosition = currentTarget.SectionWorldPosition;
        if (character.Submarine != null)
        {
            character.CursorPosition -= character.Submarine.Position;
        }
        if (repairTool.Item.RequireAimToUse)
        {
            character.SetInput(InputType.Aim, hit: false, held: true);
        }
        character.SetInput(InputType.Shoot, hit: false, held: true);

        Vector2 toolToTarget = currentTarget.SectionWorldPosition - repairTool.Item.WorldPosition;
        if (repairTool.Item.body == null ||
            VectorExtensions.Angle(VectorExtensions.Forward(repairTool.Item.body.TransformedRotation), toolToTarget) < MathHelper.PiOver4)
        {
            repairTool.Use(deltaTime, character);
        }
    }

    /// <summary>
    /// Returns false when there is no longer an active target. In particular,
    /// SkipCurrentTarget clears currentTarget when the stall timeout expires.
    /// Callers that intend to keep using the target must stop for that frame.
    /// </summary>
    private bool TrackStall(float deltaTime)
    {
        if (currentTarget == null) { return false; }
        float damage = currentTarget.Structure.SectionDamage(currentTarget.SectionIndex);
        if (damage + 0.01f < currentTargetBestDamage)
        {
            currentTargetBestDamage = damage;
            targetStallTimer = 0f;
            return true;
        }
        targetStallTimer += Math.Max(0f, deltaTime);
        if (targetStallTimer >= TargetStallTimeout)
        {
            SkipCurrentTarget($"no repair progress for {TargetStallTimeout:0}s");
            return false;
        }
        return true;
    }

    private void SkipCurrentTarget(string reason)
    {
        if (currentTarget != null)
        {
            skippedTargets[currentTarget.Key] = SkipDuration;
            Log($"temporarily skipped key={currentTarget.Key} reason={reason}");
        }
        ClearCurrentTarget();
    }

    private void ClearCurrentTarget()
    {
        currentTarget = null;
        route.Clear();
        routeIndex = 0;
        targetStallTimer = 0f;
        currentTargetBestDamage = float.MaxValue;
    }

    private void TickSkipTimers(float deltaTime)
    {
        foreach (string key in skippedTargets.Keys.ToList())
        {
            skippedTargets[key] -= deltaTime;
            if (skippedTargets[key] <= 0f) { skippedTargets.Remove(key); }
        }
    }

    private void SteerToward(Vector2 worldPosition, float deltaTime)
    {
        Vector2 direction = worldPosition - character.WorldPosition;
        if (direction.LengthSquared() < 1f)
        {
            character.AIController.SteeringManager.Reset();
            return;
        }
        direction.Normalize();
        character.AIController.SteeringManager.SteeringManual(deltaTime, direction);
        character.AIController.SteeringManager.SteeringAvoid(
            deltaTime,
            lookAheadDistance: ConvertUnits.ToSimUnits(180f),
            weight: 5f);
    }

    private void Complete()
    {
        OutcomeCode = "success";
        StatusText = RepairedSectionCount > 0
            ? $"Exterior hull repairs complete ({RepairedSectionCount} sections repaired)."
            : "The exterior hull is already intact.";
        Priority = 0f;
        finished = true;
        IsCompleted = true;
        Log($"completed repaired={RepairedSectionCount}");
    }

    private void Fail(string reason, string outcome)
    {
        if (Abandon || IsCompleted) { return; }
        FailureReason = string.IsNullOrWhiteSpace(reason) ? "FIX_HULL failed" : reason;
        OutcomeCode = outcome;
        Priority = 0f;
        Log($"failed outcome={outcome} reason={FailureReason}");
        Abandon = true;
    }

    private static void Log(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            DebugConsole.NewMessage($"[AI NPCs][FIX_HULL] {message}", Color.Cyan);
        }
    }
}
