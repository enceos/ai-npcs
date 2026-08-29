using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

public class AIObjectiveGatherNearby : AIObjective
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

    public override Identifier Identifier { get; set; } = "gather".ToIdentifier();

    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;
    public override bool AllowOutsideSubmarine => true;

    private AIObjectiveGoTo gatherPerchObjective;
    private WorldPositionTarget gatherPerchTarget;
    private AIObjectiveGoTo currentEscapeObjective;
    private WorldPositionTarget currentEscapeTarget;
    private AIObjectiveGoTo shardApproachObjective;
    private WorldPositionTarget shardApproachTarget;
    private Item targetItem;
    private Item shardWeapon;
    private LevelObject targetCrystalShard;
    private Item perchItem;
    private bool perchValid;
    private Vector2 perchPosition;
    private Vector2 perchNormal;
    private string perchInfo;
    private float useTimer;
    private float bestPerchError = float.MaxValue;
    private float stuckTimer;
    private float currentOverpowerTimer;
    private float currentEscapeTimer;
    private float currentEscapeStuckTimer;
    private float currentEscapeClearTimer;
    private double currentEscapeLastStateTime;
    private Vector2 currentEscapeProgressPosition;
    private Vector2 currentEscapeLastCurrent;
    private int currentEscapeReissueCount;
    private bool suppressCurrentEscapeAbandon;
    private int selectedCount;
    private int gatheredCount;
    private bool finished;
    private bool suppressShardApproachAbandon;
    private bool shardApproachFailed;
    private bool shardReachedFiringPosition;
    private bool shardClearingReported;
    private bool shardFailureReported;
    private float shardScanTimer;
    private float shardLastHealth;
    private float shardNoProgressTimer;
    private float shardRepositionTimer;
    private int shardNoProgressRetryCount;
    private Vector2 gatherSearchOrigin;
    private bool gatherSearchOriginSet;
    private readonly HashSet<Identifier> selectedGatherPrefabIdentifiers = new();
    private readonly HashSet<Item> rejectedShardWeapons = new();
    private readonly HashSet<LevelObject> skippedCrystalShardTargets = new();

    private const float LocalGatherRadius = 2500f;
    private const float TerrainProbeDistance = 700f;
    private const float TerrainProbeOvershoot = 120f;
    private const float TerrainProbeMaxHitDistance = 420f;
    private const float SurfacePerchDistance = 20f;
    private const float SurfacePerchTolerance = 30f;
    private const float SurfacePerchGoToCloseEnough = 35f;
    private const float SurfacePerchManualDistance = 60f;
    private const float GatherInteractDistance = 95f;
    private const float GatherUseTimeout = 8f;
    private const float StuckTimeout = 4f;
    private const float StuckProgressSlack = 10f;
    private const float CurrentDeadZone = 0.05f;
    private const float CurrentFeedForwardGain = 1.35f;
    private const float CurrentVelocityFeedbackGain = 0.45f;
    private const float CurrentCompensationMaxSteer = 4f;
    private const float StrongCurrentSpeedMargin = 1.05f;
    private const float StrongCurrentOverpowerDuration = 0.35f;
    private const float StrongCurrentEscapeDistance = 1000f;
    private const float StrongCurrentEscapeConditionRadius = 1500f;
    private const float StrongCurrentEscapeClearDuration = 0.35f;
    private const float StrongCurrentEscapeTimeout = 18f;
    private const float StrongCurrentEscapeReissueStuckDuration = 1.25f;
    private const int StrongCurrentEscapeMaxReissues = 5;
    private const float StrongCurrentEscapeProgressSlack = 20f;
    private const float PriorityCrystalShardDistance = 300f;
    private const float CrystalShardScanInterval = 0.5f;
    private const float CrystalShardNoProgressTimeout = 1f;
    private const int CrystalShardMaxNoProgressRetries = 2;
    private const float CrystalShardRepositionDuration = 0.6f;
    private const float CrystalShardApproachCloseEnough = 40f;
    private const float CrystalShardDefaultRangedWeaponRange = 300f;
    private const float CrystalShardAimPastTarget = 160f;
    private const string NoGatherTargetsReport = "I can't find anything to gather nearby.";
    private const string InventoryFullReport = "My pockets are full.";
    private const string FinishedReport = "Finished gathering nearby resources.";
    private const string StrongCurrentReport = "I can't hold position reliably, the current is too strong.";
    private const string ShardClearingReport = "I am clearing out spiky crystal shards.";
    private const string ShardClearingContext = "I encountered spiky crystal shards while gathering. I am clearing them out before I continue gathering.";
    private const string MissingShardWeaponReport = "I don't have any ranged weapon to break the crystal shards.";
    private const string MissingShardWeaponContext = "I encountered spiky crystal shards while gathering, but I have no usable plasma cutter, welding tool, or suitable ranged weapon. I must stop gathering and wait. Convey that in character.";
    private const string BlockedCrystalShardReport = "I can't reach a position to break the crystal shards.";
    private const string BlockedCrystalShardContext = "Spiky crystal shards are blocking my gathering route, and I cannot reach a safe firing position. I must stop gathering and wait. Convey that in character.";

    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();
    private static readonly Identifier OreTag = "ore".ToIdentifier();
    private static readonly Identifier PlasmaCutterIdentifier = "plasmacutter".ToIdentifier();
    private static readonly Identifier WeldingToolIdentifier = "weldingtool".ToIdentifier();
    private static readonly HashSet<Identifier> GatherablePlantIdentifiers = new()
    {
        "fiberplant".ToIdentifier(),
        "elastinplant".ToIdentifier(),
        "aquaticpoppy".ToIdentifier(),
        "yeastshroom".ToIdentifier(),
        "slimebacteria".ToIdentifier()
    };
    private static readonly Vector2[] TerrainProbeDirections =
    {
        Vector2.UnitX,
        -Vector2.UnitX,
        Vector2.UnitY,
        -Vector2.UnitY,
        new Vector2(0.70710677f, 0.70710677f),
        new Vector2(-0.70710677f, 0.70710677f),
        new Vector2(0.70710677f, -0.70710677f),
        new Vector2(-0.70710677f, -0.70710677f)
    };

    public AIObjectiveGatherNearby(Character character, AIObjectiveManager manager, float priorityModifier)
        : base(character, manager, priorityModifier)
    {
        CaptureGatherSearchOrigin("created");
        LogStep($"created origin={VecText(gatherSearchOrigin)} radius={LocalGatherRadius:0.0} {CharacterStateText()} gatherables={CountGatherableTargets()}");
    }

    public override void OnSelected()
    {
        EnsureGatherSearchOrigin("selected");
        LogStep($"selected origin={VecText(gatherSearchOrigin)} radius={LocalGatherRadius:0.0} {CharacterStateText()} gatherables={CountGatherableTargets()}");
        base.OnSelected();
    }

    public override float GetPriority()
    {
        Priority = finished ? 0f : 120f;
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

        shardScanTimer -= deltaTime;

        if (ActStrongCurrentEscape()) { return; }

        if (targetItem == null)
        {
            targetItem = FindNearestGatherableTarget();
            if (targetItem == null)
            {
                SpeakReport(selectedCount == 0 ? NoGatherTargetsReport : FinishedReport);
                CompleteGather("no gather targets remain");
                return;
            }

            selectedCount++;
            useTimer = 0f;
            if (targetItem.Prefab?.Identifier != null)
            {
                selectedGatherPrefabIdentifiers.Add(targetItem.Prefab.Identifier);
            }
            ResetPerchState();
            LogStep($"selected target #{selectedCount} target={ItemText(targetItem)} gatherables={CountGatherableTargets()} {CharacterStateText()}");
        }

        if (targetItem.Removed || !IsGatherableTarget(targetItem))
        {
            gatheredCount++;
            LogStep($"target cleared gathered={gatheredCount} target={ItemText(targetItem)} gatherables={CountGatherableTargets()} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        if (targetCrystalShard == null && shardScanTimer <= 0f)
        {
            shardScanTimer = CrystalShardScanInterval;
            LevelObject shard = FindPriorityCrystalShard();
            if (shard != null)
            {
                SwitchCrystalShardTarget(shard);
            }
        }

        if (targetCrystalShard != null && ActCrystalShardTarget(deltaTime))
        {
            return;
        }

        if (!TryGetSurfacePerch(targetItem, out SurfacePerch perch))
        {
            if (TryAddDirectGoTo(targetItem)) { return; }
        }
        else
        {
            if (TryApproachSurfacePerchWithGoTo(perch)) { return; }

            RemoveSubObjective(ref gatherPerchObjective);
            SteeringManager?.Reset();

            bool atPerch = perch.PositionError <= SurfacePerchTolerance;
            Vector2 desired = atPerch ? Vector2.Zero : perch.SteerDirection;
            if (SteerManualWithCurrentCompensation(deltaTime, desired)) { return; }

            if (TrackPerchStuck(deltaTime, perch)) { return; }

        }

        if (Vector2.Distance(character.WorldPosition, targetItem.WorldPosition) <= GatherInteractDistance)
        {
            UseGatherTarget(deltaTime);
        }
    }

    private bool TryAddDirectGoTo(Item item)
    {
        bool added = TryAddSubObjective(ref gatherPerchObjective,
            () => new AIObjectiveGoTo(item, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                UseDistanceRelativeToAimSourcePos = false,
                ExtraDistanceWhileSwimming = 0f,
                ExtraDistanceOutsideSub = 0f
            },
            onCompleted: () => { },
            onAbandon: () =>
            {
                LogFail($"direct goto abandoned target={ItemText(targetItem)} {CharacterStateText()}");
                ClearTarget();
            });

        if (added && gatherPerchObjective != null)
        {
            gatherPerchObjective.CloseEnough = GatherInteractDistance;
            LogStep($"direct goto queued target={ItemText(item)} closeEnough={GatherInteractDistance:0.0} {CharacterStateText()}");
        }
        return gatherPerchObjective != null;
    }

    private void UseGatherTarget(float deltaTime)
    {
        if (targetItem == null || targetItem.Removed) { return; }

        useTimer += deltaTime;
        var holdable = targetItem.GetComponent<Holdable>();
        if (holdable == null)
        {
            LogFail($"gather target has no holdable target={ItemText(targetItem)} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        character.CursorPosition = targetItem.WorldPosition;
        InputType pickKey = holdable.PickKey;
        character.SetInput(pickKey, false, true);

        if (IsInCharacterInventory(targetItem))
        {
            gatheredCount++;
            AILootLedger.RecordItem(character, targetItem, "flora");
            if (TryStowCollectedGatherItemsIntoNestedContainers(targetItem, out string alreadyPickedStowSummary))
            {
                LogStep($"stowed already picked gather target stow={alreadyPickedStowSummary} target={ItemText(targetItem)} {CharacterStateText()}");
            }
            LogStep($"picked gathered target gathered={gatheredCount} source=inventory target={ItemText(targetItem)} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        if (targetItem.Prefab != null &&
            character.Inventory != null &&
            character.Inventory.HowManyCanBePut(targetItem.Prefab, targetItem.Condition) <= 0 &&
            TryStowCollectedGatherItemsIntoNestedContainers(out string prePickStowSummary))
        {
            LogStep($"freed inventory before vanilla pick stow={prePickStowSummary} target={ItemText(targetItem)} {CharacterStateText()}");
        }

        List<ushort> inventorySnapshot = AILootLedger.SnapshotInventoryItemIds(character);
        bool pickReturned;
        try
        {
            pickReturned = holdable.Pick(character);
        }
        catch (Exception ex)
        {
            LogFail($"pick failed target={ItemText(targetItem)} error={ex.Message} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        if (targetItem.Removed)
        {
            gatheredCount++;
            int recorded = AILootLedger.RecordNewInventoryItems(character, inventorySnapshot, "flora");
            LogStep($"target removed after gather gathered={gatheredCount} recordedLoot={recorded} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        if (IsInCharacterInventory(targetItem))
        {
            gatheredCount++;
            AILootLedger.RecordItem(character, targetItem, "flora");
            if (TryStowCollectedGatherItemsIntoNestedContainers(targetItem, out string postPickStowSummary))
            {
                LogStep($"stowed gathered target stow={postPickStowSummary} target={ItemText(targetItem)} {CharacterStateText()}");
            }
            LogStep($"picked gathered target gathered={gatheredCount} pickReturned={pickReturned} target={ItemText(targetItem)} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        if (holdable.IsAttached)
        {
            if (useTimer >= GatherUseTimeout)
            {
                string timeoutStorageSummary = GetGatherStorageSummary(targetItem);
                if (targetItem.Prefab != null &&
                    character.Inventory != null &&
                    character.Inventory.HowManyCanBePut(targetItem.Prefab, targetItem.Condition) <= 0 &&
                    !TryStowCollectedGatherItemsIntoNestedContainers(out _))
                {
                    SpeakReport(InventoryFullReport);
                    LogFail($"pickup failed after vanilla gather pick target={ItemText(targetItem)} storage={timeoutStorageSummary} {CharacterStateText()}");
                    Abandon = true;
                    return;
                }

                LogFail($"pick timeout target={ItemText(targetItem)} useTimer={useTimer:0.0} storage={timeoutStorageSummary} {CharacterStateText()}");
                ClearTarget();
            }
            return;
        }

        string storageSummary = GetGatherStorageSummary(targetItem);
        bool pickedUp = character.AIController.TakeItem(targetItem, character.Inventory, equip: false, wear: false);
        if (!pickedUp && TryStowCollectedGatherItemsIntoNestedContainers(out string stowSummary))
        {
            LogStep($"pickup freed inventory before retry stow={stowSummary} storageBefore={storageSummary} target={ItemText(targetItem)} {CharacterStateText()}");
            storageSummary = GetGatherStorageSummary(targetItem);
            pickedUp = character.AIController.TakeItem(targetItem, character.Inventory, equip: false, wear: false);
        }

        if (!pickedUp && TryStoreGatherItemDirectlyInNestedContainer(targetItem, out string directNestedSummary))
        {
            gatheredCount++;
            AILootLedger.RecordItem(character, targetItem, "flora");
            LogStep($"picked gathered target directly into nested container gathered={gatheredCount} stow={directNestedSummary} storageBefore={storageSummary} target={ItemText(targetItem)} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        if (pickedUp)
        {
            gatheredCount++;
            AILootLedger.RecordItem(character, targetItem, "flora");
            if (TryStowCollectedGatherItemsIntoNestedContainers(targetItem, out string postPickupStowSummary))
            {
                LogStep($"stowed gathered target stow={postPickupStowSummary} target={ItemText(targetItem)} {CharacterStateText()}");
            }
            LogStep($"picked gathered target gathered={gatheredCount} target={ItemText(targetItem)} {CharacterStateText()}");
            ClearTarget();
            return;
        }

        SpeakReport(InventoryFullReport);
        LogFail($"pickup failed after gather target={ItemText(targetItem)} storage={storageSummary} {CharacterStateText()}");
        Abandon = true;
    }

    private bool IsInCharacterInventory(Item item)
    {
        if (item == null || item.Removed || character?.Inventory == null) { return false; }
        return character.Inventory.AllItems.Contains(item);
    }

    private bool TryGetSurfacePerch(Item item, out SurfacePerch perch)
    {
        perch = default;
        if (item == null || item.Removed) { return false; }

        if (!perchValid || perchItem != item)
        {
            if (!TryFindTerrainNormal(item, out Vector2 normal, out Vector2 hitWorld, out string info))
            {
                ResetPerchState();
                perch.Info = info;
                return false;
            }

            perchItem = item;
            perchValid = true;
            perchNormal = normal;
            perchPosition = hitWorld + normal * SurfacePerchDistance;
            perchInfo = info;
            ResetPerchStuck();
            LogStep($"surface perch set target={ItemText(item)} perch={VecText(perchPosition)} hit={VecText(hitWorld)} normal={VecText(normal)} distance={SurfacePerchDistance:0.0} info={info}");
        }

        Vector2 toPerch = perchPosition - character.WorldPosition;
        float positionError = toPerch.Length();
        Vector2 steerDirection = positionError > 0.001f ? toPerch / positionError : Vector2.Zero;

        perch.Normal = perchNormal;
        perch.DesiredPosition = perchPosition;
        perch.SteerDirection = steerDirection;
        perch.PositionError = positionError;
        perch.Info = perchInfo;
        return true;
    }

    private bool TryApproachSurfacePerchWithGoTo(SurfacePerch perch)
    {
        if (perch.PositionError <= SurfacePerchManualDistance)
        {
            RemoveSurfacePerchObjective();
            return false;
        }

        if (gatherPerchTarget == null ||
            Vector2.DistanceSquared(gatherPerchTarget.WorldPosition, perch.DesiredPosition) > 4f * 4f)
        {
            RemoveSurfacePerchObjective();
            gatherPerchTarget = new WorldPositionTarget(perch.DesiredPosition);
        }

        bool added = TryAddSubObjective(ref gatherPerchObjective,
            () => new AIObjectiveGoTo(gatherPerchTarget, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                UsePathingOutside = true,
                UseDistanceRelativeToAimSourcePos = false,
                ExtraDistanceWhileSwimming = 0f,
                ExtraDistanceOutsideSub = 0f
            },
            onCompleted: () => { },
            onAbandon: () =>
            {
                LogFail($"surface perch goto abandoned target={ItemText(targetItem)} perch={VecText(gatherPerchTarget?.WorldPosition ?? Vector2.Zero)} {CharacterStateText()}");
                gatherPerchObjective = null;
                gatherPerchTarget = null;
            });

        if (added && gatherPerchObjective != null)
        {
            gatherPerchObjective.CloseEnough = SurfacePerchGoToCloseEnough;
            gatherPerchObjective.requiredCondition = () =>
            {
                if (targetItem == null || targetItem.Removed || !IsGatherableTarget(targetItem)) { return true; }
                if (gatherPerchTarget == null || character == null) { return true; }
                return Vector2.DistanceSquared(character.WorldPosition, gatherPerchTarget.WorldPosition) <= SurfacePerchGoToCloseEnough * SurfacePerchGoToCloseEnough;
            };
            LogStep($"surface perch goto queued target={ItemText(targetItem)} perch={VecText(perch.DesiredPosition)} closeEnough={SurfacePerchGoToCloseEnough:0.0} {CharacterStateText()}");
        }

        return gatherPerchObjective != null;
    }

    private bool TrackPerchStuck(float deltaTime, SurfacePerch perch)
    {
        if (perch.PositionError <= SurfacePerchTolerance)
        {
            ResetPerchStuck(perch.PositionError);
            return false;
        }

        if (bestPerchError == float.MaxValue || perch.PositionError < bestPerchError - StuckProgressSlack)
        {
            ResetPerchStuck(perch.PositionError);
            return false;
        }

        stuckTimer += deltaTime;
        if (stuckTimer < StuckTimeout) { return false; }

        LogFail($"surface perch stuck target={ItemText(targetItem)} perchError={perch.PositionError:0.0} best={bestPerchError:0.0} {CharacterStateText()}");
        ClearTarget();
        return true;
    }

    private bool SteerManualWithCurrentCompensation(float deltaTime, Vector2 desiredSteering)
    {
        if (character?.AIController?.SteeringManager == null) { return false; }

        Vector2 command = desiredSteering;
        Vector2 current = SampleLevelCurrent(character, out int currentTriggerCount);
        bool hasCurrent = current.LengthSquared() > CurrentDeadZone * CurrentDeadZone;
        if (hasCurrent && character.AnimController?.Collider != null)
        {
            float maxSwimmingSpeed = GetMaxSwimmingSpeed();
            Vector2 actualVelocity = character.AnimController.Collider.LinearVelocity;
            command =
                desiredSteering
                - current * CurrentFeedForwardGain
                + (desiredSteering - actualVelocity) * CurrentVelocityFeedbackGain;
            command = ClampLength(command, CurrentCompensationMaxSteer);

            if (TryTriggerStrongCurrentEscape(deltaTime, current, currentTriggerCount, maxSwimmingSpeed))
            {
                return true;
            }

        }
        else
        {
            currentOverpowerTimer = 0f;
        }

        if (command.LengthSquared() <= 0.0001f) { return false; }
        character.AIController.SteeringManager.SteeringManual(deltaTime, command);
        return false;
    }

    private bool TryTriggerStrongCurrentEscape(float deltaTime, Vector2 current, int currentTriggerCount, float maxSwimmingSpeed)
    {
        if (maxSwimmingSpeed <= 0f || current.Length() <= maxSwimmingSpeed * StrongCurrentSpeedMargin)
        {
            currentOverpowerTimer = 0f;
            return false;
        }

        currentOverpowerTimer += deltaTime;
        if (currentOverpowerTimer < StrongCurrentOverpowerDuration) { return false; }

        if (TryStartStrongCurrentEscape(current, currentTriggerCount, maxSwimmingSpeed))
        {
            return true;
        }

        AbortForStrongCurrent(current, currentTriggerCount, maxSwimmingSpeed, "could not queue vanilla goto escape");
        return true;
    }

    private float GetMaxSwimmingSpeed()
    {
        if (character?.AnimController == null || !character.AnimController.InWater) { return 0f; }

        float speed = character.AnimController.GetCurrentSpeed(ForceRun && character.CanRun);
        speed = character.ApplyTemporarySpeedLimits(speed);

        float speedMultiplier = character.SpeedMultiplier;
        if (!float.IsNaN(speedMultiplier) && !float.IsInfinity(speedMultiplier) && speedMultiplier > 0f)
        {
            speed *= speedMultiplier;
        }

        return float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0f ? 0f : speed;
    }

    private bool TryStartStrongCurrentEscape(Vector2 current, int currentTriggerCount, float maxSwimmingSpeed)
    {
        if (character?.AIController == null || targetItem == null || targetItem.Removed) { return false; }

        RemoveSurfacePerchObjective();
        RemoveCurrentEscapeObjective();
        ResetPerchState();

        Vector2 escapePosition = GetStrongCurrentEscapePosition(current);
        currentEscapeTarget = new WorldPositionTarget(escapePosition);
        currentEscapeTimer = 0f;
        currentEscapeStuckTimer = 0f;
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = Timing.TotalTime;
        currentEscapeProgressPosition = character.WorldPosition;
        currentEscapeLastCurrent = current;
        currentEscapeReissueCount = 0;
        currentOverpowerTimer = 0f;

        if (!TryQueueStrongCurrentEscapeObjective())
        {
            currentEscapeTarget = null;
            return false;
        }

        LogStep($"strong current escape queued triggers={currentTriggerCount} currentSim={VecText(current)} currentSpeed={current.Length():0.00} maxSwimmingSpeed={maxSwimmingSpeed:0.00} guide={VecText(escapePosition)} completion=current-cleared clearDuration={StrongCurrentEscapeClearDuration:0.00} targetPreserved={ItemText(targetItem)} {CharacterStateText()}");
        return true;
    }

    private bool TryQueueStrongCurrentEscapeObjective()
    {
        bool added = TryAddSubObjective(ref currentEscapeObjective,
            () => new AIObjectiveGoTo(currentEscapeTarget, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                UsePathingOutside = true,
                UseDistanceRelativeToAimSourcePos = false,
                ExtraDistanceWhileSwimming = 0f,
                ExtraDistanceOutsideSub = 0f
            },
            onAbandon: () =>
            {
                if (!suppressCurrentEscapeAbandon)
                {
                    LogFail($"strong current escape vanilla goto abandoned timer={currentEscapeTimer:0.0} stuck={currentEscapeStuckTimer:0.0} count={currentEscapeReissueCount} {CharacterStateText()}");
                }
            },
            onCompleted: () => LogStep($"strong current escape vanilla goto completed because current cleared clearTimer={currentEscapeClearTimer:0.00} {CharacterStateText()}"));

        if (!added || currentEscapeObjective == null) { return false; }

        currentEscapeObjective.CloseEnough = StrongCurrentEscapeConditionRadius;
        currentEscapeObjective.requiredCondition = IsStrongCurrentEscapeClear;
        currentEscapeObjective.AbortCondition = ignoredObjective =>
        {
            UpdateStrongCurrentEscapeState(out _, out _, out _);
            return currentEscapeTimer >= StrongCurrentEscapeTimeout ||
                currentEscapeStuckTimer >= StrongCurrentEscapeReissueStuckDuration;
        };
        return true;
    }

    private bool ActStrongCurrentEscape()
    {
        if (currentEscapeObjective == null) { return false; }

        if (currentEscapeTarget == null)
        {
            RemoveCurrentEscapeObjective();
            return false;
        }

        if (currentEscapeObjective.IsCompleted)
        {
            UpdateStrongCurrentEscapeState(out Vector2 current, out int triggerCount, out float maxSwimmingSpeed);
            CompleteStrongCurrentEscape($"current cleared currentSim={VecText(current)} triggers={triggerCount} currentSpeed={current.Length():0.00} maxSwimmingSpeed={maxSwimmingSpeed:0.00}");
            return true;
        }

        if (currentEscapeObjective.Abandon)
        {
            string abandonReason = currentEscapeTimer >= StrongCurrentEscapeTimeout
                ? $"timeout={currentEscapeTimer:0.0}"
                : $"stuck={currentEscapeStuckTimer:0.0}";
            if (TryReissueStrongCurrentEscape($"vanilla goto abandoned {abandonReason}")) { return true; }

            Vector2 sampledCurrent = SampleLevelCurrent(character, out int triggerCount);
            if (sampledCurrent.LengthSquared() <= CurrentDeadZone * CurrentDeadZone)
            {
                sampledCurrent = currentEscapeLastCurrent;
            }
            AbortForStrongCurrent(sampledCurrent, triggerCount, GetMaxSwimmingSpeed(), $"vanilla goto escape abandoned after reissues {abandonReason}");
            return true;
        }

        return true;
    }

    private bool TryReissueStrongCurrentEscape(string reason)
    {
        if (currentEscapeTimer >= StrongCurrentEscapeTimeout ||
            currentEscapeReissueCount >= StrongCurrentEscapeMaxReissues)
        {
            return false;
        }

        currentEscapeReissueCount++;
        Vector2 current = SampleLevelCurrent(character, out int triggerCount);
        if (current.LengthSquared() <= CurrentDeadZone * CurrentDeadZone)
        {
            current = currentEscapeLastCurrent;
        }
        else
        {
            currentEscapeLastCurrent = current;
        }

        RemoveCurrentEscapeObjective();
        ResetPerchState();

        Vector2 escapePosition = GetStrongCurrentEscapePosition(current);
        currentEscapeTarget = new WorldPositionTarget(escapePosition);
        currentEscapeStuckTimer = 0f;
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = Timing.TotalTime;
        currentEscapeProgressPosition = character.WorldPosition;
        currentOverpowerTimer = 0f;

        if (!TryQueueStrongCurrentEscapeObjective())
        {
            currentEscapeTarget = null;
            return false;
        }

        LogStep($"strong current escape reissued reason={reason} count={currentEscapeReissueCount}/{StrongCurrentEscapeMaxReissues} currentSim={VecText(current)} triggers={triggerCount} guide={VecText(escapePosition)} totalTimer={currentEscapeTimer:0.0} completion=current-cleared {CharacterStateText()}");
        return true;
    }

    private bool IsStrongCurrentEscapeClear()
    {
        return UpdateStrongCurrentEscapeState(out _, out _, out _);
    }

    private bool UpdateStrongCurrentEscapeState(out Vector2 current, out int triggerCount, out float maxSwimmingSpeed)
    {
        current = Vector2.Zero;
        triggerCount = 0;
        maxSwimmingSpeed = 0f;
        if (character == null || targetItem == null || targetItem.Removed || !IsGatherableTarget(targetItem))
        {
            return true;
        }

        double now = Timing.TotalTime;
        float elapsed = currentEscapeLastStateTime > 0.0
            ? MathHelper.Clamp((float)(now - currentEscapeLastStateTime), 0f, 0.25f)
            : 0f;
        currentEscapeLastStateTime = now;
        currentEscapeTimer += elapsed;

        if (Vector2.DistanceSquared(character.WorldPosition, currentEscapeProgressPosition) >=
            StrongCurrentEscapeProgressSlack * StrongCurrentEscapeProgressSlack)
        {
            currentEscapeProgressPosition = character.WorldPosition;
            currentEscapeStuckTimer = 0f;
        }
        else
        {
            currentEscapeStuckTimer += elapsed;
        }

        current = SampleLevelCurrent(character, out triggerCount);
        if (current.LengthSquared() > CurrentDeadZone * CurrentDeadZone)
        {
            currentEscapeLastCurrent = current;
        }

        maxSwimmingSpeed = GetMaxSwimmingSpeed();
        float currentSpeed = current.Length();
        bool overpowering = triggerCount > 0 &&
            currentSpeed > CurrentDeadZone &&
            (maxSwimmingSpeed <= 0f || currentSpeed > maxSwimmingSpeed * StrongCurrentSpeedMargin);

        currentEscapeClearTimer = overpowering ? 0f : currentEscapeClearTimer + elapsed;
        return currentEscapeClearTimer >= StrongCurrentEscapeClearDuration;
    }

    private void CompleteStrongCurrentEscape(string reason)
    {
        LogStep($"strong current escape completed reason={reason} guide={VecText(currentEscapeTarget?.WorldPosition ?? Vector2.Zero)} guideRemaining={Vector2.Distance(currentEscapeTarget?.WorldPosition ?? Vector2.Zero, character?.WorldPosition ?? Vector2.Zero):0.0} resumingTarget={ItemText(targetItem)} {CharacterStateText()}");
        RemoveCurrentEscapeObjective();
        ResetCurrentEscapeState();
        ResetPerchState();
    }

    private void AbortForStrongCurrent(Vector2 current, int currentTriggerCount, float maxSwimmingSpeed, string reason)
    {
        RemoveCurrentEscapeObjective();
        RemoveSurfacePerchObjective();
        ResetPerchState();
        ResetCurrentEscapeState();
        SpeakReport(StrongCurrentReport);
        LogFail($"strong current abort reason={reason} triggers={currentTriggerCount} currentSim={VecText(current)} currentSpeed={current.Length():0.00} maxSwimmingSpeed={maxSwimmingSpeed:0.00} {CharacterStateText()}");
        Abandon = true;
    }

    private Vector2 GetStrongCurrentEscapePosition(Vector2 current)
    {
        Vector2 hazardPosition = targetItem.WorldPosition;
        if (IsActiveCrystalShard(targetCrystalShard) &&
            TryGetCrystalShardAimPosition(targetCrystalShard, out Vector2 shardAimPosition, out _, out _))
        {
            hazardPosition = shardAimPosition;
        }

        Vector2 direction = character.WorldPosition - hazardPosition;
        if (!TryNormalize(direction, out direction)) { direction = current; }
        if (!TryNormalize(direction, out direction)) { direction = Vector2.UnitX; }

        Vector2 antiCurrent = -ConvertUnits.ToDisplayUnits(current);
        if (TryNormalize(antiCurrent, out antiCurrent))
        {
            Vector2 combined = direction * 0.8f + antiCurrent * 0.4f;
            if (TryNormalize(combined, out combined)) { direction = combined; }
        }

        if (currentEscapeReissueCount > 0)
        {
            Vector2 tangent = new Vector2(-direction.Y, direction.X);
            float side = currentEscapeReissueCount % 2 == 1 ? 1f : -1f;
            Vector2 detour = direction * 0.8f + tangent * side * 0.6f;
            if (TryNormalize(detour, out detour)) { direction = detour; }
        }

        return character.WorldPosition + direction * StrongCurrentEscapeDistance;
    }

    private LevelObject FindPriorityCrystalShard()
    {
        if (character == null || Level.Loaded?.LevelObjectManager == null) { return null; }

        Vector2 origin = character.WorldPosition;
        LevelObject best = null;
        float bestSurfaceDistanceSquared = float.MaxValue;
        foreach (LevelObject levelObject in Level.Loaded.LevelObjectManager.GetAllObjects(origin, PriorityCrystalShardDistance))
        {
            if (!IsActiveCrystalShard(levelObject) || skippedCrystalShardTargets.Contains(levelObject)) { continue; }
            if (!TryGetCrystalShardAimPosition(levelObject, out Vector2 aimPosition, out float aimExtent, out _))
            {
                skippedCrystalShardTargets.Add(levelObject);
                continue;
            }

            float aimDistance = Vector2.Distance(origin, aimPosition);
            if (aimDistance > PriorityCrystalShardDistance) { continue; }

            float surfaceDistance = Math.Max(0f, aimDistance - aimExtent);
            float distanceSquared = surfaceDistance * surfaceDistance;
            if (distanceSquared >= bestSurfaceDistanceSquared) { continue; }

            best = levelObject;
            bestSurfaceDistanceSquared = distanceSquared;
        }
        return best;
    }

    private void SwitchCrystalShardTarget(LevelObject levelObject)
    {
        if (levelObject == null || levelObject == targetCrystalShard) { return; }

        ClearCrystalShardTarget(clearRejectedWeapons: true);
        RemoveSurfacePerchObjective();
        ResetPerchState();
        targetCrystalShard = levelObject;
        shardLastHealth = levelObject.Health;
        LogStep($"selected priority crystal shard target={LevelObjectText(levelObject)} {CharacterStateText()}");
    }

    private bool ActCrystalShardTarget(float deltaTime)
    {
        if (!IsActiveCrystalShard(targetCrystalShard))
        {
            LogStep($"crystal shard cleared target={LevelObjectText(targetCrystalShard)} {CharacterStateText()}");
            ClearCrystalShardTarget(clearRejectedWeapons: true);
            return true;
        }

        if (!TryGetCrystalShardAimPosition(targetCrystalShard, out Vector2 targetPosition, out float targetExtent, out string aimInfo))
        {
            LogFail($"crystal shard has no valid aim body target={LevelObjectText(targetCrystalShard)} aimInfo={aimInfo}");
            skippedCrystalShardTargets.Add(targetCrystalShard);
            ClearCrystalShardTarget(clearRejectedWeapons: true);
            return true;
        }

        if (shardApproachFailed)
        {
            shardApproachFailed = false;
            shardNoProgressRetryCount++;
            if (shardNoProgressRetryCount > CrystalShardMaxNoProgressRetries)
            {
                AbortGatherForShard(BlockedCrystalShardReport, "gather_shard_blocked", BlockedCrystalShardContext);
                return true;
            }
            shardRepositionTimer = CrystalShardRepositionDuration;
            LogFail($"crystal shard approach failed; repositioning retry={shardNoProgressRetryCount}/{CrystalShardMaxNoProgressRetries} target={LevelObjectText(targetCrystalShard)}");
        }

        Item weapon = EnsurePreferredShardWeaponEquipped();
        if (weapon == null)
        {
            AbortGatherForShard(MissingShardWeaponReport, "gather_shard_missing_weapon", MissingShardWeaponContext);
            return true;
        }
        TryReportShardClearing();

        float range = GetShardWeaponRange(weapon);
        float centerDistance = Vector2.Distance(character.WorldPosition, targetPosition);
        float surfaceDistance = Math.Max(0f, centerDistance - targetExtent);
        float desiredDistance = MathHelper.Clamp(range * 0.9f, 100f, PriorityCrystalShardDistance);
        float bandMin = Math.Max(60f, desiredDistance - 35f);
        float bandMax = desiredDistance + 85f;
        Vector2 toTarget = targetPosition - character.WorldPosition;
        Vector2 direction = TryNormalize(toTarget, out Vector2 normalizedDirection) ? normalizedDirection : Vector2.UnitX;
        bool inRange = surfaceDistance <= range * 1.1f;

        if (shardRepositionTimer > 0f)
        {
            shardRepositionTimer -= deltaTime;
            Vector2 tangent = new Vector2(-direction.Y, direction.X);
            float side = shardNoProgressRetryCount % 2 == 0 ? -1f : 1f;
            Vector2 reposition = -direction * 0.8f + tangent * side * 0.45f;
            if (TryNormalize(reposition, out Vector2 normalizedReposition)) { reposition = normalizedReposition; }
            if (SteerManualWithCurrentCompensation(deltaTime, reposition)) { return true; }
            if (inRange)
            {
                AimAndUseShardWeapon(deltaTime, weapon, targetPosition, direction, range);
                TrackCrystalShardProgress(deltaTime);
            }
            return true;
        }

        if (inRange)
        {
            RemoveShardApproachObjective();
            SteeringManager?.Reset();

            Vector2 desiredSteering = Vector2.Zero;
            if (surfaceDistance < bandMin)
            {
                desiredSteering = -direction;
            }
            else if (surfaceDistance < desiredDistance)
            {
                desiredSteering = -direction * 0.35f;
            }
            else if (surfaceDistance > bandMax)
            {
                desiredSteering = direction * 0.35f;
            }

            if (SteerManualWithCurrentCompensation(deltaTime, desiredSteering)) { return true; }
            AimAndUseShardWeapon(deltaTime, weapon, targetPosition, direction, range);
            TrackCrystalShardProgress(deltaTime);
            return true;
        }

        shardNoProgressTimer = 0f;
        shardLastHealth = targetCrystalShard.Health;
        Vector2 awayFromTarget = character.WorldPosition - targetPosition;
        if (!TryNormalize(awayFromTarget, out awayFromTarget)) { awayFromTarget = Vector2.UnitX; }
        Vector2 approachPosition = targetPosition + awayFromTarget * (desiredDistance + targetExtent);
        QueueCrystalShardApproach(approachPosition, range);
        return true;
    }

    private void QueueCrystalShardApproach(Vector2 approachPosition, float weaponRange)
    {
        if (shardApproachTarget == null ||
            Vector2.DistanceSquared(shardApproachTarget.WorldPosition, approachPosition) > 16f * 16f)
        {
            RemoveShardApproachObjective();
            shardApproachTarget = new WorldPositionTarget(approachPosition);
        }

        bool added = TryAddSubObjective(ref shardApproachObjective,
            () => new AIObjectiveGoTo(shardApproachTarget, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                UsePathingOutside = true,
                UseDistanceRelativeToAimSourcePos = false,
                ExtraDistanceWhileSwimming = 0f,
                ExtraDistanceOutsideSub = 0f
            },
            onCompleted: () => { },
            onAbandon: () =>
            {
                if (suppressShardApproachAbandon) { return; }
                shardApproachObjective = null;
                shardApproachTarget = null;
                shardApproachFailed = true;
            });

        if (!added || shardApproachObjective == null) { return; }

        shardApproachObjective.CloseEnough = CrystalShardApproachCloseEnough;
        shardApproachObjective.requiredCondition = () =>
        {
            if (!IsActiveCrystalShard(targetCrystalShard)) { return true; }
            if (!TryGetCrystalShardAimPosition(targetCrystalShard, out Vector2 currentAim, out float currentExtent, out _)) { return true; }
            return Math.Max(0f, Vector2.Distance(character.WorldPosition, currentAim) - currentExtent) <= weaponRange * 1.05f;
        };
    }

    private Item EnsurePreferredShardWeaponEquipped()
    {
        if (IsUsableShardWeapon(shardWeapon) && IsEquippedInHand(shardWeapon)) { return shardWeapon; }

        int attemptsRemaining = Math.Max(1, character?.Inventory?.AllItems.Count() ?? 0);
        while (attemptsRemaining-- > 0)
        {
            if (!IsUsableShardWeapon(shardWeapon))
            {
                shardWeapon = FindPreferredShardWeapon();
            }
            if (shardWeapon == null) { return null; }
            if (IsEquippedInHand(shardWeapon)) { return shardWeapon; }

            bool equipped = false;
            try
            {
                equipped = character.AIController != null &&
                    character.AIController.TakeItem(shardWeapon, character.Inventory, equip: true, wear: false);
            }
            catch (Exception ex)
            {
                LogFail($"crystal shard weapon equip threw weapon={ItemText(shardWeapon)} error={ex.Message}");
            }

            if (equipped && IsEquippedInHand(shardWeapon))
            {
                shardWeapon.DontCleanUp = true;
                LogStep($"equipped crystal shard weapon={ItemText(shardWeapon)} priority={GetShardWeaponPriority(shardWeapon)}");
                return shardWeapon;
            }

            LogFail($"could not equip crystal shard weapon={ItemText(shardWeapon)}; trying next candidate");
            rejectedShardWeapons.Add(shardWeapon);
            shardWeapon = null;
        }
        return null;
    }

    private Item FindPreferredShardWeapon()
    {
        if (character?.Inventory == null) { return null; }

        Item best = null;
        int bestPriority = 0;
        foreach (Item item in character.Inventory.AllItems)
        {
            if (!IsUsableShardWeapon(item)) { continue; }
            int priority = GetShardWeaponPriority(item);
            if (priority < bestPriority) { continue; }
            if (priority == bestPriority && best != null && !IsEquippedInHand(item)) { continue; }
            best = item;
            bestPriority = priority;
        }

        if (best != null)
        {
            LogStep($"selected crystal shard weapon={ItemText(best)} priority={bestPriority}");
        }
        return best;
    }

    private bool IsUsableShardWeapon(Item item)
    {
        if (item == null || item.Removed || item.Prefab == null || character?.Inventory == null) { return false; }
        if (rejectedShardWeapons.Contains(item) || item.HasTag(IgnoreByAITag) || item.Condition <= 0f) { return false; }
        if (item.GetRootInventoryOwner() != character || !item.HasAccess(character)) { return false; }
        if (GetShardWeaponPriority(item) <= 0) { return false; }
        return !item.Components.Any(component => component.IsEmpty(character));
    }

    private static int GetShardWeaponPriority(Item item)
    {
        if (item?.Prefab == null) { return 0; }
        Identifier identifier = item.Prefab.Identifier;
        if ((identifier == PlasmaCutterIdentifier || item.Prefab.VariantOf == PlasmaCutterIdentifier) && item.GetComponent<RepairTool>() != null) { return 3; }
        if ((identifier == WeldingToolIdentifier || item.Prefab.VariantOf == WeldingToolIdentifier) && item.GetComponent<RepairTool>() != null) { return 2; }
        if (item.GetComponent<RangedWeapon>() == null || IsExcludedShardWeapon(item)) { return 0; }
        return 1;
    }

    private static bool IsExcludedShardWeapon(Item item)
    {
        string identifier = item?.Prefab?.Identifier.ToString() ?? string.Empty;
        string name = item?.Name?.ToString() ?? string.Empty;
        return identifier.IndexOf("harpoon", StringComparison.OrdinalIgnoreCase) >= 0 ||
            identifier.IndexOf("syringe", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.IndexOf("harpoon", StringComparison.OrdinalIgnoreCase) >= 0 ||
            name.IndexOf("syringe", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private bool IsEquippedInHand(Item item)
    {
        if (item == null || character?.Inventory == null) { return false; }
        return character.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == item ||
            character.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) == item;
    }

    private static float GetShardWeaponRange(Item weapon)
    {
        RepairTool repairTool = weapon?.GetComponent<RepairTool>();
        return repairTool == null ? CrystalShardDefaultRangedWeaponRange : Math.Max(1f, repairTool.Range);
    }

    private void AimAndUseShardWeapon(float deltaTime, Item weapon, Vector2 targetPosition, Vector2 direction, float range)
    {
        character.CursorPosition = targetPosition + direction * Math.Min(CrystalShardAimPastTarget, range * 0.35f);
        if (weapon.RequireAimToUse)
        {
            character.SetInput(InputType.Aim, false, true);
        }
        character.SetInput(weapon.IsShootable ? InputType.Shoot : InputType.Use, false, true);
        weapon.Use(deltaTime, character);
    }

    private void TrackCrystalShardProgress(float deltaTime)
    {
        if (targetCrystalShard == null) { return; }

        if (!shardReachedFiringPosition)
        {
            shardReachedFiringPosition = true;
            shardNoProgressRetryCount = 0;
        }

        float health = targetCrystalShard.Health;
        if (health < shardLastHealth - 0.05f)
        {
            shardLastHealth = health;
            shardNoProgressTimer = 0f;
            shardNoProgressRetryCount = 0;
            return;
        }

        shardNoProgressTimer += deltaTime;
        if (shardNoProgressTimer < CrystalShardNoProgressTimeout) { return; }

        shardNoProgressTimer = 0f;
        shardLastHealth = health;
        shardNoProgressRetryCount++;
        RemoveShardApproachObjective();
        if (shardNoProgressRetryCount <= CrystalShardMaxNoProgressRetries)
        {
            shardRepositionTimer = CrystalShardRepositionDuration;
            LogFail($"crystal shard health made no progress; repositioning retry={shardNoProgressRetryCount}/{CrystalShardMaxNoProgressRetries} weapon={ItemText(shardWeapon)} target={LevelObjectText(targetCrystalShard)}");
            return;
        }

        LogFail($"crystal shard health made no progress; rejecting weapon={ItemText(shardWeapon)} target={LevelObjectText(targetCrystalShard)}");
        if (shardWeapon != null) { rejectedShardWeapons.Add(shardWeapon); }
        shardWeapon = null;
        shardReachedFiringPosition = false;
        shardNoProgressRetryCount = 0;
        shardRepositionTimer = 0f;
    }

    private bool TryGetCrystalShardAimPosition(LevelObject levelObject, out Vector2 aimPosition, out float aimExtent, out string info)
    {
        aimPosition = levelObject?.WorldPosition ?? Vector2.Zero;
        aimExtent = 0f;
        info = "no trigger body";
        if (levelObject?.Triggers == null || character == null) { return false; }

        Vector2 origin = character.WorldPosition;
        float bestSurfaceDistance = float.MaxValue;
        int triggerCount = 0;
        int bodyCount = 0;
        foreach (LevelTrigger trigger in levelObject.Triggers)
        {
            triggerCount++;
            if (trigger?.PhysicsBody?.FarseerBody == null) { continue; }

            Vector2 triggerPosition = ConvertUnits.ToDisplayUnits(trigger.PhysicsBody.FarseerBody.Position);
            if (!IsValidVector(triggerPosition)) { continue; }

            bodyCount++;
            float extent = GetPhysicsBodyExtentToward(trigger.PhysicsBody, origin - triggerPosition);
            float surfaceDistance = Math.Max(0f, Vector2.Distance(origin, triggerPosition) - extent);
            if (surfaceDistance >= bestSurfaceDistance) { continue; }

            bestSurfaceDistance = surfaceDistance;
            aimPosition = triggerPosition;
            aimExtent = extent;
        }

        info = $"trigger bodies={bodyCount}/{triggerCount} extent={aimExtent:0.0} surfaceDist={bestSurfaceDistance:0.0}";
        return bodyCount > 0;
    }

    private static float GetPhysicsBodyExtentToward(PhysicsBody body, Vector2 worldDirection)
    {
        if (body == null) { return 0f; }

        float radius = ConvertUnits.ToDisplayUnits(body.Radius);
        if (body.BodyShape == PhysicsBody.Shape.Circle) { return Math.Max(0f, radius); }

        float width = ConvertUnits.ToDisplayUnits(body.Width);
        float height = ConvertUnits.ToDisplayUnits(body.Height);
        if (body.BodyShape == PhysicsBody.Shape.Rectangle && width > 0f && height > 0f && TryNormalize(worldDirection, out Vector2 direction))
        {
            float cos = (float)Math.Cos(body.Rotation);
            float sin = (float)Math.Sin(body.Rotation);
            float localX = cos * direction.X + sin * direction.Y;
            float localY = -sin * direction.X + cos * direction.Y;
            float extentX = Math.Abs(localX) > 0.0001f ? width * 0.5f / Math.Abs(localX) : float.PositiveInfinity;
            float extentY = Math.Abs(localY) > 0.0001f ? height * 0.5f / Math.Abs(localY) : float.PositiveInfinity;
            return Math.Min(extentX, extentY);
        }

        return Math.Max(0f, radius + Math.Max(width, height) * 0.5f);
    }

    private static bool IsCrystalShard(LevelObject levelObject)
    {
        string identifier = levelObject?.Prefab?.Identifier.ToString() ?? string.Empty;
        return identifier.Equals("icecaveshards", StringComparison.OrdinalIgnoreCase) ||
            identifier.Equals("crystalcaveshards1", StringComparison.OrdinalIgnoreCase) ||
            identifier.Equals("crystalcaveshards2", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsActiveCrystalShard(LevelObject levelObject)
    {
        return IsCrystalShard(levelObject) &&
            levelObject.Prefab.TakeLevelWallDamage &&
            levelObject.Health > 0.05f &&
            (levelObject.Triggers == null || !levelObject.Triggers.Any(trigger => trigger?.IsTriggered == true));
    }

    private void TryReportShardClearing()
    {
        if (shardClearingReported) { return; }
        shardClearingReported = true;
        if (!AI_NPCs.Plugin.QueueNaturalOrderReport(character, ShardClearingReport, "gather_shard_clearing", ShardClearingContext))
        {
            SpeakReport(ShardClearingReport);
        }
    }

    private void AbortGatherForShard(string report, string key, string context)
    {
        if (!shardFailureReported)
        {
            shardFailureReported = true;
            if (!AI_NPCs.Plugin.QueueNaturalOrderReport(character, report, key, context))
            {
                SpeakReport(report);
            }
        }

        bool transitionedToWait = AI_NPCs.Plugin.AbortOrderToWait(character, Identifier.ToString());
        if (!transitionedToWait)
        {
            DismissGatherCurrentOrder("crystal shard failure");
        }
        LogFail($"aborting to WAIT report={report} transitionedToWait={transitionedToWait} target={LevelObjectText(targetCrystalShard)} {CharacterStateText()}");
        ClearCrystalShardTarget(clearRejectedWeapons: true);
        RemoveSurfacePerchObjective();
        Abandon = true;
    }

    private void ClearCrystalShardTarget(bool clearRejectedWeapons)
    {
        targetCrystalShard = null;
        shardWeapon = null;
        shardLastHealth = 0f;
        shardNoProgressTimer = 0f;
        shardNoProgressRetryCount = 0;
        shardRepositionTimer = 0f;
        shardReachedFiringPosition = false;
        shardApproachFailed = false;
        RemoveShardApproachObjective();
        if (clearRejectedWeapons) { rejectedShardWeapons.Clear(); }
    }

    private void RemoveShardApproachObjective()
    {
        bool previousSuppress = suppressShardApproachAbandon;
        suppressShardApproachAbandon = true;
        RemoveSubObjective(ref shardApproachObjective);
        suppressShardApproachAbandon = previousSuppress;
        shardApproachTarget = null;
    }

    private Item FindNearestGatherableTarget()
    {
        if (character == null) { return null; }

        Vector2 origin = EnsureGatherSearchOrigin("find target");
        Item best = null;
        float bestDistSq = float.MaxValue;
        foreach (Item item in Item.ItemList)
        {
            if (!IsGatherableTarget(item)) { continue; }
            if (Vector2.DistanceSquared(origin, item.WorldPosition) > LocalGatherRadius * LocalGatherRadius) { continue; }

            float characterDistSq = Vector2.DistanceSquared(character.WorldPosition, item.WorldPosition);
            if (characterDistSq < bestDistSq)
            {
                best = item;
                bestDistSq = characterDistSq;
            }
        }
        return best;
    }

    private int CountGatherableTargets()
    {
        if (character == null) { return 0; }

        Vector2 origin = EnsureGatherSearchOrigin("count targets");
        int count = 0;
        foreach (Item item in Item.ItemList)
        {
            if (!IsGatherableTarget(item)) { continue; }
            if (Vector2.DistanceSquared(origin, item.WorldPosition) > LocalGatherRadius * LocalGatherRadius) { continue; }
            count++;
        }
        return count;
    }

    private void CaptureGatherSearchOrigin(string reason)
    {
        if (character == null) { return; }
        gatherSearchOrigin = character.WorldPosition;
        gatherSearchOriginSet = true;
        LogStep($"local gather origin set reason={reason} origin={VecText(gatherSearchOrigin)} radius={LocalGatherRadius:0.0}");
    }

    private Vector2 EnsureGatherSearchOrigin(string reason)
    {
        if (!gatherSearchOriginSet)
        {
            CaptureGatherSearchOrigin(reason);
        }
        return gatherSearchOrigin;
    }

    private static bool IsGatherableTarget(Item item)
    {
        if (item == null || item.Removed) { return false; }
        if (item.ParentInventory != null) { return false; }
        if (item.HasTag(IgnoreByAITag)) { return false; }
        if (item.HasTag(OreTag)) { return false; }
        if (item.Prefab == null || !GatherablePlantIdentifiers.Contains(item.Prefab.Identifier)) { return false; }

        var levelResource = item.GetComponent<LevelResource>();
        if (levelResource != null)
        {
            var resourceHoldable = item.GetComponent<Holdable>();
            return levelResource.Attached && resourceHoldable != null && resourceHoldable.CanBePicked && resourceHoldable.IsAttached;
        }

        var holdable = item.GetComponent<Holdable>();
        return holdable != null && holdable.CanBePicked && holdable.IsAttached;
    }

    private bool TryStowCollectedGatherItemsIntoNestedContainers(out string summary)
    {
        summary = "no character inventory";
        if (character?.Inventory == null) { return false; }

        var topLevelItems = character.Inventory.AllItems
            .Where(IsTopLevelGatheredResource)
            .OrderBy(i => i == targetItem ? 0 : 1)
            .ToList();

        int moved = 0;
        var movedItems = new List<string>();
        string lastFailure = "none";

        foreach (Item item in topLevelItems)
        {
            if (TryStowCollectedGatherItemsIntoNestedContainers(item, out string itemSummary))
            {
                moved++;
                if (movedItems.Count < 3)
                {
                    movedItems.Add(itemSummary);
                }
            }
            else
            {
                lastFailure = itemSummary;
            }
        }

        summary = $"topLevelGathered={topLevelItems.Count} moved={moved} movedItems=[{string.Join("; ", movedItems)}] lastFailure={lastFailure}";
        return moved > 0;
    }

    private bool TryStowCollectedGatherItemsIntoNestedContainers(Item item, out string summary)
    {
        summary = "invalid gathered item";
        if (!IsTopLevelGatheredResource(item)) { return false; }
        return TryPutGatherItemIntoNestedContainer(item, out summary);
    }

    private bool TryStoreGatherItemDirectlyInNestedContainer(Item item, out string summary)
    {
        summary = "invalid loose gathered item";
        if (!IsLooseGatheredResource(item)) { return false; }
        return TryPutGatherItemIntoNestedContainer(item, out summary);
    }

    private bool TryPutGatherItemIntoNestedContainer(Item item, out string summary)
    {
        int checkedContainers = 0;
        int usableContainers = 0;
        string lastFailure = "none";

        if (item?.Prefab == null)
        {
            summary = "missing item prefab";
            return false;
        }

        foreach ((Item containerItem, ItemInventory inventory) in GetNestedGatherStorageInventories(item))
        {
            checkedContainers++;
            int inventoryCapacity = inventory.HowManyCanBePut(item.Prefab, item.Condition);
            if (inventoryCapacity <= 0) { continue; }
            usableContainers++;

            for (int slot = 0; slot < inventory.Capacity; slot++)
            {
                if (inventory.HowManyCanBePut(item.Prefab, slot, item.Condition) <= 0) { continue; }

                try
                {
                    if (inventory.TryPutItem(item, slot, allowSwapping: false, allowCombine: true, user: character))
                    {
                        summary = $"{ItemText(item)} -> {ItemText(containerItem)} slot={slot} checkedContainers={checkedContainers} usableContainers={usableContainers}";
                        return true;
                    }
                    lastFailure = $"{ItemText(containerItem)} slot={slot} TryPutItem=false";
                }
                catch (Exception ex)
                {
                    lastFailure = $"{ItemText(containerItem)} slot={slot} error={ex.Message}";
                }
            }
        }

        summary = $"{ItemText(item)} checkedContainers={checkedContainers} usableContainers={usableContainers} lastFailure={lastFailure}";
        return false;
    }

    private List<(Item containerItem, ItemInventory inventory)> GetNestedGatherStorageInventories(Item sample)
    {
        var inventories = new List<(Item containerItem, ItemInventory inventory)>();
        if (character?.Inventory == null || sample == null || sample.Removed) { return inventories; }

        var seen = new HashSet<ItemInventory>();
        foreach (Item item in character.Inventory.AllItems.ToList())
        {
            if (item == null || item.Removed || item == sample) { continue; }
            if (item.ParentInventory == null) { continue; }

            ItemInventory inventory = item.OwnInventory;
            if (inventory == null) { continue; }
            if (!seen.Add(inventory)) { continue; }

            inventories.Add((item, inventory));
        }

        return inventories;
    }

    private bool IsTopLevelGatheredResource(Item item)
    {
        return IsGatheredResourceItem(item) && character?.Inventory != null && item.ParentInventory == character.Inventory;
    }

    private bool IsLooseGatheredResource(Item item)
    {
        return IsGatheredResourceItem(item) && item.ParentInventory == null;
    }

    private bool IsGatheredResourceItem(Item item)
    {
        if (item == null || item.Removed || item.Prefab == null) { return false; }
        if (item.HasTag(IgnoreByAITag)) { return false; }
        if (item.HasTag(OreTag)) { return false; }
        return selectedGatherPrefabIdentifiers.Contains(item.Prefab.Identifier);
    }

    private string GetGatherStorageSummary(Item sample)
    {
        if (character?.Inventory == null || sample == null || sample.Removed || sample.Prefab == null) { return "storage=nil"; }

        int topLevelGathered = character.Inventory.AllItems.Count(IsTopLevelGatheredResource);
        int nestedContainers = 0;
        int nestedCapacity = 0;
        foreach ((Item containerItem, ItemInventory inventory) in GetNestedGatherStorageInventories(sample))
        {
            nestedContainers++;
            nestedCapacity += inventory.HowManyCanBePut(sample.Prefab, sample.Condition);
        }

        int directCapacity = character.Inventory.HowManyCanBePut(sample.Prefab, sample.Condition);
        return $"directCapacity={directCapacity} nestedContainers={nestedContainers} nestedCapacity={nestedCapacity} topLevelGathered={topLevelGathered}";
    }

    private bool TryFindTerrainNormal(Item item, out Vector2 normal, out Vector2 hitWorld, out string info)
    {
        normal = Vector2.Zero;
        hitWorld = Vector2.Zero;
        info = "no terrain hit";

        if (item == null) { return false; }

        Vector2 center = item.WorldPosition;
        float bestScore = float.MaxValue;
        Vector2 bestNormal = Vector2.Zero;
        Vector2 bestHit = Vector2.Zero;
        string bestInfo = "no terrain hit";

        foreach (Vector2 probeDirection in TerrainProbeDirections)
        {
            Vector2 fromWorld = center + probeDirection * TerrainProbeDistance;
            Vector2 toWorld = center - probeDirection * TerrainProbeOvershoot;

            var body = Submarine.PickBody(
                ConvertUnits.ToSimUnits(fromWorld),
                ConvertUnits.ToSimUnits(toWorld),
                collisionCategory: Physics.CollisionLevel,
                ignoreSensors: true,
                allowInsideFixture: false);

            if (body == null || Submarine.LastPickedFraction >= 0.995f)
            {
                continue;
            }

            Vector2 pickedWorld = ConvertUnits.ToDisplayUnits(Submarine.LastPickedPosition);
            float hitDistance = Vector2.Distance(pickedWorld, center);
            if (hitDistance > TerrainProbeMaxHitDistance)
            {
                continue;
            }

            Vector2 candidateNormal = Submarine.LastPickedNormal;
            if (!TryNormalize(candidateNormal, out candidateNormal))
            {
                candidateNormal = probeDirection;
            }
            if (Vector2.Dot(candidateNormal, probeDirection) < 0f)
            {
                candidateNormal = -candidateNormal;
            }

            float facingError = 1f - Math.Max(Vector2.Dot(candidateNormal, probeDirection), 0f);
            float score = hitDistance + facingError * 250f;
            if (score < bestScore)
            {
                bestScore = score;
                bestNormal = candidateNormal;
                bestHit = pickedWorld;
                bestInfo = $"hit={body.UserData?.ToString() ?? "nil"} hitPos={VecText(bestHit)} hitDist={hitDistance:0.0} normal={VecText(bestNormal)}";
            }
        }

        if (bestScore == float.MaxValue) { return false; }

        normal = bestNormal;
        hitWorld = bestHit;
        info = bestInfo;
        return true;
    }

    private static Vector2 SampleLevelCurrent(Character sampleCharacter, out int triggerCount)
    {
        triggerCount = 0;
        if (sampleCharacter?.AnimController?.Collider == null) { return Vector2.Zero; }

        var level = Level.Loaded;
        if (level?.LevelObjectManager == null) { return Vector2.Zero; }

        Vector2 totalFlowDisplay = Vector2.Zero;
        foreach (LevelObject levelObject in level.LevelObjectManager.GetAllObjects(sampleCharacter.WorldPosition, 100.0f))
        {
            if (levelObject?.Triggers == null) { continue; }

            foreach (LevelTrigger trigger in levelObject.Triggers)
            {
                if (trigger?.PhysicsBody == null) { continue; }
                if (!trigger.Triggerers.Contains(sampleCharacter)) { continue; }

                Vector2 flow = trigger.GetWaterFlowVelocity();
                if (flow.LengthSquared() < 0.0001f) { continue; }

                if (trigger.ForceFalloff)
                {
                    float falloff = MathHelper.Clamp(
                        LevelTrigger.GetDistanceFactor(
                            sampleCharacter.AnimController.Collider,
                            trigger.PhysicsBody,
                            trigger.ColliderRadius),
                        0.0f,
                        1.0f);
                    flow *= falloff;
                }
                triggerCount++;
                totalFlowDisplay += flow;
            }
        }

        return ConvertUnits.ToSimUnits(totalFlowDisplay);
    }

    private void SpeakReport(string message)
    {
        if (character == null || !AI_NPCs.Plugin.IsOrderReportSpeechEnabled()) { return; }

        try
        {
            ChatMessageType chatType = ChatMessageType.Default;
            if (character.Inventory?.GetItemInLimbSlot(InvSlotType.Headset) != null)
            {
                chatType = ChatMessageType.Radio;
            }
            character.Speak(message, chatType, 0f, "ai_gather".ToIdentifier(), 0f);
        }
        catch (Exception ex)
        {
            LogFail($"failed to speak report message={message} error={ex.Message}");
        }
    }

    private void ClearTarget()
    {
        RemoveCurrentEscapeObjective();
        ResetCurrentEscapeState();
        targetItem = null;
        useTimer = 0f;
        ResetPerchState();
        RemoveSurfacePerchObjective();
    }

    private void ResetPerchState()
    {
        perchItem = null;
        perchValid = false;
        perchPosition = Vector2.Zero;
        perchNormal = Vector2.Zero;
        perchInfo = string.Empty;
        ResetPerchStuck();
    }

    private void RemoveSurfacePerchObjective()
    {
        RemoveSubObjective(ref gatherPerchObjective);
        gatherPerchTarget = null;
    }

    private void RemoveCurrentEscapeObjective()
    {
        bool previousSuppress = suppressCurrentEscapeAbandon;
        suppressCurrentEscapeAbandon = true;
        RemoveSubObjective(ref currentEscapeObjective);
        suppressCurrentEscapeAbandon = previousSuppress;
        currentEscapeTarget = null;
    }

    private void ResetCurrentEscapeState()
    {
        currentOverpowerTimer = 0f;
        currentEscapeTimer = 0f;
        currentEscapeStuckTimer = 0f;
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = 0.0;
        currentEscapeProgressPosition = Vector2.Zero;
        currentEscapeLastCurrent = Vector2.Zero;
        currentEscapeReissueCount = 0;
    }

    private void ResetPerchStuck()
    {
        stuckTimer = 0f;
        bestPerchError = float.MaxValue;
    }

    private void ResetPerchStuck(float initialError)
    {
        stuckTimer = 0f;
        bestPerchError = initialError;
    }

    private void CompleteGather(string reason)
    {
        finished = true;
        IsCompleted = true;
        ClearCrystalShardTarget(clearRejectedWeapons: true);
        RemoveSurfacePerchObjective();
        ClearTarget();
        DismissGatherCurrentOrder(reason);
        LogStep($"completed reason={reason} selected={selectedCount} gathered={gatheredCount}");
    }

    private void DismissGatherCurrentOrder(string reason)
    {
        if (objectiveManager == null || character == null) { return; }

        try
        {
            Order ownOrder = objectiveManager.GetOrder(this);
            if (ownOrder != null)
            {
                objectiveManager.DismissSelf(ownOrder);
                LogStep($"dismissed gather current order reason={reason} source=objective-manager");
                return;
            }

            if (character.CurrentOrders == null) { return; }
            foreach (Order order in character.CurrentOrders.ToList())
            {
                if (order == null || order.Identifier != Identifier) { continue; }
                objectiveManager.DismissSelf(order);
                LogStep($"dismissed gather current order reason={reason} source=current-orders");
                return;
            }
        }
        catch (Exception ex)
        {
            LogFail($"failed to dismiss gather current order reason={reason} error={ex.Message}");
        }
    }

    private void LogStep(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC Gather/C#/STEP] " + message);
    }

    private void LogFail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC Gather/C#/FAIL] " + message);
    }

    private string CharacterStateText()
    {
        string botName = character == null ? "nil" : character.Name.ToString();
        return $"bot={botName} hull={character?.CurrentHull?.ToString() ?? "nil"} sub={character?.Submarine?.ToString() ?? "nil"} pos={VecText(character?.WorldPosition ?? Vector2.Zero)} target={ItemText(targetItem)} shard={LevelObjectText(targetCrystalShard)} shardWeapon={ItemText(shardWeapon)} selected={selectedCount} gathered={gatheredCount}";
    }

    private static string ItemText(Item item)
    {
        if (item == null) { return "nil"; }
        return $"{item.Name} id={item.ID} prefab={item.Prefab?.Identifier.ToString() ?? "nil"} pos={VecText(item.WorldPosition)}";
    }

    private static string LevelObjectText(LevelObject levelObject)
    {
        if (levelObject == null) { return "nil"; }
        return $"{levelObject} prefab={levelObject.Prefab?.Identifier.ToString() ?? "nil"} pos={VecText(levelObject.WorldPosition)} health={levelObject.Health:0.0}";
    }

    private static string VecText(Vector2 value)
    {
        return $"({value.X:0.0},{value.Y:0.0})";
    }

    private static bool TryNormalize(Vector2 value, out Vector2 normalized)
    {
        float lengthSq = value.LengthSquared();
        if (lengthSq < 0.0001f)
        {
            normalized = Vector2.Zero;
            return false;
        }
        normalized = value / (float)Math.Sqrt(lengthSq);
        return true;
    }

    private static bool IsValidVector(Vector2 value)
    {
        return !float.IsNaN(value.X) && !float.IsInfinity(value.X) &&
            !float.IsNaN(value.Y) && !float.IsInfinity(value.Y);
    }

    private static Vector2 ClampLength(Vector2 value, float maxLength)
    {
        if (maxLength <= 0f) { return Vector2.Zero; }
        float lengthSq = value.LengthSquared();
        float maxLengthSq = maxLength * maxLength;
        if (lengthSq <= maxLengthSq || lengthSq < 0.0001f) { return value; }
        return value / (float)Math.Sqrt(lengthSq) * maxLength;
    }

    public override void Reset()
    {
        finished = false;
        targetItem = null;
        selectedCount = 0;
        gatheredCount = 0;
        useTimer = 0f;
        selectedGatherPrefabIdentifiers.Clear();
        gatherSearchOriginSet = false;
        gatherSearchOrigin = Vector2.Zero;
        CaptureGatherSearchOrigin("reset");
        ClearCrystalShardTarget(clearRejectedWeapons: true);
        ResetPerchState();
        RemoveSurfacePerchObjective();
        RemoveCurrentEscapeObjective();
        ResetCurrentEscapeState();
        suppressCurrentEscapeAbandon = false;
        suppressShardApproachAbandon = false;
        shardScanTimer = 0f;
        shardClearingReported = false;
        shardFailureReported = false;
        skippedCrystalShardTargets.Clear();
    }

    public override void OnAbandon()
    {
        LogFail($"abandoned {CharacterStateText()} gatherables={CountGatherableTargets()}");
        ClearCrystalShardTarget(clearRejectedWeapons: true);
        ClearTarget();
        base.OnAbandon();
        SteeringManager?.Reset();
    }

    private struct SurfacePerch
    {
        public Vector2 Normal;
        public Vector2 DesiredPosition;
        public Vector2 SteerDirection;
        public float PositionError;
        public string Info;
    }
}
