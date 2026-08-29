using Barotrauma;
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
/// Owns the persistent movement, hatch, and hull-boundary behavior for DIVE.
/// Lua remains responsible for reports, WAIT, and parsed-order continuation.
/// </summary>
public sealed class AIObjectiveDive : AIObjective
{
    private sealed class WorldPositionTarget : ISpatialEntity
    {
        public Vector2 Position { get; }
        public Vector2 WorldPosition { get; }
        public Vector2 SimPosition { get; }
        public Submarine Submarine => null;

        public WorldPositionTarget(Vector2 worldPosition)
        {
            Position = worldPosition;
            WorldPosition = worldPosition;
            SimPosition = ConvertUnits.ToSimUnits(worldPosition);
        }
    }

    private enum DivePhase
    {
        ResolveExit,
        ApproachExit,
        ManualHatchPush,
        ClearSubmarine,
        Completed,
        Failed
    }

    public const string ImplementationVersion = "dive-csharp-v5-boundary-geometry";

    public override Identifier Identifier { get; set; } = "dive".ToIdentifier();
    public override bool AllowInAnySub => true;
    public override bool AllowOutsideSubmarine => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;

    public string Phase { get; private set; } = DivePhase.ResolveExit.ToString();
    public string OutcomeCode { get; private set; } = "";
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";
    public bool ExitCrossed { get; private set; }
    public bool ClearanceAchieved { get; private set; }
    public Item ExitDoor { get; private set; }
    public bool DoorCloseAttempted { get; private set; }
    public bool DoorCloseSucceeded { get; private set; }

    private const float PriorityWhileActive = 120f;
    private const float SourceExitTimeout = 25f;
    private const float StableOutsideDuration = 0.25f;
    private const float ManualPushMaximumStartDistance = 150f;
    private const float ManualPushAimDistance = 180f;
    private const float ClearanceTargetDistance = 300f;
    private const float RequiredClearance = 250f;
    private const float ClearanceTimeout = 6f;
    private const float DoorRequestDistance = 120f;
    private const float DoorForceFallbackDelay = 2.5f;
    private const float DoorRequestInterval = 0.10f;
    private const float DoorInteractionInterval = 0.75f;
    private const float DoorForceInterval = 4f;
    private const float ExteriorWaypointMatchDistance = 300f;
    private const float RouteEndpointMatchDistance = 100f;
    private const float BoundaryDoorMatchDistance = 140f;

    private DivePhase phase = DivePhase.ResolveExit;
    private Submarine sourceSubmarine;
    private Hull sourceHull;
    private Hull sourceExitHull;
    private Gap sourceExitGap;
    private WayPoint sourceExteriorWaypoint;
    private Item selectedExitDoorItem;
    private Door selectedExitDoor;
    private Item activeDoorItem;
    private Door activeDoor;
    private readonly List<Door> sourceDoors = new();
    private readonly List<Door> routeDoors = new();
    private readonly HashSet<Door> doorsOpenedByDive = new();

    private Door routeExitDoor;
    private Item routeExitDoorItem;
    private Door confirmedExitDoor;
    private Item confirmedExitDoorItem;
    private WayPoint routeBoundaryInsideNode;
    private WayPoint routeBoundaryOutsideNode;
    private Vector2 routeOutwardDirection;
    private bool hasRouteOutwardDirection;
    private string routeSnapshotSignature = "";

    private AIObjectiveGoTo approachObjective;
    private AIObjectiveGoTo clearanceObjective;
    private WorldPositionTarget clearanceTarget;
    private ISpatialEntity clearanceReference;
    private Vector2 clearanceReferenceFallback;
    private Vector2 clearanceTargetPosition;
    private float clearanceInitialDistance;

    private bool initialized;
    private bool finished;
    private bool approachCompleted;
    private bool approachAbandoned;
    private bool clearanceCompleted;
    private bool clearanceAbandoned;
    private bool manualClearance;
    private bool doorFinalized;

    private float sourceExitElapsed;
    private float stableOutsideElapsed;
    private float clearanceElapsed;
    private float doorRequestTimer;
    private float doorReadyElapsed;
    private float doorInteractionTimer;
    private float doorForceTimer;
    private float heartbeatTimer;

    private string pendingManualReason;
    private string pendingClearanceReason;
    private string pendingSuccessReason;
    private string pendingFailureReason;
    private string pendingFailureCode;

    public AIObjectiveDive(
        Character character,
        AIObjectiveManager manager,
        float priorityModifier = 1f)
        : base(character, manager, priorityModifier)
    {
        LogStep($"created version={ImplementationVersion} {CharacterStateText()}");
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
        if (initialized && !finished && !Abandon)
        {
            TickPersistentState(Math.Max(deltaTime, 0f));
        }

        base.Update(deltaTime);
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon) { return; }

        if (!initialized)
        {
            InitializeDive();
            return;
        }

        if (!string.IsNullOrEmpty(pendingFailureReason))
        {
            string reason = pendingFailureReason;
            string code = string.IsNullOrEmpty(pendingFailureCode) ? "failure" : pendingFailureCode;
            pendingFailureReason = null;
            pendingFailureCode = null;
            Fail(reason, code);
            return;
        }

        if (!string.IsNullOrEmpty(pendingSuccessReason))
        {
            string reason = pendingSuccessReason;
            pendingSuccessReason = null;
            Complete(reason);
            return;
        }

        if (!string.IsNullOrEmpty(pendingClearanceReason))
        {
            string reason = pendingClearanceReason;
            pendingClearanceReason = null;
            BeginClearance(reason);
            return;
        }

        if (!string.IsNullOrEmpty(pendingManualReason))
        {
            string reason = pendingManualReason;
            pendingManualReason = null;
            BeginManualHatchPush(reason);
            return;
        }

        switch (phase)
        {
            case DivePhase.ApproachExit:
                QueueApproachObjective();
                break;
            case DivePhase.ManualHatchPush:
                ActManualHatchPush(deltaTime);
                break;
            case DivePhase.ClearSubmarine:
                if (manualClearance)
                {
                    SteerToward(clearanceTargetPosition, deltaTime);
                }
                else
                {
                    QueueClearanceObjective();
                }
                break;
        }
    }

    private void InitializeDive()
    {
        initialized = true;
        if (character == null || objectiveManager == null || character.AIController == null)
        {
            Fail("dive objective manager is unavailable", "unavailable");
            return;
        }

        if (character.CurrentHull == null)
        {
            Complete("already outside", "already_outside");
            return;
        }

        if (!ResolveSourceExit())
        {
            Fail("no source exterior waypoint found", "exit_not_found");
            return;
        }

        SetPhase(DivePhase.ApproachExit, "source exit resolved");
        QueueApproachObjective();
    }

    private void TickPersistentState(float deltaTime)
    {
        switch (phase)
        {
            case DivePhase.ApproachExit:
                TickSourceExit(deltaTime, manualSteeringActive: false);
                break;
            case DivePhase.ManualHatchPush:
                TickSourceExit(deltaTime, manualSteeringActive: true);
                break;
            case DivePhase.ClearSubmarine:
                TickClearance(deltaTime);
                break;
        }
    }

    private void TickSourceExit(float deltaTime, bool manualSteeringActive)
    {
        sourceExitElapsed += deltaTime;
        UpdateDoorRequester(deltaTime, refreshApproachRoute: !manualSteeringActive);

        bool boundaryConfirmed = UpdateBoundaryConfirmation(deltaTime, out string boundaryDetail);
        if (boundaryConfirmed)
        {
            ExitCrossed = true;
            ScheduleClearance($"source boundary confirmed: {boundaryDetail}");
            return;
        }

        // Keep outward steering active during the brief nil-hull confirmation window.
        if (!manualSteeringActive && character.CurrentHull == null)
        {
            ScheduleManual("holding outward movement during stable boundary confirmation", allowOutsideStart: true);
            return;
        }

        if (!manualSteeringActive && (approachCompleted || approachAbandoned))
        {
            string reason = approachCompleted
                ? "source-exit GoTo completed before confirmed boundary"
                : "source-exit GoTo abandoned before confirmed boundary";
            ScheduleManual(reason, allowOutsideStart: false);
            return;
        }

        if (sourceExitElapsed >= SourceExitTimeout)
        {
            ScheduleFailure(
                $"source-exit timeout {sourceExitElapsed:0.0}s boundary={boundaryDetail}",
                "source_exit_timeout");
            return;
        }

        heartbeatTimer += deltaTime;
        if (heartbeatTimer >= 5f)
        {
            heartbeatTimer = 0f;
            LogStep(
                $"source-exit pending phase={Phase} elapsed={sourceExitElapsed:0.0}s " +
                $"boundary={boundaryDetail} exit={WaypointText(sourceExteriorWaypoint)} " +
                $"door={ItemText(activeDoorItem)} {CharacterStateText()}");
        }
    }

    private bool UpdateBoundaryConfirmation(float deltaTime, out string detail)
    {
        if (character.CurrentHull != null)
        {
            stableOutsideElapsed = 0f;
            detail = character.CurrentHull.Submarine == sourceSubmarine
                ? "inside source submarine"
                : "inside connected submarine";
            return false;
        }

        ConfirmRouteExitDoor("nil-hull boundary handoff");
        stableOutsideElapsed += deltaTime;
        detail = $"outside source hull for {stableOutsideElapsed * 1000f:0}ms";
        return stableOutsideElapsed >= StableOutsideDuration;
    }

    private void ScheduleManual(string reason, bool allowOutsideStart)
    {
        if (!string.IsNullOrEmpty(pendingManualReason) || phase == DivePhase.ManualHatchPush) { return; }

        float distance = DistanceToExitDoor();
        if (!allowOutsideStart && distance > ManualPushMaximumStartDistance)
        {
            ScheduleFailure(
                $"{reason}; selected exterior door is too far for manual push distance={distance:0.0}",
                "source_exit_abandoned");
            return;
        }

        RemoveSubObjective(ref approachObjective);
        approachCompleted = false;
        approachAbandoned = false;
        pendingManualReason = reason;
    }

    private void BeginManualHatchPush(string reason)
    {
        Door manualDoor = confirmedExitDoor ?? routeExitDoor;
        if (manualDoor == null && IsDoorWithinRequestDistance(selectedExitDoor))
        {
            manualDoor = selectedExitDoor;
        }
        SetActiveDoor(manualDoor, manualDoor?.Item, "manual boundary push");
        SetPhase(DivePhase.ManualHatchPush, reason);
        UpdateDoorRequester(DoorRequestInterval, refreshApproachRoute: false);
    }

    private void ActManualHatchPush(float deltaTime)
    {
        if (!TryBuildOutwardAim(out Vector2 aimPosition, out string detail))
        {
            Fail("manual hatch push unavailable: " + detail, "source_exit_abandoned");
            return;
        }

        UpdateDoorRequester(deltaTime, refreshApproachRoute: false);
        SteerToward(aimPosition, deltaTime);
    }

    private void ScheduleClearance(string reason)
    {
        if (!string.IsNullOrEmpty(pendingClearanceReason) || phase == DivePhase.ClearSubmarine) { return; }
        RemoveSubObjective(ref approachObjective);
        approachCompleted = false;
        approachAbandoned = false;
        pendingManualReason = null;
        pendingClearanceReason = reason;
    }

    private void BeginClearance(string reason)
    {
        if (!TryBuildClearanceTarget(out string detail))
        {
            Fail("submarine-clearance target unavailable: " + detail, "clearance_unavailable");
            return;
        }

        clearanceElapsed = 0f;
        clearanceCompleted = false;
        clearanceAbandoned = false;
        manualClearance = false;
        SetActiveDoor(confirmedExitDoor ?? routeExitDoor, confirmedExitDoorItem ?? routeExitDoorItem, "confirmed boundary hold");
        SetPhase(DivePhase.ClearSubmarine, reason + "; " + detail);
        QueueClearanceObjective();
    }

    private void TickClearance(float deltaTime)
    {
        clearanceElapsed += deltaTime;
        UpdateDoorRequester(deltaTime, refreshApproachRoute: false);

        float achieved = CurrentClearance();
        if (character.CurrentHull == null && achieved >= RequiredClearance)
        {
            ClearanceAchieved = true;
            ScheduleSuccess($"exit clearance {achieved:0.0} at {clearanceElapsed:0.0}s");
            return;
        }

        if (clearanceCompleted)
        {
            clearanceCompleted = false;
            RemoveSubObjective(ref clearanceObjective);
            if (character.CurrentHull == null)
            {
                ClearanceAchieved = true;
                ScheduleSuccess($"clearance objective completed outside with clearance {achieved:0.0}");
            }
            else
            {
                manualClearance = true;
                LogFail(
                    $"clearance GoTo completed while still inside; continuing manual outward steering " +
                    $"clearance={achieved:0.0} {CharacterStateText()}");
            }
            return;
        }

        if (clearanceAbandoned)
        {
            clearanceAbandoned = false;
            RemoveSubObjective(ref clearanceObjective);
            ScheduleFailure(
                $"submarine-clearance GoTo abandoned clearance={achieved:0.0}",
                "clearance_abandoned");
            return;
        }

        if (clearanceElapsed >= ClearanceTimeout)
        {
            if (character.CurrentHull == null)
            {
                ClearanceAchieved = true;
                ScheduleSuccess(
                    $"clearance timeout accepted outside clearance={achieved:0.0}");
            }
            else
            {
                ScheduleFailure(
                    $"submarine-clearance timeout while inside clearance={achieved:0.0}",
                    "clearance_timeout");
            }
        }
    }

    private void ScheduleSuccess(string reason)
    {
        if (!string.IsNullOrEmpty(pendingSuccessReason)) { return; }
        RemoveSubObjective(ref clearanceObjective);
        pendingSuccessReason = reason;
    }

    private void ScheduleFailure(string reason, string outcomeCode)
    {
        if (!string.IsNullOrEmpty(pendingFailureReason)) { return; }
        RemoveSubObjective(ref approachObjective);
        RemoveSubObjective(ref clearanceObjective);
        pendingFailureReason = reason;
        pendingFailureCode = outcomeCode;
    }

    private void QueueApproachObjective()
    {
        if (approachObjective != null || sourceExteriorWaypoint == null) { return; }

        bool added = TryAddSubObjective(ref approachObjective,
            () => new AIObjectiveGoTo(sourceExteriorWaypoint, character, objectiveManager, repeat: true)
            {
                BasePriority = PriorityWhileActive,
                CloseEnough = 10f,
                CloseEnoughMultiplier = 1f,
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                ExtraDistanceOutsideSub = 0f,
                ExtraDistanceWhileSwimming = 0f,
                UseDistanceRelativeToAimSourcePos = false,
                ForceHighestPriority = true,
                SpeakIfFails = false
            },
            onCompleted: () =>
            {
                approachCompleted = true;
                LogStep($"source-exit GoTo completed {CharacterStateText()}");
            },
            onAbandon: () =>
            {
                approachAbandoned = true;
                LogFail($"source-exit GoTo abandoned {CharacterStateText()}");
            });

        if (added)
        {
            LogStep(
                $"source-exit GoTo queued target={WaypointText(sourceExteriorWaypoint)} " +
                $"door={ItemText(selectedExitDoorItem)} timeout={SourceExitTimeout:0.0}s");
        }
    }

    private void QueueClearanceObjective()
    {
        if (clearanceObjective != null || clearanceTarget == null) { return; }

        bool added = TryAddSubObjective(ref clearanceObjective,
            () => new AIObjectiveGoTo(clearanceTarget, character, objectiveManager, repeat: true)
            {
                BasePriority = PriorityWhileActive,
                CloseEnough = 50f,
                CloseEnoughMultiplier = 1f,
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                ExtraDistanceOutsideSub = 0f,
                ExtraDistanceWhileSwimming = 0f,
                UseDistanceRelativeToAimSourcePos = false,
                UsePathingOutside = false,
                ForceHighestPriority = true,
                SpeakIfFails = false
            },
            onCompleted: () =>
            {
                clearanceCompleted = true;
                LogStep($"clearance GoTo completed {CharacterStateText()}");
            },
            onAbandon: () =>
            {
                clearanceAbandoned = true;
                LogFail($"clearance GoTo abandoned {CharacterStateText()}");
            });

        if (added)
        {
            LogStep(
                $"clearance GoTo queued target={VecText(clearanceTargetPosition)} " +
                $"required={RequiredClearance:0.0} timeout={ClearanceTimeout:0.0}s");
        }
    }

    private bool ResolveSourceExit()
    {
        sourceHull = character.CurrentHull;
        sourceSubmarine = sourceHull?.Submarine ?? character.Submarine ?? Submarine.MainSub;
        if (sourceSubmarine == null) { return false; }

        CacheSourceDoors();
        List<WayPoint> exteriorWaypoints = WayPoint.WayPointList?
            .Where(IsExteriorPathWaypoint)
            .ToList() ?? new List<WayPoint>();

        Hull bestHull = null;
        Gap bestGap = null;
        Item bestDoor = null;
        WayPoint bestExteriorWaypoint = null;
        int bestRank = int.MaxValue;
        int bestPreferredRank = int.MaxValue;
        float bestDistanceSquared = float.MaxValue;
        int candidateCount = 0;

        foreach (Gap gap in Gap.GapList ?? Enumerable.Empty<Gap>())
        {
            if (gap == null || gap.Removed || gap.Submarine != sourceSubmarine || gap.IsRoomToRoom) { continue; }

            Hull linkedHull = FindLinkedSourceHull(gap, sourceHull);
            if (linkedHull == null) { continue; }

            Item doorItem = gap.ConnectedDoor?.Item;
            bool hasDoor = doorItem != null;
            bool hullIsAirlock = linkedHull.IsAirlock;
            bool leadsOutside = HullLeadsOutside(linkedHull);
            if (!hasDoor && !hullIsAirlock && !leadsOutside) { continue; }

            candidateCount++;
            WayPoint nearestExterior = FindNearestWaypoint(exteriorWaypoints, gap.WorldPosition, out float exteriorDistanceSquared);
            bool routeConfirmed = nearestExterior != null &&
                                  exteriorDistanceSquared <= ExteriorWaypointMatchDistance * ExteriorWaypointMatchDistance;
            int rank = routeConfirmed && hasDoor ? 0
                : routeConfirmed ? 1
                : hasDoor && (hullIsAirlock || leadsOutside) ? 2
                : hasDoor ? 3
                : hullIsAirlock && leadsOutside ? 4
                : 5;
            int preferredRank = linkedHull == sourceHull ? 0 : 1;
            float distanceSquared = Vector2.DistanceSquared(character.WorldPosition, gap.WorldPosition);

            if (rank < bestRank ||
                (rank == bestRank && preferredRank < bestPreferredRank) ||
                (rank == bestRank && preferredRank == bestPreferredRank && distanceSquared < bestDistanceSquared))
            {
                bestHull = linkedHull;
                bestGap = gap;
                bestDoor = doorItem;
                bestExteriorWaypoint = routeConfirmed ? nearestExterior : null;
                bestRank = rank;
                bestPreferredRank = preferredRank;
                bestDistanceSquared = distanceSquared;
            }
        }

        if (bestHull == null)
        {
            bestHull = FindFallbackExitHull();
            bestGap = FindFallbackExitGap(bestHull);
            bestDoor = bestGap?.ConnectedDoor?.Item;
        }

        Vector2 referencePosition = bestGap?.WorldPosition ?? bestHull?.WorldPosition ?? sourceHull.WorldPosition;
        bestExteriorWaypoint ??= FindNearestWaypoint(exteriorWaypoints, referencePosition, out _);
        bestDoor ??= FindExteriorDoorNear(bestExteriorWaypoint?.WorldPosition ?? referencePosition);

        sourceExitHull = bestHull;
        sourceExitGap = bestGap;
        sourceExteriorWaypoint = bestExteriorWaypoint;
        selectedExitDoorItem = bestDoor;
        selectedExitDoor = bestDoor?.GetComponent<Door>();

        LogStep(
            $"source exit scan candidates={candidateCount} selectedHull={HullText(bestHull)} " +
            $"gap={GapText(bestGap)} exterior={WaypointText(bestExteriorWaypoint)} " +
            $"door={ItemText(bestDoor)} rank={bestRank} {CharacterStateText()}");
        return sourceExteriorWaypoint != null;
    }

    private Hull FindLinkedSourceHull(Gap gap, Hull preferredHull)
    {
        if (preferredHull != null && GapLinksToHull(gap, preferredHull)) { return preferredHull; }
        if (gap.FlowTargetHull?.Submarine == sourceSubmarine) { return gap.FlowTargetHull; }
        if (gap.linkedTo == null) { return null; }
        return gap.linkedTo.OfType<Hull>().FirstOrDefault(hull => hull.Submarine == sourceSubmarine);
    }

    private static bool GapLinksToHull(Gap gap, Hull hull)
    {
        if (gap == null || hull == null) { return false; }
        return gap.FlowTargetHull == hull || (gap.linkedTo?.Contains(hull) ?? false);
    }

    private bool HullLeadsOutside(Hull hull)
    {
        try
        {
            return hull != null && hull.LeadsOutside(character);
        }
        catch
        {
            return false;
        }
    }

    private Hull FindFallbackExitHull()
    {
        Hull best = null;
        int bestRank = -1;
        float bestDistanceSquared = float.MaxValue;
        foreach (Hull hull in sourceSubmarine.GetHulls(false) ?? Enumerable.Empty<Hull>())
        {
            if (hull == null || hull.Removed) { continue; }
            bool leadsOutside = HullLeadsOutside(hull);
            int rank = hull.IsAirlock && leadsOutside ? 3
                : leadsOutside ? 2
                : hull.IsAirlock ? 1
                : -1;
            if (rank < 1) { continue; }
            float distanceSquared = Vector2.DistanceSquared(character.WorldPosition, hull.WorldPosition);
            if (best == null || rank > bestRank || (rank == bestRank && distanceSquared < bestDistanceSquared))
            {
                best = hull;
                bestRank = rank;
                bestDistanceSquared = distanceSquared;
            }
        }
        return best;
    }

    private Gap FindFallbackExitGap(Hull hull)
    {
        if (hull == null) { return null; }
        Gap best = null;
        float bestScore = float.MaxValue;
        foreach (Gap gap in Gap.GapList ?? Enumerable.Empty<Gap>())
        {
            if (gap == null || gap.Removed || gap.Submarine != sourceSubmarine || gap.IsRoomToRoom || !GapLinksToHull(gap, hull)) { continue; }
            float score = Vector2.DistanceSquared(character.WorldPosition, gap.WorldPosition);
            if (gap.ConnectedDoor != null) { score -= 10000f; }
            if (score < bestScore)
            {
                best = gap;
                bestScore = score;
            }
        }
        return best;
    }

    private bool IsExteriorPathWaypoint(WayPoint waypoint)
    {
        return waypoint != null &&
               !waypoint.Removed &&
               waypoint.Submarine == sourceSubmarine &&
               waypoint.CurrentHull == null &&
               waypoint.SpawnType == SpawnType.Path;
    }

    private static WayPoint FindNearestWaypoint(
        IEnumerable<WayPoint> waypoints,
        Vector2 referencePosition,
        out float distanceSquared)
    {
        WayPoint best = null;
        distanceSquared = float.MaxValue;
        foreach (WayPoint waypoint in waypoints ?? Enumerable.Empty<WayPoint>())
        {
            float candidateDistance = Vector2.DistanceSquared(referencePosition, waypoint.WorldPosition);
            if (candidateDistance < distanceSquared)
            {
                best = waypoint;
                distanceSquared = candidateDistance;
            }
        }
        return best;
    }

    private Item FindExteriorDoorNear(Vector2 referencePosition)
    {
        Item best = null;
        float bestDistanceSquared = 500f * 500f;
        foreach (Door door in sourceDoors)
        {
            Item item = door?.Item;
            Gap linkedGap = door?.LinkedGap;
            if (item == null || item.Removed || linkedGap == null || linkedGap.IsRoomToRoom) { continue; }
            float distanceSquared = Vector2.DistanceSquared(referencePosition, linkedGap.WorldPosition);
            if (distanceSquared < bestDistanceSquared)
            {
                best = item;
                bestDistanceSquared = distanceSquared;
            }
        }
        return best;
    }

    private void CacheSourceDoors()
    {
        sourceDoors.Clear();
        foreach (Item item in Item.ItemList ?? Enumerable.Empty<Item>())
        {
            if (item == null || item.Removed || item.Submarine != sourceSubmarine) { continue; }
            Door door = item.GetComponent<Door>();
            if (door != null) { sourceDoors.Add(door); }
        }
    }

    private void UpdateDoorRequester(float deltaTime, bool refreshApproachRoute)
    {
        doorRequestTimer -= deltaTime;
        doorInteractionTimer -= deltaTime;
        doorForceTimer -= deltaTime;
        if (doorRequestTimer > 0f) { return; }
        doorRequestTimer = DoorRequestInterval;

        if (refreshApproachRoute)
        {
            if (!UpdateApproachRouteSnapshot())
            {
                SetActiveDoor(null, null, "no owned approach path");
                return;
            }

            Door nextRouteDoor = FindUpcomingRouteDoor();
            SetActiveDoor(nextRouteDoor, nextRouteDoor?.Item, "owned path prefix");
        }
        else if (confirmedExitDoor != null)
        {
            SetActiveDoor(confirmedExitDoor, confirmedExitDoorItem, "confirmed boundary hold");
        }
        else if (routeExitDoor != null)
        {
            SetActiveDoor(routeExitDoor, routeExitDoorItem, "route boundary hold");
        }

        if (!IsUsableDoor(activeDoor)) { return; }

        float distanceSquared = Vector2.DistanceSquared(character.WorldPosition, activeDoorItem.WorldPosition);
        if (distanceSquared > DoorRequestDistance * DoorRequestDistance)
        {
            doorReadyElapsed = 0f;
            return;
        }
        doorReadyElapsed += DoorRequestInterval;

        bool wasClosed = !activeDoor.IsOpen && !activeDoor.ShouldBeOpen;
        if (wasClosed) { doorsOpenedByDive.Add(activeDoor); }

        bool toggled = false;
        if (!activeDoor.IsOpen && doorInteractionTimer <= 0f)
        {
            doorInteractionTimer = DoorInteractionInterval;
            try
            {
                if (character.CanInteractWith(activeDoorItem, false))
                {
                    toggled = activeDoor.Select(character);
                }
            }
            catch (Exception ex)
            {
                LogFail($"route door interaction failed door={ItemText(activeDoorItem)} error={ex.Message}");
            }
        }

        try
        {
            activeDoor.ShouldBeOpen = true;
            if (wasClosed || toggled)
            {
                LogStep(
                    $"route door open requested toggled={toggled} door={ItemText(activeDoorItem)} " +
                    $"distance={MathF.Sqrt(distanceSquared):0.0}");
            }
        }
        catch (Exception ex)
        {
            LogFail($"route door open request failed door={ItemText(activeDoorItem)} error={ex.Message}");
        }

        if (activeDoor.IsOpen) { return; }
        if (doorReadyElapsed < DoorForceFallbackDelay || doorForceTimer > 0f) { return; }
        doorForceTimer = DoorForceInterval;
        ForceDoorOpen(activeDoor, "nearby route-authorized fallback");
    }

    private bool UpdateApproachRouteSnapshot()
    {
        if (!TryGetOwnedApproachPath(out SteeringPath path)) { return false; }

        var nodes = path.Nodes;
        int currentIndex = Math.Max(0, Math.Min(path.CurrentIndex, nodes.Count - 1));
        int boundaryIndex = -1;
        for (int i = Math.Max(1, currentIndex); i < nodes.Count; i++)
        {
            WayPoint insideNode = nodes[i - 1];
            WayPoint outsideNode = nodes[i];
            if (insideNode?.CurrentHull != null && outsideNode?.CurrentHull == null)
            {
                boundaryIndex = i;
                break;
            }
        }

        if (boundaryIndex < 0)
        {
            // Retain the most recent verified boundary across the few frames in
            // which CurrentIndex has already advanced beyond it.
            return routeExitDoor != null;
        }

        routeDoors.Clear();
        for (int i = currentIndex; i <= boundaryIndex; i++)
        {
            AddDistinctDoor(routeDoors, nodes[i]?.ConnectedDoor);
        }

        WayPoint boundaryInside = nodes[boundaryIndex - 1];
        WayPoint boundaryOutside = nodes[boundaryIndex];
        Door boundaryDoor = FindBoundaryDoor(boundaryInside, boundaryOutside, routeDoors);
        if (!IsUsableDoor(boundaryDoor)) { return false; }
        AddDistinctDoor(routeDoors, boundaryDoor);

        routeExitDoor = boundaryDoor;
        routeExitDoorItem = boundaryDoor.Item;
        routeBoundaryInsideNode = boundaryInside;
        routeBoundaryOutsideNode = boundaryOutside;

        Vector2 outward = boundaryOutside.WorldPosition - boundaryInside.WorldPosition;
        if (outward.LengthSquared() >= 1f)
        {
            outward.Normalize();
            routeOutwardDirection = outward;
            hasRouteOutwardDirection = true;
        }

        string doorIds = string.Join(",", routeDoors.Select(door => door?.Item?.ID.ToString() ?? "nil"));
        string signature =
            $"{RuntimeHelpers.GetHashCode(path)}:{currentIndex}:{boundaryIndex}:" +
            $"{routeExitDoorItem.ID}:{doorIds}";
        if (!string.Equals(signature, routeSnapshotSignature, StringComparison.Ordinal))
        {
            routeSnapshotSignature = signature;
            LogStep(
                $"owned route snapshot currentIndex={currentIndex} boundaryIndex={boundaryIndex} " +
                $"inside={WaypointText(boundaryInside)} outside={WaypointText(boundaryOutside)} " +
                $"exitDoor={ItemText(routeExitDoorItem)} routeDoors=[{doorIds}] " +
                $"outward={(hasRouteOutwardDirection ? VecText(routeOutwardDirection) : "unavailable")}");
        }
        return true;
    }

    private bool TryGetOwnedApproachPath(out SteeringPath path)
    {
        path = null;
        if (approachObjective == null || sourceExteriorWaypoint == null) { return false; }

        try
        {
            AIObjective currentObjective = objectiveManager?.CurrentObjective;
            if (currentObjective == null) { return false; }
            bool approachIsActive = false;
            AIObjective activeCursor = currentObjective;
            for (int depth = 0; activeCursor != null && depth < 32; depth++)
            {
                if (activeCursor == approachObjective)
                {
                    approachIsActive = true;
                    break;
                }
                activeCursor = activeCursor.CurrentSubObjective;
            }
            if (!approachIsActive) { return false; }

            HumanAIController human = character.AIController as HumanAIController;
            path = human?.PathSteering?.CurrentPath;
            if (path == null || path.Unreachable || path.Nodes == null || path.Nodes.Count == 0)
            {
                path = null;
                return false;
            }

            WayPoint endpoint = path.Nodes[path.Nodes.Count - 1];
            bool endpointMatches = endpoint == sourceExteriorWaypoint ||
                (endpoint != null && Vector2.DistanceSquared(endpoint.WorldPosition, sourceExteriorWaypoint.WorldPosition) <=
                    RouteEndpointMatchDistance * RouteEndpointMatchDistance);
            if (!endpointMatches)
            {
                path = null;
                return false;
            }
            return true;
        }
        catch
        {
            path = null;
            return false;
        }
    }

    private static void AddDistinctDoor(List<Door> doors, Door door)
    {
        if (!IsUsableDoor(door) || doors.Contains(door)) { return; }
        doors.Add(door);
    }

    private Door FindBoundaryDoor(WayPoint insideNode, WayPoint outsideNode, List<Door> pathDoors)
    {
        List<Door> candidates = new();
        AddDistinctDoor(candidates, insideNode?.ConnectedDoor);
        AddDistinctDoor(candidates, outsideNode?.ConnectedDoor);
        for (int i = pathDoors.Count - 1; i >= 0; i--)
        {
            AddDistinctDoor(candidates, pathDoors[i]);
        }
        AddDistinctDoor(candidates, selectedExitDoor);
        foreach (Door sourceDoor in sourceDoors)
        {
            if (sourceDoor?.LinkedGap == null || sourceDoor.LinkedGap.IsRoomToRoom) { continue; }
            AddDistinctDoor(candidates, sourceDoor);
        }

        Vector2 midpoint = (insideNode.WorldPosition + outsideNode.WorldPosition) * 0.5f;
        return candidates
            .Select(door => new
            {
                Door = door,
                DistanceSquared = Vector2.DistanceSquared(
                    door.LinkedGap?.WorldPosition ?? door.Item.WorldPosition,
                    midpoint)
            })
            .Where(candidate =>
                candidate.DistanceSquared <= BoundaryDoorMatchDistance * BoundaryDoorMatchDistance)
            .OrderBy(candidate => candidate.DistanceSquared)
            .ThenBy(candidate => candidate.Door.LinkedGap == null || candidate.Door.LinkedGap.IsRoomToRoom ? 1 : 0)
            .Select(candidate => candidate.Door)
            .FirstOrDefault();
    }

    private Door FindUpcomingRouteDoor()
    {
        foreach (Door door in routeDoors)
        {
            if (!IsUsableDoor(door) || door.IsOpen || door.ShouldBeOpen) { continue; }
            return door;
        }
        return IsUsableDoor(routeExitDoor) ? routeExitDoor : null;
    }

    private void ConfirmRouteExitDoor(string reason)
    {
        if (!IsUsableDoor(routeExitDoor) || confirmedExitDoor == routeExitDoor) { return; }
        confirmedExitDoor = routeExitDoor;
        confirmedExitDoorItem = routeExitDoor.Item;
        ExitDoor = confirmedExitDoorItem;
        LogStep(
            $"route boundary door confirmed reason={reason} door={ItemText(confirmedExitDoorItem)} " +
            $"inside={WaypointText(routeBoundaryInsideNode)} outside={WaypointText(routeBoundaryOutsideNode)}");
    }

    private static bool IsUsableDoor(Door door)
        => door?.Item != null && !door.Item.Removed;

    private bool IsDoorWithinRequestDistance(Door door)
        => IsUsableDoor(door) &&
           Vector2.DistanceSquared(character.WorldPosition, door.Item.WorldPosition) <=
               DoorRequestDistance * DoorRequestDistance;

    private void SetActiveDoor(Door door, Item item, string reason)
    {
        if (!IsUsableDoor(door) || item == null || item.Removed)
        {
            door = null;
            item = null;
        }
        if (activeDoor == door) { return; }

        Item previousItem = activeDoorItem;
        activeDoor = door;
        activeDoorItem = item;
        doorReadyElapsed = 0f;
        doorInteractionTimer = 0f;
        doorForceTimer = 0f;

        LogStep(
            $"door requester selected reason={reason} previous={ItemText(previousItem)} " +
            $"selected={ItemText(activeDoorItem)}");
    }

    private bool ForceDoorOpen(Door door, string reason)
    {
        if (!IsUsableDoor(door)) { return false; }
        try
        {
            bool wasClosed = !door.IsOpen && !door.ShouldBeOpen;
            if (wasClosed) { doorsOpenedByDive.Add(door); }
            door.ShouldBeOpen = true;
            door.IsOpen = true;
            LogStep($"route door force-opened reason={reason} door={ItemText(door.Item)}");
            return true;
        }
        catch (Exception ex)
        {
            LogFail($"route door force-open failed reason={reason} door={ItemText(door.Item)} error={ex.Message}");
            return false;
        }
    }

    private bool CloseDoor(Door door, string reason)
    {
        if (!IsUsableDoor(door)) { return false; }
        try
        {
            bool toggled = false;
            if (door.IsOpen || door.ShouldBeOpen)
            {
                try
                {
                    if (character.CanInteractWith(door.Item, false))
                    {
                        toggled = door.Select(character);
                    }
                }
                catch (Exception ex)
                {
                    LogFail($"route door close interaction failed door={ItemText(door.Item)} error={ex.Message}");
                }

                if (door.IsOpen || door.ShouldBeOpen)
                {
                    door.ShouldBeOpen = false;
                    door.IsOpen = false;
                }
            }

            bool closed = !door.IsOpen && !door.ShouldBeOpen;
            doorsOpenedByDive.Remove(door);
            LogStep(
                $"route door close finalized reason={reason} door={ItemText(door.Item)} " +
                $"toggled={toggled} closed={closed}");
            return closed;
        }
        catch (Exception ex)
        {
            LogFail($"route door close failed reason={reason} door={ItemText(door.Item)} error={ex.Message}");
            return false;
        }
    }

    private float DistanceToExitDoor()
    {
        Vector2 reference = confirmedExitDoorItem?.WorldPosition
            ?? routeExitDoorItem?.WorldPosition
            ?? selectedExitDoorItem?.WorldPosition
            ?? sourceExitGap?.WorldPosition
            ?? sourceExteriorWaypoint?.WorldPosition
            ?? character.WorldPosition;
        return Vector2.Distance(character.WorldPosition, reference);
    }

    private bool TryBuildOutwardAim(out Vector2 aimPosition, out string detail)
    {
        aimPosition = Vector2.Zero;
        Vector2 botPosition = character.WorldPosition;
        Vector2 outward = Vector2.Zero;
        string directionSource = "live owned path boundary nodes";
        if (routeBoundaryInsideNode != null && routeBoundaryOutsideNode != null)
        {
            outward = routeBoundaryOutsideNode.WorldPosition - routeBoundaryInsideNode.WorldPosition;
        }
        if (outward.LengthSquared() < 1f && hasRouteOutwardDirection)
        {
            outward = routeOutwardDirection;
            directionSource = "cached owned path boundary direction";
        }
        if (outward.LengthSquared() < 1f && routeExitDoorItem != null)
        {
            outward = botPosition - routeExitDoorItem.WorldPosition;
            directionSource = "live handoff from route boundary door";
        }
        if (outward.LengthSquared() < 1f)
        {
            Vector2 exteriorPosition = sourceExteriorWaypoint?.WorldPosition ?? botPosition;
            Vector2 doorPosition = routeExitDoorItem?.WorldPosition
                ?? selectedExitDoorItem?.WorldPosition
                ?? exteriorPosition;
            outward = exteriorPosition - doorPosition;
            directionSource = "planned exterior fallback";
        }
        if (outward.LengthSquared() < 1f)
        {
            detail = "missing usable outward direction";
            return false;
        }

        outward.Normalize();
        // Keep the aim ahead of the bot on every frame. A fixed boundary target
        // can fall behind when flooding flow or submarine motion pushes the bot.
        aimPosition = botPosition + outward * ManualPushAimDistance;
        detail = $"directionSource={directionSource} outward={VecText(outward)}";
        return true;
    }

    private bool TryBuildClearanceTarget(out string detail)
    {
        Vector2 handoffPosition = character.WorldPosition;
        Door boundaryDoor = confirmedExitDoor ?? routeExitDoor;
        clearanceReference = (ISpatialEntity)boundaryDoor?.Item ?? routeBoundaryOutsideNode;
        if (clearanceReference == null)
        {
            detail = "missing confirmed route boundary reference";
            return false;
        }

        clearanceReferenceFallback = clearanceReference.WorldPosition;
        Vector2 initialOffset = handoffPosition - clearanceReferenceFallback;
        clearanceInitialDistance = initialOffset.Length();
        Vector2 direction = initialOffset;
        string directionSource = "handoff from confirmed boundary door";
        if (direction.LengthSquared() >= 1f && hasRouteOutwardDirection &&
            Vector2.Dot(direction, routeOutwardDirection) <= 0f)
        {
            direction = routeOutwardDirection;
            directionSource = "owned path boundary nodes corrected opposing handoff";
        }
        else if (direction.LengthSquared() < 1f && hasRouteOutwardDirection)
        {
            direction = routeOutwardDirection;
            directionSource = "owned path boundary nodes fallback";
        }
        if (direction.LengthSquared() < 1f)
        {
            detail = "could not determine outward clearance direction";
            return false;
        }

        direction.Normalize();
        clearanceTargetPosition = handoffPosition + direction * ClearanceTargetDistance;
        clearanceTarget = new WorldPositionTarget(clearanceTargetPosition);
        detail =
            $"reference={SpatialText(clearanceReference)} directionSource={directionSource} " +
            $"direction={VecText(direction)} target={VecText(clearanceTargetPosition)}";
        return true;
    }

    private float CurrentClearance()
    {
        Vector2 referencePosition;
        try
        {
            referencePosition = clearanceReference?.WorldPosition ?? clearanceReferenceFallback;
        }
        catch
        {
            referencePosition = clearanceReferenceFallback;
        }
        return Vector2.Distance(character.WorldPosition, referencePosition) - clearanceInitialDistance;
    }

    private void SteerToward(Vector2 worldPosition, float deltaTime)
    {
        Vector2 offset = worldPosition - character.WorldPosition;
        if (offset.LengthSquared() < 1f) { return; }
        offset.Normalize();

        try
        {
            Vector2 cursorPosition = character.Submarine == null
                ? worldPosition
                : worldPosition - character.Submarine.Position;
            character.CursorPosition = cursorPosition;
            character.AIController.SteeringManager.Reset();
            character.AIController.SteeringManager.SteeringManual(deltaTime, offset * 10f);
        }
        catch (Exception ex)
        {
            Fail("manual outward steering failed: " + ex.Message, "steering_failed");
        }
    }

    private void Complete(string reason, string outcomeCode = "success")
    {
        if (finished || Abandon) { return; }
        FinalizeDoorClose("completion: " + reason);
        CleanupMovement();
        StatusText = reason ?? "";
        FailureReason = "";
        OutcomeCode = outcomeCode;
        finished = true;
        SetPhase(DivePhase.Completed, reason);
        // IsCompleted raises Lua/objective callbacks synchronously. Publish the
        // terminal phase first so the next order never observes ClearSubmarine.
        IsCompleted = true;
        LogStep(
            $"completed outcome={OutcomeCode} reason={StatusText} exitCrossed={ExitCrossed} " +
            $"cleared={ClearanceAchieved} doorCloseAttempted={DoorCloseAttempted} " +
            $"doorCloseSucceeded={DoorCloseSucceeded} {CharacterStateText()}");
    }

    private void Fail(string reason, string outcomeCode)
    {
        if (finished || Abandon) { return; }
        FinalizeDoorClose("failure: " + reason);
        CleanupMovement();
        FailureReason = reason ?? "dive failed";
        StatusText = "";
        OutcomeCode = string.IsNullOrEmpty(outcomeCode) ? "failure" : outcomeCode;
        SetPhase(DivePhase.Failed, reason);
        Abandon = true;
        LogFail(
            $"failed outcome={OutcomeCode} reason={FailureReason} exitCrossed={ExitCrossed} " +
            $"cleared={ClearanceAchieved} doorCloseAttempted={DoorCloseAttempted} " +
            $"doorCloseSucceeded={DoorCloseSucceeded} {CharacterStateText()}");
    }

    public void Cancel(string reason = "dive order canceled")
    {
        if (finished || Abandon) { return; }
        Fail(reason ?? "dive order canceled", "canceled");
    }

    private void FinalizeDoorClose(string reason)
    {
        if (doorFinalized) { return; }
        doorFinalized = true;

        bool attempted = false;
        bool allClosed = true;
        Door crossedDoor = ExitCrossed ? confirmedExitDoor ?? routeExitDoor : null;
        if (IsUsableDoor(crossedDoor))
        {
            attempted = true;
            allClosed &= CloseDoor(crossedDoor, "confirmed crossed boundary; " + reason);
        }

        foreach (Door openedDoor in doorsOpenedByDive.ToArray())
        {
            if (openedDoor == null || openedDoor == crossedDoor) { continue; }
            attempted = true;
            allClosed &= CloseDoor(openedDoor, "restore DIVE-opened route door; " + reason);
        }
        DoorCloseAttempted = attempted;
        DoorCloseSucceeded = attempted && allClosed;
    }

    private void CleanupMovement()
    {
        RemoveSubObjective(ref approachObjective);
        RemoveSubObjective(ref clearanceObjective);
        SteeringManager?.Reset();
        character?.AIController?.SteeringManager?.Reset();
    }

    private void SetPhase(DivePhase nextPhase, string reason)
    {
        if (phase == nextPhase && Phase == nextPhase.ToString()) { return; }
        DivePhase previous = phase;
        phase = nextPhase;
        Phase = nextPhase.ToString();
        heartbeatTimer = 0f;
        LogStep($"phase {previous} -> {nextPhase} reason={reason} {CharacterStateText()}");
    }

    public override void Reset()
    {
        FinalizeDoorClose("reset");
        CleanupMovement();
        base.Reset();

        sourceDoors.Clear();
        routeDoors.Clear();
        doorsOpenedByDive.Clear();
        sourceSubmarine = null;
        sourceHull = null;
        sourceExitHull = null;
        sourceExitGap = null;
        sourceExteriorWaypoint = null;
        selectedExitDoorItem = null;
        selectedExitDoor = null;
        activeDoorItem = null;
        activeDoor = null;
        routeExitDoor = null;
        routeExitDoorItem = null;
        confirmedExitDoor = null;
        confirmedExitDoorItem = null;
        routeBoundaryInsideNode = null;
        routeBoundaryOutsideNode = null;
        routeOutwardDirection = Vector2.Zero;
        hasRouteOutwardDirection = false;
        routeSnapshotSignature = "";
        clearanceTarget = null;
        clearanceReference = null;
        initialized = false;
        finished = false;
        approachCompleted = false;
        approachAbandoned = false;
        clearanceCompleted = false;
        clearanceAbandoned = false;
        manualClearance = false;
        doorFinalized = false;
        sourceExitElapsed = 0f;
        stableOutsideElapsed = 0f;
        clearanceElapsed = 0f;
        doorRequestTimer = 0f;
        doorReadyElapsed = 0f;
        doorInteractionTimer = 0f;
        doorForceTimer = 0f;
        heartbeatTimer = 0f;
        pendingManualReason = null;
        pendingClearanceReason = null;
        pendingSuccessReason = null;
        pendingFailureReason = null;
        pendingFailureCode = null;
        Phase = DivePhase.ResolveExit.ToString();
        phase = DivePhase.ResolveExit;
        OutcomeCode = "";
        StatusText = "";
        FailureReason = "";
        ExitCrossed = false;
        ClearanceAchieved = false;
        ExitDoor = null;
        DoorCloseAttempted = false;
        DoorCloseSucceeded = false;
        Abandon = false;
    }

    public override void OnAbandon()
    {
        FinalizeDoorClose("abandoned");
        CleanupMovement();
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        FinalizeDoorClose("completed callback");
        CleanupMovement();
        base.OnCompleted();
    }

    public override void OnDeselected()
    {
        SteeringManager?.Reset();
        character?.AIController?.SteeringManager?.Reset();
        base.OnDeselected();
    }

    private string CharacterStateText()
    {
        string botName = character == null ? "nil" : character.Name.ToString();
        return
            $"bot={botName} hull={character?.CurrentHull?.ToString() ?? "nil"} " +
            $"sub={character?.Submarine?.ToString() ?? "nil"} " +
            $"pos={VecText(character?.WorldPosition ?? Vector2.Zero)}";
    }

    private static string VecText(Vector2 value) => $"({value.X:0.0},{value.Y:0.0})";

    private static string ItemText(Item item)
    {
        return item == null
            ? "nil"
            : $"{item.Name} id={item.ID} pos={VecText(item.WorldPosition)}";
    }

    private static string HullText(Hull hull)
    {
        return hull == null ? "nil" : $"{hull} pos={VecText(hull.WorldPosition)}";
    }

    private static string GapText(Gap gap)
    {
        return gap == null ? "nil" : $"{gap} pos={VecText(gap.WorldPosition)}";
    }

    private static string WaypointText(WayPoint waypoint)
    {
        return waypoint == null ? "nil" : $"{waypoint} pos={VecText(waypoint.WorldPosition)}";
    }

    private static string SpatialText(ISpatialEntity entity)
    {
        return entity == null ? "nil" : $"{entity} pos={VecText(entity.WorldPosition)}";
    }

    private static void LogStep(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC DIVE/C#/STEP] " + message);
        }
    }

    private static void LogFail(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC DIVE/C#/FAIL] " + message);
        }
    }
}
