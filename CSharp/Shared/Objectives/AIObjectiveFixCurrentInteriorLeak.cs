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
/// Repairs one persistent wall section in the assigned non-home interior.
/// It keeps vanilla tool/fuel acquisition and welding safety, but does not use
/// RepairTool.CrewAIOperate because that path requires a Gap and stops once the
/// wall is merely sealed instead of fully repaired.
/// </summary>
public sealed class AIObjectiveFixCurrentInteriorLeak : AIObjective
{
    // ToolAimTolerance is the vanilla-style error between the held tool and its
    // cursor target. WeldingIncidenceAngle is separate: it measures how far the
    // repair ray deviates from the wall normal (zero means perpendicular).
    private const float ToolAimTolerance = MathHelper.PiOver4;
    private const float MaxWeldingIncidenceAngle = MathHelper.PiOver4;
    private const float PreferredWeldingIncidenceAngle = MathHelper.Pi / 12f; // 15 degrees
    private const float PreferredStandOffFraction = 0.55f;
    private const float RepairStallTimeout = 8f;
    private const int MaxStallRecoveryAttempts = 1;
    private const float StallRecoveryDuration = 0.8f;
    private static readonly float[] StallRecoveryProbeDistances = { 48f, 24f };
    private static readonly float[] InteriorHullSampleDistances = { 32f, 48f, 72f, 96f };

    public override Identifier Identifier { get; set; } =
        "fix_current_interior_leak".ToIdentifier();
    public override bool AllowInAnySub => true;
    public override bool ForceRun => true;
    public override bool KeepDivingGearOn => true;

    public Structure TargetStructure { get; }
    public int TargetSectionIndex { get; }
    public Hull TargetHull { get; }
    public string FailureReason { get; private set; } = "";
    public bool TargetUnreachable { get; private set; }
    public float RemainingDamage => CurrentDamage;

    private readonly Submarine targetInterior;
    private AIObjectiveGetItem getWeldingTool;
    private AIObjectiveContainItem refuelObjective;
    private AIObjectiveGoTo gotoObjective;
    private float bestDamage;
    private float repairStallTimer;
    private int stallRecoveryAttempts;
    private float stallRecoveryTimer;
    private float stallRecoveryMoveDistance;
    private Vector2 stallRecoveryDirection;
    private Vector2 stallRecoveryStartPosition;
    private string stallRecoveryReason = "";
    private bool stallRecoveryActive;
    private float debugHeartbeatTimer;
    private float lastLoggedDamage;
    private float lastDistance;
    private float lastReach;
    private float lastToolAimErrorDegrees = float.NaN;
    private float lastIncidenceAngleDegrees = float.NaN;
    private bool lastRepairRaySafe;
    private bool lastFiring;
    private bool completionLogged;
    private string debugPhase = "";

    private const float DebugHeartbeatInterval = 2f;

    public AIObjectiveFixCurrentInteriorLeak(
        Structure structure,
        int sectionIndex,
        Character character,
        AIObjectiveManager objectiveManager,
        float priorityModifier = 1f)
        : base(character, objectiveManager, priorityModifier)
    {
        TargetStructure = structure;
        TargetSectionIndex = sectionIndex;
        targetInterior = structure?.Submarine;
        TargetHull = ResolveTargetHull(structure, sectionIndex, character);
        bestDamage = CurrentDamage;
        lastLoggedDamage = bestDamage;

        if (!HasValidTarget())
        {
            Fail("the assigned wall section is no longer repairable");
        }
        else
        {
            SetDebugPhase("created", "worker constructed");
        }
    }

    private float CurrentDamage
        => TargetStructure == null ||
           TargetSectionIndex < 0 ||
           TargetSectionIndex >= TargetStructure.Sections.Length
            ? 0f
            : TargetStructure.SectionDamage(TargetSectionIndex);

    private WallSection TargetSection
        => TargetStructure != null &&
           TargetSectionIndex >= 0 &&
           TargetSectionIndex < TargetStructure.Sections.Length
            ? TargetStructure.Sections[TargetSectionIndex]
            : null;

    private bool IsStillInTargetInterior()
        => targetInterior != null &&
           ResolveCurrentInterior(character) == targetInterior;

    private static Submarine ResolveCurrentInterior(Character targetCharacter)
        // CurrentHull can be null for a frame while GoTo moves through a door.
        // The submarine fallback prevents that normal transition from canceling
        // an otherwise valid foreign-interior repair task.
        => targetCharacter?.CurrentHull?.Submarine ?? targetCharacter?.Submarine;

    private bool HasValidTarget()
    {
        WallSection section = TargetSection;
        return section != null &&
               TargetStructure.Submarine == targetInterior &&
               !TargetStructure.Removed &&
               TargetStructure.MaxHealth > 0f &&
               TargetStructure.HasBody &&
               TargetHull != null &&
               !section.NoPhysicsBody &&
               !section.IgnoreByAI(character);
    }

    private void Fail(string reason)
    {
        // IsCompleted is a lazy getter in vanilla AIObjective. Avoid invoking
        // CheckObjectiveState recursively while recording a failure.
        if (Abandon) { return; }
        FailureReason = string.IsNullOrWhiteSpace(reason)
            ? "the wall section could not be repaired"
            : reason;
        FixLeaksDebug.Log("FAIL",
            $"worker failed reason={FailureReason} {BuildTrackerText(CurrentDebugPhase())}");
        Priority = 0f;
        Abandon = true;
    }

    private void FailUnreachable(string reason)
    {
        // The manager may continue with other sections only for a confirmed
        // route failure. Equipment and scope failures still abort the order.
        TargetUnreachable = true;
        Fail(reason);
    }

    public override float GetPriority()
    {
        if (!IsStillInTargetInterior() || !HasValidTarget())
        {
            Fail("the bot or repair target left the assigned structure");
            return 0f;
        }

        Priority = CurrentDamage > 0f
            ? (AIObjectiveManager.LowestOrderPriority - 2f) * PriorityModifier
            : 0f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        bool completed = HasValidTarget() && CurrentDamage <= 0f;
        if (completed && !completionLogged)
        {
            completionLogged = true;
            FixLeaksDebug.Log("PROGRESS",
                $"section complete {BuildTrackerText("completed")}");
        }
        return completed;
    }

    public override void Act(float deltaTime)
    {
        if (!IsStillInTargetInterior() || !HasValidTarget())
        {
            Fail("the bot or repair target left the assigned structure");
            return;
        }

        if (stallRecoveryActive)
        {
            ActStallRecovery(deltaTime);
            return;
        }

        Item weldingTool = character.Inventory?.FindItemByTag(
            "weldingequipment".ToIdentifier(),
            true);
        RepairTool repairTool = weldingTool?.GetComponent<RepairTool>();
        if (weldingTool == null)
        {
            SetDebugPhase("acquire_welder", "no welding equipment in recursive inventory");
            QueueWeldingTool(null);
            return;
        }
        if (repairTool == null || repairTool.StructureFixAmount <= 0f)
        {
            Fail($"the item {weldingTool} is not a usable structural repair tool");
            return;
        }
        if (!character.HeldItems.Contains(weldingTool))
        {
            // Recursive inventory lookup also finds welders stored in bags or
            // ordinary inventory slots. Vanilla operates only after its
            // AIObjectiveGetItem(equip: true) has moved the selected tool into a
            // hand, so do the same before attempting direct section welding.
            SetDebugPhase("equip_welder", $"carried tool={weldingTool.Name} id={weldingTool.ID}");
            QueueWeldingTool(weldingTool);
            return;
        }
        if (weldingTool.OwnInventory == null &&
            repairTool.RequiredItems.Any(required =>
                required.Key == RelatedItem.RelationType.Contained))
        {
            Fail($"the welding tool {weldingTool} has no fuel inventory");
            return;
        }
        if (weldingTool.OwnInventory != null &&
            !weldingTool.OwnInventory.AllItems.Any(item =>
                item.HasTag(Tags.WeldingFuel) && item.Condition > 0f))
        {
            SetDebugPhase("acquire_fuel", $"welder={weldingTool.Name} id={weldingTool.ID}");
            QueueWeldingFuel(weldingTool);
            return;
        }
        if (subObjectives.Any())
        {
            SetDebugPhase(CurrentDebugPhase(), "waiting for active child objective");
            return;
        }

        WallSection section = TargetSection;
        Vector2 targetWorldPosition = TargetStructure.SectionPosition(
            TargetSectionIndex,
            world: true);
        Vector2 toTarget = targetWorldPosition - character.AnimController.AimSourceWorldPos;
        if (!character.AnimController.InWater &&
            Math.Abs(toTarget.X) < 100f &&
            toTarget.Y < 0f &&
            toTarget.Y > -150f)
        {
            HumanAIController.AnimController.Crouch();
        }

        float reach = AIObjectiveFixLeak.CalculateReach(repairTool, character);
        bool repairThroughWalls = repairTool.RepairThroughWalls;
        lastDistance = toTarget.Length();
        lastReach = reach;
        // Piercing repair beams do not need the bot to enter the room touching
        // the section. Non-piercing welders retain the vanilla repair-side gate.
        if ((!repairThroughWalls && !IsInRepairSideHull()) ||
            toTarget.LengthSquared() >= reach * reach)
        {
            repairStallTimer = 0f;
            lastFiring = false;
            SetDebugPhase("navigate", repairThroughWalls
                ? "moving within piercing welding reach"
                : "moving to the selected repair-side hull");
            QueueNavigation(section, reach, repairThroughWalls);
            return;
        }

        SetDebugPhase("weld", repairThroughWalls
            ? "within piercing welding reach; wall line of sight is not required"
            : "in repair-side hull and within welding reach");
        AimMoveAndRepair(repairTool, targetWorldPosition, section.SimPosition, reach, deltaTime);
    }

    public override void Update(float deltaTime)
    {
        // Act does not run while a tool, fuel tank, or route is being acquired.
        if (!Abandon && (!IsStillInTargetInterior() || !HasValidTarget()))
        {
            Fail("the bot or repair target left the assigned structure");
            return;
        }

        TickDebugTracker(deltaTime);

        base.Update(deltaTime);
    }

    public override void Reset()
    {
        base.Reset();
        getWeldingTool = null;
        refuelObjective = null;
        gotoObjective = null;
        bestDamage = CurrentDamage;
        repairStallTimer = 0f;
        stallRecoveryAttempts = 0;
        stallRecoveryTimer = 0f;
        stallRecoveryMoveDistance = 0f;
        stallRecoveryDirection = Vector2.Zero;
        stallRecoveryStartPosition = Vector2.Zero;
        stallRecoveryReason = "";
        stallRecoveryActive = false;
        debugHeartbeatTimer = 0f;
        lastLoggedDamage = bestDamage;
        lastDistance = 0f;
        lastReach = 0f;
        lastToolAimErrorDegrees = float.NaN;
        lastIncidenceAngleDegrees = float.NaN;
        lastRepairRaySafe = false;
        lastFiring = false;
        completionLogged = false;
        TargetUnreachable = false;
        debugPhase = "";
    }

    private void QueueWeldingTool(Item carriedTool)
    {
        TryAddSubObjective(
            ref getWeldingTool,
            () => carriedTool == null
                ? new AIObjectiveGetItem(
                    character,
                    "weldingequipment".ToIdentifier(),
                    objectiveManager,
                    equip: true,
                    spawnItemIfNotFound: character.TeamID == CharacterTeamType.FriendlyNPC)
                : new AIObjectiveGetItem(
                    character,
                    carriedTool,
                    objectiveManager,
                    equip: true),
            onAbandon: () =>
            {
                FixLeaksDebug.Log("FAIL",
                    $"welder objective abandoned {BuildTrackerText("acquire_welder_failed")}");
                Fail("no welding equipment could be found");
            },
            onCompleted: () =>
            {
                FixLeaksDebug.Log("STEP",
                    $"welder objective completed {BuildTrackerText("welder_ready")}");
                RemoveSubObjective(ref getWeldingTool);
            });
    }

    private void QueueWeldingFuel(Item weldingTool)
    {
        TryAddSubObjective(
            ref refuelObjective,
            () => new AIObjectiveContainItem(
                character,
                Tags.WeldingFuel,
                weldingTool.GetComponent<ItemContainer>(),
                objectiveManager,
                spawnItemIfNotFound: character.TeamID == CharacterTeamType.FriendlyNPC)
            {
                RemoveExisting = true
            },
            onAbandon: () =>
            {
                FixLeaksDebug.Log("FAIL",
                    $"fuel objective abandoned {BuildTrackerText("acquire_fuel_failed")}");
                Fail("no welding fuel could be found");
            },
            onCompleted: () =>
            {
                FixLeaksDebug.Log("STEP",
                    $"fuel objective completed {BuildTrackerText("fuel_ready")}");
                RemoveSubObjective(ref refuelObjective);
            });
    }

    private void QueueNavigation(
        WallSection section,
        float reach,
        bool repairThroughWalls)
    {
        TryAddSubObjective(
            ref gotoObjective,
            () => new AIObjectiveGoTo(section, character, objectiveManager)
            {
                UseDistanceRelativeToAimSourcePos = true,
                CloseEnough = reach,
                DialogueIdentifier = Identifier.Empty,
                // A piercing beam may complete GoTo from any room in this
                // structure as soon as the straight-line reach test succeeds.
                requiredCondition = () =>
                    IsStillInTargetInterior() &&
                    HasValidTarget() &&
                    CurrentDamage > 0f &&
                    (repairThroughWalls || IsInRepairSideHull()),
                endNodeFilter = node => repairThroughWalls
                    ? node?.Waypoint?.CurrentHull?.Submarine == targetInterior
                    : IsSuitableNavigationEndNode(node),
                SpeakCannotReachCondition = () => false
            },
            onAbandon: () =>
            {
                float distanceSquared = Vector2.DistanceSquared(
                    TargetSection.WorldPosition,
                    character.AnimController.AimSourceWorldPos);
                FixLeaksDebug.LogWithHysteresis(
                    "TRACK",
                    NavigationLogKey("abandoned"),
                    $"navigation abandoned distance={Math.Sqrt(distanceSquared):0.0} reach={reach:0.0} " +
                    BuildTrackerText("navigate_abandoned"));
                if (CurrentDamage <= 0f)
                {
                    IsCompleted = true;
                }
                else if ((!repairThroughWalls && !IsInRepairSideHull()) ||
                         distanceSquared > reach * reach * 4f)
                {
                    const string reason =
                        "the damaged wall section cannot be reached from this interior";
                    if (!TryBeginStallRecovery(reason))
                    {
                        FailUnreachable(reason);
                    }
                }
                else
                {
                    // Pathfinding can give up near the wall even though the
                    // repair beam is in range; retry from direct welding mode.
                    RemoveSubObjective(ref gotoObjective);
                }
            },
            onCompleted: () =>
            {
                FixLeaksDebug.LogWithHysteresis(
                    "TRACK",
                    NavigationLogKey("completed"),
                    $"navigation completed {BuildTrackerText("navigate_completed")}");
                RemoveSubObjective(ref gotoObjective);
            });
    }

    private string NavigationLogKey(string eventName)
    {
        string botId = character == null ? "nil" : character.ID.ToString();
        string structureId = TargetStructure == null ? "nil" : TargetStructure.ID.ToString();
        return $"navigation_{eventName}:bot={botId}:structure={structureId}:section={TargetSectionIndex}";
    }

    private bool TryBeginStallRecovery(string reason)
    {
        if (stallRecoveryActive) { return true; }
        if (stallRecoveryAttempts >= MaxStallRecoveryAttempts)
        {
            FixLeaksDebug.Log("FAIL",
                $"manual stall recovery exhausted attempts={stallRecoveryAttempts}/" +
                $"{MaxStallRecoveryAttempts} reason={reason} " +
                BuildTrackerText("recovery_exhausted"));
            return false;
        }
        if (!TrySelectStallRecoveryDirection(
                out Vector2 direction,
                out float moveDistance))
        {
            FixLeaksDebug.Log("FAIL",
                $"manual stall recovery found no valid interior direction reason={reason} " +
                BuildTrackerText("recovery_no_direction"));
            return false;
        }

        // A failed GoTo can leave its path and ladder selection active. Remove
        // both before taking manual control or indoor steering will suppress the
        // horizontal input while the character is still in climbing animation.
        if (gotoObjective != null)
        {
            RemoveSubObjective(ref gotoObjective);
        }
        character.AIController.SteeringManager.Reset();
        if (character.AIController.SteeringManager is IndoorsSteeringManager pathSteering)
        {
            pathSteering.ResetPath();
        }

        bool releasedLadder = character.IsClimbing ||
                              character.SelectedSecondaryItem?.GetComponent<Ladder>() != null;
        if (releasedLadder)
        {
            // StopClimbing also releases SelectedSecondaryItem, which prevents
            // the bot from immediately latching back onto the same ladder.
            character.StopClimbing();
        }

        stallRecoveryAttempts++;
        stallRecoveryActive = true;
        stallRecoveryTimer = StallRecoveryDuration;
        stallRecoveryMoveDistance = moveDistance;
        stallRecoveryDirection = direction;
        stallRecoveryStartPosition = character.WorldPosition;
        stallRecoveryReason = reason ?? "stalled";
        repairStallTimer = 0f;
        lastFiring = false;
        SetDebugPhase("recovery_nudge", stallRecoveryReason);
        FixLeaksDebug.Log("STEP",
            $"manual stall recovery started attempt={stallRecoveryAttempts}/" +
            $"{MaxStallRecoveryAttempts} releasedLadder={releasedLadder} " +
            $"direction={FixLeaksDebug.VecText(stallRecoveryDirection)} " +
            $"distance={stallRecoveryMoveDistance:0.0} duration={StallRecoveryDuration:0.0}s " +
            $"reason={stallRecoveryReason} {BuildTrackerText("recovery_nudge")}");
        return true;
    }

    private void ActStallRecovery(float deltaTime)
    {
        if (CurrentDamage <= 0f)
        {
            FinishStallRecovery("target repaired during recovery");
            return;
        }

        SteeringManager steering = character.AIController.SteeringManager;
        steering.Reset();
        if (steering is IndoorsSteeringManager pathSteering)
        {
            pathSteering.ResetPath();
        }

        float moved = Math.Max(
            0f,
            Vector2.Dot(
                character.WorldPosition - stallRecoveryStartPosition,
                stallRecoveryDirection));
        stallRecoveryTimer -= Math.Max(0f, deltaTime);
        if (moved >= stallRecoveryMoveDistance || stallRecoveryTimer <= 0f)
        {
            FinishStallRecovery(
                $"manual movement finished moved={moved:0.0}/" +
                $"{stallRecoveryMoveDistance:0.0}");
            return;
        }

        // Keep manual steering authoritative for this short phase. The next
        // frame after it ends will rebuild GoTo and resume the same wall target.
        steering.SteeringManual(deltaTime, stallRecoveryDirection);
    }

    private void FinishStallRecovery(string outcome)
    {
        character.AIController.SteeringManager.Reset();
        if (character.AIController.SteeringManager is IndoorsSteeringManager pathSteering)
        {
            pathSteering.ResetPath();
        }

        stallRecoveryActive = false;
        stallRecoveryTimer = 0f;
        repairStallTimer = 0f;
        lastFiring = false;
        string resumedPhase = CurrentDebugPhase();
        FixLeaksDebug.Log("STEP",
            $"manual stall recovery completed outcome={outcome} resume={resumedPhase} " +
            $"reason={stallRecoveryReason} {BuildTrackerText(resumedPhase)}");
        SetDebugPhase(resumedPhase, "retrying the same wall section after manual movement");
    }

    private bool TrySelectStallRecoveryDirection(
        out Vector2 selectedDirection,
        out float selectedDistance)
    {
        selectedDirection = Vector2.Zero;
        selectedDistance = 0f;
        Hull currentHull = character?.CurrentHull;
        if (currentHull == null || currentHull.Submarine != targetInterior)
        {
            return false;
        }

        Vector2 awayFromTarget = character.WorldPosition - TargetSection.WorldPosition;
        float preferredX = Math.Sign(awayFromTarget.X);
        if (preferredX == 0f)
        {
            preferredX = Math.Sign(currentHull.WorldPosition.X - character.WorldPosition.X);
        }
        if (preferredX == 0f)
        {
            preferredX = (character.ID + TargetSectionIndex) % 2 == 0 ? 1f : -1f;
        }

        // Grounded humans can only make a dependable manual escape laterally.
        // Try away from the damaged wall first, then the opposite side, and use
        // a shorter probe when the room is narrow.
        Vector2[] candidates =
        {
            Vector2.UnitX * preferredX,
            Vector2.UnitX * -preferredX
        };
        foreach (Vector2 candidate in candidates)
        {
            foreach (float probeDistance in StallRecoveryProbeDistances)
            {
                if (!IsValidStallRecoveryDirection(candidate, probeDistance))
                {
                    continue;
                }

                selectedDirection = candidate;
                selectedDistance = probeDistance;
                return true;
            }
        }

        return false;
    }

    private bool IsValidStallRecoveryDirection(Vector2 direction, float distance)
    {
        Hull currentHull = character?.CurrentHull;
        if (currentHull == null || direction.LengthSquared() < 0.001f)
        {
            return false;
        }

        Vector2 probeWorldPosition = character.WorldPosition + direction * distance;
        Hull probeHull = Hull.FindHull(
            probeWorldPosition,
            currentHull,
            useWorldCoordinates: true);
        if (probeHull == null || probeHull.Submarine != targetInterior)
        {
            return false;
        }

        // Reject directions with an immediate wall or closed door. This keeps
        // the recovery from replacing one stuck state with another wall impact.
        Vector2 rayStart = character.AnimController.Collider.SimPosition;
        Vector2 rayEnd = rayStart + ConvertUnits.ToSimUnits(direction * distance);
        return Submarine.PickBody(
            rayStart,
            rayEnd,
            collisionCategory: Physics.CollisionWall,
            allowInsideFixture: true) == null;
    }

    private bool IsInRepairSideHull()
    {
        Hull currentHull = character?.CurrentHull;
        if (currentHull == null || currentHull.Submarine != targetInterior)
        {
            return false;
        }

        Gap activeGap = TargetSection?.gap;
        if (activeGap != null)
        {
            // Match vanilla AIObjectiveFixLeak: either a hull directly linked to
            // the breach or one of its linked multi-hull room segments is valid.
            return activeGap.linkedTo.Any(entity =>
                entity is Hull linkedHull &&
                (currentHull == linkedHull || linkedHull.linkedTo.Contains(currentHull)));
        }

        // Below 10% damage Barotrauma removes the Gap. TargetHull is the repair
        // side captured before navigation, with linked hulls covering rooms that
        // are split into several Hull entities.
        return TargetHull != null &&
               (currentHull == TargetHull ||
                TargetHull.linkedTo.Contains(currentHull) ||
                currentHull.linkedTo.Contains(TargetHull));
    }

    private bool IsSuitableNavigationEndNode(PathNode node)
    {
        Hull nodeHull = node?.Waypoint?.CurrentHull;
        if (nodeHull == null || nodeHull.Submarine != targetInterior)
        {
            return false;
        }

        Gap activeGap = TargetSection?.gap;
        if (activeGap != null)
        {
            if (nodeHull.ConnectedGaps.Contains(activeGap))
            {
                return true;
            }

            return activeGap.linkedTo.Any(entity =>
                entity is Hull linkedHull &&
                (nodeHull == linkedHull || linkedHull.linkedTo.Contains(nodeHull)));
        }

        return TargetHull != null &&
               (nodeHull == TargetHull ||
                TargetHull.linkedTo.Contains(nodeHull) ||
                nodeHull.linkedTo.Contains(TargetHull));
    }

    private void AimMoveAndRepair(
        RepairTool repairTool,
        Vector2 targetWorldPosition,
        Vector2 targetSimPosition,
        float reach,
        float deltaTime)
    {
        Item toolItem = repairTool.Item;
        Vector2 fromCharacterToTarget =
            targetWorldPosition - character.AnimController.AimSourceWorldPos;
        float distance = fromCharacterToTarget.Length();

        character.AIController.SteeringManager.Reset();
        if (character.AIController.SteeringManager is IndoorsSteeringManager pathSteering)
        {
            pathSteering.ResetPath();
        }

        ApplyVanillaDistanceCorrection(fromCharacterToTarget, distance, reach, deltaTime);

        character.CursorPosition = targetWorldPosition;
        if (character.Submarine != null)
        {
            character.CursorPosition -= character.Submarine.Position;
        }
        if (toolItem.RequireAimToUse)
        {
            character.SetInput(InputType.Aim, hit: false, held: true);
        }
        if (character.AnimController.InWater)
        {
            // Vanilla rotates the swimming body toward the cursor because arm
            // aiming alone cannot reliably bring a held tool into its firing cone.
            Limb torso = character.AnimController.GetLimb(LimbType.Torso);
            Vector2 mousePosition = ConvertUnits.ToSimUnits(character.CursorPosition);
            Vector2 aimDifference =
                (mousePosition - torso.SimPosition) * character.AnimController.Dir;
            character.AnimController.Collider.SmoothRotate(
                MathUtils.VectorToAngle(aimDifference),
                5f);
        }

        Vector2 toolToTarget = targetWorldPosition - toolItem.WorldPosition;
        float toolAimError = toolItem.body == null || toolToTarget.LengthSquared() < 0.001f
            ? 0f
            : VectorExtensions.Angle(
                VectorExtensions.Forward(toolItem.body.TransformedRotation),
                toolToTarget);
        bool hasRepairSideNormal = TryGetRepairSideNormal(
            toolItem.WorldPosition,
            out Vector2 inwardNormal);
        float incidenceAngle = !hasRepairSideNormal || toolToTarget.LengthSquared() < 0.001f
            ? 0f
            : VectorExtensions.Angle(toolToTarget, -inwardNormal);
        lastDistance = distance;
        lastToolAimErrorDegrees = MathHelper.ToDegrees(toolAimError);
        lastIncidenceAngleDegrees = hasRepairSideNormal
            ? MathHelper.ToDegrees(incidenceAngle)
            : float.NaN;

        // Begin welding once the ray is no more than 45 degrees off the wall
        // normal, then keep moving toward a nearly perpendicular stand-off while
        // the bot continues to aim and fire.
        if (hasRepairSideNormal)
        {
            ApplyPerpendicularApproachCorrection(
                toolItem,
                targetWorldPosition,
                inwardNormal,
                incidenceAngle,
                reach,
                deltaTime);
        }
        lastRepairRaySafe = IsRepairRaySafe(repairTool, targetSimPosition);
        lastFiring = toolAimError <= ToolAimTolerance &&
                     (!hasRepairSideNormal || incidenceAngle <= MaxWeldingIncidenceAngle) &&
                     lastRepairRaySafe;
        if (lastFiring)
        {
            character.SetInput(InputType.Shoot, hit: false, held: true);
            repairTool.Use(deltaTime, character);
        }

        TrackRepairProgress(deltaTime);
    }

    private void ApplyVanillaDistanceCorrection(
        Vector2 fromCharacterToTarget,
        float distance,
        float reach,
        float deltaTime)
    {
        if (character.IsClimbing) { return; }

        if (distance > reach * 0.8f ||
            distance > reach * 0.5f && character.AnimController.Limbs.Any(limb => limb.InWater))
        {
            Vector2 direction = Vector2.Normalize(fromCharacterToTarget);
            if (!character.InWater) { direction.Y = 0f; }
            character.AIController.SteeringManager.SteeringManual(deltaTime, direction);
        }
        else if (distance < reach * 0.25f)
        {
            Vector2 away = character.WorldPosition - TargetSection.WorldPosition;
            if (away.LengthSquared() > 0.001f)
            {
                away.Normalize();
                if (!character.InWater) { away.Y = 0f; }
                character.AIController.SteeringManager.SteeringManual(deltaTime, away);
            }
        }
    }

    private void ApplyPerpendicularApproachCorrection(
        Item toolItem,
        Vector2 targetWorldPosition,
        Vector2 inwardNormal,
        float incidenceAngle,
        float reach,
        float deltaTime)
    {
        if (toolItem.body == null ||
            incidenceAngle <= PreferredWeldingIncidenceAngle ||
            character.IsClimbing ||
            inwardNormal.LengthSquared() < 0.001f)
        {
            return;
        }

        // Put the held tool on its current-side normal through the section. This
        // changes the ray's incidence instead of merely rotating the tool toward
        // the same shallow cursor line. The vanilla distance correction remains
        // responsible for gross too-near/too-far movement.
        Vector2 preferredToolPosition = targetWorldPosition +
                                        inwardNormal * (reach * PreferredStandOffFraction);
        Vector2 positionError = preferredToolPosition - toolItem.WorldPosition;
        if (!character.InWater) { positionError.Y = 0f; }
        if (positionError.LengthSquared() < 0.001f) { return; }

        positionError.Normalize();
        float correctionWeight = MathHelper.Clamp(
            (incidenceAngle - PreferredWeldingIncidenceAngle) /
            (MaxWeldingIncidenceAngle - PreferredWeldingIncidenceAngle),
            0.25f,
            1f);
        character.AIController.SteeringManager.SteeringManual(
            deltaTime,
            positionError * correctionWeight);
    }

    private bool TryGetRepairSideNormal(
        Vector2 sourceWorldPosition,
        out Vector2 inwardNormal)
    {
        inwardNormal = Vector2.Zero;
        if (!TryGetSectionTangent(
                TargetStructure,
                TargetSectionIndex,
                out Vector2 tangent))
        {
            return false;
        }

        Vector2 sectionPosition = TargetStructure.SectionPosition(
            TargetSectionIndex,
            world: true);
        Vector2 normal = new(-tangent.Y, tangent.X);
        // A piercing beam may approach from either side of the wall. Orient the
        // normal toward the actual held tool so incidence and stand-off steering
        // remain perpendicular from whichever room the bot currently occupies.
        Vector2 repairSideReference = sourceWorldPosition;
        float side = Vector2.Dot(repairSideReference - sectionPosition, normal);
        if (Math.Abs(side) < 1f && TargetHull != null)
        {
            side = Vector2.Dot(TargetHull.WorldPosition - sectionPosition, normal);
        }
        inwardNormal = side < 0f ? -normal : normal;
        return true;
    }

    private static bool TryGetSectionTangent(
        Structure structure,
        int sectionIndex,
        out Vector2 tangent)
    {
        tangent = Vector2.Zero;
        if (structure == null ||
            sectionIndex < 0 ||
            sectionIndex >= structure.SectionCount)
        {
            return false;
        }

        if (structure.SectionCount > 1)
        {
            int before = Math.Max(0, sectionIndex - 1);
            int after = Math.Min(structure.SectionCount - 1, sectionIndex + 1);
            tangent = structure.SectionPosition(after, world: true) -
                      structure.SectionPosition(before, world: true);
        }
        else
        {
            tangent = structure.IsHorizontal ? Vector2.UnitX : Vector2.UnitY;
        }
        if (tangent.LengthSquared() < 0.01f)
        {
            tangent = structure.IsHorizontal ? Vector2.UnitX : Vector2.UnitY;
        }
        tangent.Normalize();
        return true;
    }

    private bool IsRepairRaySafe(RepairTool repairTool, Vector2 targetSimPosition)
    {
        Item toolItem = repairTool.Item;
        if (!repairTool.RepairThroughWalls &&
            Submarine.PickBody(
                toolItem.SimPosition,
                targetSimPosition,
                collisionCategory: Physics.CollisionWall,
                allowInsideFixture: true)?.UserData is Item hitItem &&
            hitItem.GetComponent<Door>() is Door door)
        {
            // Preserve vanilla door protection only for a non-piercing beam.
            // A RepairThroughWalls tool is expected to cross this obstruction.
            if (!door.CanBeTraversed && door.Stuck > 50f) { return false; }
        }

        return !Submarine.PickBodies(
                toolItem.SimPosition,
                targetSimPosition,
                collisionCategory: Physics.CollisionCharacter)
            .Any(hit =>
                hit.UserData is Character other &&
                other != character &&
                HumanAIController.IsFriendly(character, other));
    }

    private void TrackRepairProgress(float deltaTime)
    {
        float damage = CurrentDamage;
        if (damage + 0.001f < bestDamage)
        {
            bestDamage = damage;
            repairStallTimer = 0f;
            float logThreshold = Math.Max(1f, (TargetStructure?.MaxHealth ?? 0f) * 0.05f);
            if (lastLoggedDamage - damage >= logThreshold || damage <= 0f)
            {
                lastLoggedDamage = damage;
                FixLeaksDebug.Log("PROGRESS",
                    $"welding progress {BuildTrackerText("weld")}");
            }
            return;
        }

        repairStallTimer += Math.Max(0f, deltaTime);
        if (repairStallTimer >= RepairStallTimeout)
        {
            string reason =
                $"the wall section made no welding progress for {RepairStallTimeout:0} seconds";
            if (!TryBeginStallRecovery(reason))
            {
                Fail(reason);
            }
        }
    }

    private void TickDebugTracker(float deltaTime)
    {
        if (!FixLeaksDebug.Enabled) { return; }

        string phase = CurrentDebugPhase();
        if (!string.Equals(debugPhase, phase, StringComparison.Ordinal))
        {
            SetDebugPhase(phase, "active objective changed");
        }

        debugHeartbeatTimer -= Math.Max(0f, deltaTime);
        if (debugHeartbeatTimer > 0f) { return; }
        debugHeartbeatTimer = DebugHeartbeatInterval;
        FixLeaksDebug.Log("TRACK", $"worker heartbeat {BuildTrackerText(phase)}");
    }

    private void SetDebugPhase(string phase, string reason)
    {
        phase = string.IsNullOrWhiteSpace(phase) ? "unknown" : phase;
        if (!FixLeaksDebug.Enabled || string.Equals(debugPhase, phase, StringComparison.Ordinal))
        {
            return;
        }

        debugPhase = phase;
        debugHeartbeatTimer = DebugHeartbeatInterval;
        FixLeaksDebug.Log("STEP",
            $"worker phase={phase} reason={reason} {BuildTrackerText(phase)}");
    }

    private string CurrentDebugPhase()
    {
        if (Abandon) { return "abandoned"; }
        if (CurrentDamage <= 0f) { return "completed"; }
        if (getWeldingTool != null) { return "acquire_welder"; }
        if (refuelObjective != null) { return "acquire_fuel"; }
        if (gotoObjective != null) { return "navigate"; }
        if (stallRecoveryActive) { return "recovery_nudge"; }
        RepairTool repairTool = character?.Inventory?
            .FindItemByTag("weldingequipment".ToIdentifier(), true)?
            .GetComponent<RepairTool>();
        bool isWithinUsableReach = lastReach > 0f &&
                                   lastDistance < lastReach &&
                                   (repairTool?.RepairThroughWalls == true ||
                                    IsInRepairSideHull());
        return isWithinUsableReach ? "weld" : "prepare_navigation";
    }

    private string BuildTrackerText(string phase)
    {
        float damage = CurrentDamage;
        float maxHealth = TargetStructure?.MaxHealth ?? 0f;
        float healthPercent = maxHealth <= 0f
            ? 0f
            : MathHelper.Clamp((1f - damage / maxHealth) * 100f, 0f, 100f);
        Vector2 targetPosition = TargetSection?.WorldPosition ?? Vector2.Zero;
        float distance = character == null
            ? 0f
            : Vector2.Distance(character.WorldPosition, targetPosition);
        string toolAimError = float.IsNaN(lastToolAimErrorDegrees)
            ? "nil"
            : lastToolAimErrorDegrees.ToString("0.0");
        string incidenceAngle = float.IsNaN(lastIncidenceAngleDegrees)
            ? "nil"
            : lastIncidenceAngleDegrees.ToString("0.0");

        return $"phase={phase} " +
               $"target={FixLeaksDebug.RepairTargetText(TargetStructure, TargetSectionIndex, TargetHull, damage)} " +
               $"health={healthPercent:0.0}% bestDamage={bestDamage:0.00} " +
               $"stall={repairStallTimer:0.00}/{RepairStallTimeout:0.0}s " +
               $"recovery={stallRecoveryAttempts}/{MaxStallRecoveryAttempts} " +
               $"recoveryActive={stallRecoveryActive} " +
               $"distance={distance:0.0} aimDistance={lastDistance:0.0} reach={lastReach:0.0} " +
               $"toolAimError={toolAimError}deg incidenceAngle={incidenceAngle}deg " +
               $"raySafe={lastRepairRaySafe} firing={lastFiring} " +
               $"inRepairHull={IsInRepairSideHull()} tool={ToolStateText()} " +
               $"path={PathStateText()} {FixLeaksDebug.ManagerTrackerText(objectiveManager)} " +
               FixLeaksDebug.CharacterStateText(character);
    }

    private string ToolStateText()
    {
        Item tool = character?.Inventory?.FindItemByTag(
            "weldingequipment".ToIdentifier(),
            true);
        if (tool == null) { return "nil"; }

        bool held = character.HeldItems.Contains(tool);
        bool piercing = tool.GetComponent<RepairTool>()?.RepairThroughWalls == true;
        int usableFuel = tool.OwnInventory?.AllItems.Count(item =>
            item.HasTag(Tags.WeldingFuel) && item.Condition > 0f) ?? 0;
        return $"{tool.Name}[id={tool.ID} held={held} fuel={usableFuel} piercing={piercing}]";
    }

    private string PathStateText()
    {
        if (character?.AIController?.SteeringManager is not IndoorsSteeringManager steering)
        {
            return "none";
        }

        SteeringPath path = steering.CurrentPath;
        if (path == null)
        {
            return $"nil dirty={steering.IsPathDirty}";
        }

        WayPoint node = path.CurrentNode;
        string nodeText = node == null
            ? "nil"
            : $"{node.ID}@{FixLeaksDebug.VecText(node.WorldPosition)} hull={FixLeaksDebug.HullText(node.CurrentHull)}";
        return $"index={path.CurrentIndex}/{path.Nodes?.Count ?? 0} node={nodeText} " +
               $"finished={path.Finished} unreachable={path.Unreachable} dirty={steering.IsPathDirty}";
    }

    internal static Hull ResolveTargetHull(
        Structure structure,
        int sectionIndex,
        Character targetCharacter)
    {
        if (structure == null ||
            sectionIndex < 0 ||
            sectionIndex >= structure.Sections.Length)
        {
            return null;
        }

        WallSection section = structure.Sections[sectionIndex];
        HashSet<Hull> candidates = new();
        void AddCandidate(Hull hull)
        {
            if (hull != null && hull.Submarine == structure.Submarine)
            {
                candidates.Add(hull);
            }
        }

        Gap activeGap = section.gap;
        if (activeGap != null && !activeGap.Removed)
        {
            AddCandidate(activeGap.FlowTargetHull);
            foreach (MapEntity linked in activeGap.linkedTo)
            {
                if (linked is Hull linkedHull) { AddCandidate(linkedHull); }
            }
        }

        if (candidates.Count == 0)
        {
            // Barotrauma removes Gap below roughly 10% section damage. Recover
            // the real repair-side room by sampling both sides of the wall,
            // instead of guessing from hull-centre distance (which can select a
            // large adjacent room on the wrong side of a closed door).
            Vector2 sectionPosition = structure.SectionPosition(sectionIndex, world: true);
            if (!TryGetSectionTangent(structure, sectionIndex, out Vector2 tangent))
            {
                return null;
            }
            Vector2 normal = new(-tangent.Y, tangent.X);

            foreach (float distance in InteriorHullSampleDistances)
            {
                AddCandidate(Hull.FindHull(
                    sectionPosition + normal * distance,
                    useWorldCoordinates: true));
                AddCandidate(Hull.FindHull(
                    sectionPosition - normal * distance,
                    useWorldCoordinates: true));
            }
        }

        Hull currentHull = targetCharacter?.CurrentHull;
        Vector2 origin = targetCharacter?.WorldPosition ?? section.WorldPosition;
        return candidates
            .OrderBy(hull => hull == currentHull
                ? 0
                : currentHull != null &&
                  (hull.linkedTo.Contains(currentHull) || currentHull.linkedTo.Contains(hull))
                    ? 1
                    : 2)
            .ThenBy(hull => Vector2.DistanceSquared(hull.WorldPosition, origin))
            .FirstOrDefault();
    }
}
