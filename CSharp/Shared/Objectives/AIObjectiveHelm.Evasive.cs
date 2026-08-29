using Barotrauma;
using AI_NPCs.Shared.Creatures;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Collision;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace AI_NPCs.Shared.AI.Objectives;

public sealed partial class AIObjectiveHelm
{
    public sealed class EvasiveThreatDebugInfo
    {
        public int CharacterId { get; }
        public string Species { get; }
        public Vector2 PositionWorld { get; }
        public Vector2 PredictedPositionWorld { get; }
        public Vector2 Velocity { get; }
        public float SizeScore { get; }
        public float PeakStructuralHit { get; }
        public float StructuralPressurePerSecond { get; }
        public float StructuralThreatScore { get; }
        public bool StructuralProfileAvailable { get; }
        public float DistanceWorld { get; }
        public float EstimatedMaximumSpeed { get; }
        public float ClosingSpeed { get; }
        public float TimeToWeaponRange { get; }
        public int PackId { get; }
        public bool Primary { get; }

        public EvasiveThreatDebugInfo(
            int characterId,
            string species,
            Vector2 positionWorld,
            Vector2 predictedPositionWorld,
            Vector2 velocity,
            float sizeScore,
            float peakStructuralHit,
            float structuralPressurePerSecond,
            float structuralThreatScore,
            bool structuralProfileAvailable,
            float distanceWorld,
            float estimatedMaximumSpeed,
            float closingSpeed,
            float timeToWeaponRange,
            int packId,
            bool primary)
        {
            CharacterId = characterId;
            Species = species ?? "creature";
            PositionWorld = positionWorld;
            PredictedPositionWorld = predictedPositionWorld;
            Velocity = velocity;
            SizeScore = sizeScore;
            PeakStructuralHit = peakStructuralHit;
            StructuralPressurePerSecond = structuralPressurePerSecond;
            StructuralThreatScore = structuralThreatScore;
            StructuralProfileAvailable = structuralProfileAvailable;
            DistanceWorld = distanceWorld;
            EstimatedMaximumSpeed = estimatedMaximumSpeed;
            ClosingSpeed = closingSpeed;
            TimeToWeaponRange = timeToWeaponRange;
            PackId = packId;
            Primary = primary;
        }
    }

    public sealed class EvasiveTurretDebugInfo
    {
        public int TurretId { get; }
        public int Rank { get; }
        public Vector2 CandidateRootWorld { get; }
        public Vector2 PlannedMuzzleWorld { get; }
        public Vector2 ArcDirection { get; }
        public float ManeuverDistanceWorld { get; }
        public float TerrainClearanceWorld { get; }
        public bool TerrainSafe { get; }
        public bool Selected { get; }

        public EvasiveTurretDebugInfo(
            int turretId,
            int rank,
            Vector2 candidateRootWorld,
            Vector2 plannedMuzzleWorld,
            Vector2 arcDirection,
            float maneuverDistanceWorld,
            float terrainClearanceWorld,
            bool terrainSafe,
            bool selected)
        {
            TurretId = turretId;
            Rank = rank;
            CandidateRootWorld = candidateRootWorld;
            PlannedMuzzleWorld = plannedMuzzleWorld;
            ArcDirection = arcDirection;
            ManeuverDistanceWorld = maneuverDistanceWorld;
            TerrainClearanceWorld = terrainClearanceWorld;
            TerrainSafe = terrainSafe;
            Selected = selected;
        }
    }

    public sealed class EvasiveManeuverDebugSnapshot
    {
        public Character Character { get; }
        public int Sequence { get; }
        public string Status { get; }
        public string TacticalMode { get; }
        public Vector2 RootWorld { get; }
        public Vector2 ActualVelocityWorldPerSecond { get; }
        public float DetectionRadiusWorld { get; }
        public float WeaponRangeWorld { get; }
        public int TotalThreatCount { get; }
        public int PackCount { get; }
        public int TurretCount { get; }
        public EvasiveThreatDebugInfo[] Threats { get; }
        public EvasiveTurretDebugInfo[] TurretCandidates { get; }
        public Vector2[] SpawnPointWorld { get; }
        public Vector2[][] TerrainKeepoutPolygonsWorld { get; }
        public Vector2 PackCenterWorld { get; }
        public Vector2 DesiredVelocityWorldPerSecond { get; }
        public Vector2 ImmediateTargetWorld { get; }
        public Vector2 EngagementTargetWorld { get; }
        public Vector2 SelectedTurretWorld { get; }
        public Vector2 SelectedArcDirection { get; }
        public Vector2[] SelectedArcDirections { get; }
        public int SelectedTurretId { get; }
        public int SelectedTurretRank { get; }
        public float SelectedTurretTerrainClearanceWorld { get; }
        public bool CreatureBehind { get; }
        public bool TerrainConstrained { get; }
        public float TerrainClearanceWorld { get; }
        public float TerrainEnvelopeFactor { get; }
        public float TerrainReleaseFactor { get; }
        public int TerrainObstacleCount { get; }
        public int TerrainPermanentCount { get; }
        public int TerrainDestructibleCount { get; }
        public int TerrainStructureCount { get; }
        public float PrimaryDistanceWorld { get; }
        public float TimeToWeaponRange { get; }

        public EvasiveManeuverDebugSnapshot(
            Character character,
            int sequence,
            string status,
            string tacticalMode,
            Vector2 rootWorld,
            Vector2 actualVelocityWorldPerSecond,
            float detectionRadiusWorld,
            float weaponRangeWorld,
            int totalThreatCount,
            int packCount,
            int turretCount,
            EvasiveThreatDebugInfo[] threats,
            EvasiveTurretDebugInfo[] turretCandidates,
            Vector2[] spawnPointWorld,
            Vector2[][] terrainKeepoutPolygonsWorld,
            Vector2 packCenterWorld,
            Vector2 desiredVelocityWorldPerSecond,
            Vector2 immediateTargetWorld,
            Vector2 engagementTargetWorld,
            Vector2 selectedTurretWorld,
            Vector2 selectedArcDirection,
            Vector2[] selectedArcDirections,
            int selectedTurretId,
            int selectedTurretRank,
            float selectedTurretTerrainClearanceWorld,
            bool creatureBehind,
            bool terrainConstrained,
            float terrainClearanceWorld,
            float terrainEnvelopeFactor,
            float terrainReleaseFactor,
            int terrainObstacleCount,
            int terrainPermanentCount,
            int terrainDestructibleCount,
            int terrainStructureCount,
            float primaryDistanceWorld,
            float timeToWeaponRange)
        {
            Character = character;
            Sequence = sequence;
            Status = status ?? "idle";
            TacticalMode = tacticalMode ?? "idle";
            RootWorld = rootWorld;
            ActualVelocityWorldPerSecond = actualVelocityWorldPerSecond;
            DetectionRadiusWorld = detectionRadiusWorld;
            WeaponRangeWorld = weaponRangeWorld;
            TotalThreatCount = totalThreatCount;
            PackCount = packCount;
            TurretCount = turretCount;
            Threats = threats ?? Array.Empty<EvasiveThreatDebugInfo>();
            TurretCandidates = turretCandidates ?? Array.Empty<EvasiveTurretDebugInfo>();
            SpawnPointWorld = spawnPointWorld ?? Array.Empty<Vector2>();
            TerrainKeepoutPolygonsWorld = terrainKeepoutPolygonsWorld ?? Array.Empty<Vector2[]>();
            PackCenterWorld = packCenterWorld;
            DesiredVelocityWorldPerSecond = desiredVelocityWorldPerSecond;
            ImmediateTargetWorld = immediateTargetWorld;
            EngagementTargetWorld = engagementTargetWorld;
            SelectedTurretWorld = selectedTurretWorld;
            SelectedArcDirection = selectedArcDirection;
            SelectedArcDirections = selectedArcDirections ?? Array.Empty<Vector2>();
            SelectedTurretId = selectedTurretId;
            SelectedTurretRank = selectedTurretRank;
            SelectedTurretTerrainClearanceWorld = selectedTurretTerrainClearanceWorld;
            CreatureBehind = creatureBehind;
            TerrainConstrained = terrainConstrained;
            TerrainClearanceWorld = terrainClearanceWorld;
            TerrainEnvelopeFactor = terrainEnvelopeFactor;
            TerrainReleaseFactor = terrainReleaseFactor;
            TerrainObstacleCount = terrainObstacleCount;
            TerrainPermanentCount = terrainPermanentCount;
            TerrainDestructibleCount = terrainDestructibleCount;
            TerrainStructureCount = terrainStructureCount;
            PrimaryDistanceWorld = primaryDistanceWorld;
            TimeToWeaponRange = timeToWeaponRange;
        }
    }

    private sealed class EvasiveCreatureSpeedMemory
    {
        public Vector2 LastPosition;
        public double LastSampleTime;
        public double LastSeenTime;
        public float PeakSpeed;
    }

    private sealed class EvasiveThreatState
    {
        public Character Character;
        public int CharacterId;
        public string Species;
        public Vector2 Position;
        public Vector2 Velocity;
        public Vector2 PredictedPosition;
        public float SizeScore;
        public float PeakStructuralHit;
        public float StructuralPressurePerSecond;
        public float StructuralThreatScore;
        public bool StructuralProfileAvailable;
        public float EnvelopeDistance;
        public float CurrentSpeed;
        public float EstimatedMaximumSpeed;
        // Instantaneous radial closing speed from measured creature and submarine
        // velocities. Positive means the separation is shrinking. This is used by
        // the firing-range controller; ClosingSpeed below remains the conservative
        // max-speed predictor used for threat anticipation.
        public float MeasuredClosingSpeed;
        public float ClosingSpeed;
        public float TimeToWeaponRange;
        public int PackId = -1;
    }

    private sealed class EvasivePackState
    {
        public int PackId;
        public readonly List<EvasiveThreatState> Members = new List<EvasiveThreatState>();
        public Vector2 Center;
        public Vector2 Velocity;
        public float CenterWeight;
        public float TotalStructuralPressure;
        public float MaximumStructuralHit;
        public float MaximumThreatScore;
        public float MaximumSpeed;
    }

    private sealed class EvasiveTurretState
    {
        public Item Item;
        public Turret Turret;
        public int ItemId;
        public float EffectiveRange;
    }

    private sealed class EvasiveTurretCandidate
    {
        public EvasiveTurretState Turret;
        public Vector2 Root;
        public Vector2 ArcDirection;
        public Vector2 Muzzle;
        public float RawManeuverDistance;
        public float SafeScore;
        public float TerrainClearance;
        public bool TerrainSafe;
        public int RawRank;
        public Vector2[] ArcSampleDirections = Array.Empty<Vector2>();
    }

    // Detection diameter is exposed exactly as requested; all internal spatial math
    // uses the corresponding 4,500-world-unit radius.
    public static float EvasiveDetectionDiameterDisplay = 9000f;
    public static float EvasiveWeaponRangeDisplay = 2700f;
    public static float EvasivePreferredWeaponRangeDisplay = 2350f;
    public static float EvasiveMinimumWeaponRangeDisplay = 2050f;
    // v214: two envelopes leave enough room for tactical movement while still
    // providing a meaningful stand-off beyond the physical safety envelope.
    public static float EvasiveTerrainClearanceEnvelopeFactor = 2.0f;
    public static float EvasiveTerrainClearanceReleaseFactor = 2.25f;
    public static float EvasiveThreatRefreshIntervalSeconds = 0.20f;
    public static float EvasiveTacticalRefreshIntervalSeconds = 0.20f;
    public static float EvasiveTurretRefreshIntervalSeconds = 1.0f;
    public static float EvasiveTerrainSnapshotIntervalSeconds = 0.35f;
    public static float EvasiveSpawnPointRefreshIntervalSeconds = 2.0f;
    public static float EvasiveThreatRetentionSeconds = 0.85f;
    public static float EvasivePrimaryThreatHoldSeconds = 0.75f;
    public static float EvasiveTurretHoldSeconds = 1.0f;
    public static float EvasiveCreatureSpeedSafetyFactor = 1.15f;
    public static float EvasiveCreatureSpeedMemorySeconds = 12f;
    public static float EvasiveCreatureSpeedDecayPerSecond = 0.05f;
    public static float EvasivePackJoinDistanceDisplay = 1500f;
    public static float EvasiveSpawnPointAwarenessRadiusDisplay = 18000f;
    public static float EvasiveSpawnPointDangerWeight = 0.35f;
    public static float EvasiveImmediateTargetSeconds = 1.25f;
    public static float EvasiveCandidateTravelSeconds = 2.25f;
    public static float EvasiveMaximumDesiredSpeed = 6.0f;
    // v227 firing-range controller. Outside the 2700-world-unit weapon envelope,
    // measured radial motion is controlled so the creature is allowed to close at a
    // deliberate rate instead of the submarine simply matching its retreat speed.
    // Once inside the envelope, radial velocity is matched until the preferred
    // 2350-world-unit band is crossed; below that band the controller opens range.
    public static float EvasiveRangeAcquisitionTimeSeconds = 4.0f;
    public static float EvasiveRangeAcquisitionMinimumClosingSpeed = 0.50f;
    public static float EvasiveRangeAcquisitionMaximumClosingSpeed = 2.00f;
    public static float EvasiveRangeRecoveryTimeSeconds = 2.0f;
    public static float EvasiveRangeRecoveryMaximumSeparationSpeed = 1.50f;
    public static float EvasiveRangeMaximumApproachSpeed = 2.00f;
    public static float EvasiveTargetVelocityTrackingWeight = 1.5e8f;
    public static float EvasiveThreatBehindDotThreshold = 0.35f;
    public static float EvasiveBackwardPreferenceWeight = 4.0f;
    public static float EvasivePrimaryAwayWeight = 3.0f;
    public static float EvasivePackAwayWeight = 1.5f;
    public static float EvasiveThreatSwitchAdvantage = 0.20f;
    public static float EvasiveTurretArcSwitchAdvantage = 0.15f;
    public static int EvasiveDirectionSampleCount = 16;
    public static int EvasiveTurretArcSampleCount = 24;
    public static int EvasiveMaximumSpawnPointsConsidered = 128;
    // Evasive visualization/reporting uses the existing DebugHelmNavigationOverlay
    // menu switch. Snapshot geometry remains slower than compact console telemetry.
    public static float EvasiveDebugSnapshotIntervalSeconds = 0.50f;
    public static float EvasiveDebugConsoleIntervalSeconds = 0.20f;
    public static int EvasiveDebugMaximumThreats = 32;
    public static int EvasiveDebugMaximumSpawnPoints = 64;
    public static int EvasiveDebugMaximumTurretCandidates = 24;
    public static int EvasiveDebugMaximumTerrainPolygons = 192;

    private static EvasiveManeuverDebugSnapshot currentEvasiveManeuverDebugSnapshot;
    private static int nextEvasiveManeuverDebugSequence;

    private readonly List<EvasiveThreatState> evasiveThreats = new List<EvasiveThreatState>();
    private readonly List<EvasivePackState> evasivePacks = new List<EvasivePackState>();
    private readonly List<EvasiveTurretState> evasiveTurrets = new List<EvasiveTurretState>();
    private readonly List<EvasiveTurretCandidate> evasiveTurretCandidates = new List<EvasiveTurretCandidate>();
    private readonly List<Vector2> evasiveSpawnPointPositions = new List<Vector2>();
    private readonly Dictionary<int, EvasiveCreatureSpeedMemory> evasiveSpeedMemory =
        new Dictionary<int, EvasiveCreatureSpeedMemory>();
    private readonly List<int> evasiveTerrainSegmentQuery = new List<int>();
    private readonly List<Vector2[]> evasiveTerrainDebugPolygonScratch =
        new List<Vector2[]>();
    private readonly HelmMPCObstacleField evasiveTerrainObstacleField = new HelmMPCObstacleField();

    private double nextEvasiveThreatRefresh;
    private double nextEvasiveTacticalRefresh;
    private double nextEvasiveTurretRefresh;
    private double nextEvasiveTerrainRefresh;
    private double nextEvasiveSpawnPointRefresh;
    private double nextEvasiveDebugPublishTime;
    private double nextEvasiveDebugConsoleTime;
    private double evasivePrimarySelectedAt;
    private double evasiveTurretSelectedAt;
    private int evasivePrimaryCharacterId = -1;
    private int evasiveSelectedTurretId = -1;
    private int evasiveSelectedTurretRank = -1;
    private int evasiveTerrainObstacleCount;
    private int evasiveTerrainPermanentCount;
    private int evasiveTerrainStructureCount;
    private int evasiveTerrainDestructibleCount;
    private string evasiveTerrainSnapshotStatus = "unbuilt";
    private EvasiveThreatState evasivePrimaryThreat;
    private EvasivePackState evasivePrimaryPack;
    private EvasiveTurretCandidate evasiveSelectedTurretCandidate;
    public Character AdvanceEvasiveReportThreatCharacter { get; private set; }
    public string AdvanceEvasiveReportThreatSpecies { get; private set; } = "creature";
    public float AdvanceEvasiveReportThreatSizeScore { get; private set; }
    public int AdvanceEvasiveReportThreatClockPosition { get; private set; }
    private Vector2 evasiveDesiredDirection = -Vector2.UnitX;
    private Vector2 evasiveDesiredVelocity;
    private Vector2 evasiveImmediateTargetRoot;
    private Vector2 evasiveEngagementTargetRoot;
    private Vector2 evasivePackCenter;
    private float evasivePackMaximumSpeed;
    private float evasiveMinimumTerrainClearance = float.PositiveInfinity;
    private float evasiveMeasuredClosingSpeed;
    private float evasiveDesiredClosingSpeed;
    private float evasiveCreatureRadialSpeed;
    private float evasiveDesiredOwnRadialSpeed;
    private bool evasiveCreatureBehind;
    private bool evasiveTerrainConstrained;
    private string evasiveRangeControlMode = "idle";
    private string evasiveTacticalMode = "idle";
    private string evasiveStatus = "inactive";
    private int evasiveThreatSnapshotGeneration;

    private static readonly Dictionary<string, MemberInfo> evasiveMemberCache =
        new Dictionary<string, MemberInfo>();
    private static readonly Dictionary<string, MethodInfo> evasiveMethodCache =
        new Dictionary<string, MethodInfo>();

    public static EvasiveManeuverDebugSnapshot GetEvasiveManeuverDebugSnapshot()
    {
        EvasiveManeuverDebugSnapshot snapshot = currentEvasiveManeuverDebugSnapshot;
        if (snapshot?.Character == null || snapshot.Character.Removed || snapshot.Character.IsDead)
        {
            currentEvasiveManeuverDebugSnapshot = null;
            return null;
        }
        return snapshot;
    }

    private static void ClearEvasiveManeuverDebugSnapshot(Character owner)
    {
        if (owner == null || ReferenceEquals(currentEvasiveManeuverDebugSnapshot?.Character, owner))
        {
            currentEvasiveManeuverDebugSnapshot = null;
        }
    }

    private string EvasiveManeuverStatusText => IsEvasiveControlActive ? evasiveStatus : "inactive";
    private HelmMPCObstacleField EvasiveTerrainPlanningObstacleField => evasiveTerrainObstacleField;

    private float EffectiveEvasiveTerrainClearanceEnvelopeFactor()
    {
        return IsFinite(EvasiveTerrainClearanceEnvelopeFactor)
            ? MathHelper.Clamp(EvasiveTerrainClearanceEnvelopeFactor, 1.2f, 6f)
            : 2f;
    }

    private void ResetEvasiveManeuverState()
    {
        evasiveThreats.Clear();
        evasivePacks.Clear();
        evasiveTurrets.Clear();
        evasiveTurretCandidates.Clear();
        evasiveSpawnPointPositions.Clear();
        evasiveSpeedMemory.Clear();
        evasiveTerrainSegmentQuery.Clear();
        evasiveTerrainDebugPolygonScratch.Clear();
        evasivePrimaryThreat = null;
        evasivePrimaryPack = null;
        evasiveSelectedTurretCandidate = null;
        AdvanceEvasiveReportThreatCharacter = null;
        AdvanceEvasiveReportThreatSpecies = "creature";
        AdvanceEvasiveReportThreatSizeScore = 0f;
        AdvanceEvasiveReportThreatClockPosition = 0;
        evasivePrimaryCharacterId = -1;
        evasiveSelectedTurretId = -1;
        evasiveSelectedTurretRank = -1;
        evasivePrimarySelectedAt = 0.0;
        evasiveTurretSelectedAt = 0.0;
        nextEvasiveThreatRefresh = 0.0;
        nextEvasiveTacticalRefresh = 0.0;
        nextEvasiveTurretRefresh = 0.0;
        nextEvasiveTerrainRefresh = 0.0;
        nextEvasiveSpawnPointRefresh = 0.0;
        nextEvasiveDebugPublishTime = 0.0;
        nextEvasiveDebugConsoleTime = 0.0;
        evasiveTerrainObstacleCount = 0;
        evasiveTerrainPermanentCount = 0;
        evasiveTerrainStructureCount = 0;
        evasiveTerrainDestructibleCount = 0;
        evasiveTerrainSnapshotStatus = "unbuilt";
        evasiveDesiredDirection = -Vector2.UnitX;
        evasiveDesiredVelocity = Vector2.Zero;
        evasiveImmediateTargetRoot = Vector2.Zero;
        evasiveEngagementTargetRoot = Vector2.Zero;
        evasivePackCenter = Vector2.Zero;
        evasivePackMaximumSpeed = 0f;
        evasiveMinimumTerrainClearance = float.PositiveInfinity;
        evasiveMeasuredClosingSpeed = 0f;
        evasiveDesiredClosingSpeed = 0f;
        evasiveCreatureRadialSpeed = 0f;
        evasiveDesiredOwnRadialSpeed = 0f;
        evasiveCreatureBehind = false;
        evasiveTerrainConstrained = false;
        evasiveRangeControlMode = "idle";
        evasiveTacticalMode = "idle";
        evasiveStatus = "inactive";
        evasiveThreatSnapshotGeneration = 0;
        ClearEvasiveManeuverDebugSnapshot(character);
    }

    private bool CanAdvanceEvasiveOverridePhase(HelmPhase candidate)
    {
        return candidate == HelmPhase.PlanRoute ||
               candidate == HelmPhase.ValidateRoute ||
               candidate == HelmPhase.Transit ||
               candidate == HelmPhase.DirectApproach;
    }

    private static int EvasiveThreatClockPosition(Vector2 origin, Vector2 target)
    {
        Vector2 offset = target - origin;
        if (!IsFinite(offset.X) || !IsFinite(offset.Y) || offset.LengthSquared() <= 0.000001f)
        {
            return 0;
        }

        // Barotrauma's tactical view uses world-up as 12 o'clock and world-right
        // as 3 o'clock. Round to the nearest of the twelve clock sectors.
        double clockwiseDegrees = Math.Atan2(offset.X, offset.Y) * (180.0 / Math.PI);
        if (clockwiseDegrees < 0.0) { clockwiseDegrees += 360.0; }
        int sector = ((int)Math.Floor((clockwiseDegrees + 15.0) / 30.0)) % 12;
        return sector == 0 ? 12 : sector;
    }

    private void CaptureAdvanceEvasiveReportThreat(Vector2 root)
    {
        EvasiveThreatState threat = evasivePrimaryThreat;
        AdvanceEvasiveReportThreatCharacter = threat?.Character;
        AdvanceEvasiveReportThreatSpecies = string.IsNullOrWhiteSpace(threat?.Species)
            ? "creature"
            : threat.Species;
        AdvanceEvasiveReportThreatSizeScore = threat?.SizeScore ?? 0f;
        AdvanceEvasiveReportThreatClockPosition = threat == null
            ? 0
            : EvasiveThreatClockPosition(root, threat.Position);
    }

    private bool TryBeginAdvanceEvasiveOverride()
    {
        if (!IsAdvanceNavigation || advanceEvasiveOverrideActive ||
            phase == HelmPhase.EvasiveManeuver ||
            !CanAdvanceEvasiveOverridePhase(phase) ||
            !envelopeValid || controlledSubmarine == null || steering == null)
        {
            return false;
        }

        Vector2 root = CurrentRootPosition();
        RefreshEvasiveThreats(root, force: false);
        if (evasivePrimaryThreat == null)
        {
            advanceEvasiveStatus = "monitoring-clear";
            return false;
        }

        advanceEvasiveResumePhase = phase;
        advanceEvasiveOverrideActive = true;
        advanceEvasiveSafeElapsed = 0f;
        advanceEvasiveStatus =
            $"override threat={evasivePrimaryThreat.CharacterId}:{evasivePrimaryThreat.Species} " +
            $"resume={advanceEvasiveResumePhase}";
        CaptureAdvanceEvasiveReportThreat(root);
        InitializeEvasiveManeuverAfterClearance();
        StatusText =
            $"Hostile contact detected; evasive maneuvering is overriding the advance to {pointNavigationTargetLabel}.";
        SetPhase(
            HelmPhase.EvasiveManeuver,
            $"ADVANCE_SUBMARINE evasive override threat={evasivePrimaryThreat?.CharacterId ?? -1} " +
            $"sizeScore={AdvanceEvasiveReportThreatSizeScore:0.##} " +
            $"clock={AdvanceEvasiveReportThreatClockPosition} " +
            $"savedPhase={advanceEvasiveResumePhase}");
        return true;
    }

    private bool AdvanceEvasiveSafeDwellSatisfied(float deltaTime, out float requiredDwell)
    {
        requiredDwell = IsFinite(AdvanceEvasiveSafeResumeSeconds)
            ? MathHelper.Clamp(AdvanceEvasiveSafeResumeSeconds, 0.25f, 10f)
            : 2.0f;
        bool safe =
            evasivePrimaryThreat == null &&
            !mpcDebugShieldEmergency &&
            !mpcDisturbanceShieldAuthority;
        advanceEvasiveSafeElapsed = safe
            ? advanceEvasiveSafeElapsed + Math.Max(0f, deltaTime)
            : 0f;
        return safe && advanceEvasiveSafeElapsed >= requiredDwell;
    }

    private void ResumeAdvanceAfterEvasion()
    {
        HelmPhase savedPhase = advanceEvasiveResumePhase;
        advanceEvasiveOverrideActive = false;
        advanceEvasiveSafeElapsed = 0f;
        pointNavigationArrivalElapsed = 0f;
        ClearEvasiveManeuverDebugSnapshot(character);

        if (!TryResolvePointNavigationTarget(
                forceRefresh: true,
                out Vector2 targetRoot,
                out string targetReason))
        {
            advanceEvasiveStatus = "resume-failed target-unavailable";
            RequestSafeFailure(
                targetReason,
                "navigation_target_unavailable",
                false);
            return;
        }

        navigationResolvedRootSim = targetRoot;
        pointNavigationLastPlannedRoot = targetRoot;
        Vector2 root = CurrentRootPosition();
        if (RouteSegmentClear(
                root,
                targetRoot,
                out string directStatus,
                allowStartContactExit: true))
        {
            pointNavigationNextVisibilityCheckTime = 0.0;
            terrainRouteGenerationJob = null;
            terrainRouteGenerationPlan = null;
            terrainRouteGenerationStatus = "idle";
            advanceEvasiveStatus =
                $"resumed-direct saved={savedPhase} target={pointNavigationTargetLabel}";
            StatusText =
                $"Threats clear; resuming the direct advance to {pointNavigationTargetLabel}.";
            BeginDirectApproach(targetRoot);
            return;
        }

        plannedStagingRoot = targetRoot;
        ResetRoutePlanning(targetRoot, clearRejections: false);
        advanceEvasiveStatus =
            $"resumed-replan saved={savedPhase} direct=blocked {directStatus}";
        StatusText =
            $"Threats clear; recalculating the advance route to {pointNavigationTargetLabel}.";
        SetPhase(
            HelmPhase.PlanRoute,
            $"ADVANCE_SUBMARINE evasive release safe-dwell direct-blocked saved={savedPhase} {directStatus}");
    }

    private void InitializeEvasiveManeuverAfterClearance()
    {
        Vector2 root = CurrentRootPosition();
        evasiveImmediateTargetRoot = root;
        evasiveEngagementTargetRoot = root;
        evasiveDesiredVelocity = Vector2.Zero;
        evasiveDesiredDirection = EvasiveBackwardDirection();
        nextEvasiveThreatRefresh = 0.0;
        nextEvasiveTacticalRefresh = 0.0;
        nextEvasiveTurretRefresh = 0.0;
        nextEvasiveTerrainRefresh = 0.0;
        nextEvasiveSpawnPointRefresh = 0.0;
        RefreshEvasiveTerrainObstacleField(root, force: true);
        RefreshEvasiveSpawnPoints(root, force: true);
        RefreshEvasiveTurrets(force: true);
        RefreshEvasiveThreats(root, force: true);
        UpdateEvasiveTacticalPlan(root, controlledSubmarine?.Velocity ?? Vector2.Zero, force: true);
    }

    private void ActEvasiveManeuver(float deltaTime)
    {
        if (!ValidateActivePairAndHelm()) { return; }

        Vector2 root = CurrentRootPosition();
        Vector2 velocity = controlledSubmarine?.Velocity ?? Vector2.Zero;
        RefreshEvasiveTerrainObstacleField(root, force: false);
        RefreshEvasiveSpawnPoints(root, force: false);
        RefreshEvasiveTurrets(force: false);
        RefreshEvasiveThreats(root, force: false);
        UpdateEvasiveTacticalPlan(root, velocity, force: false);

        UpdateMpcObstacleRepulsion(
            root,
            evasiveImmediateTargetRoot,
            deltaTime,
            finalMode: false);
        ApplyEvasiveRepulsionBias(root);

        ApplyGuidance(
            evasiveImmediateTargetRoot,
            Vector2.Zero,
            finalMode: false,
            allowContactException: false,
            deltaTime,
            avoidanceEndpointRoot: evasiveImmediateTargetRoot,
            repulsionAlreadyUpdated: true);

        if (phase != HelmPhase.EvasiveManeuver)
        {
            return;
        }

        if (IsAdvanceNavigation && advanceEvasiveOverrideActive)
        {
            if (AdvanceEvasiveSafeDwellSatisfied(deltaTime, out float requiredDwell))
            {
                ResumeAdvanceAfterEvasion();
                return;
            }
            advanceEvasiveStatus = evasivePrimaryThreat == null
                ? $"safe-dwell {advanceEvasiveSafeElapsed:0.00}/{requiredDwell:0.00}s " +
                  $"shield={(mpcDisturbanceShieldAuthority ? "armed" : "clear")}"
                : $"override threat={evasivePrimaryThreat.CharacterId}:{evasivePrimaryThreat.Species} " +
                  $"resume={advanceEvasiveResumePhase}";
            StatusText = evasivePrimaryThreat == null
                ? $"Threats clear; holding evasive control for {Math.Max(0f, requiredDwell - advanceEvasiveSafeElapsed):0.0}s before resuming the advance."
                : evasiveSelectedTurretCandidate == null
                    ? "Advancing is temporarily suspended for evasive action; no terrain-safe firing arc is available."
                    : $"Advancing is temporarily suspended for evasive action using turret {evasiveSelectedTurretId}.";
        }
        else
        {
            StatusText = evasivePrimaryThreat == null
                ? "No external hostile creatures detected; holding and scanning."
                : evasiveSelectedTurretCandidate == null
                    ? "Taking evasive action; no terrain-safe firing arc is available."
                    : $"Taking evasive action using turret {evasiveSelectedTurretId}.";
        }
        routeDebugStatus = IsAdvanceNavigation && advanceEvasiveOverrideActive
            ? $"advance-evasive {advanceEvasiveStatus} {evasiveStatus}"
            : evasiveStatus;
        PublishEvasiveManeuverDebugSnapshot();
        LogEvasiveManeuverTelemetryIfDue();
    }

    private int BuildEvasiveMpcTargets(
        Vector2 suppliedTargetRoot,
        Vector2 suppliedTargetVelocity,
        bool finalMode)
    {
        float tolerance = ConvertUnits.ToSimUnits(100f);
        float velocityWeight = IsFinite(EvasiveTargetVelocityTrackingWeight)
            ? MathHelper.Clamp(EvasiveTargetVelocityTrackingWeight, 0f, 1.0e10f)
            : 1.5e8f;
        Vector2 immediate = IsFinite(evasiveImmediateTargetRoot)
            ? evasiveImmediateTargetRoot
            : suppliedTargetRoot;
        Vector2 desiredVelocity = IsFinite(evasiveDesiredVelocity)
            ? evasiveDesiredVelocity
            : Vector2.Zero;

        mpcTargets.Add(new HelmMPCTarget(
            immediate,
            Vector2.Zero,
            tolerance,
            maximumRelativeSpeed: -1f,
            terminal: false,
            alignVelocityToLineOfSight: false,
            trackRouteCorridor: false,
            routeCorridorStart: Vector2.Zero,
            routeCorridorEnd: Vector2.Zero,
            trackTargetVelocity: true,
            targetVelocityTrackingWeight: velocityWeight,
            velocityTrackingReference: desiredVelocity));
        mpcDebugTargetTolerances.Add(tolerance);
        mpcDebugTargetMaximumRelativeSpeeds.Add(-1f);
        mpcDebugTargetTerminal.Add(false);

        Vector2 toImmediate = immediate - CurrentRootPosition();
        Vector2 toEngagement = evasiveEngagementTargetRoot - CurrentRootPosition();
        bool usefulSecondTarget =
            IsFinite(evasiveEngagementTargetRoot) &&
            toEngagement.LengthSquared() > tolerance * tolerance &&
            (toImmediate.LengthSquared() <= RayDistanceEpsilon * RayDistanceEpsilon ||
             Vector2.Dot(
                 NormalizeOrFallback(toImmediate, evasiveDesiredDirection),
                 NormalizeOrFallback(toEngagement, evasiveDesiredDirection)) >= 0.25f);
        if (usefulSecondTarget)
        {
            mpcTargets.Add(new HelmMPCTarget(
                evasiveEngagementTargetRoot,
                Vector2.Zero,
                ConvertUnits.ToSimUnits(180f),
                maximumRelativeSpeed: -1f,
                terminal: false,
                alignVelocityToLineOfSight: false,
                trackRouteCorridor: false,
                routeCorridorStart: Vector2.Zero,
                routeCorridorEnd: Vector2.Zero,
                trackTargetVelocity: true,
                targetVelocityTrackingWeight: velocityWeight * 0.65,
                velocityTrackingReference: desiredVelocity));
            mpcDebugTargetTolerances.Add(ConvertUnits.ToSimUnits(180f));
            mpcDebugTargetMaximumRelativeSpeeds.Add(-1f);
            mpcDebugTargetTerminal.Add(false);
        }

        mpcFinishTerminalSpeed = -1f;
        mpcFinishRemainingRouteDistance = float.PositiveInfinity;
        mpcFinishFirstTargetAllowedSpeed = -1f;
        unchecked
        {
            int signature = 17;
            signature = signature * 31 + (int)HelmPhase.EvasiveManeuver;
            signature = signature * 31 + evasivePrimaryCharacterId;
            signature = signature * 31 + evasiveSelectedTurretId;
            signature = signature * 31 + evasiveSelectedTurretRank;
            signature = signature * 31 + (evasiveCreatureBehind ? 1 : 0);
            signature = signature * 31 + (evasiveTerrainConstrained ? 1 : 0);
            // Threat positions and tactical gates intentionally move under the same
            // signature. Only ownership/mode changes reset CEM warm-start state.
            signature = signature * 31 + mpcTargets.Count;
            return signature;
        }
    }

    private void RefreshEvasiveThreats(Vector2 root, bool force)
    {
        double now = Timing.TotalTime;
        float interval = IsFinite(EvasiveThreatRefreshIntervalSeconds)
            ? MathHelper.Clamp(EvasiveThreatRefreshIntervalSeconds, 0.05f, 1f)
            : 0.20f;
        if (!force && now < nextEvasiveThreatRefresh) { return; }
        nextEvasiveThreatRefresh = now + interval;
        evasiveThreatSnapshotGeneration++;

        List<EvasiveThreatState> previousThreats = evasiveThreats.Count > 0
            ? new List<EvasiveThreatState>(evasiveThreats)
            : null;
        evasiveThreats.Clear();
        float detectionRadius = ConvertUnits.ToSimUnits(
            Math.Max(100f, EvasiveDetectionDiameterDisplay * 0.5f));
        float weaponRange = ConvertUnits.ToSimUnits(
            Math.Max(100f, EvasiveWeaponRangeDisplay));
        Vector2 submarineVelocity = controlledSubmarine?.Velocity ?? Vector2.Zero;
        HashSet<int> seen = new HashSet<int>();

        foreach (Character candidate in Character.CharacterList)
        {
            if (!IsEligibleEvasiveThreat(candidate)) { continue; }
            Vector2 position = ConvertUnits.ToSimUnits(candidate.WorldPosition);
            if (!IsFinite(position)) { continue; }
            float envelopeDistance = EvasiveDistanceFromEnvelope(root, position);
            if (envelopeDistance > detectionRadius) { continue; }

            int id = candidate.ID;
            Vector2 velocity = EvasiveCharacterVelocity(candidate, position, now, id);
            float speed = velocity.Length();
            float sizeScore = EvasiveCharacterSizeScore(candidate);
            bool structuralProfileAvailable = CreatureStructuralThreatAnalyzer.TryGetProfile(
                candidate,
                out CreatureStructuralThreatProfile structuralProfile);
            if (structuralProfileAvailable &&
                structuralProfile.PeakStructuralHit <= 0f &&
                structuralProfile.StructuralPressurePerSecond <= 0f)
            {
                continue;
            }
            float structuralThreatScore = structuralProfileAvailable
                ? EvasiveStructuralThreatScore(structuralProfile)
                : Math.Max(1f, sizeScore);
            seen.Add(id);
            float estimatedMaximumSpeed = UpdateEvasiveMaximumSpeed(
                id,
                position,
                now,
                speed);
            Vector2 toCreature = position - root;
            Vector2 subToCreature = NormalizeOrFallback(toCreature, Vector2.UnitX);
            float currentClosing = Vector2.Dot(submarineVelocity - velocity, subToCreature);
            float conservativeClosing = Math.Max(
                currentClosing,
                estimatedMaximumSpeed + Vector2.Dot(submarineVelocity, subToCreature));
            float timeToRange = envelopeDistance <= weaponRange
                ? 0f
                : conservativeClosing > 0.01f
                    ? (envelopeDistance - weaponRange) / conservativeClosing
                    : float.PositiveInfinity;
            float predictionTime = IsFinite(timeToRange)
                ? MathHelper.Clamp(timeToRange, 0f, 6f)
                : 6f;
            Vector2 creatureTowardSub = NormalizeOrFallback(root - position, -subToCreature);
            Vector2 predictedVelocity = creatureTowardSub * estimatedMaximumSpeed;
            Vector2 predictedPosition = position + predictedVelocity * predictionTime;

            evasiveThreats.Add(new EvasiveThreatState
            {
                Character = candidate,
                CharacterId = id,
                Species = EvasiveCharacterSpecies(candidate),
                Position = position,
                Velocity = velocity,
                PredictedPosition = predictedPosition,
                SizeScore = sizeScore,
                PeakStructuralHit = structuralProfile.PeakStructuralHit,
                StructuralPressurePerSecond = structuralProfile.StructuralPressurePerSecond,
                StructuralThreatScore = structuralThreatScore,
                StructuralProfileAvailable = structuralProfileAvailable,
                EnvelopeDistance = envelopeDistance,
                CurrentSpeed = speed,
                EstimatedMaximumSpeed = estimatedMaximumSpeed,
                MeasuredClosingSpeed = currentClosing,
                ClosingSpeed = conservativeClosing,
                TimeToWeaponRange = timeToRange
            });
        }

        float retention = IsFinite(EvasiveThreatRetentionSeconds)
            ? MathHelper.Clamp(EvasiveThreatRetentionSeconds, 0f, 5f)
            : 0.85f;
        if (previousThreats != null && retention > 0f)
        {
            float hysteresisRadius = detectionRadius * 1.10f;
            foreach (EvasiveThreatState previous in previousThreats)
            {
                if (previous == null || seen.Contains(previous.CharacterId) ||
                    previous.Character == null ||
                    !IsEligibleEvasiveThreat(previous.Character) ||
                    !evasiveSpeedMemory.TryGetValue(
                        previous.CharacterId,
                        out EvasiveCreatureSpeedMemory retainedMemory))
                {
                    continue;
                }
                float age = (float)Math.Max(0.0, now - retainedMemory.LastSeenTime);
                if (age > retention) { continue; }
                Vector2 retainedPosition = previous.Position + previous.Velocity * age;
                float retainedDistance = EvasiveDistanceFromEnvelope(root, retainedPosition);
                if (!IsFinite(retainedPosition) || retainedDistance > hysteresisRadius)
                {
                    continue;
                }
                Vector2 toCreature = retainedPosition - root;
                Vector2 subToCreature = NormalizeOrFallback(toCreature, Vector2.UnitX);
                float currentClosing = Vector2.Dot(
                    submarineVelocity - previous.Velocity,
                    subToCreature);
                float conservativeClosing = Math.Max(
                    currentClosing,
                    previous.EstimatedMaximumSpeed +
                        Vector2.Dot(submarineVelocity, subToCreature));
                float timeToRange = retainedDistance <= weaponRange
                    ? 0f
                    : conservativeClosing > 0.01f
                        ? (retainedDistance - weaponRange) / conservativeClosing
                        : float.PositiveInfinity;
                float predictionTime = IsFinite(timeToRange)
                    ? MathHelper.Clamp(timeToRange, 0f, 6f)
                    : 6f;
                Vector2 creatureTowardSub = NormalizeOrFallback(
                    root - retainedPosition,
                    -subToCreature);
                evasiveThreats.Add(new EvasiveThreatState
                {
                    Character = previous.Character,
                    CharacterId = previous.CharacterId,
                    Species = previous.Species,
                    Position = retainedPosition,
                    Velocity = previous.Velocity,
                    PredictedPosition = retainedPosition +
                        creatureTowardSub * previous.EstimatedMaximumSpeed * predictionTime,
                    SizeScore = previous.SizeScore,
                    PeakStructuralHit = previous.PeakStructuralHit,
                    StructuralPressurePerSecond = previous.StructuralPressurePerSecond,
                    StructuralThreatScore = previous.StructuralThreatScore,
                    StructuralProfileAvailable = previous.StructuralProfileAvailable,
                    EnvelopeDistance = retainedDistance,
                    CurrentSpeed = previous.CurrentSpeed,
                    EstimatedMaximumSpeed = previous.EstimatedMaximumSpeed,
                    MeasuredClosingSpeed = currentClosing,
                    ClosingSpeed = conservativeClosing,
                    TimeToWeaponRange = timeToRange
                });
            }
        }
        float speedMemoryHorizon = IsFinite(EvasiveCreatureSpeedMemorySeconds)
            ? MathHelper.Clamp(EvasiveCreatureSpeedMemorySeconds, retention, 60f)
            : Math.Max(retention, 12f);
        List<int> expired = null;
        foreach (KeyValuePair<int, EvasiveCreatureSpeedMemory> entry in evasiveSpeedMemory)
        {
            if (seen.Contains(entry.Key) ||
                now - entry.Value.LastSeenTime <= speedMemoryHorizon)
            {
                continue;
            }
            expired ??= new List<int>();
            expired.Add(entry.Key);
        }
        if (expired != null)
        {
            foreach (int id in expired) { evasiveSpeedMemory.Remove(id); }
        }

        BuildEvasivePacks();
        SelectEvasivePrimaryThreat(now);
        evasivePackMaximumSpeed = 0f;
        foreach (EvasiveThreatState threat in evasiveThreats)
        {
            evasivePackMaximumSpeed = Math.Max(
                evasivePackMaximumSpeed,
                threat.EstimatedMaximumSpeed);
        }
    }

    private bool IsEligibleEvasiveThreat(Character candidate)
    {
        if (candidate == null || candidate.Removed || candidate.IsDead ||
            ReferenceEquals(candidate, character))
        {
            return false;
        }
        // Any CurrentHull means the creature is inside a submarine, outpost, wreck,
        // beacon, ruin, or another structure. Such contacts are deliberately ignored.
        if (EvasiveReadMember(candidate, "CurrentHull") != null ||
            EvasiveReadMember(candidate, "Submarine") != null)
        {
            return false;
        }
        object candidateAiController = EvasiveReadMember(candidate, "AIController");
        if (EvasiveReadBool(candidate, "IsHuman", false) ||
            EvasiveReadBool(candidate, "IsPet", false) ||
            EvasiveReadBool(candidate, "IsOnPlayerTeam", false) ||
            EvasiveReadMember(candidateAiController, "PetBehavior") != null)
        {
            return false;
        }
        object ownTeam = EvasiveReadMember(character, "TeamID");
        object otherTeam = EvasiveReadMember(candidate, "TeamID");
        if (ownTeam != null && otherTeam != null && ownTeam.Equals(otherTeam))
        {
            return false;
        }
        if (EvasiveInvokeBool(candidate, "IsFriendly", character) ||
            EvasiveInvokeBool(character, "IsFriendly", candidate))
        {
            return false;
        }
        return true;
    }

    private Vector2 EvasiveCharacterVelocity(
        Character candidate,
        Vector2 position,
        double now,
        int id)
    {
        object direct = EvasiveReadMember(candidate, "Velocity");
        if (direct is Vector2 directVelocity && IsFinite(directVelocity))
        {
            return directVelocity;
        }
        object animController = EvasiveReadMember(candidate, "AnimController");
        object collider = EvasiveReadMember(animController, "Collider");
        object linearVelocity = EvasiveReadMember(collider, "LinearVelocity");
        if (linearVelocity is Vector2 bodyVelocity && IsFinite(bodyVelocity))
        {
            return bodyVelocity;
        }
        if (evasiveSpeedMemory.TryGetValue(id, out EvasiveCreatureSpeedMemory memory) &&
            memory.LastSampleTime > 0.0)
        {
            float dt = (float)Math.Max(0.001, now - memory.LastSampleTime);
            Vector2 derived = (position - memory.LastPosition) / dt;
            if (IsFinite(derived)) { return derived; }
        }
        return Vector2.Zero;
    }

    private float UpdateEvasiveMaximumSpeed(
        int id,
        Vector2 position,
        double now,
        float observedSpeed)
    {
        if (!evasiveSpeedMemory.TryGetValue(id, out EvasiveCreatureSpeedMemory memory))
        {
            memory = new EvasiveCreatureSpeedMemory();
            evasiveSpeedMemory.Add(id, memory);
        }
        float elapsed = memory.LastSampleTime > 0.0
            ? (float)Math.Max(0.0, now - memory.LastSampleTime)
            : 0f;
        float decay = IsFinite(EvasiveCreatureSpeedDecayPerSecond)
            ? MathHelper.Clamp(EvasiveCreatureSpeedDecayPerSecond, 0f, 1f)
            : 0.05f;
        if (elapsed > 0f)
        {
            memory.PeakSpeed *= (float)Math.Exp(-decay * elapsed);
        }

        float spikeLimit = Math.Max(12f, memory.PeakSpeed * 2.5f + 2f);
        float acceptedSpeed = observedSpeed <= spikeLimit || memory.PeakSpeed <= 0.01f
            ? MathHelper.Clamp(observedSpeed, 0f, 50f)
            : memory.PeakSpeed;
        memory.PeakSpeed = Math.Max(memory.PeakSpeed, acceptedSpeed);
        memory.LastPosition = position;
        memory.LastSampleTime = now;
        memory.LastSeenTime = now;

        float safetyFactor = IsFinite(EvasiveCreatureSpeedSafetyFactor)
            ? MathHelper.Clamp(EvasiveCreatureSpeedSafetyFactor, 1f, 2f)
            : 1.15f;
        return Math.Max(observedSpeed, memory.PeakSpeed) * safetyFactor;
    }

    private float EvasiveCharacterSizeScore(Character candidate)
    {
        object massValue = EvasiveReadMember(candidate, "Mass");
        if (TryConvertEvasiveFloat(massValue, out float mass) && mass > 0f)
        {
            return mass;
        }
        object animController = EvasiveReadMember(candidate, "AnimController");
        object collider = EvasiveReadMember(animController, "Collider");
        object colliderMass = EvasiveReadMember(collider, "Mass");
        if (TryConvertEvasiveFloat(colliderMass, out mass) && mass > 0f)
        {
            return mass;
        }
        return 1f;
    }

    private static float EvasiveStructuralThreatScore(CreatureStructuralThreatProfile profile)
    {
        float score = profile.ThreeSecondThreat;
        return IsFinite(score) ? MathHelper.Clamp(score, 0f, 10000000f) : 0f;
    }

    private static float EvasivePackThreatScore(EvasivePackState pack)
        => Math.Max(
            pack.MaximumThreatScore,
            pack.MaximumStructuralHit + pack.TotalStructuralPressure * 3f);

    private string EvasiveCharacterSpecies(Character candidate)
    {
        object species = EvasiveReadMember(candidate, "SpeciesName") ??
                         EvasiveReadMember(candidate, "Name");
        string value = species?.ToString();
        return string.IsNullOrWhiteSpace(value) ? candidate.GetType().Name : value;
    }

    private float EvasiveDistanceFromEnvelope(Vector2 root, Vector2 position)
    {
        Vector2 local = position - root;
        Vector2 closest = root + new Vector2(
            MathHelper.Clamp(local.X, envelopeMinimumLocal.X, envelopeMaximumLocal.X),
            MathHelper.Clamp(local.Y, envelopeMinimumLocal.Y, envelopeMaximumLocal.Y));
        return Vector2.Distance(position, closest);
    }

    private void BuildEvasivePacks()
    {
        evasivePacks.Clear();
        float joinDistance = ConvertUnits.ToSimUnits(
            IsFinite(EvasivePackJoinDistanceDisplay)
                ? MathHelper.Clamp(EvasivePackJoinDistanceDisplay, 100f, 10000f)
                : 1500f);
        float joinSquared = joinDistance * joinDistance;
        bool[] assigned = new bool[evasiveThreats.Count];
        int nextPack = 0;
        Queue<int> queue = new Queue<int>();

        for (int start = 0; start < evasiveThreats.Count; start++)
        {
            if (assigned[start]) { continue; }
            EvasivePackState pack = new EvasivePackState { PackId = nextPack++ };
            assigned[start] = true;
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int index = queue.Dequeue();
                EvasiveThreatState member = evasiveThreats[index];
                member.PackId = pack.PackId;
                pack.Members.Add(member);
                float weight = 1f + (float)Math.Sqrt(Math.Max(0f, member.StructuralThreatScore));
                pack.Center += member.Position * weight;
                pack.Velocity += member.Velocity * weight;
                pack.CenterWeight += weight;
                pack.TotalStructuralPressure += member.StructuralPressurePerSecond;
                pack.MaximumStructuralHit = Math.Max(pack.MaximumStructuralHit, member.PeakStructuralHit);
                pack.MaximumThreatScore = Math.Max(pack.MaximumThreatScore, member.StructuralThreatScore);
                pack.MaximumSpeed = Math.Max(pack.MaximumSpeed, member.EstimatedMaximumSpeed);
                for (int other = 0; other < evasiveThreats.Count; other++)
                {
                    if (assigned[other]) { continue; }
                    if (Vector2.DistanceSquared(member.Position, evasiveThreats[other].Position) <= joinSquared)
                    {
                        assigned[other] = true;
                        queue.Enqueue(other);
                    }
                }
            }
            if (pack.CenterWeight > 0f)
            {
                pack.Center /= pack.CenterWeight;
                pack.Velocity /= pack.CenterWeight;
            }
            evasivePacks.Add(pack);
        }
    }

    private void SelectEvasivePrimaryThreat(double now)
    {
        EvasiveThreatState challenger = null;
        foreach (EvasiveThreatState threat in evasiveThreats)
        {
            if (challenger == null || EvasiveThreatOutranks(threat, challenger))
            {
                challenger = threat;
            }
        }
        EvasiveThreatState current = evasiveThreats.FirstOrDefault(
            threat => threat.CharacterId == evasivePrimaryCharacterId);
        if (challenger == null)
        {
            evasivePrimaryThreat = null;
            evasivePrimaryPack = null;
            evasivePrimaryCharacterId = -1;
            return;
        }

        float hold = IsFinite(EvasivePrimaryThreatHoldSeconds)
            ? MathHelper.Clamp(EvasivePrimaryThreatHoldSeconds, 0f, 5f)
            : 0.75f;
        float advantage = IsFinite(EvasiveThreatSwitchAdvantage)
            ? MathHelper.Clamp(EvasiveThreatSwitchAdvantage, 0f, 2f)
            : 0.20f;
        bool keepCurrent = current != null &&
            now - evasivePrimarySelectedAt < hold;
        if (current != null && !keepCurrent && challenger.CharacterId != current.CharacterId)
        {
            keepCurrent = challenger.StructuralThreatScore < current.StructuralThreatScore * (1f + advantage) &&
                          current.TimeToWeaponRange <= challenger.TimeToWeaponRange + 1f;
        }
        evasivePrimaryThreat = keepCurrent ? current : challenger;
        if (evasivePrimaryThreat.CharacterId != evasivePrimaryCharacterId)
        {
            evasivePrimaryCharacterId = evasivePrimaryThreat.CharacterId;
            evasivePrimarySelectedAt = now;
            evasiveSelectedTurretId = -1;
            evasiveSelectedTurretCandidate = null;
        }
        evasivePrimaryPack = evasivePacks.FirstOrDefault(
            pack => pack.PackId == evasivePrimaryThreat.PackId);
        Vector2 aggregatePackCenter = Vector2.Zero;
        float aggregatePackWeight = 0f;
        foreach (EvasiveThreatState threat in evasiveThreats)
        {
            float weight = 1f + (float)Math.Sqrt(Math.Max(0f, threat.StructuralThreatScore));
            aggregatePackCenter += threat.Position * weight;
            aggregatePackWeight += weight;
        }
        evasivePackCenter = aggregatePackWeight > 0f
            ? aggregatePackCenter / aggregatePackWeight
            : evasivePrimaryPack?.Center ?? evasivePrimaryThreat.Position;
    }

    private static bool EvasiveThreatOutranks(
        EvasiveThreatState challenger,
        EvasiveThreatState current)
    {
        if (challenger.StructuralThreatScore > current.StructuralThreatScore + 0.001f) { return true; }
        if (current.StructuralThreatScore > challenger.StructuralThreatScore + 0.001f) { return false; }
        if (challenger.TimeToWeaponRange < current.TimeToWeaponRange - 0.01f) { return true; }
        if (current.TimeToWeaponRange < challenger.TimeToWeaponRange - 0.01f) { return false; }
        if (challenger.EnvelopeDistance < current.EnvelopeDistance - 0.01f) { return true; }
        if (current.EnvelopeDistance < challenger.EnvelopeDistance - 0.01f) { return false; }
        if (challenger.ClosingSpeed > current.ClosingSpeed + 0.001f) { return true; }
        if (current.ClosingSpeed > challenger.ClosingSpeed + 0.001f) { return false; }
        return challenger.SizeScore > current.SizeScore;
    }

    private void RefreshEvasiveSpawnPoints(Vector2 root, bool force)
    {
        double now = Timing.TotalTime;
        float interval = IsFinite(EvasiveSpawnPointRefreshIntervalSeconds)
            ? MathHelper.Clamp(EvasiveSpawnPointRefreshIntervalSeconds, 0.25f, 10f)
            : 2f;
        if (!force && now < nextEvasiveSpawnPointRefresh) { return; }
        nextEvasiveSpawnPointRefresh = now + interval;
        evasiveSpawnPointPositions.Clear();
        float awareness = ConvertUnits.ToSimUnits(
            IsFinite(EvasiveSpawnPointAwarenessRadiusDisplay)
                ? MathHelper.Clamp(EvasiveSpawnPointAwarenessRadiusDisplay, 1000f, 50000f)
                : 18000f);
        float awarenessSquared = awareness * awareness;
        foreach (WayPoint waypoint in WayPoint.WayPointList)
        {
            if (waypoint == null || EvasiveReadBool(waypoint, "Removed", false)) { continue; }
            object spawnType = EvasiveReadMember(waypoint, "SpawnType");
            string spawnText = spawnType?.ToString() ?? string.Empty;
            if (spawnText.IndexOf("Enemy", StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }
            if (EvasiveReadMember(waypoint, "CurrentHull") != null ||
                EvasiveReadMember(waypoint, "Submarine") != null)
            {
                continue;
            }
            Vector2 position = ConvertUnits.ToSimUnits(waypoint.WorldPosition);
            if (!IsFinite(position) || Vector2.DistanceSquared(root, position) > awarenessSquared)
            {
                continue;
            }
            evasiveSpawnPointPositions.Add(position);
        }
        int maximumSpawnPoints = Math.Clamp(
            EvasiveMaximumSpawnPointsConsidered,
            8,
            512);
        if (evasiveSpawnPointPositions.Count > maximumSpawnPoints)
        {
            evasiveSpawnPointPositions.Sort((first, second) =>
                Vector2.DistanceSquared(root, first).CompareTo(
                    Vector2.DistanceSquared(root, second)));
            evasiveSpawnPointPositions.RemoveRange(
                maximumSpawnPoints,
                evasiveSpawnPointPositions.Count - maximumSpawnPoints);
        }
    }

    private void RefreshEvasiveTurrets(bool force)
    {
        double now = Timing.TotalTime;
        float interval = IsFinite(EvasiveTurretRefreshIntervalSeconds)
            ? MathHelper.Clamp(EvasiveTurretRefreshIntervalSeconds, 0.25f, 5f)
            : 1f;
        if (!force && now < nextEvasiveTurretRefresh) { return; }
        nextEvasiveTurretRefresh = now + interval;
        evasiveTurrets.Clear();
        foreach (Item item in Item.ItemList)
        {
            if (item == null || item.Removed || item.Submarine == null ||
                !controlledGroup.Contains(item.Submarine) || item.Condition <= 0f)
            {
                continue;
            }
            Turret turret = item.GetComponent<Turret>();
            if (turret == null) { continue; }
            float aiRange = EvasiveReadFloat(turret, "AIRange", EvasiveWeaponRangeDisplay);
            float effectiveRange = Math.Min(
                Math.Max(100f, EvasiveWeaponRangeDisplay),
                aiRange > 0f ? aiRange : EvasiveWeaponRangeDisplay);
            evasiveTurrets.Add(new EvasiveTurretState
            {
                Item = item,
                Turret = turret,
                ItemId = item.ID,
                EffectiveRange = effectiveRange
            });
        }
        if (!evasiveTurrets.Any(turret => turret.ItemId == evasiveSelectedTurretId))
        {
            evasiveSelectedTurretId = -1;
            evasiveSelectedTurretRank = -1;
            evasiveSelectedTurretCandidate = null;
        }
    }

    private void RefreshEvasiveTerrainObstacleField(Vector2 root, bool force)
    {
        double now = Timing.TotalTime;
        float interval = IsFinite(EvasiveTerrainSnapshotIntervalSeconds)
            ? MathHelper.Clamp(EvasiveTerrainSnapshotIntervalSeconds, 0.10f, 2f)
            : 0.35f;
        if (!force && now < nextEvasiveTerrainRefresh)
        {
            evasiveTerrainObstacleField.SetQueryTimeOffset(
                (float)Math.Max(0.0, now - (nextEvasiveTerrainRefresh - interval)));
            return;
        }
        nextEvasiveTerrainRefresh = now + interval;
        if (!envelopeValid || controlledSubmarine == null)
        {
            evasiveTerrainSnapshotStatus = "unavailable";
            return;
        }

        float factor = EffectiveEvasiveTerrainClearanceEnvelopeFactor();
        Vector2 scaledMinimum = envelopeMinimumLocal * factor;
        Vector2 scaledMaximum = envelopeMaximumLocal * factor;
        float envelopeDiagonal = Vector2.Distance(scaledMinimum, scaledMaximum);
        float hardMargin = ConvertUnits.ToSimUnits(
            IsFinite(MpcObstacleHardMarginDisplay)
                ? MathHelper.Clamp(MpcObstacleHardMarginDisplay, 0f, 2000f)
                : 25f);
        float cellSize = Math.Max(4f, envelopeDiagonal);
        float horizon = 6f;
        evasiveTerrainObstacleField.BeginSnapshot(
            scaledMinimum,
            scaledMaximum,
            hardMargin,
            requestedSoftClearance: 0f,
            requestedPredictionHorizon: horizon,
            requestedCellSize: cellSize);

        float detectionRadius = ConvertUnits.ToSimUnits(
            Math.Max(100f, EvasiveDetectionDiameterDisplay * 0.5f));
        float travelReserve = ConvertUnits.ToSimUnits(2000f) +
            Math.Max(0f, EvasiveMaximumDesiredSpeed) *
            Math.Max(1f, EvasiveCandidateTravelSeconds);
        float interestRadius = Math.Max(
            detectionRadius + envelopeDiagonal,
            ConvertUnits.ToSimUnits(EvasiveWeaponRangeDisplay) + envelopeDiagonal + travelReserve);
        Vector2 interestMinimum = root - new Vector2(interestRadius);
        Vector2 interestMaximum = root + new Vector2(interestRadius);

        evasiveTerrainPermanentCount = 0;
        QueryMpcPermanentTerrainSegments(
            interestMinimum,
            interestMaximum,
            evasiveTerrainSegmentQuery);
        for (int i = 0; i < evasiveTerrainSegmentQuery.Count; i++)
        {
            int segmentIndex = evasiveTerrainSegmentQuery[i];
            int endpointIndex = segmentIndex * 2;
            if (endpointIndex + 1 >= mpcPermanentTerrainSegmentEndpoints.Count) { continue; }
            Vector2 start = mpcPermanentTerrainSegmentEndpoints[endpointIndex];
            Vector2 end = mpcPermanentTerrainSegmentEndpoints[endpointIndex + 1];
            if (!SegmentBoundsIntersect(start, end, interestMinimum, interestMaximum)) { continue; }
            evasiveTerrainObstacleField.AddStaticSegment(
                start,
                end,
                $"evasive-terrain#{segmentIndex}");
            evasiveTerrainPermanentCount++;
        }

        evasiveTerrainDestructibleCount = 0;
        RefreshMpcDestructibleObstacleStatesIfDue();
        foreach (KeyValuePair<DestructibleLevelWall, MpcDestructibleObstacleState> entry in
                 mpcDestructibleObstacleStates)
        {
            DestructibleLevelWall wall = entry.Key;
            MpcDestructibleObstacleState state = entry.Value;
            if (wall == null || wall.Destroyed || state == null ||
                wall.Body?.BodyType == BodyType.Dynamic)
            {
                continue;
            }
            for (int fixtureIndex = 0; fixtureIndex < state.FixtureCount; fixtureIndex++)
            {
                Vector2 minimum = state.Minimums[fixtureIndex];
                Vector2 maximum = state.Maximums[fixtureIndex];
                if (!AabbIntersects(minimum, maximum, interestMinimum, interestMaximum)) { continue; }
                evasiveTerrainObstacleField.AddAabb(
                    minimum,
                    maximum,
                    Vector2.Zero,
                    0f,
                    $"evasive-destructible#{RuntimeHelpers.GetHashCode(wall)}/{fixtureIndex}");
                evasiveTerrainDestructibleCount++;
            }
        }

        evasiveTerrainStructureCount = 0;
        foreach (Submarine obstacleSubmarine in Submarine.Loaded)
        {
            if (obstacleSubmarine == null || controlledGroup.Contains(obstacleSubmarine)) { continue; }
            Body body = obstacleSubmarine.PhysicsBody?.FarseerBody;
            if (body?.FixtureList == null) { continue; }
            Vector2 obstacleVelocity = obstacleSubmarine.Velocity;
            var transform = body.GetTransform();
            foreach (Fixture fixture in body.FixtureList)
            {
                if (fixture == null || fixture.IsSensor) { continue; }
                int childCount = fixture.Shape?.ChildCount ?? 0;
                for (int child = 0; child < childCount; child++)
                {
                    fixture.Shape.ComputeAABB(out AABB box, ref transform, child);
                    if (!ValidAabb(box) ||
                        !AabbIntersects(box.LowerBound, box.UpperBound, interestMinimum, interestMaximum))
                    {
                        continue;
                    }
                    evasiveTerrainObstacleField.AddAabb(
                        box.LowerBound,
                        box.UpperBound,
                        obstacleVelocity,
                        0f,
                        $"evasive-structure#{obstacleSubmarine.ID}/{evasiveTerrainStructureCount}");
                    evasiveTerrainStructureCount++;
                }
            }
        }

        evasiveTerrainObstacleField.EndSnapshot();
        evasiveTerrainObstacleField.SetQueryTimeOffset(0f);
        evasiveTerrainObstacleCount = evasiveTerrainObstacleField.ObstacleCount;
        evasiveTerrainSnapshotStatus =
            $"ready obstacles={evasiveTerrainObstacleCount} permanent={evasiveTerrainPermanentCount} " +
            $"destructible={evasiveTerrainDestructibleCount} structures={evasiveTerrainStructureCount} " +
            $"factor={factor:0.00}";
    }

    private void UpdateEvasiveTacticalPlan(Vector2 root, Vector2 ownVelocity, bool force)
    {
        double now = Timing.TotalTime;
        float interval = IsFinite(EvasiveTacticalRefreshIntervalSeconds)
            ? MathHelper.Clamp(EvasiveTacticalRefreshIntervalSeconds, 0.05f, 1f)
            : 0.20f;
        if (!force && now < nextEvasiveTacticalRefresh) { return; }
        nextEvasiveTacticalRefresh = now + interval;

        if (evasivePrimaryThreat == null)
        {
            evasiveDesiredVelocity = Vector2.Zero;
            evasiveImmediateTargetRoot = root;
            evasiveEngagementTargetRoot = root;
            evasiveDesiredDirection = EvasiveBackwardDirection();
            evasiveCreatureBehind = false;
            evasiveTerrainConstrained = false;
            evasiveMinimumTerrainClearance = float.PositiveInfinity;
            evasiveMeasuredClosingSpeed = 0f;
            evasiveDesiredClosingSpeed = 0f;
            evasiveCreatureRadialSpeed = 0f;
            evasiveDesiredOwnRadialSpeed = 0f;
            evasiveRangeControlMode = "idle";
            evasiveSelectedTurretCandidate = null;
            evasiveSelectedTurretId = -1;
            evasiveSelectedTurretRank = -1;
            evasiveTacticalMode = "hold-scan";
            evasiveStatus =
                $"mode=hold-scan threats=0 turrets={evasiveTurrets.Count} terrain=({evasiveTerrainSnapshotStatus})";
            PublishEvasiveManeuverDebugSnapshot();
            return;
        }

        Vector2 backward = EvasiveBackwardDirection();
        Vector2 awayPrimary = NormalizeOrFallback(
            root - evasivePrimaryThreat.PredictedPosition,
            backward);
        Vector2 awayPack = ComputeEvasivePackAwayDirection(
            root,
            awayPrimary);
        Vector2 toPrimary = NormalizeOrFallback(
            evasivePrimaryThreat.Position - root,
            -awayPrimary);
        float behindThreshold = IsFinite(EvasiveThreatBehindDotThreshold)
            ? MathHelper.Clamp(EvasiveThreatBehindDotThreshold, -1f, 1f)
            : 0.35f;
        evasiveCreatureBehind = Vector2.Dot(toPrimary, backward) >= behindThreshold;

        float maneuverSpeed = EvasiveDesiredManeuverSpeed();
        float candidateDistance = Math.Max(
            ConvertUnits.ToSimUnits(900f),
            maneuverSpeed * Math.Max(1f, EvasiveCandidateTravelSeconds));
        evasiveDesiredDirection = SelectSafestEvasionDirection(
            root,
            backward,
            awayPrimary,
            awayPack,
            candidateDistance,
            out float directionClearance,
            out bool constrained);
        evasiveTerrainConstrained = constrained;
        evasiveMinimumTerrainClearance = directionClearance;

        SelectEvasiveTurretCandidate(
            root,
            evasiveDesiredDirection,
            candidateDistance,
            now);
        if (evasiveSelectedTurretCandidate != null)
        {
            evasiveEngagementTargetRoot = evasiveSelectedTurretCandidate.Root;
            Vector2 toEngagement = evasiveEngagementTargetRoot - root;
            if (toEngagement.LengthSquared() > RayDistanceEpsilon * RayDistanceEpsilon)
            {
                Vector2 engagementDirection = Vector2.Normalize(toEngagement);
                float tacticalBlend = evasiveCreatureBehind ? 0.25f : 0.45f;
                Vector2 blended =
                    evasiveDesiredDirection * (1f - tacticalBlend) +
                    engagementDirection * tacticalBlend;
                if (blended.LengthSquared() > RayDistanceEpsilon * RayDistanceEpsilon)
                {
                    Vector2 candidateDirection = Vector2.Normalize(blended);
                    Vector2 blendedTarget = root + candidateDirection * candidateDistance;
                    if (EvasiveTerrainSegmentSafe(
                            root,
                            blendedTarget,
                            out float blendedClearance,
                            requireReleaseMargin: false))
                    {
                        evasiveDesiredDirection = candidateDirection;
                        evasiveMinimumTerrainClearance = Math.Min(
                            evasiveMinimumTerrainClearance,
                            blendedClearance);
                    }
                }
            }
        }

        // The tactical direction above decides the safest lane and turret side.
        // v227 then owns only the PRIMARY radial component with a measured range
        // controller. This prevents the old "keep backing away at the creature's
        // speed" equilibrium outside 2700 while preserving lateral/pack avoidance.
        Vector2 terrainSafeTacticalDirection = evasiveDesiredDirection;
        evasiveDesiredVelocity = BuildEvasiveRangeControlledVelocity(
            root,
            ownVelocity,
            terrainSafeTacticalDirection,
            maneuverSpeed,
            awayPrimary);

        if (evasiveDesiredVelocity.LengthSquared() > RayDistanceEpsilon * RayDistanceEpsilon)
        {
            evasiveDesiredDirection = Vector2.Normalize(evasiveDesiredVelocity);
        }

        if (evasiveSelectedTurretCandidate == null)
        {
            // Pure evasion has no geometrically meaningful turret engagement root.
            // Keep its second MPC gate consistent with the range-controlled velocity
            // instead of leaving an obsolete away-moving carrot in front of the boat.
            Vector2 engagementDirection = evasiveDesiredVelocity.LengthSquared() >
                                          RayDistanceEpsilon * RayDistanceEpsilon
                ? Vector2.Normalize(evasiveDesiredVelocity)
                : terrainSafeTacticalDirection;
            evasiveEngagementTargetRoot = root + engagementDirection * candidateDistance;
        }

        float immediateSeconds = IsFinite(EvasiveImmediateTargetSeconds)
            ? MathHelper.Clamp(EvasiveImmediateTargetSeconds, 0.25f, 3f)
            : 1.25f;
        evasiveImmediateTargetRoot = root + evasiveDesiredVelocity * immediateSeconds;
        if (!EvasiveTerrainSegmentSafe(
                root,
                evasiveImmediateTargetRoot,
                out float immediateClearance,
                requireReleaseMargin: false))
        {
            // Range acquisition never outranks the two-envelope tactical keepout.
            // Fall back to the already-vetted tactical lane and make the velocity
            // reference agree with the fallback target for this refresh.
            evasiveRangeControlMode += "+terrain-fallback";
            evasiveDesiredDirection = terrainSafeTacticalDirection;
            evasiveDesiredVelocity = terrainSafeTacticalDirection * maneuverSpeed;
            Vector2 fallbackAway = NormalizeOrFallback(
                root - evasivePrimaryThreat.Position,
                awayPrimary);
            evasiveDesiredOwnRadialSpeed =
                Vector2.Dot(evasiveDesiredVelocity, fallbackAway);
            evasiveDesiredClosingSpeed =
                evasiveCreatureRadialSpeed - evasiveDesiredOwnRadialSpeed;
            evasiveImmediateTargetRoot = root + evasiveDesiredDirection *
                Math.Min(candidateDistance, ConvertUnits.ToSimUnits(500f));
            if (evasiveSelectedTurretCandidate == null)
            {
                evasiveEngagementTargetRoot =
                    root + evasiveDesiredDirection * candidateDistance;
            }
            evasiveTerrainConstrained = true;
        }
        else
        {
            evasiveMinimumTerrainClearance = Math.Min(
                evasiveMinimumTerrainClearance,
                immediateClearance);
        }

        evasiveTacticalMode = evasiveSelectedTurretCandidate == null
            ? "pure-evasion"
            : evasiveCreatureBehind
                ? "safe-lane+turret"
                : "reverse+turret";
        evasiveStatus =
            $"mode={evasiveTacticalMode} threats={evasiveThreats.Count} packs={evasivePacks.Count} " +
            $"primary={evasivePrimaryThreat.CharacterId}:{evasivePrimaryThreat.Species} " +
            $"hit={evasivePrimaryThreat.PeakStructuralHit:0.0} " +
            $"pressure={evasivePrimaryThreat.StructuralPressurePerSecond:0.0} " +
            $"danger={evasivePrimaryThreat.StructuralThreatScore:0.0} " +
            $"profile={(evasivePrimaryThreat.StructuralProfileAvailable ? "complete" : "mass-fallback")} " +
            $"mass={evasivePrimaryThreat.SizeScore:0.0} distW={ConvertUnits.ToDisplayUnits(evasivePrimaryThreat.EnvelopeDistance):0} " +
            $"maxSpeed={evasivePrimaryThreat.EstimatedMaximumSpeed:0.00} packMax={evasivePackMaximumSpeed:0.00} " +
            $"closing={evasivePrimaryThreat.ClosingSpeed:0.00} " +
            $"measuredClose={evasiveMeasuredClosingSpeed:0.00} t2700=" +
            $"{(IsFinite(evasivePrimaryThreat.TimeToWeaponRange) ? evasivePrimaryThreat.TimeToWeaponRange.ToString("0.00") : "inf")} " +
            $"rangeCtl={evasiveRangeControlMode} desiredClose={evasiveDesiredClosingSpeed:0.00} " +
            $"creatureRadial={evasiveCreatureRadialSpeed:0.00} ownRadial={evasiveDesiredOwnRadialSpeed:0.00} " +
            $"behind={evasiveCreatureBehind} direction={VecText(evasiveDesiredDirection)} " +
            $"desiredV={VecText(evasiveDesiredVelocity)} turrets={evasiveTurrets.Count} " +
            $"turret={evasiveSelectedTurretId} rank={evasiveSelectedTurretRank} " +
            $"arc={(evasiveSelectedTurretCandidate == null ? "none" : VecText(evasiveSelectedTurretCandidate.ArcDirection))} " +
            $"spawns={evasiveSpawnPointPositions.Count} packCenter={VecText(evasivePackCenter)} " +
            $"terrainClearW={(IsFinite(evasiveMinimumTerrainClearance) ? ConvertUnits.ToDisplayUnits(evasiveMinimumTerrainClearance).ToString("0") : "inf")} " +
            $"terrainConstrained={evasiveTerrainConstrained} terrain=({evasiveTerrainSnapshotStatus})";
        if (DebugLoggingEnabled && !HelmDebugOverlayEnabled)
        {
            LogStep("evasive " + evasiveStatus);
        }
        PublishEvasiveManeuverDebugSnapshot();
    }

    private float EvasiveDesiredManeuverSpeed()
    {
        float maxDesired = IsFinite(EvasiveMaximumDesiredSpeed)
            ? MathHelper.Clamp(EvasiveMaximumDesiredSpeed, 0.25f, 20f)
            : 6f;
        float distance = evasivePrimaryThreat.EnvelopeDistance;
        float minimumRange = ConvertUnits.ToSimUnits(
            Math.Max(100f, EvasiveMinimumWeaponRangeDisplay));
        float preferredRange = ConvertUnits.ToSimUnits(
            Math.Max(EvasiveMinimumWeaponRangeDisplay, EvasivePreferredWeaponRangeDisplay));
        float weaponRange = ConvertUnits.ToSimUnits(
            Math.Max(EvasivePreferredWeaponRangeDisplay, EvasiveWeaponRangeDisplay));
        float creatureSpeed = Math.Max(
            evasivePrimaryThreat.EstimatedMaximumSpeed,
            evasivePackMaximumSpeed);
        if (distance < minimumRange)
        {
            return maxDesired;
        }
        if (distance <= weaponRange)
        {
            float band = Math.Max(RayDistanceEpsilon, weaponRange - preferredRange);
            float proximity = MathHelper.Clamp(
                (weaponRange - distance) / band,
                0f,
                1f);
            return MathHelper.Clamp(
                MathHelper.Lerp(creatureSpeed * 0.75f, creatureSpeed + 0.75f, proximity),
                0.50f,
                maxDesired);
        }

        // Outside firing range this is now only the tangential/safe-lane budget.
        // Primary radial motion is set independently by
        // BuildEvasiveRangeControlledVelocity(), so this value can no longer create
        // a stable same-speed retreat outside 2700.
        return MathHelper.Clamp(creatureSpeed * 0.35f, 0.25f, maxDesired * 0.65f);
    }

    private Vector2 BuildEvasiveRangeControlledVelocity(
        Vector2 root,
        Vector2 ownVelocity,
        Vector2 tacticalDirection,
        float tacticalSpeed,
        Vector2 fallbackAway)
    {
        if (evasivePrimaryThreat == null)
        {
            evasiveRangeControlMode = "idle";
            evasiveMeasuredClosingSpeed = 0f;
            evasiveDesiredClosingSpeed = 0f;
            evasiveCreatureRadialSpeed = 0f;
            evasiveDesiredOwnRadialSpeed = 0f;
            return tacticalDirection * tacticalSpeed;
        }

        float maxDesired = IsFinite(EvasiveMaximumDesiredSpeed)
            ? MathHelper.Clamp(EvasiveMaximumDesiredSpeed, 0.25f, 20f)
            : 6f;
        float minimumRange = ConvertUnits.ToSimUnits(
            Math.Max(100f, EvasiveMinimumWeaponRangeDisplay));
        float preferredRange = ConvertUnits.ToSimUnits(
            Math.Max(EvasiveMinimumWeaponRangeDisplay, EvasivePreferredWeaponRangeDisplay));
        float weaponRange = ConvertUnits.ToSimUnits(
            Math.Max(EvasivePreferredWeaponRangeDisplay, EvasiveWeaponRangeDisplay));
        float distance = evasivePrimaryThreat.EnvelopeDistance;

        // Positive radial speed points away from the primary creature. Separation
        // rate is ownRadial - creatureRadial; measured closing is its negative.
        Vector2 away = NormalizeOrFallback(
            root - evasivePrimaryThreat.Position,
            fallbackAway);
        float ownRadial = Vector2.Dot(ownVelocity, away);
        float creatureRadial = Vector2.Dot(evasivePrimaryThreat.Velocity, away);
        float measuredRangeRate = ownRadial - creatureRadial;
        evasiveMeasuredClosingSpeed = -measuredRangeRate;
        evasivePrimaryThreat.MeasuredClosingSpeed = evasiveMeasuredClosingSpeed;
        evasiveCreatureRadialSpeed = creatureRadial;

        float desiredRangeRate;
        if (distance > weaponRange)
        {
            // Acquire weapon range deliberately. Excess distance determines the
            // desired closure rate, but both a floor and cap avoid endless matching
            // and prevent an aggressive charge at a stopped/fleeing creature.
            float acquireTime = IsFinite(EvasiveRangeAcquisitionTimeSeconds)
                ? MathHelper.Clamp(EvasiveRangeAcquisitionTimeSeconds, 0.5f, 15f)
                : 4f;
            float minimumClosing = IsFinite(EvasiveRangeAcquisitionMinimumClosingSpeed)
                ? MathHelper.Clamp(EvasiveRangeAcquisitionMinimumClosingSpeed, 0f, maxDesired)
                : 0.50f;
            float maximumClosing = IsFinite(EvasiveRangeAcquisitionMaximumClosingSpeed)
                ? MathHelper.Clamp(
                    EvasiveRangeAcquisitionMaximumClosingSpeed,
                    minimumClosing,
                    maxDesired)
                : Math.Max(minimumClosing, 2f);
            float desiredClosing = MathHelper.Clamp(
                (distance - weaponRange) / acquireTime,
                minimumClosing,
                maximumClosing);
            desiredRangeRate = -desiredClosing;
            evasiveRangeControlMode = "acquire";
        }
        else if (distance >= preferredRange)
        {
            // Inside the firing envelope, match the creature's radial motion. This
            // is the intentional same-speed regime that was previously happening too
            // early outside 2700.
            desiredRangeRate = 0f;
            evasiveRangeControlMode = "hold";
        }
        else if (distance >= minimumRange)
        {
            float recoveryTime = IsFinite(EvasiveRangeRecoveryTimeSeconds)
                ? MathHelper.Clamp(EvasiveRangeRecoveryTimeSeconds, 0.5f, 10f)
                : 2f;
            float maximumRecovery = IsFinite(EvasiveRangeRecoveryMaximumSeparationSpeed)
                ? MathHelper.Clamp(
                    EvasiveRangeRecoveryMaximumSeparationSpeed,
                    0f,
                    maxDesired)
                : Math.Min(1.5f, maxDesired);
            desiredRangeRate = MathHelper.Clamp(
                (preferredRange - distance) / recoveryTime,
                0f,
                maximumRecovery);
            evasiveRangeControlMode = "recover";
        }
        else
        {
            // Inside the minimum range there is no engagement-range compromise:
            // command maximum possible radial separation and let the tactical lane,
            // terrain field, MPC and physical authority determine what is achievable.
            desiredRangeRate = maxDesired;
            evasiveRangeControlMode = "emergency-retreat";
        }

        // desiredRangeRate = desiredOwnRadial - creatureRadial.
        float desiredOwnRadial = creatureRadial + desiredRangeRate;
        float maximumApproach = IsFinite(EvasiveRangeMaximumApproachSpeed)
            ? MathHelper.Clamp(EvasiveRangeMaximumApproachSpeed, 0f, maxDesired)
            : Math.Min(2f, maxDesired);
        desiredOwnRadial = MathHelper.Clamp(
            desiredOwnRadial,
            -maximumApproach,
            maxDesired);

        evasiveDesiredOwnRadialSpeed = desiredOwnRadial;
        evasiveDesiredClosingSpeed = creatureRadial - desiredOwnRadial;

        // Preserve only the tactical lane's component perpendicular to the primary
        // radial axis. This keeps pack/spawn/turret lateral positioning without
        // allowing its "away" component to undo the explicit range controller.
        Vector2 tacticalVelocity = NormalizeOrFallback(
            tacticalDirection,
            fallbackAway) * Math.Max(0f, tacticalSpeed);
        Vector2 tangentialVelocity =
            tacticalVelocity -
            away * Vector2.Dot(tacticalVelocity, away);

        float remainingTangentialBudget = (float)Math.Sqrt(Math.Max(
            0f,
            maxDesired * maxDesired - desiredOwnRadial * desiredOwnRadial));
        float tangentialSpeed = tangentialVelocity.Length();
        if (tangentialSpeed > remainingTangentialBudget &&
            tangentialSpeed > RayDistanceEpsilon)
        {
            tangentialVelocity *= remainingTangentialBudget / tangentialSpeed;
        }

        Vector2 desiredVelocity =
            away * desiredOwnRadial +
            tangentialVelocity;
        if (!IsFinite(desiredVelocity))
        {
            evasiveRangeControlMode = "fallback";
            return NormalizeOrFallback(tacticalDirection, fallbackAway) *
                MathHelper.Clamp(tacticalSpeed, 0f, maxDesired);
        }
        return desiredVelocity;
    }

    private Vector2 ComputeEvasivePackAwayDirection(
        Vector2 root,
        Vector2 fallback)
    {
        Vector2 weightedAway = Vector2.Zero;
        foreach (EvasivePackState pack in evasivePacks)
        {
            if (pack == null || pack.Members.Count == 0) { continue; }
            Vector2 away = root - pack.Center;
            float distance = away.Length();
            if (!IsFinite(distance) || distance <= RayDistanceEpsilon) { continue; }
            away /= distance;
            float distanceWorld = Math.Max(
                500f,
                ConvertUnits.ToDisplayUnits(distance));
            float packWeight =
                1f +
                pack.Members.Count * 0.75f +
                (float)Math.Sqrt(Math.Max(0f, EvasivePackThreatScore(pack))) * 0.50f +
                Math.Max(0f, pack.MaximumSpeed) * 0.20f;
            weightedAway += away * packWeight *
                MathHelper.Clamp(3000f / distanceWorld, 0.20f, 3.0f);
        }
        return NormalizeOrFallback(weightedAway, fallback);
    }

    private Vector2 SelectSafestEvasionDirection(
        Vector2 root,
        Vector2 backward,
        Vector2 awayPrimary,
        Vector2 awayPack,
        float candidateDistance,
        out float selectedClearance,
        out bool constrained)
    {
        List<Vector2> candidates = new List<Vector2>();
        AddUniqueDirection(candidates, backward);
        AddUniqueDirection(candidates, awayPrimary);
        AddUniqueDirection(candidates, awayPack);
        AddUniqueDirection(candidates, backward + awayPrimary);
        AddUniqueDirection(candidates, backward * 2f + awayPrimary);
        AddUniqueDirection(candidates, backward + awayPack);
        int samples = Math.Clamp(EvasiveDirectionSampleCount, 8, 48);
        for (int i = 0; i < samples; i++)
        {
            float angle = MathHelper.TwoPi * i / samples;
            AddUniqueDirection(candidates, new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)));
        }

        float bestScore = float.NegativeInfinity;
        Vector2 bestDirection = backward;
        selectedClearance = 0f;
        bool foundSafe = false;
        foreach (Vector2 direction in candidates)
        {
            Vector2 target = root + direction * candidateDistance;
            if (!EvasiveTerrainSegmentSafe(
                    root,
                    target,
                    out float clearance,
                    requireReleaseMargin: false))
            {
                continue;
            }
            foundSafe = true;
            float backwardWeight = evasiveCreatureBehind
                ? 0f
                : Math.Max(0f, EvasiveBackwardPreferenceWeight);
            float score =
                backwardWeight * Vector2.Dot(direction, backward) +
                Math.Max(0f, EvasivePrimaryAwayWeight) * Vector2.Dot(direction, awayPrimary) +
                Math.Max(0f, EvasivePackAwayWeight) * Vector2.Dot(direction, awayPack);
            Vector2 futureRoot = target;
            float danger = EvasiveFutureDanger(futureRoot);
            score -= danger * (evasiveCreatureBehind ? 6f : 2.5f);
            if (clearance < float.PositiveInfinity)
            {
                float envelopeSpan = Math.Max(
                    RayDistanceEpsilon,
                    ProjectedEnvelopeSpan(direction));
                score += Math.Min(1.5f, clearance / envelopeSpan) * 0.25f;
            }
            if (score > bestScore)
            {
                bestScore = score;
                bestDirection = direction;
                selectedClearance = clearance;
            }
        }
        constrained = !foundSafe;
        if (!foundSafe)
        {
            selectedClearance = 0f;
            return NormalizeOrFallback(evasiveDesiredDirection, backward);
        }
        return bestDirection;
    }

    private float EvasiveFutureDanger(Vector2 candidateRoot)
    {
        float danger = 0f;
        foreach (EvasiveThreatState threat in evasiveThreats)
        {
            float distanceWorld = Math.Max(
                250f,
                ConvertUnits.ToDisplayUnits(Vector2.Distance(candidateRoot, threat.PredictedPosition)));
            float threatWeight = 1f + (float)Math.Sqrt(Math.Max(0f, threat.StructuralThreatScore));
            danger += threatWeight * 1000000f / (distanceWorld * distanceWorld);
        }
        float spawnWeight = IsFinite(EvasiveSpawnPointDangerWeight)
            ? MathHelper.Clamp(EvasiveSpawnPointDangerWeight, 0f, 5f)
            : 0.35f;
        foreach (Vector2 spawn in evasiveSpawnPointPositions)
        {
            float distanceWorld = Math.Max(
                500f,
                ConvertUnits.ToDisplayUnits(Vector2.Distance(candidateRoot, spawn)));
            danger += spawnWeight * 1000000f / (distanceWorld * distanceWorld);
        }
        return danger;
    }

    private void SelectEvasiveTurretCandidate(
        Vector2 root,
        Vector2 preferredDirection,
        float candidateDistance,
        double now)
    {
        evasiveTurretCandidates.Clear();
        if (evasivePrimaryThreat == null || evasiveTurrets.Count == 0)
        {
            evasiveSelectedTurretCandidate = null;
            evasiveSelectedTurretId = -1;
            evasiveSelectedTurretRank = -1;
            return;
        }

        Vector2 rootWorld = ConvertUnits.ToDisplayUnits(root);
        Vector2 predictedThreatWorld = ConvertUnits.ToDisplayUnits(evasivePrimaryThreat.PredictedPosition);
        float preferredRange = Math.Min(
            Math.Max(100f, EvasivePreferredWeaponRangeDisplay),
            Math.Max(100f, EvasiveWeaponRangeDisplay));
        int samples = Math.Clamp(EvasiveTurretArcSampleCount, 12, 72);

        foreach (EvasiveTurretState turret in evasiveTurrets)
        {
            // Turret.IsWithinAimingRadius uses world-space target positions relative
            // to the turret item. TransformedBarrelPos is only the rotated local barrel
            // offset, not an absolute world point, so use the item world position here.
            Vector2 currentMuzzleWorld = turret.Item.WorldPosition;
            Vector2 muzzleOffsetWorld = currentMuzzleWorld - rootWorld;
            EvasiveTurretCandidate rawBest = null;
            List<Vector2> debugArcDirections = HelmDebugOverlayEnabled
                ? new List<Vector2>(samples)
                : null;
            for (int i = 0; i < samples; i++)
            {
                float angle = MathHelper.TwoPi * i / samples;
                Vector2 aimDirection = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
                Vector2 virtualTarget = currentMuzzleWorld + aimDirection * 1000f;
                if (!EvasiveTurretWithinArc(turret, virtualTarget)) { continue; }
                debugArcDirections?.Add(aimDirection);

                float range = Math.Min(preferredRange, turret.EffectiveRange);
                Vector2 candidateMuzzleWorld = predictedThreatWorld - aimDirection * range;
                Vector2 candidateRootWorld = candidateMuzzleWorld - muzzleOffsetWorld;
                Vector2 candidateRoot = ConvertUnits.ToSimUnits(candidateRootWorld);
                float maneuverDistance = Vector2.Distance(root, candidateRoot);
                Vector2 maneuverDirection = NormalizeOrFallback(candidateRoot - root, preferredDirection);
                float directionalPenalty = 1f - Vector2.Dot(maneuverDirection, preferredDirection);
                float danger = EvasiveFutureDanger(candidateRoot);
                float safeScore = maneuverDistance +
                    candidateDistance * directionalPenalty * (evasiveCreatureBehind ? 2.0f : 0.60f) +
                    ConvertUnits.ToSimUnits(600f) * danger;
                EvasiveTurretCandidate candidate = new EvasiveTurretCandidate
                {
                    Turret = turret,
                    Root = candidateRoot,
                    ArcDirection = aimDirection,
                    Muzzle = ConvertUnits.ToSimUnits(candidateMuzzleWorld),
                    RawManeuverDistance = maneuverDistance,
                    SafeScore = safeScore
                };
                if (rawBest == null || maneuverDistance < rawBest.RawManeuverDistance)
                {
                    rawBest = candidate;
                }
            }
            if (rawBest == null) { continue; }
            if (debugArcDirections != null)
            {
                rawBest.ArcSampleDirections = debugArcDirections.ToArray();
            }

            // A turret is ranked by the closest point in its firing arc. If that
            // closest arc solution touches the two-envelope terrain keepout, reject
            // the whole arc and move to the next-closest turret as requested; do not
            // silently slide to a farther point in the same arc.
            bool currentTurret = turret.ItemId == evasiveSelectedTurretId;
            rawBest.TerrainSafe = EvasiveTerrainSegmentSafe(
                root,
                rawBest.Root,
                out float terrainClearance,
                requireReleaseMargin: !currentTurret);
            rawBest.TerrainClearance = terrainClearance;
            evasiveTurretCandidates.Add(rawBest);
        }

        List<EvasiveTurretCandidate> rawRanking = evasiveTurretCandidates
            .OrderBy(candidate => candidate.RawManeuverDistance)
            .ToList();
        for (int i = 0; i < rawRanking.Count; i++)
        {
            rawRanking[i].RawRank = i + 1;
        }
        EvasiveTurretCandidate best = evasiveCreatureBehind
            ? evasiveTurretCandidates
                .Where(candidate => candidate.TerrainSafe)
                .OrderBy(candidate => candidate.SafeScore)
                .FirstOrDefault()
            : rawRanking.FirstOrDefault(candidate => candidate.TerrainSafe);

        EvasiveTurretCandidate current = evasiveTurretCandidates.FirstOrDefault(
            candidate => candidate.TerrainSafe &&
                         candidate.Turret.ItemId == evasiveSelectedTurretId);
        float hold = IsFinite(EvasiveTurretHoldSeconds)
            ? MathHelper.Clamp(EvasiveTurretHoldSeconds, 0f, 5f)
            : 1f;
        float advantage = IsFinite(EvasiveTurretArcSwitchAdvantage)
            ? MathHelper.Clamp(EvasiveTurretArcSwitchAdvantage, 0f, 2f)
            : 0.15f;
        if (current != null && best != null && current.Turret.ItemId != best.Turret.ItemId)
        {
            bool withinHold = now - evasiveTurretSelectedAt < hold;
            bool currentCompetitive = current.SafeScore <= best.SafeScore * (1f + advantage);
            if (withinHold || currentCompetitive) { best = current; }
        }

        evasiveSelectedTurretCandidate = best;
        if (best == null)
        {
            evasiveSelectedTurretId = -1;
            evasiveSelectedTurretRank = -1;
            return;
        }
        if (evasiveSelectedTurretId != best.Turret.ItemId)
        {
            evasiveSelectedTurretId = best.Turret.ItemId;
            evasiveTurretSelectedAt = now;
        }
        evasiveSelectedTurretRank = best.RawRank;
    }

    private bool EvasiveTurretWithinArc(
        EvasiveTurretState turret,
        Vector2 virtualTargetWorld)
    {
        MethodInfo method = EvasiveFindMethod(
            turret.Turret?.GetType(),
            "IsWithinAimingRadius",
            1);
        if (method == null) { return true; }
        try
        {
            object result = method.Invoke(turret.Turret, new object[] { virtualTargetWorld });
            return result is bool value && value;
        }
        catch
        {
            return false;
        }
    }

    private bool EvasiveTerrainSegmentSafe(
        Vector2 start,
        Vector2 end,
        out float clearance,
        bool requireReleaseMargin)
    {
        clearance = float.PositiveInfinity;
        if (evasiveTerrainObstacleField.ObstacleCount == 0) { return true; }
        HelmMPCObstacleSample sample = evasiveTerrainObstacleField.SampleSegment(
            start,
            end,
            0f,
            Math.Max(0.25f, EvasiveCandidateTravelSeconds),
            allowStartInsideExit: false);
        clearance = sample.Clearance;
        if (sample.Collision) { return false; }
        if (!requireReleaseMargin) { return true; }
        float extraFactor = Math.Max(
            0f,
            (IsFinite(EvasiveTerrainClearanceReleaseFactor)
                ? EvasiveTerrainClearanceReleaseFactor
                : 2.25f) - EffectiveEvasiveTerrainClearanceEnvelopeFactor());
        Vector2 direction = NormalizeOrFallback(end - start, evasiveDesiredDirection);
        float requiredExtra = ProjectedEnvelopeSpan(direction) * extraFactor;
        return clearance + RayDistanceEpsilon >= requiredExtra;
    }

    private void ApplyEvasiveRepulsionBias(Vector2 root)
    {
        if (!mpcObstacleRepulsionActive ||
            mpcObstacleRepulsionVector.LengthSquared() <= RayDistanceEpsilon * RayDistanceEpsilon)
        {
            return;
        }
        Vector2 repulsion = Vector2.Normalize(mpcObstacleRepulsionVector);
        Vector2 blended = evasiveDesiredDirection +
            repulsion * MathHelper.Clamp(mpcObstacleRepulsionStrength, 0f, 1f) * 1.25f;
        if (blended.LengthSquared() <= RayDistanceEpsilon * RayDistanceEpsilon) { return; }
        Vector2 direction = Vector2.Normalize(blended);
        float speed = evasiveDesiredVelocity.Length();
        Vector2 target = root + direction * speed *
            MathHelper.Clamp(EvasiveImmediateTargetSeconds, 0.25f, 3f);
        if (!EvasiveTerrainSegmentSafe(
                root,
                target,
                out float clearance,
                requireReleaseMargin: false))
        {
            return;
        }
        evasiveDesiredDirection = direction;
        evasiveDesiredVelocity = direction * speed;
        evasiveImmediateTargetRoot = target;
        evasiveMinimumTerrainClearance = Math.Min(evasiveMinimumTerrainClearance, clearance);
    }

    private Vector2 EvasiveBackwardDirection()
    {
        bool flipped = EvasiveReadBool(controlledSubmarine, "FlippedX", false);
        return flipped ? Vector2.UnitX : -Vector2.UnitX;
    }

    private static void AddUniqueDirection(List<Vector2> directions, Vector2 candidate)
    {
        if (candidate.LengthSquared() <= 0.000001f) { return; }
        candidate.Normalize();
        foreach (Vector2 existing in directions)
        {
            if (Vector2.Dot(existing, candidate) >= 0.995f) { return; }
        }
        directions.Add(candidate);
    }

    private void PublishEvasiveManeuverDebugSnapshot(bool force = false)
    {
        if (!IsEvasiveControlActive || character == null || controlledSubmarine == null ||
            !HelmDebugOverlayEnabled)
        {
            ClearEvasiveManeuverDebugSnapshot(character);
            return;
        }
        double now = Timing.TotalTime;
        float interval = IsFinite(EvasiveDebugSnapshotIntervalSeconds)
            ? MathHelper.Clamp(EvasiveDebugSnapshotIntervalSeconds, 0.10f, 2.0f)
            : 0.50f;
        if (!force && now < nextEvasiveDebugPublishTime) { return; }
        nextEvasiveDebugPublishTime = now + interval;

        int threatLimit = Math.Clamp(EvasiveDebugMaximumThreats, 1, 128);
        EvasiveThreatDebugInfo[] threats = evasiveThreats
            .OrderByDescending(threat => threat.CharacterId == evasivePrimaryCharacterId)
            .ThenBy(threat => threat.EnvelopeDistance)
            .Take(threatLimit)
            .Select(threat => new EvasiveThreatDebugInfo(
                threat.CharacterId,
                threat.Species,
                ConvertUnits.ToDisplayUnits(threat.Position),
                ConvertUnits.ToDisplayUnits(threat.PredictedPosition),
                threat.Velocity,
                threat.SizeScore,
                threat.PeakStructuralHit,
                threat.StructuralPressurePerSecond,
                threat.StructuralThreatScore,
                threat.StructuralProfileAvailable,
                ConvertUnits.ToDisplayUnits(threat.EnvelopeDistance),
                threat.EstimatedMaximumSpeed,
                threat.ClosingSpeed,
                threat.TimeToWeaponRange,
                threat.PackId,
                threat.CharacterId == evasivePrimaryCharacterId))
            .ToArray();

        int turretLimit = Math.Clamp(EvasiveDebugMaximumTurretCandidates, 1, 64);
        EvasiveTurretDebugInfo[] turretCandidates = evasiveTurretCandidates
            .OrderBy(candidate => candidate.RawRank <= 0 ? int.MaxValue : candidate.RawRank)
            .Take(turretLimit)
            .Select(candidate => new EvasiveTurretDebugInfo(
                candidate.Turret?.ItemId ?? -1,
                candidate.RawRank,
                ConvertUnits.ToDisplayUnits(candidate.Root),
                ConvertUnits.ToDisplayUnits(candidate.Muzzle),
                candidate.ArcDirection,
                ConvertUnits.ToDisplayUnits(candidate.RawManeuverDistance),
                IsFinite(candidate.TerrainClearance)
                    ? ConvertUnits.ToDisplayUnits(candidate.TerrainClearance)
                    : float.PositiveInfinity,
                candidate.TerrainSafe,
                ReferenceEquals(candidate, evasiveSelectedTurretCandidate)))
            .ToArray();

        int spawnLimit = Math.Clamp(EvasiveDebugMaximumSpawnPoints, 1, 256);
        Vector2[] spawnPoints = evasiveSpawnPointPositions
            .Take(spawnLimit)
            .Select(position => ConvertUnits.ToDisplayUnits(position))
            .ToArray();

        int polygonLimit = Math.Clamp(EvasiveDebugMaximumTerrainPolygons, 1, 512);
        evasiveTerrainObstacleField.CopyDebugPolygons(
            evasiveTerrainDebugPolygonScratch,
            polygonLimit);
        Vector2[][] keepoutPolygons = new Vector2[evasiveTerrainDebugPolygonScratch.Count][];
        for (int polygonIndex = 0;
             polygonIndex < evasiveTerrainDebugPolygonScratch.Count;
             polygonIndex++)
        {
            Vector2[] source = evasiveTerrainDebugPolygonScratch[polygonIndex];
            Vector2[] converted = new Vector2[source.Length];
            for (int pointIndex = 0; pointIndex < source.Length; pointIndex++)
            {
                converted[pointIndex] = ConvertUnits.ToDisplayUnits(source[pointIndex]);
            }
            keepoutPolygons[polygonIndex] = converted;
        }

        Vector2[] selectedArcDirections =
            evasiveSelectedTurretCandidate?.ArcSampleDirections?.ToArray() ??
            Array.Empty<Vector2>();
        float terrainFactor = EffectiveEvasiveTerrainClearanceEnvelopeFactor();
        float terrainRelease = IsFinite(EvasiveTerrainClearanceReleaseFactor)
            ? Math.Max(terrainFactor, EvasiveTerrainClearanceReleaseFactor)
            : 2.25f;
        currentEvasiveManeuverDebugSnapshot = new EvasiveManeuverDebugSnapshot(
            character,
            ++nextEvasiveManeuverDebugSequence,
            evasiveStatus,
            evasiveTacticalMode,
            ConvertUnits.ToDisplayUnits(CurrentRootPosition()),
            ConvertUnits.ToDisplayUnits(controlledSubmarine.Velocity),
            Math.Max(100f, EvasiveDetectionDiameterDisplay * 0.5f),
            Math.Max(100f, EvasiveWeaponRangeDisplay),
            evasiveThreats.Count,
            evasivePacks.Count,
            evasiveTurrets.Count,
            threats,
            turretCandidates,
            spawnPoints,
            keepoutPolygons,
            ConvertUnits.ToDisplayUnits(evasivePackCenter),
            ConvertUnits.ToDisplayUnits(evasiveDesiredVelocity),
            ConvertUnits.ToDisplayUnits(evasiveImmediateTargetRoot),
            ConvertUnits.ToDisplayUnits(evasiveEngagementTargetRoot),
            evasiveSelectedTurretCandidate == null
                ? Vector2.Zero
                : ConvertUnits.ToDisplayUnits(evasiveSelectedTurretCandidate.Muzzle),
            evasiveSelectedTurretCandidate?.ArcDirection ?? Vector2.Zero,
            selectedArcDirections,
            evasiveSelectedTurretId,
            evasiveSelectedTurretRank,
            evasiveSelectedTurretCandidate != null &&
                IsFinite(evasiveSelectedTurretCandidate.TerrainClearance)
                    ? ConvertUnits.ToDisplayUnits(
                        evasiveSelectedTurretCandidate.TerrainClearance)
                    : float.PositiveInfinity,
            evasiveCreatureBehind,
            evasiveTerrainConstrained,
            IsFinite(evasiveMinimumTerrainClearance)
                ? ConvertUnits.ToDisplayUnits(evasiveMinimumTerrainClearance)
                : float.PositiveInfinity,
            terrainFactor,
            terrainRelease,
            evasiveTerrainObstacleCount,
            evasiveTerrainPermanentCount,
            evasiveTerrainDestructibleCount,
            evasiveTerrainStructureCount,
            evasivePrimaryThreat == null
                ? float.PositiveInfinity
                : ConvertUnits.ToDisplayUnits(evasivePrimaryThreat.EnvelopeDistance),
            evasivePrimaryThreat?.TimeToWeaponRange ?? float.PositiveInfinity);
    }

    private void LogEvasiveManeuverTelemetryIfDue(bool force = false)
    {
        if (!HelmDebugOverlayEnabled || !IsEvasiveControlActive ||
            character == null || controlledSubmarine == null)
        {
            return;
        }

        double now = Timing.TotalTime;
        float interval = IsFinite(EvasiveDebugConsoleIntervalSeconds)
            ? MathHelper.Clamp(EvasiveDebugConsoleIntervalSeconds, 0.05f, 2.0f)
            : 0.20f;
        if (!force && now < nextEvasiveDebugConsoleTime) { return; }
        nextEvasiveDebugConsoleTime = now + interval;

        string primaryId = evasivePrimaryThreat == null
            ? "none"
            : evasivePrimaryThreat.CharacterId.ToString();
        string primarySpecies = evasivePrimaryThreat?.Species ?? "none";
        string primaryPosition = evasivePrimaryThreat == null
            ? "none"
            : VecText(ConvertUnits.ToDisplayUnits(evasivePrimaryThreat.Position));
        string primaryPredicted = evasivePrimaryThreat == null
            ? "none"
            : VecText(ConvertUnits.ToDisplayUnits(evasivePrimaryThreat.PredictedPosition));
        string primaryDistance = evasivePrimaryThreat == null
            ? "inf"
            : ConvertUnits.ToDisplayUnits(evasivePrimaryThreat.EnvelopeDistance).ToString("0");
        string primaryTime = evasivePrimaryThreat == null ||
                             !IsFinite(evasivePrimaryThreat.TimeToWeaponRange)
            ? "inf"
            : evasivePrimaryThreat.TimeToWeaponRange.ToString("0.00");
        string primarySize = evasivePrimaryThreat == null
            ? "0"
            : evasivePrimaryThreat.SizeScore.ToString("0.0");
        string primaryHit = evasivePrimaryThreat == null
            ? "0"
            : evasivePrimaryThreat.PeakStructuralHit.ToString("0.0");
        string primaryPressure = evasivePrimaryThreat == null
            ? "0"
            : evasivePrimaryThreat.StructuralPressurePerSecond.ToString("0.0");
        string primaryDanger = evasivePrimaryThreat == null
            ? "0"
            : evasivePrimaryThreat.StructuralThreatScore.ToString("0.0");
        string primaryProfile = evasivePrimaryThreat?.StructuralProfileAvailable == true
            ? "complete"
            : "mass-fallback";
        string primarySpeed = evasivePrimaryThreat == null
            ? "0.00"
            : evasivePrimaryThreat.CurrentSpeed.ToString("0.00");
        string primaryMaximumSpeed = evasivePrimaryThreat == null
            ? "0.00"
            : evasivePrimaryThreat.EstimatedMaximumSpeed.ToString("0.00");
        string primaryClosing = evasivePrimaryThreat == null
            ? "0.00"
            : evasivePrimaryThreat.ClosingSpeed.ToString("0.00");
        string primaryMeasuredClosing = evasivePrimaryThreat == null
            ? "0.00"
            : evasivePrimaryThreat.MeasuredClosingSpeed.ToString("0.00");
        string terrainClearance = IsFinite(evasiveMinimumTerrainClearance)
            ? ConvertUnits.ToDisplayUnits(evasiveMinimumTerrainClearance).ToString("0")
            : "inf";
        string turretClearance = evasiveSelectedTurretCandidate != null &&
                                  IsFinite(evasiveSelectedTurretCandidate.TerrainClearance)
            ? ConvertUnits.ToDisplayUnits(
                evasiveSelectedTurretCandidate.TerrainClearance).ToString("0")
            : "inf";
        float terrainFactor = EffectiveEvasiveTerrainClearanceEnvelopeFactor();
        float terrainRelease = IsFinite(EvasiveTerrainClearanceReleaseFactor)
            ? Math.Max(terrainFactor, EvasiveTerrainClearanceReleaseFactor)
            : 2.25f;

        LogHelmOverlayStep(
            $"evasive-track version={ImplementationVersion} time={now:0.000} " +
            $"phase={phase} mode={evasiveTacticalMode} advance={IsAdvanceNavigation} " +
            $"advanceOverride={advanceEvasiveOverrideActive} advanceStatus=({advanceEvasiveStatus}) " +
            $"root={VecText(ConvertUnits.ToDisplayUnits(CurrentRootPosition()))} " +
            $"v={VecText(controlledSubmarine.Velocity)} threats={evasiveThreats.Count} packs={evasivePacks.Count} " +
            $"primary={primaryId}:{primarySpecies} p={primaryPosition} predicted={primaryPredicted} " +
            $"hit={primaryHit} pressure={primaryPressure} danger={primaryDanger} profile={primaryProfile} " +
            $"size={primarySize} distW={primaryDistance} speed={primarySpeed} " +
            $"maxSpeed={primaryMaximumSpeed} packMax={evasivePackMaximumSpeed:0.00} " +
            $"closing={primaryClosing} measuredClose={primaryMeasuredClosing} t2700={primaryTime} " +
            $"rangeCtl={evasiveRangeControlMode} desiredClose={evasiveDesiredClosingSpeed:0.00} " +
            $"creatureRadial={evasiveCreatureRadialSpeed:0.00} ownRadial={evasiveDesiredOwnRadialSpeed:0.00} " +
            $"behind={evasiveCreatureBehind} direction={VecText(evasiveDesiredDirection)} " +
            $"desiredV={VecText(evasiveDesiredVelocity)} " +
            $"target0={VecText(ConvertUnits.ToDisplayUnits(evasiveImmediateTargetRoot))} " +
            $"target1={VecText(ConvertUnits.ToDisplayUnits(evasiveEngagementTargetRoot))} " +
            $"turrets={evasiveTurrets.Count} selectedTurret={evasiveSelectedTurretId} " +
            $"rank={evasiveSelectedTurretRank} turretClearW={turretClearance} " +
            $"arc={(evasiveSelectedTurretCandidate == null ? "none" : VecText(evasiveSelectedTurretCandidate.ArcDirection))} " +
            $"spawns={evasiveSpawnPointPositions.Count} packCenter={VecText(evasivePackCenter)} " +
            $"terrainFactor={terrainFactor:0.00} terrainRelease={terrainRelease:0.00} " +
            $"terrainClearW={terrainClearance} constrained={evasiveTerrainConstrained} " +
            $"terrainObstacles={evasiveTerrainObstacleCount} permanent={evasiveTerrainPermanentCount} " +
            $"destructible={evasiveTerrainDestructibleCount} structures={evasiveTerrainStructureCount} " +
            $"repulsion=(active={mpcObstacleRepulsionActive} strength={mpcObstacleRepulsionStrength:0.00} " +
            $"vector={VecText(mpcObstacleRepulsionVector)}) " +
            $"shield=(authority={mpcDisturbanceShieldAuthorityStatus} intervened={mpcDebugShieldIntervened} " +
            $"emergency={mpcDebugShieldEmergency} status={mpcSafetyStatus}) " +
            $"mpc=(nominal={VecText(mpcDebugNominalUnitCommand * VanillaSteeringAxisLimit)} " +
            $"shielded={VecText(mpcDebugShieldedUnitCommand * VanillaSteeringAxisLimit)} " +
            $"applied={VecText(mpcDebugAppliedUnitCommand * VanillaSteeringAxisLimit)} solver={mpcStatus})");
    }

    private static object EvasiveReadMember(object instance, string name)
    {
        if (instance == null || string.IsNullOrWhiteSpace(name)) { return null; }
        Type type = instance.GetType();
        string key = type.AssemblyQualifiedName + "|" + name;
        if (!evasiveMemberCache.TryGetValue(key, out MemberInfo member))
        {
            const BindingFlags flags =
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            member = (MemberInfo)type.GetProperty(name, flags) ?? type.GetField(name, flags);
            evasiveMemberCache[key] = member;
        }
        try
        {
            return member switch
            {
                PropertyInfo property => property.GetValue(instance),
                FieldInfo field => field.GetValue(instance),
                _ => null
            };
        }
        catch
        {
            return null;
        }
    }

    private static MethodInfo EvasiveFindMethod(Type type, string name, int parameterCount)
    {
        if (type == null || string.IsNullOrWhiteSpace(name)) { return null; }
        string key = type.AssemblyQualifiedName + "|" + name + "|" + parameterCount;
        if (evasiveMethodCache.TryGetValue(key, out MethodInfo cached)) { return cached; }
        const BindingFlags flags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        MethodInfo method = type.GetMethods(flags).FirstOrDefault(candidate =>
            string.Equals(candidate.Name, name, StringComparison.Ordinal) &&
            candidate.GetParameters().Length == parameterCount);
        evasiveMethodCache[key] = method;
        return method;
    }

    private static bool EvasiveInvokeBool(object instance, string methodName, object argument)
    {
        if (instance == null) { return false; }
        MethodInfo method = EvasiveFindMethod(instance.GetType(), methodName, 1);
        if (method == null) { return false; }
        try
        {
            object result = method.Invoke(instance, new[] { argument });
            return result is bool value && value;
        }
        catch
        {
            return false;
        }
    }

    private static bool EvasiveReadBool(object instance, string name, bool fallback)
    {
        object value = EvasiveReadMember(instance, name);
        return value is bool result ? result : fallback;
    }

    private static float EvasiveReadFloat(object instance, string name, float fallback)
    {
        return TryConvertEvasiveFloat(EvasiveReadMember(instance, name), out float value)
            ? value
            : fallback;
    }

    private static bool TryConvertEvasiveFloat(object value, out float converted)
    {
        try
        {
            if (value == null)
            {
                converted = 0f;
                return false;
            }
            converted = Convert.ToSingle(value);
            return IsFinite(converted);
        }
        catch
        {
            converted = 0f;
            return false;
        }
    }
}
