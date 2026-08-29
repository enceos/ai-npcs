using Barotrauma;
using Barotrauma.Extensions;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Persistent location-aware hunting order. In interiors it uses vanilla GoTo
/// pathing to close on hostile characters; outside it keeps exterior waypoint
/// pathing. A zero search radius is sentry mode: hold position, or keep forcing
/// a companion FOLLOW order, while engaging visible targets within firearm range.
/// </summary>
public sealed class AIObjectiveHunt : AIObjective
{
    public enum HuntMode
    {
        Roaming,
        HoldPosition,
        Guard
    }

    private sealed class HoldPositionTarget : ISpatialEntity
    {
        public Vector2 Position { get; }
        public Vector2 WorldPosition => Submarine == null ? Position : Position + Submarine.Position;
        public Vector2 SimPosition => ConvertUnits.ToSimUnits(Position);
        public Submarine Submarine { get; }

        public HoldPositionTarget(Vector2 position, Submarine submarine)
        {
            Position = position;
            Submarine = submarine;
        }
    }


    private enum FirearmRetreatPathMode
    {
        None,
        Backpedal,
        Panic
    }

    private enum FirearmPanicState
    {
        None,
        Retreating,
        CorneredGun,
        CorneredMelee
    }

    private enum PrecisionAimRegionKind
    {
        None,
        Normal,
        Vulnerable
    }

    [Flags]
    private enum PrecisionAimModifierSource
    {
        None = 0,
        Intrinsic = 1,
        Wearable = 2
    }

    private readonly struct PrecisionAimCandidate
    {
        public Limb Limb { get; }
        public PrecisionAimRegionKind Kind { get; }
        public float Effectiveness { get; }
        public float Score { get; }
        public float AimTolerance { get; }
        public int StableIndex { get; }
        public PrecisionAimModifierSource ModifierSource { get; }
        public bool IsValid => Limb != null;

        public PrecisionAimCandidate(
            Limb limb,
            PrecisionAimRegionKind kind,
            float effectiveness,
            float score,
            float aimTolerance,
            int stableIndex,
            PrecisionAimModifierSource modifierSource)
        {
            Limb = limb;
            Kind = kind;
            Effectiveness = effectiveness;
            Score = score;
            AimTolerance = aimTolerance;
            StableIndex = stableIndex;
            ModifierSource = modifierSource;
        }
    }

    private readonly struct PrecisionAfflictionProfile
    {
        public Affliction Affliction { get; }
        public float Weight { get; }
        public float BaseProbability { get; }

        public PrecisionAfflictionProfile(
            Affliction affliction,
            float weight,
            float baseProbability)
        {
            Affliction = affliction;
            Weight = weight;
            BaseProbability = baseProbability;
        }
    }

    private struct PrecisionModifierEvaluation
    {
        public bool FoundMatching;
        public float ApplicationProbability;
        public float DamageMultiplier;
        public bool ActiveDeflection;
        public PrecisionAimModifierSource ModifierSource;

        public PrecisionModifierEvaluation(float baseProbability)
        {
            FoundMatching = false;
            ApplicationProbability = 1f;
            DamageMultiplier = 1f;
            ActiveDeflection = false;
            ModifierSource = PrecisionAimModifierSource.None;
        }
    }

    private readonly struct FirearmRetreatWaypointPlan
    {
        public WayPoint Target { get; }
        public WayPoint FirstStep { get; }
        public float Score { get; }
        public bool IsValid => Target != null;

        public FirearmRetreatWaypointPlan(WayPoint target, WayPoint firstStep, float score)
        {
            Target = target;
            FirstStep = firstStep;
            Score = score;
        }
    }



    private enum CombatMedicationGroup
    {
        WoundDressing,
        BloodVolume,
        PoisonStabilizer,
        HuskAntibiotic,
        OpiateAnalgesic,
        OpiateAntagonist,
        MeleePrimaryStimulant,
        CombatStimulant,
        PressureStabilizer
    }

    /// <summary>
    /// Per-character rather than per-order state. A newly issued HUNT objective
    /// must not forget that the same bot still has an active treatment course.
    /// ConditionalWeakTable releases the state automatically with the Character.
    /// </summary>
    private sealed class CombatMedicationState
    {
        public double NextUseTime;
        public double NextEvaluationTime;
        public readonly Dictionary<CombatMedicationGroup, double> GroupActiveUntil = new();
        public readonly Dictionary<string, double> MedicationActiveUntil = new(StringComparer.Ordinal);
    }

    private sealed class CombatMedicationDefinition
    {
        public string Name { get; }
        public string Key { get; }
        public CombatMedicationGroup Group { get; }
        public double EffectDurationSeconds { get; }
        public string[] ItemKeys { get; }
        public string[] BlockingAfflictionKeys { get; }

        public CombatMedicationDefinition(
            string name,
            CombatMedicationGroup group,
            double effectDurationSeconds,
            string[] itemKeys,
            string[] blockingAfflictionKeys = null)
        {
            Name = name;
            Key = NormalizeMedicalKey(name);
            Group = group;
            EffectDurationSeconds = Math.Max(effectDurationSeconds, 0.0);
            ItemKeys = (itemKeys ?? Array.Empty<string>())
                .Select(NormalizeMedicalKey)
                .Where(key => key.Length > 0)
                .ToArray();
            BlockingAfflictionKeys = (blockingAfflictionKeys ?? Array.Empty<string>())
                .Select(NormalizeMedicalKey)
                .Where(key => key.Length > 0)
                .ToArray();
        }
    }

    private readonly struct CombatAfflictionSnapshot
    {
        public Affliction Affliction { get; }
        public Limb Limb { get; }
        public float Percent { get; }
        public bool IsPresent => Affliction != null && Percent > 0f;

        public CombatAfflictionSnapshot(Affliction affliction, Limb limb, float percent)
        {
            Affliction = affliction;
            Limb = limb;
            Percent = percent;
        }
    }

    private sealed class CombatMedicalSnapshot
    {
        public readonly HashSet<string> ActiveAfflictionKeys = new(StringComparer.Ordinal);
        public CombatAfflictionSnapshot Bleeding;
        public CombatAfflictionSnapshot Burn;
        public CombatAfflictionSnapshot Damage;
        public CombatAfflictionSnapshot Bloodloss;
        public CombatAfflictionSnapshot Poison;
        public CombatAfflictionSnapshot HuskInfection;
        public CombatAfflictionSnapshot OpiateCrisis;
        public CombatAfflictionSnapshot Pressure;
        public bool IsTakingPressureDamage;
        public float PressureExposurePercent;
        public Item[] UsableMedicationItems = Array.Empty<Item>();
    }


    public const string ImplementationVersion = "hunt-v21-skill-precision-limb-targeting";

    public override Identifier Identifier { get; set; } = "hunt".ToIdentifier();
    public override bool AllowInAnySub => true;
    public override bool KeepDivingGearOn => true;
    public override bool AllowWhileHandcuffed => false;
    public override bool AllowAutomaticItemUnequipping => false;
    public override bool ForceRun => firearmPanicRetreating || firearmEmergencyMelee || interiorBackpedaling || exteriorFirearmBackpedaling;
    public override bool CanBeCompleted => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;
    public override bool PrioritizeIfSubObjectivesActive => true;
    public override bool AllowOutsideSubmarine => true;
    public override bool ConcurrentObjectives => true;

    public string OutcomeCode { get; private set; } = "watching";
    public string StatusText { get; private set; } = "Watching for enemies.";

    public const float DefaultSearchRadius = 6000f;
    public const float FireRange = 3000f;
    public const float MinimumMeleeHuntRadius = 700f;
    public const float ActivePriority = 110f;
    public const float TerminalPriority = 120f;
    public const float HoldPositionPriority = 110f;
    private const float SearchInterval = 0.20f;
    // Priority evaluation, the parent Act tick, concurrent approach conditions,
    // medication checks, and panic handling used to enumerate CharacterList and
    // repeat LOS/physics tests independently during the same frame. Keep one
    // authoritative perception sample for all of those consumers. Actual firing
    // still performs its own live muzzle/friendly-fire ray immediately before Use.
    private const double PerceptionRefreshIntervalSeconds = 0.10;
    private const double FireHoldLogIntervalSeconds = 1.0;
    private const double PrecisionAimRefreshIntervalSeconds = 0.10;
    private const float PrecisionAimMinimumWeaponsSkill = 50f;
    private const float PrecisionAimVulnerablePriorityWeaponsSkill = 70f;
    private const float PrecisionAimNeutralTolerance = 0.05f;
    private const float PrecisionAimHysteresisRatio = 0.85f;
    private const int PrecisionAimCandidateRayBudget = 2;
    private const float PrecisionAimMinimumTolerance = MathHelper.Pi / 120f;
    private const float PrecisionAimMaximumTolerance = MathHelper.Pi / 30f;
    private const float WeaponCheckInterval = 0.25f;
    private const float ApproachCloseEnough = FireRange * 0.92f;
    private const float InteriorApproachCloseEnough = 100f;
    // Existing HUNT distances are in Barotrauma display units: 200/400 here are
    // the requested 2 m panic trigger and 4 m release/backpedal spacing.
    private const float FirearmBackpedalDistance = 400f;
    private const float FirearmPanicRetreatStartDistance = 200f;
    private const float FirearmPanicRetreatStopDistance = 400f;
    private const float FirearmPanicRetreatHealthThreshold = 50f;
    private const float FirearmEmergencyMeleeRadius = 200f;
    private const float FirearmPanicRetreatFailureSeconds = 2f;
    private const float FirearmEmergencyMeleeWeaponPinSeconds = 3600f;
    private const float FirearmBackpedalSteerWeight = 4f;
    private const float FirearmPanicRetreatSteerWeight = 4f;
    private const float FirearmPanicRetreatScooterCheckInterval = 0.25f;
    private const float FirearmPanicRetreatScooterAimDistance = 1000f;
    private const float FirearmPanicRetreatAvoidLookAheadSim = 5f;
    private const float FirearmRetreatPathRefreshInterval = 0.35f;
    private const float FirearmRetreatPathThreatRefreshDistance = 150f;
    private const float FirearmRetreatPathWaypointReachedDistance = 80f;
    private const float FirearmRetreatPathBackpedalMaximumRouteDistance = 1200f;
    private const float FirearmRetreatPathPanicMaximumRouteDistance = 2200f;
    private const int FirearmRetreatPathBackpedalMaximumDepth = 10;
    private const int FirearmRetreatPathPanicMaximumDepth = 18;
    private const double FirearmRetreatPathUnreachableRetrySeconds = 2.0;
    private const float FirearmRetreatDoorRequestDistance = 120f;
    private const float FirearmRetreatDoorRequestInterval = 0.10f;
    private const float FirearmRetreatDoorInteractionInterval = 0.75f;
    private const float FirearmRetreatDoorDirectFallbackDelay = 1.0f;
    private const float FirearmRetreatDoorDirectFallbackInterval = 4.0f;
    private const float FirearmPanicRetreatCornerProbeDistance = 75f;
    private const float FirearmPanicRetreatResumeProbeDistance = 125f;
    private const float FirearmPanicRetreatProgressDistance = 30f;
    private const float FirearmPanicCorneredMinimumSeconds = 0.50f;
    private const float FirearmPanicEscapeClearSeconds = 0.35f;
    private const float FirearmPanicUnsafeShotBeforeMeleeSeconds = 0.25f;
    private const float InteriorMeleeDistance = 125f;
    private const float InteriorFloorHeightApproximation = 100f;
    private const float InteriorRoomEdgeMargin = 50f;
    private const float AimTolerance = MathHelper.PiOver4;
    private const double UnreachableRetrySeconds = 3.0;
    private const float HoldPositionTolerance = 75f;
    private const float HoldPositionFullSteerDistance = 500f;
    private const float CurrentDeadZone = 0.05f;
    private const float CurrentFeedForwardGain = 1.35f;
    private const float CurrentVelocityFeedbackGain = 0.45f;
    private const float CurrentCompensationMaxSteer = 4f;

    // Severity policy is expressed as a percentage of each affliction prefab's
    // own MaxStrength, so modded afflictions with non-100 maxima remain sane.
    // The supplied table does not define light/moderate/heavy cutoffs; HUNT uses
    // 5/25/50 percent, with the requested 50% triggers remaining exact.
    private const float CombatMedicationMinimumPercent = 5f;
    private const float CombatMedicationModeratePercent = 25f;
    private const float CombatMedicationHeavyPercent = 50f;
    private const float BroadSpectrumAntibioticsMaximumHuskPercent = 75f;
    private const double CombatMedicationIntervalSeconds = 3.0;
    private const double CombatMedicationEvaluationIntervalSeconds = 0.25;

    private static readonly ConditionalWeakTable<Character, CombatMedicationState> CombatMedicationStates = new();

    // EffectDurationSeconds follows the supplied medical-item table's duration
    // column. Named positive afflictions are checked as an additional live lock,
    // so a persistent buff cannot be overlapped after the listed course expires.
    private static readonly CombatMedicationDefinition BandageMedication = new(
        "Bandage", CombatMedicationGroup.WoundDressing, 20.0,
        new[] { "antibleeding1", "bandage" });
    private static readonly CombatMedicationDefinition PlastisealMedication = new(
        "Plastiseal", CombatMedicationGroup.WoundDressing, 10.0,
        new[] { "antibleeding2", "plastiseal" });
    private static readonly CombatMedicationDefinition AntibioticGlueMedication = new(
        "Antibiotic Glue", CombatMedicationGroup.WoundDressing, 2.0,
        new[] { "antibleeding3", "antibioticglue" });
    private static readonly CombatMedicationDefinition SalineMedication = new(
        "Saline", CombatMedicationGroup.BloodVolume, 10.0,
        new[] { "antibloodloss1", "saline" });
    private static readonly CombatMedicationDefinition BloodPackMedication = new(
        "Blood Pack", CombatMedicationGroup.BloodVolume, 15.0,
        new[] { "antibloodloss2", "bloodpack" });
    private static readonly CombatMedicationDefinition StabilozineMedication = new(
        "Stabilozine", CombatMedicationGroup.PoisonStabilizer, 1.0,
        new[] { "stabilozine" },
        new[] { "stabilozine" });
    private static readonly CombatMedicationDefinition BroadSpectrumAntibioticsMedication = new(
        "Broad-spectrum Antibiotics", CombatMedicationGroup.HuskAntibiotic, 60.0,
        new[] { "antibiotics", "broadspectrumantibiotics", "broadspectrumantibiotic" },
        new[] { "huskinfectionresistance" });
    private static readonly CombatMedicationDefinition OpiumMedication = new(
        "Opium", CombatMedicationGroup.OpiateAnalgesic, 25.0,
        new[] { "opium" });
    private static readonly CombatMedicationDefinition MorphineMedication = new(
        "Morphine", CombatMedicationGroup.OpiateAnalgesic, 20.0,
        new[] { "antidama1", "morphine" });
    private static readonly CombatMedicationDefinition FentanylMedication = new(
        "Fentanyl", CombatMedicationGroup.OpiateAnalgesic, 5.0,
        new[] { "antidama2", "fentanyl" });
    private static readonly CombatMedicationDefinition NaloxoneMedication = new(
        "Naloxone", CombatMedicationGroup.OpiateAntagonist, 30.0,
        new[] { "naloxone", "antinarc" });
    private static readonly CombatMedicationDefinition AnabolicSteroidsMedication = new(
        "Anabolic Steroids", CombatMedicationGroup.MeleePrimaryStimulant, 60.0,
        new[] { "steroids", "anabolicsteroids" },
        new[] { "vigor", "hyperactivity" });
    private static readonly CombatMedicationDefinition MethamphetamineMedication = new(
        "Methamphetamine", CombatMedicationGroup.MeleePrimaryStimulant, 30.0,
        new[] { "meth", "methamphetamine" },
        new[] { "vigor", "hyperactivity" });
    private static readonly CombatMedicationDefinition HyperzineMedication = new(
        "Hyperzine", CombatMedicationGroup.MeleePrimaryStimulant, 60.0,
        new[] { "hyperzine" },
        new[] { "vigor", "hyperactivity" });
    private static readonly CombatMedicationDefinition CombatStimulantMedication = new(
        "Combat Stimulant", CombatMedicationGroup.CombatStimulant, 5.0,
        new[] { "combatstimulant", "combatstim" },
        new[] { "combatstimulant" });
    private static readonly CombatMedicationDefinition PressureStabilizerMedication = new(
        "Pressure Stabilizer", CombatMedicationGroup.PressureStabilizer, 10.0,
        new[] { "pressurestabilizer" },
        new[] { "pressurestabilized" });


    private readonly float searchRadius;
    private readonly bool sentryMode;
    private readonly HuntMode huntMode;
    private readonly ushort guardedTargetId;
    private readonly Submarine holdSubmarine;
    private readonly Vector2 holdPosition;
    private readonly Vector2 holdPositionRelativeToSubmarine;
    private readonly Dictionary<Character, double> unreachableUntil = new();
    private readonly List<Character> unreachablePurgeScratch = new();
    private readonly HashSet<Character> closingReports = new();
    private readonly HashSet<Character> firingReports = new();
    private readonly HashSet<Item> meleeHeldBeforeCombat = new();
    private readonly List<PrecisionAfflictionProfile> precisionAfflictionProfiles = new();
    private static readonly FieldInfo CombatCheckWeaponsTimerField =
        typeof(AIObjectiveCombat).GetField("checkWeaponsTimer", BindingFlags.Instance | BindingFlags.NonPublic);

    private Character pursuitTarget;
    private Character firingTarget;
    private Character meleeTarget;
    private Character perceivedClosestThreat;
    private Character perceivedClosestVisibleThreat;
    private Character perceivedShootableEnemy;
    private Character perceivedShootableEnemyOutsideEmergencyRadius;
    private Character perceivedPursuitTarget;
    private Character perceivedMeleePursuitTarget;
    private double nextPerceptionRefreshTime;
    private bool perceptionInitialized;
    private Character lastFireHoldLogTarget;
    private string lastFireHoldLogReason = string.Empty;
    private double nextFireHoldLogTime;
    private Character precisionAimTarget;
    private Item precisionAimWeaponItem;
    private RangedWeapon precisionAimWeapon;
    private Projectile precisionAimProjectile;
    private Projectile precisionAimProfileProjectile;
    private Attack precisionAimProfileAttack;
    private Character precisionAimProfileTarget;
    private Limb precisionAimLimb;
    private PrecisionAimRegionKind precisionAimKind;
    private float precisionAimTolerance = PrecisionAimMaximumTolerance;
    private int precisionAimSkillTier;
    private double nextPrecisionAimRefreshTime;
    private Character lastPrecisionAimLogTarget;
    private Limb lastPrecisionAimLogLimb;
    private PrecisionAimRegionKind lastPrecisionAimLogKind;
    private double nextPrecisionAimLogTime;
    private AIObjectiveGoTo approachObjective;
    private AIObjectiveGoTo returnObjective;
    private HoldPositionTarget returnTarget;
    private AIObjectiveCombat meleeObjective;
    private Item firearm;
    private RangedWeapon rangedWeapon;
    private Item meleeWeapon;
    private float searchTimer;
    private float weaponCheckTimer;
    private bool hasUsableFirearm;
    private bool hasMeleeWeapon;
    private bool equippedFirearmByHunt;
    private bool finished;
    private bool pendingCannotFight;
    private bool guardDeathHandled;
    private bool meleeFallbackAnchorCaptured;
    private bool interiorBackpedaling;
    private bool exteriorFirearmBackpedaling;
    private FirearmRetreatPathMode firearmRetreatPathMode;
    private WayPoint firearmRetreatPathTarget;
    private WayPoint firearmRetreatPathFirstStep;
    private Character firearmRetreatPathThreat;
    private Vector2 firearmRetreatPathThreatPosition;
    private Vector2 firearmRetreatPathAwayDirection;
    private float firearmRetreatPathRefreshTimer;
    private readonly Dictionary<WayPoint, double> firearmRetreatPathUnreachableUntil = new();
    private Door firearmRetreatDoor;
    private Item firearmRetreatDoorItem;
    private readonly List<Controller> firearmRetreatDoorControls = new();
    private float firearmRetreatDoorRequestTimer;
    private float firearmRetreatDoorReadyElapsed;
    private float firearmRetreatDoorInteractionTimer;
    private float firearmRetreatDoorDirectFallbackTimer;
    private bool firearmPanicRetreating;
    private FirearmPanicState firearmPanicState;
    private Character firearmPanicRetreatTarget;
    private Item firearmPanicRetreatStoredFirearm;
    private bool firearmPanicRetreatStoredFirearmWasHeld;
    private bool firearmPanicRetreatStoredFirearmWasHuntEquipped;
    private Item firearmPanicRetreatScooter;
    private bool firearmPanicRetreatScooterEquippedByHunt;
    private float firearmPanicRetreatScooterCheckTimer;
    private float firearmPanicRetreatFailureTimer;
    private Vector2 firearmPanicRetreatProgressPosition;
    private float firearmPanicRetreatProgressSeparation;
    private float firearmPanicStateElapsed;
    private float firearmPanicEscapeClearTimer;
    private float firearmPanicUnsafeShotTimer;
    private bool firearmEmergencyMelee;
    private Item firearmEmergencyMeleeStoredFirearm;
    private bool firearmEmergencyMeleeStoredFirearmWasHeld;
    private bool firearmEmergencyMeleeStoredFirearmWasHuntEquipped;
    private bool firearmEmergencyMeleeWeaponPinFailureLogged;
    private bool removingMeleeObjective;
    private Submarine meleeFallbackSubmarine;
    private Vector2 meleeFallbackAnchor;

    public AIObjectiveHunt(
        Character character,
        AIObjectiveManager manager,
        float priorityModifier = 1f,
        float searchRadius = DefaultSearchRadius,
        HuntMode huntMode = HuntMode.Roaming,
        ushort guardedTargetId = 0)
        : base(character, manager, priorityModifier)
    {
        this.searchRadius = float.IsFinite(searchRadius) && searchRadius >= 0f
            ? searchRadius
            : DefaultSearchRadius;
        sentryMode = this.searchRadius <= 0f;
        this.huntMode = huntMode;
        this.guardedTargetId = guardedTargetId;
        holdSubmarine = character?.Submarine;
        holdPosition = character?.WorldPosition ?? Vector2.Zero;
        holdPositionRelativeToSubmarine = holdSubmarine == null
            ? holdPosition
            : holdPosition - holdSubmarine.Position;
        RefreshWeapons(tryReload: true);
        LogStep($"created version={ImplementationVersion} mode={huntMode} radius={this.searchRadius:0} sentry={sentryMode} fireRange={FireRange:0} hold={VecText(holdPosition)} guardId={guardedTargetId} {CharacterStateText()}");
    }

    public static bool HasFirearm(Character character)
    {
        if (character?.Inventory == null) { return false; }
        return character.Inventory.AllItems.Any(IsFirearm);
    }

    public static bool HasMeleeWeapon(Character character) => FindUsableMeleeWeapon(character) != null;

    public static string GetMeleeWeaponName(Character character) =>
        FindUsableMeleeWeapon(character)?.Name ?? string.Empty;

    private static Item FindUsableMeleeWeapon(Character character)
    {
        if (character?.Inventory == null) { return null; }
        foreach (Item item in character.Inventory.AllItems)
        {
            MeleeWeapon melee = item?.GetComponent<MeleeWeapon>();
            if (melee == null || item.Condition <= 0f || !item.IsInteractable(character) || melee.CombatPriority <= 0f) { continue; }
            return item;
        }
        return null;
    }

    public override float GetPriority()
    {
        if (finished)
        {
            Priority = 0f;
            return Priority;
        }

        RefreshWeapons(tryReload: true);
        if (IsGuardTargetDead())
        {
            Priority = TerminalPriority;
            return Priority;
        }
        pendingCannotFight = CannotContinueHunt();
        if (pendingCannotFight)
        {
            Priority = TerminalPriority;
            return Priority;
        }

        // HOLD_POSITION is an exclusive sentry duty. Keep it at the standard
        // active HUNT priority so the bot continues correcting drift while idle.
        if (huntMode == HuntMode.HoldPosition)
        {
            Priority = HoldPositionPriority;
            return Priority;
        }

        if (firearmEmergencyMelee)
        {
            Priority = ActivePriority;
            return Priority;
        }

        if (firearmPanicRetreating)
        {
            Priority = ActivePriority;
            return Priority;
        }

        // A point-blank contact must get an Act frame even when the ordinary
        // center-line firearm ray is blocked. This is where HUNT decides between
        // a damageable-limb shot, melee fallback, and conditional panic retreat.
        if (hasUsableFirearm &&
            FindClosestFirearmRetreatThreat(
                FirearmPanicRetreatStartDistance,
                requireVisible: true) != null)
        {
            Priority = ActivePriority;
            return Priority;
        }

        firingTarget = hasUsableFirearm ? FindClosestShootableEnemy() : null;
        if (firingTarget != null || FindClosestMeleePursuitTarget() != null)
        {
            Priority = ActivePriority;
            return Priority;
        }

        if (sentryMode)
        {
            Priority = GetCompanionFollowObjective() == null ? 65f : 0f;
            return Priority;
        }

        pursuitTarget = hasUsableFirearm ? FindClosestPursuitTarget() : FindClosestMeleePursuitTarget();
        Priority = pursuitTarget != null ? ActivePriority : 0f;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        IsCompleted = finished;
        return IsCompleted;
    }

    public override void Update(float deltaTime)
    {
        // AIObjective.TryComplete executes concurrent children before the parent Act().
        // Emergency melee therefore enforces its 2 m boundary here, before the child
        // gets another combat frame. Once there is no visible hostile inside 2 m,
        // finish the emergency melee phase and restore normal firearm behavior.
        if (!finished && !Abandon && firearmEmergencyMelee)
        {
            firearmPanicStateElapsed += Math.Max(deltaTime, 0f);
            Character emergencyThreat = FindClosestFirearmEmergencyMeleeThreat();
            if (emergencyThreat == null || !HasUsableEmergencyMeleeWeapon())
            {
                StopFirearmEmergencyMelee(restoreFirearm: true);
            }
            else if (meleeObjective == null || meleeTarget != emergencyThreat)
            {
                EngageFirearmEmergencyMelee(emergencyThreat);
            }
            else
            {
                PinFirearmEmergencyMeleeWeapon();
            }
        }

        // Tear down a normal melee child here as soon as its fallback becomes invalid
        // so it cannot get one more combat/steering frame after HUNT loses permission
        // to use melee (most importantly when the bot enters open water).
        if (!finished && !Abandon && meleeObjective != null && !IsMeleeObjectiveStillValid())
        {
            RemoveMeleeObjectiveAndHolster();
        }

        base.Update(deltaTime);
    }

    public override void Act(float deltaTime)
    {
        if (finished || Abandon) { return; }

        if (IsGuardTargetDead())
        {
            TransitionDeadGuardToHold();
            return;
        }

        searchTimer -= deltaTime;
        weaponCheckTimer -= deltaTime;
        if (weaponCheckTimer <= 0f)
        {
            weaponCheckTimer = WeaponCheckInterval;
            RefreshWeapons(tryReload: true);
            pendingCannotFight = CannotContinueHunt();
        }

        // Treatment is server-authoritative, non-blocking, inventory-limited,
        // and globally rate-limited to one item every three seconds. Urgent care
        // is allowed during combat; light wounds wait for a safe window.
        TryUseCombatSelfMedication();

        if (pendingCannotFight)
        {
            FinishCannotFight();
            return;
        }

        if (firearmEmergencyMelee)
        {
            Character emergencyThreat = FindClosestFirearmEmergencyMeleeThreat();
            if (emergencyThreat != null && HasUsableEmergencyMeleeWeapon())
            {
                RemoveApproachObjective();
                RemoveReturnObjective();
                EngageFirearmEmergencyMelee(emergencyThreat);
                PinFirearmEmergencyMeleeWeapon();
                return;
            }

            StopFirearmEmergencyMelee(restoreFirearm: true);
        }

        // Conditional panic spacing is evaluated before normal shooting. A visible
        // hostile strictly inside 2 m only starts full disengagement when the bot
        // is below 50% health, or has neither a safe shot nor a melee fallback.
        // Once active, the triggering threat remains latched through temporary LOS.
        if (hasUsableFirearm)
        {
            Character closeThreat = firearmPanicRetreating
                ? firearmPanicRetreatTarget
                : FindClosestFirearmRetreatThreat(FirearmPanicRetreatStartDistance, requireVisible: true);
            if (firearmPanicRetreating || closeThreat != null)
            {
                if (HandleFirearmPanicRetreat(closeThreat, deltaTime)) { return; }
            }
        }
        else if (firearmPanicRetreating)
        {
            StopFirearmPanicRetreat(restoreFirearm: false);
        }

        firingTarget = hasUsableFirearm ? FindClosestShootableEnemy() : null;
        if (firingTarget != null)
        {
            RemoveApproachObjective();
            RemoveReturnObjective();
            RemoveMeleeObjectiveAndHolster();
            FireAt(firingTarget, deltaTime);
            return;
        }

        ClearCombatInputs();
        HolsterHuntFirearm();

        Character meleeEnemy = CanUseMeleeFallback() ? FindClosestMeleePursuitTarget() : null;
        if (meleeEnemy != null)
        {
            RemoveApproachObjective();
            RemoveReturnObjective();
            EngageMelee(meleeEnemy);
            return;
        }
        if (meleeObjective != null && !IsMeleeObjectiveStillValid())
        {
            RemoveMeleeObjectiveAndHolster();
        }

        if (ForceCompanionFollow(deltaTime))
        {
            RemoveReturnObjective();
            StatusText = "Following and watching for enemies.";
            OutcomeCode = "watching";
            return;
        }

        if (sentryMode || huntMode == HuntMode.HoldPosition)
        {
            ReturnToHoldPositionWhenSafe(deltaTime);
            StatusText = "Holding position and watching for enemies.";
            OutcomeCode = "watching";
            return;
        }

        if (searchTimer <= 0f || !IsPursuitTargetValid(pursuitTarget))
        {
            searchTimer = SearchInterval;
            Character previous = pursuitTarget;
            pursuitTarget = hasUsableFirearm ? FindClosestPursuitTarget() : FindClosestMeleePursuitTarget();
            if (pursuitTarget != previous)
            {
                RemoveApproachObjective();
                LogStep($"pursuit target changed target={TargetText(pursuitTarget)} {CharacterStateText()}");
            }
        }

        if (pursuitTarget == null)
        {
            StatusText = "Watching for enemies.";
            OutcomeCode = "watching";
            return;
        }

        if (hasUsableFirearm)
        {
            QueueApproach(pursuitTarget);
        }
        else
        {
            EngageMelee(pursuitTarget);
        }
    }


    private bool TryUseCombatSelfMedication()
    {
        if (character == null || character.Removed || character.IsDead || character.IsUnconscious ||
            character.Inventory == null || character.CharacterHealth == null)
        {
            return false;
        }

        // AI objectives are authoritative on the server. Do not let a connected
        // client independently submit duplicate treatment events for the same bot.
        if (GameMain.NetworkMember != null && !GameMain.NetworkMember.IsServer) { return false; }

        CombatMedicationState medicationState = CombatMedicationStates.GetValue(
            character,
            _ => new CombatMedicationState());
        double now = Timing.TotalTime;
        if (now < medicationState.NextUseTime || now < medicationState.NextEvaluationTime) { return false; }
        medicationState.NextEvaluationTime = now + CombatMedicationEvaluationIntervalSeconds;

        CombatMedicalSnapshot medical = BuildCombatMedicalSnapshot();
        if (medical == null) { return false; }
        medical.UsableMedicationItems = CollectUsableCombatMedicationItems();
        if (medical.UsableMedicationItems.Length == 0) { return false; }

        bool opiateCrisis = medical.OpiateCrisis.Percent >= CombatMedicationHeavyPercent;
        bool naloxoneCourseActive = IsMedicationCourseActive(
            medicationState,
            NaloxoneMedication,
            now);
        Limb generalLimb = ResolveSelfTreatmentLimb(null);
        if (generalLimb == null) { return false; }

        // Immediate environmental/antidote triage. Pressure damage is driven
        // by Character.PressureTimer in vanilla, while the pressure affliction
        // is retained as a compatibility fallback for modded health systems.
        if (medical.IsTakingPressureDamage &&
            TryAdministerCombatMedication(
                PressureStabilizerMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Pressure.Limb),
                $"pressure damage/exposure {medical.PressureExposurePercent:0.#}%"))
        {
            return true;
        }
        if (opiateCrisis &&
            TryAdministerCombatMedication(
                NaloxoneMedication, medicationState, medical, generalLimb,
                $"opiate withdrawal/addiction/overdose {medical.OpiateCrisis.Percent:0.#}%"))
        {
            return true;
        }
        if (medical.Poison.IsPresent &&
            TryAdministerCombatMedication(
                StabilozineMedication, medicationState, medical, generalLimb,
                $"{medical.Poison.Affliction?.Prefab?.Identifier.Value ?? "poison"} {medical.Poison.Percent:0.#}%"))
        {
            return true;
        }

        // Life-threatening bleeding and blood-volume loss take precedence over
        // slower treatment courses, but all groups still honor their active locks.
        if (medical.Bleeding.Percent >= CombatMedicationHeavyPercent &&
            TryAdministerCombatMedication(
                AntibioticGlueMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Bleeding.Limb),
                $"heavy bleeding {medical.Bleeding.Percent:0.#}%"))
        {
            return true;
        }
        if (medical.Bloodloss.Percent >= CombatMedicationHeavyPercent &&
            TryAdministerCombatMedication(
                BloodPackMedication, medicationState, medical, generalLimb,
                $"heavy blood loss {medical.Bloodloss.Percent:0.#}%"))
        {
            return true;
        }

        // Treat Husk Infection immediately while broad-spectrum antibiotics can
        // still reduce it (<75%). The live resistance affliction blocks another
        // dose even after the 60-second application course expires.
        if (medical.HuskInfection.IsPresent &&
            medical.HuskInfection.Percent < BroadSpectrumAntibioticsMaximumHuskPercent &&
            TryAdministerCombatMedication(
                BroadSpectrumAntibioticsMedication, medicationState, medical, generalLimb,
                $"Husk Infection {medical.HuskInfection.Percent:0.#}%"))
        {
            return true;
        }

        if (!opiateCrisis && !naloxoneCourseActive &&
            medical.Damage.Percent >= CombatMedicationHeavyPercent &&
            TryAdministerCombatMedication(
                FentanylMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Damage.Limb),
                $"heavy damage {medical.Damage.Percent:0.#}%"))
        {
            return true;
        }

        // Moderate wound care remains available in combat.
        if (medical.Bleeding.Percent >= CombatMedicationModeratePercent &&
            TryAdministerCombatMedication(
                PlastisealMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Bleeding.Limb),
                $"moderate bleeding {medical.Bleeding.Percent:0.#}%"))
        {
            return true;
        }
        if (medical.Bloodloss.Percent >= CombatMedicationModeratePercent &&
            TryAdministerCombatMedication(
                SalineMedication, medicationState, medical, generalLimb,
                $"moderate blood loss {medical.Bloodloss.Percent:0.#}%"))
        {
            return true;
        }
        // Plastiseal is the highest burn treatment requested, so it also covers
        // burns above the moderate threshold.
        if (medical.Burn.Percent >= CombatMedicationModeratePercent &&
            TryAdministerCombatMedication(
                PlastisealMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Burn.Limb),
                $"moderate-or-worse burn {medical.Burn.Percent:0.#}%"))
        {
            return true;
        }
        if (!opiateCrisis && !naloxoneCourseActive &&
            medical.Damage.Percent >= CombatMedicationModeratePercent &&
            TryAdministerCombatMedication(
                MorphineMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Damage.Limb),
                $"medium damage {medical.Damage.Percent:0.#}%"))
        {
            return true;
        }

        // One primary melee stimulant (first available in the requested order)
        // may coexist with Combat Stimulant, but no two primary stimulants overlap.
        if (IsEngagingMeleeForMedication())
        {
            if (TryAdministerCombatMedication(
                    AnabolicSteroidsMedication, medicationState, medical, generalLimb,
                    "active melee engagement") ||
                TryAdministerCombatMedication(
                    MethamphetamineMedication, medicationState, medical, generalLimb,
                    "active melee engagement") ||
                TryAdministerCombatMedication(
                    HyperzineMedication, medicationState, medical, generalLimb,
                    "active melee engagement"))
            {
                return true;
            }
            if (TryAdministerCombatMedication(
                CombatStimulantMedication, medicationState, medical, generalLimb,
                "active melee engagement"))
            {
                return true;
            }
        }

        // Do not spend medication on small injuries while closing, firing,
        // retreating, or while a visible hostile is within firearm range.
        if (!IsSafeForLightSelfTreatment()) { return false; }

        if (medical.Bleeding.Percent >= CombatMedicationMinimumPercent &&
            TryAdministerCombatMedication(
                BandageMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Bleeding.Limb),
                $"safe light bleeding {medical.Bleeding.Percent:0.#}%"))
        {
            return true;
        }
        if (medical.Burn.Percent >= CombatMedicationMinimumPercent &&
            TryAdministerCombatMedication(
                BandageMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Burn.Limb),
                $"safe light burn {medical.Burn.Percent:0.#}%"))
        {
            return true;
        }
        if (!opiateCrisis && !naloxoneCourseActive &&
            medical.Damage.Percent >= CombatMedicationMinimumPercent &&
            TryAdministerCombatMedication(
                OpiumMedication, medicationState, medical,
                ResolveSelfTreatmentLimb(medical.Damage.Limb),
                $"safe light damage {medical.Damage.Percent:0.#}%"))
        {
            return true;
        }

        return false;
    }

    private CombatMedicalSnapshot BuildCombatMedicalSnapshot()
    {
        CharacterHealth health = character?.CharacterHealth;
        if (health == null) { return null; }

        var result = new CombatMedicalSnapshot();
        foreach (Affliction affliction in health.GetAllAfflictions())
        {
            if (affliction?.Prefab == null || affliction.Strength <= 0.001f) { continue; }

            string identifierKey = NormalizeMedicalKey(affliction.Prefab.Identifier.Value);
            string typeKey = NormalizeMedicalKey(affliction.Prefab.AfflictionType.Value);
            if (identifierKey.Length > 0) { result.ActiveAfflictionKeys.Add(identifierKey); }
            if (typeKey.Length > 0) { result.ActiveAfflictionKeys.Add(typeKey); }

            float maxStrength = Math.Max(affliction.Prefab.MaxStrength, 0.001f);
            float percent = MathHelper.Clamp(affliction.Strength / maxStrength * 100f, 0f, 100f);
            var candidate = new CombatAfflictionSnapshot(
                affliction,
                health.GetAfflictionLimb(affliction),
                percent);

            if (typeKey == "bleeding" || identifierKey == "bleeding")
            {
                result.Bleeding = StrongerAffliction(result.Bleeding, candidate);
            }
            if (typeKey == "burn" || identifierKey == "burn")
            {
                result.Burn = StrongerAffliction(result.Burn, candidate);
            }
            if (typeKey == "damage")
            {
                result.Damage = StrongerAffliction(result.Damage, candidate);
            }
            if (identifierKey == "bloodloss")
            {
                result.Bloodloss = StrongerAffliction(result.Bloodloss, candidate);
            }
            if (identifierKey == "morbusinepoisoning" ||
                identifierKey == "cyanidepoisoning" ||
                identifierKey == "sufforinpoisoning")
            {
                result.Poison = StrongerAffliction(result.Poison, candidate);
            }
            if (identifierKey == "huskinfection")
            {
                result.HuskInfection = StrongerAffliction(result.HuskInfection, candidate);
            }
            if (identifierKey == "opiatewithdrawal" ||
                identifierKey == "opiateaddiction" ||
                identifierKey == "opiateoverdose")
            {
                result.OpiateCrisis = StrongerAffliction(result.OpiateCrisis, candidate);
            }
            if (identifierKey == "pressure")
            {
                result.Pressure = StrongerAffliction(result.Pressure, candidate);
            }
        }

        // Vanilla starts applying pressure-caused organ damage once PressureTimer
        // passes 10% of PressureKillDelay. PressureTimer itself is a 0..100
        // exposure/implosion meter, so preserve it directly for diagnostics.
        float pressureDamageStart = Math.Max(health.PressureKillDelay, 0f) * 0.1f;
        bool timerIndicatesPressureDamage =
            !character.IsProtectedFromPressure &&
            (health.PressureKillDelay <= 0f
                ? character.PressureTimer > 0f
                : character.PressureTimer > pressureDamageStart);
        result.IsTakingPressureDamage = timerIndicatesPressureDamage || result.Pressure.IsPresent;
        result.PressureExposurePercent = Math.Max(
            result.Pressure.Percent,
            MathHelper.Clamp(character.PressureTimer, 0f, 100f));

        return result;
    }

    private static CombatAfflictionSnapshot StrongerAffliction(
        CombatAfflictionSnapshot current,
        CombatAfflictionSnapshot candidate) =>
        !current.IsPresent || candidate.Percent > current.Percent ? candidate : current;

    private bool TryAdministerCombatMedication(
        CombatMedicationDefinition medication,
        CombatMedicationState medicationState,
        CombatMedicalSnapshot medical,
        Limb targetLimb,
        string reason)
    {
        if (medication == null || medicationState == null || medical == null || targetLimb == null) { return false; }

        double now = Timing.TotalTime;
        if (now < medicationState.NextUseTime) { return false; }
        if (IsMedicationCourseActive(medicationState, medication, now)) { return false; }
        if (medicationState.GroupActiveUntil.TryGetValue(medication.Group, out double groupUntil) &&
            now < groupUntil)
        {
            return false;
        }
        foreach (string blockingAffliction in medication.BlockingAfflictionKeys)
        {
            if (medical.ActiveAfflictionKeys.Contains(blockingAffliction)) { return false; }
        }

        Item item = FindCombatMedicationItem(medication, medical.UsableMedicationItems);
        if (item == null) { return false; }

        string itemText = ItemText(item);
        float conditionBefore = item.Condition;
        try
        {
            item.ApplyTreatment(character, character, targetLimb);
        }
        catch (Exception ex)
        {
            LogFail(
                $"self-medication failed med={medication.Name} item={itemText} " +
                $"reason={reason} error={ex.Message}");
            return false;
        }

        double activeUntil = now + medication.EffectDurationSeconds;
        medicationState.NextUseTime = now + CombatMedicationIntervalSeconds;
        medicationState.GroupActiveUntil[medication.Group] = activeUntil;
        medicationState.MedicationActiveUntil[medication.Key] = activeUntil;

        LogStep(
            $"self-medication used med={medication.Name} group={medication.Group} " +
            $"duration={medication.EffectDurationSeconds:0.#}s nextMedIn={CombatMedicationIntervalSeconds:0.#}s " +
            $"targetLimb={targetLimb} conditionBefore={conditionBefore:0.#} " +
            $"item={itemText} reason={reason}");
        return true;
    }

    private static bool IsMedicationCourseActive(
        CombatMedicationState medicationState,
        CombatMedicationDefinition medication,
        double now)
    {
        return medicationState != null && medication != null &&
               medicationState.MedicationActiveUntil.TryGetValue(medication.Key, out double activeUntil) &&
               now < activeUntil;
    }

    private Item FindCombatMedicationItem(
        CombatMedicationDefinition medication,
        IReadOnlyList<Item> usableItems)
    {
        if (medication == null || usableItems == null) { return null; }

        Item selected = null;
        foreach (Item item in usableItems)
        {
            if (item == null || item.Removed || item.Condition <= 0f || item.Prefab == null) { continue; }

            string identifierKey = NormalizeMedicalKey(item.Prefab.Identifier.Value);
            string nameKey = NormalizeMedicalKey(item.Name);
            if (!medication.ItemKeys.Contains(identifierKey) &&
                !medication.ItemKeys.Contains(nameKey))
            {
                continue;
            }

            // Consume the lowest-condition usable stack/item first, which preserves
            // full multi-use supplies such as Antibiotic Glue where possible.
            if (selected == null || item.Condition < selected.Condition)
            {
                selected = item;
            }
        }
        return selected;
    }

    private Item[] CollectUsableCombatMedicationItems() =>
        EnumerateCombatMedicationInventoryItems()
            .Where(item =>
                item != null && !item.Removed && item.Condition > 0f && item.Prefab != null &&
                item.UseInHealthInterface && item.IsInteractable(character))
            .ToArray();

    private IEnumerable<Item> EnumerateCombatMedicationInventoryItems()
    {
        if (character?.Inventory == null) { yield break; }

        var seen = new HashSet<Item>();
        var pending = new Queue<Item>();
        foreach (Item item in character.Inventory.AllItems)
        {
            if (item != null) { pending.Enqueue(item); }
        }

        while (pending.Count > 0)
        {
            Item item = pending.Dequeue();
            if (item == null || !seen.Add(item)) { continue; }
            yield return item;

            if (item.OwnInventory == null) { continue; }
            foreach (Item nested in item.OwnInventory.AllItems)
            {
                if (nested != null && !seen.Contains(nested)) { pending.Enqueue(nested); }
            }
        }
    }

    private Limb ResolveSelfTreatmentLimb(Limb preferredLimb)
    {
        if (preferredLimb != null) { return preferredLimb; }
        if (character?.AnimController?.MainLimb != null) { return character.AnimController.MainLimb; }
        return character?.AnimController?.Limbs?.FirstOrDefault(limb => limb != null);
    }

    private bool IsEngagingMeleeForMedication()
    {
        if (firearmEmergencyMelee) { return true; }
        if (meleeObjective != null && !meleeObjective.Abandon && !meleeObjective.IsCompleted && meleeTarget != null)
        {
            return true;
        }
        return !hasUsableFirearm && CanUseMeleeFallback() && FindClosestMeleePursuitTarget() != null;
    }

    private bool IsSafeForLightSelfTreatment()
    {
        if (firearmPanicRetreating || firearmEmergencyMelee || meleeObjective != null ||
            approachObjective != null || interiorBackpedaling || exteriorFirearmBackpedaling ||
            firingTarget != null)
        {
            return false;
        }

        RefreshPerceptionIfDue();
        return !CachedThreatValid(
            perceivedClosestVisibleThreat,
            FireRange,
            excludeHandcuffed: true,
            includeBoundary: true);
    }

    private static string NormalizeMedicalKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return string.Empty; }
        char[] buffer = new char[value.Length];
        int count = 0;
        foreach (char c in value)
        {
            if (!char.IsLetterOrDigit(c)) { continue; }
            buffer[count++] = char.ToLowerInvariant(c);
        }
        return count == 0 ? string.Empty : new string(buffer, 0, count);
    }

    private void FireAt(Character enemy, float deltaTime)
    {
        if (enemy == null || !hasUsableFirearm || firearm == null || rangedWeapon == null) { return; }

        // Re-check at the firing point: movement/selection can change within a
        // frame, and the gun must never remain aimed inside the 2 m panic radius.
        if (HandleFirearmPanicRetreat(enemy, deltaTime)) { return; }

        EquipFirearm();

        if (rangedWeapon.IsEmpty(character))
        {
            if (!TryReload(firearm, rangedWeapon))
            {
                RefreshWeapons(tryReload: true);
                if (!hasUsableFirearm) { return; }
            }
        }

        BackpedalFromFirearmThreats(enemy, deltaTime);
        float weaponsSkill = Math.Max(0f, character.GetSkillLevel(Tags.WeaponsSkill));
        bool hasPrecisionAim = TryGetPrecisionAimSolution(
            firearm,
            rangedWeapon,
            enemy,
            weaponsSkill,
            out Limb precisionLimb,
            out PrecisionAimRegionKind precisionKind,
            out float precisionTolerance,
            out bool precisionRayValidatedNow);
        if (hasPrecisionAim)
        {
            Vector2 precisionAimPosition = precisionLimb.WorldPosition;
            AimAtWorldPosition(precisionAimPosition);
            if (!IsGunPointedAtPosition(
                    firearm,
                    rangedWeapon,
                    precisionAimPosition,
                    precisionTolerance))
            {
                character.ClearInput(InputType.Shoot);
                StatusText = precisionKind == PrecisionAimRegionKind.Vulnerable
                    ? $"Aligning on a vulnerable part of {enemy.DisplayName}."
                    : $"Aligning on an exposed part of {enemy.DisplayName}.";
                if (AI_NPCs.Plugin.IsLuaDebugCombatOrdersEnabled())
                {
                    LogFireHold(
                        enemy,
                        $"live:aligning-{PrecisionAimKindText(precisionKind)}-limb={precisionLimb.Name}");
                }
                return;
            }

            // A candidate ray performed by this refresh is already the live safety
            // ray for this frame. Reused cache entries get exactly one fresh ray
            // immediately before Use, replacing rather than duplicating the center ray.
            bool precisionShotClear = precisionRayValidatedNow ||
                HasClearShotPathToExactLimb(firearm, rangedWeapon, enemy, precisionLimb);
            if (precisionShotClear)
            {
                StatusText = precisionKind == PrecisionAimRegionKind.Vulnerable
                    ? $"Firing at a vulnerable part of {enemy.DisplayName}."
                    : $"Firing at an exposed part of {enemy.DisplayName}.";
                OutcomeCode = "engaging";
                ReportFiring(enemy);
                character.SetInput(InputType.Shoot, hit: false, held: true);
                rangedWeapon.Use(deltaTime, character);
                return;
            }

            // Do not immediately rescan all limbs when a moving body or friendly
            // invalidates a cached solution. Fall back to center for this frame and
            // wait for the bounded 10 Hz selector before trying precision again.
            SuppressPrecisionAimUntilNextRefresh();
        }

        bool centerShot = HasClearShotPath(firearm, enemy);
        Limb aimLimb = null;
        if (!centerShot &&
            !TryFindSafeDamageableLimbShot(firearm, rangedWeapon, enemy, out aimLimb))
        {
            AimAt(enemy);
            character.ClearInput(InputType.Shoot);
            StatusText = "Holding fire: no friendly-safe shot is exposed.";
            LogFireHold(enemy, "live:no-friendly-safe-center-or-limb-ray");
            return;
        }

        Vector2 aimPosition = aimLimb?.WorldPosition ?? enemy.WorldPosition;
        AimAtWorldPosition(aimPosition);
        if (!IsGunPointedAtPosition(firearm, rangedWeapon, aimPosition))
        {
            character.ClearInput(InputType.Shoot);
            StatusText = aimLimb == null
                ? $"Aligning on {enemy.DisplayName}."
                : $"Aligning on an exposed limb of {enemy.DisplayName}.";
            if (AI_NPCs.Plugin.IsLuaDebugCombatOrdersEnabled())
            {
                LogFireHold(
                    enemy,
                    aimLimb == null
                        ? "live:aligning-center"
                        : $"live:aligning-limb={aimLimb.Name}");
            }
            return;
        }

        StatusText = $"Firing at {enemy.DisplayName}.";
        OutcomeCode = "engaging";
        ReportFiring(enemy);
        character.SetInput(InputType.Shoot, hit: false, held: true);
        rangedWeapon.Use(deltaTime, character);
    }

    private Character FindClosestFirearmRetreatThreat(float radius, bool requireVisible)
    {
        if (character == null || radius <= 0f) { return null; }
        RefreshPerceptionIfDue();
        Character candidate = requireVisible
            ? perceivedClosestVisibleThreat
            : perceivedClosestThreat;
        return CachedThreatValid(candidate, radius, excludeHandcuffed: true)
            ? candidate
            : null;
    }

    private bool ShouldUseFirearmPanicRetreat(
        Character threat,
        out bool hasClearShot,
        out bool hasMeleeFallback,
        out string reason)
    {
        hasClearShot = false;
        hasMeleeFallback = false;
        reason = string.Empty;
        if (character == null || threat == null || !IsEnvironmentEligible(threat))
        {
            return false;
        }

        // Strictly below 50%: exactly 50% keeps the normal gun/melee response.
        if (character.HealthPercentage < FirearmPanicRetreatHealthThreshold)
        {
            reason = $"health={character.HealthPercentage:0.0}%";
            return true;
        }

        hasMeleeFallback = HasUsableEmergencyMeleeWeapon();
        hasClearShot = HasSafeFirearmPanicShotAt(threat);
        if (!hasClearShot && !hasMeleeFallback)
        {
            reason = "no-clear-shot-no-melee";
            return true;
        }

        return false;
    }

    private bool HasSafeFirearmPanicShotAt(Character threat)
    {
        if (threat == null ||
            !hasUsableFirearm ||
            firearm == null ||
            rangedWeapon == null ||
            character == null ||
            !character.CanSeeTarget(threat))
        {
            return false;
        }

        // Do not tear down a working swimming scooter just to probe a hypothetical
        // muzzle ray. With no melee weapon, that state remains a valid panic until
        // the scooter retreat ends or reaches the normal 4 m release distance.
        if (firearmPanicRetreatScooter != null &&
            character.HasEquippedItem(firearmPanicRetreatScooter))
        {
            return false;
        }

        EquipFirearm();
        RestorePanicRetreatFirearmOwnership();
        if (!character.HeldItems.Contains(firearm)) { return false; }

        if (rangedWeapon.IsEmpty(character) && !TryReload(firearm, rangedWeapon))
        {
            return false;
        }

        return TryFindSafeDamageableLimbShot(
            firearm,
            rangedWeapon,
            threat,
            out _);
    }

    private bool HandleSuppressedFirearmPanic(
        Character threat,
        bool hasClearShot,
        bool hasMeleeFallback,
        float deltaTime)
    {
        if (firearmPanicRetreating)
        {
            StopFirearmPanicRetreat(restoreFirearm: true);
        }

        if (hasClearShot)
        {
            BackpedalFromFirearmThreats(threat, deltaTime);
            if (TryHandleFirearmPanicShot(threat, deltaTime))
            {
                return true;
            }
        }

        if (hasMeleeFallback)
        {
            Character meleeThreat = FindClosestFirearmEmergencyMeleeThreat();
            if (meleeThreat != null)
            {
                StartFirearmEmergencyMelee(meleeThreat);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Conditional armed firearm disengagement with hysteresis. A visible hostile
    /// inside 2 m starts retreat only below 50% health, or when the bot has neither
    /// a friendly-safe muzzle ray nor a usable melee fallback. The latch releases
    /// at 4 m. Walking and unaided swimming retain the firearm; it is stowed only
    /// while a swimming bot is actually operating a scooter.
    /// </summary>
    private bool HandleFirearmPanicRetreat(Character threat, float deltaTime)
    {
        if (!hasUsableFirearm || character == null)
        {
            if (firearmPanicRetreating) { StopFirearmPanicRetreat(restoreFirearm: false); }
            return false;
        }

        if (!firearmPanicRetreating)
        {
            if (threat == null || !IsEnvironmentEligible(threat)) { return false; }
            float startDistanceSq = FirearmPanicRetreatStartDistance * FirearmPanicRetreatStartDistance;
            if (Vector2.DistanceSquared(character.WorldPosition, threat.WorldPosition) >= startDistanceSq) { return false; }
        }

        if (threat != null && IsEnvironmentEligible(threat))
        {
            bool shouldPanic = ShouldUseFirearmPanicRetreat(
                threat,
                out bool hasClearShot,
                out bool hasMeleeFallback,
                out string panicReason);
            if (!shouldPanic)
            {
                return HandleSuppressedFirearmPanic(
                    threat,
                    hasClearShot,
                    hasMeleeFallback,
                    deltaTime);
            }

            if (!firearmPanicRetreating)
            {
                StartFirearmPanicRetreat(threat, panicReason);
            }
        }

        // Keep the original panic target latched through temporary LOS breaks.
        // Other hostiles can become the steering threat only while visible; they
        // don't discard the original latch until it has actually reached 4 m.
        Character latched = firearmPanicRetreatTarget;
        Character latchedInBand = null;
        float latchedDistanceSq = FirearmPanicRetreatStopDistance * FirearmPanicRetreatStopDistance;
        if (latched != null && IsEnvironmentEligible(latched) && !latched.IsHandcuffed)
        {
            float candidateDistanceSq = Vector2.DistanceSquared(character.WorldPosition, latched.WorldPosition);
            if (candidateDistanceSq < latchedDistanceSq)
            {
                latchedInBand = latched;
                latchedDistanceSq = candidateDistanceSq;
            }
        }

        Character visibleThreat = FindClosestFirearmRetreatThreat(
            FirearmPanicRetreatStopDistance, requireVisible: true);
        Character steeringThreat = latchedInBand;
        if (visibleThreat != null)
        {
            float visibleDistanceSq = Vector2.DistanceSquared(character.WorldPosition, visibleThreat.WorldPosition);
            if (steeringThreat == null || visibleDistanceSq < latchedDistanceSq)
            {
                steeringThreat = visibleThreat;
            }
        }

        if (steeringThreat == null)
        {
            StopFirearmPanicRetreat(restoreFirearm: true);
            return false;
        }

        // Once the original latch clears 4 m, a still-close visible threat becomes
        // the new latch; otherwise preserve the original hysteresis target.
        if (latchedInBand == null)
        {
            firearmPanicRetreatTarget = steeringThreat;
        }

        // Corner detection is only relevant while a visible hostile remains inside
        // the original 2 m danger radius. Progress is measured independently below;
        // walking in place against a wall therefore reaches the cornered gun state,
        // while real movement or increasing separation resets the failure timer.
        Character emergencyThreat = FindClosestFirearmEmergencyMeleeThreat();

        RemoveApproachObjective();
        RemoveReturnObjective();
        if (meleeObjective != null) { RemoveMeleeObjectiveAndHolster(); }
        ClearFireInputs();

        Vector2 away = character.WorldPosition - steeringThreat.WorldPosition;
        if (away.LengthSquared() < 0.0001f)
        {
            away = character.AnimController?.TargetDir == Direction.Left
                ? Vector2.UnitX
                : -Vector2.UnitX;
        }
        else
        {
            away.Normalize();
        }

        if (firearmPanicState == FirearmPanicState.CorneredGun)
        {
            return HandleCorneredFirearmPanic(emergencyThreat, away, deltaTime);
        }

        // Indoors, feed the escape destination into the same path steering used by
        // vanilla AIObjectiveGoTo. IndoorsSteeringManager then negotiates waypoint
        // doors and their correct-side controls while HUNT owns the combat policy.
        bool usingDoorPath = TrySteerInteriorFirearmRetreat(
            steeringThreat,
            away,
            FirearmRetreatPathMode.Panic,
            deltaTime,
            out Vector2 pathTravelDirection);

        bool usingScooter = false;
        bool inWater = character.AnimController?.InWater == true;
        bool firearmHandsClear = false;
        if (inWater && HasPanicRetreatScooterCandidate())
        {
            // Scooter propulsion owns Aim+Shoot and both hands. Walking retreats
            // never enter this branch, and swimming without a working scooter
            // redraws the firearm later in this frame.
            firearmHandsClear = StowFirearmForPanicRetreat() &&
                                 !character.HeldItems.Any(IsFirearm);
        }
        if (usingDoorPath)
        {
            HumanAIController.AutoFaceMovement = true;
            if (firearmHandsClear && inWater)
            {
                usingScooter = TryUseScooterForPanicRetreat(
                    pathTravelDirection,
                    deltaTime,
                    preservePathSteering: true);
            }
            if (!usingScooter)
            {
                HolsterPanicRetreatScooterIfOwned();
            }
        }
        else
        {
            usingScooter = firearmHandsClear &&
                           inWater &&
                           TryUseScooterForPanicRetreat(
                               away,
                               deltaTime,
                               preservePathSteering: false);
            if (!usingScooter)
            {
                HolsterPanicRetreatScooterIfOwned();
                character.ReleaseSecondaryItem();
                HumanAIController.AutoFaceMovement = true;
                SteeringManager?.Reset();

                Vector2 steering = away;
                if (character.AnimController?.InWater != true && !character.IsClimbing)
                {
                    // On foot, commit to a horizontal sprint rather than trying to
                    // steer vertically through floors. Ladders keep the full vector.
                    steering = new Vector2(Math.Sign(away.X), 0f);
                    if (steering.X == 0f)
                    {
                        steering.X = Rand.Value() > 0.5f ? 1f : -1f;
                    }
                }

                SteeringManager?.SteeringManual(deltaTime, steering * FirearmPanicRetreatSteerWeight);
                if (inWater)
                {
                    SteeringManager?.SteeringAvoid(
                        deltaTime,
                        FirearmPanicRetreatAvoidLookAheadSim,
                        weight: FirearmPanicRetreatSteerWeight);
                }
            }
        }

        bool hasSafeFirearmSolution = false;
        if (!usingScooter)
        {
            HolsterPanicRetreatScooterIfOwned();
            hasSafeFirearmSolution = TryHandleFirearmPanicShot(
                emergencyThreat ?? steeringThreat,
                deltaTime);
        }

        if (emergencyThreat != null)
        {
            UpdateFirearmPanicRetreatProgress(emergencyThreat, deltaTime);
            Vector2 actualRetreatDirection = usingDoorPath
                ? pathTravelDirection
                : away;
            bool immediatelyBlocked = IsFirearmPanicRetreatImmediatelyBlocked(
                actualRetreatDirection,
                out Body retreatBlocker);
            if (immediatelyBlocked ||
                firearmPanicRetreatFailureTimer >= FirearmPanicRetreatFailureSeconds)
            {
                string reason = immediatelyBlocked
                    ? $"blocker={retreatBlocker?.UserData?.GetType().Name ?? "physics-body"}"
                    : $"no-progress={firearmPanicRetreatFailureTimer:0.00}s";
                EnterCorneredFirearmPanic(
                    emergencyThreat,
                    actualRetreatDirection,
                    reason,
                    hasSafeFirearmSolution);
            }
        }
        else
        {
            ResetFirearmPanicRetreatProgress(steeringThreat);
        }

        if (firearmPanicState == FirearmPanicState.CorneredGun)
        {
            StatusText = hasSafeFirearmSolution
                ? $"Cornered by {emergencyThreat?.DisplayName ?? steeringThreat.DisplayName}; firing from position."
                : $"Cornered by {emergencyThreat?.DisplayName ?? steeringThreat.DisplayName}; seeking a safe shot.";
            OutcomeCode = hasSafeFirearmSolution
                ? "firearm_cornered_engaging"
                : "firearm_cornered_aiming";
            return true;
        }

        StatusText = $"Too close to {steeringThreat.DisplayName}; retreating to firearm distance.";
        OutcomeCode = usingScooter
            ? "firearm_retreating_scooter"
            : usingDoorPath
                ? "firearm_retreating_path"
                : hasSafeFirearmSolution
                    ? "firearm_retreating_armed"
                    : "firearm_retreating";
        return true;
    }

    private bool HandleCorneredFirearmPanic(
        Character emergencyThreat,
        Vector2 preferredAwayDirection,
        float deltaTime)
    {
        float elapsed = Math.Max(deltaTime, 0f);
        firearmPanicStateElapsed += elapsed;
        StopFirearmBackpedal();
        ClearFirearmRetreatPath(FirearmRetreatPathMode.Panic);
        ResetFirearmRetreatDoorOpener();
        HolsterPanicRetreatScooterIfOwned();
        SteeringManager?.Reset();

        bool escapeBlocked = IsFirearmPanicRetreatImmediatelyBlocked(
            preferredAwayDirection,
            out _,
            FirearmPanicRetreatResumeProbeDistance);
        firearmPanicEscapeClearTimer = escapeBlocked
            ? 0f
            : firearmPanicEscapeClearTimer + elapsed;

        bool hasSafeFirearmSolution = TryHandleFirearmPanicShot(
            emergencyThreat ?? firearmPanicRetreatTarget,
            deltaTime);
        if (emergencyThreat == null || hasSafeFirearmSolution)
        {
            firearmPanicUnsafeShotTimer = 0f;
        }
        else
        {
            firearmPanicUnsafeShotTimer += elapsed;
        }

        if (firearmPanicStateElapsed >= FirearmPanicCorneredMinimumSeconds &&
            firearmPanicEscapeClearTimer >= FirearmPanicEscapeClearSeconds)
        {
            firearmPanicState = FirearmPanicState.Retreating;
            firearmPanicStateElapsed = 0f;
            firearmPanicEscapeClearTimer = 0f;
            firearmPanicUnsafeShotTimer = 0f;
            ResetFirearmPanicRetreatProgress(emergencyThreat ?? firearmPanicRetreatTarget);
            LogStep(
                $"firearm panic retreat resumed after clear escape " +
                $"clear={FirearmPanicEscapeClearSeconds:0.00}s " +
                $"probe={FirearmPanicRetreatResumeProbeDistance:0} " +
                $"target={TargetText(emergencyThreat ?? firearmPanicRetreatTarget)}");
            StatusText = "Escape route is clear; resuming armed retreat.";
            OutcomeCode = "firearm_retreat_resuming";
            return true;
        }

        if (emergencyThreat != null &&
            firearmPanicStateElapsed >= FirearmPanicCorneredMinimumSeconds &&
            firearmPanicUnsafeShotTimer >= FirearmPanicUnsafeShotBeforeMeleeSeconds &&
            HasUsableEmergencyMeleeWeapon())
        {
            StartFirearmEmergencyMelee(emergencyThreat);
            return true;
        }

        StatusText = hasSafeFirearmSolution
            ? $"Cornered by {emergencyThreat?.DisplayName ?? firearmPanicRetreatTarget?.DisplayName}; firing from position."
            : $"Cornered by {emergencyThreat?.DisplayName ?? firearmPanicRetreatTarget?.DisplayName}; seeking a safe shot.";
        OutcomeCode = hasSafeFirearmSolution
            ? "firearm_cornered_engaging"
            : "firearm_cornered_aiming";
        return true;
    }

    private void EnterCorneredFirearmPanic(
        Character threat,
        Vector2 retreatDirection,
        string reason,
        bool hadSafeFirearmSolution)
    {
        if (firearmPanicState == FirearmPanicState.CorneredGun) { return; }

        firearmPanicState = FirearmPanicState.CorneredGun;
        firearmPanicStateElapsed = 0f;
        firearmPanicEscapeClearTimer = 0f;
        firearmPanicUnsafeShotTimer = 0f;
        firearmPanicRetreatFailureTimer = FirearmPanicRetreatFailureSeconds;
        StopFirearmBackpedal();
        ClearFirearmRetreatPath(FirearmRetreatPathMode.Panic);
        SteeringManager?.Reset();
        LogStep(
            $"firearm panic retreat cornered-gun entered target={TargetText(threat)} " +
            $"reason={reason} safeShot={hadSafeFirearmSolution} " +
            $"direction=({retreatDirection.X:0.00},{retreatDirection.Y:0.00})");
    }

    private void UpdateFirearmPanicRetreatProgress(Character threat, float deltaTime)
    {
        if (threat == null)
        {
            ResetFirearmPanicRetreatProgress(null);
            return;
        }

        float separation = Vector2.Distance(character.WorldPosition, threat.WorldPosition);
        bool moved = Vector2.DistanceSquared(
            character.WorldPosition,
            firearmPanicRetreatProgressPosition) >=
            FirearmPanicRetreatProgressDistance * FirearmPanicRetreatProgressDistance;
        bool gainedSeparation =
            separation - firearmPanicRetreatProgressSeparation >=
            FirearmPanicRetreatProgressDistance;
        if (moved || gainedSeparation)
        {
            firearmPanicRetreatProgressPosition = character.WorldPosition;
            firearmPanicRetreatProgressSeparation = separation;
            firearmPanicRetreatFailureTimer = 0f;
            return;
        }

        firearmPanicRetreatFailureTimer += Math.Max(deltaTime, 0f);
    }

    private void ResetFirearmPanicRetreatProgress(Character threat)
    {
        firearmPanicRetreatProgressPosition = character?.WorldPosition ?? Vector2.Zero;
        firearmPanicRetreatProgressSeparation = threat == null || character == null
            ? 0f
            : Vector2.Distance(character.WorldPosition, threat.WorldPosition);
        firearmPanicRetreatFailureTimer = 0f;
    }

    /// <summary>
    /// Detects a solid obstacle immediately behind the bot in the direction that
    /// this frame's retreat steering actually selected. The probe is deliberately
    /// short: it recognizes a real corner without treating a more distant wall as
    /// proof that the path cannot turn around it. An exact door on the active path
    /// is exempt so the route-bound door opener keeps control of that case.
    /// </summary>
    private bool IsFirearmPanicRetreatImmediatelyBlocked(
        Vector2 retreatDirection,
        out Body blocker,
        float probeDistance = FirearmPanicRetreatCornerProbeDistance)
    {
        blocker = null;
        if (character?.CurrentHull == null ||
            character.AnimController == null ||
            retreatDirection.LengthSquared() < 0.0001f)
        {
            return false;
        }

        if (character.AnimController.InWater != true && !character.IsClimbing)
        {
            retreatDirection = new Vector2(Math.Sign(retreatDirection.X), 0f);
            if (retreatDirection.X == 0f) { return false; }
        }
        else
        {
            retreatDirection.Normalize();
        }

        Vector2 start = character.SimPosition;
        Vector2 end = start + ConvertUnits.ToSimUnits(
            retreatDirection * Math.Max(probeDistance, 0f));
        blocker = Submarine.PickBody(
            start,
            end,
            ignoredBodies: character.AnimController.LimbBodies,
            collisionCategory:
                Physics.CollisionWall |
                Physics.CollisionItemBlocking,
            ignoreSensors: true,
            allowInsideFixture: true);

        return blocker != null &&
               !IsExpectedFirearmRetreatDoorBlocker(blocker);
    }

    private bool IsExpectedFirearmRetreatDoorBlocker(Body blocker)
    {
        if (blocker == null) { return false; }

        SteeringPath path = PathSteering?.CurrentPath;
        return BodyBelongsToDoor(blocker, firearmRetreatDoor) ||
               BodyBelongsToDoor(
                   blocker,
                   firearmRetreatPathFirstStep?.ConnectedDoor) ||
               BodyBelongsToDoor(blocker, path?.CurrentNode?.ConnectedDoor) ||
               BodyBelongsToDoor(blocker, path?.NextNode?.ConnectedDoor);
    }

    private static bool BodyBelongsToDoor(Body body, Door door)
    {
        Item doorItem = door?.Item;
        return body != null &&
               doorItem != null &&
               !doorItem.Removed &&
               (body == doorItem.body?.FarseerBody ||
                ReferenceEquals(body.UserData, doorItem) ||
                ReferenceEquals(body.UserData, door));
    }

    private void StartFirearmPanicRetreat(Character threat, string reason)
    {
        if (firearmPanicRetreating) { return; }
        firearmPanicRetreating = true;
        firearmPanicState = FirearmPanicState.Retreating;
        firearmPanicRetreatTarget = threat;
        firearmPanicRetreatScooterCheckTimer = 0f;
        firearmPanicStateElapsed = 0f;
        firearmPanicEscapeClearTimer = 0f;
        firearmPanicUnsafeShotTimer = 0f;
        firearmPanicRetreatScooter = null;
        firearmPanicRetreatScooterEquippedByHunt = false;

        firearmPanicRetreatStoredFirearm = firearm;
        firearmPanicRetreatStoredFirearmWasHeld =
            firearmPanicRetreatStoredFirearm != null &&
            character?.HeldItems.Contains(firearmPanicRetreatStoredFirearm) == true;
        firearmPanicRetreatStoredFirearmWasHuntEquipped = equippedFirearmByHunt;

        ClearCombatInputs();
        ResetFirearmPanicRetreatProgress(threat);
        LogStep(
            $"firearm panic retreat started target={TargetText(threat)} " +
            $"reason={reason} " +
            $"start={FirearmPanicRetreatStartDistance:0} stop={FirearmPanicRetreatStopDistance:0} " +
            CharacterStateText());
    }

    private void StopFirearmPanicRetreat(bool restoreFirearm)
    {
        if (!firearmPanicRetreating &&
            firearmPanicRetreatScooter == null &&
            firearmRetreatPathMode != FirearmRetreatPathMode.Panic)
        {
            return;
        }

        Character oldTarget = firearmPanicRetreatTarget;
        ClearCombatInputs();
        HolsterPanicRetreatScooterIfOwned();
        ClearFirearmRetreatPath(FirearmRetreatPathMode.Panic);
        SteeringManager?.Reset();

        if (restoreFirearm &&
            firearmPanicRetreatStoredFirearmWasHeld &&
            firearmPanicRetreatStoredFirearm != null &&
            !firearmPanicRetreatStoredFirearm.Removed &&
            character?.Inventory != null &&
            character.Inventory.AllItems.Contains(firearmPanicRetreatStoredFirearm) &&
            character.HeldItems.Contains(firearmPanicRetreatStoredFirearm) == false)
        {
            HumanAIController.TakeItem(
                firearmPanicRetreatStoredFirearm,
                character.Inventory,
                equip: true,
                dropOtherIfCannotMove: false,
                allowSwapping: true,
                storeUnequipped: false);
            if (character.HeldItems.Contains(firearmPanicRetreatStoredFirearm))
            {
                // Preserve item ownership semantics: if HUNT originally equipped the
                // gun, later HUNT cleanup may holster it; a pre-held gun stays pre-held.
                equippedFirearmByHunt = firearmPanicRetreatStoredFirearmWasHuntEquipped;
            }
        }

        firearmPanicRetreating = false;
        firearmPanicState = FirearmPanicState.None;
        firearmPanicRetreatTarget = null;
        firearmPanicRetreatStoredFirearm = null;
        firearmPanicRetreatStoredFirearmWasHeld = false;
        firearmPanicRetreatStoredFirearmWasHuntEquipped = false;
        firearmPanicRetreatScooter = null;
        firearmPanicRetreatScooterEquippedByHunt = false;
        firearmPanicRetreatScooterCheckTimer = 0f;
        firearmPanicRetreatFailureTimer = 0f;
        firearmPanicRetreatProgressPosition = Vector2.Zero;
        firearmPanicRetreatProgressSeparation = 0f;
        firearmPanicStateElapsed = 0f;
        firearmPanicEscapeClearTimer = 0f;
        firearmPanicUnsafeShotTimer = 0f;
        LogStep($"firearm panic retreat ended target={TargetText(oldTarget)} {CharacterStateText()}");
    }

    private bool HasUsableEmergencyMeleeWeapon()
    {
        Item selected = FindUsableMeleeWeapon(character);
        if (selected == null)
        {
            meleeWeapon = null;
            hasMeleeWeapon = false;
            return false;
        }
        meleeWeapon = selected;
        hasMeleeWeapon = true;
        return true;
    }

    /// <summary>
    /// Keeps firearm combat active throughout a non-scooter panic retreat. Adjacent
    /// targets use a real muzzle-to-damageable-limb ray; otherwise the closest
    /// visible target with an unobstructed friendly-safe muzzle ray is selected.
    /// Returning true means a safe firearm solution exists even while the bot is
    /// still rotating the gun into alignment.
    /// </summary>
    private bool TryHandleFirearmPanicShot(Character retreatThreat, float deltaTime)
    {
        if (retreatThreat == null || !hasUsableFirearm || firearm == null || rangedWeapon == null)
        {
            return false;
        }

        // A failed scooter attempt may have left the gun in inventory. Restore it
        // before sampling the real muzzle position.
        HolsterPanicRetreatScooterIfOwned();
        EquipFirearm();
        RestorePanicRetreatFirearmOwnership();
        if (!character.HeldItems.Contains(firearm)) { return false; }

        if (rangedWeapon.IsEmpty(character))
        {
            if (!TryReload(firearm, rangedWeapon))
            {
                RefreshWeapons(tryReload: true);
                if (!hasUsableFirearm || firearm == null || rangedWeapon == null) { return false; }
                EquipFirearm();
                RestorePanicRetreatFirearmOwnership();
                if (!character.HeldItems.Contains(firearm)) { return false; }
            }
        }

        bool limbShot = TryFindClosestSafePointBlankLimbShot(
            firearm,
            rangedWeapon,
            out Character shotTarget,
            out Limb aimLimb);
        if (!limbShot)
        {
            shotTarget = FindClosestShootableEnemy(FirearmEmergencyMeleeRadius);
            aimLimb = null;
        }

        if (shotTarget == null)
        {
            character.ClearInput(InputType.Shoot);
            if (retreatThreat != null &&
                character.CanSeeTarget(retreatThreat) &&
                Vector2.DistanceSquared(character.WorldPosition, retreatThreat.WorldPosition) <=
                    FireRange * FireRange)
            {
                HumanAIController.FaceTarget(retreatThreat);
                HumanAIController.AutoFaceMovement = false;
                AimAt(retreatThreat);
            }
            else
            {
                character.ClearInput(InputType.Aim);
            }
            return false;
        }

        HumanAIController.FaceTarget(shotTarget);
        HumanAIController.AutoFaceMovement = false;
        Vector2 aimPosition = aimLimb?.WorldPosition ?? shotTarget.WorldPosition;
        AimAtWorldPosition(aimPosition);

        // Raycast again at the actual firing point. A newly moved friendly, wall,
        // or limb invalidation must suppress this frame's shot. A clear but not yet
        // aligned solution remains a gun state instead of immediately choosing melee.
        bool clearShot = aimLimb != null
            ? HasClearShotPathToDamageableLimb(firearm, rangedWeapon, shotTarget, aimLimb)
            : HasClearShotPath(firearm, shotTarget);
        if (!clearShot ||
            !IsGunPointedAtPosition(firearm, rangedWeapon, aimPosition))
        {
            character.ClearInput(InputType.Shoot);
            if (!clearShot) { return false; }
            StatusText = aimLimb != null
                ? $"Point-blank shot on {shotTarget.DisplayName}; aligning on {aimLimb.Name}."
                : $"Aligning on {shotTarget.DisplayName} while retreating.";
            OutcomeCode = aimLimb != null ? "point_blank_aiming" : "retreat_aiming";
            return clearShot;
        }

        StatusText = aimLimb != null
            ? $"Firing point-blank at {shotTarget.DisplayName}."
            : $"Firing at {shotTarget.DisplayName} while retreating.";
        OutcomeCode = aimLimb != null ? "point_blank_engaging" : "retreat_engaging";
        ReportFiring(shotTarget);
        character.SetInput(InputType.Shoot, hit: false, held: true);
        rangedWeapon.Use(deltaTime, character);
        return true;
    }

    private Character FindClosestFirearmEmergencyMeleeThreat()
    {
        RefreshPerceptionIfDue();
        return CachedThreatValid(
            perceivedClosestVisibleThreat,
            FirearmEmergencyMeleeRadius,
            excludeHandcuffed: true)
                ? perceivedClosestVisibleThreat
                : null;
    }

    private void StartFirearmEmergencyMelee(Character threat)
    {
        if (threat == null || firearmEmergencyMelee || !HasUsableEmergencyMeleeWeapon()) { return; }

        // Transfer the pre-retreat firearm ownership snapshot into the emergency
        // melee phase before StopFirearmPanicRetreat clears the panic state.
        firearmEmergencyMeleeStoredFirearm = firearmPanicRetreatStoredFirearm ?? firearm;
        firearmEmergencyMeleeStoredFirearmWasHeld = firearmPanicRetreatStoredFirearm != null
            ? firearmPanicRetreatStoredFirearmWasHeld
            : firearmEmergencyMeleeStoredFirearm != null &&
              character?.HeldItems.Contains(firearmEmergencyMeleeStoredFirearm) == true;
        firearmEmergencyMeleeStoredFirearmWasHuntEquipped = firearmPanicRetreatStoredFirearm != null
            ? firearmPanicRetreatStoredFirearmWasHuntEquipped
            : equippedFirearmByHunt;

        StopFirearmPanicRetreat(restoreFirearm: false);
        firearmEmergencyMelee = true;
        firearmPanicState = FirearmPanicState.CorneredMelee;
        firearmPanicStateElapsed = 0f;

        if (firearmEmergencyMeleeStoredFirearm != null &&
            character?.HeldItems.Contains(firearmEmergencyMeleeStoredFirearm) == true)
        {
            character.TryPutItemInAnySlot(firearmEmergencyMeleeStoredFirearm);
            if (!character.HeldItems.Contains(firearmEmergencyMeleeStoredFirearm) &&
                firearmEmergencyMeleeStoredFirearm == firearm)
            {
                equippedFirearmByHunt = false;
            }
        }

        RemoveApproachObjective();
        RemoveReturnObjective();
        ClearCombatInputs();
        SteeringManager?.Reset();
        EngageFirearmEmergencyMelee(threat);
        PinFirearmEmergencyMeleeWeapon();
        LogStep(
            $"firearm retreat failed; emergency melee started target={TargetText(threat)} " +
            $"failure={FirearmPanicRetreatFailureSeconds:0.0}s radius={FirearmEmergencyMeleeRadius:0} " +
            CharacterStateText());
    }

    private void StopFirearmEmergencyMelee(bool restoreFirearm)
    {
        if (!firearmEmergencyMelee && firearmEmergencyMeleeStoredFirearm == null) { return; }

        Character oldTarget = meleeTarget;
        firearmEmergencyMelee = false;
        RemoveMeleeObjectiveAndHolster();
        ClearCombatInputs();
        SteeringManager?.Reset();

        if (restoreFirearm &&
            firearmEmergencyMeleeStoredFirearmWasHeld &&
            firearmEmergencyMeleeStoredFirearm != null &&
            !firearmEmergencyMeleeStoredFirearm.Removed &&
            character?.Inventory != null &&
            character.Inventory.AllItems.Contains(firearmEmergencyMeleeStoredFirearm) &&
            !character.HeldItems.Contains(firearmEmergencyMeleeStoredFirearm))
        {
            HumanAIController.TakeItem(
                firearmEmergencyMeleeStoredFirearm,
                character.Inventory,
                equip: true,
                dropOtherIfCannotMove: false,
                allowSwapping: true,
                storeUnequipped: false);
            if (character.HeldItems.Contains(firearmEmergencyMeleeStoredFirearm))
            {
                equippedFirearmByHunt = firearmEmergencyMeleeStoredFirearmWasHuntEquipped;
            }
        }

        firearmEmergencyMeleeStoredFirearm = null;
        firearmEmergencyMeleeStoredFirearmWasHeld = false;
        firearmEmergencyMeleeStoredFirearmWasHuntEquipped = false;
        firearmPanicState = FirearmPanicState.None;
        firearmPanicStateElapsed = 0f;
        firearmPanicRetreatFailureTimer = 0f;
        LogStep($"emergency melee ended radius={FirearmEmergencyMeleeRadius:0} target={TargetText(oldTarget)} {CharacterStateText()}");
    }

    private void PinFirearmEmergencyMeleeWeapon()
    {
        if (!firearmEmergencyMelee || meleeObjective == null || meleeWeapon == null) { return; }

        meleeObjective.Weapon = meleeWeapon;
        if (CombatCheckWeaponsTimerField == null)
        {
            if (!firearmEmergencyMeleeWeaponPinFailureLogged)
            {
                firearmEmergencyMeleeWeaponPinFailureLogged = true;
                LogFail("AIObjectiveCombat.checkWeaponsTimer not found; emergency melee weapon pin may be overridden by vanilla weapon selection");
            }
            return;
        }

        try
        {
            // AIObjectiveCombat reselects the best inventory weapon whenever this
            // timer expires. This phase is entered only after every safe muzzle-to-
            // limb ray failed, so keep the selected melee weapon pinned until HUNT
            // leaves the emergency phase and can reevaluate firearm use itself.
            CombatCheckWeaponsTimerField.SetValue(
                meleeObjective,
                FirearmEmergencyMeleeWeaponPinSeconds);
        }
        catch (Exception ex)
        {
            if (!firearmEmergencyMeleeWeaponPinFailureLogged)
            {
                firearmEmergencyMeleeWeaponPinFailureLogged = true;
                LogFail($"failed to pin emergency melee weapon error={ex.Message}");
            }
        }
    }

    private bool StowFirearmForPanicRetreat()
    {
        Item retreatFirearm = firearmPanicRetreatStoredFirearm ?? firearm;
        if (retreatFirearm == null || character == null) { return true; }
        if (!character.HeldItems.Contains(retreatFirearm)) { return true; }

        character.TryPutItemInAnySlot(retreatFirearm);
        bool stowed = !character.HeldItems.Contains(retreatFirearm);
        if (stowed && retreatFirearm == firearm)
        {
            equippedFirearmByHunt = false;
        }
        return stowed;
    }

    private bool HasPanicRetreatScooterCandidate()
    {
        if (character?.AnimController?.InWater != true || character.Inventory == null)
        {
            return false;
        }

        if (firearmPanicRetreatScooter != null &&
            !firearmPanicRetreatScooter.Removed &&
            character.HasEquippedItem(firearmPanicRetreatScooter))
        {
            return EnsurePanicRetreatScooterBattery(firearmPanicRetreatScooter);
        }

        if (HumanAIController.HasItem(
            character,
            Tags.Scooter,
            out IEnumerable<Item> scootersWithBattery,
            containedTag: Tags.MobileBattery,
            conditionPercentage: 1,
            recursive: false,
            requireEquipped: false) &&
            scootersWithBattery.Any())
        {
            return true;
        }

        return HumanAIController.HasItem(
                   character,
                   Tags.Scooter,
                   out IEnumerable<Item> scooters,
                   recursive: false,
                   requireEquipped: false) &&
               scooters.Any() &&
               HumanAIController.HasItem(
                   character,
                   Tags.MobileBattery,
                   out IEnumerable<Item> batteries,
                   conditionPercentage: 1,
                   recursive: false,
                   requireEquipped: false) &&
               batteries.Any();
    }

    private bool TryUseScooterForPanicRetreat(
        Vector2 travelDirection,
        float deltaTime,
        bool preservePathSteering)
    {
        if (character?.AnimController?.InWater != true || character.Inventory == null) { return false; }

        if (travelDirection.LengthSquared() < 0.0001f)
        {
            return false;
        }
        travelDirection.Normalize();

        firearmPanicRetreatScooterCheckTimer -= deltaTime;
        if (firearmPanicRetreatScooter == null ||
            firearmPanicRetreatScooter.Removed ||
            !character.HasEquippedItem(firearmPanicRetreatScooter) ||
            firearmPanicRetreatScooterCheckTimer <= 0f)
        {
            firearmPanicRetreatScooterCheckTimer = FirearmPanicRetreatScooterCheckInterval;
            SelectAndEquipPanicRetreatScooter();
        }

        Item scooter = firearmPanicRetreatScooter;
        if (scooter == null ||
            !character.HasEquippedItem(scooter) ||
            !EnsurePanicRetreatScooterBattery(scooter))
        {
            return false;
        }

        // Match vanilla AIObjectiveGoTo scooter propulsion. At this point all held
        // firearms are gone, so Aim+Shoot belong to the scooter, not a gun. When
        // path steering is active, retain its waypoint/door steering and only aim
        // the scooter along the next path leg.
        if (!preservePathSteering)
        {
            SteeringManager?.Reset();
            character.ReleaseSecondaryItem();
            SteeringManager?.SteeringManual(
                deltaTime,
                travelDirection * FirearmPanicRetreatSteerWeight);
            SteeringManager?.SteeringAvoid(
                deltaTime,
                FirearmPanicRetreatAvoidLookAheadSim,
                weight: 2f);
        }

        Vector2 targetWorldPos =
            character.WorldPosition + travelDirection * FirearmPanicRetreatScooterAimDistance;
        character.CursorPosition = targetWorldPos;
        if (character.Submarine != null)
        {
            character.CursorPosition -= character.Submarine.Position;
        }
        character.SetInput(InputType.Aim, hit: false, held: true);
        character.SetInput(InputType.Shoot, hit: false, held: true);
        return true;
    }


    private void SelectAndEquipPanicRetreatScooter()
    {
        if (character?.Inventory == null) { return; }

        Item selected = null;
        bool wasEquipped = false;
        if (HumanAIController.HasItem(
            character,
            Tags.Scooter,
            out IEnumerable<Item> equippedScooters,
            recursive: false,
            requireEquipped: true))
        {
            selected = equippedScooters.FirstOrDefault();
            wasEquipped = selected != null;
        }
        else
        {
            bool hasBattery = false;
            if (HumanAIController.HasItem(
                character,
                Tags.Scooter,
                out IEnumerable<Item> scootersWithBattery,
                containedTag: Tags.MobileBattery,
                conditionPercentage: 1,
                recursive: false,
                requireEquipped: false))
            {
                selected = scootersWithBattery.FirstOrDefault();
                hasBattery = selected != null;
            }
            else if (HumanAIController.HasItem(
                character,
                Tags.Scooter,
                out IEnumerable<Item> scootersWithoutBattery,
                recursive: false,
                requireEquipped: false))
            {
                selected = scootersWithoutBattery.FirstOrDefault();
                hasBattery = selected != null && HumanAIController.HasItem(
                    character,
                    Tags.MobileBattery,
                    out _,
                    conditionPercentage: 1,
                    recursive: false,
                    requireEquipped: false);
            }

            if (selected != null && hasBattery)
            {
                HumanAIController.TakeItem(
                    selected,
                    character.Inventory,
                    equip: true,
                    dropOtherIfCannotMove: false,
                    allowSwapping: true,
                    storeUnequipped: false);
            }
        }

        if (selected != null && character.HasEquippedItem(selected))
        {
            bool alreadyOwnedByRetreat =
                firearmPanicRetreatScooter == selected &&
                firearmPanicRetreatScooterEquippedByHunt;
            if (firearmPanicRetreatScooter != selected)
            {
                HolsterPanicRetreatScooterIfOwned();
            }
            firearmPanicRetreatScooter = selected;
            firearmPanicRetreatScooterEquippedByHunt =
                alreadyOwnedByRetreat || !wasEquipped;
        }
        else
        {
            HolsterPanicRetreatScooterIfOwned();
        }
    }

    private bool EnsurePanicRetreatScooterBattery(Item scooter)
    {
        if (scooter == null || character?.Inventory == null) { return false; }
        if (scooter.ContainedItems.Any(i => i != null && i.Condition > 0f)) { return true; }
        if (!HumanAIController.HasItem(
            character,
            Tags.MobileBattery,
            out IEnumerable<Item> batteries,
            conditionPercentage: 1,
            recursive: false,
            requireEquipped: false))
        {
            return false;
        }

        foreach (Item emptyBattery in scooter.ContainedItems.ToList())
        {
            if (emptyBattery == null || emptyBattery.Condition > 0f) { continue; }
            character.Inventory.TryPutItem(emptyBattery, character, CharacterInventory.AnySlot);
        }

        Item replacement = batteries
            .Where(b => b != null && b.Condition > 0f)
            .OrderByDescending(b => b.Condition)
            .FirstOrDefault();
        return replacement != null &&
               scooter.Combine(replacement, character) &&
               scooter.ContainedItems.Any(i => i != null && i.Condition > 0f);
    }

    private void HolsterPanicRetreatScooterIfOwned()
    {
        if (firearmPanicRetreatScooterEquippedByHunt &&
            firearmPanicRetreatScooter != null &&
            character?.HasEquippedItem(firearmPanicRetreatScooter) == true)
        {
            character.TryPutItemInAnySlot(firearmPanicRetreatScooter);
        }
        firearmPanicRetreatScooter = null;
        firearmPanicRetreatScooterEquippedByHunt = false;
    }

    /// <summary>
    /// Uses the same IndoorsSteeringManager waypoint path that vanilla
    /// AIObjectiveGoTo uses. HUNT also assists the exact current/next path door
    /// with ENTER_BEACON-style controller-first interaction because this custom
    /// steering path does not reliably trigger vanilla door polling by itself.
    /// </summary>
    private bool TrySteerInteriorFirearmRetreat(
        Character threat,
        Vector2 preferredAwayDirection,
        FirearmRetreatPathMode mode,
        float deltaTime,
        out Vector2 travelDirection)
    {
        travelDirection = preferredAwayDirection;
        if (mode == FirearmRetreatPathMode.None ||
            character?.CurrentHull == null ||
            threat == null ||
            PathSteering == null ||
            SteeringManager != PathSteering)
        {
            ResetFirearmRetreatDoorOpener();
            return false;
        }

        if (preferredAwayDirection.LengthSquared() < 0.0001f)
        {
            preferredAwayDirection = character.AnimController?.TargetDir == Direction.Left
                ? Vector2.UnitX
                : -Vector2.UnitX;
        }
        else
        {
            preferredAwayDirection.Normalize();
        }
        travelDirection = preferredAwayDirection;

        if (!EnsureFirearmRetreatPath(
            threat,
            preferredAwayDirection,
            mode,
            deltaTime))
        {
            ResetFirearmRetreatDoorOpener();
            return false;
        }

        WayPoint target = firearmRetreatPathTarget;
        if (target == null)
        {
            ResetFirearmRetreatDoorOpener();
            return false;
        }

        float weight = mode == FirearmRetreatPathMode.Panic
            ? FirearmPanicRetreatSteerWeight
            : FirearmBackpedalSteerWeight;

        character.SelectedItem = null;
        if (character.SelectedSecondaryItem != null &&
            !character.SelectedSecondaryItem.IsLadder)
        {
            character.SelectedSecondaryItem = null;
        }

        // Do not reset the path steering accumulator here. Vanilla door polling
        // derives its next check interval from the existing steering vector; wiping
        // it every frame can leave CheckDoorsInPath at an infinite interval after
        // the first path frame. Stop/transition paths reset steering explicitly.
        PathSteering.SteeringSeek(
            character.GetRelativeSimPosition(target),
            weight: weight,
            startNodeFilter: node => node.Waypoint.CurrentHull != null,
            nodeFilter: node => node.Waypoint.CurrentHull != null,
            checkVisiblity: false);

        bool hasUsablePath =
            PathSteering.CurrentPath != null &&
            !PathSteering.CurrentPath.Unreachable &&
            !PathSteering.CurrentPath.Finished &&
            !PathSteering.IsPathDirty;
        UpdateFirearmRetreatDoorOpener(
            deltaTime,
            hasUsablePath ? PathSteering.CurrentPath : null);

        WayPoint movementWaypoint = null;
        if (hasUsablePath)
        {
            movementWaypoint = PathSteering.CurrentPath.CurrentNode;
            if (movementWaypoint != null &&
                PathSteering.CurrentPath.NextNode != null &&
                Vector2.DistanceSquared(
                    character.WorldPosition,
                    movementWaypoint.WorldPosition) <
                FirearmRetreatPathWaypointReachedDistance *
                FirearmRetreatPathWaypointReachedDistance)
            {
                movementWaypoint = PathSteering.CurrentPath.NextNode;
            }
        }
        movementWaypoint ??= firearmRetreatPathFirstStep ?? target;

        Vector2 toMovementWaypoint =
            movementWaypoint.WorldPosition - character.WorldPosition;
        if (toMovementWaypoint.LengthSquared() > 0.0001f)
        {
            toMovementWaypoint.Normalize();
            travelDirection = toMovementWaypoint;
        }

        if (!hasUsablePath)
        {
            // Path calculation is throttled by vanilla. Move toward the first
            // selected graph step while it is being prepared instead of freezing.
            Vector2 fallback = travelDirection;
            if (character.AnimController?.InWater != true && !character.IsClimbing)
            {
                fallback = new Vector2(Math.Sign(fallback.X), 0f);
                if (fallback.X == 0f)
                {
                    fallback.X = Math.Sign(preferredAwayDirection.X);
                    if (fallback.X == 0f)
                    {
                        fallback.X = Rand.Value() > 0.5f ? 1f : -1f;
                    }
                }
            }
            SteeringManager.SteeringManual(deltaTime, fallback * weight);
        }

        if (mode == FirearmRetreatPathMode.Backpedal)
        {
            HumanAIController.FaceTarget(threat);
            HumanAIController.AutoFaceMovement = false;
        }
        else
        {
            HumanAIController.AutoFaceMovement = true;
        }
        return true;
    }

    /// <summary>
    /// Manual door assist adapted from ENTER_BEACON's route-bound opener. Only an
    /// exact door exposed by HUNT's current or next retreat path node is eligible;
    /// there is deliberately no nearest-door scan that could open an unrelated
    /// compartment. Integrated/linked controls are attempted first. If the door
    /// still has not responded after a short route-ready delay, TrySetState sends
    /// the same idempotent direct-open request used by ENTER_BEACON's safe fallback.
    /// </summary>
    private void UpdateFirearmRetreatDoorOpener(float deltaTime, SteeringPath path)
    {
        firearmRetreatDoorRequestTimer -= Math.Max(deltaTime, 0f);
        firearmRetreatDoorInteractionTimer -= Math.Max(deltaTime, 0f);
        firearmRetreatDoorDirectFallbackTimer -= Math.Max(deltaTime, 0f);
        if (firearmRetreatDoorRequestTimer > 0f) { return; }
        firearmRetreatDoorRequestTimer = FirearmRetreatDoorRequestInterval;

        Door routeDoor = FindUpcomingFirearmRetreatDoor(path);
        SetFirearmRetreatDoor(routeDoor);
        if (!IsUsableFirearmRetreatDoor(firearmRetreatDoor)) { return; }

        float distanceSquared = Vector2.DistanceSquared(
            character.WorldPosition,
            firearmRetreatDoorItem.WorldPosition);
        if (distanceSquared >
            FirearmRetreatDoorRequestDistance * FirearmRetreatDoorRequestDistance)
        {
            firearmRetreatDoorReadyElapsed = 0f;
            return;
        }

        firearmRetreatDoorReadyElapsed += FirearmRetreatDoorRequestInterval;
        if (firearmRetreatDoor.IsOpen) { return; }

        if (firearmRetreatDoorInteractionTimer <= 0f)
        {
            firearmRetreatDoorInteractionTimer =
                FirearmRetreatDoorInteractionInterval;
            // Item.TryInteract intentionally ignores non-ladder interactions while
            // Aim is held. Backpedal normally holds Aim continuously, so release
            // combat input for this interaction attempt; EngageFirearm restores
            // aiming and firing later in the same objective update.
            character.ClearInput(InputType.Aim);
            character.ClearInput(InputType.Shoot);
            if (TryOperateFirearmRetreatDoorControl(
                firearmRetreatDoor,
                out Item controlItem,
                out string controlType))
            {
                LogStep(
                    $"firearm retreat door control operated type={controlType} " +
                    $"door={ItemText(firearmRetreatDoorItem)} " +
                    $"control={ItemText(controlItem)} " +
                    $"distance={MathF.Sqrt(distanceSquared):0.0}");
            }
        }

        try
        {
            firearmRetreatDoor.ShouldBeOpen = true;
        }
        catch (Exception ex)
        {
            LogFail(
                $"firearm retreat door open request failed " +
                $"door={ItemText(firearmRetreatDoorItem)} error={ex.Message}");
        }

        if (firearmRetreatDoor.IsOpen ||
            firearmRetreatDoorReadyElapsed < FirearmRetreatDoorDirectFallbackDelay ||
            firearmRetreatDoorDirectFallbackTimer > 0f)
        {
            return;
        }

        firearmRetreatDoorDirectFallbackTimer =
            FirearmRetreatDoorDirectFallbackInterval;
        try
        {
            firearmRetreatDoor.TrySetState(true, false, true);
            LogStep(
                $"firearm retreat door direct-open fallback requested " +
                $"door={ItemText(firearmRetreatDoorItem)} " +
                $"distance={MathF.Sqrt(distanceSquared):0.0}");
        }
        catch (Exception ex)
        {
            LogFail(
                $"firearm retreat door direct-open fallback failed " +
                $"door={ItemText(firearmRetreatDoorItem)} error={ex.Message}");
        }
    }

    private static Door FindUpcomingFirearmRetreatDoor(SteeringPath path)
    {
        if (path == null || path.Unreachable || path.Finished) { return null; }

        Door currentDoor = path.CurrentNode?.ConnectedDoor;
        Door nextDoor = path.NextNode?.ConnectedDoor;
        if (IsClosedUsableFirearmRetreatDoor(currentDoor)) { return currentDoor; }
        if (IsClosedUsableFirearmRetreatDoor(nextDoor)) { return nextDoor; }
        return IsUsableFirearmRetreatDoor(currentDoor)
            ? currentDoor
            : IsUsableFirearmRetreatDoor(nextDoor) ? nextDoor : null;
    }

    private void SetFirearmRetreatDoor(Door door)
    {
        if (!IsUsableFirearmRetreatDoor(door)) { door = null; }
        if (firearmRetreatDoor == door) { return; }

        Item previous = firearmRetreatDoorItem;
        firearmRetreatDoor = door;
        firearmRetreatDoorItem = door?.Item;
        firearmRetreatDoorReadyElapsed = 0f;
        firearmRetreatDoorInteractionTimer = 0f;
        firearmRetreatDoorDirectFallbackTimer = 0f;
        CacheFirearmRetreatDoorControls();

        if (door != null)
        {
            LogStep(
                $"firearm retreat door selected previous={ItemText(previous)} " +
                $"door={ItemText(firearmRetreatDoorItem)} " +
                $"controls={firearmRetreatDoorControls.Count}");
        }
    }

    private void CacheFirearmRetreatDoorControls()
    {
        firearmRetreatDoorControls.Clear();
        if (firearmRetreatDoorItem == null || firearmRetreatDoorItem.Removed) { return; }

        void AddControl(Controller controller)
        {
            if (controller?.Item == null ||
                controller.Item.Removed ||
                firearmRetreatDoorControls.Contains(controller))
            {
                return;
            }
            firearmRetreatDoorControls.Add(controller);
        }

        foreach (MapEntity linked in
            firearmRetreatDoorItem.linkedTo ?? Enumerable.Empty<MapEntity>())
        {
            if (linked is Item linkedItem)
            {
                AddControl(linkedItem.GetComponent<Controller>());
            }
        }
        foreach (Controller controller in
            firearmRetreatDoorItem.GetConnectedComponents<Controller>())
        {
            AddControl(controller);
        }
        foreach (Controller controller in
            firearmRetreatDoorItem.GetConnectedComponents<Controller>(recursive: true))
        {
            AddControl(controller);
        }
    }

    private bool TryOperateFirearmRetreatDoorControl(
        Door door,
        out Item controlItem,
        out string controlType)
    {
        controlItem = null;
        controlType = "none";
        if (!IsUsableFirearmRetreatDoor(door)) { return false; }

        if (door.HasIntegratedButtons &&
            TryInteractFirearmRetreatDoorItem(door.Item))
        {
            controlItem = door.Item;
            controlType = "integrated";
            return true;
        }

        Hull characterHull = character.CurrentHull;
        Controller bestControl = firearmRetreatDoorControls
            .Where(controller =>
                controller?.Item != null &&
                !controller.Item.Removed &&
                controller.HasAccess(character) &&
                character.CanInteractWith(controller.Item, false))
            .OrderBy(controller =>
                controller.Item.CurrentHull == characterHull ? 0 : 1)
            .ThenBy(controller =>
                Vector2.DistanceSquared(
                    character.WorldPosition,
                    controller.Item.WorldPosition))
            .FirstOrDefault();
        if (bestControl == null ||
            !TryInteractFirearmRetreatDoorItem(bestControl.Item))
        {
            return false;
        }

        controlItem = bestControl.Item;
        controlType = "linked";
        return true;
    }

    private bool TryInteractFirearmRetreatDoorItem(Item item)
    {
        if (item == null || item.Removed ||
            !character.CanInteractWith(item, false))
        {
            return false;
        }

        try
        {
            if (item.TryInteract(
                character,
                ignoreRequiredItems: false,
                forceSelectKey: false,
                forceUseKey: true))
            {
                return true;
            }
            return item.TryInteract(
                character,
                ignoreRequiredItems: false,
                forceSelectKey: true,
                forceUseKey: false);
        }
        catch (Exception ex)
        {
            LogFail(
                $"firearm retreat door control interaction failed " +
                $"control={ItemText(item)} error={ex.Message}");
            return false;
        }
    }

    private static bool IsUsableFirearmRetreatDoor(Door door)
        => door?.Item != null && !door.Item.Removed;

    private static bool IsClosedUsableFirearmRetreatDoor(Door door)
        => IsUsableFirearmRetreatDoor(door) &&
           !door.IsOpen;

    private void ResetFirearmRetreatDoorOpener()
    {
        firearmRetreatDoor = null;
        firearmRetreatDoorItem = null;
        firearmRetreatDoorControls.Clear();
        firearmRetreatDoorRequestTimer = 0f;
        firearmRetreatDoorReadyElapsed = 0f;
        firearmRetreatDoorInteractionTimer = 0f;
        firearmRetreatDoorDirectFallbackTimer = 0f;
    }

    private bool EnsureFirearmRetreatPath(
        Character threat,
        Vector2 preferredAwayDirection,
        FirearmRetreatPathMode mode,
        float deltaTime)
    {
        firearmRetreatPathRefreshTimer -= Math.Max(deltaTime, 0f);
        PurgeExpiredFirearmRetreatPathFailures();

        bool targetInvalid =
            firearmRetreatPathTarget == null ||
            !IsFirearmRetreatWaypointEligible(firearmRetreatPathTarget);
        bool targetReached =
            !targetInvalid &&
            Vector2.DistanceSquared(
                character.WorldPosition,
                firearmRetreatPathTarget.WorldPosition) <=
            FirearmRetreatPathWaypointReachedDistance *
            FirearmRetreatPathWaypointReachedDistance;
        bool pathUnreachable =
            firearmRetreatPathMode == mode &&
            firearmRetreatPathTarget != null &&
            PathSteering.CurrentPath?.Unreachable == true;

        if (pathUnreachable)
        {
            firearmRetreatPathUnreachableUntil[firearmRetreatPathTarget] =
                Timing.TotalTime + FirearmRetreatPathUnreachableRetrySeconds;
            targetInvalid = true;
        }

        bool threatChanged = firearmRetreatPathThreat != threat;
        bool threatMoved =
            Vector2.DistanceSquared(
                firearmRetreatPathThreatPosition,
                threat.WorldPosition) >
            FirearmRetreatPathThreatRefreshDistance *
            FirearmRetreatPathThreatRefreshDistance;
        bool directionChanged =
            firearmRetreatPathAwayDirection.LengthSquared() < 0.0001f ||
            Vector2.Dot(
                firearmRetreatPathAwayDirection,
                preferredAwayDirection) < 0.55f;

        bool shouldReselect =
            firearmRetreatPathMode != mode ||
            targetInvalid ||
            targetReached ||
            threatChanged ||
            (firearmRetreatPathRefreshTimer <= 0f &&
             (threatMoved || directionChanged));

        if (!shouldReselect)
        {
            return true;
        }

        FirearmRetreatWaypointPlan plan =
            SelectFirearmRetreatWaypoint(
                threat,
                preferredAwayDirection,
                mode);

        if (!plan.IsValid)
        {
            firearmRetreatPathRefreshTimer =
                FirearmRetreatPathRefreshInterval * 0.5f;
            if (!targetInvalid &&
                firearmRetreatPathMode == mode &&
                firearmRetreatPathTarget != null)
            {
                return true;
            }
            ClearFirearmRetreatPath();
            return false;
        }

        bool targetChanged =
            firearmRetreatPathMode != mode ||
            firearmRetreatPathTarget != plan.Target;
        if (targetChanged)
        {
            PathSteering.ResetPath();
        }

        firearmRetreatPathMode = mode;
        firearmRetreatPathTarget = plan.Target;
        firearmRetreatPathFirstStep = plan.FirstStep;
        firearmRetreatPathThreat = threat;
        firearmRetreatPathThreatPosition = threat.WorldPosition;
        firearmRetreatPathAwayDirection = preferredAwayDirection;
        firearmRetreatPathRefreshTimer = FirearmRetreatPathRefreshInterval;

        if (targetChanged)
        {
            LogStep(
                $"firearm retreat path selected mode={mode} " +
                $"target={WayPointText(plan.Target)} " +
                $"first={WayPointText(plan.FirstStep)} " +
                $"score={plan.Score:0.0} threat={TargetText(threat)}");
        }
        return true;
    }

    private FirearmRetreatWaypointPlan SelectFirearmRetreatWaypoint(
        Character threat,
        Vector2 preferredAwayDirection,
        FirearmRetreatPathMode mode)
    {
        if (character?.CurrentHull == null || threat == null)
        {
            return default;
        }

        WayPoint start = WayPoint.WayPointList
            .Where(waypoint =>
                IsFirearmRetreatWaypointEligible(waypoint) &&
                waypoint.CurrentHull == character.CurrentHull)
            .OrderBy(waypoint =>
                Vector2.DistanceSquared(
                    character.WorldPosition,
                    waypoint.WorldPosition))
            .FirstOrDefault();

        // A path-node seed in another compartment would make the temporary
        // first-step fallback steer through a wall while vanilla is still building
        // the path. If the current hull has no valid path node, use the established
        // direct retreat fallback instead.
        if (start == null) { return default; }

        int maximumDepth =
            mode == FirearmRetreatPathMode.Panic
                ? FirearmRetreatPathPanicMaximumDepth
                : FirearmRetreatPathBackpedalMaximumDepth;
        float maximumRouteDistance =
            mode == FirearmRetreatPathMode.Panic
                ? FirearmRetreatPathPanicMaximumRouteDistance
                : FirearmRetreatPathBackpedalMaximumRouteDistance;
        float desiredRouteDistance =
            mode == FirearmRetreatPathMode.Panic ? 1000f : 600f;
        float minimumCandidateDistance =
            mode == FirearmRetreatPathMode.Panic ? 180f : 120f;
        float minimumDirectionDot =
            mode == FirearmRetreatPathMode.Panic ? -0.20f : 0.00f;
        float minimumFirstStepDot =
            mode == FirearmRetreatPathMode.Panic ? -0.45f : -0.15f;

        Vector2 characterPosition = character.WorldPosition;
        float currentThreatDistance =
            Vector2.Distance(characterPosition, threat.WorldPosition);

        var queue = new Queue<(
            WayPoint waypoint,
            WayPoint firstStep,
            int depth,
            float routeDistance,
            bool crossesDoor)>();
        var visited = new HashSet<WayPoint> { start };
        queue.Enqueue((
            start,
            start,
            0,
            0f,
            start.ConnectedDoor != null));

        FirearmRetreatWaypointPlan best = default;
        float bestScore = float.NegativeInfinity;

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            WayPoint candidate = node.waypoint;

            if (node.depth > 0 &&
                !IsFirearmRetreatWaypointTemporarilyRejected(candidate))
            {
                Vector2 toCandidate =
                    candidate.WorldPosition - characterPosition;
                float candidateDistance = toCandidate.Length();
                if (candidateDistance >= minimumCandidateDistance)
                {
                    Vector2 candidateDirection =
                        toCandidate / Math.Max(candidateDistance, 0.001f);
                    float directionDot =
                        Vector2.Dot(candidateDirection, preferredAwayDirection);

                    WayPoint firstStep =
                        node.firstStep == start ? candidate : node.firstStep;
                    Vector2 toFirstStep =
                        firstStep.WorldPosition - characterPosition;
                    float firstStepDot = directionDot;
                    if (toFirstStep.LengthSquared() > 0.0001f)
                    {
                        toFirstStep.Normalize();
                        firstStepDot =
                            Vector2.Dot(
                                toFirstStep,
                                preferredAwayDirection);
                    }

                    float candidateThreatDistance =
                        Vector2.Distance(
                            candidate.WorldPosition,
                            threat.WorldPosition);
                    float separationGain =
                        candidateThreatDistance - currentThreatDistance;

                    if (directionDot >= minimumDirectionDot &&
                        firstStepDot >= minimumFirstStepDot &&
                        (separationGain > 20f || directionDot > 0.25f))
                    {
                        float routeProgress =
                            Math.Min(
                                node.routeDistance,
                                desiredRouteDistance);
                        float routeOvershoot =
                            Math.Max(
                                node.routeDistance - desiredRouteDistance,
                                0f);
                        float verticalPenalty =
                            Math.Abs(toCandidate.Y) *
                            (mode == FirearmRetreatPathMode.Panic
                                ? 0.04f
                                : 0.12f);
                        float hullBonus =
                            candidate.CurrentHull != character.CurrentHull
                                ? 150f
                                : 0f;
                        float doorBonus =
                            node.crossesDoor ? 90f : 0f;
                        float unsafePenalty =
                            HumanAIController.UnsafeHulls.Contains(
                                candidate.CurrentHull)
                                ? 600f
                                : 0f;

                        float score =
                            separationGain * 4.5f +
                            directionDot * 520f +
                            firstStepDot * 320f +
                            routeProgress * 0.18f -
                            routeOvershoot * 0.45f -
                            verticalPenalty -
                            node.depth * 8f +
                            hullBonus +
                            doorBonus -
                            unsafePenalty;

                        if (score > bestScore)
                        {
                            bestScore = score;
                            best = new FirearmRetreatWaypointPlan(
                                candidate,
                                firstStep,
                                score);
                        }
                    }
                }
            }

            if (node.depth >= maximumDepth) { continue; }

            foreach (WayPoint next in
                candidate.linkedTo.OfType<WayPoint>())
            {
                if (!visited.Add(next) ||
                    !IsFirearmRetreatWaypointEligible(next))
                {
                    continue;
                }

                float edgeDistance =
                    Vector2.Distance(
                        candidate.WorldPosition,
                        next.WorldPosition);
                float routeDistance =
                    node.routeDistance + edgeDistance;
                if (routeDistance > maximumRouteDistance)
                {
                    continue;
                }

                WayPoint firstStep =
                    node.depth == 0 ? next : node.firstStep;
                bool crossesDoor =
                    node.crossesDoor ||
                    candidate.ConnectedDoor != null ||
                    next.ConnectedDoor != null;
                queue.Enqueue((
                    next,
                    firstStep,
                    node.depth + 1,
                    routeDistance,
                    crossesDoor));
            }
        }

        return best;
    }

    private bool IsFirearmRetreatWaypointEligible(WayPoint waypoint)
    {
        if (waypoint == null ||
            waypoint.Removed ||
            waypoint.SpawnType != SpawnType.Path ||
            waypoint.CurrentHull == null ||
            !waypoint.IsTraversable)
        {
            return false;
        }

        return HumanAIController == null ||
               !HumanAIController.UnreachableHulls.Contains(
                   waypoint.CurrentHull);
    }

    private bool IsFirearmRetreatWaypointTemporarilyRejected(
        WayPoint waypoint)
    {
        return waypoint != null &&
               firearmRetreatPathUnreachableUntil.TryGetValue(
                   waypoint,
                   out double until) &&
               Timing.TotalTime < until;
    }

    private void PurgeExpiredFirearmRetreatPathFailures()
    {
        foreach (WayPoint waypoint in
            firearmRetreatPathUnreachableUntil
                .Where(pair =>
                    pair.Key == null ||
                    pair.Key.Removed ||
                    Timing.TotalTime >= pair.Value)
                .Select(pair => pair.Key)
                .ToList())
        {
            firearmRetreatPathUnreachableUntil.Remove(waypoint);
        }
    }

    private void ClearFirearmRetreatPath(
        FirearmRetreatPathMode onlyMode =
            FirearmRetreatPathMode.None)
    {
        if (onlyMode != FirearmRetreatPathMode.None &&
            firearmRetreatPathMode != onlyMode)
        {
            return;
        }

        bool hadPath =
            firearmRetreatPathMode != FirearmRetreatPathMode.None ||
            firearmRetreatPathTarget != null;
        firearmRetreatPathMode = FirearmRetreatPathMode.None;
        firearmRetreatPathTarget = null;
        firearmRetreatPathFirstStep = null;
        firearmRetreatPathThreat = null;
        firearmRetreatPathThreatPosition = Vector2.Zero;
        firearmRetreatPathAwayDirection = Vector2.Zero;
        firearmRetreatPathRefreshTimer = 0f;
        ResetFirearmRetreatDoorOpener();
        if (hadPath)
        {
            PathSteering?.ResetPath();
        }
    }

    private void StopFirearmBackpedal()
    {
        if (!interiorBackpedaling &&
            !exteriorFirearmBackpedaling &&
            firearmRetreatPathMode != FirearmRetreatPathMode.Backpedal)
        {
            return;
        }
        if (firearmRetreatPathMode == FirearmRetreatPathMode.Backpedal)
        {
            ClearFirearmRetreatPath(FirearmRetreatPathMode.Backpedal);
        }
        SteeringManager?.Reset();
        interiorBackpedaling = false;
        exteriorFirearmBackpedaling = false;
    }

    private void BackpedalFromFirearmThreats(Character primaryEnemy, float deltaTime)
    {
        if (character?.CurrentHull != null)
        {
            if (exteriorFirearmBackpedaling) { StopFirearmBackpedal(); }
            BackpedalFromInteriorThreats(primaryEnemy, deltaTime);
            return;
        }

        if (interiorBackpedaling) { StopFirearmBackpedal(); }
        if (primaryEnemy == null || !IsEnvironmentEligible(primaryEnemy))
        {
            StopFirearmBackpedal();
            return;
        }

        Vector2 away = character.WorldPosition - primaryEnemy.WorldPosition;
        if (away.LengthSquared() >= FirearmBackpedalDistance * FirearmBackpedalDistance)
        {
            StopFirearmBackpedal();
            return;
        }
        if (away.LengthSquared() < 0.0001f)
        {
            away = character.AnimController?.TargetDir == Direction.Left
                ? Vector2.UnitX
                : -Vector2.UnitX;
        }
        else
        {
            away.Normalize();
        }

        exteriorFirearmBackpedaling = true;
        HumanAIController.FaceTarget(primaryEnemy);
        HumanAIController.AutoFaceMovement = false;
        character.ReleaseSecondaryItem();
        SteeringManager?.Reset();
        SteeringManager?.SteeringManual(deltaTime, away * FirearmBackpedalSteerWeight);
        if (character.AnimController?.InWater == true)
        {
            SteeringManager?.SteeringAvoid(
                deltaTime,
                FirearmPanicRetreatAvoidLookAheadSim,
                weight: 2f);
        }
    }

    /// <summary>
    /// Mirrors the vanilla offensive firearm spacing in AIObjectiveCombat.Move.
    /// The vanilla branch is private, so HUNT keeps the same close-distance,
    /// same-floor, room-edge, and surrounded checks while retaining its own
    /// target selection, ammunition handling, and friendly-fire raycasts.
    /// </summary>
    private void BackpedalFromInteriorThreats(Character primaryEnemy, float deltaTime)
    {
        Hull currentHull = character?.CurrentHull;
        if (currentHull == null || primaryEnemy == null ||
            !IsInteriorEnemyClose(primaryEnemy, FirearmBackpedalDistance))
        {
            StopFirearmBackpedal();
            return;
        }

        bool backpedal = true;
        int previousEnemyDirection = 0;
        Vector2 escapeVelocity = Vector2.Zero;
        foreach (Character enemy in Character.CharacterList)
        {
            if (!IsEnvironmentEligible(enemy) || enemy.IsHandcuffed || enemy.CurrentHull == null) { continue; }
            if (currentHull != enemy.CurrentHull && !currentHull.linkedTo.Contains(enemy.CurrentHull)) { continue; }

            Vector2 awayFromEnemy = character.Position - enemy.Position;
            int enemyDirection = Math.Sign(awayFromEnemy.X);
            if (enemyDirection == 0)
            {
                if (previousEnemyDirection != 0) { continue; }
                enemyDirection = Rand.Value() > 0.5f ? 1 : -1;
            }
            if (previousEnemyDirection != 0 && enemyDirection != previousEnemyDirection)
            {
                // Vanilla deliberately stops backing up when threats flank the bot.
                backpedal = false;
                break;
            }

            previousEnemyDirection = enemyDirection;
            float distance = Math.Max(Vector2.Distance(enemy.Position, character.Position), 0.001f);
            float distanceMultiplier = MathHelper.Clamp(InteriorMeleeDistance / distance, 0.1f, 10f);
            escapeVelocity += new Vector2(
                enemyDirection * distanceMultiplier,
                !character.IsClimbing ? 0f : Math.Sign(awayFromEnemy.Y) * distanceMultiplier);
        }

        if (escapeVelocity.LengthSquared() < 0.0001f)
        {
            backpedal = false;
        }
        if (!backpedal)
        {
            StopFirearmBackpedal();
            return;
        }

        Vector2 preferredAwayDirection = escapeVelocity;
        preferredAwayDirection.Normalize();

        bool wasBackpedaling = interiorBackpedaling;
        if (TrySteerInteriorFirearmRetreat(
            primaryEnemy,
            preferredAwayDirection,
            FirearmRetreatPathMode.Backpedal,
            deltaTime,
            out _))
        {
            if (!wasBackpedaling)
            {
                LogStep(
                    $"interior firearm backpedal started target={TargetText(primaryEnemy)} " +
                    $"hull={currentHull.DisplayName} doorPath=true");
            }
            interiorBackpedaling = true;
            exteriorFirearmBackpedaling = false;
            return;
        }

        // No usable waypoint path was available. Retain the old direct movement as
        // a local fallback, but do not push into a room edge indefinitely.
        float leftEdge = currentHull.Rect.X + InteriorRoomEdgeMargin;
        float rightEdge = currentHull.Rect.Right - InteriorRoomEdgeMargin;
        backpedal =
            escapeVelocity.X < 0f && character.Position.X > leftEdge ||
            escapeVelocity.X > 0f && character.Position.X < rightEdge;
        if (!backpedal)
        {
            StopFirearmBackpedal();
            return;
        }

        if (!wasBackpedaling)
        {
            LogStep(
                $"interior firearm backpedal started target={TargetText(primaryEnemy)} " +
                $"hull={currentHull.DisplayName} doorPath=false");
        }
        interiorBackpedaling = true;
        exteriorFirearmBackpedaling = false;
        HumanAIController.FaceTarget(primaryEnemy);
        HumanAIController.AutoFaceMovement = false;
        character.ReleaseSecondaryItem();
        SteeringManager?.Reset();
        SteeringManager?.SteeringManual(
            deltaTime,
            preferredAwayDirection * FirearmBackpedalSteerWeight);
    }


    private bool IsInteriorEnemyClose(Character enemy, float margin)
    {
        if (enemy == null || character?.CurrentHull == null || enemy.CurrentHull == null) { return false; }
        Vector2 toEnemy = enemy.WorldPosition - character.WorldPosition;
        if (character.CurrentHull != enemy.CurrentHull)
        {
            if (Math.Abs(toEnemy.Y) > InteriorFloorHeightApproximation) { return false; }
            if (HumanAIController.VisibleHulls.Contains(enemy.CurrentHull))
            {
                return Math.Abs(toEnemy.X) < margin;
            }
        }
        return toEnemy.LengthSquared() < margin * margin;
    }

    private void InvalidatePerception()
    {
        perceptionInitialized = false;
        nextPerceptionRefreshTime = 0.0;
        InvalidatePrecisionAimSolution();
    }

    private void ClearPerception()
    {
        InvalidatePerception();
        perceivedClosestThreat = null;
        perceivedClosestVisibleThreat = null;
        perceivedShootableEnemy = null;
        perceivedShootableEnemyOutsideEmergencyRadius = null;
        perceivedPursuitTarget = null;
        perceivedMeleePursuitTarget = null;
    }

    private void RefreshPerceptionIfDue(bool force = false)
    {
        double now = Timing.TotalTime;
        if (!force && perceptionInitialized && now < nextPerceptionRefreshTime) { return; }

        perceptionInitialized = true;
        nextPerceptionRefreshTime = now + PerceptionRefreshIntervalSeconds;
        perceivedClosestThreat = null;
        perceivedClosestVisibleThreat = null;
        perceivedShootableEnemy = null;
        perceivedShootableEnemyOutsideEmergencyRadius = null;
        perceivedPursuitTarget = null;
        perceivedMeleePursuitTarget = null;
        if (character == null || character.Removed || character.IsDead) { return; }

        PurgeExpiredUnreachableEntries();
        Vector2 hunterPosition = character.WorldPosition;
        bool canUseMelee = CanUseMeleeFallback();
        bool canPursue = !sentryMode;
        Vector2 territoryCenter = canPursue || canUseMelee
            ? TerritoryCenter()
            : hunterPosition;
        float pursuitRadiusSquared = searchRadius * searchRadius;
        float meleeRadius = EffectiveMeleeHuntRadius();
        float meleeRadiusSquared = meleeRadius * meleeRadius;
        float fireRangeSquared = FireRange * FireRange;
        float emergencyRadiusSquared =
            FirearmEmergencyMeleeRadius * FirearmEmergencyMeleeRadius;

        float closestThreatDistanceSquared = float.PositiveInfinity;
        float closestVisibleDistanceSquared = float.PositiveInfinity;
        float closestShootableDistanceSquared = float.PositiveInfinity;
        float closestShootableOutsideEmergencyDistanceSquared = float.PositiveInfinity;
        float closestPursuitDistanceSquared = float.PositiveInfinity;
        float closestMeleeDistanceSquared = float.PositiveInfinity;

        foreach (Character candidate in Character.CharacterList)
        {
            if (!IsEnvironmentEligible(candidate)) { continue; }

            float hunterDistanceSquared = Vector2.DistanceSquared(
                hunterPosition,
                candidate.WorldPosition);
            bool handcuffed = candidate.IsHandcuffed;
            if (!handcuffed && hunterDistanceSquared < closestThreatDistanceSquared)
            {
                perceivedClosestThreat = candidate;
                closestThreatDistanceSquared = hunterDistanceSquared;
            }

            float territoryDistanceSquared = Vector2.DistanceSquared(
                territoryCenter,
                candidate.WorldPosition);
            if (canPursue &&
                !IsTemporarilyUnreachable(candidate) &&
                territoryDistanceSquared <= pursuitRadiusSquared &&
                hunterDistanceSquared <= closestPursuitDistanceSquared)
            {
                perceivedPursuitTarget = candidate;
                closestPursuitDistanceSquared = hunterDistanceSquared;
            }
            if (canUseMelee &&
                territoryDistanceSquared <= meleeRadiusSquared &&
                hunterDistanceSquared <= closestMeleeDistanceSquared)
            {
                perceivedMeleePursuitTarget = candidate;
                closestMeleeDistanceSquared = hunterDistanceSquared;
            }

            if (hunterDistanceSquared > fireRangeSquared) { continue; }
            bool couldImproveVisible =
                !handcuffed && hunterDistanceSquared < closestVisibleDistanceSquared;
            bool couldImproveShootable =
                hasUsableFirearm && firearm != null && rangedWeapon != null &&
                (hunterDistanceSquared <= closestShootableDistanceSquared ||
                 (hunterDistanceSquared >= emergencyRadiusSquared &&
                  hunterDistanceSquared <= closestShootableOutsideEmergencyDistanceSquared));
            if (!couldImproveVisible && !couldImproveShootable) { continue; }

            // One visibility result feeds close-threat, medication, and firearm
            // policy. Physics LOS is sampled only on this 10 Hz perception pass.
            if (!character.CanSeeTarget(candidate)) { continue; }
            if (couldImproveVisible)
            {
                perceivedClosestVisibleThreat = candidate;
                closestVisibleDistanceSquared = hunterDistanceSquared;
            }
            if (!couldImproveShootable || !HasClearShotPath(firearm, candidate)) { continue; }

            if (hunterDistanceSquared <= closestShootableDistanceSquared)
            {
                perceivedShootableEnemy = candidate;
                closestShootableDistanceSquared = hunterDistanceSquared;
            }
            if (hunterDistanceSquared >= emergencyRadiusSquared &&
                hunterDistanceSquared <= closestShootableOutsideEmergencyDistanceSquared)
            {
                perceivedShootableEnemyOutsideEmergencyRadius = candidate;
                closestShootableOutsideEmergencyDistanceSquared = hunterDistanceSquared;
            }
        }

        // Center rays remain the fast path for every candidate. If the nearest
        // visible threat did not pass that test, try one friendly-safe limb scan.
        // This catches creatures whose center is hidden by their own geometry
        // without multiplying limb raycasts by the number of nearby enemies.
        bool nearestVisibleNeedsLimbFallback =
            hasUsableFirearm &&
            firearm != null &&
            rangedWeapon != null &&
            perceivedClosestVisibleThreat != null &&
            perceivedClosestVisibleThreat != perceivedShootableEnemy &&
            closestVisibleDistanceSquared < closestShootableDistanceSquared;
        if (nearestVisibleNeedsLimbFallback &&
            TryFindSafeDamageableLimbShot(
                firearm,
                rangedWeapon,
                perceivedClosestVisibleThreat,
                out _))
        {
            perceivedShootableEnemy = perceivedClosestVisibleThreat;
            closestShootableDistanceSquared = closestVisibleDistanceSquared;
            if (closestVisibleDistanceSquared >= emergencyRadiusSquared &&
                closestVisibleDistanceSquared <= closestShootableOutsideEmergencyDistanceSquared)
            {
                perceivedShootableEnemyOutsideEmergencyRadius = perceivedClosestVisibleThreat;
                closestShootableOutsideEmergencyDistanceSquared = closestVisibleDistanceSquared;
            }
        }

        if (hasUsableFirearm && perceivedShootableEnemy == null)
        {
            if (perceivedClosestVisibleThreat != null)
            {
                LogFireHold(
                    perceivedClosestVisibleThreat,
                    "perception:no-friendly-safe-center-or-limb-ray");
            }
            else if (perceivedPursuitTarget != null &&
                     Vector2.DistanceSquared(hunterPosition, perceivedPursuitTarget.WorldPosition) <= fireRangeSquared)
            {
                LogFireHold(perceivedPursuitTarget, "perception:in-range-not-visible");
            }
        }
    }

    private bool CachedThreatValid(
        Character candidate,
        float radius,
        bool excludeHandcuffed,
        bool includeBoundary = false)
    {
        if (candidate == null || radius <= 0f ||
            !IsEnvironmentEligible(candidate) ||
            (excludeHandcuffed && candidate.IsHandcuffed))
        {
            return false;
        }

        float distanceSquared = Vector2.DistanceSquared(
            character.WorldPosition,
            candidate.WorldPosition);
        float radiusSquared = radius * radius;
        // Panic thresholds intentionally use strict inequality: exactly 2 m does
        // not start panic, and exactly 4 m is considered outside the retreat band.
        // Medication retains its original inclusive unsafe boundary at FireRange.
        return includeBoundary
            ? distanceSquared <= radiusSquared
            : distanceSquared < radiusSquared;
    }

    private bool CachedShootableTargetValid(Character candidate, float minimumDistance)
    {
        if (candidate == null || !hasUsableFirearm || firearm == null || rangedWeapon == null ||
            !IsEnvironmentEligible(candidate))
        {
            return false;
        }

        float distanceSquared = Vector2.DistanceSquared(
            character.WorldPosition,
            candidate.WorldPosition);
        float minimum = Math.Max(0f, minimumDistance);
        return distanceSquared >= minimum * minimum &&
               distanceSquared <= FireRange * FireRange;
    }

    private Character FindClosestShootableEnemy(float minimumDistance = 0f)
    {
        RefreshPerceptionIfDue();
        Character candidate = minimumDistance <= 0f
            ? perceivedShootableEnemy
            : perceivedShootableEnemyOutsideEmergencyRadius;
        return CachedShootableTargetValid(candidate, minimumDistance)
            ? candidate
            : null;
    }

    private Character FindClosestPursuitTarget()
    {
        if (sentryMode) { return null; }
        RefreshPerceptionIfDue();
        return IsPursuitTargetValid(perceivedPursuitTarget)
            ? perceivedPursuitTarget
            : null;
    }

    private Character FindClosestMeleePursuitTarget()
    {
        if (!CanUseMeleeFallback()) { return null; }
        RefreshPerceptionIfDue();
        Character candidate = perceivedMeleePursuitTarget;
        return candidate != null &&
               IsEnvironmentEligible(candidate) &&
               IsWithinTerritory(candidate, EffectiveMeleeHuntRadius())
            ? candidate
            : null;
    }

    private bool IsEnvironmentEligible(Character candidate)
    {
        if (candidate == null || candidate == character || candidate.Removed || candidate.IsDead || candidate.IsUnconscious) { return false; }
        if (!HumanAIController.IsActive(candidate) || HumanAIController.IsFriendly(character, candidate)) { return false; }
        bool hunterInside = character.CurrentHull != null;
        bool targetInside = candidate.CurrentHull != null;
        return hunterInside == targetInside;
    }

    private bool IsPursuitTargetValid(Character candidate)
    {
        if (!IsEnvironmentEligible(candidate) || IsTemporarilyUnreachable(candidate)) { return false; }
        float radius = hasUsableFirearm ? searchRadius : EffectiveMeleeHuntRadius();
        return IsWithinTerritory(candidate, radius);
    }

    private bool CanUseMeleeFallback() =>
        character?.CurrentHull != null && !hasUsableFirearm && hasMeleeWeapon;

    private bool IsMeleeObjectiveStillValid()
    {
        if (firearmEmergencyMelee)
        {
            return meleeTarget != null &&
                   IsEnvironmentEligible(meleeTarget) &&
                   !meleeTarget.IsHandcuffed &&
                   Vector2.DistanceSquared(character.WorldPosition, meleeTarget.WorldPosition) <
                       FirearmEmergencyMeleeRadius * FirearmEmergencyMeleeRadius &&
                   character.CanSeeTarget(meleeTarget) &&
                   HasUsableEmergencyMeleeWeapon();
        }

        return CanUseMeleeFallback() &&
               meleeTarget != null &&
               IsEnvironmentEligible(meleeTarget) &&
               IsWithinTerritory(meleeTarget, EffectiveMeleeHuntRadius());
    }

    private bool CannotContinueHunt()
    {
        if (hasUsableFirearm) { return false; }
        if (character?.CurrentHull == null) { return true; }
        return !hasMeleeWeapon;
    }

    private float EffectiveMeleeHuntRadius() => Math.Max(searchRadius, MinimumMeleeHuntRadius);

    private Vector2 TerritoryCenter()
    {
        Character followed = GetCompanionFollowTarget();
        if (followed != null && !followed.Removed && !followed.IsDead) { return followed.WorldPosition; }
        if (huntMode == HuntMode.Guard)
        {
            Character guarded = GetGuardTarget();
            if (guarded != null) { return guarded.WorldPosition; }
        }
        if (huntMode == HuntMode.HoldPosition || sentryMode) { return CurrentHoldPosition(); }
        if (CanUseMeleeFallback())
        {
            CaptureMeleeFallbackAnchor();
            return meleeFallbackSubmarine == null || meleeFallbackSubmarine.Removed
                ? meleeFallbackAnchor
                : meleeFallbackAnchor + meleeFallbackSubmarine.Position;
        }
        return character?.WorldPosition ?? holdPosition;
    }

    private bool IsWithinTerritory(Character candidate, float radius)
    {
        if (candidate == null || radius < 0f) { return false; }
        return Vector2.DistanceSquared(TerritoryCenter(), candidate.WorldPosition) <= radius * radius;
    }

    private Vector2 CurrentHoldPosition() =>
        holdSubmarine == null || holdSubmarine.Removed
            ? holdPosition
            : holdPositionRelativeToSubmarine + holdSubmarine.Position;

    private void CaptureMeleeFallbackAnchor()
    {
        if (meleeFallbackAnchorCaptured || character == null) { return; }
        meleeFallbackAnchorCaptured = true;
        meleeFallbackSubmarine = character.Submarine;
        meleeFallbackAnchor = meleeFallbackSubmarine == null
            ? character.WorldPosition
            : character.WorldPosition - meleeFallbackSubmarine.Position;
    }

    private void QueueApproach(Character enemy)
    {
        if (enemy == null || sentryMode || !hasUsableFirearm) { return; }
        if (approachObjective != null && approachObjective.Target != enemy)
        {
            RemoveApproachObjective();
        }

        bool hunterInside = character.CurrentHull != null;
        if (TryAddSubObjective(ref approachObjective,
            () => new AIObjectiveGoTo(enemy, character, objectiveManager, repeat: true, getDivingGearIfNeeded: !hunterInside,
                closeEnough: hunterInside ? InteriorApproachCloseEnough : ApproachCloseEnough)
            {
                AllowGoingOutside = !hunterInside,
                AlwaysUseEuclideanDistance = false,
                ExtraDistanceOutsideSub = 0f,
                ExtraDistanceWhileSwimming = 0f,
                IgnoreIfTargetDead = true,
                SpeakIfFails = false,
                UsePathingOutside = !hunterInside,
                TargetName = enemy.DisplayName
            },
            onAbandon: () => BlacklistUnreachable(enemy),
            onCompleted: () => { }))
        {
            ReportClosing(enemy);
            approachObjective.requiredCondition = () =>
                enemy == null || !IsPursuitTargetValid(enemy) || FindClosestShootableEnemy() != null;
            LogStep($"approach queued target={TargetText(enemy)} inside={hunterInside} closeEnough={(hunterInside ? InteriorApproachCloseEnough : ApproachCloseEnough):0} outsideWaypoints={!hunterInside}");
        }

        StatusText = $"Approaching {enemy.DisplayName}.";
        OutcomeCode = "approaching";
    }

    private void BlacklistUnreachable(Character enemy)
    {
        if (enemy != null && IsEnvironmentEligible(enemy))
        {
            unreachableUntil[enemy] = Timing.TotalTime + UnreachableRetrySeconds;
            LogFail($"target temporarily unreachable target={TargetText(enemy)} retryIn={UnreachableRetrySeconds:0.0}s");
        }
        if (pursuitTarget == enemy) { pursuitTarget = null; }
        InvalidatePerception();
        RemoveApproachObjective();
    }

    private bool IsTemporarilyUnreachable(Character enemy) =>
        enemy != null && unreachableUntil.TryGetValue(enemy, out double until) && Timing.TotalTime < until;

    private void PurgeExpiredUnreachableEntries()
    {
        if (unreachableUntil.Count == 0) { return; }
        double now = Timing.TotalTime;
        unreachablePurgeScratch.Clear();
        foreach (KeyValuePair<Character, double> pair in unreachableUntil)
        {
            if (pair.Key == null || pair.Key.Removed || now >= pair.Value)
            {
                unreachablePurgeScratch.Add(pair.Key);
            }
        }
        foreach (Character enemy in unreachablePurgeScratch)
        {
            unreachableUntil.Remove(enemy);
        }
        unreachablePurgeScratch.Clear();
    }

    private void EngageMelee(Character enemy) => EngageMeleeInternal(enemy, firearmEmergency: false);

    private void EngageFirearmEmergencyMelee(Character enemy) => EngageMeleeInternal(enemy, firearmEmergency: true);

    private void EngageMeleeInternal(Character enemy, bool firearmEmergency)
    {
        // Normal fallback remains indoor-only and only applies once firearms are
        // unusable. Emergency melee is intentionally different: after a failed
        // firearm retreat it may operate while swimming/outside, but only inside
        // the strict 2 m emergency radius.
        bool valid = firearmEmergency
            ? firearmEmergencyMelee &&
              enemy != null &&
              IsEnvironmentEligible(enemy) &&
              !enemy.IsHandcuffed &&
              Vector2.DistanceSquared(character.WorldPosition, enemy.WorldPosition) <
                  FirearmEmergencyMeleeRadius * FirearmEmergencyMeleeRadius &&
              character.CanSeeTarget(enemy) &&
              HasUsableEmergencyMeleeWeapon()
            : enemy != null && meleeWeapon != null && CanUseMeleeFallback();

        if (!valid)
        {
            RemoveMeleeObjectiveAndHolster();
            return;
        }

        if (meleeObjective != null && meleeTarget != enemy) { RemoveMeleeObjectiveAndHolster(); }
        meleeTarget = enemy;
        if (meleeObjective == null)
        {
            meleeHeldBeforeCombat.Clear();
            if (character != null)
            {
                foreach (Item heldItem in character.HeldItems)
                {
                    if (heldItem != null) { meleeHeldBeforeCombat.Add(heldItem); }
                }
            }

            ReportClosing(enemy);
            TryAddSubObjective(ref meleeObjective,
                () => new AIObjectiveCombat(character, enemy, AIObjectiveCombat.CombatMode.Offensive, objectiveManager, priorityModifier: 1f),
                onAbandon: RemoveMeleeObjectiveAndHolster,
                onCompleted: RemoveMeleeObjectiveAndHolster);
            LogStep(
                firearmEmergency
                    ? $"emergency melee engaged target={TargetText(enemy)} weapon={ItemText(meleeWeapon)}"
                    : $"melee fallback engaged target={TargetText(enemy)} weapon={ItemText(meleeWeapon)}");
        }
        StatusText = firearmEmergency
            ? $"Retreat blocked; engaging {enemy.DisplayName} with melee."
            : $"Engaging {enemy.DisplayName} with melee.";
        OutcomeCode = firearmEmergency ? "firearm_retreat_failed_melee" : "melee_engaging";
        if (firearmEmergency) { PinFirearmEmergencyMeleeWeapon(); }
    }

    private AIObjectiveGoTo GetCompanionFollowObjective()
    {
        if (objectiveManager?.CurrentOrders == null) { return null; }
        foreach (Order order in objectiveManager.CurrentOrders)
        {
            if (order?.Objective is AIObjectiveGoTo goTo && goTo.IsFollowOrder) { return goTo; }
        }
        return null;
    }

    private Character GetCompanionFollowTarget() => GetCompanionFollowObjective()?.Target as Character;

    private bool ForceCompanionFollow(float deltaTime)
    {
        AIObjectiveGoTo follow = GetCompanionFollowObjective();
        if (follow == null) { return false; }
        follow.FaceTargetOnCompleted = false;
        follow.ForceAct(deltaTime);
        return true;
    }

    private void ReturnToHoldPositionWhenSafe(float deltaTime)
    {
        Vector2 anchor = CurrentHoldPosition();
        if (Vector2.DistanceSquared(character.WorldPosition, anchor) <= HoldPositionTolerance * HoldPositionTolerance)
        {
            RemoveReturnObjective();
            if (character?.AnimController?.InWater == true) { HoldPositionInWater(deltaTime); }
            return;
        }

        if (character?.AnimController?.InWater == true)
        {
            RemoveReturnObjective();
            HoldPositionInWater(deltaTime);
            return;
        }

        if (returnObjective != null) { return; }
        returnTarget = new HoldPositionTarget(
            holdSubmarine == null ? holdPosition : holdPositionRelativeToSubmarine,
            holdSubmarine != null && !holdSubmarine.Removed ? holdSubmarine : null);
        TryAddSubObjective(ref returnObjective,
            () => new AIObjectiveGoTo(returnTarget, character, objectiveManager)
            {
                AllowGoingOutside = false,
                AlwaysUseEuclideanDistance = false,
                UsePathingOutside = false,
                CloseEnough = HoldPositionTolerance,
                SpeakIfFails = false,
                TargetName = "held position"
            },
            onCompleted: RemoveReturnObjective,
            onAbandon: RemoveReturnObjective);
    }

    private Character GetGuardTarget()
    {
        if (huntMode != HuntMode.Guard || guardedTargetId == 0) { return null; }
        return Character.CharacterList.FirstOrDefault(candidate => candidate != null && candidate.ID == guardedTargetId);
    }

    private bool IsGuardTargetDead()
    {
        if (huntMode != HuntMode.Guard || guardDeathHandled) { return false; }
        Character guarded = GetGuardTarget();
        return guarded == null || guarded.Removed || guarded.IsDead;
    }

    private void TransitionDeadGuardToHold()
    {
        if (guardDeathHandled) { return; }
        guardDeathHandled = true;
        Character guarded = GetGuardTarget();
        string targetName = guarded?.DisplayName ?? "my guard target";
        string fallback = $"{targetName} is down. Holding this position.";
        AI_NPCs.Plugin.TransitionGuardToHold(character, guardedTargetId, fallback);
        CleanupOwnedState(holster: true);
        finished = true;
        IsCompleted = true;
        LogStep($"guard target dead; transitioned to hold target={targetName} id={guardedTargetId}");
    }

    private void ReportClosing(Character enemy)
    {
        if (enemy == null || !closingReports.Add(enemy)) { return; }
        string fallback = $"Contact—closing on {enemy.DisplayName}.";
        AI_NPCs.Plugin.QueueNaturalOrderReport(
            character,
            $"Report that you have spotted {enemy.DisplayName} and are closing in to engage.",
            $"hunt_closing_{enemy.ID}",
            "Respond with one short, urgent soldier or submariner contact report. Name the target. Do not add explanation.",
            2.0,
            fallback);
    }

    private void ReportFiring(Character enemy)
    {
        if (enemy == null || !firingReports.Add(enemy)) { return; }
        string fallback = $"Weapons hot—firing on {enemy.DisplayName}!";
        AI_NPCs.Plugin.QueueNaturalOrderReport(
            character,
            $"Report that you are opening fire on {enemy.DisplayName} now.",
            $"hunt_firing_{enemy.ID}",
            "Respond with one short, urgent soldier or submariner firing call. Name the target. Do not add explanation.",
            2.0,
            fallback);
    }

    private void HoldPositionInWater(float deltaTime)
    {
        if (character?.AnimController?.InWater != true || character.AIController?.SteeringManager == null) { return; }
        Vector2 toAnchor = CurrentHoldPosition() - character.WorldPosition;
        float error = toAnchor.Length();
        Vector2 desired = Vector2.Zero;
        if (error > HoldPositionTolerance)
        {
            desired = toAnchor / Math.Max(error, 0.001f) * MathHelper.Clamp(error / HoldPositionFullSteerDistance, 0.15f, 1f);
        }

        Vector2 command = desired;
        Vector2 current = SampleLevelCurrent(character);
        if (current.LengthSquared() > CurrentDeadZone * CurrentDeadZone && character.AnimController?.Collider != null)
        {
            Vector2 actualVelocity = character.AnimController.Collider.LinearVelocity;
            command = desired - current * CurrentFeedForwardGain + (desired - actualVelocity) * CurrentVelocityFeedbackGain;
            command = ClampLength(command, CurrentCompensationMaxSteer);
        }
        if (command.LengthSquared() > 0.0001f)
        {
            character.AIController.SteeringManager.SteeringManual(deltaTime, command);
        }
    }

    private static Vector2 SampleLevelCurrent(Character sampleCharacter)
    {
        if (sampleCharacter?.AnimController?.Collider == null) { return Vector2.Zero; }
        var level = Level.Loaded;
        if (level?.LevelObjectManager == null) { return Vector2.Zero; }

        Vector2 totalFlowDisplay = Vector2.Zero;
        foreach (LevelObject levelObject in level.LevelObjectManager.GetAllObjects(sampleCharacter.WorldPosition, 100f))
        {
            if (levelObject?.Triggers == null) { continue; }
            foreach (LevelTrigger trigger in levelObject.Triggers)
            {
                if (trigger?.PhysicsBody == null || !trigger.Triggerers.Contains(sampleCharacter)) { continue; }
                Vector2 flow = trigger.GetWaterFlowVelocity();
                if (flow.LengthSquared() < 0.0001f) { continue; }
                if (trigger.ForceFalloff)
                {
                    float falloff = MathHelper.Clamp(LevelTrigger.GetDistanceFactor(
                        sampleCharacter.AnimController.Collider, trigger.PhysicsBody, trigger.ColliderRadius), 0f, 1f);
                    flow *= falloff;
                }
                totalFlowDisplay += flow;
            }
        }
        return ConvertUnits.ToSimUnits(totalFlowDisplay);
    }

    private static Vector2 ClampLength(Vector2 value, float maxLength)
    {
        float lengthSq = value.LengthSquared();
        if (maxLength <= 0f || lengthSq < 0.0001f) { return Vector2.Zero; }
        if (lengthSq <= maxLength * maxLength) { return value; }
        return value / (float)Math.Sqrt(lengthSq) * maxLength;
    }

    private void RefreshWeapons(bool tryReload)
    {
        Item previousFirearm = firearm;
        RangedWeapon previousRangedWeapon = rangedWeapon;
        Item previousMeleeWeapon = meleeWeapon;
        bool previouslyUsableFirearm = hasUsableFirearm;
        bool previouslyHadMeleeWeapon = hasMeleeWeapon;
        hasUsableFirearm = TrySelectUsableFirearm(out firearm, out rangedWeapon, tryReload);
        hasMeleeWeapon = TrySelectMeleeWeapon(out meleeWeapon);
        if (previousFirearm != firearm ||
            previousRangedWeapon != rangedWeapon ||
            previousMeleeWeapon != meleeWeapon ||
            previouslyUsableFirearm != hasUsableFirearm ||
            previouslyHadMeleeWeapon != hasMeleeWeapon)
        {
            InvalidatePerception();
        }
        if (hasUsableFirearm)
        {
            pendingCannotFight = false;
            meleeFallbackAnchorCaptured = false;
            meleeFallbackSubmarine = null;
        }
    }

    private bool TrySelectUsableFirearm(out Item selectedItem, out RangedWeapon selectedWeapon, bool tryReload)
    {
        selectedItem = null;
        selectedWeapon = null;
        if (character?.Inventory == null) { return false; }

        IEnumerable<Item> candidates = IsFirearm(firearm)
            ? new[] { firearm }.Concat(character.Inventory.AllItems.Where(item => item != firearm))
            : character.Inventory.AllItems;
        foreach (Item item in candidates)
        {
            RangedWeapon candidate = item?.GetComponent<RangedWeapon>();
            if (candidate == null) { continue; }
            if (candidate.IsEmpty(character) && (!tryReload || !TryReload(item, candidate))) { continue; }
            selectedItem = item;
            selectedWeapon = candidate;
            return true;
        }
        return false;
    }

    private bool TrySelectMeleeWeapon(out Item selectedItem)
    {
        selectedItem = FindUsableMeleeWeapon(character);
        return selectedItem != null;
    }

    private bool TryReload(Item weaponItem, RangedWeapon weapon)
    {
        if (weaponItem?.OwnInventory == null || weapon == null || !weaponItem.IsInteractable(character)) { return false; }
        HumanAIController.UnequipEmptyItems(weaponItem, allowDestroying: false);
        if (!weapon.IsEmpty(character)) { return true; }

        Item ammunition = FindCompatibleMagazine(weaponItem, weapon);
        ItemContainer container = weaponItem.GetComponent<ItemContainer>();
        if (ammunition == null || container?.Inventory == null) { return false; }
        bool loaded = container.Inventory.TryPutItem(ammunition, user: character);
        if (loaded)
        {
            // Reloading owns Aim/Shoot for this frame, but retreat steering must
            // continue so reloading cannot restart the backpedal/path state.
            ClearFireInputs();
            LogStep($"reloaded firearm={ItemText(weaponItem)} magazine={ItemText(ammunition)}");
        }
        return loaded && !weapon.IsEmpty(character);
    }

    private Item FindCompatibleMagazine(Item weaponItem, RangedWeapon weapon)
    {
        if (weaponItem == null || weapon == null || character?.Inventory == null) { return null; }
        if (!weapon.RequiredItems.TryGetValue(RelatedItem.RelationType.Contained, out var requirements)) { return null; }
        foreach (RelatedItem requirement in requirements)
        {
            Item ammunition = character.Inventory.FindItem(i =>
                i != null && i != weaponItem && i.Condition > 0f && !IsInsideHeadset(i) &&
                requirement.MatchesItem(i) && i.IsInteractable(character), recursive: true);
            if (ammunition != null) { return ammunition; }
        }
        return null;
    }

    private static bool IsInsideHeadset(Item item) =>
        item?.ParentInventory?.Owner is Item owner && owner.HasTag(Tags.MobileRadio);

    private static Vector2 GetFirearmMuzzleSimPosition(Item weaponItem, RangedWeapon weapon) =>
        weaponItem.SimPosition + (weapon?.TransformedBarrelPos ?? Vector2.Zero);

    private static Vector2 GetLimbSimPositionRelativeToWeapon(
        Item weaponItem,
        Character enemy,
        Limb limb)
    {
        Vector2 enemyCenter = Submarine.GetRelativeSimPosition(from: weaponItem, to: enemy);
        return enemyCenter + (limb.SimPosition - enemy.SimPosition);
    }

    private static bool IsDamageableTargetLimb(Limb limb, Character enemy) =>
        limb != null &&
        limb.character == enemy &&
        !limb.Removed &&
        !limb.IsSevered &&
        !limb.Hidden &&
        !limb.Disabled &&
        !limb.IgnoreCollisions &&
        limb.HealthIndex >= 0 &&
        limb.body?.Enabled == true;

    private bool TryGetPrecisionAimSolution(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        float weaponsSkill,
        out Limb aimLimb,
        out PrecisionAimRegionKind aimKind,
        out float aimTolerance,
        out bool rayValidatedNow)
    {
        aimLimb = null;
        aimKind = PrecisionAimRegionKind.None;
        aimTolerance = PrecisionAimMaximumTolerance;
        rayValidatedNow = false;

        int skillTier = GetPrecisionAimSkillTier(weaponsSkill);
        if (skillTier == 0 || weaponItem == null || weapon == null || enemy == null)
        {
            if (precisionAimTarget != null) { InvalidatePrecisionAimSolution(); }
            return false;
        }

        double now = Timing.TotalTime;
        bool identityMatches =
            precisionAimTarget == enemy &&
            precisionAimWeaponItem == weaponItem &&
            precisionAimWeapon == weapon &&
            precisionAimSkillTier == skillTier;
        bool selectedLimbInvalid =
            precisionAimLimb != null &&
            !IsDamageableTargetLimb(precisionAimLimb, enemy);
        if (!identityMatches || selectedLimbInvalid || now >= nextPrecisionAimRefreshTime)
        {
            rayValidatedNow = RefreshPrecisionAimSolution(
                weaponItem,
                weapon,
                enemy,
                weaponsSkill,
                skillTier,
                now);
        }

        if (!IsDamageableTargetLimb(precisionAimLimb, enemy)) { return false; }
        aimLimb = precisionAimLimb;
        aimKind = precisionAimKind;
        aimTolerance = precisionAimTolerance;
        return true;
    }

    private bool RefreshPrecisionAimSolution(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        float weaponsSkill,
        int skillTier,
        double now)
    {
        Projectile loadedProjectile = null;
        try
        {
            loadedProjectile = weapon.FindProjectile(triggerOnUseOnContainers: false);
        }
        catch (Exception ex)
        {
            if (AI_NPCs.Plugin.IsLuaDebugCombatOrdersEnabled())
            {
                LogFail($"precision projectile lookup failed firearm={ItemText(weaponItem)} error={ex.Message}");
            }
        }

        bool mayRetainPrevious =
            precisionAimTarget == enemy &&
            precisionAimWeaponItem == weaponItem &&
            precisionAimWeapon == weapon &&
            precisionAimProjectile == loadedProjectile &&
            precisionAimSkillTier == skillTier &&
            IsDamageableTargetLimb(precisionAimLimb, enemy);
        Limb previousLimb = mayRetainPrevious ? precisionAimLimb : null;

        precisionAimTarget = enemy;
        precisionAimWeaponItem = weaponItem;
        precisionAimWeapon = weapon;
        precisionAimProjectile = loadedProjectile;
        precisionAimSkillTier = skillTier;
        precisionAimLimb = null;
        precisionAimKind = PrecisionAimRegionKind.None;
        precisionAimTolerance = PrecisionAimMaximumTolerance;
        int staggerBucket = character == null ? 0 : character.ID % 5;
        nextPrecisionAimRefreshTime =
            now + PrecisionAimRefreshIntervalSeconds + staggerBucket * 0.002;

        if (enemy.AnimController?.Limbs == null)
        {
            LogPrecisionAimDecision(enemy, weaponsSkill, default, "target-has-no-limbs", now);
            return false;
        }

        Attack attack = loadedProjectile?.Attack;
        if (precisionAimProfileProjectile != loadedProjectile ||
            precisionAimProfileAttack != attack ||
            precisionAimProfileTarget != enemy)
        {
            BuildPrecisionAfflictionProfiles(attack, enemy);
            precisionAimProfileProjectile = loadedProjectile;
            precisionAimProfileAttack = attack;
            precisionAimProfileTarget = enemy;
        }
        float penetration = MathHelper.Clamp(
            weapon.Penetration + (attack?.Penetration ?? 0f),
            0f,
            1f);
        Vector2 muzzleInEnemyFrame = GetFirearmMuzzleSimPositionRelativeToEnemy(
            weaponItem,
            weapon,
            enemy);
        bool prioritizeVulnerable =
            weaponsSkill >= PrecisionAimVulnerablePriorityWeaponsSkill;
        PrecisionAimCandidate best = default;
        PrecisionAimCandidate secondBest = default;
        PrecisionAimCandidate previous = default;
        Limb[] limbs = enemy.AnimController.Limbs;
        for (int i = 0; i < limbs.Length; i++)
        {
            Limb limb = limbs[i];
            if (!IsDamageableTargetLimb(limb, enemy)) { continue; }

            float effectiveness = EvaluateLimbEffectiveness(
                limb,
                precisionAfflictionProfiles,
                muzzleInEnemyFrame,
                penetration,
                out bool activeDeflection,
                out PrecisionAimModifierSource modifierSource);
            PrecisionAimRegionKind kind;
            if (activeDeflection || effectiveness < 1f - PrecisionAimNeutralTolerance)
            {
                continue;
            }
            if (effectiveness > 1f + PrecisionAimNeutralTolerance)
            {
                kind = PrecisionAimRegionKind.Vulnerable;
            }
            else
            {
                kind = PrecisionAimRegionKind.Normal;
            }

            PrecisionAimCandidate candidate = BuildPrecisionAimCandidate(
                weaponItem,
                weapon,
                enemy,
                limb,
                kind,
                effectiveness,
                modifierSource,
                i);
            if (!candidate.IsValid) { continue; }
            if (limb == previousLimb) { previous = candidate; }
            InsertPrecisionAimCandidate(
                candidate,
                prioritizeVulnerable,
                ref best,
                ref secondBest);
        }

        if (!best.IsValid)
        {
            LogPrecisionAimDecision(
                enemy,
                weaponsSkill,
                default,
                "no-normal-or-vulnerable-candidate",
                now);
            return false;
        }

        PrecisionAimCandidate first = best;
        if (previous.IsValid &&
            SamePrecisionPriorityBucket(previous, best, prioritizeVulnerable) &&
            previous.Score >= best.Score * PrecisionAimHysteresisRatio)
        {
            first = previous;
        }
        PrecisionAimCandidate second = first.Limb == best.Limb ? secondBest : best;

        int raysUsed = 0;
        if (TryValidatePrecisionCandidate(
                weaponItem,
                weapon,
                enemy,
                first,
                ref raysUsed))
        {
            SetPrecisionAimCandidate(first);
            LogPrecisionAimDecision(enemy, weaponsSkill, first, "selected", now);
            return true;
        }
        if (second.IsValid &&
            second.Limb != first.Limb &&
            raysUsed < PrecisionAimCandidateRayBudget &&
            TryValidatePrecisionCandidate(
                weaponItem,
                weapon,
                enemy,
                second,
                ref raysUsed))
        {
            SetPrecisionAimCandidate(second);
            LogPrecisionAimDecision(enemy, weaponsSkill, second, "selected", now);
            return true;
        }

        LogPrecisionAimDecision(enemy, weaponsSkill, default, "top-two-not-exposed", now);
        return false;
    }

    private bool TryValidatePrecisionCandidate(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        PrecisionAimCandidate candidate,
        ref int raysUsed)
    {
        if (!candidate.IsValid || raysUsed >= PrecisionAimCandidateRayBudget) { return false; }
        raysUsed++;
        return HasClearShotPathToExactLimb(weaponItem, weapon, enemy, candidate.Limb);
    }

    private void SetPrecisionAimCandidate(PrecisionAimCandidate candidate)
    {
        precisionAimLimb = candidate.Limb;
        precisionAimKind = candidate.Kind;
        precisionAimTolerance = candidate.AimTolerance;
    }

    private void SuppressPrecisionAimUntilNextRefresh()
    {
        precisionAimLimb = null;
        precisionAimKind = PrecisionAimRegionKind.None;
        precisionAimTolerance = PrecisionAimMaximumTolerance;
        nextPrecisionAimRefreshTime = Math.Max(
            nextPrecisionAimRefreshTime,
            Timing.TotalTime + PrecisionAimRefreshIntervalSeconds);
    }

    private void InvalidatePrecisionAimSolution()
    {
        precisionAimTarget = null;
        precisionAimWeaponItem = null;
        precisionAimWeapon = null;
        precisionAimProjectile = null;
        precisionAimProfileProjectile = null;
        precisionAimProfileAttack = null;
        precisionAimProfileTarget = null;
        precisionAfflictionProfiles.Clear();
        precisionAimLimb = null;
        precisionAimKind = PrecisionAimRegionKind.None;
        precisionAimTolerance = PrecisionAimMaximumTolerance;
        precisionAimSkillTier = 0;
        nextPrecisionAimRefreshTime = 0.0;
    }

    private static int GetPrecisionAimSkillTier(float weaponsSkill)
    {
        if (weaponsSkill >= PrecisionAimVulnerablePriorityWeaponsSkill) { return 2; }
        return weaponsSkill >= PrecisionAimMinimumWeaponsSkill ? 1 : 0;
    }

    private static PrecisionAimCandidate BuildPrecisionAimCandidate(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        Limb limb,
        PrecisionAimRegionKind kind,
        float effectiveness,
        PrecisionAimModifierSource modifierSource,
        int stableIndex)
    {
        if (weaponItem == null || weapon == null || enemy == null || limb?.body == null)
        {
            return default;
        }

        float area = GetPrecisionLimbArea(limb);
        float hitRadius = Math.Max((float)Math.Sqrt(area / Math.PI), 0.01f);
        Vector2 muzzle = GetFirearmMuzzleSimPosition(weaponItem, weapon);
        Vector2 limbPosition = GetLimbSimPositionRelativeToWeapon(weaponItem, enemy, limb);
        float distance = Math.Max(Vector2.Distance(muzzle, limbPosition), 0.05f);
        float centerOffset = Vector2.Distance(limb.SimPosition, enemy.SimPosition);
        float centrality = 1f / (1f + centerOffset * 0.20f);
        float effectivenessWeight = kind == PrecisionAimRegionKind.Vulnerable
            ? (float)Math.Sqrt(MathHelper.Clamp(effectiveness, 1f, 4f))
            : 1f;
        float score = hitRadius / distance * centrality * effectivenessWeight;
        float tolerance = MathHelper.Clamp(
            (float)Math.Atan2(hitRadius, distance),
            PrecisionAimMinimumTolerance,
            PrecisionAimMaximumTolerance);
        return new PrecisionAimCandidate(
            limb,
            kind,
            effectiveness,
            Math.Max(score, 0.000001f),
            tolerance,
            stableIndex,
            modifierSource);
    }

    private static float GetPrecisionLimbArea(Limb limb)
    {
        if (limb?.body == null) { return 0.0001f; }
        float radius = Math.Abs(limb.body.Radius);
        float width = Math.Abs(limb.body.Width);
        float height = Math.Abs(limb.body.Height);
        if (radius > 0.0001f)
        {
            float length = Math.Max(width, height);
            return Math.Max(
                (float)Math.PI * radius * radius +
                Math.Max(0f, length - radius * 2f) * radius * 2f,
                0.0001f);
        }
        return Math.Max(width, 0.01f) * Math.Max(height, 0.01f);
    }

    private static void InsertPrecisionAimCandidate(
        PrecisionAimCandidate candidate,
        bool prioritizeVulnerable,
        ref PrecisionAimCandidate best,
        ref PrecisionAimCandidate secondBest)
    {
        if (IsBetterPrecisionAimCandidate(candidate, best, prioritizeVulnerable))
        {
            secondBest = best;
            best = candidate;
        }
        else if (IsBetterPrecisionAimCandidate(candidate, secondBest, prioritizeVulnerable))
        {
            secondBest = candidate;
        }
    }

    private static bool IsBetterPrecisionAimCandidate(
        PrecisionAimCandidate candidate,
        PrecisionAimCandidate current,
        bool prioritizeVulnerable)
    {
        if (!candidate.IsValid) { return false; }
        if (!current.IsValid) { return true; }
        if (prioritizeVulnerable && candidate.Kind != current.Kind)
        {
            return candidate.Kind == PrecisionAimRegionKind.Vulnerable;
        }
        if (candidate.Score > current.Score + 0.000001f) { return true; }
        if (current.Score > candidate.Score + 0.000001f) { return false; }
        return candidate.StableIndex < current.StableIndex;
    }

    private static bool SamePrecisionPriorityBucket(
        PrecisionAimCandidate first,
        PrecisionAimCandidate second,
        bool prioritizeVulnerable) =>
        !prioritizeVulnerable || first.Kind == second.Kind;

    private static Vector2 GetFirearmMuzzleSimPositionRelativeToEnemy(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy)
    {
        Vector2 weaponCenter = Submarine.GetRelativeSimPosition(from: enemy, to: weaponItem);
        return weaponCenter + (weapon?.TransformedBarrelPos ?? Vector2.Zero);
    }

    private void BuildPrecisionAfflictionProfiles(Attack attack, Character enemy)
    {
        precisionAfflictionProfiles.Clear();
        if (attack?.Afflictions == null) { return; }
        foreach (Affliction affliction in attack.Afflictions.Keys)
        {
            if (affliction == null) { continue; }
            float weight = GetPrecisionAfflictionWeight(affliction, enemy);
            float baseProbability = MathHelper.Clamp(affliction.Probability, 0f, 1f);
            if (weight <= 0.0001f || baseProbability <= 0.0001f) { continue; }
            precisionAfflictionProfiles.Add(new PrecisionAfflictionProfile(
                affliction,
                weight,
                baseProbability));
        }
    }

    private static float EvaluateLimbEffectiveness(
        Limb limb,
        List<PrecisionAfflictionProfile> afflictionProfiles,
        Vector2 sourceSimPosition,
        float penetration,
        out bool activeDeflection,
        out PrecisionAimModifierSource modifierSource)
    {
        activeDeflection = false;
        modifierSource = PrecisionAimModifierSource.None;
        float baseTotal = 0f;
        float effectiveTotal = 0f;
        if (afflictionProfiles != null)
        {
            foreach (PrecisionAfflictionProfile profile in afflictionProfiles)
            {
                var evaluation = new PrecisionModifierEvaluation(profile.BaseProbability);
                EvaluatePrecisionModifiers(
                    limb,
                    profile.Affliction,
                    profile.BaseProbability,
                    sourceSimPosition,
                    penetration,
                    ref evaluation);
                float baseContribution = profile.Weight * profile.BaseProbability;
                baseTotal += baseContribution;
                float applicationProbability = evaluation.FoundMatching
                    ? evaluation.ApplicationProbability
                    : profile.BaseProbability;
                effectiveTotal +=
                    profile.Weight *
                    applicationProbability *
                    evaluation.DamageMultiplier;
                activeDeflection |= evaluation.ActiveDeflection;
                modifierSource |= evaluation.ModifierSource;
            }
        }

        if (baseTotal > 0.0001f)
        {
            return MathHelper.Clamp(effectiveTotal / baseTotal, 0f, 100f);
        }
        return EvaluateGenericDirectLimbEffectiveness(
            limb,
            sourceSimPosition,
            penetration,
            out activeDeflection,
            out modifierSource);
    }

    private static float GetPrecisionAfflictionWeight(Affliction affliction, Character enemy)
    {
        try
        {
            float vitalityDecrease = Math.Abs(
                affliction.GetVitalityDecrease(enemy?.CharacterHealth));
            return float.IsFinite(vitalityDecrease) ? vitalityDecrease : 0f;
        }
        catch
        {
            return 0f;
        }
    }

    private static void EvaluatePrecisionModifiers(
        Limb limb,
        Affliction affliction,
        float baseProbability,
        Vector2 sourceSimPosition,
        float penetration,
        ref PrecisionModifierEvaluation evaluation)
    {
        if (limb?.DamageModifiers != null)
        {
            foreach (DamageModifier modifier in limb.DamageModifiers)
            {
                ApplyPrecisionModifier(
                    limb,
                    modifier,
                    affliction,
                    baseProbability,
                    sourceSimPosition,
                    penetration,
                    PrecisionAimModifierSource.Intrinsic,
                    ref evaluation);
            }
        }
        if (limb?.WearingItems == null) { return; }
        foreach (WearableSprite wearable in limb.WearingItems)
        {
            if (wearable?.WearableComponent?.DamageModifiers == null) { continue; }
            foreach (DamageModifier modifier in wearable.WearableComponent.DamageModifiers)
            {
                ApplyPrecisionModifier(
                    limb,
                    modifier,
                    affliction,
                    baseProbability,
                    sourceSimPosition,
                    penetration,
                    PrecisionAimModifierSource.Wearable,
                    ref evaluation);
            }
        }
    }

    private static void ApplyPrecisionModifier(
        Limb limb,
        DamageModifier modifier,
        Affliction affliction,
        float baseProbability,
        Vector2 sourceSimPosition,
        float penetration,
        PrecisionAimModifierSource source,
        ref PrecisionModifierEvaluation evaluation)
    {
        if (modifier == null || !modifier.MatchesAffliction(affliction)) { return; }
        if (!float.IsFinite(modifier.DamageMultiplier) ||
            !float.IsFinite(modifier.ProbabilityMultiplier))
        {
            return;
        }

        evaluation.FoundMatching = true;
        float threshold = MathHelper.Clamp(
            baseProbability * Math.Max(modifier.ProbabilityMultiplier, 0f),
            0f,
            1f);
        if (Math.Abs(threshold - baseProbability) > 0.0001f)
        {
            evaluation.ModifierSource |= source;
        }
        if (threshold < evaluation.ApplicationProbability)
        {
            evaluation.ApplicationProbability = threshold;
        }
        if (!limb.SectorHit(modifier.ArmorSectorInRadians, sourceSimPosition)) { return; }

        evaluation.ModifierSource |= source;
        float multiplier = MathHelper.Clamp(modifier.DamageMultiplier, 0f, 20f);
        if (modifier.DeflectProjectiles && multiplier < 1f)
        {
            multiplier = MathHelper.Lerp(multiplier, 1f, penetration);
        }
        evaluation.DamageMultiplier = MathHelper.Clamp(
            evaluation.DamageMultiplier * multiplier,
            0f,
            100f);
        if (modifier.DeflectProjectiles && penetration < 0.95f)
        {
            evaluation.ActiveDeflection = true;
        }
    }

    private static float EvaluateGenericDirectLimbEffectiveness(
        Limb limb,
        Vector2 sourceSimPosition,
        float penetration,
        out bool activeDeflection,
        out PrecisionAimModifierSource modifierSource)
    {
        var evaluation = new PrecisionModifierEvaluation(1f);
        if (limb?.DamageModifiers != null)
        {
            foreach (DamageModifier modifier in limb.DamageModifiers)
            {
                ApplyGenericDirectPrecisionModifier(
                    limb,
                    modifier,
                    sourceSimPosition,
                    penetration,
                    PrecisionAimModifierSource.Intrinsic,
                    ref evaluation);
            }
        }
        if (limb?.WearingItems != null)
        {
            foreach (WearableSprite wearable in limb.WearingItems)
            {
                if (wearable?.WearableComponent?.DamageModifiers == null) { continue; }
                foreach (DamageModifier modifier in wearable.WearableComponent.DamageModifiers)
                {
                    ApplyGenericDirectPrecisionModifier(
                        limb,
                        modifier,
                        sourceSimPosition,
                        penetration,
                        PrecisionAimModifierSource.Wearable,
                        ref evaluation);
                }
            }
        }

        activeDeflection = evaluation.ActiveDeflection;
        modifierSource = evaluation.ModifierSource;
        float applicationProbability = evaluation.FoundMatching
            ? evaluation.ApplicationProbability
            : 1f;
        return MathHelper.Clamp(
            applicationProbability * evaluation.DamageMultiplier,
            0f,
            100f);
    }

    private static void ApplyGenericDirectPrecisionModifier(
        Limb limb,
        DamageModifier modifier,
        Vector2 sourceSimPosition,
        float penetration,
        PrecisionAimModifierSource source,
        ref PrecisionModifierEvaluation evaluation)
    {
        AfflictionPrefab directDamage = AfflictionPrefab.InternalDamage;
        if (modifier == null || directDamage == null ||
            !modifier.MatchesAffliction(directDamage.Identifier, directDamage.AfflictionType))
        {
            return;
        }
        if (!float.IsFinite(modifier.DamageMultiplier) ||
            !float.IsFinite(modifier.ProbabilityMultiplier))
        {
            return;
        }

        evaluation.FoundMatching = true;
        float threshold = MathHelper.Clamp(modifier.ProbabilityMultiplier, 0f, 1f);
        if (Math.Abs(threshold - 1f) > 0.0001f)
        {
            evaluation.ModifierSource |= source;
        }
        if (threshold < evaluation.ApplicationProbability)
        {
            evaluation.ApplicationProbability = threshold;
        }
        if (!limb.SectorHit(modifier.ArmorSectorInRadians, sourceSimPosition)) { return; }

        evaluation.ModifierSource |= source;
        float multiplier = MathHelper.Clamp(modifier.DamageMultiplier, 0f, 20f);
        if (modifier.DeflectProjectiles && multiplier < 1f)
        {
            multiplier = MathHelper.Lerp(multiplier, 1f, penetration);
        }
        evaluation.DamageMultiplier = MathHelper.Clamp(
            evaluation.DamageMultiplier * multiplier,
            0f,
            100f);
        if (modifier.DeflectProjectiles && penetration < 0.95f)
        {
            evaluation.ActiveDeflection = true;
        }
    }

    private bool TryFindClosestSafePointBlankLimbShot(
        Item weaponItem,
        RangedWeapon weapon,
        out Character shotTarget,
        out Limb aimLimb)
    {
        shotTarget = null;
        aimLimb = null;
        if (weaponItem == null || weapon == null || character == null) { return false; }

        float radiusSq = FirearmEmergencyMeleeRadius * FirearmEmergencyMeleeRadius;
        foreach (Character candidate in Character.CharacterList
            .Where(candidate =>
                IsEnvironmentEligible(candidate) &&
                !candidate.IsHandcuffed &&
                character.CanSeeTarget(candidate) &&
                Vector2.DistanceSquared(character.WorldPosition, candidate.WorldPosition) < radiusSq)
            .OrderBy(candidate => Vector2.DistanceSquared(character.WorldPosition, candidate.WorldPosition)))
        {
            if (!TryFindSafeDamageableLimbShot(weaponItem, weapon, candidate, out Limb candidateLimb))
            {
                continue;
            }
            shotTarget = candidate;
            aimLimb = candidateLimb;
            return true;
        }
        return false;
    }

    private bool TryFindSafeDamageableLimbShot(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        out Limb aimLimb)
    {
        aimLimb = null;
        if (weaponItem == null || weapon == null || enemy?.AnimController?.Limbs == null) { return false; }

        Vector2 muzzle = GetFirearmMuzzleSimPosition(weaponItem, weapon);
        foreach (Limb candidate in enemy.AnimController.Limbs
            .Where(limb => IsDamageableTargetLimb(limb, enemy))
            .OrderBy(limb => Vector2.DistanceSquared(
                muzzle,
                GetLimbSimPositionRelativeToWeapon(weaponItem, enemy, limb))))
        {
            if (!HasClearShotPathToDamageableLimb(weaponItem, weapon, enemy, candidate)) { continue; }
            aimLimb = candidate;
            return true;
        }
        return false;
    }

    private bool HasClearShotPathToDamageableLimb(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        Limb targetLimb) =>
        HasClearShotPathToLimb(
            weaponItem,
            weapon,
            enemy,
            targetLimb,
            requireExactTargetLimb: false);

    private bool HasClearShotPathToExactLimb(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        Limb targetLimb) =>
        HasClearShotPathToLimb(
            weaponItem,
            weapon,
            enemy,
            targetLimb,
            requireExactTargetLimb: true);

    private bool HasClearShotPathToLimb(
        Item weaponItem,
        RangedWeapon weapon,
        Character enemy,
        Limb targetLimb,
        bool requireExactTargetLimb)
    {
        if (weaponItem == null || weapon == null || character?.AnimController == null ||
            !IsDamageableTargetLimb(targetLimb, enemy))
        {
            return false;
        }

        Vector2 start = GetFirearmMuzzleSimPosition(weaponItem, weapon);
        Vector2 end = GetLimbSimPositionRelativeToWeapon(weaponItem, enemy, targetLimb);
        Body blocker = Submarine.PickBody(
            start,
            end,
            ignoredBodies: character.AnimController.LimbBodies,
            collisionCategory: Physics.CollisionWall | Physics.CollisionLevel | Physics.CollisionItemBlocking,
            ignoreSensors: true,
            allowInsideFixture: true);
        if (blocker != null) { return false; }

        Limb firstHitLimb = null;
        float firstHitDistance = float.PositiveInfinity;
        foreach (Body body in Submarine.PickBodies(
            start,
            end,
            ignoredBodies: character.AnimController.LimbBodies,
            collisionCategory: Physics.CollisionCharacter,
            ignoreSensors: true,
            allowInsideFixture: true))
        {
            if (body?.UserData is not Limb hitLimb) { continue; }
            Character hit = hitLimb.character;
            if (hit == null || hit == character) { continue; }
            float hitDistance = Submarine.LastPickedBodyDist(body);
            if (hitDistance >= firstHitDistance) { continue; }
            firstHitDistance = hitDistance;
            firstHitLimb = hitLimb;
        }

        Character firstHit = firstHitLimb?.character;
        if (firstHit == null || HumanAIController.IsFriendly(character, firstHit)) { return false; }
        if (firstHit != enemy || !IsDamageableTargetLimb(firstHitLimb, enemy)) { return false; }
        return !requireExactTargetLimb || firstHitLimb == targetLimb;
    }

    private bool HasClearShotPath(Item weaponItem, Character enemy)
    {
        if (weaponItem == null || enemy == null || character?.AnimController == null) { return false; }
        RangedWeapon weapon = weaponItem.GetComponent<RangedWeapon>();
        if (weapon == null) { return false; }
        Vector2 start = GetFirearmMuzzleSimPosition(weaponItem, weapon);
        Vector2 end = Submarine.GetRelativeSimPosition(from: weaponItem, to: enemy);

        Body wall = Submarine.PickBody(start, end,
            ignoredBodies: character.AnimController.LimbBodies,
            collisionCategory: Physics.CollisionWall | Physics.CollisionLevel,
            ignoreSensors: true,
            allowInsideFixture: false);
        if (wall != null) { return false; }

        IEnumerable<Body> bodies = Submarine.PickBodies(start, end,
            ignoredBodies: character.AnimController.LimbBodies,
            collisionCategory: Physics.CollisionCharacter,
            ignoreSensors: true);
        foreach (Body body in bodies)
        {
            if (body?.UserData is not Limb limb) { continue; }
            Character hit = limb.character;
            if (hit == null) { continue; }
            // PickBodies is ordered along the ray. Stop at the first character:
            // the selected enemy is a clear hit, anyone else occludes it.
            if (HumanAIController.IsFriendly(character, hit)) { return false; }
            return hit == enemy;
        }
        return false;
    }

    private void EquipFirearm()
    {
        if (firearm == null || character.HeldItems.Contains(firearm)) { return; }
        character.AIController.TakeItem(firearm, character.Inventory, equip: true, wear: false);
        equippedFirearmByHunt = character.HeldItems.Contains(firearm);
    }

    private void RestorePanicRetreatFirearmOwnership()
    {
        if (!firearmPanicRetreating ||
            firearmPanicRetreatStoredFirearm != firearm ||
            !firearmPanicRetreatStoredFirearmWasHeld ||
            character?.HeldItems.Contains(firearm) != true)
        {
            return;
        }

        equippedFirearmByHunt = firearmPanicRetreatStoredFirearmWasHuntEquipped;
    }

    private void HolsterHuntFirearm()
    {
        if (!equippedFirearmByHunt || firearm == null || !character.HeldItems.Contains(firearm)) { return; }
        character.TryPutItemInAnySlot(firearm);
        equippedFirearmByHunt = false;
    }

    private void AimAt(Character enemy)
    {
        if (enemy == null) { return; }
        AimAtWorldPosition(enemy.WorldPosition);
    }

    private void AimAtWorldPosition(Vector2 targetWorldPosition)
    {
        character.CursorPosition = targetWorldPosition;
        if (character.Submarine != null) { character.CursorPosition -= character.Submarine.Position; }
        if (firearm?.RequireAimToUse == true)
        {
            character.SetInput(InputType.Aim, hit: false, held: true);
        }
    }

    private static bool IsGunPointedAtTarget(Item weaponItem, Character enemy)
    {
        if (weaponItem == null || enemy == null) { return false; }
        return IsGunPointedAtPosition(
            weaponItem,
            weaponItem.GetComponent<RangedWeapon>(),
            enemy.WorldPosition);
    }

    private static bool IsGunPointedAtPosition(
        Item weaponItem,
        RangedWeapon weapon,
        Vector2 targetWorldPosition) =>
        IsGunPointedAtPosition(weaponItem, weapon, targetWorldPosition, AimTolerance);

    private static bool IsGunPointedAtPosition(
        Item weaponItem,
        RangedWeapon weapon,
        Vector2 targetWorldPosition,
        float tolerance)
    {
        if (weaponItem?.body == null || weapon == null) { return false; }
        Vector2 forward = VectorExtensions.Forward(weaponItem.body.TransformedRotation);
        Vector2 muzzleWorld = weaponItem.WorldPosition + ConvertUnits.ToDisplayUnits(weapon.TransformedBarrelPos);
        return VectorExtensions.Angle(forward, targetWorldPosition - muzzleWorld) < tolerance;
    }

    private static bool IsFirearm(Item item) => item != null && !item.Removed && item.GetComponent<RangedWeapon>() != null;

    private void FinishCannotFight()
    {
        if (finished) { return; }
        bool outside = character?.CurrentHull == null;
        if (outside && hasMeleeWeapon)
        {
            OutcomeCode = "out_of_ammunition_outside";
            StatusText = "I can't keep hunting outside; I am out of usable ammunition.";
        }
        else
        {
            OutcomeCode = HasFirearm(character) ? "out_of_ammunition_no_melee" : "no_usable_weapon";
            StatusText = HasFirearm(character)
                ? "I can't keep hunting; I have no usable ammunition or melee weapon."
                : "I can't keep hunting; I have no usable firearm or melee weapon.";
        }
        SpeakReport(StatusText);
        CleanupOwnedState(holster: true);
        finished = true;
        IsCompleted = true;
        DismissCurrentHuntOrder(StatusText);
        LogStep($"completed outcome={OutcomeCode} status={StatusText} {CharacterStateText()}");
    }

    private void DismissCurrentHuntOrder(string reason)
    {
        try
        {
            Order ownOrder = objectiveManager?.GetOrder(this);
            if (ownOrder != null)
            {
                objectiveManager.DismissSelf(ownOrder);
                return;
            }
            if (character?.CurrentOrders == null) { return; }
            foreach (Order order in character.CurrentOrders.ToList())
            {
                if (order != null && order.Identifier == Identifier)
                {
                    objectiveManager?.DismissSelf(order);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            LogFail($"failed to dismiss hunt order reason={reason} error={ex.Message}");
        }
    }

    private void RemoveApproachObjective()
    {
        if (approachObjective == null) { return; }
        RemoveSubObjective(ref approachObjective);
        SteeringManager?.Reset();
    }

    private void RemoveReturnObjective()
    {
        if (returnObjective != null) { RemoveSubObjective(ref returnObjective); }
        returnTarget = null;
        SteeringManager?.Reset();
    }

    private void RemoveMeleeObjective() => RemoveMeleeObjectiveCore(holsterWeapon: false);

    private void RemoveMeleeObjectiveAndHolster() => RemoveMeleeObjectiveCore(holsterWeapon: true);

    private void RemoveMeleeObjectiveCore(bool holsterWeapon)
    {
        if (removingMeleeObjective) { return; }

        removingMeleeObjective = true;
        try
        {
            AIObjectiveCombat oldObjective = meleeObjective;
            Item oldWeapon = oldObjective?.Weapon;
            bool weaponWasHeldBeforeCombat = oldWeapon != null && meleeHeldBeforeCombat.Contains(oldWeapon);

            if (oldObjective != null)
            {
                // RemoveSubObjective only detaches the child. Detach first, then mark
                // the old combat objective abandoned so its own OnAbandon teardown
                // runs. Its Abandoned callback points back here, hence the guard.
                RemoveSubObjective(ref meleeObjective);
                if (!oldObjective.Abandon && !oldObjective.IsCompleted)
                {
                    oldObjective.Abandon = true;
                }
            }

            meleeTarget = null;
            ClearCombatInputs();
            SteeringManager?.Reset();

            if (holsterWeapon && oldWeapon != null && !weaponWasHeldBeforeCombat &&
                character?.HeldItems.Contains(oldWeapon) == true)
            {
                character.TryPutItemInAnySlot(oldWeapon);
            }

            meleeHeldBeforeCombat.Clear();
        }
        finally
        {
            removingMeleeObjective = false;
        }
    }

    private void ClearFireInputs()
    {
        character?.ClearInput(InputType.Aim);
        character?.ClearInput(InputType.Shoot);
    }

    private void StopFirearmMovement()
    {
        StopFirearmBackpedal();
    }

    private void ClearCombatInputs()
    {
        ClearFireInputs();
        StopFirearmMovement();
    }

    private void CleanupOwnedState(bool holster)
    {
        // Restore the pre-retreat/emergency-melee hand state first. HUNT-owned
        // firearms are then holstered below; firearms that were already held stay held.
        StopFirearmEmergencyMelee(restoreFirearm: true);
        StopFirearmPanicRetreat(restoreFirearm: true);
        ClearCombatInputs();
        ClearFirearmRetreatPath();
        RemoveApproachObjective();
        RemoveReturnObjective();
        if (holster) { RemoveMeleeObjectiveAndHolster(); }
        else { RemoveMeleeObjective(); }
        if (holster) { HolsterHuntFirearm(); }
        SteeringManager?.Reset();
        unreachableUntil.Clear();
        unreachablePurgeScratch.Clear();
        firearmRetreatPathUnreachableUntil.Clear();
        meleeFallbackAnchorCaptured = false;
        meleeFallbackSubmarine = null;
        pursuitTarget = null;
        firingTarget = null;
        ClearPerception();
        interiorBackpedaling = false;
        exteriorFirearmBackpedaling = false;
    }

    private void SpeakReport(string message)
    {
        if (character == null || !AI_NPCs.Plugin.IsOrderReportSpeechEnabled()) { return; }
        try
        {
            ChatMessageType type = character.Inventory?.GetItemInLimbSlot(InvSlotType.Headset) == null
                ? ChatMessageType.Default
                : ChatMessageType.Radio;
            character.Speak(message, type, 0f, "ai_hunt".ToIdentifier(), 0f);
        }
        catch (Exception ex)
        {
            LogFail($"failed to speak report error={ex.Message}");
        }
    }

    public override void OnAbandon()
    {
        CleanupOwnedState(holster: true);
        LogStep($"manually dismissed {CharacterStateText()}");
        base.OnAbandon();
    }

    public override void OnDeselected()
    {
        // Sentry HUNT can yield to FOLLOW on the same objective sort that loses
        // its last visible target, before Act gets another cleanup frame.
        StopFirearmEmergencyMelee(restoreFirearm: true);
        StopFirearmPanicRetreat(restoreFirearm: true);
        ClearCombatInputs();
        ClearFirearmRetreatPath();
        HolsterHuntFirearm();
        base.OnDeselected();
    }

    private string CharacterStateText() =>
        $"bot={character?.DisplayName ?? "nil"} hull={character?.CurrentHull?.DisplayName ?? "outside"} sub={character?.Submarine?.Info?.Name ?? "none"} pos={VecText(character?.WorldPosition ?? Vector2.Zero)}";

    private static string TargetText(Character value) =>
        value == null ? "nil" : $"{value.DisplayName}@{VecText(value.WorldPosition)}";

    private static string ItemText(Item value) =>
        value == null ? "nil" : $"{value.Name}[{value.Prefab?.Identifier.Value ?? "unknown"}]";

    private static string WayPointText(WayPoint value) =>
        value == null
            ? "nil"
            : $"#{value.ID}@{VecText(value.WorldPosition)} hull={value.CurrentHull?.DisplayName ?? "outside"}";

    private static string VecText(Vector2 value) => $"({value.X:0.0},{value.Y:0.0})";

    private static string PrecisionAimKindText(PrecisionAimRegionKind kind) => kind switch
    {
        PrecisionAimRegionKind.Normal => "normal",
        PrecisionAimRegionKind.Vulnerable => "vulnerable",
        _ => "center"
    };

    private void LogPrecisionAimDecision(
        Character target,
        float weaponsSkill,
        PrecisionAimCandidate candidate,
        string reason,
        double now)
    {
        if (target == null || !AI_NPCs.Plugin.IsLuaDebugCombatOrdersEnabled()) { return; }
        if (target == lastPrecisionAimLogTarget &&
            candidate.Limb == lastPrecisionAimLogLimb &&
            candidate.Kind == lastPrecisionAimLogKind &&
            now < nextPrecisionAimLogTime)
        {
            return;
        }

        lastPrecisionAimLogTarget = target;
        lastPrecisionAimLogLimb = candidate.Limb;
        lastPrecisionAimLogKind = candidate.Kind;
        nextPrecisionAimLogTime = now + FireHoldLogIntervalSeconds;
        string source = candidate.ModifierSource switch
        {
            PrecisionAimModifierSource.Intrinsic => "intrinsic",
            PrecisionAimModifierSource.Wearable => "wearable",
            PrecisionAimModifierSource.Intrinsic | PrecisionAimModifierSource.Wearable => "intrinsic+wearable",
            _ => "none"
        };
        string solution = candidate.IsValid
            ? $"{PrecisionAimKindText(candidate.Kind)}-limb={candidate.Limb.Name} " +
              $"effectiveness={candidate.Effectiveness:0.00} source={source}"
            : "center-fallback";
        LogStep(
            $"precision aim skill={weaponsSkill:0.0} tier={GetPrecisionAimSkillTier(weaponsSkill)} " +
            $"reason={reason} solution={solution} target={TargetText(target)} " +
            $"candidateRayBudget={PrecisionAimCandidateRayBudget}");
    }

    private void LogFireHold(Character target, string reason)
    {
        if (target == null || !AI_NPCs.Plugin.IsLuaDebugCombatOrdersEnabled()) { return; }

        double now = Timing.TotalTime;
        if (target == lastFireHoldLogTarget &&
            string.Equals(reason, lastFireHoldLogReason, StringComparison.Ordinal) &&
            now < nextFireHoldLogTime)
        {
            return;
        }

        lastFireHoldLogTarget = target;
        lastFireHoldLogReason = reason ?? string.Empty;
        nextFireHoldLogTime = now + FireHoldLogIntervalSeconds;
        float distance = character == null
            ? float.NaN
            : Vector2.Distance(character.WorldPosition, target.WorldPosition);
        LogStep(
            $"holding fire reason={lastFireHoldLogReason} target={TargetText(target)} " +
            $"distance={distance:0.0} {CharacterStateText()}");
    }

    private static void LogStep(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugCombatOrdersEnabled())
        {
            LuaCsLogger.LogMessage("[AI_NPC HUNT/C#/STEP] " + message);
        }
    }

    private static void LogFail(string message)
    {
        if (AI_NPCs.Plugin.IsLuaDebugCombatOrdersEnabled())
        {
            LuaCsLogger.LogError("[AI_NPC HUNT/C#/FAIL] " + message);
        }
    }
}
