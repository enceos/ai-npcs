using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Linq;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

public class AIObjectiveMineNearbyOre : AIObjective
{
    public readonly struct MiningPerchDebugMarker
    {
        public readonly Character Character;
        public readonly Vector2 Position;
        public readonly float Size;

        public MiningPerchDebugMarker(Character character, Vector2 position, float size)
        {
            Character = character;
            Position = position;
            Size = size;
        }
    }

    public enum MiningCurrentSampleResult
    {
        TargetClearanceRejected,
        TerrainOrHullRejected,
        RouteRejected, // retained for client debug compatibility; GoTo now owns route validation
        RayRejected,
        Valid,
        Selected
    }

    public readonly struct MiningCurrentSampleDebugMarker
    {
        public readonly Character Character;
        public readonly Vector2 Position;
        public readonly MiningCurrentSampleResult Result;
        public readonly float CurrentSpeed;
        public readonly float RawCurrentColorScale;

        public MiningCurrentSampleDebugMarker(
            Character character,
            Vector2 position,
            MiningCurrentSampleResult result,
            float currentSpeed,
            float rawCurrentColorScale)
        {
            Character = character;
            Position = position;
            Result = result;
            CurrentSpeed = currentSpeed;
            RawCurrentColorScale = rawCurrentColorScale;
        }
    }

    private readonly struct MiningCurrentTriggerSnapshot
    {
        public readonly LevelTrigger Trigger;
        public readonly Vector2 FlowDisplay;

        public MiningCurrentTriggerSnapshot(LevelTrigger trigger, Vector2 flowDisplay)
        {
            Trigger = trigger;
            FlowDisplay = flowDisplay;
        }
    }

    private readonly struct MiningCurrentScanCandidate
    {
        public readonly Vector2 Position;
        public readonly bool IsInitialPerch;

        public MiningCurrentScanCandidate(Vector2 position, bool isInitialPerch)
        {
            Position = position;
            IsInitialPerch = isInitialPerch;
        }
    }

    private sealed class MiningPerchCurrentScanState
    {
        public Item Target;
        public readonly List<MiningCurrentScanCandidate> Candidates = new List<MiningCurrentScanCandidate>();
        public readonly List<MiningCurrentTriggerSnapshot> CurrentTriggers = new List<MiningCurrentTriggerSnapshot>();
        public int NextCandidateIndex;
        public int RepositionStep;
        public float PlanningCutterRange;
        public float BaseMaxAimingSwimSpeed;
        public float RawCurrentColorScale;
        public float TargetClearanceRadius;
        public bool FullScanRequired;
        public bool HasInitialGeometry;
        public Vector2 InitialNormal;
        public Vector2 InitialTangent;
        public Vector2 InitialHitWorld;
        public string InitialInfo;
        public bool HasBest;
        public Vector2 BestPosition;
        public Vector2 BestCurrent;
        public float BestCurrentSpeed = float.MaxValue;
        public float BestRadius;
        public float BestTravelDistance = float.MaxValue;
        public int BestDebugMarkerIndex = -1;
        public float MinValidCurrentSpeed = float.MaxValue;
        public float MaxValidCurrentSpeed = float.MinValue;
        public bool HasClosestValidOuterRing;
        public Vector2 ClosestValidOuterRingPosition;
        public Vector2 ClosestValidOuterRingCurrent;
        public float ClosestValidOuterRingCurrentSpeed;
        public float ClosestValidOuterRingRadius;
        public float ClosestValidOuterRingTravelDistance = float.MaxValue;
        public int ClosestValidOuterRingDebugMarkerIndex = -1;
        public bool UniformCurrentOuterRingApplied;
        public int TargetClearanceRejected;
        public int TerrainOrHullRejected;
        public int RayRejected;
        public int ValidCount;
    }

    private sealed class WorldPositionTarget : ISpatialEntity
    {
        public Vector2 Position { get; private set; }
        public Vector2 WorldPosition { get; private set; }
        public Vector2 SimPosition { get; private set; }
        public Submarine Submarine => null;

        public WorldPositionTarget(Vector2 worldPosition)
        {
            SetWorldPosition(worldPosition);
        }

        public void SetWorldPosition(Vector2 worldPosition)
        {
            Position = worldPosition;
            WorldPosition = worldPosition;
            SimPosition = ConvertUnits.ToSimUnits(worldPosition);
        }
    }

    private enum MiningPerchApproachPhase
    {
        GoTo,
        Hold
    }

    private static readonly Dictionary<Character, MiningPerchDebugMarker> ActiveMiningPerchDebugMarkers = new Dictionary<Character, MiningPerchDebugMarker>();
    private static readonly Dictionary<Character, List<MiningCurrentSampleDebugMarker>> ActiveMiningCurrentSampleDebugMarkers = new Dictionary<Character, List<MiningCurrentSampleDebugMarker>>();

    public override Identifier Identifier { get; set; } = "mine_ore".ToIdentifier();

    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool ForceRun => true;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;
    public override bool AllowOutsideSubmarine => true;

    private AIObjectiveGetItem getPlasmaCutterObjective;
    private AIObjectiveGoTo gotoObjective;
    private AIObjectiveGoTo miningPerchApproachObjective;
    private WorldPositionTarget miningPerchApproachTarget;
    private AIObjectiveGoTo currentEscapeObjective;
    private WorldPositionTarget currentEscapeTarget;

    // Loose ore is picked up opportunistically while mining, then swept with
    // movement after all nearby ore nodes are mined.
    private AIObjectiveGoTo pickupOreObjective;
    private Item pickupOreTarget;
    private float pickupTimer;
    private float opportunisticPickupTimer;
    private float terrainDebugTimer;
    private bool pickupStartedLogged;
    private int selectedTargetCount;
    private int minedTargetCount;
    private int opportunisticPickupCompletedCount;
    private int opportunisticPickupFailedPassCount;
    private int pickupGetItemCompletedCount;
    private int pickupGetItemAbandonCount;
    private bool finished;

    private Item targetOre;
    private LevelObject targetCrystalShard;
    private Item miningPerchTarget;
    private bool miningPerchValid;
    private Vector2 miningPerchPosition;
    private Vector2 miningPerchNormal;
    private Vector2 miningPerchTangent;
    private Vector2 miningPerchHitWorld;
    private float miningPerchDesiredRadius = MiningPerchDistance;
    private string miningPerchInfo;
    private Item lastRejectedMiningPerchTarget;
    private int lastRejectedMiningPerchRepositionStep = int.MinValue;
    private float miningApproachStuckTimer;
    private float miningApproachBestError = float.MaxValue;
    private int miningApproachStuckRecoveryCount;
    private string miningApproachStuckKind = string.Empty;
    private double miningApproachStuckLastSampleTime;
    private bool miningApproachStallPending;
    private string pendingMiningApproachKind = string.Empty;
    private string pendingMiningApproachMode = string.Empty;
    private string pendingMiningApproachInfo = string.Empty;
    private float pendingMiningApproachError;
    private float pendingMiningApproachBestError;
    private float pendingMiningApproachStuckTimer;
    private Vector2 pendingMiningApproachSteerDirection;
    private float currentCompensationDebugTimer;
    private float strongCurrentEscapeProgress;
    private float currentEscapeTimer;
    private float currentEscapeStuckTimer;
    private float currentEscapeBestDistSq;
    private float currentEscapeClearTimer;
    private double currentEscapeLastStateTime;
    private Vector2 currentEscapeOrigin;
    private Vector2 currentEscapeProgressPosition;
    private int currentEscapeReissueCount;
    private Vector2 currentEscapeLastCurrent;
    private bool suppressCurrentEscapeAbandon;
    private bool suppressMiningPerchApproachAbandon;
    private bool suppressMiningTargetGotoAbandon;
    private MiningPerchApproachPhase miningPerchApproachPhase;
    private bool miningCutterReachLatched;
    private float miningCutterLiveRayLostTimer;
    private bool miningAimOppositionLatched;
    private bool directMiningPoseLatched;
    private float directMiningPoseLostSightTimer;
    private bool currentCompensationLatched;
    private MiningPerchCurrentScanState miningPerchCurrentScan;
    private Item miningPerchCurrentScanCompletedTarget;
    private int miningPerchCurrentScanCompletedRepositionStep = int.MinValue;
    private readonly List<MiningCurrentTriggerSnapshot> miningPerchLiveCurrentTriggers = new List<MiningCurrentTriggerSnapshot>();
    private float miningPerchLiveCurrentSampleTimer;
    private float miningPerchLiveStrongCurrentTimer;
    private bool miningPerchLiveStrongCurrentLatched;
    private bool crystalShardRetreatLatched;
    private bool crystalShardPoseLatched;
    private readonly HashSet<Item> skippedMiningTargets = new HashSet<Item>();
    private readonly HashSet<LevelObject> skippedCrystalShardTargets = new HashSet<LevelObject>();
    private readonly Dictionary<Item, float> miningTargetCooldowns = new Dictionary<Item, float>();
    private readonly Dictionary<LevelObject, float> crystalShardTargetCooldowns = new Dictionary<LevelObject, float>();
    private Vector2 miningSearchOrigin;
    private bool miningSearchOriginSet;
    private float oxygenReserveCheckTimer;
    private bool noGoodOxygenReserveReported;
    private float crystalShardDebugTimer;
    private float crystalShardScanDebugTimer;
    private float crystalShardLastHealth;
    private float crystalShardNoProgressTimer;
    private int crystalShardNoProgressRetryCount;
    private bool crystalShardReachedFiringPosition;
    private bool shardClearingReported;

    // Progress tracking via LevelResource.DeattachTimer
    private float lastDeattachTimer;
    private float noProgressTimer;
    private float detachSampleTimer;
    private int repositionStep;
    private int miningPoseRetryCount;
    private float miningBlockedPoseTimer;
    private float crystalShardBlockedPoseTimer;
    private float miningAimAcquisitionTimer;
    private float miningAimSwimBurstTimer;

    // Backoff when hugging
    private float backoffTimer;

    // ---- Tunables ----
    private const float LocalOreClusterRadius = 2500f;
    // Detect dangerous crystals before entering the distance we want to hold
    // while cutting them. Keep acquisition and firing stand-off independently
    // tunable so increasing awareness does not exceed the cutter's reach.
    private const float PriorityCrystalShardScanDistance = 400f;
    private const float CrystalShardStandOffMax = 450f;
    // Aim near the exposed end of the shard's damaging trigger instead of at
    // its wall-mounted root. The point remains inside the trigger so the
    // plasma-cutter ray still resolves the LevelObject as its damage target.
    private const float CrystalShardFootprintAimFraction = 0.75f;

    // How often we sample DeattachTimer to see if we're actually hitting the ore
    private const float DetachSampleInterval = 0.4f;
    // How long without progress before we reposition
    private const float NoProgressBeforeReposition = 1.2f;
    private const float BlockedPoseBeforeReposition = 2.0f;
    // Allow several current-aware rescans before cooling down a node that a
    // confirmed firing pose still cannot mine.
    private const int MiningPoseMaxRetries = 4;
    private const float MiningTargetRetryCooldown = 8.0f;

    // Approach / mining distance derived from cutter range
    private const float CloseEnoughMin = 140f;   // never closer than this "stop distance"
    private const float CloseEnoughMax = 650f;   // clamp to avoid stopping absurdly far

    // When too close, back off for this long
    private const float BackoffDuration = 1.5f;

    // Aim a little past the ore along the view direction
    private const float AimPastTarget = 160f;
    private const float TerrainProbeDistance = 900f;
    private const float TerrainProbeOvershoot = 160f;
    private const float TerrainProbeMaxHitDistance = 520f;
    private const float MiningPerchDistance = 200f;
    private const float MiningPerchTangentBias = 10f;
    private const float MiningPerchTargetClearancePadding = 50f;
    // Leave enough open water around the marker for the swimmer's torso,
    // rather than validating only the point used as the cutter's aim origin.
    private const float MiningPerchOpenWaterClearance = 50f;
    // Hand control over from GoTo early enough to acquire the ore with the live
    // cutter ray while stationkeeping continues to pull the bot toward the perch.
    private const float MiningPerchHoldTolerance = 85f;
    // Keep the original 25-unit hysteresis so current near the boundary cannot
    // rapidly alternate control between GoTo and manual stationkeeping.
    private const float MiningPerchHoldReleaseTolerance = 110f;
    private const float MiningPerchFireTolerance = 45f;
    private const float MiningApproachStuckTimeout = 3.0f;
    private const float MiningApproachStuckProgressSlack = 20f;
    private const int MiningApproachMaxStuckRecoveries = 4;
    private const float MiningPerchGoToCloseEnough = MiningPerchHoldTolerance;
    private const float CrystalShardGoToCloseEnough = 40f;
    private const float MiningCutterReachReleasePadding = 50f;
    private const float MiningCutterLiveRayLossGrace = 0.25f;
    private const float DirectMiningPoseRangeReleasePadding = 40f;
    private const float DirectMiningPoseLostSightGrace = 0.2f;
    private const float MiningCurrentScanMinRadius = 80f;
    private const float MiningCurrentScanMaxRadius = 200f;
    // 80, 100, ... 200: keep the step exactly divisible into the configured
    // annulus so the maximum-radius ring is always sampled.
    private const float MiningCurrentScanRadialStep = 20f;
    private const int MiningCurrentScanAngularSamples = 24;
    private const int MiningCurrentScanSamplesPerFrame = 10;
    private const float MiningCurrentScanTieEpsilon = 0.0025f;
    // Debug colors use one fixed simulation-speed scale. They must not change
    // when the bot turns or when a candidate has a different aiming angle.
    private const float MiningCurrentDebugFullRedSpeed = 2.5f;
    private const float MiningPerchLiveCurrentSampleInterval = 0.15f;
    private const float CurrentCompensationEnterThreshold = 0.06f;
    private const float CurrentCompensationExitThreshold = 0.03f;
    private const float CurrentFeedForwardGain = 1.35f;
    private const float CurrentVelocityFeedbackGain = 0.45f;
    // Cap the correction independently from the requested movement so a
    // strong sampled flow cannot replace the perch direction with its inverse.
    private const float CurrentCompensationMaxCorrection = 0.75f;
    private const float CurrentCompensationMaxCommand = 1.25f;
    private const float CurrentCompensationDebugInterval = 1.0f;
    private const float StrongCurrentSpeedMargin = 1.05f;
    private const float StrongCurrentReleaseMargin = 0.93f;
    private const float StrongCurrentOverpowerDuration = 0.35f;
    // Keep current recovery local to the ore cluster. The guide can be refreshed
    // as clearance changes, but every refreshed point remains inside this radius
    // measured from the position where the escape began.
    private const float StrongCurrentEscapeMaxDistance = 500f;
    private const float StrongCurrentEscapeGuideLookAhead = StrongCurrentEscapeMaxDistance;
    private const float StrongCurrentEscapeGuideRefreshDistance = 300f;
    private const float StrongCurrentEscapeRequiredClearance = 50f;
    private const float StrongCurrentEscapeClearanceEpsilon = 0.5f;
    // Keep the rolling guide inside GoTo's completion radius so the required
    // condition (our current sensor) is evaluated throughout the escape.
    private const float StrongCurrentEscapeSensorEvaluationRadius = 1500f;
    private const float StrongCurrentEscapeClearDuration = 0.35f;
    private const float StrongCurrentEscapeTimeout = 8f;
    private const float StrongCurrentEscapeReissueStuckDuration = 1.25f;
    private const int StrongCurrentEscapeMaxReissues = 5;
    private const float StrongCurrentEscapeProgressSlack = 20f;
    private const string StrongCurrentReport = "I can't hold position reliably, the current is too strong.";

    // Check twice per second while mining and take every loose ore item already
    // inside the character's real interaction range. This pass never moves.
    private const float OpportunisticPickupInterval = 0.5f;

    // After all ore mined, try picking up for this long
    private const float PickupDuration = 10f;
    private const float PickupGoToCloseEnough = 40f;
    private const float PickupOpenWaterGoToCloseEnough = 15f;
    private const float PickupOpenWaterScanMinRadius = 60f;
    private const float PickupOpenWaterScanMaxRadius = 100f;
    private const float PickupOpenWaterScanRadialStep = 20f;
    private const int PickupOpenWaterScanAngularSamples = 24;
    private const float PickupMaxDistance = 4500f;
    private const string PickupInventoryFullReport = "My pockets are full.";
    private const string MissingPlasmaCutterReport = "I need a plasma cutter.";
    private const string MissingPlasmaCutterOxygenReport = "I need a full oxygen tank for the plasma cutter.";
    private const string NoGoodOxygenReserveReport = "Slotting in my last oxygen tank.";
    private const string CompleteSweepReport = "Finished the ore sweep.";
    private const string ShardClearingReport = "Clearing out spiky ice shards.";
    private const string ShardClearingContext = "You've encountered spiky ice shards while mining. Say that you're clearing them out. Add flavor you deem necessary to your speech.";
    private const string CrystalShardBlockedReport = "The spiky ice shards are blocking me.";
    private const float CrystalShardScanDebugInterval = 0.5f;
    private const float CrystalShardNoProgressTimeout = 1.0f;
    private const int CrystalShardMaxNoProgressRetries = 2;
    private const float LowPlasmaCutterOxygenThreshold = 1f;
    private const float UsablePlasmaCutterOxygenThreshold = 5f;
    private const float GoodSpareOxygenThreshold = 50f;
    private const float OxygenReserveCheckInterval = 10f;
    // Aiming turns the swimmer toward the cursor. If the perch lies behind that
    // facing direction, vanilla reduces velocity interpolation sharply. Give
    // the bot a short grace period to acquire a usable beam, then let it swim
    // normally for a brief burst before trying to aim again.
    private const float AimingApproachOpposedDotThreshold = -0.2f;
    private const float AimingApproachOpposedReleaseDotThreshold = -0.05f;
    private const float AimingApproachAcquireGrace = 0.25f;
    private const float AimingApproachSwimBurstDuration = 0.55f;
    private const float CrystalShardRetreatReleasePadding = 30f;
    private const float CrystalShardPoseNearReleasePadding = 15f;
    private const float CrystalShardPoseFarReleasePadding = 25f;
    private const float CrystalShardSwitchMinAdvantage = 50f;
    private const float CrystalShardSwitchRelativeAdvantage = 0.15f;

    private static readonly Identifier OreTag = "ore".ToIdentifier();
    private static readonly Identifier PlasmaCutterTag = "plasmacutter".ToIdentifier();
    private static readonly Identifier OxygenSourceTag = "oxygensource".ToIdentifier();
    private static readonly Identifier RefillableOxygenSourceTag = "refillableoxygensource".ToIdentifier();
    private static readonly Identifier IgnoreByAITag = "ignorebyai".ToIdentifier();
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
    // Keep crystal-shard fallback poses unchanged; their safety stand-off is
    // tuned separately from the ore-mining perch.
    private static readonly float[] CrystalShardStandOffTangentOffsets =
    {
        MiningPerchTangentBias,
        -45f,
        45f,
        -85f,
        85f
    };

    public static List<MiningPerchDebugMarker> GetActiveMiningPerchDebugMarkers()
    {
        var markers = new List<MiningPerchDebugMarker>();
        List<Character> staleCharacters = null;
        foreach (var kvp in ActiveMiningPerchDebugMarkers)
        {
            Character markerCharacter = kvp.Key;
            if (markerCharacter == null || markerCharacter.Removed)
            {
                if (staleCharacters == null)
                {
                    staleCharacters = new List<Character>();
                }
                staleCharacters.Add(markerCharacter);
                continue;
            }
            markers.Add(kvp.Value);
        }
        if (staleCharacters != null)
        {
            foreach (Character staleCharacter in staleCharacters)
            {
                ActiveMiningPerchDebugMarkers.Remove(staleCharacter);
            }
        }
        return markers;
    }

    public static List<MiningCurrentSampleDebugMarker> GetActiveMiningCurrentSampleDebugMarkers()
    {
        var markers = new List<MiningCurrentSampleDebugMarker>();
        List<Character> staleCharacters = null;
        foreach (var kvp in ActiveMiningCurrentSampleDebugMarkers)
        {
            Character markerCharacter = kvp.Key;
            if (markerCharacter == null || markerCharacter.Removed)
            {
                if (staleCharacters == null)
                {
                    staleCharacters = new List<Character>();
                }
                staleCharacters.Add(markerCharacter);
                continue;
            }
            markers.AddRange(kvp.Value);
        }
        if (staleCharacters != null)
        {
            foreach (Character staleCharacter in staleCharacters)
            {
                ActiveMiningCurrentSampleDebugMarkers.Remove(staleCharacter);
            }
        }
        return markers;
    }

    public AIObjectiveMineNearbyOre(Character character, AIObjectiveManager manager, float priorityModifier)
        : base(character, manager, priorityModifier)
    {
        CaptureMiningSearchOrigin("created");
        LogStep($"created clusterOrigin={VecText(miningSearchOrigin)} clusterRadius={LocalOreClusterRadius:0.0} {CharacterStateText()}");
    }

    public override void OnSelected()
    {
        EnsureMiningSearchOrigin("selected");
        LogStep($"selected clusterOrigin={VecText(miningSearchOrigin)} clusterRadius={LocalOreClusterRadius:0.0} {CharacterStateText()} visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)}");
        base.OnSelected();
    }

    public override float GetPriority()
    {
        if (finished)
        {
            Priority = 0f;
            return Priority;
        }

        // Keep high even without a target so outside bots don't get pre-empted.
        Priority = 120f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return IsCompleted;
    }

    public override void Update(float deltaTime)
    {
        float safeDeltaTime = Math.Max(0f, deltaTime);
        TickMiningTargetCooldowns(safeDeltaTime);
        base.Update(deltaTime);

        // Run after the normal objective update so a newly detached mining
        // target is booked and cleared before it can be transferred or stacked.
        TickOpportunisticOrePickup(safeDeltaTime);
    }

    private void CaptureMiningSearchOrigin(string reason)
    {
        if (character == null) { return; }
        miningSearchOrigin = character.WorldPosition;
        miningSearchOriginSet = true;
        LogStep($"local cluster origin set reason={reason} origin={VecText(miningSearchOrigin)} radius={LocalOreClusterRadius:0.0}");
    }

    private Vector2 EnsureMiningSearchOrigin(string reason)
    {
        if (!miningSearchOriginSet)
        {
            CaptureMiningSearchOrigin(reason);
        }
        return miningSearchOrigin;
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon) { return; }

        CheckOxygenReserveWarning(deltaTime);
        crystalShardScanDebugTimer -= deltaTime;

        if (ActStrongCurrentEscape(deltaTime))
        {
            return;
        }

        // GoTo subobjectives detect a stalled approach from AbortCondition
        // while they own execution. Handle the queued recovery only
        // after control returns to this parent objective.
        if (HandlePendingMiningApproachStall())
        {
            return;
        }

        // 0) If we're in pickup mode (only happens when no more mineable nodes found), do it.
        if (pickupTimer > 0f)
        {
            if (HasTemporarilySkippedMiningWork())
            {
                // A cooled-down target is unfinished work, not proof that the
                // mining sweep is complete. Resume target selection when its
                // retry window opens instead of completing from pickup mode.
                LogStep("pickup paused while temporarily skipped mining work cools down");
                pickupTimer = 0f;
                RemoveSubObjective(ref pickupOreObjective);
                pickupOreTarget = null;
                return;
            }

            if (!pickupStartedLogged)
            {
                pickupStartedLogged = true;
                LogPickupSnapshot("started");
            }

            LevelObject pickupPriorityCrystalShard = FindPriorityCrystalShard();
            if (pickupPriorityCrystalShard != null)
            {
                LogStep($"pickup interrupted by priority crystal shard target={LevelObjectText(pickupPriorityCrystalShard)} {CharacterStateText()}");
                pickupTimer = 0f;
                RemoveSubObjective(ref pickupOreObjective);
                pickupOreTarget = null;
                SwitchCrystalShardTarget(pickupPriorityCrystalShard, "priority crystal shard interrupted pickup");
            }
            else
            {
                pickupTimer -= deltaTime;
                ActPickupLooseOre();
                if (finished)
                {
                    return;
                }
                if (pickupTimer <= 0f)
                {
                    LogPickupSnapshot("timer expired; completing");
                    CompleteMiningObjective("pickup timer expired", reportSuccess: false);
                }
                return;
            }
        }

        // 1) Back off when hugging (don't use GoTo for this; GoTo always moves toward the target).
        if (backoffTimer > 0f)
        {
            backoffTimer -= deltaTime;
            ActBackoff(deltaTime);
            return;
        }

        // Do the target-existence portion of preflight before fetching or
        // refuelling a cutter. This avoids an equipment trip when there is
        // nothing left to cut, while leaving the exact tool-range ray check
        // until the actual cutter is known.
        if (targetOre == null && targetCrystalShard == null &&
            CountMineableTargets(visibleOnly: false, includeSkipped: false) <= 0 &&
            FindPriorityCrystalShard() == null)
        {
            if (HasTemporarilySkippedMiningWork()) { return; }
            BeginPickupSweep("preflight found no available attached mining targets");
            return;
        }

        // 2) Ensure plasma cutter equipped
        var cutter = character.GetEquippedItem("plasmacutter");
        if (cutter == null)
        {
            cutter = character.Inventory.FindItemByTag(PlasmaCutterTag);
            if (cutter != null)
            {
                character.AIController.TakeItem(cutter, character.Inventory, equip: true, wear: false);
            }
        }

        if (cutter == null || !character.HasEquippedItem("plasmacutter"))
        {
            TryAddSubObjective(ref getPlasmaCutterObjective,
                () => new AIObjectiveGetItem(character, PlasmaCutterTag, objectiveManager, equip: true)
                {
                    AllowStealing = false
                },
                onCompleted: () =>
                {
                    if (getPlasmaCutterObjective?.TargetItem != null)
                    {
                        getPlasmaCutterObjective.TargetItem.DontCleanUp = true;
                    }
                },
                onAbandon: () =>
                {
                    SpeakReport(MissingPlasmaCutterReport);
                    LogFail($"plasma cutter required but get-item objective abandoned {CharacterStateText()}");
                    Abandon = true;
                });

            return;
        }

        if (!EnsurePlasmaCutterHasUsableOxygen(cutter))
        {
            return;
        }

        float range = GetCutterRange(cutter);

        LevelObject priorityCrystalShard = FindPriorityCrystalShard();
        if (priorityCrystalShard != null &&
            targetCrystalShard != priorityCrystalShard &&
            ShouldSwitchPriorityCrystalShard(priorityCrystalShard, out string shardSwitchReason))
        {
            SwitchCrystalShardTarget(priorityCrystalShard, shardSwitchReason);
        }

        if (targetCrystalShard != null)
        {
            if (ActCrystalShardTarget(deltaTime, cutter, range))
            {
                return;
            }
        }

        // 3) If we have a target, approach and mine until it detaches (IsAttached becomes false)
        if (targetOre != null)
        {
            if (targetOre.Removed)
            {
                LogFail($"target removed before detachment could be recorded; clearing target={ItemText(targetOre)} {CharacterStateText()}");
                ClearTarget();
                return;
            }

            var holdable = targetOre.GetComponent<Holdable>();
            bool attached = holdable == null ? true : holdable.IsAttached;

            // Selection requires an attached world item, so IsMineableMiningTarget
            // becomes false at the exact moment mining succeeds. Record that
            // transition before reapplying the selection-only predicate.
            if (!attached)
            {
                minedTargetCount++;
                LogStep($"target detached minedCount={minedTargetCount} target={ItemText(targetOre)} visibleMineables={CountMineableTargets(visibleOnly: true)} looseCandidates={CountLooseOreCandidatesOnly()} {CharacterStateText()}");
                ClearTarget();
                return;
            }

            if (targetOre.ParentInventory != null)
            {
                LogStep($"target left world and was collected before detachment bookkeeping target={ItemText(targetOre)} {CharacterStateText()}");
                ClearTarget();
                return;
            }

            if (!IsMiningTargetIdentity(targetOre))
            {
                LogFail($"target identity invalid; clearing target={ItemText(targetOre)} {CharacterStateText()}");
                ClearTarget();
                return;
            }

            float dist = Vector2.Distance(character.WorldPosition, targetOre.WorldPosition);
            bool canSee = character.CanSeeTarget(targetOre);
            terrainDebugTimer -= deltaTime;

            // The terrain-normal 200-unit perch is always sampled first. Keep it only
            // when the point is valid and has no sampled current; even a
            // manageable current justifies checking the annulus for still water.
            MonitorSelectedMiningPerchCurrent(deltaTime, targetOre);
            if (ActMiningPerchCurrentScan(deltaTime, targetOre, cutter, range))
            {
                return;
            }

            if (TryGetMiningPerch(targetOre, cutter, range, out TerrainAlignment miningPerch))
            {
                ResetDirectMiningPoseHysteresis();

                RepairTool repairTool = cutter.GetComponent<RepairTool>();
                Vector2 barrelWorld = GetCutterBarrelWorld(cutter, repairTool);
                float beamTargetDistance = Vector2.Distance(barrelWorld, targetOre.WorldPosition);
                float targetRadius = GetTargetApproxRadius(targetOre);
                // The beam only has to reach the ore's collision shape, not its
                // center. Once that is possible, leave GoTo pathing and aim/fire
                // while manual steering continues toward the selected perch. A
                // wider release boundary keeps barrel/animation jitter from
                // handing control back to GoTo immediately after acquisition.
                float cutterReachDistance = range + targetRadius;
                bool rawCutterReach = beamTargetDistance <= cutterReachDistance;
                bool inCutterReach = UpdateMiningCutterReachLatch(
                    beamTargetDistance,
                    cutterReachDistance);
                MiningPerchApproachPhase perchPhase = UpdateMiningPerchApproachPhase(
                    miningPerch);

                if (!inCutterReach)
                {
                    ResetMiningAimApproachState();
                }
                if (perchPhase == MiningPerchApproachPhase.GoTo)
                {
                    // Let AIObjectiveGoTo own the entire approach so it can use
                    // outside pathing around cave terrain. Manual steering is
                    // reserved for stationkeeping after the perch is reached.
                    character.ClearInput(InputType.Aim);
                    ResetMiningAimApproachState();
                    if (TrackMiningPerchStuck(miningPerch, atPerch: false, shouldUseCutter: false, mode: "goto"))
                    {
                        return;
                    }
                    if (TryApproachMiningPerchWithGoTo(miningPerch, dist))
                    {
                        return;
                    }
                    // If GoTo could not be queued, retry next update instead of
                    // silently falling back to direct manual steering.
                    return;
                }

                RemoveSubObjective(ref gotoObjective);
                RemoveMiningPerchApproachObjective();
                SteeringManager?.Reset();

                bool atPerch = perchPhase == MiningPerchApproachPhase.Hold;
                float aimOriginDist = Vector2.Distance(miningPerch.AimOrigin, targetOre.WorldPosition);
                string steerMode = atPerch ? "hold-perch" : "manual-to-perch";
                Vector2 desiredSteering = Vector2.Zero;
                if (!atPerch)
                {
                    desiredSteering = miningPerch.SteerDirection;
                }
                else if (miningPerch.PositionError > 8f)
                {
                    desiredSteering = miningPerch.SteerDirection * 0.25f;
                }

                Vector2 aimDir = targetOre.WorldPosition - barrelWorld;
                if (!TryNormalize(aimDir, out aimDir))
                {
                    aimDir = -miningPerch.Normal;
                }

                // Do not hold Aim continuously while approaching a perch that
                // lies substantially behind the aiming-facing direction. The
                // cutter first gets a short acquisition window; if its ray is
                // still unusable, release Aim for a swim burst. A confirmed
                // cutter ray cancels the burst immediately and keeps firing
                // uninterrupted, and reaching the perch always reacquires Aim.
                bool aimReleasedForSwimming = false;
                if (atPerch || !inCutterReach)
                {
                    ResetMiningAimApproachState();
                }
                else if (miningAimSwimBurstTimer > 0f)
                {
                    miningAimSwimBurstTimer = Math.Max(
                        0f,
                        miningAimSwimBurstTimer - Math.Max(0f, deltaTime));
                    aimReleasedForSwimming = true;
                    character.ClearInput(InputType.Aim);
                }

                // A current-aware perch is accepted only after a hypothetical
                // cutter ray reaches this ore. Allow Aim to acquire that real
                // ray at the perch even when the cutter's present, unrotated
                // barrel position lies outside the coarse center-distance
                // reach test. Firing still requires PrepareCutterForTarget to
                // confirm the live barrel ray and its safety.
                bool shouldAim = (inCutterReach || atPerch) && !aimReleasedForSwimming;
                float cutterAngle = float.MaxValue;
                string blockedReason = aimReleasedForSwimming
                    ? $"aim released for approach swim burst remaining={miningAimSwimBurstTimer:0.00}s"
                    : "not aiming";
                bool liveTargetRayConfirmed = false;
                bool cutterReady = shouldAim && PrepareCutterForTarget(
                    cutter,
                    targetOre.WorldPosition,
                    range,
                    targetOre,
                    null,
                    out cutterAngle,
                    out blockedReason,
                    out liveTargetRayConfirmed);

                bool movementStronglyOpposed = IsAimingMovementStronglyOpposed(
                    desiredSteering,
                    out float aimMovementAlignment);
                if (!atPerch && shouldAim && !cutterReady && movementStronglyOpposed)
                {
                    miningAimAcquisitionTimer += Math.Max(0f, deltaTime);
                    if (miningAimAcquisitionTimer >= AimingApproachAcquireGrace)
                    {
                        string acquisitionFailure = blockedReason;
                        miningAimAcquisitionTimer = 0f;
                        miningAimSwimBurstTimer = AimingApproachSwimBurstDuration;
                        aimReleasedForSwimming = true;
                        shouldAim = false;
                        character.ClearInput(InputType.Aim);
                        blockedReason = $"aim released for approach swim burst after {acquisitionFailure}";
                        LogStep($"mining approach released aim target={ItemText(targetOre)} alignment={aimMovementAlignment:0.00} threshold={AimingApproachOpposedDotThreshold:0.00} burst={AimingApproachSwimBurstDuration:0.00}s reason={acquisitionFailure} perchError={miningPerch.PositionError:0.0} {CharacterStateText()}");
                    }
                }
                else
                {
                    miningAimAcquisitionTimer = 0f;
                    if (cutterReady)
                    {
                        // Once the beam is usable, never interrupt active cutting
                        // with an approach swim burst.
                        miningAimSwimBurstTimer = 0f;
                    }
                }

                // A confirmed live ray is stronger reach evidence than the
                // center-distance approximation. Latch it so inReach reflects
                // what the plasma cutter can actually hit from this pose.
                if (cutterReady && !inCutterReach)
                {
                    miningCutterReachLatched = true;
                    inCutterReach = true;
                    LogStep($"mining cutter reach latch=entered source=confirmed-ray target={ItemText(targetOre)} beamDist={beamTargetDistance:0.0} approximateEnter={cutterReachDistance:0.0} {CharacterStateText()}");
                }

                // Coarse barrel distance only decides when aiming may begin.
                // Once the bot has drifted outside the hold band, retain manual
                // stationkeeping only while the real cutter ray still hits the
                // intended ore. A short grace absorbs animation/rotation jitter.
                if (UpdateMiningPerchLiveRayRelease(
                    deltaTime,
                    miningPerch,
                    liveTargetRayConfirmed,
                    blockedReason))
                {
                    character.ClearInput(InputType.Aim);
                    character.ClearInput(cutter.IsShootable ? InputType.Shoot : InputType.Use);
                    ResetMiningAimApproachState();
                    ResetMiningApproachStuckTracker();
                    SteeringManager?.Reset();
                    TryApproachMiningPerchWithGoTo(miningPerch, dist);
                    return;
                }
                bool shouldUseCutter = inCutterReach && cutterReady;

                if (SteerManualWithCurrentCompensation(deltaTime, desiredSteering, steerMode, aimDir)) { return; }
                if (TrackMiningPerchStuck(miningPerch, atPerch, shouldUseCutter, "manual")) { return; }
                // While still moving, aiming is opportunistic. Only treat an
                // obstructed beam as a failed pose after reaching the perch;
                // otherwise a normal rotation delay could reject a good pose.
                // At a validated perch, failure to acquire a live cutter ray is
                // itself a pose failure. Do not require the coarse reach latch,
                // or an unrotated barrel can hold the bot here indefinitely.
                if (TrackOreBlockedPose(deltaTime, atPerch, shouldUseCutter, blockedReason)) { return; }

                if (terrainDebugTimer <= 0f)
                {
                    terrainDebugTimer = 1f;
                    LogStep($"mining perch active target={ItemText(targetOre)} perchPhase={perchPhase} atPerch={atPerch} steerMode={steerMode} fire={shouldUseCutter} aim={shouldAim} aimReleasedForSwimming={aimReleasedForSwimming} aimOpposedLatched={miningAimOppositionLatched} aimMovementAlignment={aimMovementAlignment:0.00} aimAcquireTimer={miningAimAcquisitionTimer:0.00} aimSwimBurstTimer={miningAimSwimBurstTimer:0.00} canSee={canSee} ray={blockedReason} liveTargetRay={liveTargetRayConfirmed} rayLostTimer={miningCutterLiveRayLostTimer:0.00}/{MiningCutterLiveRayLossGrace:0.00} cutterAngleDeg={MathHelper.ToDegrees(cutterAngle):0.0} inReach={inCutterReach} rawInReach={rawCutterReach} range={range:0.0} beamDist={beamTargetDistance:0.0} targetRadius={targetRadius:0.0} bodyDist={dist:0.0} aimDist={aimOriginDist:0.0} perchError={miningPerch.PositionError:0.0} bodyPerchError={miningPerch.BodyPositionError:0.0} holdTol={MiningPerchHoldTolerance:0.0} holdRelease={MiningPerchHoldReleaseTolerance:0.0} normalDist={miningPerch.NormalDistance:0.0} normalErr={miningPerch.NormalError:0.0} tangentErr={miningPerch.TangentError:0.0} perch={VecText(miningPerch.DesiredPosition)} aimOrigin={VecText(miningPerch.AimOrigin)} normal={VecText(miningPerch.Normal)} info={miningPerch.Info}");
                }
                if (shouldUseCutter)
                {
                    if (UseCutterAndTrackProgress(deltaTime, cutter, holdable)) { return; }
                }

                return;
            }

            // The aim/swim burst state only belongs to a confirmed mining
            // perch approach. Do not carry it into the direct fallback path.
            ResetMiningAimApproachState();

            float oreSize = GetTargetApproxRadius(targetOre);
            float desiredDist = MathHelper.Clamp(range * 0.85f + oreSize, CloseEnoughMin, CloseEnoughMax);
            float dither = (repositionStep % 3) * 45f;
            desiredDist += dither;
            float bandMin = Math.Max(60f, desiredDist - 35f);
            float bandMax = desiredDist + 85f;

            Vector2 toTarget = targetOre.WorldPosition - character.WorldPosition;
            Vector2 dir = toTarget.LengthSquared() > 0.001f ? Vector2.Normalize(toTarget) : Vector2.UnitX;
            bool tooClose = dist < bandMin;
            bool inRange = dist <= range * 1.05f;
            bool inBand = dist >= bandMin && dist <= bandMax;
            bool directPoseReady = UpdateDirectMiningPoseHysteresis(
                deltaTime,
                canSee,
                dist,
                range,
                bandMax,
                inRange && (inBand || tooClose));

            if (directPoseReady)
            {
                ResetMiningApproachStuckTracker();
                miningApproachStuckRecoveryCount = 0;
                RemoveSubObjective(ref gotoObjective);
                SteeringManager?.Reset();
                Vector2 desiredSteering = Vector2.Zero;

                if (tooClose)
                {
                    desiredSteering = -dir;
                }
                else if (dist < desiredDist)
                {
                    desiredSteering = -dir * 0.35f;
                }
                else if (dist > desiredDist + 40f)
                {
                    desiredSteering = dir * 0.35f;
                }
                // LOS grace owns navigation only. A temporary visibility loss
                // can keep manual steering active, but never authorizes firing.
                bool cutterReady = false;
                string blockedReason = "waiting for direct line of sight";
                if (canSee)
                {
                    cutterReady = PrepareCutterForTarget(
                        cutter,
                        targetOre.WorldPosition,
                        range,
                        targetOre,
                        null,
                        out _,
                        out blockedReason);
                }
                if (SteerManualWithCurrentCompensation(deltaTime, desiredSteering, "direct-cutter", dir)) { return; }
                if (TrackOreBlockedPose(deltaTime, true, cutterReady, blockedReason)) { return; }
                if (cutterReady && UseCutterAndTrackProgress(deltaTime, cutter, holdable)) { return; }
                return;
            }

            miningBlockedPoseTimer = 0f;

            // Not in band/LOS/range: approach but stop at desiredDist and avoid slamming into the ore.
            if (!canSee || dist > bandMax * 1.4f)
            {
                if (TrackDirectMiningApproachStuck(dist, bandMax, dir, "goto"))
                {
                    return;
                }
                if (TryAddSubObjective(ref gotoObjective,
                    () => new AIObjectiveGoTo(targetOre, character, objectiveManager)
                    {
                        AllowGoingOutside = true,
                        AlwaysUseEuclideanDistance = true,
                        ExtraDistanceWhileSwimming = 60f,
                        ExtraDistanceOutsideSub = 60f,
                        UseDistanceRelativeToAimSourcePos = true
                    },
                    onAbandon: () =>
                    {
                        if (miningApproachStallPending || suppressMiningTargetGotoAbandon)
                        {
                            LogStep($"goto target yielded to approach-stall recovery target={ItemText(targetOre)} {CharacterStateText()}");
                            return;
                        }
                        LogFail($"goto target abandoned target={ItemText(targetOre)} visible={(targetOre != null && !targetOre.Removed && character.CanSeeTarget(targetOre))} dist={(targetOre == null ? -1f : Vector2.Distance(character.WorldPosition, targetOre.WorldPosition)):0.0} {CharacterStateText()}");
                        ClearTarget();
                    },
                    onCompleted: () => { }))
                {
                    gotoObjective.CloseEnough = desiredDist;

                    gotoObjective.requiredCondition = () =>
                    {
                        if (targetOre == null || targetOre.Removed) { return true; }

                        float d = Vector2.Distance(character.WorldPosition, targetOre.WorldPosition);
                        return character.CanSeeTarget(targetOre) && d >= bandMin && d <= bandMax;
                    };
                    gotoObjective.AbortCondition = ignoredObjective =>
                    {
                        if (targetOre == null || targetOre.Removed || character == null)
                        {
                            return false;
                        }

                        float d = Vector2.Distance(character.WorldPosition, targetOre.WorldPosition);
                        Vector2 liveDirection = targetOre.WorldPosition - character.WorldPosition;
                        if (!TryNormalize(liveDirection, out liveDirection))
                        {
                            liveDirection = dir;
                        }
                        return QueueMiningApproachStallIfNeeded(
                            Math.Max(0f, d - bandMax),
                            d <= bandMax,
                            "direct",
                            "goto",
                            liveDirection,
                            $"distance={d:0.0} bandMax={bandMax:0.0}");
                    };
                }
            }
            else
            {
                // Close enough that manual steering is smoother than pathing.
                RemoveSubObjective(ref gotoObjective);
                if (SteerManualWithCurrentCompensation(deltaTime, dir, "manual-approach")) { return; }
                if (TrackDirectMiningApproachStuck(dist, bandMax, dir, "manual")) { return; }
            }

            return;
        }

        // 4) No target: find next attached ore node in the area
        targetOre = FindOrePreferVisible();

        if (targetOre == null)
        {
            if (HasTemporarilySkippedMiningWork()) { return; }
            BeginPickupSweep("no available mine targets in range");
            return;
        }

        selectedTargetCount++;
        bool selectedVisible = character.CanSeeTarget(targetOre);
        LogStep($"selected target #{selectedTargetCount} target={ItemText(targetOre)} visible={selectedVisible} visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)} {CharacterStateText()}");
        ResetProgressTracking();
    }

    private void ResetProgressTracking()
    {
        lastDeattachTimer = 0f;
        noProgressTimer = 0f;
        detachSampleTimer = 0f;
        miningPoseRetryCount = 0;
        miningBlockedPoseTimer = 0f;
        ResetMiningAimApproachState();
        ResetDirectMiningPoseHysteresis();
        terrainDebugTimer = 0f;
        currentCompensationLatched = false;
        strongCurrentEscapeProgress = 0f;
        currentEscapeTimer = 0f;
        currentEscapeStuckTimer = 0f;
        currentEscapeBestDistSq = float.MaxValue;
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = 0.0;
        currentEscapeOrigin = Vector2.Zero;
        currentEscapeProgressPosition = Vector2.Zero;
        currentEscapeReissueCount = 0;
        currentEscapeLastCurrent = Vector2.Zero;
        suppressCurrentEscapeAbandon = false;
        suppressMiningTargetGotoAbandon = false;
        miningApproachStuckRecoveryCount = 0;
        // Every newly selected ore node starts by testing the ordinary perch.
        repositionStep = 0;
        lastRejectedMiningPerchTarget = null;
        lastRejectedMiningPerchRepositionStep = int.MinValue;
        miningPerchCurrentScan = null;
        miningPerchCurrentScanCompletedTarget = null;
        miningPerchCurrentScanCompletedRepositionStep = int.MinValue;
        miningPerchLiveCurrentSampleTimer = 0f;
        miningPerchLiveStrongCurrentTimer = 0f;
        miningPerchLiveStrongCurrentLatched = false;
        miningPerchLiveCurrentTriggers.Clear();
        ClearMiningCurrentSampleDebugMarkers();
        ClearMiningPerch();
    }

    private void ClearTarget()
    {
        targetOre = null;
        RemoveSubObjective(ref gotoObjective);
        RemoveCurrentEscapeObjective();
        ResetProgressTracking();
        backoffTimer = 0f;
    }

    private void ClearCrystalShardTarget()
    {
        targetCrystalShard = null;
        RemoveSubObjective(ref gotoObjective);
        RemoveCurrentEscapeObjective();
        crystalShardDebugTimer = 0f;
        crystalShardLastHealth = 0f;
        crystalShardNoProgressTimer = 0f;
        crystalShardNoProgressRetryCount = 0;
        crystalShardReachedFiringPosition = false;
        crystalShardBlockedPoseTimer = 0f;
        ResetCrystalShardMovementHysteresis();
        backoffTimer = 0f;
    }

    private void SwitchCrystalShardTarget(LevelObject levelObject, string reason)
    {
        if (levelObject == null || levelObject == targetCrystalShard) { return; }
        ClearTarget();
        targetCrystalShard = levelObject;
        crystalShardDebugTimer = 0f;
        crystalShardLastHealth = levelObject.Health;
        crystalShardNoProgressTimer = 0f;
        crystalShardNoProgressRetryCount = 0;
        crystalShardReachedFiringPosition = false;
        crystalShardBlockedPoseTimer = 0f;
        selectedTargetCount++;
        TryReportShardClearing(levelObject);
        LogStep($"selected target #{selectedTargetCount} target={LevelObjectText(targetCrystalShard)} reason={reason} visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)} {CharacterStateText()}");
    }

    private void SwitchTarget(Item item, string reason)
    {
        if (item == null || item == targetOre) { return; }
        ClearCrystalShardTarget();
        RemoveSubObjective(ref gotoObjective);
        RemoveCurrentEscapeObjective();
        targetOre = item;
        ResetProgressTracking();
        backoffTimer = 0f;
        selectedTargetCount++;
        LogStep($"selected target #{selectedTargetCount} target={ItemText(targetOre)} reason={reason} visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)} {CharacterStateText()}");
    }

    private bool ShouldSwitchPriorityCrystalShard(
        LevelObject candidate,
        out string reason)
    {
        reason = "priority crystal shard nearby";
        if (candidate == null) { return false; }
        if (!IsActiveCrystalShard(targetCrystalShard))
        {
            reason = "priority crystal shard acquired with no active shard target";
            return true;
        }
        if (!TryGetCrystalShardAimPosition(
            targetCrystalShard,
            out Vector2 currentAim,
            out float currentExtent,
            out _))
        {
            reason = "priority crystal shard replaced target with no valid aim body";
            return true;
        }
        if (!TryGetCrystalShardAimPosition(
            candidate,
            out Vector2 candidateAim,
            out float candidateExtent,
            out _))
        {
            return false;
        }

        float currentDistance = Math.Max(
            0f,
            Vector2.Distance(character.WorldPosition, currentAim) - currentExtent);
        float candidateDistance = Math.Max(
            0f,
            Vector2.Distance(character.WorldPosition, candidateAim) - candidateExtent);
        float requiredAdvantage = Math.Max(
            CrystalShardSwitchMinAdvantage,
            currentDistance * CrystalShardSwitchRelativeAdvantage);
        float actualAdvantage = currentDistance - candidateDistance;
        if (actualAdvantage < requiredAdvantage)
        {
            return false;
        }

        reason = $"priority crystal shard materially closer currentDist={currentDistance:0.0} candidateDist={candidateDistance:0.0} advantage={actualAdvantage:0.0} required={requiredAdvantage:0.0}";
        return true;
    }

    private bool UpdateCrystalShardRetreatHysteresis(float distance, float bandMin)
    {
        bool wasLatched = crystalShardRetreatLatched;
        if (crystalShardRetreatLatched)
        {
            if (distance >= bandMin + CrystalShardRetreatReleasePadding)
            {
                crystalShardRetreatLatched = false;
            }
        }
        else if (distance < bandMin)
        {
            // Entering the unsafe band is always immediate; only the release is
            // delayed so the bot cannot alternate between firing and retreating.
            crystalShardRetreatLatched = true;
        }

        if (crystalShardRetreatLatched)
        {
            crystalShardPoseLatched = false;
        }
        if (wasLatched != crystalShardRetreatLatched)
        {
            LogStep($"crystal shard retreat latch={(crystalShardRetreatLatched ? "entered" : "released")} target={LevelObjectText(targetCrystalShard)} dist={distance:0.0} enter={bandMin:0.0} release={bandMin + CrystalShardRetreatReleasePadding:0.0} {CharacterStateText()}");
        }
        return crystalShardRetreatLatched;
    }

    private bool UpdateCrystalShardPoseHysteresis(
        float distance,
        float range,
        float bandMin,
        float bandMax,
        bool rawPoseReady,
        bool confirmedRayReachable,
        bool retreating)
    {
        bool wasLatched = crystalShardPoseLatched;
        if (retreating)
        {
            crystalShardPoseLatched = false;
        }
        else if (crystalShardPoseLatched)
        {
            bool outsideReleaseBand =
                !confirmedRayReachable &&
                (distance < Math.Max(0f, bandMin - CrystalShardPoseNearReleasePadding) ||
                 distance > bandMax + CrystalShardPoseFarReleasePadding ||
                 distance > range * 1.1f + CrystalShardPoseFarReleasePadding);
            if (outsideReleaseBand)
            {
                crystalShardPoseLatched = false;
            }
        }
        else if (rawPoseReady)
        {
            crystalShardPoseLatched = true;
        }

        if (wasLatched != crystalShardPoseLatched)
        {
            LogStep($"crystal shard pose latch={(crystalShardPoseLatched ? "entered" : "released")} target={LevelObjectText(targetCrystalShard)} dist={distance:0.0} rawReady={rawPoseReady} confirmedRayReachable={confirmedRayReachable} band=({bandMin:0.0},{bandMax:0.0}) release=({Math.Max(0f, bandMin - CrystalShardPoseNearReleasePadding):0.0},{bandMax + CrystalShardPoseFarReleasePadding:0.0}) rangeRelease={range * 1.1f + CrystalShardPoseFarReleasePadding:0.0} {CharacterStateText()}");
        }
        return crystalShardPoseLatched;
    }

    private void ResetCrystalShardMovementHysteresis()
    {
        crystalShardRetreatLatched = false;
        crystalShardPoseLatched = false;
    }

    private bool ActCrystalShardTarget(float deltaTime, Item cutter, float range)
    {
        if (!IsActiveCrystalShard(targetCrystalShard))
        {
            minedTargetCount++;
            LogStep($"crystal shard broken minedCount={minedTargetCount} target={LevelObjectText(targetCrystalShard)} visibleMineables={CountMineableTargets(visibleOnly: true)} looseCandidates={CountLooseOreCandidatesOnly()} {CharacterStateText()}");
            ClearCrystalShardTarget();
            return true;
        }

        if (!TryGetCrystalShardAimPosition(targetCrystalShard, out Vector2 targetPosition, out float targetExtent, out string aimInfo))
        {
            return SkipCrystalShardTarget($"no valid shard aim body aimInfo={aimInfo}");
        }

        float centerDist = Vector2.Distance(character.WorldPosition, targetPosition);
        float dist = Math.Max(0f, centerDist - targetExtent);
        bool canSee = CanSeeSpatialTarget(targetCrystalShard);
        float desiredDist = MathHelper.Clamp(range * 0.9f, CloseEnoughMin, Math.Min(CloseEnoughMax, CrystalShardStandOffMax));
        float bandMin = Math.Max(80f, desiredDist - 35f);
        float bandMax = desiredDist + 85f;
        Vector2 toTarget = targetPosition - character.WorldPosition;
        Vector2 dir = toTarget.LengthSquared() > 0.001f ? Vector2.Normalize(toTarget) : Vector2.UnitX;
        float desiredCenterDist = desiredDist + targetExtent;
        bool hasStandOff = TryGetCrystalShardStandOff(targetCrystalShard, targetPosition, desiredCenterDist, cutter, range, out TerrainAlignment standOff);
        // Probe an ideal barrel-to-shard beam without holding Aim. The exact
        // stand-off remains the movement goal, but it must not delay a shot
        // that the cutter can already reach from the bot's current position.
        Vector2 barrelWorld = GetCutterBarrelWorld(
            cutter,
            cutter?.GetComponent<RepairTool>());
        bool confirmedRayReachable = HasConfirmedMiningTargetRay(
            barrelWorld,
            targetPosition,
            range,
            null,
            targetCrystalShard,
            out string reachRayReason);
        bool rawTooClose = dist < bandMin;
        bool inRange = dist <= range * 1.1f;
        bool inBand = dist >= bandMin && dist <= bandMax;
        bool distancePoseReady = inRange && inBand;
        bool rawPoseReady = distancePoseReady || confirmedRayReachable;
        bool tooClose = UpdateCrystalShardRetreatHysteresis(dist, bandMin);
        bool poseReady = UpdateCrystalShardPoseHysteresis(
            dist,
            range,
            bandMin,
            bandMax,
            rawPoseReady,
            confirmedRayReachable,
            tooClose);

        crystalShardDebugTimer -= deltaTime;

        if (tooClose)
        {
            // Do not keep cutting while inside the safety band. Retreat first,
            // then resume aiming and firing once the stand-off is restored.
            RemoveSubObjective(ref gotoObjective);
            SteeringManager?.Reset();
            crystalShardBlockedPoseTimer = 0f;
            TrackCrystalShardProgress(deltaTime, false);
            if (SteerManualWithCurrentCompensation(deltaTime, -dir, "crystal-shard-backoff", dir)) { return true; }
            LogCrystalShardSnapshot($"backing off: too close raw={rawTooClose}", canSee, dist, desiredDist, bandMin, bandMax, inRange, false, targetPosition, aimInfo);
            return true;
        }

        if (poseReady)
        {
            RemoveSubObjective(ref gotoObjective);
            SteeringManager?.Reset();

            Vector2 desiredSteering = Vector2.Zero;
            if (dist < desiredDist)
            {
                desiredSteering = -dir * 0.35f;
            }
            else if (dist > desiredDist + 35f)
            {
                desiredSteering = dir * 0.35f;
            }
            else if (hasStandOff && standOff.PositionError > MiningPerchHoldTolerance)
            {
                desiredSteering = standOff.SteerDirection;
            }
            bool cutterReady = PrepareCutterForTarget(
                cutter,
                targetPosition,
                range,
                null,
                targetCrystalShard,
                out _,
                out string blockedReason);
            if (SteerManualWithCurrentCompensation(deltaTime, desiredSteering, "crystal-shard", dir)) { return true; }
            if (TrackCrystalShardBlockedPose(deltaTime, cutterReady, blockedReason)) { return true; }
            if (cutterReady)
            {
                UsePreparedCutter(deltaTime, cutter);
                if (TrackCrystalShardProgress(deltaTime, true)) { return true; }
            }
            else
            {
                TrackCrystalShardProgress(deltaTime, false);
            }
            string firingEntry = confirmedRayReachable ? "confirmed-ray" : "distance-band";
            LogCrystalShardSnapshot(cutterReady ? $"firing entry={firingEntry}" : $"holding fire entry={firingEntry}: {blockedReason}", canSee, dist, desiredDist, bandMin, bandMax, inRange, cutterReady, targetPosition, aimInfo);
            return true;
        }

        crystalShardBlockedPoseTimer = 0f;

        if (!inRange && !crystalShardReachedFiringPosition)
        {
            crystalShardNoProgressTimer = 0f;
            crystalShardLastHealth = targetCrystalShard.Health;
        }

        if (dist > bandMax)
        {
            Vector2 approachPosition = hasStandOff ? standOff.DesiredPosition : GetCrystalShardFallbackStandOffPosition(targetPosition, desiredCenterDist);
            var approachTarget = new WorldPositionTarget(approachPosition);
            if (TryAddSubObjective(ref gotoObjective,
                () => new AIObjectiveGoTo(approachTarget, character, objectiveManager)
                {
                    AllowGoingOutside = true,
                    AlwaysUseEuclideanDistance = true,
                    UsePathingOutside = true,
                    ExtraDistanceWhileSwimming = 0f,
                    ExtraDistanceOutsideSub = 0f,
                    UseDistanceRelativeToAimSourcePos = false
                },
                onAbandon: () =>
                {
                    float health = targetCrystalShard == null ? 0f : targetCrystalShard.Health;
                    HandleCrystalShardBlocked($"goto abandoned approach={VecText(approachPosition)} canSee={(targetCrystalShard != null && CanSeeSpatialTarget(targetCrystalShard))}", health);
                },
                onCompleted: () => { }))
            {
                gotoObjective.CloseEnough = CrystalShardGoToCloseEnough;
                gotoObjective.requiredCondition = () =>
                {
                    if (!IsActiveCrystalShard(targetCrystalShard)) { return true; }
                    if (!TryGetCrystalShardAimPosition(targetCrystalShard, out Vector2 currentTargetPosition, out float currentTargetExtent, out _)) { return true; }
                    // End GoTo as soon as the current cutter barrel has a
                    // confirmed in-range path to the shard. The parent tick
                    // will then aim the real cutter ray and apply safety checks.
                    Vector2 currentBarrelWorld = GetCutterBarrelWorld(
                        cutter,
                        cutter?.GetComponent<RepairTool>());
                    if (HasConfirmedMiningTargetRay(
                        currentBarrelWorld,
                        currentTargetPosition,
                        range,
                        null,
                        targetCrystalShard,
                        out _))
                    {
                        return true;
                    }
                    float currentDist = Math.Max(0f, Vector2.Distance(character.WorldPosition, currentTargetPosition) - currentTargetExtent);
                    if (currentDist >= bandMin && currentDist <= bandMax) { return true; }
                    if (TryGetCrystalShardStandOff(targetCrystalShard, currentTargetPosition, desiredDist + currentTargetExtent, cutter, range, out TerrainAlignment currentStandOff))
                    {
                        return currentStandOff.PositionError <= CrystalShardGoToCloseEnough ||
                            currentStandOff.BodyPositionError <= CrystalShardGoToCloseEnough;
                    }
                    return currentDist >= bandMin && currentDist <= bandMax;
                };
                LogCrystalShardSnapshot($"goto queued reachRay={reachRayReason}", canSee, dist, desiredDist, bandMin, bandMax, inRange, false, targetPosition, aimInfo);
            }
        }
        else
        {
            RemoveSubObjective(ref gotoObjective);
            if (SteerManualWithCurrentCompensation(deltaTime, dir, "crystal-shard-approach")) { return true; }
            LogCrystalShardSnapshot($"manual approach reachRay={reachRayReason}", canSee, dist, desiredDist, bandMin, bandMax, inRange, false, targetPosition, aimInfo);
        }

        return true;
    }

    private void UsePreparedCutter(float deltaTime, Item cutter)
    {
        character.SetInput(cutter.IsShootable ? InputType.Shoot : InputType.Use, false, true);
        cutter.Use(deltaTime, character);
    }

    private bool TrackCrystalShardProgress(float deltaTime, bool firing)
    {
        if (!firing || targetCrystalShard == null)
        {
            if (!crystalShardReachedFiringPosition)
            {
                crystalShardNoProgressTimer = 0f;
            }
            return false;
        }

        crystalShardReachedFiringPosition = true;
        float health = targetCrystalShard.Health;
        if (health < crystalShardLastHealth - 0.05f)
        {
            crystalShardLastHealth = health;
            crystalShardNoProgressTimer = 0f;
            crystalShardBlockedPoseTimer = 0f;
            crystalShardNoProgressRetryCount = 0;
            return false;
        }

        crystalShardNoProgressTimer += deltaTime;
        if (crystalShardNoProgressTimer < CrystalShardNoProgressTimeout) { return false; }

        return HandleCrystalShardBlocked(
            $"no progress after confirmed firing noProgress={crystalShardNoProgressTimer:0.0} lastHealth={crystalShardLastHealth:0.0} currentHealth={health:0.0}",
            health);
    }

    private bool HandleCrystalShardBlocked(string reason, float health)
    {
        if (targetCrystalShard == null) { return true; }
        crystalShardNoProgressRetryCount++;
        if (crystalShardNoProgressRetryCount <= CrystalShardMaxNoProgressRetries)
        {
            LogFail($"crystal shard {reason}; repositioning retry={crystalShardNoProgressRetryCount}/{CrystalShardMaxNoProgressRetries} target={LevelObjectText(targetCrystalShard)} {CharacterStateText()}");
            crystalShardNoProgressTimer = 0f;
            crystalShardBlockedPoseTimer = 0f;
            crystalShardLastHealth = health;
            repositionStep++;
            RemoveSubObjective(ref gotoObjective);
            TriggerBackoff();
            return true;
        }

        return TemporarilySkipCrystalShardTarget(
            $"{reason}; exhausted {CrystalShardMaxNoProgressRetries} alternate poses");
    }

    private bool SkipCrystalShardTarget(string reason)
    {
        if (targetCrystalShard == null) { return true; }
        skippedCrystalShardTargets.Add(targetCrystalShard);
        LogFail($"crystal shard {reason}; skipping stale target={LevelObjectText(targetCrystalShard)} skipped={skippedCrystalShardTargets.Count} {CharacterStateText()}");
        ClearCrystalShardTarget();
        return true;
    }

    private bool TemporarilySkipCrystalShardTarget(string reason)
    {
        if (targetCrystalShard == null) { return true; }
        LevelObject skippedTarget = targetCrystalShard;
        crystalShardTargetCooldowns[skippedTarget] = MiningTargetRetryCooldown;
        LogFail($"crystal shard temporarily skipped cooldown={MiningTargetRetryCooldown:0.0}s reason={reason} target={LevelObjectText(skippedTarget)} {CharacterStateText()}");
        ClearCrystalShardTarget();
        return true;
    }

    private bool TryGetCrystalShardStandOff(LevelObject levelObject, Vector2 center, float desiredDist, Item cutter, float range, out TerrainAlignment alignment)
    {
        alignment = default;
        if (levelObject == null) { return false; }

        if (!TryFindTerrainNormal(center, out Vector2 normal, out Vector2 hitWorld, out string info))
        {
            alignment.Info = info;
            return false;
        }

        Vector2 tangent = new Vector2(-normal.Y, normal.X);
        if (!TryNormalize(tangent, out tangent))
        {
            tangent = Vector2.UnitY;
        }

        Vector2 desiredPosition = Vector2.Zero;
        float selectedTangentOffset = 0f;
        string rayReason = "no tested crystal-shard pose";
        bool confirmed = false;
        for (int i = 0; i < CrystalShardStandOffTangentOffsets.Length; i++)
        {
            int variant = (repositionStep + i) % CrystalShardStandOffTangentOffsets.Length;
            float candidateTangentOffset = CrystalShardStandOffTangentOffsets[variant];
            Vector2 candidate = center + normal * desiredDist + tangent * candidateTangentOffset;
            if (!HasConfirmedMiningTargetRay(candidate, center, GetPlanningCutterRange(cutter, range), null, levelObject, out rayReason))
            {
                continue;
            }
            desiredPosition = candidate;
            selectedTangentOffset = candidateTangentOffset;
            confirmed = true;
            break;
        }
        if (!confirmed)
        {
            alignment.Info = $"{info} no confirmed cutter pose: {rayReason}";
            return false;
        }
        Vector2 aimOrigin = GetMiningAimOriginWorld(out string aimOriginInfo);
        Vector2 bodyPosition = character?.WorldPosition ?? aimOrigin;
        Vector2 toStandOff = desiredPosition - aimOrigin;
        float positionError = toStandOff.Length();
        Vector2 steerDirection = normal;
        if (positionError > 0.001f)
        {
            steerDirection = toStandOff / positionError;
        }

        Vector2 bodyToStandOff = desiredPosition - bodyPosition;
        float bodyPositionError = bodyToStandOff.Length();
        Vector2 targetToAimOrigin = aimOrigin - center;
        float normalDistance = Vector2.Dot(targetToAimOrigin, normal);
        float tangentOffset = Vector2.Dot(targetToAimOrigin, tangent);

        alignment.HasNormal = true;
        alignment.Normal = normal;
        alignment.Tangent = tangent;
        alignment.HitWorld = hitWorld;
        alignment.DesiredPosition = desiredPosition;
        alignment.AimOrigin = aimOrigin;
        alignment.SteerDirection = steerDirection;
        alignment.PositionError = positionError;
        alignment.BodyPositionError = bodyPositionError;
        alignment.NormalDistance = normalDistance;
        alignment.NormalError = normalDistance - desiredDist;
        alignment.TangentOffset = tangentOffset;
        alignment.TangentError = Math.Abs(tangentOffset);
        alignment.Info = $"{info} aimOrigin={aimOriginInfo} tangentPose={selectedTangentOffset:0.0} ray=confirmed";
        return true;
    }

    private Vector2 GetCrystalShardFallbackStandOffPosition(Vector2 targetPosition, float desiredDist)
    {
        Vector2 away = (character?.WorldPosition ?? targetPosition + Vector2.UnitX) - targetPosition;
        if (!TryNormalize(away, out away))
        {
            away = Vector2.UnitX;
        }
        return targetPosition + away * desiredDist;
    }

    private bool TryGetCrystalShardAimPosition(LevelObject levelObject, out Vector2 aimPosition, out float aimExtent, out string info)
    {
        info = "root";
        Vector2 fallback = levelObject?.WorldPosition ?? Vector2.Zero;
        aimPosition = fallback;
        aimExtent = 0f;
        if (levelObject?.Triggers == null || character == null) { return false; }

        Vector2 origin = GetMiningAimOriginWorld(out string originInfo);
        Vector2 best = fallback;
        PhysicsBody bestBody = null;
        float bestExtent = 0f;
        float bestSurfaceDist = float.MaxValue;
        int triggerCount = 0;
        int bodyCount = 0;
        int solidBodyCount = 0;

        foreach (LevelTrigger trigger in levelObject.Triggers)
        {
            triggerCount++;
            PhysicsBody triggerBody = trigger?.PhysicsBody;
            if (triggerBody?.FarseerBody == null) { continue; }

            Vector2 triggerPosition = ConvertUnits.ToDisplayUnits(triggerBody.FarseerBody.Position);
            if (!IsValidVector(triggerPosition)) { continue; }

            bodyCount++;
            // The shard's non-sensor trigger is both its collision footprint
            // and its damage receiver. Ignore visual/current sensor bodies.
            if (!HasNonSensorFixture(triggerBody)) { continue; }

            solidBodyCount++;
            float centerDist = Vector2.Distance(origin, triggerPosition);
            float extent = GetPhysicsBodyExtentToward(triggerBody, origin - triggerPosition);
            float surfaceDist = Math.Max(0f, centerDist - extent);
            if (surfaceDist < bestSurfaceDist)
            {
                bestSurfaceDist = surfaceDist;
                best = triggerPosition;
                bestBody = triggerBody;
                bestExtent = extent;
            }
        }

        if (bestBody != null)
        {
            // LevelObject placement rotates a trigger's local +Y axis to the
            // spawning surface normal. It therefore identifies the exposed
            // (upper) end for both the rectangular and circular shard variants.
            Vector2 upperDirection = GetPhysicsBodyLocalUp(bestBody);
            float upperExtent = GetPhysicsBodyExtentToward(bestBody, upperDirection);
            float upperOffset = upperExtent * CrystalShardFootprintAimFraction;
            Vector2 upperAimPosition = best + upperDirection * upperOffset;

            // Preserve the distance to the dangerous collider surface after
            // moving the ray target inside it. The exact beam-reach check still
            // uses upperAimPosition, while movement keeps the old safety band.
            float shiftedCenterDist = Vector2.Distance(origin, upperAimPosition);
            float shiftedExtent = Math.Max(0f, shiftedCenterDist - bestSurfaceDist);

            info =
                $"solid trigger bodies={solidBodyCount}/{bodyCount}/{triggerCount} " +
                $"centerExtent={bestExtent:0.0} upperExtent={upperExtent:0.0} " +
                $"upperOffset={upperOffset:0.0} upperDir={VecText(upperDirection)} " +
                $"surfaceDist={bestSurfaceDist:0.0} origin={originInfo}";
            aimPosition = upperAimPosition;
            aimExtent = shiftedExtent;
            return true;
        }

        info = $"root noSolidTriggerBody bodies={bodyCount}/{triggerCount} origin={originInfo}";
        return false;
    }

    private static bool HasNonSensorFixture(PhysicsBody body)
    {
        Body farseerBody = body?.FarseerBody;
        if (farseerBody?.FixtureList == null) { return false; }

        foreach (Fixture fixture in farseerBody.FixtureList)
        {
            if (fixture != null && !fixture.IsSensor)
            {
                return true;
            }
        }
        return false;
    }

    private static Vector2 GetPhysicsBodyLocalUp(PhysicsBody body)
    {
        float rotation = body?.Rotation ?? 0f;
        float sin = (float)Math.Sin(rotation);
        float cos = (float)Math.Cos(rotation);
        return new Vector2(-sin, cos);
    }

    private static float GetPhysicsBodyExtentToward(PhysicsBody body, Vector2 worldDirection)
    {
        if (body == null) { return 0f; }

        float radius = ConvertUnits.ToDisplayUnits(body.Radius);
        if (body.BodyShape == PhysicsBody.Shape.Circle)
        {
            return Math.Max(0f, radius);
        }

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

    private void LogCrystalShardSnapshot(string reason, bool canSee, float dist, float desiredDist, float bandMin, float bandMax, bool inRange, bool shouldUseCutter, Vector2 aimPosition, string aimInfo)
    {
        if (crystalShardDebugTimer > 0f) { return; }
        crystalShardDebugTimer = 1f;
        LogStep($"crystal shard {reason} target={LevelObjectText(targetCrystalShard)} aim={VecText(aimPosition)} aimInfo={aimInfo} canSee={canSee} dist={dist:0.0} desiredDist={desiredDist:0.0} band=({bandMin:0.0},{bandMax:0.0}) inRange={inRange} fire={shouldUseCutter} noProgress={crystalShardNoProgressTimer:0.0} {CharacterStateText()}");
    }

    private void RemoveCurrentEscapeObjective()
    {
        bool previousSuppress = suppressCurrentEscapeAbandon;
        suppressCurrentEscapeAbandon = true;
        RemoveSubObjective(ref currentEscapeObjective);
        suppressCurrentEscapeAbandon = previousSuppress;
        currentEscapeTarget = null;
    }

    private void RemoveMiningPerchApproachObjective()
    {
        bool previousSuppress = suppressMiningPerchApproachAbandon;
        suppressMiningPerchApproachAbandon = true;
        RemoveSubObjective(ref miningPerchApproachObjective);
        suppressMiningPerchApproachAbandon = previousSuppress;
        miningPerchApproachTarget = null;
    }

    private void ClearMiningPerch()
    {
        if (character != null)
        {
            ActiveMiningPerchDebugMarkers.Remove(character);
        }
        RemoveMiningPerchApproachObjective();
        miningPerchTarget = null;
        miningPerchValid = false;
        miningPerchPosition = Vector2.Zero;
        miningPerchNormal = Vector2.Zero;
        miningPerchTangent = Vector2.Zero;
        miningPerchHitWorld = Vector2.Zero;
        miningPerchDesiredRadius = MiningPerchDistance;
        miningPerchInfo = string.Empty;
        miningPerchLiveCurrentSampleTimer = 0f;
        miningPerchLiveCurrentTriggers.Clear();
        miningPerchApproachPhase = MiningPerchApproachPhase.GoTo;
        miningCutterReachLatched = false;
        miningCutterLiveRayLostTimer = 0f;
        ResetMiningAimApproachState();
        ResetMiningApproachStuckTracker();
    }

    private void MonitorSelectedMiningPerchCurrent(float deltaTime, Item item)
    {
        if (!miningPerchValid || miningPerchTarget != item ||
            item == null || item.Removed || miningPerchCurrentScan != null)
        {
            return;
        }

        miningPerchLiveCurrentSampleTimer -= Math.Max(0f, deltaTime);
        if (miningPerchLiveCurrentSampleTimer > 0f) { return; }
        miningPerchLiveCurrentSampleTimer = MiningPerchLiveCurrentSampleInterval;

        Vector2 current = SampleLevelCurrentAtWorldPosition(
            miningPerchPosition,
            miningPerchLiveCurrentTriggers,
            out int currentTriggerCount,
            useLiveFlow: true);
        float currentSpeed = current.Length();
        Vector2 aimDirection = item.WorldPosition - miningPerchPosition;
        Vector2 counterCurrentCommand = currentSpeed > CurrentCompensationExitThreshold
            ? -current
            : aimDirection;
        float plannedAimingSwimSpeed = GetPlannedAimingSwimSpeed(
            GetMaxAimingSwimSpeed(),
            aimDirection,
            counterCurrentCommand,
            out float movementAlignment,
            out float aimingResponseFactor);
        float enterThreshold = Math.Max(
            CurrentCompensationEnterThreshold,
            plannedAimingSwimSpeed * StrongCurrentSpeedMargin);
        float releaseThreshold = Math.Max(
            CurrentCompensationExitThreshold,
            plannedAimingSwimSpeed * StrongCurrentReleaseMargin);

        if (miningPerchLiveStrongCurrentLatched)
        {
            if (currentTriggerCount <= 0 || currentSpeed <= releaseThreshold)
            {
                miningPerchLiveStrongCurrentLatched = false;
                miningPerchLiveStrongCurrentTimer = 0f;
                LogStep($"selected perch current rescan latch released target={ItemText(item)} perch={VecText(miningPerchPosition)} triggers={currentTriggerCount} currentSim={VecText(current)} currentSpeed={currentSpeed:0.00} release={releaseThreshold:0.00} plannedAimingSwimSpeed={plannedAimingSwimSpeed:0.00} {CharacterStateText()}");
            }
            return;
        }

        if (currentTriggerCount <= 0 || currentSpeed <= enterThreshold)
        {
            miningPerchLiveStrongCurrentTimer = 0f;
            return;
        }

        // Require a sustained increase rather than reacting to one fluctuating
        // current frame. The latch stays set through the replacement scan, so
        // an unchanged strong field cannot start a scan loop; it rearms only
        // after the selected point drops below the release threshold.
        miningPerchLiveStrongCurrentTimer += MiningPerchLiveCurrentSampleInterval;
        if (miningPerchLiveStrongCurrentTimer < StrongCurrentOverpowerDuration)
        {
            return;
        }

        Vector2 invalidatedPerch = miningPerchPosition;
        miningPerchLiveStrongCurrentLatched = true;
        miningPerchLiveStrongCurrentTimer = 0f;
        miningPerchCurrentScan = null;
        miningPerchCurrentScanCompletedTarget = null;
        miningPerchCurrentScanCompletedRepositionStep = int.MinValue;
        ClearMiningPerch();
        LogStep($"selected perch current became strong; starting fresh scan target={ItemText(item)} perch={VecText(invalidatedPerch)} triggers={currentTriggerCount} currentSim={VecText(current)} currentSpeed={currentSpeed:0.00} enter={enterThreshold:0.00} plannedAimingSwimSpeed={plannedAimingSwimSpeed:0.00} movementAlignment={movementAlignment:0.00} aimingResponseFactor={aimingResponseFactor:0.00} sustained={StrongCurrentOverpowerDuration:0.00}s {CharacterStateText()}");
    }

    private bool ActMiningPerchCurrentScan(float deltaTime, Item item, Item cutter, float range)
    {
        if (item == null || item.Removed) { return false; }
        if (miningPerchValid && miningPerchTarget == item) { return false; }

        if (miningPerchCurrentScan != null && miningPerchCurrentScan.Target != item)
        {
            miningPerchCurrentScan = null;
            ClearMiningCurrentSampleDebugMarkers();
        }

        bool alreadyCompletedThisAttempt =
            miningPerchCurrentScanCompletedTarget == item &&
            miningPerchCurrentScanCompletedRepositionStep == repositionStep;
        if (miningPerchCurrentScan == null && alreadyCompletedThisAttempt)
        {
            return false;
        }

        if (miningPerchCurrentScan == null)
        {
            BeginMiningPerchCurrentScan(item, cutter, range);
        }
        MiningPerchCurrentScanState state = miningPerchCurrentScan;
        if (state == null) { return false; }

        int sampleBudget = MiningCurrentScanSamplesPerFrame;
        while (sampleBudget > 0 && state.NextCandidateIndex < state.Candidates.Count)
        {
            MiningCurrentScanCandidate candidate = state.Candidates[state.NextCandidateIndex++];
            sampleBudget--;

            bool valid = TryEvaluateMiningCurrentCandidate(
                state,
                candidate,
                out Vector2 current,
                out float currentSpeed,
                out float radius,
                out float travelDistance,
                out bool tooStrongForAimedSwimming,
                out int debugMarkerIndex,
                out string evaluationInfo);

            if (valid)
            {
                TrackValidMiningCurrentCandidate(
                    state,
                    candidate,
                    current,
                    currentSpeed,
                    radius,
                    travelDistance,
                    debugMarkerIndex);
                UpdateBestMiningCurrentCandidate(
                    state,
                    candidate.Position,
                    current,
                    currentSpeed,
                    radius,
                    travelDistance,
                    debugMarkerIndex);
            }

            if (!candidate.IsInitialPerch) { continue; }

            // SampleLevelCurrentAtWorldPosition returns exactly zero when no
            // contributing water-flow trigger reaches this point. Any nonzero
            // net flow activates the full scan, even when the bot could fight it.
            bool initialPerchHasCurrent = valid && currentSpeed > 0f;
            if (valid && !initialPerchHasCurrent)
            {
                // The ordinary perch is valid and already in still water, so
                // the annulus cannot improve its current-strength score.
                CommitMiningPerchFromCurrentScan(state, usedFullScan: false);
                return true;
            }

            state.FullScanRequired = true;
            AppendFullMiningCurrentScanCandidates(state);
            LogStep($"initial mining perch requires current scan target={ItemText(item)} valid={valid} hasCurrent={initialPerchHasCurrent} tooStrong={tooStrongForAimedSwimming} evaluation={evaluationInfo} scanRadius={MiningCurrentScanMinRadius:0.0}-{MiningCurrentScanMaxRadius:0.0} candidates={state.Candidates.Count - 1} samplesPerFrame={MiningCurrentScanSamplesPerFrame} {CharacterStateText()}");
        }

        if (state.NextCandidateIndex >= state.Candidates.Count)
        {
            miningPerchCurrentScanCompletedTarget = item;
            miningPerchCurrentScanCompletedRepositionStep = repositionStep;
            if (state.HasBest)
            {
                ApplyUniformCurrentOuterRingPreference(state);
                CommitMiningPerchFromCurrentScan(state, usedFullScan: state.FullScanRequired);
                return true;
            }

            string reason =
                $"no valid current sample targetClearanceRejected={state.TargetClearanceRejected} " +
                $"terrainOrHullRejected={state.TerrainOrHullRejected} " +
                $"rayRejected={state.RayRejected} evaluated={state.NextCandidateIndex}";
            LogMiningPerchRejectionOnce(item, reason);
            miningPerchCurrentScan = null;
            return false;
        }

        HoldPositionWhileMiningCurrentScanRuns(deltaTime);
        return true;
    }

    private void BeginMiningPerchCurrentScan(Item item, Item cutter, float range)
    {
        ClearMiningPerch();
        ClearMiningCurrentSampleDebugMarkers();

        var state = new MiningPerchCurrentScanState
        {
            Target = item,
            RepositionStep = repositionStep,
            PlanningCutterRange = GetPlanningCutterRange(cutter, range),
            BaseMaxAimingSwimSpeed = GetMaxAimingSwimSpeed(),
            RawCurrentColorScale = MiningCurrentDebugFullRedSpeed,
            TargetClearanceRadius = GetTargetApproxRadius(item) + MiningPerchTargetClearancePadding
        };
        CollectMiningCurrentTriggerSnapshots(state);

        if (TryFindTerrainNormal(
            item,
            out Vector2 normal,
            out Vector2 hitWorld,
            out string terrainInfo))
        {
            Vector2 tangent = new Vector2(-normal.Y, normal.X);
            if (!TryNormalize(tangent, out tangent))
            {
                tangent = Vector2.UnitY;
            }

            state.HasInitialGeometry = true;
            state.InitialNormal = normal;
            state.InitialTangent = tangent;
            state.InitialHitWorld = hitWorld;
            state.InitialInfo = terrainInfo;
            Vector2 initialPerch =
                item.WorldPosition +
                normal * MiningPerchDistance +
                tangent * MiningPerchTangentBias;
            state.Candidates.Add(new MiningCurrentScanCandidate(initialPerch, isInitialPerch: true));
        }
        else
        {
            // No legacy terrain normal means there is no ordinary perch to
            // sample. The annulus still provides geometry-independent points.
            state.InitialInfo = terrainInfo;
            state.FullScanRequired = true;
            AppendFullMiningCurrentScanCandidates(state);
            LogFail($"initial mining perch could not be spawned; starting current scan target={ItemText(item)} reason={terrainInfo} candidates={state.Candidates.Count} {CharacterStateText()}");
        }

        miningPerchCurrentScan = state;
        miningPerchCurrentScanCompletedTarget = null;
        miningPerchCurrentScanCompletedRepositionStep = int.MinValue;
        LogStep($"mining current sampling started target={ItemText(item)} initialPerch={(state.HasInitialGeometry ? VecText(state.Candidates[0].Position) : "none")} currentTriggers={state.CurrentTriggers.Count} baseMaxAimingSwimSpeed={state.BaseMaxAimingSwimSpeed:0.00} rawCurrentColorScale=0.00-{state.RawCurrentColorScale:0.00} planningRange={state.PlanningCutterRange:0.0} targetClearance={state.TargetClearanceRadius:0.0} {CharacterStateText()}");
    }

    private void AppendFullMiningCurrentScanCandidates(MiningPerchCurrentScanState state)
    {
        if (state == null) { return; }
        int expectedInitialCount = state.HasInitialGeometry ? 1 : 0;
        if (state.Candidates.Count > expectedInitialCount) { return; }

        Vector2 referenceDirection = state.HasInitialGeometry
            ? state.InitialNormal
            : (character?.WorldPosition ?? state.Target.WorldPosition + Vector2.UnitX) - state.Target.WorldPosition;
        if (!TryNormalize(referenceDirection, out referenceDirection))
        {
            referenceDirection = Vector2.UnitX;
        }

        // Offset retry grids by half an angular cell so a later rescan does
        // not repeat exactly the same boundary samples after a stuck recovery.
        float baseAngle = (float)Math.Atan2(referenceDirection.Y, referenceDirection.X) +
            state.RepositionStep * MathHelper.Pi / MiningCurrentScanAngularSamples;
        for (float radius = MiningCurrentScanMinRadius;
             radius <= MiningCurrentScanMaxRadius + 0.01f;
             radius += MiningCurrentScanRadialStep)
        {
            for (int angleIndex = 0; angleIndex < MiningCurrentScanAngularSamples; angleIndex++)
            {
                float angle = baseAngle + MathHelper.TwoPi * angleIndex / MiningCurrentScanAngularSamples;
                Vector2 direction = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
                state.Candidates.Add(new MiningCurrentScanCandidate(
                    state.Target.WorldPosition + direction * radius,
                    isInitialPerch: false));
            }
        }
    }

    private bool TryEvaluateMiningCurrentCandidate(
        MiningPerchCurrentScanState state,
        MiningCurrentScanCandidate candidate,
        out Vector2 current,
        out float currentSpeed,
        out float radius,
        out float travelDistance,
        out bool tooStrongForAimedSwimming,
        out int debugMarkerIndex,
        out string info)
    {
        current = Vector2.Zero;
        currentSpeed = 0f;
        radius = Vector2.Distance(candidate.Position, state.Target.WorldPosition);
        travelDistance = Vector2.Distance(character.WorldPosition, candidate.Position);
        tooStrongForAimedSwimming = false;
        debugMarkerIndex = -1;

        if (radius < state.TargetClearanceRadius)
        {
            state.TargetClearanceRejected++;
            info = $"inside target clearance radius={radius:0.0} required={state.TargetClearanceRadius:0.0}";
            debugMarkerIndex = PublishMiningCurrentSampleDebugMarker(
                candidate.Position,
                MiningCurrentSampleResult.TargetClearanceRejected,
                0f,
                state.RawCurrentColorScale);
            return false;
        }

        if (!IsMiningPerchInOpenWater(candidate.Position, out string waterReason))
        {
            state.TerrainOrHullRejected++;
            info = waterReason;
            debugMarkerIndex = PublishMiningCurrentSampleDebugMarker(
                candidate.Position,
                MiningCurrentSampleResult.TerrainOrHullRejected,
                0f,
                state.RawCurrentColorScale);
            return false;
        }

        // Do not reject a destination because the direct segment from the bot
        // crosses terrain. The candidate itself is confirmed as open water;
        // AIObjectiveGoTo owns route finding around intervening cave geometry.
        if (!HasConfirmedMiningTargetRay(
            candidate.Position,
            state.Target.WorldPosition,
            state.PlanningCutterRange,
            state.Target,
            null,
            out string rayReason))
        {
            state.RayRejected++;
            info = rayReason;
            debugMarkerIndex = PublishMiningCurrentSampleDebugMarker(
                candidate.Position,
                MiningCurrentSampleResult.RayRejected,
                0f,
                state.RawCurrentColorScale);
            return false;
        }

        current = SampleLevelCurrentAtWorldPosition(
            candidate.Position,
            state.CurrentTriggers,
            out int currentTriggerCount);
        currentSpeed = current.Length();
        Vector2 aimDirection = state.Target.WorldPosition - candidate.Position;
        Vector2 counterCurrentCommand = currentSpeed > CurrentCompensationExitThreshold
            ? -current
            : aimDirection;
        float plannedAimingSwimSpeed = GetPlannedAimingSwimSpeed(
            state.BaseMaxAimingSwimSpeed,
            aimDirection,
            counterCurrentCommand,
            out float movementAlignment,
            out float aimingResponseFactor);
        float strongCurrentThreshold = Math.Max(
            CurrentCompensationEnterThreshold,
            plannedAimingSwimSpeed * StrongCurrentSpeedMargin);
        tooStrongForAimedSwimming = currentSpeed > strongCurrentThreshold;

        state.ValidCount++;
        info = $"currentTriggers={currentTriggerCount} currentSpeed={currentSpeed:0.00} " +
            $"plannedAimingSwimSpeed={plannedAimingSwimSpeed:0.00} threshold={strongCurrentThreshold:0.00} " +
            $"movementAlignment={movementAlignment:0.00} aimingResponseFactor={aimingResponseFactor:0.00}";
        debugMarkerIndex = PublishMiningCurrentSampleDebugMarker(
            candidate.Position,
            MiningCurrentSampleResult.Valid,
            currentSpeed,
            state.RawCurrentColorScale);
        return true;
    }

    private static float GetPlannedAimingSwimSpeed(
        float baseSpeed,
        Vector2 aimDirection,
        Vector2 movementCommand,
        out float movementAlignment,
        out float aimingResponseFactor)
    {
        movementAlignment = 1f;
        aimingResponseFactor = 1f;
        if (baseSpeed <= 0f ||
            !TryNormalize(aimDirection, out Vector2 facingDirection) ||
            !TryNormalize(movementCommand, out Vector2 commandDirection))
        {
            return Math.Max(0f, baseSpeed);
        }

        movementAlignment = MathHelper.Clamp(
            Vector2.Dot(facingDirection, commandDirection),
            -1f,
            1f);
        if (movementAlignment >= 0f) { return baseSpeed; }

        // Match HumanoidAnimController's opposed-facing interpolation. This
        // predicts how much current-fighting authority remains while the bot
        // faces the ore, without changing the character's actual speed.
        float vanillaOpposedResponse = MathHelper.Clamp(
            (1f + movementAlignment) / 10f,
            0.01f,
            0.1f);
        aimingResponseFactor = MathHelper.Clamp(
            vanillaOpposedResponse / 0.1f,
            0.1f,
            1f);
        return baseSpeed * aimingResponseFactor;
    }

    private static void TrackValidMiningCurrentCandidate(
        MiningPerchCurrentScanState state,
        MiningCurrentScanCandidate candidate,
        Vector2 current,
        float currentSpeed,
        float radius,
        float travelDistance,
        int debugMarkerIndex)
    {
        state.MinValidCurrentSpeed = Math.Min(state.MinValidCurrentSpeed, currentSpeed);
        state.MaxValidCurrentSpeed = Math.Max(state.MaxValidCurrentSpeed, currentSpeed);

        // Track a true annulus sample separately from the tangent-biased initial
        // perch. If the whole valid scan has the same current, the bot should use
        // the shortest trip to the maximum stand-off ring.
        bool isOuterRingSample = !candidate.IsInitialPerch &&
            Math.Abs(radius - MiningCurrentScanMaxRadius) <= 0.5f;
        if (!isOuterRingSample ||
            (state.HasClosestValidOuterRing &&
             travelDistance >= state.ClosestValidOuterRingTravelDistance))
        {
            return;
        }

        state.HasClosestValidOuterRing = true;
        state.ClosestValidOuterRingPosition = candidate.Position;
        state.ClosestValidOuterRingCurrent = current;
        state.ClosestValidOuterRingCurrentSpeed = currentSpeed;
        state.ClosestValidOuterRingRadius = radius;
        state.ClosestValidOuterRingTravelDistance = travelDistance;
        state.ClosestValidOuterRingDebugMarkerIndex = debugMarkerIndex;
    }

    private static void ApplyUniformCurrentOuterRingPreference(MiningPerchCurrentScanState state)
    {
        if (state == null ||
            !state.FullScanRequired ||
            !state.HasClosestValidOuterRing ||
            state.ValidCount <= 0 ||
            state.MaxValidCurrentSpeed - state.MinValidCurrentSpeed > MiningCurrentScanTieEpsilon)
        {
            return;
        }

        state.HasBest = true;
        state.BestPosition = state.ClosestValidOuterRingPosition;
        state.BestCurrent = state.ClosestValidOuterRingCurrent;
        state.BestCurrentSpeed = state.ClosestValidOuterRingCurrentSpeed;
        state.BestRadius = state.ClosestValidOuterRingRadius;
        state.BestTravelDistance = state.ClosestValidOuterRingTravelDistance;
        state.BestDebugMarkerIndex = state.ClosestValidOuterRingDebugMarkerIndex;
        state.UniformCurrentOuterRingApplied = true;
    }

    private void UpdateBestMiningCurrentCandidate(
        MiningPerchCurrentScanState state,
        Vector2 position,
        Vector2 current,
        float currentSpeed,
        float radius,
        float travelDistance,
        int debugMarkerIndex)
    {
        bool lowerCurrent = !state.HasBest ||
            currentSpeed < state.BestCurrentSpeed - MiningCurrentScanTieEpsilon;
        bool tiedCurrent = state.HasBest &&
            Math.Abs(currentSpeed - state.BestCurrentSpeed) <= MiningCurrentScanTieEpsilon;
        bool betterTie = tiedCurrent &&
            (radius > state.BestRadius + 0.5f ||
             (Math.Abs(radius - state.BestRadius) <= 0.5f &&
              travelDistance < state.BestTravelDistance - 0.5f));
        if (!lowerCurrent && !betterTie) { return; }

        state.HasBest = true;
        state.BestPosition = position;
        state.BestCurrent = current;
        state.BestCurrentSpeed = currentSpeed;
        state.BestRadius = radius;
        state.BestTravelDistance = travelDistance;
        state.BestDebugMarkerIndex = debugMarkerIndex;
    }

    private void CommitMiningPerchFromCurrentScan(
        MiningPerchCurrentScanState state,
        bool usedFullScan)
    {
        Item item = state?.Target;
        if (item == null || item.Removed || !state.HasBest)
        {
            miningPerchCurrentScan = null;
            return;
        }

        Vector2 normal;
        Vector2 tangent;
        Vector2 hitWorld;
        bool selectedInitial = state.HasInitialGeometry &&
            Vector2.DistanceSquared(state.BestPosition, state.Candidates[0].Position) <= 1f;
        if (selectedInitial)
        {
            normal = state.InitialNormal;
            tangent = state.InitialTangent;
            hitWorld = state.InitialHitWorld;
        }
        else
        {
            normal = state.BestPosition - item.WorldPosition;
            if (!TryNormalize(normal, out normal))
            {
                normal = state.HasInitialGeometry ? state.InitialNormal : Vector2.UnitX;
            }
            tangent = new Vector2(-normal.Y, normal.X);
            if (!TryNormalize(tangent, out tangent))
            {
                tangent = Vector2.UnitY;
            }
            hitWorld = item.WorldPosition;
        }

        lastRejectedMiningPerchTarget = null;
        lastRejectedMiningPerchRepositionStep = int.MinValue;
        miningPerchTarget = item;
        miningPerchValid = true;
        miningPerchPosition = state.BestPosition;
        miningPerchNormal = normal;
        miningPerchTangent = tangent;
        miningPerchHitWorld = hitWorld;
        miningPerchDesiredRadius = state.BestRadius;
        miningPerchInfo =
            $"source={(selectedInitial && !usedFullScan ? "initial" : "current-scan")} " +
            $"currentSim={VecText(state.BestCurrent)} currentSpeed={state.BestCurrentSpeed:0.00} " +
            $"uniformCurrentOuterRing={state.UniformCurrentOuterRingApplied} " +
            $"validCurrentRange={state.MinValidCurrentSpeed:0.000}-{state.MaxValidCurrentSpeed:0.000} " +
            $"validSamples={state.ValidCount}/{state.NextCandidateIndex} terrain={state.InitialInfo}";
        // Retain trigger references, not their scan-time flow values. The live
        // monitor re-reads each trigger's fluctuating flow at the committed
        // position without re-enumerating every level object several times/sec.
        CollectMiningCurrentMonitorTriggerReferences(miningPerchLiveCurrentTriggers);
        miningPerchLiveCurrentSampleTimer = 0f;
        miningPerchLiveStrongCurrentTimer = 0f;
        miningPerchApproachPhase = MiningPerchApproachPhase.GoTo;
        miningCutterReachLatched = false;
        miningCutterLiveRayLostTimer = 0f;
        ResetMiningAimApproachState();
        ResetMiningApproachStuckTracker();
        PublishMiningPerchDebugMarker();
        MarkMiningCurrentSampleSelected(state.BestDebugMarkerIndex);

        miningPerchCurrentScanCompletedTarget = item;
        miningPerchCurrentScanCompletedRepositionStep = repositionStep;
        miningPerchCurrentScan = null;
        LogStep($"mining perch selected target={ItemText(item)} source={(selectedInitial && !usedFullScan ? "initial" : "current-scan")} perch={VecText(miningPerchPosition)} radius={miningPerchDesiredRadius:0.0} currentSim={VecText(state.BestCurrent)} currentSpeed={state.BestCurrentSpeed:0.00} fullScan={usedFullScan} uniformCurrentOuterRing={state.UniformCurrentOuterRingApplied} validCurrentRange={state.MinValidCurrentSpeed:0.000}-{state.MaxValidCurrentSpeed:0.000} evaluated={state.NextCandidateIndex} valid={state.ValidCount} targetClearanceRejected={state.TargetClearanceRejected} terrainOrHullRejected={state.TerrainOrHullRejected} rayRejected={state.RayRejected} routeCheck=AIObjectiveGoTo {CharacterStateText()}");
    }

    private void HoldPositionWhileMiningCurrentScanRuns(float deltaTime)
    {
        character.ClearInput(InputType.Aim);
        ResetMiningAimApproachState();
        RemoveSubObjective(ref gotoObjective);
        RemoveMiningPerchApproachObjective();
        SteeringManager?.Reset();

        Vector2 current = SampleLevelCurrent(character, out _);
        if (current.LengthSquared() <= CurrentCompensationExitThreshold * CurrentCompensationExitThreshold)
        {
            return;
        }

        // Keep the bot from drifting away while the throttled scan spans
        // several frames. Do not run the strong-current abort here: the scan
        // itself is the recovery being attempted for that condition.
        Vector2 command = ClampLength(
            -current * CurrentFeedForwardGain,
            CurrentCompensationMaxCorrection);
        character.AIController?.SteeringManager?.SteeringManual(deltaTime, command);
    }

    private static void CollectMiningCurrentTriggerSnapshots(MiningPerchCurrentScanState state)
    {
        LevelObjectManager manager = Level.Loaded?.LevelObjectManager;
        if (state == null || manager == null) { return; }

        foreach (LevelObject levelObject in manager.GetAllObjects())
        {
            if (levelObject?.Triggers == null) { continue; }
            foreach (LevelTrigger trigger in levelObject.Triggers)
            {
                if (trigger?.PhysicsBody == null ||
                    (trigger.PhysicsBody.CollidesWith & Physics.CollisionCharacter) == default ||
                    (trigger.ParentTrigger != null && !trigger.ParentTrigger.IsTriggered))
                {
                    continue;
                }
                state.CurrentTriggers.Add(new MiningCurrentTriggerSnapshot(
                    trigger,
                    trigger.GetWaterFlowVelocity()));
            }
        }
    }

    private static void CollectMiningCurrentMonitorTriggerReferences(
        List<MiningCurrentTriggerSnapshot> destination)
    {
        destination?.Clear();
        LevelObjectManager manager = Level.Loaded?.LevelObjectManager;
        if (destination == null || manager == null) { return; }

        // Include currently inactive parent-gated triggers. The live sampler
        // skips them while inactive, then automatically sees them if the level
        // activates them after the perch has already been committed.
        foreach (LevelObject levelObject in manager.GetAllObjects())
        {
            if (levelObject?.Triggers == null) { continue; }
            foreach (LevelTrigger trigger in levelObject.Triggers)
            {
                if (trigger?.PhysicsBody == null ||
                    (trigger.PhysicsBody.CollidesWith & Physics.CollisionCharacter) == default)
                {
                    continue;
                }
                destination.Add(new MiningCurrentTriggerSnapshot(trigger, Vector2.Zero));
            }
        }
    }

    private static Vector2 SampleLevelCurrentAtWorldPosition(
        Vector2 worldPosition,
        List<MiningCurrentTriggerSnapshot> snapshots,
        out int triggerCount,
        bool useLiveFlow = false)
    {
        triggerCount = 0;
        if (snapshots == null || !IsValidVector(worldPosition)) { return Vector2.Zero; }

        Vector2 totalFlowDisplay = Vector2.Zero;
        Vector2 sampleSim = ConvertUnits.ToSimUnits(worldPosition);
        foreach (MiningCurrentTriggerSnapshot snapshot in snapshots)
        {
            LevelTrigger trigger = snapshot.Trigger;
            if (trigger?.PhysicsBody?.FarseerBody == null ||
                (trigger.ParentTrigger != null && !trigger.ParentTrigger.IsTriggered) ||
                !MiningCurrentTriggerContains(trigger, sampleSim))
            {
                continue;
            }

            Vector2 flow = useLiveFlow
                ? trigger.GetWaterFlowVelocity()
                : snapshot.FlowDisplay;
            if (trigger.ForceFalloff)
            {
                float distanceDisplay = ConvertUnits.ToDisplayUnits(
                    Vector2.Distance(sampleSim, trigger.PhysicsBody.SimPosition));
                float falloff = MathHelper.Clamp(
                    1f - distanceDisplay / Math.Max(trigger.ColliderRadius, 0.001f),
                    0f,
                    1f);
                if (falloff <= 0f) { continue; }
                flow *= falloff;
            }

            if (flow.LengthSquared() <= 0.0001f) { continue; }
            triggerCount++;
            totalFlowDisplay += flow;
        }
        return ConvertUnits.ToSimUnits(totalFlowDisplay);
    }

    private static bool MiningCurrentTriggerContains(LevelTrigger trigger, Vector2 sampleSim)
    {
        Body body = trigger?.PhysicsBody?.FarseerBody;
        if (body?.FixtureList == null) { return false; }
        foreach (Fixture fixture in body.FixtureList)
        {
            if (fixture != null && fixture.TestPoint(ref sampleSim))
            {
                return true;
            }
        }
        return false;
    }

    private void ClearMiningCurrentSampleDebugMarkers()
    {
        if (character != null)
        {
            ActiveMiningCurrentSampleDebugMarkers.Remove(character);
        }
    }

    private int PublishMiningCurrentSampleDebugMarker(
        Vector2 position,
        MiningCurrentSampleResult result,
        float currentSpeed,
        float rawCurrentColorScale)
    {
        if (character == null) { return -1; }
        if (!ActiveMiningCurrentSampleDebugMarkers.TryGetValue(
            character,
            out List<MiningCurrentSampleDebugMarker> markers))
        {
            markers = new List<MiningCurrentSampleDebugMarker>();
            ActiveMiningCurrentSampleDebugMarkers[character] = markers;
        }

        markers.Add(new MiningCurrentSampleDebugMarker(
            character,
            position,
            result,
            currentSpeed,
            rawCurrentColorScale));
        return markers.Count - 1;
    }

    private void MarkMiningCurrentSampleSelected(int markerIndex)
    {
        if (character == null || markerIndex < 0 ||
            !ActiveMiningCurrentSampleDebugMarkers.TryGetValue(
                character,
                out List<MiningCurrentSampleDebugMarker> markers) ||
            markerIndex >= markers.Count)
        {
            return;
        }

        MiningCurrentSampleDebugMarker marker = markers[markerIndex];
        markers[markerIndex] = new MiningCurrentSampleDebugMarker(
            marker.Character,
            marker.Position,
            MiningCurrentSampleResult.Selected,
            marker.CurrentSpeed,
            marker.RawCurrentColorScale);
    }

    private bool TryGetMiningPerch(Item item, Item cutter, float range, out TerrainAlignment alignment)
    {
        alignment = default;
        if (item == null || item.Removed) { return false; }

        if (!miningPerchValid || miningPerchTarget != item)
        {
            alignment.Info = "current-aware mining perch not available";
            return false;
        }
        else
        {
            PublishMiningPerchDebugMarker();
        }

        Vector2 aimOrigin = GetMiningAimOriginWorld(out string aimOriginInfo);
        Vector2 bodyPosition = character?.WorldPosition ?? aimOrigin;
        Vector2 toPerch = miningPerchPosition - aimOrigin;
        float positionError = toPerch.Length();
        Vector2 steerDirection = miningPerchNormal;
        if (positionError > 0.001f)
        {
            steerDirection = toPerch / positionError;
        }

        Vector2 bodyToPerch = miningPerchPosition - bodyPosition;
        float bodyPositionError = bodyToPerch.Length();
        Vector2 itemToAimOrigin = aimOrigin - item.WorldPosition;
        float normalDistance = Vector2.Dot(itemToAimOrigin, miningPerchNormal);
        float tangentOffset = Vector2.Dot(itemToAimOrigin, miningPerchTangent);

        alignment.HasNormal = true;
        alignment.Normal = miningPerchNormal;
        alignment.Tangent = miningPerchTangent;
        alignment.HitWorld = miningPerchHitWorld;
        alignment.DesiredPosition = miningPerchPosition;
        alignment.AimOrigin = aimOrigin;
        alignment.SteerDirection = steerDirection;
        alignment.PositionError = positionError;
        alignment.BodyPositionError = bodyPositionError;
        alignment.NormalDistance = normalDistance;
        alignment.NormalError = normalDistance - miningPerchDesiredRadius;
        alignment.TangentOffset = tangentOffset;
        alignment.TangentError = Math.Abs(tangentOffset);
        alignment.Info = $"{miningPerchInfo} aimOrigin={aimOriginInfo}";
        return true;
    }

    private void LogMiningPerchRejectionOnce(Item item, string reason)
    {
        // TryGetMiningPerch runs every update while no perch is available.
        // Report once per target/reposition attempt instead of flooding F3.
        if (lastRejectedMiningPerchTarget == item &&
            lastRejectedMiningPerchRepositionStep == repositionStep)
        {
            return;
        }

        lastRejectedMiningPerchTarget = item;
        lastRejectedMiningPerchRepositionStep = repositionStep;
        LogFail($"mining perch rejected target={ItemText(item)} repositionStep={repositionStep} reason={reason} {CharacterStateText()}");
    }

    private static bool IsMiningPerchInOpenWater(Vector2 candidate, out string reason)
    {
        if (!IsValidVector(candidate))
        {
            reason = "invalid perch coordinates";
            return false;
        }

        Level level = Level.Loaded;
        if (level == null)
        {
            reason = "no loaded level for water check";
            return false;
        }
        Hull containingHull = Hull.FindHull(candidate, useWorldCoordinates: true);
        if (containingHull != null)
        {
            reason = $"inside hull {containingHull}";
            return false;
        }
        if (level.IsPositionInsideWall(candidate))
        {
            reason = $"center inside terrain at {VecText(candidate)}";
            return false;
        }

        // The marker is an aim-source destination, but the swimmer occupies an
        // area around it. Sample a small ring so a center point immediately
        // beside a slanted cave edge is not accepted as a usable water perch.
        foreach (Vector2 direction in TerrainProbeDirections)
        {
            Vector2 sample = candidate + direction * MiningPerchOpenWaterClearance;
            if (level.IsPositionInsideWall(sample))
            {
                reason = $"terrain within {MiningPerchOpenWaterClearance:0.0} of perch sample={VecText(sample)}";
                return false;
            }
            if (Hull.FindHull(sample, useWorldCoordinates: true) != null)
            {
                reason = $"hull within {MiningPerchOpenWaterClearance:0.0} of perch sample={VecText(sample)}";
                return false;
            }
        }

        reason = "open water";
        return true;
    }

    private Vector2 GetMiningAimOriginWorld(out string source)
    {
        source = "body";
        if (character?.AnimController != null)
        {
            Vector2 aimSource = character.AnimController.AimSourceWorldPos;
            if (IsValidVector(aimSource))
            {
                source = "aimsource";
                return aimSource;
            }
        }

        return character?.WorldPosition ?? Vector2.Zero;
    }

    private static bool IsValidVector(Vector2 value)
    {
        return !float.IsNaN(value.X) && !float.IsNaN(value.Y) && !float.IsInfinity(value.X) && !float.IsInfinity(value.Y);
    }

    private bool TryApproachMiningPerchWithGoTo(TerrainAlignment alignment, float targetDistance)
    {
        // The phase latch owns the GoTo/stationkeeping handoff. Keeping a second raw
        // distance test here would reintroduce the single-boundary chatter the
        // latch is intended to prevent.
        if (miningPerchApproachPhase != MiningPerchApproachPhase.GoTo)
        {
            RemoveMiningPerchApproachObjective();
            return false;
        }

        RemoveSubObjective(ref gotoObjective);
        SteeringManager?.Reset();

        if (miningPerchApproachTarget == null ||
            Vector2.DistanceSquared(miningPerchApproachTarget.WorldPosition, alignment.DesiredPosition) > 4f * 4f)
        {
            RemoveMiningPerchApproachObjective();
            miningPerchApproachTarget = new WorldPositionTarget(alignment.DesiredPosition);
        }

        bool added = TryAddSubObjective(ref miningPerchApproachObjective,
            () => new AIObjectiveGoTo(miningPerchApproachTarget, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                // The destination is valid open water, but terrain may lie
                // between the bot and it. Let outside pathing route around it.
                UsePathingOutside = true,
                // Perch geometry and hold tolerance are measured from the
                // cutter aim source, so use the same reference for arrival.
                UseDistanceRelativeToAimSourcePos = true,
                ExtraDistanceWhileSwimming = 0f,
                ExtraDistanceOutsideSub = 0f
            },
            onCompleted: () =>
            {
                LogStep($"mining perch goto completed target={ItemText(targetOre)} perch={VecText(miningPerchApproachTarget?.WorldPosition ?? Vector2.Zero)} {CharacterStateText()}");
            },
            onAbandon: () =>
            {
                if (!suppressMiningPerchApproachAbandon)
                {
                    if (miningApproachStallPending)
                    {
                        LogStep($"mining perch goto yielded to approach-stall recovery target={ItemText(targetOre)} perch={VecText(miningPerchApproachTarget?.WorldPosition ?? Vector2.Zero)} {CharacterStateText()}");
                    }
                    else
                    {
                        LogFail($"mining perch goto abandoned target={ItemText(targetOre)} perch={VecText(miningPerchApproachTarget?.WorldPosition ?? Vector2.Zero)} perchError={alignment.PositionError:0.0} bodyPerchError={alignment.BodyPositionError:0.0} dist={targetDistance:0.0} {CharacterStateText()}");
                    }
                }
                miningPerchApproachObjective = null;
                miningPerchApproachTarget = null;
            });

        if (!added && miningPerchApproachObjective == null)
        {
            LogFail($"mining perch goto could not be queued; will retry without manual approach target={ItemText(targetOre)} perch={VecText(alignment.DesiredPosition)} perchError={alignment.PositionError:0.0} bodyPerchError={alignment.BodyPositionError:0.0} dist={targetDistance:0.0} {CharacterStateText()}");
            return false;
        }

        if (added && miningPerchApproachObjective != null)
        {
            miningPerchApproachObjective.CloseEnough = MiningPerchGoToCloseEnough;
            miningPerchApproachObjective.requiredCondition = () =>
            {
                if (targetOre == null || targetOre.Removed || !IsMineableMiningTarget(targetOre)) { return true; }
                if (miningPerchApproachTarget == null || character == null) { return true; }

                Vector2 goal = miningPerchApproachTarget.WorldPosition;
                float bodyError = Vector2.Distance(character.WorldPosition, goal);
                if (bodyError <= MiningPerchGoToCloseEnough) { return true; }

                Vector2 aimOrigin = GetMiningAimOriginWorld(out _);
                Vector2 liveSteerDirection = goal - aimOrigin;
                float perchError = liveSteerDirection.Length();
                if (perchError <= MiningPerchGoToCloseEnough)
                {
                    ResetMiningApproachStuckTracker();
                    miningApproachStuckRecoveryCount = 0;
                    return true;
                }
                return false;
            };
            miningPerchApproachObjective.AbortCondition = ignoredObjective =>
            {
                if (targetOre == null || targetOre.Removed ||
                    miningPerchApproachTarget == null || character == null)
                {
                    return false;
                }

                Vector2 goal = miningPerchApproachTarget.WorldPosition;
                Vector2 aimOrigin = GetMiningAimOriginWorld(out string aimSource);
                Vector2 liveSteerDirection = goal - aimOrigin;
                float perchError = liveSteerDirection.Length();
                if (!TryNormalize(liveSteerDirection, out liveSteerDirection))
                {
                    liveSteerDirection = alignment.SteerDirection;
                }
                return QueueMiningApproachStallIfNeeded(
                    perchError,
                    perchError <= MiningPerchGoToCloseEnough,
                    "perch",
                    "goto",
                    liveSteerDirection,
                    $"perch={VecText(goal)} bodyError={Vector2.Distance(character.WorldPosition, goal):0.0} aimSource={aimSource}");
            };
            LogStep($"mining perch goto queued target={ItemText(targetOre)} perch={VecText(alignment.DesiredPosition)} perchError={alignment.PositionError:0.0} bodyPerchError={alignment.BodyPositionError:0.0} closeEnough={MiningPerchGoToCloseEnough:0.0} dist={targetDistance:0.0} {FastSwimStateText()} {CharacterStateText()}");
        }

        if (terrainDebugTimer <= 0f)
        {
            terrainDebugTimer = 1f;
            LogStep($"mining perch goto active target={ItemText(targetOre)} perch={VecText(alignment.DesiredPosition)} perchError={alignment.PositionError:0.0} bodyPerchError={alignment.BodyPositionError:0.0} holdAt={MiningPerchHoldTolerance:0.0} dist={targetDistance:0.0} objective={(miningPerchApproachObjective == null ? "nil" : "active")} usePathingOutside=true {FastSwimStateText()} {CharacterStateText()}");
        }

        return true;
    }

    private void ResetMiningApproachStuckTracker()
    {
        miningApproachStuckTimer = 0f;
        miningApproachBestError = float.MaxValue;
        miningApproachStuckKind = string.Empty;
        miningApproachStuckLastSampleTime = 0.0;
        miningApproachStallPending = false;
        pendingMiningApproachKind = string.Empty;
        pendingMiningApproachMode = string.Empty;
        pendingMiningApproachInfo = string.Empty;
        pendingMiningApproachError = 0f;
        pendingMiningApproachBestError = 0f;
        pendingMiningApproachStuckTimer = 0f;
        pendingMiningApproachSteerDirection = Vector2.Zero;
    }

    private void BeginMiningApproachTracking(float initialError, string kind)
    {
        miningApproachStuckTimer = 0f;
        miningApproachBestError = initialError;
        miningApproachStuckKind = kind ?? string.Empty;
        miningApproachStuckLastSampleTime = Timing.TotalTime;
    }

    private bool QueueMiningApproachStallIfNeeded(
        float approachError,
        bool closeEnough,
        string kind,
        string mode,
        Vector2 steerDirection,
        string info)
    {
        if (targetOre == null || targetOre.Removed || closeEnough)
        {
            ResetMiningApproachStuckTracker();
            if (closeEnough)
            {
                // Getting into a usable firing area proves that this target is
                // approachable. Any later displacement must fail afresh before
                // current escape is allowed again.
                miningApproachStuckRecoveryCount = 0;
            }
            return false;
        }

        if (float.IsNaN(approachError) || float.IsInfinity(approachError))
        {
            ResetMiningApproachStuckTracker();
            return false;
        }

        double now = Timing.TotalTime;
        if (!string.Equals(miningApproachStuckKind, kind, StringComparison.Ordinal))
        {
            BeginMiningApproachTracking(approachError, kind);
            return false;
        }

        float elapsed = miningApproachStuckLastSampleTime > 0.0
            ? MathHelper.Clamp((float)(now - miningApproachStuckLastSampleTime), 0f, 0.25f)
            : 0f;
        miningApproachStuckLastSampleTime = now;

        if (miningApproachBestError == float.MaxValue ||
            approachError < miningApproachBestError - MiningApproachStuckProgressSlack)
        {
            miningApproachBestError = approachError;
            miningApproachStuckTimer = 0f;
            return false;
        }

        miningApproachStuckTimer += elapsed;
        if (miningApproachStuckTimer < MiningApproachStuckTimeout)
        {
            return false;
        }

        if (!miningApproachStallPending)
        {
            miningApproachStallPending = true;
            pendingMiningApproachKind = kind ?? string.Empty;
            pendingMiningApproachMode = mode ?? string.Empty;
            pendingMiningApproachInfo = info ?? string.Empty;
            pendingMiningApproachError = approachError;
            pendingMiningApproachBestError = miningApproachBestError;
            pendingMiningApproachStuckTimer = miningApproachStuckTimer;
            pendingMiningApproachSteerDirection = steerDirection;
        }
        return true;
    }

    private bool TrackMiningPerchStuck(
        TerrainAlignment alignment,
        bool atPerch,
        bool shouldUseCutter,
        string mode)
    {
        bool closeEnough = atPerch || shouldUseCutter ||
            alignment.PositionError <= MiningPerchHoldTolerance;
        bool stalled = QueueMiningApproachStallIfNeeded(
            alignment.PositionError,
            closeEnough,
            "perch",
            mode,
            alignment.SteerDirection,
            $"perch={VecText(alignment.DesiredPosition)} bodyError={alignment.BodyPositionError:0.0} normalDist={alignment.NormalDistance:0.0} tangentError={alignment.TangentError:0.0}");
        return stalled && HandlePendingMiningApproachStall();
    }

    private bool TrackDirectMiningApproachStuck(
        float distance,
        float bandMax,
        Vector2 steerDirection,
        string mode)
    {
        bool stalled = QueueMiningApproachStallIfNeeded(
            Math.Max(0f, distance - bandMax),
            distance <= bandMax,
            "direct",
            mode,
            steerDirection,
            $"distance={distance:0.0} bandMax={bandMax:0.0}");
        return stalled && HandlePendingMiningApproachStall();
    }

    private bool HandlePendingMiningApproachStall()
    {
        if (!miningApproachStallPending) { return false; }

        string kind = pendingMiningApproachKind;
        string mode = pendingMiningApproachMode;
        string info = pendingMiningApproachInfo;
        float approachError = pendingMiningApproachError;
        float bestError = pendingMiningApproachBestError;
        float stuckTimer = pendingMiningApproachStuckTimer;
        Vector2 approachDirection = pendingMiningApproachSteerDirection;

        var holdable = targetOre?.GetComponent<Holdable>();
        if (targetOre == null || targetOre.Removed ||
            (holdable != null && !holdable.IsAttached))
        {
            ResetMiningApproachStuckTracker();
            return false;
        }

        miningApproachStuckRecoveryCount++;
        // Advance candidate preference before clearing the cached perch, or a
        // deterministic rescan can send the bot straight back to the same point.
        repositionStep++;

        Vector2 current = SampleLevelCurrent(character, out int currentTriggerCount);
        float currentSpeed = current.Length();
        bool perchProgressStalled = string.Equals(kind, "perch", StringComparison.Ordinal);
        bool blockingCurrentPresent = currentTriggerCount > 0 &&
            currentSpeed > CurrentCompensationExitThreshold;
        // Strong-current escape is a recovery for failure to reach a confirmed
        // perch. A direct-to-ore navigation stall does not prove that leaving the
        // local work area is useful, so it must stay on the normal retry path.
        bool currentEscapeEligible = perchProgressStalled && blockingCurrentPresent;
        float baseMaxAimingSwimSpeed = GetMaxAimingSwimSpeed();
        Vector2 diagnosticCommand = currentEscapeEligible ? -current : approachDirection;
        float effectiveMaxAimingSwimSpeed = GetEffectiveAimingSwimSpeed(
            baseMaxAimingSwimSpeed,
            diagnosticCommand,
            out bool movementOpposesFacing,
            out float movementAlignment,
            out float aimingResponseFactor);
        float progress = GetTargetMiningProgress();

        LogFail($"mining approach stuck kind={kind} mode={mode} target={ItemText(targetOre)} recovery={miningApproachStuckRecoveryCount}/{MiningApproachMaxStuckRecoveries} nextRepositionStep={repositionStep} stuckTimer={stuckTimer:0.0}/{MiningApproachStuckTimeout:0.0} approachError={approachError:0.0} bestError={bestError:0.0} progressSlack={MiningApproachStuckProgressSlack:0.0} perchProgressStalled={perchProgressStalled} blockingCurrentPresent={blockingCurrentPresent} currentEscapeEligible={currentEscapeEligible} triggers={currentTriggerCount} currentSim={VecText(current)} rawCurrentSpeed={currentSpeed:0.00} lowCurrentThreshold={CurrentCompensationExitThreshold:0.00} baseMaxAimingSwimSpeed={baseMaxAimingSwimSpeed:0.00} effectiveAimingSwimSpeed={effectiveMaxAimingSwimSpeed:0.00} movementOpposesFacing={movementOpposesFacing} movementAlignment={movementAlignment:0.00} aimingResponseFactor={aimingResponseFactor:0.00} progress={progress:0.00} info={info} {CharacterStateText()}");

        // A direct GoTo may still hold its callback after AbortCondition queues
        // this recovery. Remove it while its normal abandon handler is muted so
        // that handler cannot clear the ore target we are about to recover.
        bool previousSuppressGotoAbandon = suppressMiningTargetGotoAbandon;
        suppressMiningTargetGotoAbandon = true;
        RemoveSubObjective(ref gotoObjective);
        suppressMiningTargetGotoAbandon = previousSuppressGotoAbandon;
        ResetMiningApproachStuckTracker();
        if (miningApproachStuckRecoveryCount <= MiningApproachMaxStuckRecoveries)
        {
            // Current is only an escape qualifier after the approach tracker
            // has proved that the bot cannot get close to its work position.
            if (currentEscapeEligible &&
                TryStartStrongCurrentEscape(
                    current,
                    currentTriggerCount,
                    effectiveMaxAimingSwimSpeed,
                    perchProgressStalled,
                    $"{kind}-{mode}-approach-stalled",
                    progress))
            {
                return true;
            }

            string recoveryReason = currentEscapeEligible
                ? "escape objective could not be queued"
                : !perchProgressStalled
                    ? "stall was not progression toward a perch"
                    : "no blocking current at stalled perch approach";
            LogFail($"mining approach recovery without current escape reason={recoveryReason}; rescanning after short backoff target={ItemText(targetOre)} {CharacterStateText()}");
            ClearMiningPerch();
            TriggerBackoff();
            return true;
        }

        if (currentEscapeEligible)
        {
            if (TrySkipCurrentTargetAndContinue($"strong current {kind}-{mode} approach remained stalled after recoveries"))
            {
                return true;
            }
            TriggerStrongCurrentAbort(
                current,
                currentTriggerCount,
                effectiveMaxAimingSwimSpeed,
                $"{kind}-{mode}-approach-stalled",
                "no unskipped mine targets remain after current-blocked approach recoveries",
                allowSkip: false);
            return true;
        }

        // A non-perch stall, or a perch stall without live current, remains a
        // geometry/navigation failure. Cool the node down instead of incorrectly
        // reporting a strong-current abort.
        Item stalledTarget = targetOre;
        miningTargetCooldowns[stalledTarget] = MiningTargetRetryCooldown;
        LogFail($"mine target temporarily cooled down after non-escape approach stalls cooldown={MiningTargetRetryCooldown:0.0}s perchProgressStalled={perchProgressStalled} blockingCurrentPresent={blockingCurrentPresent} target={ItemText(stalledTarget)} {CharacterStateText()}");
        ClearTarget();
        return true;
    }

    private bool UseCutterAndTrackProgress(float deltaTime, Item cutter, Holdable holdable)
    {
        if (targetOre == null || cutter == null) { return false; }

        character.SetInput(cutter.IsShootable ? InputType.Shoot : InputType.Use, false, true);
        cutter.Use(deltaTime, character);

        var lr = targetOre.GetComponent<LevelResource>();
        detachSampleTimer += deltaTime;
        if (detachSampleTimer < DetachSampleInterval)
        {
            return false;
        }

        detachSampleTimer = 0f;
        float current = lr != null ? lr.DeattachTimer : (holdable != null ? (holdable.IsAttached ? 0f : 999f) : 0f);

        if (current > lastDeattachTimer + 0.01f)
        {
            lastDeattachTimer = current;
            noProgressTimer = 0f;
            miningBlockedPoseTimer = 0f;
            miningPoseRetryCount = 0;
            return false;
        }

        noProgressTimer += DetachSampleInterval;
        if (noProgressTimer < NoProgressBeforeReposition)
        {
            return false;
        }

        return HandleOrePoseFailure(
            $"no detach progress timer={current:0.00} for {NoProgressBeforeReposition:0.0}s");
    }

    private bool TrackOreBlockedPose(
        float deltaTime,
        bool poseReady,
        bool cutterReady,
        string reason)
    {
        if (!poseReady || cutterReady)
        {
            miningBlockedPoseTimer = 0f;
            return false;
        }

        miningBlockedPoseTimer += Math.Max(0f, deltaTime);
        if (miningBlockedPoseTimer < BlockedPoseBeforeReposition)
        {
            return false;
        }
        return HandleOrePoseFailure(
            $"confirmed position could not fire for {BlockedPoseBeforeReposition:0.0}s: {reason}");
    }

    private bool HandleOrePoseFailure(string reason)
    {
        if (targetOre == null) { return true; }
        miningPoseRetryCount++;
        noProgressTimer = 0f;
        detachSampleTimer = 0f;
        miningBlockedPoseTimer = 0f;
        lastDeattachTimer = GetTargetMiningProgress();

        if (miningPoseRetryCount <= MiningPoseMaxRetries)
        {
            repositionStep++;
            LogFail($"ore pose failed reason={reason}; rescanning current-aware perch retry={miningPoseRetryCount}/{MiningPoseMaxRetries} target={ItemText(targetOre)} {CharacterStateText()}");
            ClearMiningPerch();
            TriggerBackoff();
            return true;
        }

        Item skippedTarget = targetOre;
        miningTargetCooldowns[skippedTarget] = MiningTargetRetryCooldown;
        LogFail($"ore temporarily skipped cooldown={MiningTargetRetryCooldown:0.0}s reason={reason} target={ItemText(skippedTarget)} {CharacterStateText()}");
        ClearTarget();
        return true;
    }

    private bool TrackCrystalShardBlockedPose(
        float deltaTime,
        bool cutterReady,
        string reason)
    {
        if (cutterReady)
        {
            crystalShardBlockedPoseTimer = 0f;
            return false;
        }

        crystalShardBlockedPoseTimer += Math.Max(0f, deltaTime);
        if (crystalShardBlockedPoseTimer < BlockedPoseBeforeReposition)
        {
            return false;
        }
        float health = targetCrystalShard?.Health ?? 0f;
        return HandleCrystalShardBlocked(
            $"confirmed position could not fire for {BlockedPoseBeforeReposition:0.0}s: {reason}",
            health);
    }

    private void PublishMiningPerchDebugMarker()
    {
        if (character == null || !miningPerchValid) { return; }
        ActiveMiningPerchDebugMarkers[character] = new MiningPerchDebugMarker(character, miningPerchPosition, MiningPerchHoldTolerance * 2f);
    }

    private bool TryFindTerrainNormal(Item item, out Vector2 normal, out Vector2 hitWorld, out string info)
    {
        if (item == null)
        {
            normal = Vector2.Zero;
            hitWorld = Vector2.Zero;
            info = "no item";
            return false;
        }

        return TryFindTerrainNormal(item.WorldPosition, out normal, out hitWorld, out info);
    }

    private bool TryFindTerrainNormal(Vector2 center, out Vector2 normal, out Vector2 hitWorld, out string info)
    {
        normal = Vector2.Zero;
        hitWorld = Vector2.Zero;
        info = "no terrain hit";

        if (!IsValidVector(center)) { return false; }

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

        if (bestScore == float.MaxValue)
        {
            return false;
        }

        normal = bestNormal;
        hitWorld = bestHit;
        info = bestInfo;
        return true;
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

    private bool UpdateMiningCutterReachLatch(float beamTargetDistance, float reachDistance)
    {
        bool wasLatched = miningCutterReachLatched;
        if (miningCutterReachLatched)
        {
            if (beamTargetDistance > reachDistance + MiningCutterReachReleasePadding)
            {
                miningCutterReachLatched = false;
            }
        }
        else if (beamTargetDistance <= reachDistance)
        {
            miningCutterReachLatched = true;
        }

        if (wasLatched != miningCutterReachLatched)
        {
            LogStep($"mining cutter reach latch={(miningCutterReachLatched ? "entered" : "released")} target={ItemText(targetOre)} beamDist={beamTargetDistance:0.0} enter={reachDistance:0.0} release={reachDistance + MiningCutterReachReleasePadding:0.0} {CharacterStateText()}");
        }
        return miningCutterReachLatched;
    }

    private MiningPerchApproachPhase UpdateMiningPerchApproachPhase(
        TerrainAlignment alignment)
    {
        MiningPerchApproachPhase previous = miningPerchApproachPhase;
        switch (miningPerchApproachPhase)
        {
            case MiningPerchApproachPhase.GoTo:
                if (alignment.PositionError <= MiningPerchHoldTolerance)
                {
                    miningPerchApproachPhase = MiningPerchApproachPhase.Hold;
                    miningCutterLiveRayLostTimer = 0f;
                }
                break;
        }

        if (previous != miningPerchApproachPhase)
        {
            LogStep($"mining perch phase {previous}->{miningPerchApproachPhase} target={ItemText(targetOre)} perchError={alignment.PositionError:0.0} bodyPerchError={alignment.BodyPositionError:0.0} gotoComplete={MiningPerchGoToCloseEnough:0.0} holdEnter={MiningPerchHoldTolerance:0.0} holdRelease={MiningPerchHoldReleaseTolerance:0.0} {CharacterStateText()}");
        }
        return miningPerchApproachPhase;
    }

    private bool UpdateMiningPerchLiveRayRelease(
        float deltaTime,
        TerrainAlignment alignment,
        bool liveTargetRayConfirmed,
        string blockedReason)
    {
        if (miningPerchApproachPhase != MiningPerchApproachPhase.Hold ||
            alignment.PositionError <= MiningPerchHoldReleaseTolerance ||
            liveTargetRayConfirmed)
        {
            miningCutterLiveRayLostTimer = 0f;
            return false;
        }

        miningCutterLiveRayLostTimer += Math.Max(0f, deltaTime);
        if (miningCutterLiveRayLostTimer < MiningCutterLiveRayLossGrace)
        {
            return false;
        }

        miningPerchApproachPhase = MiningPerchApproachPhase.GoTo;
        miningCutterReachLatched = false;
        LogStep($"mining perch phase Hold->GoTo reason=live-ray-lost target={ItemText(targetOre)} rayLostTimer={miningCutterLiveRayLostTimer:0.00}/{MiningCutterLiveRayLossGrace:0.00} ray={blockedReason} perchError={alignment.PositionError:0.0} bodyPerchError={alignment.BodyPositionError:0.0} holdRelease={MiningPerchHoldReleaseTolerance:0.0} {CharacterStateText()}");
        miningCutterLiveRayLostTimer = 0f;
        return true;
    }

    private bool UpdateDirectMiningPoseHysteresis(
        float deltaTime,
        bool canSee,
        float distance,
        float range,
        float bandMax,
        bool rawPoseReady)
    {
        bool wasLatched = directMiningPoseLatched;
        if (!directMiningPoseLatched)
        {
            directMiningPoseLostSightTimer = 0f;
            directMiningPoseLatched = canSee && rawPoseReady;
        }
        else
        {
            directMiningPoseLostSightTimer = canSee
                ? 0f
                : directMiningPoseLostSightTimer + Math.Max(0f, deltaTime);
            bool outsideReleaseBand =
                distance > bandMax + DirectMiningPoseRangeReleasePadding ||
                distance > range * 1.05f + DirectMiningPoseRangeReleasePadding;
            if (outsideReleaseBand ||
                directMiningPoseLostSightTimer >= DirectMiningPoseLostSightGrace)
            {
                directMiningPoseLatched = false;
            }
        }

        if (wasLatched != directMiningPoseLatched)
        {
            LogStep($"direct mining pose latch={(directMiningPoseLatched ? "entered" : "released")} target={ItemText(targetOre)} canSee={canSee} dist={distance:0.0} rawReady={rawPoseReady} farRelease={bandMax + DirectMiningPoseRangeReleasePadding:0.0} rangeRelease={range * 1.05f + DirectMiningPoseRangeReleasePadding:0.0} lostSight={directMiningPoseLostSightTimer:0.00}/{DirectMiningPoseLostSightGrace:0.00} {CharacterStateText()}");
        }
        return directMiningPoseLatched;
    }

    private void ResetDirectMiningPoseHysteresis()
    {
        directMiningPoseLatched = false;
        directMiningPoseLostSightTimer = 0f;
    }

    private void ResetMiningAimApproachState()
    {
        miningAimAcquisitionTimer = 0f;
        miningAimSwimBurstTimer = 0f;
        miningAimOppositionLatched = false;
    }

    private bool IsAimingMovementStronglyOpposed(
        Vector2 desiredSteering,
        out float movementAlignment)
    {
        movementAlignment = 1f;
        if (character?.AnimController?.Collider == null ||
            !TryNormalize(desiredSteering, out Vector2 movementDirection))
        {
            miningAimOppositionLatched = false;
            return false;
        }

        // Match HumanoidAnimController.UpdateSwimming: it measures movement
        // against the collider's actual forward direction after aiming has
        // begun rotating the swimmer, rather than against the cursor vector.
        Vector2 bodyForward = VectorExtensions.Forward(
            character.AnimController.Collider.Rotation + MathHelper.PiOver2);
        if (!TryNormalize(bodyForward, out bodyForward))
        {
            miningAimOppositionLatched = false;
            return false;
        }

        movementAlignment = MathHelper.Clamp(
            Vector2.Dot(bodyForward, movementDirection),
            -1f,
            1f);
        if (miningAimOppositionLatched)
        {
            if (movementAlignment >= AimingApproachOpposedReleaseDotThreshold)
            {
                miningAimOppositionLatched = false;
            }
        }
        else if (movementAlignment < AimingApproachOpposedDotThreshold)
        {
            miningAimOppositionLatched = true;
        }
        return miningAimOppositionLatched;
    }

    private bool PrepareCutterForTarget(
        Item cutter,
        Vector2 targetWorldPosition,
        float range,
        Item intendedItem,
        LevelObject intendedLevelObject,
        out float cutterAngle,
        out string blockedReason)
    {
        return PrepareCutterForTarget(
            cutter,
            targetWorldPosition,
            range,
            intendedItem,
            intendedLevelObject,
            out cutterAngle,
            out blockedReason,
            out _);
    }

    private bool PrepareCutterForTarget(
        Item cutter,
        Vector2 targetWorldPosition,
        float range,
        Item intendedItem,
        LevelObject intendedLevelObject,
        out float cutterAngle,
        out string blockedReason,
        out bool targetRayConfirmed)
    {
        cutterAngle = 0f;
        blockedReason = "invalid cutter target";
        targetRayConfirmed = false;
        if (cutter == null || cutter.Removed || !IsValidVector(targetWorldPosition))
        {
            return false;
        }

        RepairTool repairTool = cutter.GetComponent<RepairTool>();
        Vector2 barrelWorld = GetCutterBarrelWorld(cutter, repairTool);
        Vector2 toolToTarget = targetWorldPosition - barrelWorld;
        if (!TryNormalize(toolToTarget, out Vector2 desiredBeamDirection))
        {
            blockedReason = "target overlaps cutter barrel";
            return false;
        }

        // Recompute a cursor point on the live barrel-to-target line every
        // frame. Arm aiming and torso rotation can then remove angular error
        // without translating the character away from the chosen perch.
        Vector2 cursorWorld = barrelWorld + desiredBeamDirection *
            (toolToTarget.Length() + Math.Min(AimPastTarget, range * 0.35f));
        character.CursorPosition = cursorWorld;
        if (character.Submarine != null)
        {
            character.CursorPosition -= character.Submarine.Position;
        }
        if (cutter.RequireAimToUse)
        {
            character.SetInput(InputType.Aim, false, true);
        }

        // Arm aiming alone is not enough to turn a swimming character and its
        // held cutter reliably. Match the repair objective's torso rotation.
        if (character.AnimController?.InWater == true &&
            character.AnimController.Collider != null)
        {
            Limb torso = character.AnimController.GetLimb(LimbType.Torso);
            if (torso != null)
            {
                Vector2 mousePosition = ConvertUnits.ToSimUnits(character.CursorPosition);
                Vector2 aimDifference =
                    (mousePosition - torso.SimPosition) * character.AnimController.Dir;
                character.AnimController.Collider.SmoothRotate(
                    MathUtils.VectorToAngle(aimDifference),
                    5f);
            }
        }

        Vector2 cutterRayDirection = desiredBeamDirection;

        if (cutter.body != null)
        {
            float barrelRotation = MathHelper.ToRadians(repairTool?.BarrelRotation ?? 0f);
            Vector2 cutterForward = VectorExtensions.Forward(
                cutter.body.TransformedRotation + barrelRotation);
            cutterRayDirection = cutterForward;
            // Angle is diagnostic only. The cutter may fire at any orientation
            // as long as its actual forward ray reaches the intended target and
            // passes the safety check below.
            cutterAngle = VectorExtensions.Angle(cutterForward, desiredBeamDirection);
        }

        if (!HasConfirmedMiningTargetRayAlongDirection(
            barrelWorld,
            cutterRayDirection,
            range,
            intendedItem,
            intendedLevelObject,
            out blockedReason))
        {
            return false;
        }
        targetRayConfirmed = true;
        if (!IsMiningRaySafe(
            barrelWorld,
            barrelWorld + cutterRayDirection * range,
            out blockedReason))
        {
            return false;
        }

        blockedReason = "confirmed";
        return true;
    }

    private static Vector2 GetCutterBarrelWorld(Item cutter, RepairTool repairTool)
    {
        if (cutter == null) { return Vector2.Zero; }
        return cutter.WorldPosition +
            (repairTool?.TransformedBarrelPos ?? Vector2.Zero);
    }

    private static float GetPlanningCutterRange(Item cutter, float range)
    {
        RepairTool repairTool = cutter?.GetComponent<RepairTool>();
        // Candidate perches represent the bot/aim-source position. Native
        // RepairTool rays start at the end of the barrel, so include that
        // offset when validating a hypothetical pose.
        return Math.Max(1f, range) +
            (repairTool?.TransformedBarrelPos.Length() ?? 0f);
    }

    private bool HasConfirmedMiningTargetRay(
        Vector2 rayStartWorld,
        Vector2 targetWorldPosition,
        float range,
        Item intendedItem,
        LevelObject intendedLevelObject,
        out string reason)
    {
        Vector2 ray = targetWorldPosition - rayStartWorld;
        if (!TryNormalize(ray, out Vector2 direction))
        {
            reason = "zero-length cutter ray";
            return false;
        }

        return HasConfirmedMiningTargetRayAlongDirection(
            rayStartWorld,
            direction,
            range,
            intendedItem,
            intendedLevelObject,
            out reason);
    }

    private bool HasConfirmedMiningTargetRayAlongDirection(
        Vector2 rayStartWorld,
        Vector2 direction,
        float range,
        Item intendedItem,
        LevelObject intendedLevelObject,
        out string reason)
    {
        reason = "no intended target on cutter ray";
        if (!TryNormalize(direction, out direction))
        {
            reason = "invalid cutter direction";
            return false;
        }

        Vector2 rayEndWorld = rayStartWorld + direction * Math.Max(1f, range);
        Vector2 rayStartSimWorld = ConvertUnits.ToSimUnits(rayStartWorld);
        Vector2 rayEndSimWorld = ConvertUnits.ToSimUnits(rayEndWorld);

        // RepairTool performs an additional local-space raycast for every
        // nearby submarine when used in open water. Mirror that part here so
        // a world-space ore ray cannot be approved through a submarine hull.
        foreach (Submarine submarine in Submarine.Loaded)
        {
            if (submarine == null || submarine.Removed) { continue; }
            Body blocker = Submarine.PickBody(
                rayStartSimWorld - submarine.SimPosition,
                rayEndSimWorld - submarine.SimPosition,
                collisionCategory:
                    Physics.CollisionWall |
                    Physics.CollisionRepairableWall |
                    Physics.CollisionItemBlocking,
                customPredicate: fixture =>
                {
                    Body body = fixture.Body;
                    if (body?.UserData is Structure) { return true; }

                    // Plasma-cutter beams pierce ore items. Keep other
                    // submarine-local items as blockers to avoid approving a
                    // firing pose through machinery or loose equipment.
                    return TryGetBodyItem(body, out Item blockingItem) &&
                        !IsOreItemForCutterRay(blockingItem);
                },
                allowInsideFixture: true);
            if (blocker != null)
            {
                reason = $"blocked by submarine {submarine.Info?.Name ?? submarine.ToString()}";
                return false;
            }
        }

        List<Body> hits = Submarine.PickBodies(
                rayStartSimWorld,
                rayEndSimWorld,
                collisionCategory:
                    Physics.CollisionWall |
                    Physics.CollisionItem |
                    Physics.CollisionLevel |
                    Physics.CollisionRepairableWall |
                    Physics.CollisionItemBlocking,
                ignoreSensors: false,
                allowInsideFixture: true)
            .Where(body => body?.UserData != null)
            .Distinct()
            .OrderBy(body => Submarine.LastPickedBodyDist(body))
            .ToList();

        foreach (Body hit in hits)
        {
            if (BodyMatchesMiningTarget(hit, intendedItem, intendedLevelObject))
            {
                reason = "confirmed";
                return true;
            }

            // RepairMultiple plasma cutters pierce cave cells, ore items, and
            // level objects. Only structures and non-ore items invalidate the
            // candidate before the intended target is encountered.
            if (hit.UserData is Structure ||
                (TryGetBodyItem(hit, out Item blockingItem) &&
                    !IsOreItemForCutterRay(blockingItem)))
            {
                reason = $"blocked by {hit.UserData.GetType().Name}";
                return false;
            }
        }

        return false;
    }

    private static bool BodyMatchesMiningTarget(
        Body body,
        Item intendedItem,
        LevelObject intendedLevelObject)
    {
        if (body == null) { return false; }
        if (intendedLevelObject != null && body.UserData == intendedLevelObject)
        {
            return true;
        }
        return intendedItem != null &&
            TryGetBodyItem(body, out Item hitItem) &&
            hitItem == intendedItem;
    }

    private static bool IsOreItemForCutterRay(Item item)
    {
        // Include detached ore as well as attached nodes: both retain the ore
        // tag and should be transparent to the piercing cutter beam.
        return item != null && item.HasTag(OreTag);
    }

    private static bool TryGetBodyItem(Body body, out Item item)
    {
        item = body?.UserData switch
        {
            Item hitItem => hitItem,
            Holdable holdable => holdable.Item,
            _ => null
        };
        return item != null;
    }

    private bool IsMiningRaySafe(
        Vector2 rayStartWorld,
        Vector2 targetWorldPosition,
        out string reason)
    {
        foreach (Body hit in Submarine.PickBodies(
            ConvertUnits.ToSimUnits(rayStartWorld),
            ConvertUnits.ToSimUnits(targetWorldPosition),
            collisionCategory: Physics.CollisionCharacter))
        {
            Character other = hit?.UserData switch
            {
                Character hitCharacter => hitCharacter,
                Limb limb => limb.character,
                _ => null
            };
            if (other != null &&
                other != character &&
                HumanAIController.IsFriendly(character, other))
            {
                reason = $"friendly {other.Name} is in the cutter beam";
                return false;
            }
        }

        reason = "safe";
        return true;
    }

    private bool UpdateCurrentCompensationHysteresis(Vector2 current, string context)
    {
        float currentSpeed = current.Length();
        bool wasLatched = currentCompensationLatched;
        if (currentCompensationLatched)
        {
            if (currentSpeed < CurrentCompensationExitThreshold)
            {
                currentCompensationLatched = false;
            }
        }
        else if (currentSpeed > CurrentCompensationEnterThreshold)
        {
            currentCompensationLatched = true;
        }

        if (wasLatched != currentCompensationLatched)
        {
            LogStep($"current compensation latch={(currentCompensationLatched ? "entered" : "released")} context={context} currentSpeed={currentSpeed:0.00} enter={CurrentCompensationEnterThreshold:0.00} release={CurrentCompensationExitThreshold:0.00} {CharacterStateText()}");
        }
        return currentCompensationLatched;
    }

    private bool SteerManualWithCurrentCompensation(float deltaTime, Vector2 desiredSteering, string context, Vector2 aimDirection = default(Vector2))
    {
        if (character?.AIController?.SteeringManager == null) { return false; }

        // HumanAIController does not need a synthetic InputType.Run key from
        // objectives. It selects fast movement from the active objective's
        // ForceRun property; this mining objective keeps ForceRun true during
        // both GoTo approach and manual current-compensated station keeping.
        Vector2 command = desiredSteering;
        Vector2 current = SampleLevelCurrent(character, out int currentTriggerCount);
        bool hasCurrent = UpdateCurrentCompensationHysteresis(current, context);

        if (hasCurrent && character.AnimController?.Collider != null)
        {
            float baseMaxAimingSwimSpeed = GetMaxAimingSwimSpeed();
            Vector2 actualVelocity = character.AnimController.Collider.LinearVelocity;

            // Flow already carrying the bot toward its requested position is
            // useful movement, not a disturbance. Cancel only the sideways and
            // adverse components; velocity feedback will still brake overshoot.
            Vector2 currentToCancel = current;
            float helpfulCurrentSpeed = 0f;
            if (TryNormalize(desiredSteering, out Vector2 desiredDirection))
            {
                helpfulCurrentSpeed = Math.Max(
                    0f,
                    Vector2.Dot(current, desiredDirection));
                currentToCancel -= desiredDirection * helpfulCurrentSpeed;
            }

            Vector2 feedForwardCorrection = ClampLength(
                -currentToCancel * CurrentFeedForwardGain,
                CurrentCompensationMaxCorrection);
            Vector2 velocityFeedbackCorrection =
                (desiredSteering - actualVelocity) * CurrentVelocityFeedbackGain;
            Vector2 compensation = ClampLength(
                feedForwardCorrection + velocityFeedbackCorrection,
                CurrentCompensationMaxCorrection);
            command = ClampLength(
                desiredSteering + compensation,
                CurrentCompensationMaxCommand);

            float effectiveMaxAimingSwimSpeed = GetEffectiveAimingSwimSpeed(
                baseMaxAimingSwimSpeed,
                command,
                out bool movementOpposesFacing,
                out float movementAlignment,
                out float aimingResponseFactor);

            // Current magnitude alone must never change the objective state.
            // It can strengthen steering immediately, but escape is authorized
            // only by the separate approach-progress tracker after a real stall.

            currentCompensationDebugTimer -= deltaTime;
            if (currentCompensationDebugTimer <= 0f)
            {
                currentCompensationDebugTimer = CurrentCompensationDebugInterval;
                LogStep($"current compensation context={context} triggers={currentTriggerCount} desired={VecText(desiredSteering)} currentSim={VecText(current)} currentSpeed={current.Length():0.00} helpfulCurrentSpeed={helpfulCurrentSpeed:0.00} currentToCancel={VecText(currentToCancel)} {FastSwimStateText()} selectedMaxSwimSpeed={baseMaxAimingSwimSpeed:0.00} effectiveAimingSwimSpeed={effectiveMaxAimingSwimSpeed:0.00} movementOpposesFacing={movementOpposesFacing} movementAlignment={movementAlignment:0.00} aimingResponseFactor={aimingResponseFactor:0.00} aimHeld={character.IsKeyDown(InputType.Aim)} aimDir={VecText(aimDirection)} feedForwardGain={CurrentFeedForwardGain:0.00} feedForwardCorrection={VecText(feedForwardCorrection)} feedbackGain={CurrentVelocityFeedbackGain:0.00} velocityFeedbackCorrection={VecText(velocityFeedbackCorrection)} compensation={VecText(compensation)} maxCorrection={CurrentCompensationMaxCorrection:0.00} maxCommand={CurrentCompensationMaxCommand:0.00} actualVel={VecText(actualVelocity)} command={VecText(command)} {CharacterStateText()}");
            }
        }
        if (command.LengthSquared() <= 0.0001f) { return false; }
        character.AIController.SteeringManager.SteeringManual(deltaTime, command);
        return false;
    }

    private float GetEffectiveAimingSwimSpeed(
        float baseSpeed,
        Vector2 command,
        out bool movementOpposesFacing,
        out float movementAlignment,
        out float aimingResponseFactor)
    {
        movementOpposesFacing = false;
        movementAlignment = 1f;
        aimingResponseFactor = 1f;
        if (baseSpeed <= 0f)
        {
            return 0f;
        }

        if (character?.AnimController?.Collider == null ||
            !character.IsKeyDown(InputType.Aim) ||
            !TryNormalize(command, out Vector2 commandDirection))
        {
            return baseSpeed;
        }

        Vector2 bodyForward = VectorExtensions.Forward(
            character.AnimController.Collider.Rotation + MathHelper.PiOver2);
        if (!TryNormalize(bodyForward, out bodyForward))
        {
            return baseSpeed;
        }

        movementAlignment = MathHelper.Clamp(
            Vector2.Dot(bodyForward, commandDirection),
            -1f,
            1f);
        if (movementAlignment >= 0f)
        {
            return baseSpeed;
        }

        movementOpposesFacing = true;
        // HumanoidAnimController.UpdateSwimming replaces its normal velocity
        // interpolation with Clamp((1 + dot) / 10, 0.01, 0.1) whenever the
        // swimmer moves against its facing. Normalize that vanilla response to
        // 0.1..1.0 so current-overpower checks reflect the exact angle instead
        // of the previous fixed 0.8 assumption. This is movement authority,
        // not a synthetic speed limit applied to the character.
        float vanillaOpposedResponse = MathHelper.Clamp(
            (1f + movementAlignment) / 10f,
            0.01f,
            0.1f);
        aimingResponseFactor = MathHelper.Clamp(
            vanillaOpposedResponse / 0.1f,
            0.1f,
            1f);
        return baseSpeed * aimingResponseFactor;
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

    private static Vector2 ClampLength(Vector2 value, float maxLength)
    {
        if (maxLength <= 0f) { return Vector2.Zero; }
        float lengthSq = value.LengthSquared();
        float maxLengthSq = maxLength * maxLength;
        if (lengthSq <= maxLengthSq || lengthSq < 0.0001f) { return value; }
        return value / (float)Math.Sqrt(lengthSq) * maxLength;
    }

    private float GetMaxAimingSwimSpeed()
    {
        if (character?.AnimController == null || !character.AnimController.InWater)
        {
            return 0f;
        }

        float speed = character.AnimController.GetCurrentSpeed(ForceRun && character.CanRun);
        speed = character.ApplyTemporarySpeedLimits(speed);

        float speedMultiplier = character.SpeedMultiplier;
        if (!float.IsNaN(speedMultiplier) && !float.IsInfinity(speedMultiplier) && speedMultiplier > 0f)
        {
            speed *= speedMultiplier;
        }

        if (float.IsNaN(speed) || float.IsInfinity(speed) || speed < 0f)
        {
            return 0f;
        }
        return speed;
    }

    private string FastSwimStateText()
    {
        if (character?.AnimController == null)
        {
            return $"forceRun={ForceRun} canRun=false fastSwimRequested=false slowSwimSpeed=0.00 fastSwimSpeed=0.00";
        }

        bool fastSwimRequested = ForceRun && character.CanRun;
        float slowSwimSpeed = character.AnimController.GetCurrentSpeed(false);
        float fastSwimSpeed = character.AnimController.GetCurrentSpeed(true);
        return $"forceRun={ForceRun} canRun={character.CanRun} fastSwimRequested={fastSwimRequested} slowSwimSpeed={slowSwimSpeed:0.00} fastSwimSpeed={fastSwimSpeed:0.00}";
    }

    private void TriggerStrongCurrentAbort(Vector2 current, int currentTriggerCount, float maxAimingSwimSpeed, string context, string reason, bool allowSkip = true)
    {
        if (allowSkip && TrySkipCurrentTargetAndContinue($"strong current {context}: {reason}"))
        {
            return;
        }

        RemoveSubObjective(ref gotoObjective);
        RemoveSubObjective(ref pickupOreObjective);
        pickupOreTarget = null;
        RemoveSubObjective(ref getPlasmaCutterObjective);
        RemoveCurrentEscapeObjective();
        ClearMiningPerch();
        SpeakReport(StrongCurrentReport);
        LogFail($"strong current abort reason={reason} context={context} triggers={currentTriggerCount} currentSim={VecText(current)} currentSpeed={current.Length():0.00} maxAimingSwimSpeed={maxAimingSwimSpeed:0.00} progress={GetTargetMiningProgress():0.00} escapeProgress={strongCurrentEscapeProgress:0.00} {CharacterStateText()}");
        Abandon = true;
    }

    private bool TrySkipCurrentTargetAndContinue(string reason)
    {
        if (targetOre == null || targetOre.Removed)
        {
            return false;
        }

        Item skippedTarget = targetOre;
        skippedMiningTargets.Add(skippedTarget);
        int remainingUnskipped = CountMineableTargets(visibleOnly: false, includeSkipped: false);
        LogFail($"skipping mine target reason={reason} target={ItemText(skippedTarget)} remainingUnskipped={remainingUnskipped} skipped={skippedMiningTargets.Count} looseCandidates={CountLooseOreCandidatesOnly()} {CharacterStateText()}");

        if (remainingUnskipped <= 0)
        {
            return false;
        }

        ClearTarget();
        return true;
    }

    private bool TryStartStrongCurrentEscape(
        Vector2 current,
        int currentTriggerCount,
        float maxAimingSwimSpeed,
        bool perchProgressStalled,
        string context,
        float currentProgress)
    {
        if (character?.AIController == null || targetOre == null || targetOre.Removed)
        {
            return false;
        }
        if (!perchProgressStalled ||
            currentTriggerCount <= 0 ||
            current.LengthSquared() <= CurrentCompensationExitThreshold * CurrentCompensationExitThreshold)
        {
            // Defensive boundary: only a verified failure to make progress
            // toward a perch in live current may enter escape.
            return false;
        }

        RemoveSubObjective(ref gotoObjective);
        RemoveCurrentEscapeObjective();
        ClearMiningPerch();
        miningPerchCurrentScan = null;
        miningPerchCurrentScanCompletedTarget = null;
        miningPerchCurrentScanCompletedRepositionStep = int.MinValue;

        currentEscapeOrigin = character.WorldPosition;
        Vector2 escapePosition = GetStrongCurrentEscapePosition(current, out string escapeDirectionInfo);
        currentEscapeTarget = new WorldPositionTarget(escapePosition);
        strongCurrentEscapeProgress = currentProgress;
        currentEscapeTimer = 0f;
        currentEscapeStuckTimer = 0f;
        currentEscapeReissueCount = 0;
        currentEscapeLastCurrent = current;
        currentEscapeBestDistSq = Vector2.DistanceSquared(character.WorldPosition, escapePosition);
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = Timing.TotalTime;
        currentEscapeProgressPosition = character.WorldPosition;

        if (!TryQueueStrongCurrentEscapeObjective())
        {
            currentEscapeTarget = null;
            currentEscapeOrigin = Vector2.Zero;
            return false;
        }

        LogStep($"strong current escape queued context={context} perchProgressStalled={perchProgressStalled} triggers={currentTriggerCount} currentSim={VecText(current)} currentSpeed={current.Length():0.00} maxAimingSwimSpeed={maxAimingSwimSpeed:0.00} progress={currentProgress:0.00} origin={VecText(currentEscapeOrigin)} guide={VecText(escapePosition)} guideDist={Math.Sqrt(currentEscapeBestDistSq):0.0} timeout={StrongCurrentEscapeTimeout:0.0} maxDistance={StrongCurrentEscapeMaxDistance:0.0} direction={escapeDirectionInfo} completion=raw-current-sensor-only clearRawThreshold={CurrentCompensationExitThreshold:0.00} clearDuration={StrongCurrentEscapeClearDuration:0.00} {CharacterStateText()}");
        return true;
    }

    private bool TryQueueStrongCurrentEscapeObjective()
    {
        bool added = TryAddSubObjective(ref currentEscapeObjective,
            () => new AIObjectiveGoTo(currentEscapeTarget, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                // The local clearance scan already chose the safe departure
                // direction. Outside waypoint pathing can bend the swimmer back
                // across the obstruction that produced that direction.
                UsePathingOutside = false,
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
            onCompleted: () => LogStep($"strong current escape vanilla goto completed because current sensor cleared clearTimer={currentEscapeClearTimer:0.00} {CharacterStateText()}"));

        if (!added || currentEscapeObjective == null)
        {
            return false;
        }

        currentEscapeObjective.CloseEnough = StrongCurrentEscapeSensorEvaluationRadius;
        // Distance only admits the required-condition check; it cannot complete
        // this GoTo by itself. The guide remains inside the capped 500-unit
        // escape radius, so the current sensor remains the success authority.
        currentEscapeObjective.requiredCondition = IsStrongCurrentEscapeClear;
        currentEscapeObjective.AbortCondition = ignoredObjective =>
        {
            bool currentIsClear = UpdateStrongCurrentEscapeState(
                out Vector2 current,
                out int triggerCount,
                out _);
            bool maximumDistanceReached = HasReachedStrongCurrentEscapeMaxDistance();
            if (!currentIsClear && !maximumDistanceReached)
            {
                // AbortCondition is evaluated while the GoTo subobjective owns
                // execution, so advance the rolling guide from here rather than
                // waiting for the parent objective to regain control.
                AdvanceStrongCurrentEscapeGuideIfNeeded(current, triggerCount);
            }
            return currentEscapeTimer >= StrongCurrentEscapeTimeout ||
                maximumDistanceReached ||
                currentEscapeStuckTimer >= StrongCurrentEscapeReissueStuckDuration;
        };
        return true;
    }

    private bool ActStrongCurrentEscape(float deltaTime)
    {
        if (currentEscapeObjective == null) { return false; }

        if (currentEscapeTarget == null)
        {
            RemoveCurrentEscapeObjective();
            return false;
        }

        if (currentEscapeObjective.IsCompleted)
        {
            // requiredCondition is the current sensor, so reaching a rolling
            // guide point can never enter this branch on distance alone.
            UpdateStrongCurrentEscapeState(
                out Vector2 current,
                out int triggerCount,
                out float maxAimingSwimSpeed);
            CompleteStrongCurrentEscape($"raw current cleared currentSim={VecText(current)} triggers={triggerCount} currentSpeed={current.Length():0.00} clearRawThreshold={CurrentCompensationExitThreshold:0.00} maxAimingSwimSpeedDiagnostic={maxAimingSwimSpeed:0.00}");
            return true;
        }

        if (currentEscapeObjective.Abandon)
        {
            float escapeDisplacement = GetStrongCurrentEscapeDisplacement();
            string abandonReason = currentEscapeTimer >= StrongCurrentEscapeTimeout
                ? $"timeout={currentEscapeTimer:0.0}"
                : escapeDisplacement >= StrongCurrentEscapeMaxDistance
                    ? $"max-distance={escapeDisplacement:0.0}/{StrongCurrentEscapeMaxDistance:0.0}"
                : $"stuck={currentEscapeStuckTimer:0.0}";
            if (TryReissueStrongCurrentEscape($"vanilla goto abandoned {abandonReason}"))
            {
                return true;
            }
            Vector2 sampledCurrent = SampleLevelCurrent(character, out int triggerCount);
            if (sampledCurrent.LengthSquared() <= CurrentCompensationExitThreshold * CurrentCompensationExitThreshold)
            {
                sampledCurrent = currentEscapeLastCurrent;
            }
            TriggerStrongCurrentAbort(sampledCurrent, triggerCount, GetMaxAimingSwimSpeed(), "current-escape", $"vanilla goto escape abandoned after reissues {abandonReason}");
            return true;
        }

        return true;
    }

    private void AdvanceStrongCurrentEscapeGuideIfNeeded(Vector2 current, int triggerCount)
    {
        if (currentEscapeTarget == null || character == null) { return; }

        float guideDistance = Vector2.Distance(
            character.WorldPosition,
            currentEscapeTarget.WorldPosition);
        if (guideDistance > StrongCurrentEscapeGuideRefreshDistance) { return; }

        // During the short clear hysteresis dwell the live sample may already be
        // near zero. Keep the last meaningful current for steering until the
        // sensor actually releases the escape state.
        Vector2 steeringCurrent = current;
        if (steeringCurrent.LengthSquared() <=
            CurrentCompensationExitThreshold * CurrentCompensationExitThreshold)
        {
            steeringCurrent = currentEscapeLastCurrent;
        }

        Vector2 previousGuide = currentEscapeTarget.WorldPosition;
        Vector2 nextGuide = GetStrongCurrentEscapePosition(
            steeringCurrent,
            out string directionInfo);
        if (Vector2.DistanceSquared(previousGuide, nextGuide) <= 1f)
        {
            // Once a guide is clamped to the outer boundary, refreshing can
            // produce the same point every frame. Keep the existing objective
            // and avoid resetting progress/logging an unchanged destination.
            return;
        }
        currentEscapeTarget.SetWorldPosition(nextGuide);
        currentEscapeBestDistSq = Vector2.DistanceSquared(
            character.WorldPosition,
            nextGuide);
        // Reaching the old guide is positive progress, not a stuck event. Start a
        // fresh no-progress window against the newly advanced look-ahead point.
        currentEscapeStuckTimer = 0f;
        currentEscapeProgressPosition = character.WorldPosition;

        LogStep($"strong current escape guide advanced previous={VecText(previousGuide)} previousRemaining={guideDistance:0.0} next={VecText(nextGuide)} nextDist={Math.Sqrt(currentEscapeBestDistSq):0.0} displacement={GetStrongCurrentEscapeDisplacement():0.0}/{StrongCurrentEscapeMaxDistance:0.0} currentSim={VecText(current)} triggers={triggerCount} direction={directionInfo} completion=current-sensor-only {CharacterStateText()}");
    }

    private bool TryReissueStrongCurrentEscape(string reason)
    {
        if (currentEscapeTimer >= StrongCurrentEscapeTimeout ||
            HasReachedStrongCurrentEscapeMaxDistance() ||
            currentEscapeReissueCount >= StrongCurrentEscapeMaxReissues)
        {
            return false;
        }

        currentEscapeReissueCount++;
        Vector2 current = SampleLevelCurrent(character, out int triggerCount);
        if (current.LengthSquared() <= CurrentCompensationExitThreshold * CurrentCompensationExitThreshold)
        {
            current = currentEscapeLastCurrent;
        }
        else
        {
            currentEscapeLastCurrent = current;
        }

        RemoveCurrentEscapeObjective();
        ClearMiningPerch();

        Vector2 escapePosition = GetStrongCurrentEscapePosition(current, out string escapeDirectionInfo);
        currentEscapeTarget = new WorldPositionTarget(escapePosition);
        currentEscapeStuckTimer = 0f;
        currentEscapeBestDistSq = Vector2.DistanceSquared(character.WorldPosition, escapePosition);
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = Timing.TotalTime;
        currentEscapeProgressPosition = character.WorldPosition;

        if (!TryQueueStrongCurrentEscapeObjective())
        {
            currentEscapeTarget = null;
            return false;
        }

        LogStep($"strong current escape reissued reason={reason} count={currentEscapeReissueCount}/{StrongCurrentEscapeMaxReissues} currentSim={VecText(current)} triggers={triggerCount} origin={VecText(currentEscapeOrigin)} guide={VecText(escapePosition)} guideDist={Math.Sqrt(currentEscapeBestDistSq):0.0} displacement={GetStrongCurrentEscapeDisplacement():0.0}/{StrongCurrentEscapeMaxDistance:0.0} direction={escapeDirectionInfo} totalTimer={currentEscapeTimer:0.0}/{StrongCurrentEscapeTimeout:0.0} completion=raw-current-sensor-only clearRawThreshold={CurrentCompensationExitThreshold:0.00} {CharacterStateText()}");
        return true;
    }

    private bool IsStrongCurrentEscapeClear()
    {
        return UpdateStrongCurrentEscapeState(out _, out _, out _);
    }

    private float GetStrongCurrentEscapeDisplacement()
    {
        return character == null
            ? 0f
            : Vector2.Distance(currentEscapeOrigin, character.WorldPosition);
    }

    private bool HasReachedStrongCurrentEscapeMaxDistance()
    {
        return GetStrongCurrentEscapeDisplacement() >= StrongCurrentEscapeMaxDistance;
    }

    private bool UpdateStrongCurrentEscapeState(out Vector2 current, out int triggerCount, out float maxAimingSwimSpeed)
    {
        current = Vector2.Zero;
        triggerCount = 0;
        maxAimingSwimSpeed = 0f;
        if (character == null)
        {
            return true;
        }

        double now = Timing.TotalTime;
        float elapsed = currentEscapeLastStateTime > 0.0
            ? MathHelper.Clamp((float)(now - currentEscapeLastStateTime), 0f, 0.25f)
            : 0f;
        currentEscapeLastStateTime = now;
        currentEscapeTimer += elapsed;

        if (currentEscapeTarget != null)
        {
            float distSq = Vector2.DistanceSquared(character.WorldPosition, currentEscapeTarget.WorldPosition);
            currentEscapeBestDistSq = Math.Min(currentEscapeBestDistSq, distSq);
        }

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
        maxAimingSwimSpeed = GetMaxAimingSwimSpeed();
        float currentSpeed = current.Length();
        bool currentIsLow = triggerCount <= 0 ||
            currentSpeed <= CurrentCompensationExitThreshold;
        if (!currentIsLow)
        {
            currentEscapeLastCurrent = current;
        }

        // Escape completion deliberately ignores facing and aiming capacity.
        // Those values change as the swimmer turns and previously made the same
        // raw current alternate between "overpowering" and "clear". Only the
        // live trigger/current sensor can release this state.
        if (currentIsLow)
        {
            currentEscapeClearTimer += elapsed;
        }
        else
        {
            currentEscapeClearTimer = 0f;
        }

        return currentEscapeClearTimer >= StrongCurrentEscapeClearDuration;
    }

    private void CompleteStrongCurrentEscape(string reason)
    {
        LogStep($"strong current escape completed reason={reason} progress={strongCurrentEscapeProgress:0.00} origin={VecText(currentEscapeOrigin)} displacement={GetStrongCurrentEscapeDisplacement():0.0}/{StrongCurrentEscapeMaxDistance:0.0} guide={VecText(currentEscapeTarget?.WorldPosition ?? Vector2.Zero)} guideRemaining={Vector2.Distance(currentEscapeTarget?.WorldPosition ?? Vector2.Zero, character?.WorldPosition ?? Vector2.Zero):0.0} {CharacterStateText()}");
        RemoveCurrentEscapeObjective();
        currentEscapeTimer = 0f;
        currentEscapeStuckTimer = 0f;
        currentEscapeBestDistSq = float.MaxValue;
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = 0.0;
        currentEscapeOrigin = Vector2.Zero;
        currentEscapeProgressPosition = Vector2.Zero;
        currentCompensationLatched = false;
        noProgressTimer = 0f;
        detachSampleTimer = 0f;
        ClearMiningPerch();
    }

    private Vector2 GetStrongCurrentEscapePosition(Vector2 current, out string directionInfo)
    {
        bool hasClearanceCorrection = TryGetStrongCurrentInitialClearanceDirection(
            out Vector2 direction,
            out directionInfo);
        if (!hasClearanceCorrection)
        {
            direction = -current;
            if (!TryNormalize(direction, out direction))
            {
                direction = targetOre == null
                    ? Vector2.UnitX
                    : character.WorldPosition - targetOre.WorldPosition;
                if (!TryNormalize(direction, out direction))
                {
                    direction = Vector2.UnitX;
                }
            }
            directionInfo += $" fallback=anti-current dir={VecText(direction)}";
        }

        if (!hasClearanceCorrection && currentEscapeReissueCount > 0)
        {
            Vector2 tangent = new Vector2(-direction.Y, direction.X);
            float side = currentEscapeReissueCount % 2 == 1 ? 1f : -1f;
            Vector2 detour = direction * 0.8f + tangent * side * 0.6f;
            if (TryNormalize(detour, out detour))
            {
                direction = detour;
            }
            directionInfo += $" reissueDetour={currentEscapeReissueCount} dir={VecText(direction)}";
        }
        Vector2 proposed = character.WorldPosition + direction * StrongCurrentEscapeGuideLookAhead;
        Vector2 fromOrigin = proposed - currentEscapeOrigin;
        float proposedDisplacement = fromOrigin.Length();
        if (proposedDisplacement > StrongCurrentEscapeMaxDistance &&
            TryNormalize(fromOrigin, out Vector2 cappedDirection))
        {
            proposed = currentEscapeOrigin + cappedDirection * StrongCurrentEscapeMaxDistance;
            directionInfo += $" originCap=requested{proposedDisplacement:0.0}/max{StrongCurrentEscapeMaxDistance:0.0} origin={VecText(currentEscapeOrigin)}";
        }
        else
        {
            directionInfo += $" originCap=inside{proposedDisplacement:0.0}/max{StrongCurrentEscapeMaxDistance:0.0} origin={VecText(currentEscapeOrigin)}";
        }
        return proposed;
    }

    private bool TryGetStrongCurrentInitialClearanceDirection(
        out Vector2 direction,
        out string info)
    {
        direction = Vector2.Zero;
        if (character == null || !IsValidVector(character.WorldPosition))
        {
            info = "initial-clearance unavailable invalid-character-position";
            return false;
        }

        // Match the helm's InitialClearance principle: probe the surrounding
        // geometry, convert every local clearance shortfall into an away vector,
        // and use the deficit-weighted sum rather than an arbitrary backoff.
        Vector2 weightedAway = Vector2.Zero;
        Vector2 worstAway = Vector2.UnitY;
        float maximumDeficit = 0f;
        int blockedDirections = 0;
        string culprit = "clear";

        foreach (Vector2 probeDirection in TerrainProbeDirections)
        {
            float measured = MeasureStrongCurrentEscapeClearance(
                probeDirection,
                StrongCurrentEscapeRequiredClearance,
                out string hitMetadata);
            float deficit = Math.Max(
                0f,
                StrongCurrentEscapeRequiredClearance - measured);
            if (deficit <= StrongCurrentEscapeClearanceEpsilon) { continue; }

            blockedDirections++;
            Vector2 away = -probeDirection;
            weightedAway += away * deficit;
            if (deficit > maximumDeficit)
            {
                maximumDeficit = deficit;
                worstAway = away;
                culprit = hitMetadata;
            }
        }

        if (maximumDeficit <= StrongCurrentEscapeClearanceEpsilon)
        {
            info = $"initial-clearance clear required={StrongCurrentEscapeRequiredClearance:0.0}";
            return false;
        }

        direction = weightedAway;
        if (!TryNormalize(direction, out direction))
        {
            direction = worstAway;
        }
        info = $"initial-clearance weighted-away blocked={blockedDirections}/{TerrainProbeDirections.Length} maxDeficit={maximumDeficit:0.0} culprit=({culprit}) dir={VecText(direction)}";
        return true;
    }

    private float MeasureStrongCurrentEscapeClearance(
        Vector2 direction,
        float maximumDistance,
        out string hitMetadata)
    {
        hitMetadata = "hit=nil";
        if (!TryNormalize(direction, out direction) || character == null)
        {
            return 0f;
        }

        Vector2 center = character.WorldPosition;
        PhysicsBody collider = character.AnimController?.Collider;
        float leadingExtent = Math.Max(0f, GetPhysicsBodyExtentToward(collider, direction));
        Vector2 tangent = new Vector2(-direction.Y, direction.X);
        float sideExtent = Math.Max(0f, GetPhysicsBodyExtentToward(collider, tangent));
        Vector2 leadingCenter = center + direction * leadingExtent;
        float witnessOffset = sideExtent * 0.75f;
        Vector2[] witnesses = witnessOffset > StrongCurrentEscapeClearanceEpsilon
            ? new[]
            {
                leadingCenter,
                leadingCenter + tangent * witnessOffset,
                leadingCenter - tangent * witnessOffset
            }
            : new[] { leadingCenter };

        float minimumClearance = Math.Max(0f, maximumDistance);
        foreach (Vector2 startWorld in witnesses)
        {
            Vector2 endWorld = startWorld + direction * minimumClearance;
            Body hitBody = Submarine.PickBody(
                ConvertUnits.ToSimUnits(startWorld),
                ConvertUnits.ToSimUnits(endWorld),
                collisionCategory:
                    Physics.CollisionWall |
                    Physics.CollisionRepairableWall |
                    Physics.CollisionLevel,
                ignoreSensors: true,
                customPredicate: fixture =>
                {
                    Body body = fixture?.Body;
                    if (body?.UserData is LevelObject) { return false; }
                    return !TryGetBodyItem(body, out Item item) ||
                        !IsOreItemForCutterRay(item);
                },
                allowInsideFixture: true);
            if (hitBody == null) { continue; }

            Vector2 hitWorld = ConvertUnits.ToDisplayUnits(Submarine.LastPickedPosition);
            float clearance = Vector2.Distance(startWorld, hitWorld);
            if (clearance >= minimumClearance) { continue; }

            minimumClearance = clearance;
            hitMetadata = $"hit={hitBody.UserData?.ToString() ?? "nil"} clearance={clearance:0.0}";
        }
        return minimumClearance;
    }

    private float GetTargetMiningProgress()
    {
        if (targetOre == null || targetOre.Removed) { return 0f; }

        var lr = targetOre.GetComponent<LevelResource>();
        if (lr != null) { return lr.DeattachTimer; }

        var holdable = targetOre.GetComponent<Holdable>();
        if (holdable != null && !holdable.IsAttached)
        {
            return Math.Max(lastDeattachTimer, 999f);
        }
        return lastDeattachTimer;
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
            character.Speak(message, chatType, 0f, "ai_mineore".ToIdentifier(), 0f);
        }
        catch (Exception ex)
        {
            LogFail($"failed to speak report message={message} error={ex.Message}");
        }
    }

    private void CheckOxygenReserveWarning(float deltaTime)
    {
        if (character?.Inventory == null) { return; }

        oxygenReserveCheckTimer -= deltaTime;
        if (oxygenReserveCheckTimer > 0f) { return; }
        oxygenReserveCheckTimer = OxygenReserveCheckInterval;

        CountSpareOxygenSources(out int totalSpare, out int goodSpare, out int lowSpare);
        if (goodSpare > 0)
        {
            noGoodOxygenReserveReported = false;
            return;
        }

        if (noGoodOxygenReserveReported) { return; }

        noGoodOxygenReserveReported = true;
        SpeakReport(NoGoodOxygenReserveReport);
        LogStep($"oxygen reserve warning goodSpare={goodSpare} lowSpare={lowSpare} totalSpare={totalSpare} threshold={GoodSpareOxygenThreshold:0.0} {CharacterStateText()}");
    }

    private void CountSpareOxygenSources(out int totalSpare, out int goodSpare, out int lowSpare)
    {
        totalSpare = 0;
        goodSpare = 0;
        lowSpare = 0;
        if (character?.Inventory == null) { return; }

        var excludedInventories = new HashSet<ItemInventory>();
        AddEquippedItemInventory(excludedInventories, InvSlotType.OuterClothes);
        AddEquippedItemInventory(excludedInventories, InvSlotType.Head);

        foreach (Item item in character.Inventory.AllItems.ToList())
        {
            if (item == null || item.Removed || !item.HasTag(PlasmaCutterTag)) { continue; }
            AddOwnInventory(excludedInventories, item);
        }

        var seenInventories = new HashSet<ItemInventory>();
        var seenItems = new HashSet<Item>();
        CountSpareOxygenSourcesInItems(character.Inventory.AllItems.ToList(), excludedInventories, seenInventories, seenItems, ref totalSpare, ref goodSpare, ref lowSpare, depth: 0);
    }

    private void AddEquippedItemInventory(HashSet<ItemInventory> excludedInventories, InvSlotType slot)
    {
        Item equippedItem = character?.Inventory?.GetItemInLimbSlot(slot);
        AddOwnInventory(excludedInventories, equippedItem);
    }

    private static void AddOwnInventory(HashSet<ItemInventory> excludedInventories, Item item)
    {
        ItemInventory inventory = item?.OwnInventory;
        if (inventory != null)
        {
            excludedInventories.Add(inventory);
        }
    }

    private static void CountSpareOxygenSourcesInItems(
        IEnumerable<Item> items,
        HashSet<ItemInventory> excludedInventories,
        HashSet<ItemInventory> seenInventories,
        HashSet<Item> seenItems,
        ref int totalSpare,
        ref int goodSpare,
        ref int lowSpare,
        int depth)
    {
        if (items == null || depth > 8) { return; }

        foreach (Item item in items.ToList())
        {
            if (item == null || item.Removed || !seenItems.Add(item)) { continue; }

            bool inExcludedInventory = item.ParentInventory != null && excludedInventories.Contains(item.ParentInventory);
            if (!inExcludedInventory && IsOxygenSource(item))
            {
                totalSpare++;
                if (GetConditionPercent(item) >= GoodSpareOxygenThreshold)
                {
                    goodSpare++;
                }
                else
                {
                    lowSpare++;
                }
            }

            CountSpareOxygenSourcesInInventory(item.OwnInventory, excludedInventories, seenInventories, seenItems, ref totalSpare, ref goodSpare, ref lowSpare, depth + 1);
        }
    }

    private static void CountSpareOxygenSourcesInInventory(
        ItemInventory inventory,
        HashSet<ItemInventory> excludedInventories,
        HashSet<ItemInventory> seenInventories,
        HashSet<Item> seenItems,
        ref int totalSpare,
        ref int goodSpare,
        ref int lowSpare,
        int depth)
    {
        if (inventory == null || !seenInventories.Add(inventory)) { return; }

        CountSpareOxygenSourcesInItems(inventory.AllItems.ToList(), excludedInventories, seenInventories, seenItems, ref totalSpare, ref goodSpare, ref lowSpare, depth);
    }

    private bool EnsurePlasmaCutterHasUsableOxygen(Item cutter)
    {
        var cutterContainer = cutter?.GetComponent<ItemContainer>();
        ItemInventory cutterInventory = cutterContainer?.Inventory;
        if (cutterInventory == null)
        {
            LogFail($"plasma cutter has no item container; cannot verify oxygen cutter={ItemText(cutter)} {CharacterStateText()}");
            return true;
        }

        Item currentOxygen = cutterInventory.AllItems.FirstOrDefault(IsOxygenSource);
        float currentOxygenPercent = GetConditionPercent(currentOxygen);
        if (currentOxygen != null && currentOxygenPercent > LowPlasmaCutterOxygenThreshold)
        {
            return true;
        }

        Item replacement = FindBestInventoryOxygenSource(cutterInventory);
        if (replacement == null)
        {
            SpeakReport(MissingPlasmaCutterOxygenReport);
            LogFail($"plasma cutter oxygen missing replacement current={ItemText(currentOxygen)} currentOxygen={currentOxygenPercent:0.0} cutter={ItemText(cutter)} {CharacterStateText()}");
            Abandon = true;
            return false;
        }

        float replacementOxygenPercent = GetConditionPercent(replacement);
        bool swapped = false;
        string failure = "none";
        for (int slot = 0; slot < cutterInventory.Capacity; slot++)
        {
            try
            {
                if (cutterInventory.TryPutItem(replacement, slot, allowSwapping: true, allowCombine: false, user: character))
                {
                    swapped = true;
                    break;
                }
                failure = $"slot={slot} TryPutItem=false";
            }
            catch (Exception ex)
            {
                failure = $"slot={slot} error={ex.Message}";
            }
        }

        if (!swapped)
        {
            SpeakReport(MissingPlasmaCutterOxygenReport);
            LogFail($"plasma cutter oxygen swap failed replacement={ItemText(replacement)} replacementOxygen={replacementOxygenPercent:0.0} current={ItemText(currentOxygen)} currentOxygen={currentOxygenPercent:0.0} failure={failure} cutter={ItemText(cutter)} {CharacterStateText()}");
            Abandon = true;
            return false;
        }

        LogStep($"plasma cutter oxygen swapped replacement={ItemText(replacement)} replacementOxygen={replacementOxygenPercent:0.0} previous={ItemText(currentOxygen)} previousOxygen={currentOxygenPercent:0.0} cutter={ItemText(cutter)} {CharacterStateText()}");
        return true;
    }

    private Item FindBestInventoryOxygenSource(ItemInventory excludedInventory)
    {
        if (character?.Inventory == null) { return null; }

        return character.Inventory.AllItems
            .Where(item => item != null && !item.Removed)
            .Where(item => item.ParentInventory != excludedInventory)
            .Where(IsOxygenSource)
            .Where(item => GetConditionPercent(item) >= UsablePlasmaCutterOxygenThreshold)
            .OrderByDescending(GetConditionPercent)
            .FirstOrDefault();
    }

    private static bool IsOxygenSource(Item item)
    {
        if (item == null || item.Removed) { return false; }
        if (item.HasTag(IgnoreByAITag)) { return false; }
        string prefabIdentifier = item.Prefab?.Identifier.ToString() ?? string.Empty;
        return item.HasTag(OxygenSourceTag) ||
            item.HasTag(RefillableOxygenSourceTag) ||
            prefabIdentifier == "oxygentank" ||
            prefabIdentifier == "oxygenitetank";
    }

    private static float GetConditionPercent(Item item)
    {
        if (item == null || item.Removed) { return 0f; }
        return item.ConditionPercentage;
    }

    private struct TerrainAlignment
    {
        public bool HasNormal;
        public Vector2 Normal;
        public Vector2 Tangent;
        public Vector2 HitWorld;
        public Vector2 DesiredPosition;
        public Vector2 AimOrigin;
        public Vector2 SteerDirection;
        public float PositionError;
        public float BodyPositionError;
        public float NormalDistance;
        public float NormalError;
        public float TangentOffset;
        public float TangentError;
        public string Info;
    }

    private void BeginPickupSweep(string reason)
    {
        pickupTimer = PickupDuration;
        pickupStartedLogged = false;
        pickupGetItemCompletedCount = 0;
        pickupGetItemAbandonCount = 0;
        RemoveSubObjective(ref pickupOreObjective);
        pickupOreTarget = null;
        LogStep($"{reason}; entering pickup sweep duration={PickupDuration:0.0}s visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)} {CharacterStateText()}");
    }

    private bool HasTemporarilySkippedMiningWork()
    {
        Vector2 clusterOrigin = EnsureMiningSearchOrigin("cooldown check");
        float maxDistSq = LocalOreClusterRadius * LocalOreClusterRadius;
        return miningTargetCooldowns.Keys.Any(item =>
                   IsMineableMiningTarget(item) &&
                   Vector2.DistanceSquared(clusterOrigin, item.WorldPosition) <= maxDistSq) ||
               crystalShardTargetCooldowns.Keys.Any(IsActiveCrystalShard);
    }

    private void TickMiningTargetCooldowns(float deltaTime)
    {
        foreach (Item item in miningTargetCooldowns.Keys.ToList())
        {
            if (!IsMineableMiningTarget(item))
            {
                miningTargetCooldowns.Remove(item);
                continue;
            }
            miningTargetCooldowns[item] -= deltaTime;
            if (miningTargetCooldowns[item] <= 0f)
            {
                miningTargetCooldowns.Remove(item);
                LogStep($"ore retry cooldown expired target={ItemText(item)}");
            }
        }

        foreach (LevelObject levelObject in crystalShardTargetCooldowns.Keys.ToList())
        {
            if (!IsActiveCrystalShard(levelObject))
            {
                crystalShardTargetCooldowns.Remove(levelObject);
                continue;
            }
            crystalShardTargetCooldowns[levelObject] -= deltaTime;
            if (crystalShardTargetCooldowns[levelObject] <= 0f)
            {
                crystalShardTargetCooldowns.Remove(levelObject);
                LogStep($"crystal shard retry cooldown expired target={LevelObjectText(levelObject)}");
            }
        }
    }

    // ---- Target selection ----
    private Item FindOrePreferVisible()
    {
        float maxDistSq = LocalOreClusterRadius * LocalOreClusterRadius;
        Vector2 clusterOrigin = EnsureMiningSearchOrigin("ore scan");
        Vector2 botOrigin = character.WorldPosition;

        Item best = null;
        float bestSq = float.MaxValue;
        float bestClusterSq = float.MaxValue;
        bool bestVisible = false;

        foreach (var i in Item.ItemList)
        {
            if (i == null || i.Removed) { continue; }
            if (!IsMineableOreNode(i)) { continue; }
            if (skippedMiningTargets.Contains(i) || miningTargetCooldowns.ContainsKey(i)) { continue; }

            float clusterDistSq = Vector2.DistanceSquared(clusterOrigin, i.WorldPosition);
            if (clusterDistSq > maxDistSq) { continue; }

            float botDistSq = Vector2.DistanceSquared(botOrigin, i.WorldPosition);
            bool visible = character.CanSeeTarget(i);
            if (botDistSq < bestSq)
            {
                bestSq = botDistSq;
                bestClusterSq = clusterDistSq;
                bestVisible = visible;
                best = i;
            }
        }

        if (best != null)
        {
            LogStep($"selected nearest target={ItemText(best)} visible={bestVisible} dist={Math.Sqrt(bestSq):0.0} clusterDist={Math.Sqrt(bestClusterSq):0.0} clusterOrigin={VecText(clusterOrigin)} clusterRadius={LocalOreClusterRadius:0.0} visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)} {CharacterStateText()}");
        }

        return best;
    }

    private LevelObject FindPriorityCrystalShard()
    {
        float maxDistSq = PriorityCrystalShardScanDistance * PriorityCrystalShardScanDistance;
        Vector2 origin = character.WorldPosition;
        var level = Level.Loaded;
        if (level?.LevelObjectManager == null) { return null; }

        LevelObject best = null;
        float bestSq = float.MaxValue;
        int scanned = 0;
        int active = 0;
        int skipped = 0;
        int noAim = 0;

        foreach (LevelObject levelObject in level.LevelObjectManager.GetAllObjects(origin, PriorityCrystalShardScanDistance))
        {
            scanned++;
            if (!IsActiveCrystalShard(levelObject)) { continue; }
            active++;
            if (skippedCrystalShardTargets.Contains(levelObject) ||
                crystalShardTargetCooldowns.ContainsKey(levelObject))
            {
                skipped++;
                continue;
            }

            if (!TryGetCrystalShardAimPosition(levelObject, out Vector2 aimPosition, out float aimExtent, out _))
            {
                noAim++;
                continue;
            }

            // Long spike trigger bodies can have a center outside the nearby
            // radius while their damageable surface is directly beside the
            // bot. Acquisition must therefore use the surface distance only.
            float surfaceDist = Math.Max(
                0f,
                Vector2.Distance(origin, aimPosition) - aimExtent);
            float dSq = surfaceDist * surfaceDist;
            if (dSq > maxDistSq) { continue; }

            if (dSq < bestSq)
            {
                bestSq = dSq;
                best = levelObject;
            }
        }

        if ((active > 0 || targetCrystalShard != null) && crystalShardScanDebugTimer <= 0f)
        {
            crystalShardScanDebugTimer = CrystalShardScanDebugInterval;
            LogStep($"priority crystal shard scan scanned={scanned} active={active} skipped={skipped} noAim={noAim} selected={LevelObjectText(best)} dist={(best == null ? -1.0 : Math.Sqrt(bestSq)):0.0} radius={PriorityCrystalShardScanDistance:0.0} standOffMax={CrystalShardStandOffMax:0.0} {CharacterStateText()}");
        }

        return best;
    }

    // Keep your Holdable logic: if Holdable exists, it must be attached to be mineable.
    private static bool IsMineableOreNode(Item item)
    {
        if (!IsMiningTargetIdentity(item)) { return false; }
        return IsAttachedWorldMiningTarget(item);
    }

    private static bool IsMineableMiningTarget(Item item)
    {
        return IsMiningTargetIdentity(item) && IsAttachedWorldMiningTarget(item);
    }

    // Identity and selection eligibility are intentionally separate. A mined
    // ore item remains the same target after Holdable.IsAttached turns false,
    // even though it is no longer eligible for a new world-target selection.
    private static bool IsMiningTargetIdentity(Item item)
    {
        if (item == null || item.Removed) { return false; }
        if (IsLithomorphSpawner(item)) { return false; }
        return item.HasTag(OreTag);
    }

    private static bool IsAttachedWorldMiningTarget(Item item)
    {
        if (item.ParentInventory != null) { return false; }

        var holdable = item.GetComponent<Holdable>();
        if (holdable != null)
        {
            if (!holdable.IsAttached) { return false; }
        }

        return true;
    }

    private static bool IsCrystalShard(LevelObject levelObject)
    {
        if (levelObject?.Prefab == null) { return false; }
        string identifier = levelObject.Prefab.Identifier.ToString();
        return identifier.Equals("icecaveshards", StringComparison.OrdinalIgnoreCase) ||
            identifier.Equals("crystalcaveshards1", StringComparison.OrdinalIgnoreCase) ||
            identifier.Equals("crystalcaveshards2", StringComparison.OrdinalIgnoreCase);
    }

    private void TryReportShardClearing(LevelObject levelObject)
    {
        if (shardClearingReported || !IsCrystalShard(levelObject)) { return; }
        shardClearingReported = true;
        if (!AI_NPCs.Plugin.QueueNaturalOrderReport(character, ShardClearingReport, "mine_ore_shard_clearing", ShardClearingContext))
        {
            SpeakReport(ShardClearingReport);
        }
    }

    private static bool IsActiveCrystalShard(LevelObject levelObject)
    {
        if (!IsCrystalShard(levelObject)) { return false; }
        if (levelObject.Prefab == null || !levelObject.Prefab.TakeLevelWallDamage) { return false; }
        // Follow the repair objectives' perfectionist completion semantics:
        // any positive shard health is unfinished until the engine marks the
        // trigger destroyed.
        return levelObject.Health > 0f &&
            (levelObject.Triggers == null || !levelObject.Triggers.Any(trigger => trigger?.IsTriggered == true));
    }

    private bool CanSeeSpatialTarget(ISpatialEntity target)
    {
        if (target == null || character == null) { return false; }
        try
        {
            return character.CanSeeTarget(target);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsLithomorphSpawner(Item item)
    {
        string identifier = item?.Prefab?.Identifier.ToString() ?? string.Empty;
        return identifier.StartsWith("lithomorphspawner", StringComparison.OrdinalIgnoreCase);
    }

    private float GetCutterRange(Item cutter)
    {
        var tool = cutter.GetComponent<RepairTool>();
        if (tool != null) { return tool.Range; }
        return 300f;
    }

    private float GetTargetApproxRadius(Item item)
    {
        if (item == null) { return 0f; }
        var body = item.body ?? item.GetComponent<Holdable>()?.Body;
        if (body != null)
        {
            // PhysicsBody dimensions are simulation units, while cutter range
            // and WorldPosition distances are display/world units. Keeping the
            // units consistent lets reach represent the ore's hittable surface
            // instead of requiring the beam to reach its center.
            float width = Math.Abs(ConvertUnits.ToDisplayUnits(body.Width));
            float height = Math.Abs(ConvertUnits.ToDisplayUnits(body.Height));
            float radius = Math.Abs(ConvertUnits.ToDisplayUnits(body.Radius));
            float r = Math.Max(Math.Max(width, height) * 0.5f, radius);
            return MathHelper.Clamp(r, 0f, 120f);
        }
        return 0f;
    }

    // ---- Backoff ----
    private void TriggerBackoff()
    {
        RemoveSubObjective(ref gotoObjective);
        ResetDirectMiningPoseHysteresis();
        ResetCrystalShardMovementHysteresis();
        backoffTimer = BackoffDuration;
    }

    private void ActBackoff(float deltaTime)
    {
        Vector2 targetPosition;
        if (targetOre != null)
        {
            targetPosition = targetOre.WorldPosition;
        }
        else if (targetCrystalShard != null &&
                 TryGetCrystalShardAimPosition(targetCrystalShard, out Vector2 shardPosition, out _, out _))
        {
            targetPosition = shardPosition;
        }
        else
        {
            return;
        }

        Vector2 away = character.WorldPosition - targetPosition;
        if (away.LengthSquared() < 0.001f) { away = Vector2.UnitX; }
        away.Normalize();

        // Add a small sideways component to avoid hovering "above" the node forever.
        Vector2 side = new Vector2(-away.Y, away.X);
        Vector2 dir = away * 1.0f + side * 0.25f;

        if (dir.LengthSquared() > 0.001f) { dir.Normalize(); }

        // IMPORTANT: Use SteeringManual instead of SetInput. AIObjectives override inputs every frame.
        if (SteerManualWithCurrentCompensation(deltaTime, dir, "backoff")) { return; }

        // Optional: force swim directions when in water to prevent "stuck aim-only" behavior.
        if (character.AnimController.InWater)
        {
            // nothing else needed; SteeringManual handles swimming
        }
    }


    // ---- Opportunistic pickup while mining (never creates movement) ----
    private void TickOpportunisticOrePickup(float deltaTime)
    {
        if (finished || Abandon || pickupTimer > 0f) { return; }

        opportunisticPickupTimer -= deltaTime;
        if (opportunisticPickupTimer > 0f) { return; }

        // Retain the 2 Hz cadence without running a catch-up loop in one frame.
        opportunisticPickupTimer = OpportunisticPickupInterval;

        if (character?.AIController == null || character.Inventory == null) { return; }

        var interactableOre = new List<Item>();
        int interactionErrors = 0;
        foreach (Item ore in Item.ItemList)
        {
            // The active target is deliberately excluded. Act() must observe
            // its attached -> detached transition before inventory stacking can
            // remove or reparent it and obscure successful mining bookkeeping.
            if (ore == targetOre || !IsLooseOrePickupCandidate(ore)) { continue; }

            try
            {
                if (character.CanInteractWith(ore, false))
                {
                    interactableOre.Add(ore);
                }
            }
            catch
            {
                interactionErrors++;
            }
        }

        if (interactableOre.Count <= 0)
        {
            if (interactionErrors > 0)
            {
                opportunisticPickupFailedPassCount++;
                if (opportunisticPickupFailedPassCount <= 3 || opportunisticPickupFailedPassCount % 10 == 0)
                {
                    LogFail($"opportunistic pickup interaction checks failed count={interactionErrors} pass={opportunisticPickupFailedPassCount} {CharacterStateText()}");
                }
            }
            return;
        }

        // Prefer nearby items, but attempt every interactable item in this pass.
        // Taking or stacking an item mutates inventory state, so iterate a
        // snapshot rather than Item.ItemList itself.
        interactableOre.Sort((a, b) =>
            Vector2.DistanceSquared(character.WorldPosition, a.WorldPosition)
                .CompareTo(Vector2.DistanceSquared(character.WorldPosition, b.WorldPosition)));

        int collected = 0;
        int failed = 0;
        var collectedItems = new List<string>();
        string lastFailure = "none";
        foreach (Item ore in interactableOre)
        {
            if (!IsLooseOrePickupCandidate(ore)) { continue; }

            if (TryCollectLooseOreWithoutMovement(ore, out string transferSummary))
            {
                collected++;
                opportunisticPickupCompletedCount++;
                if (collectedItems.Count < 4)
                {
                    collectedItems.Add(transferSummary);
                }
            }
            else
            {
                failed++;
                lastFailure = transferSummary;
            }
        }

        if (collected > 0)
        {
            opportunisticPickupFailedPassCount = 0;
            LogStep($"opportunistic pickup pass collected={collected} total={opportunisticPickupCompletedCount} interactable={interactableOre.Count} failed={failed} items=[{string.Join("; ", collectedItems)}] {CharacterStateText()}");
        }

        if (failed > 0)
        {
            opportunisticPickupFailedPassCount++;
            if (opportunisticPickupFailedPassCount <= 3 || opportunisticPickupFailedPassCount % 10 == 0)
            {
                LogFail($"opportunistic pickup left interactable ore collected={collected} failed={failed} interactionErrors={interactionErrors} pass={opportunisticPickupFailedPassCount} lastFailure={lastFailure} {CharacterStateText()}");
            }
        }
    }

    private bool TryCollectLooseOreWithoutMovement(Item ore, out string summary)
    {
        summary = "invalid loose ore";
        if (character?.AIController == null || character.Inventory == null ||
            !IsLooseOrePickupCandidate(ore))
        {
            return false;
        }

        string oreText = ItemText(ore);
        float distance = Vector2.Distance(character.WorldPosition, ore.WorldPosition);
        string storageBefore = GetPickupStorageSummary(ore);
        string takeError = "none";
        ore.DontCleanUp = true;

        bool success = false;
        try
        {
            success = character.AIController.TakeItem(ore, character.Inventory, equip: false, wear: false);
        }
        catch (Exception ex)
        {
            takeError = ex.Message;
        }

        if (!success && TryPutOreIntoRootStack(ore, out string directRootStackSummary))
        {
            AILootLedger.RecordItem(character, ore, "mined_ore");
            summary = $"root-stack target={oreText} dist={distance:0.0} stack={directRootStackSummary}";
            return true;
        }

        string stowSummary = "none";
        if (!success && TryStowCollectedOreIntoNestedContainers(out stowSummary))
        {
            try
            {
                success = character.AIController.TakeItem(ore, character.Inventory, equip: false, wear: false);
            }
            catch (Exception ex)
            {
                takeError = ex.Message;
            }
        }

        if (!success && TryStorePickupOreDirectlyInNestedContainer(ore, out string directNestedSummary))
        {
            AILootLedger.RecordItem(character, ore, "mined_ore");
            summary = $"nested target={oreText} dist={distance:0.0} stow={directNestedSummary}";
            return true;
        }

        if (!success)
        {
            summary = $"TakeItem=false target={oreText} dist={distance:0.0} takeError={takeError} storage={storageBefore} stow={stowSummary}";
            return false;
        }

        // Use the same ledger category and post-transfer packing as the final
        // pickup sweep, but leave all movement/aiming objectives untouched.
        AILootLedger.RecordItem(character, ore, "mined_ore");
        string postTransfer = "root";
        if (TryPutOreIntoRootStack(ore, out string postPickupRootStackSummary))
        {
            postTransfer = postPickupRootStackSummary;
        }
        if (TryStowCollectedOreIntoNestedContainers(ore, out string postPickupStowSummary))
        {
            postTransfer += $"; {postPickupStowSummary}";
        }

        summary = $"taken target={oreText} dist={distance:0.0} packed={postTransfer}";
        return true;
    }

    // ---- Dedicated pickup sweep after mining is done ----
    private void ActPickupLooseOre()
    {
        int looseCandidates = CountLooseOreCandidates(out string nearestLoose, out int scannedOre, out int parentedOre, out int attachedOre, out int tooFarOre);
        if (looseCandidates <= 0)
        {
            LogPickupSnapshot("no loose ore left; completing");
            CompleteMiningObjective("no loose ore left", reportSuccess: true);
            return;
        }

        Item nearestOre = FindNearestLooseOreCandidate(out string selectedNearestLoose, out scannedOre, out parentedOre, out attachedOre, out tooFarOre);
        if (nearestOre == null)
        {
            RemoveSubObjective(ref pickupOreObjective);
            pickupOreTarget = null;
            return;
        }

        if (!IsLooseOrePickupCandidate(pickupOreTarget))
        {
            RemoveSubObjective(ref pickupOreObjective);
            pickupOreTarget = nearestOre;
            LogStep($"pickup target selected target={ItemText(pickupOreTarget)} candidates={looseCandidates} nearest={selectedNearestLoose} scannedOre={scannedOre} parentedOre={parentedOre} attachedOre={attachedOre} tooFarOre={tooFarOre} {CharacterStateText()}");
        }

        float dist = Vector2.Distance(character.WorldPosition, pickupOreTarget.WorldPosition);
        bool canInteract = false;
        try
        {
            canInteract = character.CanInteractWith(pickupOreTarget, false);
        }
        catch (Exception ex)
        {
            LogFail($"pickup CanInteractWith failed target={ItemText(pickupOreTarget)} error={ex.Message} {CharacterStateText()}");
        }

        if (canInteract)
        {
            pickupOreTarget.DontCleanUp = true;
            bool success = character.AIController.TakeItem(pickupOreTarget, character.Inventory, equip: false, wear: false);
            string storageSummary = GetPickupStorageSummary(pickupOreTarget);
            if (!success && TryPutOreIntoRootStack(pickupOreTarget, out string directRootStackSummary))
            {
                AILootLedger.RecordItem(character, pickupOreTarget, "mined_ore");
                pickupGetItemCompletedCount++;
                LogStep($"pickup stacked ore directly in root inventory count={pickupGetItemCompletedCount} stack={directRootStackSummary} storageBefore={storageSummary} target={ItemText(pickupOreTarget)} dist={dist:0.0} candidates={looseCandidates} {CharacterStateText()}");
                RemoveSubObjective(ref pickupOreObjective);
                pickupOreTarget = null;
                pickupTimer = Math.Max(pickupTimer, PickupDuration);
                return;
            }
            if (!success && TryStowCollectedOreIntoNestedContainers(out string stowSummary))
            {
                LogStep($"pickup freed inventory before retry stow={stowSummary} storageBefore={storageSummary} target={ItemText(pickupOreTarget)} {CharacterStateText()}");
                storageSummary = GetPickupStorageSummary(pickupOreTarget);
                success = character.AIController.TakeItem(pickupOreTarget, character.Inventory, equip: false, wear: false);
            }

            if (!success && TryStorePickupOreDirectlyInNestedContainer(pickupOreTarget, out string directNestedSummary))
            {
                AILootLedger.RecordItem(character, pickupOreTarget, "mined_ore");
                pickupGetItemCompletedCount++;
                LogStep($"pickup stored ore directly in nested container count={pickupGetItemCompletedCount} stow={directNestedSummary} storageBefore={storageSummary} target={ItemText(pickupOreTarget)} dist={dist:0.0} candidates={looseCandidates} {CharacterStateText()}");
                RemoveSubObjective(ref pickupOreObjective);
                pickupOreTarget = null;
                pickupTimer = Math.Max(pickupTimer, PickupDuration);
                return;
            }

            if (success)
            {
                AILootLedger.RecordItem(character, pickupOreTarget, "mined_ore");
                pickupGetItemCompletedCount++;
                if (TryPutOreIntoRootStack(pickupOreTarget, out string postPickupRootStackSummary))
                {
                    LogStep($"pickup stacked collected ore stack={postPickupRootStackSummary} target={ItemText(pickupOreTarget)} {CharacterStateText()}");
                }
                if (TryStowCollectedOreIntoNestedContainers(pickupOreTarget, out string postPickupStowSummary))
                {
                    LogStep($"pickup stowed collected ore stow={postPickupStowSummary} target={ItemText(pickupOreTarget)} {CharacterStateText()}");
                }
                LogStep($"pickup took ore count={pickupGetItemCompletedCount} target={ItemText(pickupOreTarget)} dist={dist:0.0} candidates={looseCandidates} {CharacterStateText()}");
                RemoveSubObjective(ref pickupOreObjective);
                pickupOreTarget = null;
                pickupTimer = Math.Max(pickupTimer, PickupDuration);
                return;
            }

            pickupGetItemAbandonCount++;
            TriggerPickupInventoryFullAbort(pickupOreTarget, $"TakeItem failed after nested stow retry count={pickupGetItemAbandonCount} dist={dist:0.0} candidates={looseCandidates} nearest={nearestLoose} storage={storageSummary}");
            return;
        }

        ISpatialEntity pickupGotoTarget = pickupOreTarget;
        WorldPositionTarget terrainApproachTarget = null;
        string pickupGotoMode = "item";
        string terrainApproachInfo = "none";
        float approachDist = -1f;
        // The active GoTo retains the sampled WorldPositionTarget in its
        // closure. Rescan only when a new approach objective is about to be
        // created, rather than repeating the geometry search every update.
        if (pickupOreObjective == null &&
            TryGetLooseOreOpenWaterApproach(pickupOreTarget, out Vector2 terrainApproach, out terrainApproachInfo))
        {
            terrainApproachTarget = new WorldPositionTarget(terrainApproach);
            pickupGotoTarget = terrainApproachTarget;
            pickupGotoMode = "open-water-approach";
            approachDist = Vector2.Distance(character.WorldPosition, terrainApproach);
        }

        bool added = TryAddSubObjective(ref pickupOreObjective,
            () => new AIObjectiveGoTo(pickupGotoTarget, character, objectiveManager)
            {
                AllowGoingOutside = true,
                AlwaysUseEuclideanDistance = true,
                UsePathingOutside = true,
                UseDistanceRelativeToAimSourcePos = false,
                ExtraDistanceWhileSwimming = 0f,
                ExtraDistanceOutsideSub = 0f
            },
            onCompleted: () =>
            {
                LogStep($"pickup goto completed mode={pickupGotoMode} target={ItemText(pickupOreTarget)} dist={(pickupOreTarget == null ? -1f : Vector2.Distance(character.WorldPosition, pickupOreTarget.WorldPosition)):0.0} approachDist={(terrainApproachTarget == null ? -1f : Vector2.Distance(character.WorldPosition, terrainApproachTarget.WorldPosition)):0.0} {CharacterStateText()}");
                RemoveSubObjective(ref pickupOreObjective);
            },
            onAbandon: () =>
            {
                pickupGetItemAbandonCount++;
                if (pickupGetItemAbandonCount <= 3 || pickupGetItemAbandonCount % 5 == 0)
                {
                    LogFail($"pickup goto abandoned count={pickupGetItemAbandonCount} mode={pickupGotoMode} target={ItemText(pickupOreTarget)} candidates={looseCandidates} nearest={nearestLoose} scannedOre={scannedOre} parentedOre={parentedOre} attachedOre={attachedOre} tooFarOre={tooFarOre} {CharacterStateText()}");
                }
                RemoveSubObjective(ref pickupOreObjective);
                pickupOreTarget = null;
            });

        if (added)
        {
            // A sampled point is already the closest torso-safe position we
            // found near the ore. Reach it more precisely than a direct item
            // target so the interaction range is not consumed by GoTo slack.
            pickupOreObjective.CloseEnough = terrainApproachTarget == null
                ? PickupGoToCloseEnough
                : PickupOpenWaterGoToCloseEnough;
            pickupOreObjective.requiredCondition = () =>
            {
                if (!IsLooseOrePickupCandidate(pickupOreTarget)) { return true; }
                try
                {
                    if (character.CanInteractWith(pickupOreTarget, false)) { return true; }
                }
                catch
                {
                    if (terrainApproachTarget == null)
                    {
                        return Vector2.DistanceSquared(character.WorldPosition, pickupOreTarget.WorldPosition) <= PickupGoToCloseEnough * PickupGoToCloseEnough;
                    }
                }
                if (terrainApproachTarget != null) { return false; }
                return Vector2.DistanceSquared(character.WorldPosition, pickupOreTarget.WorldPosition) <= PickupGoToCloseEnough * PickupGoToCloseEnough;
            };
            LogStep($"pickup goto queued mode={pickupGotoMode} target={ItemText(pickupOreTarget)} dist={dist:0.0} approachDist={approachDist:0.0} approach={(terrainApproachTarget == null ? "nil" : VecText(terrainApproachTarget.WorldPosition))} terrain={terrainApproachInfo} candidates={looseCandidates} nearest={nearestLoose} scannedOre={scannedOre} parentedOre={parentedOre} attachedOre={attachedOre} tooFarOre={tooFarOre} {CharacterStateText()}");
        }
    }

    private void TriggerPickupInventoryFullAbort(Item item, string reason)
    {
        RemoveSubObjective(ref pickupOreObjective);
        pickupOreTarget = null;
        pickupTimer = 0f;
        ClearMiningPerch();
        SpeakReport(PickupInventoryFullReport);
        LogFail($"pickup inventory full abort reason={reason} target={ItemText(item)} {CharacterStateText()}");
        Abandon = true;
    }

    private void CompleteMiningObjective(string reason, bool reportSuccess)
    {
        if (finished) { return; }

        RemoveSubObjective(ref pickupOreObjective);
        RemoveSubObjective(ref gotoObjective);
        RemoveSubObjective(ref getPlasmaCutterObjective);
        RemoveMiningPerchApproachObjective();
        RemoveCurrentEscapeObjective();
        pickupOreTarget = null;
        pickupTimer = 0f;
        ClearTarget();
        ClearMiningPerch();
        finished = true;
        IsCompleted = true;

        if (reportSuccess)
        {
            SpeakReport(CompleteSweepReport);
        }

        DismissMineOreCurrentOrder(reason);
        LogStep($"completed reason={reason} reportSuccess={reportSuccess} {CharacterStateText()}");
    }

    private void DismissMineOreCurrentOrder(string reason)
    {
        if (objectiveManager == null || character == null) { return; }

        try
        {
            Order ownOrder = objectiveManager.GetOrder(this);
            if (ownOrder != null)
            {
                objectiveManager.DismissSelf(ownOrder);
                LogStep($"dismissed mine_ore current order reason={reason} source=objective-manager");
                return;
            }

            if (character.CurrentOrders == null) { return; }
            foreach (Order order in character.CurrentOrders.ToList())
            {
                if (order == null || order.Identifier != Identifier) { continue; }
                objectiveManager.DismissSelf(order);
                LogStep($"dismissed mine_ore current order reason={reason} source=current-orders");
                return;
            }
        }
        catch (Exception ex)
        {
            LogFail($"failed to dismiss mine_ore current order reason={reason} error={ex.Message}");
        }
    }

    private bool TryGetLooseOreOpenWaterApproach(Item item, out Vector2 approachWorld, out string info)
    {
        approachWorld = Vector2.Zero;
        info = "not needed";
        if (item == null || item.Removed || character == null) { return false; }

        bool canSee = false;
        try
        {
            canSee = character.CanSeeTarget(item);
        }
        catch (Exception ex)
        {
            info = $"CanSeeTarget error={ex.Message}";
        }
        // Keep direct item targeting when there is already torso clearance at
        // the item. Otherwise scan outward; a single terrain normal can point
        // deeper into a crevice or choose the wrong side of a narrow opening.
        if (canSee && IsMiningPerchInOpenWater(item.WorldPosition, out string directWaterReason))
        {
            info = $"direct item position is open water reason={directWaterReason}";
            return false;
        }

        Vector2 orePosition = item.WorldPosition;
        Vector2 botPosition = character.WorldPosition;
        Vector2 botDirection = botPosition - orePosition;
        float baseAngle = TryNormalize(botDirection, out botDirection)
            ? (float)Math.Atan2(botDirection.Y, botDirection.X)
            : 0f;

        int tested = 0;
        int terrainRejected = 0;
        string lastRejection = "none";

        // Radius is the primary score: the first ring containing any valid
        // point is the closest open-water ring to the ore. Travel distance from
        // the bot only breaks ties within that ring; AIObjectiveGoTo may route
        // around terrain between the bot and the selected destination.
        for (float radius = PickupOpenWaterScanMinRadius;
             radius <= PickupOpenWaterScanMaxRadius + 0.01f;
             radius += PickupOpenWaterScanRadialStep)
        {
            bool foundOnRing = false;
            Vector2 bestOnRing = Vector2.Zero;
            float bestTravelDistanceSq = float.MaxValue;

            for (int angleIndex = 0; angleIndex < PickupOpenWaterScanAngularSamples; angleIndex++)
            {
                float angle = baseAngle + MathHelper.TwoPi * angleIndex / PickupOpenWaterScanAngularSamples;
                Vector2 direction = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
                Vector2 candidate = orePosition + direction * radius;
                tested++;

                if (!IsMiningPerchInOpenWater(candidate, out string waterReason))
                {
                    terrainRejected++;
                    lastRejection = waterReason;
                    continue;
                }

                // Do not require a clear segment to the ore's center. Detached
                // ore frequently settles partly inside cave terrain while still
                // remaining reachable through the item's interaction radius.
                // CanInteractWith is the authoritative check after arrival.
                float travelDistanceSq = Vector2.DistanceSquared(botPosition, candidate);
                if (!foundOnRing || travelDistanceSq < bestTravelDistanceSq)
                {
                    foundOnRing = true;
                    bestOnRing = candidate;
                    bestTravelDistanceSq = travelDistanceSq;
                }
            }

            if (foundOnRing)
            {
                approachWorld = bestOnRing;
                info =
                    $"closest open-water ring radius={radius:0.0} approach={VecText(approachWorld)} " +
                    $"travel={Math.Sqrt(bestTravelDistanceSq):0.0} canSee={canSee} tested={tested} " +
                    $"terrainRejected={terrainRejected} interactionCheck=runtime";
                return true;
            }
        }

        // Preserve direct-item pathing as a last resort. This is preferable to
        // inventing a destination known to be inside terrain or a hull.
        info =
            $"no valid open-water pickup approach canSee={canSee} tested={tested} " +
            $"terrainRejected={terrainRejected} last={lastRejection}";
        return false;
    }

    private bool TryStowCollectedOreIntoNestedContainers(out string summary)
    {
        summary = "no character inventory";
        if (character?.Inventory == null) { return false; }

        var topLevelOre = character.Inventory.AllItems
            .Where(IsTopLevelCollectedOre)
            .OrderBy(i => i == pickupOreTarget ? 0 : 1)
            .ToList();

        int moved = 0;
        var movedItems = new List<string>();
        string lastFailure = "none";

        foreach (Item ore in topLevelOre)
        {
            if (TryPutOreIntoRootStack(ore, out string itemSummary) ||
                TryStowCollectedOreIntoNestedContainers(ore, out itemSummary))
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

        summary = $"topLevelOre={topLevelOre.Count} moved={moved} movedItems=[{string.Join("; ", movedItems)}] lastFailure={lastFailure}";
        return moved > 0;
    }

    private bool TryStowCollectedOreIntoNestedContainers(Item ore, out string summary)
    {
        summary = "invalid ore";
        if (!IsTopLevelCollectedOre(ore)) { return false; }
        return TryPutOreIntoNestedContainer(ore, out summary);
    }

    private bool TryStorePickupOreDirectlyInNestedContainer(Item ore, out string summary)
    {
        summary = "invalid loose ore";
        if (!IsLooseOrePickupCandidate(ore)) { return false; }
        return TryPutOreIntoNestedContainer(ore, out summary);
    }

    private bool TryPutOreIntoRootStack(Item ore, out string summary)
    {
        summary = "invalid ore";
        if (character?.Inventory == null || ore == null || ore.Removed || !ore.HasTag(OreTag) || ore.Prefab == null) { return false; }

        string orePrefabId = ore.Prefab.Identifier.Value;
        string lastFailure = "none";
        for (int slot = 0; slot < character.Inventory.Capacity; slot++)
        {
            Item slotItem = null;
            try
            {
                slotItem = character.Inventory.GetItemAt(slot);
            }
            catch (Exception ex)
            {
                lastFailure = $"slot={slot} GetItemAt error={ex.Message}";
                continue;
            }

            if (slotItem == null || slotItem == ore || slotItem.Prefab?.Identifier.Value != orePrefabId) { continue; }
            if (character.Inventory.HowManyCanBePut(ore.Prefab, slot, ore.Condition) <= 0) { continue; }

            try
            {
                if (character.Inventory.TryPutItem(ore, slot, allowSwapping: false, allowCombine: true, user: character))
                {
                    summary = $"{ItemText(ore)} -> root slot={slot} stack={ItemText(slotItem)}";
                    return true;
                }
                lastFailure = $"slot={slot} stack={ItemText(slotItem)} TryPutItem=false";
            }
            catch (Exception ex)
            {
                lastFailure = $"slot={slot} stack={ItemText(slotItem)} error={ex.Message}";
            }
        }

        summary = $"{ItemText(ore)} rootStack lastFailure={lastFailure}";
        return false;
    }

    private bool TryPutOreIntoNestedContainer(Item ore, out string summary)
    {
        int checkedContainers = 0;
        int usableContainers = 0;
        string lastFailure = "none";

        foreach ((Item containerItem, ItemInventory inventory) in GetNestedOreStorageInventories(ore))
        {
            checkedContainers++;
            int inventoryCapacity = inventory.HowManyCanBePut(ore.Prefab, ore.Condition);
            if (inventoryCapacity <= 0) { continue; }
            usableContainers++;

            for (int slot = 0; slot < inventory.Capacity; slot++)
            {
                if (inventory.HowManyCanBePut(ore.Prefab, slot, ore.Condition) <= 0) { continue; }

                try
                {
                    if (inventory.TryPutItem(ore, slot, allowSwapping: false, allowCombine: true, user: character))
                    {
                        summary = $"{ItemText(ore)} -> {ItemText(containerItem)} slot={slot} checkedContainers={checkedContainers} usableContainers={usableContainers}";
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

        summary = $"{ItemText(ore)} checkedContainers={checkedContainers} usableContainers={usableContainers} lastFailure={lastFailure}";
        return false;
    }

    private List<(Item containerItem, ItemInventory inventory)> GetNestedOreStorageInventories(Item ore)
    {
        var inventories = new List<(Item containerItem, ItemInventory inventory)>();
        if (character?.Inventory == null || ore == null || ore.Removed) { return inventories; }

        var seen = new HashSet<ItemInventory>();
        foreach (Item item in character.Inventory.AllItems.ToList())
        {
            if (item == null || item.Removed || item == ore) { continue; }
            if (item.ParentInventory == null) { continue; }

            ItemInventory inventory = item.OwnInventory;
            if (inventory == null) { continue; }
            if (!seen.Add(inventory)) { continue; }

            inventories.Add((item, inventory));
        }

        return inventories;
    }

    private bool IsTopLevelCollectedOre(Item item)
    {
        if (item == null || item.Removed) { return false; }
        if (!item.HasTag(OreTag)) { return false; }
        return character?.Inventory != null && item.ParentInventory == character.Inventory;
    }

    private string GetPickupStorageSummary(Item sample)
    {
        if (character?.Inventory == null || sample == null || sample.Removed) { return "storage=nil"; }

        int topLevelOre = character.Inventory.AllItems.Count(IsTopLevelCollectedOre);
        int nestedContainers = 0;
        int nestedCapacity = 0;
        foreach ((Item containerItem, ItemInventory inventory) in GetNestedOreStorageInventories(sample))
        {
            nestedContainers++;
            nestedCapacity += inventory.HowManyCanBePut(sample.Prefab, sample.Condition);
        }

        int directCapacity = character.Inventory.HowManyCanBePut(sample.Prefab, sample.Condition);
        return $"directCapacity={directCapacity} nestedContainers={nestedContainers} nestedCapacity={nestedCapacity} topLevelOre={topLevelOre}";
    }

    private void LogPickupSnapshot(string reason)
    {
        int looseCandidates = CountLooseOreCandidates(out string nearestLoose, out int scannedOre, out int parentedOre, out int attachedOre, out int tooFarOre);
        LogStep($"pickup {reason} timer={pickupTimer:0.0}s candidates={looseCandidates} nearest={nearestLoose} scannedOre={scannedOre} parentedOre={parentedOre} attachedOre={attachedOre} tooFarOre={tooFarOre} visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)} pickupObjective={(pickupOreObjective == null ? "nil" : "active")} completedGets={pickupGetItemCompletedCount} abandonedGets={pickupGetItemAbandonCount} {CharacterStateText()}");
    }

    private int CountMineableTargets(bool visibleOnly, bool includeSkipped = true)
    {
        int count = 0;
        Vector2 clusterOrigin = EnsureMiningSearchOrigin("mineable count");
        float maxDistSq = LocalOreClusterRadius * LocalOreClusterRadius;
        foreach (var item in Item.ItemList)
        {
            if (item == null || item.Removed) { continue; }
            if (!IsMineableMiningTarget(item)) { continue; }
            if (Vector2.DistanceSquared(clusterOrigin, item.WorldPosition) > maxDistSq)
            {
                continue;
            }
            if (!includeSkipped &&
                (skippedMiningTargets.Contains(item) || miningTargetCooldowns.ContainsKey(item)))
            {
                continue;
            }
            if (visibleOnly && (character == null || !character.CanSeeTarget(item))) { continue; }
            count++;
        }
        return count;
    }

    private int CountLooseOreCandidatesOnly()
    {
        string nearestLoose;
        int scannedOre;
        int parentedOre;
        int attachedOre;
        int tooFarOre;
        return CountLooseOreCandidates(out nearestLoose, out scannedOre, out parentedOre, out attachedOre, out tooFarOre);
    }

    private Item FindNearestLooseOreCandidate(out string nearestLoose, out int scannedOre, out int parentedOre, out int attachedOre, out int tooFarOre)
    {
        scannedOre = 0;
        parentedOre = 0;
        attachedOre = 0;
        tooFarOre = 0;
        nearestLoose = "nil";

        Item nearest = null;
        float nearestDistSq = float.MaxValue;
        Vector2 origin = character?.WorldPosition ?? Vector2.Zero;
        float pickupMaxDistanceSq = PickupMaxDistance * PickupMaxDistance;

        foreach (var item in Item.ItemList)
        {
            if (item == null || item.Removed) { continue; }
            if (!item.HasTag(OreTag)) { continue; }
            if (IsLithomorphSpawner(item)) { continue; }

            scannedOre++;

            if (item.ParentInventory != null)
            {
                parentedOre++;
                continue;
            }

            var holdable = item.GetComponent<Holdable>();
            if (holdable != null && holdable.IsAttached)
            {
                attachedOre++;
                continue;
            }

            float distSq = Vector2.DistanceSquared(origin, item.WorldPosition);
            if (distSq > pickupMaxDistanceSq)
            {
                tooFarOre++;
                continue;
            }

            if (distSq < nearestDistSq)
            {
                nearestDistSq = distSq;
                nearest = item;
            }
        }

        if (nearest != null)
        {
            nearestLoose = $"{ItemText(nearest)} dist={Math.Sqrt(nearestDistSq):0.0}";
        }

        return nearest;
    }

    private bool IsLooseOrePickupCandidate(Item item)
    {
        if (item == null || item.Removed) { return false; }
        if (!item.HasTag(OreTag)) { return false; }
        if (IsLithomorphSpawner(item)) { return false; }
        if (item.ParentInventory != null) { return false; }

        var holdable = item.GetComponent<Holdable>();
        if (holdable != null && holdable.IsAttached) { return false; }

        if (character != null)
        {
            float pickupMaxDistanceSq = PickupMaxDistance * PickupMaxDistance;
            if (Vector2.DistanceSquared(character.WorldPosition, item.WorldPosition) > pickupMaxDistanceSq) { return false; }
        }

        return true;
    }

    private int CountLooseOreCandidates(out string nearestLoose, out int scannedOre, out int parentedOre, out int attachedOre, out int tooFarOre)
    {
        scannedOre = 0;
        parentedOre = 0;
        attachedOre = 0;
        tooFarOre = 0;
        nearestLoose = "nil";

        int candidates = 0;
        Item nearest = null;
        float nearestDistSq = float.MaxValue;
        float pickupMaxDistanceSq = PickupMaxDistance * PickupMaxDistance;
        Vector2 origin = character?.WorldPosition ?? Vector2.Zero;

        foreach (var item in Item.ItemList)
        {
            if (item == null || item.Removed) { continue; }
            if (!item.HasTag(OreTag)) { continue; }
            if (IsLithomorphSpawner(item)) { continue; }

            scannedOre++;

            if (item.ParentInventory != null)
            {
                parentedOre++;
                continue;
            }

            var holdable = item.GetComponent<Holdable>();
            if (holdable != null && holdable.IsAttached)
            {
                attachedOre++;
                continue;
            }

            float distSq = Vector2.DistanceSquared(origin, item.WorldPosition);
            if (distSq > pickupMaxDistanceSq)
            {
                tooFarOre++;
                continue;
            }

            candidates++;
            if (distSq < nearestDistSq)
            {
                nearestDistSq = distSq;
                nearest = item;
            }
        }

        if (nearest != null)
        {
            nearestLoose = $"{ItemText(nearest)} dist={Math.Sqrt(nearestDistSq):0.0}";
        }

        return candidates;
    }

    private void LogStep(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC MineOre/C#/STEP] " + message);
    }

    private void LogFail(string message)
    {
        LuaCsLogger.LogMessage("[AI_NPC MineOre/C#/FAIL] " + message);
    }

    private string CharacterStateText()
    {
        string botName = character == null ? "nil" : character.Name.ToString();
        return $"bot={botName} hull={character?.CurrentHull?.ToString() ?? "nil"} sub={character?.Submarine?.ToString() ?? "nil"} pos={VecText(character?.WorldPosition ?? Vector2.Zero)} target={ItemText(targetOre)} shardTarget={LevelObjectText(targetCrystalShard)} pickupTarget={ItemText(pickupOreTarget)} selected={selectedTargetCount} mined={minedTargetCount} livePickup={opportunisticPickupCompletedCount} pickupTimer={pickupTimer:0.0}";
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

    public override void Reset()
    {
        finished = false;
        selectedTargetCount = 0;
        minedTargetCount = 0;
        opportunisticPickupCompletedCount = 0;
        opportunisticPickupFailedPassCount = 0;
        pickupGetItemCompletedCount = 0;
        pickupGetItemAbandonCount = 0;
        pickupStartedLogged = false;
        ClearTarget();
        ClearCrystalShardTarget();
        RemoveSubObjective(ref getPlasmaCutterObjective);
        RemoveSubObjective(ref pickupOreObjective);
        pickupOreTarget = null;
        RemoveCurrentEscapeObjective();
        pickupTimer = 0f;
        opportunisticPickupTimer = 0f;
        terrainDebugTimer = 0f;
        currentCompensationDebugTimer = 0f;
        currentCompensationLatched = false;
        strongCurrentEscapeProgress = 0f;
        currentEscapeTimer = 0f;
        currentEscapeStuckTimer = 0f;
        currentEscapeBestDistSq = float.MaxValue;
        currentEscapeClearTimer = 0f;
        currentEscapeLastStateTime = 0.0;
        currentEscapeOrigin = Vector2.Zero;
        currentEscapeProgressPosition = Vector2.Zero;
        currentEscapeReissueCount = 0;
        currentEscapeLastCurrent = Vector2.Zero;
        suppressCurrentEscapeAbandon = false;
        suppressMiningPerchApproachAbandon = false;
        suppressMiningTargetGotoAbandon = false;
        skippedMiningTargets.Clear();
        skippedCrystalShardTargets.Clear();
        miningTargetCooldowns.Clear();
        crystalShardTargetCooldowns.Clear();
        miningSearchOrigin = Vector2.Zero;
        miningSearchOriginSet = false;
        oxygenReserveCheckTimer = 0f;
        noGoodOxygenReserveReported = false;
        crystalShardDebugTimer = 0f;
        crystalShardScanDebugTimer = 0f;
        crystalShardLastHealth = 0f;
        crystalShardNoProgressTimer = 0f;
        crystalShardNoProgressRetryCount = 0;
        crystalShardBlockedPoseTimer = 0f;
        shardClearingReported = false;
        miningApproachStuckRecoveryCount = 0;
        miningPoseRetryCount = 0;
        miningBlockedPoseTimer = 0f;
        ResetMiningApproachStuckTracker();
    }

    public override void OnAbandon()
    {
        LogFail($"abandoned {CharacterStateText()} visibleMineables={CountMineableTargets(visibleOnly: true)} allMineables={CountMineableTargets(visibleOnly: false)} looseCandidates={CountLooseOreCandidatesOnly()} getCutterObjective={(getPlasmaCutterObjective == null ? "nil" : "active")} gotoObjective={(gotoObjective == null ? "nil" : "active")} pickupObjective={(pickupOreObjective == null ? "nil" : "active")}");
        currentCompensationLatched = false;
        RemoveCurrentEscapeObjective();
        pickupOreTarget = null;
        ClearCrystalShardTarget();
        ClearMiningPerch();
        miningPerchCurrentScan = null;
        miningPerchCurrentScanCompletedTarget = null;
        miningPerchCurrentScanCompletedRepositionStep = int.MinValue;
        miningPerchLiveCurrentSampleTimer = 0f;
        miningPerchLiveStrongCurrentTimer = 0f;
        miningPerchLiveStrongCurrentLatched = false;
        miningPerchLiveCurrentTriggers.Clear();
        ClearMiningCurrentSampleDebugMarkers();
        base.OnAbandon();
        SteeringManager?.Reset();
    }
}
