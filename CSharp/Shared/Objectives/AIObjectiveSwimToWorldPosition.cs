using Barotrauma;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Moves a humanoid bot to a fixed world position without allowing ordinary
/// submarine or wreck waypoints to pull the route back onto a hull.
/// </summary>
public sealed class AIObjectiveSwimToWorldPosition : AIObjective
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

        public override string ToString() => $"world swim target {VecText(WorldPosition)}";
    }

    private enum SwimPhase
    {
        Initialize,
        ExitHull,
        Direct,
        SubmarineDetour,
        LevelPath,
        Recovery,
        Completed,
        Failed
    }

    public const string ImplementationVersion = "swim-world-csharp-v2-scooters";

    public override Identifier Identifier { get; set; } = "swim to world position".ToIdentifier();
    public override bool AllowInAnySub => true;
    public override bool AllowOutsideSubmarine => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;

    public Vector2 TargetPosition { get; }
    public string Phase { get; private set; } = SwimPhase.Initialize.ToString();
    public string OutcomeCode { get; private set; } = "";
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";
    public string ObstacleKind { get; private set; } = "none";
    public float DistanceToTarget { get; private set; }
    public float NavigationElapsed { get; private set; }
    public float NavigationTimeoutSeconds { get; private set; }
    public int ReplanCount { get; private set; }
    public int ExitAttempts { get; private set; }

    private const float PriorityWhileActive = 120f;
    private const float CloseEnough = 50f;
    private const float ObstacleRefreshInterval = 0.10f;
    private const float DirectClearDuration = 0.50f;
    private const float StallWindow = 3f;
    private const float MinimumMovementPerStallWindow = 50f;
    private const float RecoveryDuration = 1.25f;
    private const float TangentProbeDistance = 450f;
    private const float TangentProbeSurfaceOffset = 40f;
    private const float ScooterUseDistance = 500f;
    private const float ScooterCheckInterval = 0.5f;
    private const int MaximumReplans = 3;
    private const int MaximumExitAttempts = 3;

    private readonly WorldPositionTarget target;
    private SwimPhase phase = SwimPhase.Initialize;
    private AIObjectiveDive exitObjective;
    private AIObjectiveGoTo levelPathObjective;
    private Body obstacleBody;
    private Body detourBody;
    private Vector2 obstacleNormal;
    private Vector2 obstacleHitWorldPosition;
    private Vector2 stallReferencePosition;
    private int detourTangentSign;

    private bool initialized;
    private bool finished;
    private bool cleaningUp;
    private bool exitCompleted;
    private bool exitAbandoned;
    private bool levelPathCompleted;
    private bool levelPathAbandoned;
    private bool useScooter;

    private float obstacleRefreshTimer;
    private float clearLineElapsed;
    private float stallElapsed;
    private float recoveryElapsed;
    private float heartbeatElapsed;
    private float scooterCheckTimer;

    private Item activeScooter;

    private string pendingExitReason;
    private string pendingNavigationReason;
    private string pendingSuccessReason;
    private string pendingFailureReason;
    private string pendingFailureCode;

    public AIObjectiveSwimToWorldPosition(
        Character character,
        AIObjectiveManager manager,
        Vector2 targetWorldPosition,
        float priorityModifier = 1f)
        : base(character, manager, priorityModifier)
    {
        TargetPosition = targetWorldPosition;
        target = new WorldPositionTarget(targetWorldPosition);
        DistanceToTarget = character == null
            ? float.PositiveInfinity
            : Vector2.Distance(character.WorldPosition, TargetPosition);
        LogStep(
            $"created version={ImplementationVersion} target={VecText(TargetPosition)} " +
            $"distance={DistanceToTarget:0.0} {CharacterStateText()}");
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
            InitializeObjective();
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

        if (!string.IsNullOrEmpty(pendingExitReason))
        {
            string reason = pendingExitReason;
            pendingExitReason = null;
            BeginExit(reason);
            return;
        }

        if (!string.IsNullOrEmpty(pendingNavigationReason))
        {
            string reason = pendingNavigationReason;
            pendingNavigationReason = null;
            BeginNavigation(reason);
            return;
        }

        switch (phase)
        {
            case SwimPhase.ExitHull:
                QueueExitObjective();
                break;
            case SwimPhase.Direct:
                SteerDirect(deltaTime);
                break;
            case SwimPhase.SubmarineDetour:
                SteerAroundObstacle(deltaTime, recovering: false);
                break;
            case SwimPhase.LevelPath:
                QueueLevelPathObjective();
                break;
            case SwimPhase.Recovery:
                SteerAroundObstacle(deltaTime, recovering: true);
                break;
        }
    }

    private void InitializeObjective()
    {
        initialized = true;
        if (character == null || objectiveManager == null || character.AIController == null)
        {
            Fail("swim objective manager is unavailable", "unavailable");
            return;
        }
        if (!IsFinite(TargetPosition))
        {
            Fail("world swim target is invalid", "invalid_target");
            return;
        }
        if (character.AnimController == null || !character.AnimController.InWater)
        {
            Fail("character is not in water", "not_in_water");
            return;
        }

        DistanceToTarget = Vector2.Distance(character.WorldPosition, TargetPosition);
        if (DistanceToTarget <= CloseEnough)
        {
            Complete("already at world swim target", "already_there");
            return;
        }

        if (character.CurrentHull != null)
        {
            BeginExit("world swim target requires leaving the current hull");
        }
        else
        {
            BeginNavigation("started outside");
        }
    }

    private void TickPersistentState(float deltaTime)
    {
        switch (phase)
        {
            case SwimPhase.ExitHull:
                TickExit();
                return;
            case SwimPhase.Direct:
            case SwimPhase.SubmarineDetour:
            case SwimPhase.LevelPath:
            case SwimPhase.Recovery:
                TickNavigation(deltaTime);
                return;
        }
    }

    private void BeginExit(string reason)
    {
        if (ExitAttempts >= MaximumExitAttempts)
        {
            ScheduleFailure(
                $"entered a hull too many times while swimming ({ExitAttempts})",
                "reentered_hull");
            return;
        }

        RemoveLevelPathObjective();
        StopUsingScooter(stow: true, "begin exit");
        ClearSteeringPath("begin exit");
        ExitAttempts++;
        exitCompleted = false;
        exitAbandoned = false;
        SetPhase(SwimPhase.ExitHull, $"{reason}; attempt={ExitAttempts}");
        QueueExitObjective();
    }

    private void QueueExitObjective()
    {
        if (exitObjective != null) { return; }
        if (character.CurrentHull == null)
        {
            ScheduleNavigation("hull cleared before exit objective was queued");
            return;
        }

        bool added = TryAddSubObjective(ref exitObjective,
            () => new AIObjectiveDive(character, objectiveManager, 1f)
            {
                BasePriority = PriorityWhileActive,
                ForceHighestPriority = true
            },
            onCompleted: () =>
            {
                if (cleaningUp) { return; }
                exitCompleted = true;
                LogStep(
                    $"exit objective completed outcome={exitObjective?.OutcomeCode ?? ""} " +
                    $"{CharacterStateText()}");
            },
            onAbandon: () =>
            {
                if (cleaningUp) { return; }
                exitAbandoned = true;
                LogFail(
                    $"exit objective abandoned outcome={exitObjective?.OutcomeCode ?? ""} " +
                    $"failure={exitObjective?.FailureReason ?? ""} {CharacterStateText()}");
            });

        if (!added)
        {
            ScheduleFailure("could not queue source-hull exit objective", "exit_unavailable");
        }
    }

    private void TickExit()
    {
        if (exitCompleted)
        {
            string outcome = exitObjective?.OutcomeCode ?? "success";
            exitCompleted = false;
            RemoveSubObjective(ref exitObjective);
            if (character.CurrentHull == null)
            {
                ScheduleNavigation($"source-hull exit completed outcome={outcome}");
            }
            else
            {
                ScheduleFailure(
                    $"source-hull exit completed while still in {character.CurrentHull}",
                    "exit_incomplete");
            }
            return;
        }

        if (exitAbandoned)
        {
            string outcome = exitObjective?.OutcomeCode ?? "exit_abandoned";
            string failure = exitObjective?.FailureReason ?? "source-hull exit was abandoned";
            exitAbandoned = false;
            RemoveSubObjective(ref exitObjective);
            ScheduleFailure(failure, string.IsNullOrEmpty(outcome) ? "exit_abandoned" : outcome);
        }
    }

    private void ScheduleNavigation(string reason)
    {
        if (!string.IsNullOrEmpty(pendingNavigationReason)) { return; }
        RemoveSubObjective(ref exitObjective);
        pendingNavigationReason = reason;
    }

    private void BeginNavigation(string reason)
    {
        ClearSteeringPath("navigation handoff");
        NavigationElapsed = 0f;
        DistanceToTarget = Vector2.Distance(character.WorldPosition, TargetPosition);
        NavigationTimeoutSeconds = MathHelper.Clamp(DistanceToTarget / 80f + 20f, 30f, 180f);
        stallReferencePosition = character.WorldPosition;
        stallElapsed = 0f;
        recoveryElapsed = 0f;
        clearLineElapsed = 0f;
        obstacleRefreshTimer = 0f;
        heartbeatElapsed = 0f;
        detourBody = null;
        detourTangentSign = 0;
        RefreshObstacle(force: true);
        SelectPhaseForCurrentObstacle(reason);
        LogStep(
            $"navigation initialized reason={reason} distance={DistanceToTarget:0.0} " +
            $"timeout={NavigationTimeoutSeconds:0.0}s obstacle={ObstacleText()}");
    }

    private void TickNavigation(float deltaTime)
    {
        NavigationElapsed += deltaTime;
        DistanceToTarget = Vector2.Distance(character.WorldPosition, TargetPosition);
        if (DistanceToTarget <= CloseEnough)
        {
            ScheduleSuccess(
                $"arrived within {DistanceToTarget:0.0} units at {NavigationElapsed:0.0}s");
            return;
        }
        if (NavigationElapsed >= NavigationTimeoutSeconds)
        {
            ScheduleFailure(
                $"world swim timeout {NavigationElapsed:0.0}s distance={DistanceToTarget:0.0}",
                "navigation_timeout");
            return;
        }
        if (character.CurrentHull != null)
        {
            ScheduleExit($"entered hull {character.CurrentHull} during exterior navigation");
            return;
        }

        obstacleRefreshTimer -= deltaTime;
        if (obstacleRefreshTimer <= 0f)
        {
            RefreshObstacle(force: true);
            obstacleRefreshTimer = ObstacleRefreshInterval;
        }

        switch (phase)
        {
            case SwimPhase.Direct:
                if (obstacleBody != null)
                {
                    SelectPhaseForCurrentObstacle("direct route became blocked");
                }
                break;
            case SwimPhase.SubmarineDetour:
                TickDetour(deltaTime);
                break;
            case SwimPhase.LevelPath:
                TickLevelPath(deltaTime);
                break;
            case SwimPhase.Recovery:
                TickRecovery(deltaTime);
                break;
        }

        TickStallRecovery(deltaTime);
        heartbeatElapsed += deltaTime;
        if (heartbeatElapsed >= 2f)
        {
            heartbeatElapsed = 0f;
            LogStep(
                $"heartbeat phase={Phase} elapsed={NavigationElapsed:0.0}s " +
                $"distance={DistanceToTarget:0.0} replans={ReplanCount} " +
                $"scooter={useScooter} scooterItem={ItemText(activeScooter)} " +
                $"obstacle={ObstacleText()} {PathText()} {CharacterStateText()}");
        }
    }

    private void ScheduleExit(string reason)
    {
        if (!string.IsNullOrEmpty(pendingExitReason)) { return; }
        RemoveLevelPathObjective();
        pendingExitReason = reason;
    }

    private void SelectPhaseForCurrentObstacle(string reason)
    {
        if (obstacleBody == null)
        {
            RemoveLevelPathObjective();
            detourBody = null;
            detourTangentSign = 0;
            clearLineElapsed = 0f;
            SetPhase(SwimPhase.Direct, reason + "; line clear");
            return;
        }

        if (IsOrdinarySubmarineOrWreck(obstacleBody))
        {
            RemoveLevelPathObjective();
            BeginSubmarineDetour(reason);
        }
        else
        {
            detourBody = null;
            detourTangentSign = 0;
            clearLineElapsed = 0f;
            SetPhase(SwimPhase.LevelPath, reason + "; blocker=" + ObstacleKind);
        }
    }

    private void BeginSubmarineDetour(string reason)
    {
        if (obstacleBody == null)
        {
            SetPhase(SwimPhase.Direct, reason + "; blocker disappeared");
            return;
        }

        if (detourBody != obstacleBody || detourTangentSign == 0)
        {
            detourBody = obstacleBody;
            detourTangentSign = ChooseTangentSign(obstacleNormal);
        }
        clearLineElapsed = 0f;
        SetPhase(
            SwimPhase.SubmarineDetour,
            $"{reason}; blocker={ObstacleKind} tangentSign={detourTangentSign}");
    }

    private void TickDetour(float deltaTime)
    {
        if (obstacleBody == null)
        {
            clearLineElapsed += deltaTime;
            if (clearLineElapsed >= DirectClearDuration)
            {
                SelectPhaseForCurrentObstacle("detour obtained stable direct line");
            }
            return;
        }

        clearLineElapsed = 0f;
        if (!IsOrdinarySubmarineOrWreck(obstacleBody))
        {
            SelectPhaseForCurrentObstacle("detour blocker changed category");
            return;
        }
        if (detourBody != obstacleBody)
        {
            detourBody = obstacleBody;
            detourTangentSign = ChooseTangentSign(obstacleNormal);
            LogStep(
                $"detour changed blocker kind={ObstacleKind} tangentSign={detourTangentSign} " +
                $"hit={VecText(obstacleHitWorldPosition)}");
        }
    }

    private void TickLevelPath(float deltaTime)
    {
        if (levelPathCompleted)
        {
            levelPathCompleted = false;
            RemoveLevelPathObjective();
            SelectPhaseForCurrentObstacle("level path objective completed");
            return;
        }
        if (levelPathAbandoned)
        {
            levelPathAbandoned = false;
            EnterRecovery("level path objective abandoned");
            return;
        }
        if (PathUsesForbiddenSubmarineWaypoints(out string pathDetail))
        {
            LogFail("rejecting unsafe exterior path: " + pathDetail);
            RemoveLevelPathObjective();
            if (obstacleBody != null)
            {
                BeginSubmarineDetour("level path selected submarine-attached waypoint");
            }
            else
            {
                EnterRecovery("level path selected submarine-attached waypoint");
            }
            return;
        }
        if (obstacleBody == null)
        {
            clearLineElapsed += deltaTime;
            if (clearLineElapsed >= DirectClearDuration)
            {
                RemoveLevelPathObjective();
                SelectPhaseForCurrentObstacle("level path obtained stable direct line");
            }
            return;
        }

        clearLineElapsed = 0f;
        if (IsOrdinarySubmarineOrWreck(obstacleBody))
        {
            RemoveLevelPathObjective();
            BeginSubmarineDetour("level path encountered submarine or wreck");
        }
    }

    private void QueueLevelPathObjective()
    {
        if (levelPathObjective != null) { return; }

        bool added = TryAddSubObjective(ref levelPathObjective,
            () => new AIObjectiveGoTo(target, character, objectiveManager, repeat: true)
            {
                BasePriority = PriorityWhileActive,
                CloseEnough = CloseEnough,
                CloseEnoughMultiplier = 1f,
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                ExtraDistanceOutsideSub = 0f,
                ExtraDistanceWhileSwimming = 0f,
                UseDistanceRelativeToAimSourcePos = false,
                UsePathingOutside = true,
                ForceHighestPriority = true,
                SpeakIfFails = false
            },
            onCompleted: () =>
            {
                if (cleaningUp) { return; }
                levelPathCompleted = true;
                LogStep("level path objective completed");
            },
            onAbandon: () =>
            {
                if (cleaningUp) { return; }
                levelPathAbandoned = true;
                LogFail("level path objective abandoned");
            });

        if (added)
        {
            LogStep(
                $"level path queued obstacle={ObstacleText()} target={VecText(TargetPosition)}");
        }
        else
        {
            EnterRecovery("could not queue level path objective");
        }
    }

    private bool PathUsesForbiddenSubmarineWaypoints(out string detail)
    {
        detail = "none";
        HumanAIController human = character?.AIController as HumanAIController;
        SteeringPath path = human?.PathSteering?.CurrentPath;
        if (path?.Nodes == null) { return false; }

        int index = 0;
        foreach (WayPoint waypoint in path.Nodes)
        {
            Submarine sub = waypoint?.Submarine;
            if (sub != null && !(sub.Info?.IsRuin ?? false))
            {
                detail =
                    $"node={index} waypoint={waypoint} sub={sub} " +
                    $"wreck={sub.Info?.IsWreck ?? false}";
                return true;
            }
            index++;
        }
        return false;
    }

    private void TickRecovery(float deltaTime)
    {
        recoveryElapsed += deltaTime;
        if (recoveryElapsed < RecoveryDuration) { return; }
        recoveryElapsed = 0f;
        SelectPhaseForCurrentObstacle("recovery steering window completed");
    }

    private void TickStallRecovery(float deltaTime)
    {
        stallElapsed += deltaTime;
        if (stallElapsed < StallWindow) { return; }

        float displacement = Vector2.Distance(character.WorldPosition, stallReferencePosition);
        stallReferencePosition = character.WorldPosition;
        stallElapsed = 0f;
        if (displacement >= MinimumMovementPerStallWindow) { return; }
        EnterRecovery(
            $"movement stalled displacement={displacement:0.0} over {StallWindow:0.0}s");
    }

    private void EnterRecovery(string reason)
    {
        RemoveLevelPathObjective();
        ReplanCount++;
        if (ReplanCount > MaximumReplans)
        {
            ScheduleFailure(
                $"navigation remained stalled after {MaximumReplans} recoveries; {reason}",
                "navigation_stalled");
            return;
        }

        detourTangentSign = detourTangentSign == 0
            ? ChooseTangentSign(obstacleNormal)
            : -detourTangentSign;
        detourBody = obstacleBody;
        recoveryElapsed = 0f;
        stallElapsed = 0f;
        stallReferencePosition = character.WorldPosition;
        ClearSteeringPath("recovery");
        SetPhase(
            SwimPhase.Recovery,
            $"{reason}; replan={ReplanCount} tangentSign={detourTangentSign}");
    }

    private void SteerDirect(float deltaTime)
    {
        Vector2 desired = TargetPosition - character.WorldPosition;
        if (!TryNormalize(ref desired)) { return; }
        ApplyManualSteering(desired, deltaTime, avoidWeight: 8f);
    }

    private void SteerAroundObstacle(float deltaTime, bool recovering)
    {
        Vector2 desired = TargetPosition - character.WorldPosition;
        if (!TryNormalize(ref desired)) { return; }

        Vector2 normal = obstacleNormal;
        if (!TryNormalize(ref normal))
        {
            Vector2 fallbackTangent = new(-desired.Y, desired.X);
            if (detourTangentSign == 0) { detourTangentSign = 1; }
            Vector2 fallback = desired * 0.35f + fallbackTangent * detourTangentSign;
            TryNormalize(ref fallback);
            ApplyManualSteering(fallback, deltaTime, avoidWeight: 4f);
            return;
        }

        // The ray normal should face away from the blocker. Correct it if a
        // fixture reports the opposite orientation.
        if (Vector2.Dot(normal, desired) > 0f) { normal = -normal; }
        if (detourTangentSign == 0)
        {
            detourTangentSign = ChooseTangentSign(normal);
        }

        Vector2 tangent = new(-normal.Y, normal.X);
        tangent *= detourTangentSign;
        float outwardWeight = recovering ? 0.90f : 0.55f;
        float tangentWeight = recovering ? 1.10f : 1.00f;
        Vector2 steering =
            desired * 0.35f +
            tangent * tangentWeight +
            normal * outwardWeight;
        if (!TryNormalize(ref steering)) { steering = tangent; }
        ApplyManualSteering(steering, deltaTime, avoidWeight: recovering ? 2f : 3f);
    }

    private void ApplyManualSteering(Vector2 direction, float deltaTime, float avoidWeight)
    {
        if (!TryNormalize(ref direction)) { return; }
        try
        {
            UpdateScooterSelection(deltaTime);
            if (useScooter && activeScooter != null && character.HasEquippedItem(activeScooter))
            {
                ApplyScooterSteering(direction);
                return;
            }

            Vector2 cursorPosition = character.Submarine == null
                ? TargetPosition
                : TargetPosition - character.Submarine.Position;
            character.CursorPosition = cursorPosition;
            character.ReleaseSecondaryItem();
            character.AIController.SteeringManager.Reset();
            character.AIController.SteeringManager.SteeringManual(deltaTime, direction * 10f);
            if (character.AnimController?.InWater == true)
            {
                character.AIController.SteeringManager.SteeringAvoid(
                    deltaTime,
                    lookAheadDistance: 5f,
                    weight: avoidWeight);
            }
        }
        catch (Exception ex)
        {
            ScheduleFailure("manual world swim steering failed: " + ex.Message, "steering_failed");
        }
    }

    private void UpdateScooterSelection(float deltaTime)
    {
        if (character?.AnimController?.InWater != true)
        {
            StopUsingScooter(stow: true, "left water");
            scooterCheckTimer = 0f;
            return;
        }

        scooterCheckTimer -= Math.Max(deltaTime, 0f);
        if (scooterCheckTimer > 0f) { return; }
        scooterCheckTimer = ScooterCheckInterval * Rand.Range(0.9f, 1.1f);

        bool previousUseScooter = useScooter;
        Item previousScooter = activeScooter;
        useScooter = false;
        activeScooter = null;
        bool shouldUseScooter = DistanceToTarget > ScooterUseDistance;
        Item scooter = null;

        if (HumanAIController.HasItem(
                character,
                Tags.Scooter,
                out IEnumerable<Item> equippedScooters,
                recursive: false,
                requireEquipped: true))
        {
            scooter = equippedScooters.FirstOrDefault();
        }
        else if (shouldUseScooter)
        {
            bool hasHandsFull = character.HasHandsFull(
                out (Item leftHandItem, Item rightHandItem) handItems);
            if (hasHandsFull)
            {
                hasHandsFull =
                    !character.TryPutItemInAnySlot(handItems.leftHandItem) &&
                    !character.TryPutItemInAnySlot(handItems.rightHandItem) &&
                    !character.TryPutItemInBag(handItems.leftHandItem) &&
                    !character.TryPutItemInBag(handItems.rightHandItem);
            }

            if (!hasHandsFull)
            {
                bool hasBattery = false;
                if (HumanAIController.HasItem(
                        character,
                        Tags.Scooter,
                        out IEnumerable<Item> scootersWithBattery,
                        containedTag: Tags.MobileBattery,
                        conditionPercentage: 1,
                        requireEquipped: false))
                {
                    scooter = scootersWithBattery.FirstOrDefault();
                    hasBattery = true;
                }
                else if (HumanAIController.HasItem(
                             character,
                             Tags.Scooter,
                             out IEnumerable<Item> scootersWithoutBattery,
                             requireEquipped: false))
                {
                    scooter = scootersWithoutBattery.FirstOrDefault();
                    hasBattery = HumanAIController.HasItem(
                        character,
                        Tags.MobileBattery,
                        out _,
                        requireEquipped: false,
                        conditionPercentage: 1,
                        recursive: false);
                }

                if (scooter != null && hasBattery)
                {
                    HumanAIController.TakeItem(
                        scooter,
                        character.Inventory,
                        equip: true,
                        dropOtherIfCannotMove: false,
                        allowSwapping: true,
                        storeUnequipped: false);
                }
            }
        }

        if (scooter != null && character.HasEquippedItem(scooter))
        {
            activeScooter = scooter;
            if (shouldUseScooter)
            {
                useScooter = true;
                if (!scooter.ContainedItems.Any(item => item.Condition > 0f))
                {
                    useScooter = TryReplaceScooterBattery(scooter);
                }
            }

            if (!useScooter)
            {
                character.TryPutItemInAnySlot(scooter);
                activeScooter = null;
            }
        }

        if (previousUseScooter != useScooter || previousScooter != activeScooter)
        {
            LogStep(
                $"scooter state use={useScooter} shouldUse={shouldUseScooter} " +
                $"previous={ItemText(previousScooter)} current={ItemText(activeScooter)} " +
                $"distance={DistanceToTarget:0.0}");
        }
    }

    private bool TryReplaceScooterBattery(Item scooter)
    {
        if (scooter == null) { return false; }
        if (!HumanAIController.HasItem(
                character,
                Tags.MobileBattery,
                out IEnumerable<Item> batteries,
                conditionPercentage: 1,
                recursive: false))
        {
            return false;
        }

        foreach (Item emptyBattery in scooter.ContainedItems.ToList())
        {
            character.Inventory.TryPutItem(emptyBattery, character, CharacterInventory.AnySlot);
        }
        Item replacement = batteries.OrderByDescending(item => item.Condition).FirstOrDefault();
        return replacement != null && scooter.Combine(replacement, character);
    }

    private void ApplyScooterSteering(Vector2 direction)
    {
        if (!TryNormalize(ref direction)) { return; }
        Vector2 targetWorldPosition = character.WorldPosition + direction * 1000f;
        character.AIController.SteeringManager.Reset();
        character.ReleaseSecondaryItem();
        character.CursorPosition = character.Submarine == null
            ? targetWorldPosition
            : targetWorldPosition - character.Submarine.Position;
        character.AIController.SteeringManager.SteeringManual(1f, direction);
        character.SetInput(InputType.Aim, false, true);
        character.SetInput(InputType.Shoot, false, true);
    }

    private void StopUsingScooter(bool stow, string reason)
    {
        bool wasUsingScooter = useScooter;
        Item scooter = activeScooter;
        if (scooter == null && character != null &&
            HumanAIController.HasItem(
                character,
                Tags.Scooter,
                out IEnumerable<Item> equippedScooters,
                recursive: false,
                requireEquipped: true))
        {
            scooter = equippedScooters.FirstOrDefault();
        }

        useScooter = false;
        activeScooter = null;
        character?.ReleaseSecondaryItem();
        if (stow && scooter != null && character?.HasEquippedItem(scooter) == true)
        {
            character.TryPutItemInAnySlot(scooter);
        }
        if (wasUsingScooter || scooter != null)
        {
            LogStep(
                $"scooter stopped reason={reason} stow={stow} item={ItemText(scooter)}");
        }
    }

    private void RefreshObstacle(bool force)
    {
        if (!force && obstacleRefreshTimer > 0f) { return; }

        Body previousBody = obstacleBody;
        string previousKind = ObstacleKind;
        try
        {
            obstacleBody = Submarine.PickBody(
                character.SimPosition,
                target.SimPosition,
                ignoredBodies: null,
                collisionCategory: Physics.CollisionWall | Physics.CollisionLevel,
                ignoreSensors: true,
                allowInsideFixture: false);

            if (obstacleBody == null)
            {
                obstacleNormal = Vector2.Zero;
                obstacleHitWorldPosition = Vector2.Zero;
                ObstacleKind = "none";
            }
            else
            {
                obstacleNormal = Submarine.LastPickedNormal;
                obstacleHitWorldPosition = ConvertUnits.ToDisplayUnits(Submarine.LastPickedPosition);
                ObstacleKind = ClassifyObstacle(obstacleBody);
            }
        }
        catch (Exception ex)
        {
            obstacleBody = null;
            obstacleNormal = Vector2.Zero;
            obstacleHitWorldPosition = Vector2.Zero;
            ObstacleKind = "raycast-error";
            LogFail("obstacle raycast failed: " + ex.Message);
        }

        if (previousBody != obstacleBody || previousKind != ObstacleKind)
        {
            LogStep(
                $"obstacle changed previous={previousKind} current={ObstacleText()}");
        }
    }

    private int ChooseTangentSign(Vector2 normal)
    {
        Vector2 desired = TargetPosition - character.WorldPosition;
        if (!TryNormalize(ref desired)) { return 1; }
        if (!TryNormalize(ref normal))
        {
            return character.ID % 2 == 0 ? 1 : -1;
        }
        if (Vector2.Dot(normal, desired) > 0f) { normal = -normal; }

        Vector2 positiveTangent = new(-normal.Y, normal.X);
        Vector2 negativeTangent = -positiveTangent;
        float positiveScore = ScoreTangentProbe(positiveTangent, normal, desired);
        float negativeScore = ScoreTangentProbe(negativeTangent, normal, desired);
        int selected = Math.Abs(positiveScore - negativeScore) < 0.01f
            ? (character.ID % 2 == 0 ? 1 : -1)
            : (positiveScore > negativeScore ? 1 : -1);
        LogStep(
            $"tangent selected sign={selected} positiveScore={positiveScore:0.0} " +
            $"negativeScore={negativeScore:0.0} normal={VecText(normal)}");
        return selected;
    }

    private float ScoreTangentProbe(Vector2 tangent, Vector2 normal, Vector2 desired)
    {
        Vector2 candidate = tangent * 0.90f + normal * 0.55f + desired * 0.15f;
        if (!TryNormalize(ref candidate)) { return float.NegativeInfinity; }

        float score = Vector2.Dot(candidate, desired) * 100f;
        Vector2 start = character.SimPosition + ConvertUnits.ToSimUnits(normal * TangentProbeSurfaceOffset);
        Vector2 end = start + ConvertUnits.ToSimUnits(candidate * TangentProbeDistance);
        try
        {
            Body probeBody = Submarine.PickBody(
                start,
                end,
                ignoredBodies: null,
                collisionCategory: Physics.CollisionWall | Physics.CollisionLevel,
                ignoreSensors: true,
                allowInsideFixture: false);
            score += probeBody == null ? 1000f : Submarine.LastPickedFraction * 500f;
        }
        catch
        {
            score -= 1000f;
        }
        return score;
    }

    private bool IsOrdinarySubmarineOrWreck(Body body)
    {
        Submarine sub = GetObstacleSubmarine(body);
        return sub != null && !(sub.Info?.IsRuin ?? false);
    }

    private static string ClassifyObstacle(Body body)
    {
        if (body == null) { return "none"; }
        Submarine sub = GetObstacleSubmarine(body);
        if (sub != null)
        {
            if (sub.Info?.IsRuin ?? false) { return "ruin"; }
            if (sub.Info?.IsWreck ?? false) { return "wreck"; }
            return "submarine";
        }
        return body.FixtureList != null &&
               body.FixtureList.Count > 0 &&
               body.FixtureList[0].CollisionCategories.HasFlag(Physics.CollisionLevel)
            ? "level"
            : "world-wall";
    }

    private static Submarine GetObstacleSubmarine(Body body)
    {
        if (body?.UserData is Submarine submarine) { return submarine; }
        if (body?.UserData is SubmarineBody submarineBody) { return submarineBody.Submarine; }
        if (body?.UserData is Structure structure) { return structure.Submarine; }
        if (body?.UserData is Item item) { return item.Submarine; }
        return null;
    }

    private void RemoveLevelPathObjective()
    {
        if (levelPathObjective == null) { return; }
        RemoveSubObjective(ref levelPathObjective);
        levelPathCompleted = false;
        levelPathAbandoned = false;
        ClearSteeringPath("level path objective removed");
    }

    private void ClearSteeringPath(string reason)
    {
        try
        {
            character?.AIController?.SelectTarget(null);
            HumanAIController human = character?.AIController as HumanAIController;
            human?.PathSteering?.ResetPath();
            character?.AIController?.SteeringManager?.Reset();
            LogStep("steering path cleared reason=" + reason);
        }
        catch (Exception ex)
        {
            LogFail($"steering path cleanup failed reason={reason} error={ex.Message}");
        }
    }

    private void ScheduleSuccess(string reason)
    {
        if (!string.IsNullOrEmpty(pendingSuccessReason)) { return; }
        RemoveLevelPathObjective();
        pendingSuccessReason = reason;
    }

    private void ScheduleFailure(string reason, string outcomeCode)
    {
        if (!string.IsNullOrEmpty(pendingFailureReason)) { return; }
        RemoveLevelPathObjective();
        pendingFailureReason = reason;
        pendingFailureCode = outcomeCode;
    }

    private void Complete(string reason, string outcomeCode = "success")
    {
        if (finished || Abandon) { return; }
        CleanupMovement("completion");
        StatusText = reason ?? "";
        FailureReason = "";
        OutcomeCode = string.IsNullOrEmpty(outcomeCode) ? "success" : outcomeCode;
        finished = true;
        IsCompleted = true;
        SetPhase(SwimPhase.Completed, reason);
        LogStep(
            $"completed outcome={OutcomeCode} reason={StatusText} target={VecText(TargetPosition)} " +
            $"distance={DistanceToTarget:0.0} elapsed={NavigationElapsed:0.0}s " +
            $"replans={ReplanCount} exits={ExitAttempts} {CharacterStateText()}");
    }

    private void Fail(string reason, string outcomeCode)
    {
        if (finished || Abandon) { return; }
        CleanupMovement("failure");
        FailureReason = reason ?? "world swim failed";
        StatusText = "";
        OutcomeCode = string.IsNullOrEmpty(outcomeCode) ? "failure" : outcomeCode;
        SetPhase(SwimPhase.Failed, reason);
        Abandon = true;
        LogFail(
            $"failed outcome={OutcomeCode} reason={FailureReason} target={VecText(TargetPosition)} " +
            $"distance={DistanceToTarget:0.0} elapsed={NavigationElapsed:0.0}s " +
            $"replans={ReplanCount} exits={ExitAttempts} obstacle={ObstacleText()} " +
            $"{CharacterStateText()}");
    }

    public void Cancel(string reason = "world swim order canceled")
    {
        if (finished || Abandon) { return; }
        Fail(reason ?? "world swim order canceled", "canceled");
    }

    private void CleanupMovement(string reason)
    {
        if (cleaningUp) { return; }
        cleaningUp = true;
        try
        {
            StopUsingScooter(stow: true, reason);
            if (exitObjective != null && !exitObjective.IsCompleted && !exitObjective.Abandon)
            {
                exitObjective.Cancel("parent world swim objective ended");
            }
            RemoveSubObjective(ref exitObjective);
            RemoveSubObjective(ref levelPathObjective);
            ClearSteeringPath(reason);
        }
        finally
        {
            cleaningUp = false;
        }
    }

    private void SetPhase(SwimPhase nextPhase, string reason)
    {
        if (phase == nextPhase && Phase == nextPhase.ToString()) { return; }
        SwimPhase previous = phase;
        phase = nextPhase;
        Phase = nextPhase.ToString();
        heartbeatElapsed = 0f;
        LogStep(
            $"phase {previous} -> {nextPhase} reason={reason} distance={DistanceToTarget:0.0} " +
            $"obstacle={ObstacleText()} {CharacterStateText()}");
    }

    public override void Reset()
    {
        CleanupMovement("reset");
        base.Reset();

        phase = SwimPhase.Initialize;
        initialized = false;
        finished = false;
        cleaningUp = false;
        exitCompleted = false;
        exitAbandoned = false;
        levelPathCompleted = false;
        levelPathAbandoned = false;
        useScooter = false;
        obstacleBody = null;
        detourBody = null;
        obstacleNormal = Vector2.Zero;
        obstacleHitWorldPosition = Vector2.Zero;
        stallReferencePosition = Vector2.Zero;
        detourTangentSign = 0;
        obstacleRefreshTimer = 0f;
        clearLineElapsed = 0f;
        stallElapsed = 0f;
        recoveryElapsed = 0f;
        heartbeatElapsed = 0f;
        scooterCheckTimer = 0f;
        activeScooter = null;
        pendingExitReason = null;
        pendingNavigationReason = null;
        pendingSuccessReason = null;
        pendingFailureReason = null;
        pendingFailureCode = null;
        Phase = SwimPhase.Initialize.ToString();
        OutcomeCode = "";
        StatusText = "";
        FailureReason = "";
        ObstacleKind = "none";
        DistanceToTarget = character == null
            ? float.PositiveInfinity
            : Vector2.Distance(character.WorldPosition, TargetPosition);
        NavigationElapsed = 0f;
        NavigationTimeoutSeconds = 0f;
        ReplanCount = 0;
        ExitAttempts = 0;
        IsCompleted = false;
        Abandon = false;
    }

    public override void OnAbandon()
    {
        CleanupMovement("abandoned");
        base.OnAbandon();
    }

    public override void OnCompleted()
    {
        CleanupMovement("completed callback");
        base.OnCompleted();
    }

    public override void OnDeselected()
    {
        character?.ReleaseSecondaryItem();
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

    private string ObstacleText()
    {
        if (obstacleBody == null) { return ObstacleKind; }
        Submarine sub = GetObstacleSubmarine(obstacleBody);
        return
            $"{ObstacleKind} entity={sub?.ToString() ?? obstacleBody.UserData?.ToString() ?? "unknown"} " +
            $"hit={VecText(obstacleHitWorldPosition)} normal={VecText(obstacleNormal)}";
    }

    private string PathText()
    {
        HumanAIController human = character?.AIController as HumanAIController;
        SteeringPath path = human?.PathSteering?.CurrentPath;
        if (path == null) { return "path=nil"; }
        return
            $"pathNodes={path.Nodes?.Count ?? 0} pathDirty={human.PathSteering.IsPathDirty} " +
            $"pathUnreachable={path.Unreachable} pathFinished={path.Finished}";
    }

    private static bool IsFinite(Vector2 value) =>
        !float.IsNaN(value.X) && !float.IsInfinity(value.X) &&
        !float.IsNaN(value.Y) && !float.IsInfinity(value.Y);

    private static bool TryNormalize(ref Vector2 value)
    {
        if (!IsFinite(value) || value.LengthSquared() < 0.0001f)
        {
            value = Vector2.Zero;
            return false;
        }
        value.Normalize();
        return true;
    }

    private static string VecText(Vector2 value) => $"({value.X:0.0},{value.Y:0.0})";

    private static string ItemText(Item item)
    {
        return item == null
            ? "nil"
            : $"{item.Name} id={item.ID} condition={item.Condition:0.0}";
    }

    private static void LogStep(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC SWIM/C#/STEP] " + message);
        }
    }

    private static void LogFail(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC SWIM/C#/FAIL] " + message);
        }
    }
}
