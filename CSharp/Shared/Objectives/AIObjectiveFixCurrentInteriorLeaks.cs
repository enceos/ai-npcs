using Barotrauma;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Explicit FIX_LEAKS task for the non-home structure occupied when the order
/// is issued. Unlike vanilla leak repair, this manager targets persistent wall
/// sections, so it repairs sealed breaches and superficial damage all the way
/// to zero damage instead of stopping when Barotrauma removes the Gap entity.
/// </summary>
public sealed class AIObjectiveFixCurrentInteriorLeaks : AIObjective
{
    public override Identifier Identifier { get; set; } =
        "fix_current_interior_leaks".ToIdentifier();

    // Wrecks, beacons, outposts, and neutral/enemy submarines are deliberate
    // targets. Lua and the constructor still reject the home submarine.
    public override bool AllowInAnySub => true;
    public override bool ForceRun => true;
    public override bool KeepDivingGearOn => true;
    public override bool AbandonWhenCannotCompleteSubObjectives => false;

    public Submarine TargetSubmarine { get; }
    public string StatusText { get; private set; } = "";
    public string FailureReason { get; private set; } = "";
    public int RepairedCount { get; private set; }
    public int SkippedCount => skippedTargets.Count;

    private AIObjectiveFixCurrentInteriorLeak currentRepair;
    private RepairTarget pendingTarget;
    // A failed route must not make the manager select the same wall section on
    // the next scan. The quarantine is deliberately scoped to this order run:
    // issuing FIX_LEAKS again gets a fresh chance after doors or paths change.
    private readonly HashSet<RepairTargetKey> skippedTargets = new();
    private int remainingSkippedCount;
    private float debugHeartbeatTimer;
    private bool completionLogged;

    private const float DebugHeartbeatInterval = 3f;

    public AIObjectiveFixCurrentInteriorLeaks(
        Character character,
        AIObjectiveManager objectiveManager,
        float priorityModifier = 1f)
        : base(character, objectiveManager, priorityModifier)
    {
        TargetSubmarine = ResolveCurrentInterior(character);
        if (!IsForeignInterior(TargetSubmarine))
        {
            Fail("the character is not inside a non-home structure");
        }
        else
        {
            FixLeaksDebug.Log("STEP",
                $"manager created targetSub={FixLeaksDebug.SubmarineText(TargetSubmarine)} " +
                FixLeaksDebug.CharacterStateText(character));
        }
    }

    private static Submarine ResolveCurrentInterior(Character targetCharacter)
        // CurrentHull briefly becomes null while a character crosses some doors
        // and hull boundaries. Character.Submarine remains stable during that
        // transition and is the same fallback used by vanilla repair routing.
        => targetCharacter?.CurrentHull?.Submarine ?? targetCharacter?.Submarine;

    private static bool IsForeignInterior(Submarine submarine)
        => submarine != null && submarine != Submarine.MainSub;

    private bool IsStillInTargetInterior()
        => TargetSubmarine != null &&
           ResolveCurrentInterior(character) == TargetSubmarine;

    private void Fail(string reason)
    {
        // Do not read IsCompleted here: its getter evaluates
        // CheckObjectiveState, which can call Fail for an invalid scope.
        if (Abandon) { return; }
        FailureReason = string.IsNullOrWhiteSpace(reason)
            ? "the leak order is no longer valid"
            : reason;
        FixLeaksDebug.Log("FAIL",
            $"manager failed reason={FailureReason} repaired={RepairedCount} " +
            $"skipped={SkippedCount} remainingSkipped={remainingSkippedCount} " +
            $"pending={RepairTargetText(pendingTarget)} " +
            $"worker={FixLeaksDebug.ObjectiveText(currentRepair)} " +
            FixLeaksDebug.ManagerTrackerText(objectiveManager) + " " +
            FixLeaksDebug.CharacterStateText(character));
        Priority = 0f;
        Abandon = true;
    }

    public override float GetPriority()
    {
        if (Abandon || !IsStillInTargetInterior())
        {
            Priority = 0f;
            return 0f;
        }

        // A full structure scan is only needed between repair workers. While a
        // section is active, keep the assigned task hot without rescanning the
        // entire submarine on every objective-priority update.
        pendingTarget ??= currentRepair == null
            ? FindClosestDamagedSection("priority")
            : null;
        if (currentRepair == null && pendingTarget == null)
        {
            Priority = 0f;
            return 0f;
        }

        // This is an explicitly assigned child of chat_commands. Keep it above
        // autonomous work even when the remaining damage is only a tiny scratch.
        Priority = 100f * PriorityModifier;
        return Priority;
    }

    public override bool CheckObjectiveState()
    {
        if (Abandon) { return false; }
        if (!IsStillInTargetInterior())
        {
            Fail("the character is no longer inside the assigned structure");
            return false;
        }

        if (currentRepair != null) { return false; }

        pendingTarget ??= FindClosestDamagedSection("completion_check");
        bool completed = pendingTarget == null;
        if (completed)
        {
            if (remainingSkippedCount > 0)
            {
                string sectionWord = remainingSkippedCount == 1 ? "section was" : "sections were";
                StatusText = RepairedCount > 0
                    ? $"All reachable structural damage is fixed. {remainingSkippedCount} unreachable wall {sectionWord} skipped."
                    : $"No damaged wall sections could be reached. {remainingSkippedCount} unreachable wall {sectionWord} skipped.";
            }
            else
            {
                StatusText = RepairedCount > 0
                    ? "All structural damage in this structure is fixed."
                    : "Every structure here is already at full health.";
            }
            if (!completionLogged)
            {
                completionLogged = true;
                FixLeaksDebug.Log("PROGRESS",
                    $"manager complete repaired={RepairedCount} skipped={SkippedCount} " +
                    $"remainingSkipped={remainingSkippedCount} status={StatusText} " +
                    FixLeaksDebug.ManagerTrackerText(objectiveManager) + " " +
                    FixLeaksDebug.CharacterStateText(character));
            }
        }

        // Let AIObjective.CheckState assign IsCompleted and fire callbacks after
        // the objective traversal has reached its normal completion point.
        return completed;
    }

    public override void Act(float deltaTime)
    {
        if (Abandon || !IsStillInTargetInterior())
        {
            if (!Abandon)
            {
                Fail("the character is no longer inside the assigned structure");
            }
            return;
        }

        if (currentRepair != null) { return; }
        RepairTarget target = pendingTarget ?? FindClosestDamagedSection("act");
        pendingTarget = null;
        if (target == null) { return; }

        FixLeaksDebug.Log("TRACK",
            $"manager queue worker target={RepairTargetText(target)} repaired={RepairedCount} " +
            $"skipped={SkippedCount} remainingSkipped={remainingSkippedCount} " +
            FixLeaksDebug.ManagerTrackerText(objectiveManager) + " " +
            FixLeaksDebug.CharacterStateText(character));

        TryAddSubObjective(
            ref currentRepair,
            () => new AIObjectiveFixCurrentInteriorLeak(
                target.Structure,
                target.SectionIndex,
                character,
                objectiveManager,
                PriorityModifier),
            onCompleted: () =>
            {
                AIObjectiveFixCurrentInteriorLeak completedRepair = currentRepair;
                RepairedCount++;
                FixLeaksDebug.Log("PROGRESS",
                    $"worker completed repaired={RepairedCount} " +
                    $"target={FixLeaksDebug.RepairTargetText(completedRepair?.TargetStructure, completedRepair?.TargetSectionIndex ?? -1, completedRepair?.TargetHull, 0f)} " +
                    FixLeaksDebug.CharacterStateText(character));
                ReportRepairProgress(completedRepair);
                RemoveSubObjective(ref currentRepair);
            },
            onAbandon: () =>
            {
                AIObjectiveFixCurrentInteriorLeak abandonedRepair = currentRepair;
                string reason = abandonedRepair?.FailureReason;
                bool targetUnreachable = abandonedRepair?.TargetUnreachable == true;
                FixLeaksDebug.Log(targetUnreachable ? "SKIP" : "FAIL",
                    $"worker abandoned reason={reason ?? "unknown"} " +
                    $"worker={FixLeaksDebug.ObjectiveText(abandonedRepair)} " +
                    FixLeaksDebug.CharacterStateText(character));
                RemoveSubObjective(ref currentRepair);

                if (targetUnreachable &&
                    abandonedRepair?.TargetStructure != null &&
                    abandonedRepair.TargetSectionIndex >= 0)
                {
                    // Skip just this section and immediately select the next
                    // reachable candidate instead of abandoning the whole task.
                    skippedTargets.Add(new RepairTargetKey(
                        abandonedRepair.TargetStructure,
                        abandonedRepair.TargetSectionIndex));
                    pendingTarget = FindClosestDamagedSection("post_unreachable_skip");
                    FixLeaksDebug.Log("SKIP",
                        $"quarantined unreachable target=" +
                        $"{FixLeaksDebug.RepairTargetText(abandonedRepair.TargetStructure, abandonedRepair.TargetSectionIndex, abandonedRepair.TargetHull, abandonedRepair.RemainingDamage)} " +
                        $"skipped={SkippedCount} remainingSkipped={remainingSkippedCount} " +
                        $"next={RepairTargetText(pendingTarget)} " +
                        FixLeaksDebug.CharacterStateText(character));
                    return;
                }

                Fail(reason ?? "a damaged wall section could not be repaired");
            });
    }

    public override void Update(float deltaTime)
    {
        // Tool acquisition and navigation can keep the worker active without
        // running this manager's Act method, so enforce exact-structure scope
        // from Update as well.
        if (!Abandon && !IsStillInTargetInterior())
        {
            Fail("the character is no longer inside the assigned structure");
            return;
        }

        TickDebugHeartbeat(deltaTime);

        base.Update(deltaTime);
    }

    public override void Reset()
    {
        base.Reset();
        currentRepair = null;
        pendingTarget = null;
        skippedTargets.Clear();
        remainingSkippedCount = 0;
        debugHeartbeatTimer = 0f;
        completionLogged = false;
    }

    private RepairTarget FindClosestDamagedSection(string reason)
    {
        ScanResult scan = ScanDamagedSections();
        remainingSkippedCount = scan.SkippedSections;
        RepairTarget closest = null;
        bool closestHasOpenGap = false;
        float closestDistanceSquared = float.MaxValue;
        foreach (RepairTarget target in scan.Targets)
        {
            float distanceSquared = Vector2.DistanceSquared(
                character.WorldPosition,
                target.Structure.Sections[target.SectionIndex].WorldPosition);

            // Stop active flooding before polishing sealed scratches. Within
            // each group retain the existing closest-first selection.
            if (closest == null ||
                target.HasOpenGap && !closestHasOpenGap ||
                target.HasOpenGap == closestHasOpenGap &&
                (distanceSquared < closestDistanceSquared ||
                 MathUtils.NearlyEqual(distanceSquared, closestDistanceSquared) &&
                 target.Damage > closest.Damage))
            {
                closest = target;
                closestHasOpenGap = target.HasOpenGap;
                closestDistanceSquared = distanceSquared;
            }
        }

        FixLeaksDebug.Log("SCAN",
            $"reason={reason} targetSub={FixLeaksDebug.SubmarineText(TargetSubmarine)} " +
            $"structures={scan.RepairableStructures}/{scan.StructuresInTarget} " +
            $"sections={scan.SectionsScanned} damaged={scan.DamagedSections} " +
            $"eligible={scan.Targets.Count} openLeaks={scan.OpenLeakSections} " +
            $"skipped={scan.SkippedSections} skippedOpenLeaks={scan.SkippedOpenLeakSections} " +
            $"rejectedStructures={scan.RejectedStructures} noPhysics={scan.NoPhysicsSections} " +
            $"ignored={scan.IgnoredSections} noInteriorSide={scan.NoInteriorSideSections} " +
            $"totalDamage={scan.TotalEligibleDamage:0.00} skippedDamage={scan.SkippedDamage:0.00} " +
            $"selected={RepairTargetText(closest)} " +
            FixLeaksDebug.ManagerTrackerText(objectiveManager) + " " +
            FixLeaksDebug.CharacterStateText(character));
        return closest;
    }

    private ScanResult ScanDamagedSections()
    {
        ScanResult result = new();
        if (TargetSubmarine == null) { return result; }

        // WallSection damage persists after its short-lived Gap is removed at
        // 10% damage. Scanning Structure.WallList is therefore the authoritative
        // way to include every structure below 100% health.
        foreach (Structure structure in Structure.WallList)
        {
            if (structure?.Submarine != TargetSubmarine) { continue; }
            result.StructuresInTarget++;
            if (!IsRepairableStructure(structure))
            {
                result.RejectedStructures++;
                continue;
            }
            result.RepairableStructures++;

            for (int sectionIndex = 0; sectionIndex < structure.Sections.Length; sectionIndex++)
            {
                result.SectionsScanned++;
                WallSection section = structure.Sections[sectionIndex];
                float damage = structure.SectionDamage(sectionIndex);
                if (damage <= 0f) { continue; }
                result.DamagedSections++;
                if (section.NoPhysicsBody)
                {
                    result.NoPhysicsSections++;
                    continue;
                }
                if (section.IgnoreByAI(character))
                {
                    result.IgnoredSections++;
                    continue;
                }

                // FIX_LEAKS owns damage with an interior repair side. Do not let
                // an exterior-only or malformed section block task completion;
                // those sections belong to FIX_HULL instead.
                Hull repairHull = AIObjectiveFixCurrentInteriorLeak.ResolveTargetHull(
                    structure,
                    sectionIndex,
                    character);
                if (repairHull == null)
                {
                    result.NoInteriorSideSections++;
                    continue;
                }

                bool hasOpenGap = section.gap != null &&
                                  !section.gap.Removed &&
                                  section.gap.Open > 0f;
                if (skippedTargets.Contains(new RepairTargetKey(structure, sectionIndex)))
                {
                    result.SkippedSections++;
                    result.SkippedDamage += damage;
                    if (hasOpenGap) { result.SkippedOpenLeakSections++; }
                    continue;
                }
                if (hasOpenGap) { result.OpenLeakSections++; }
                result.TotalEligibleDamage += damage;
                result.Targets.Add(new RepairTarget(
                    structure,
                    sectionIndex,
                    repairHull,
                    damage,
                    hasOpenGap));
            }
        }
        return result;
    }

    private bool IsRepairableStructure(Structure structure)
        => structure != null &&
           !structure.Removed &&
           structure.Submarine == TargetSubmarine &&
           structure.MaxHealth > 0f &&
           structure.HasBody;

    private void ReportRepairProgress(AIObjectiveFixCurrentInteriorLeak repair)
    {
        // Reuse the post-repair scan as the next pending selection. Besides
        // avoiding a duplicate full wall scan, this makes the diagnostic line
        // show the exact target that will follow the completed section.
        pendingTarget = FindClosestDamagedSection("post_repair");
        // Do not claim that every leak is fixed when only the reachable subset
        // is complete; the terminal status will report the skipped count.
        bool allFixed = pendingTarget == null && remainingSkippedCount == 0;

        Hull room = repair?.TargetHull;
        if (room?.DisplayName == null || !character.IsOnPlayerTeam) { return; }

        string textKey = allFixed ? "DialogLeaksFixed" : "DialogLeakFixed";
        Identifier identifier = (allFixed ? "leaksfixed" : "leakfixed").ToIdentifier();
        character.Speak(
            TextManager.GetWithVariable(
                textKey,
                "[roomname]",
                room.DisplayName,
                FormatCapitals.Yes).Value,
            null,
            0f,
            identifier,
            10f);
    }

    private sealed class RepairTarget
    {
        public Structure Structure { get; }
        public int SectionIndex { get; }
        public Hull TargetHull { get; }
        public float Damage { get; }
        public bool HasOpenGap { get; }

        public RepairTarget(
            Structure structure,
            int sectionIndex,
            Hull targetHull,
            float damage,
            bool hasOpenGap)
        {
            Structure = structure;
            SectionIndex = sectionIndex;
            TargetHull = targetHull;
            Damage = damage;
            HasOpenGap = hasOpenGap;
        }
    }

    private readonly struct RepairTargetKey : IEquatable<RepairTargetKey>
    {
        private readonly Structure structure;
        private readonly int sectionIndex;

        public RepairTargetKey(Structure structure, int sectionIndex)
        {
            this.structure = structure;
            this.sectionIndex = sectionIndex;
        }

        public bool Equals(RepairTargetKey other)
            => ReferenceEquals(structure, other.structure) &&
               sectionIndex == other.sectionIndex;

        public override bool Equals(object obj)
            => obj is RepairTargetKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                return (RuntimeHelpers.GetHashCode(structure) * 397) ^ sectionIndex;
            }
        }
    }

    private sealed class ScanResult
    {
        public readonly List<RepairTarget> Targets = new();
        public int StructuresInTarget;
        public int RepairableStructures;
        public int RejectedStructures;
        public int SectionsScanned;
        public int DamagedSections;
        public int OpenLeakSections;
        public int SkippedSections;
        public int SkippedOpenLeakSections;
        public int NoPhysicsSections;
        public int IgnoredSections;
        public int NoInteriorSideSections;
        public float TotalEligibleDamage;
        public float SkippedDamage;
    }

    private void TickDebugHeartbeat(float deltaTime)
    {
        if (!FixLeaksDebug.Enabled) { return; }
        debugHeartbeatTimer -= Math.Max(0f, deltaTime);
        if (debugHeartbeatTimer > 0f) { return; }
        debugHeartbeatTimer = DebugHeartbeatInterval;

        string phase = currentRepair != null
            ? "worker_active"
            : pendingTarget != null
                ? "target_pending"
                : "awaiting_scan";
        FixLeaksDebug.Log("TRACK",
            $"manager heartbeat phase={phase} repaired={RepairedCount} " +
            $"skipped={SkippedCount} remainingSkipped={remainingSkippedCount} " +
            $"pending={RepairTargetText(pendingTarget)} " +
            $"worker={FixLeaksDebug.ObjectiveText(currentRepair)} " +
            FixLeaksDebug.ManagerTrackerText(objectiveManager) + " " +
            FixLeaksDebug.CharacterStateText(character));
    }

    private static string RepairTargetText(RepairTarget target)
        => target == null
            ? "nil"
            : FixLeaksDebug.RepairTargetText(
                target.Structure,
                target.SectionIndex,
                target.TargetHull,
                target.Damage) +
              $" openGap={target.HasOpenGap}";
}

/// <summary>
/// Shared, DebugOrders-gated formatting keeps manager and worker diagnostics
/// consistent without evaluating AIObjective.IsCompleted (a lazy state getter).
/// </summary>
internal static class FixLeaksDebug
{
    private const double DefaultHysteresisQuietPeriod = 2.0;
    private const int MaxHysteresisEntries = 256;

    private static readonly object hysteresisLock = new();
    private static readonly Dictionary<string, HysteresisState> hysteresisStates = new();

    public static bool Enabled => AI_NPCs.Plugin.IsLuaDebugOrdersEnabled();

    public static void Log(string channel, string message)
    {
        if (!Enabled) { return; }
        Write(channel, message);
    }

    /// <summary>
    /// Emits the first observation of an event burst and suppresses matching
    /// observations until the key has remained quiet for the configured period.
    /// This is intentionally quiet-period hysteresis rather than a periodic
    /// throttle: a callback that churns every frame produces one line, not one
    /// line every few seconds for as long as the fault persists.
    /// </summary>
    public static void LogWithHysteresis(
        string channel,
        string key,
        string message,
        double quietPeriod = DefaultHysteresisQuietPeriod)
    {
        if (!Enabled) { return; }

        quietPeriod = Math.Max(0.1, quietPeriod);
        string compositeKey = $"{channel}:{key ?? string.Empty}";
        double now = Timing.TotalTime;
        int suppressedPreviousBurst = 0;

        lock (hysteresisLock)
        {
            if (hysteresisStates.TryGetValue(compositeKey, out HysteresisState state))
            {
                double quietDuration = now - state.LastObservedAt;
                state.LastObservedAt = now;
                if (quietDuration >= 0.0 && quietDuration < quietPeriod)
                {
                    if (state.SuppressedCount < int.MaxValue)
                    {
                        state.SuppressedCount++;
                    }
                    return;
                }

                suppressedPreviousBurst = state.SuppressedCount;
                state.SuppressedCount = 0;
            }
            else
            {
                // Keys are deliberately stable and low-cardinality, but keep a
                // hard bound so long sessions cannot accumulate stale targets.
                if (hysteresisStates.Count >= MaxHysteresisEntries)
                {
                    string oldestKey = hysteresisStates
                        .OrderBy(pair => pair.Value.LastObservedAt)
                        .First()
                        .Key;
                    hysteresisStates.Remove(oldestKey);
                }
                hysteresisStates.Add(compositeKey, new HysteresisState(now));
            }
        }

        string suppressionText = suppressedPreviousBurst > 0
            ? $" suppressedPreviousBurst={suppressedPreviousBurst}"
            : string.Empty;
        Write(channel, message + suppressionText);
    }

    private static void Write(string channel, string message)
        => LuaCsLogger.LogMessage($"[AI_NPC FIX_LEAKS/C#/{channel}] {message}");

    private sealed class HysteresisState
    {
        public double LastObservedAt;
        public int SuppressedCount;

        public HysteresisState(double observedAt)
        {
            LastObservedAt = observedAt;
        }
    }

    public static string CharacterStateText(Character bot)
    {
        string name = bot?.Name?.ToString() ?? "nil";
        return $"bot={name} pos={VecText(bot?.WorldPosition ?? Vector2.Zero)} " +
               $"hull={HullText(bot?.CurrentHull)} sub={SubmarineText(bot?.Submarine)}";
    }

    public static string ManagerTrackerText(AIObjectiveManager manager)
        => $"managerCurrent={ObjectiveText(manager?.CurrentObjective)} " +
           $"managerOrder={ObjectiveText(manager?.CurrentOrder)}";

    public static string ObjectiveText(AIObjective objective)
    {
        if (objective == null) { return "nil"; }
        AIObjective child = objective.CurrentSubObjective;
        return $"{objective.GetType().Name}[id={objective.Identifier} " +
               $"priority={objective.Priority:0.0} abandon={objective.Abandon} " +
               $"child={(child == null ? "nil" : child.GetType().Name + ":" + child.Identifier)}]";
    }

    public static string RepairTargetText(
        Structure structure,
        int sectionIndex,
        Hull targetHull,
        float damage)
    {
        Vector2 position = structure != null &&
                           sectionIndex >= 0 &&
                           sectionIndex < structure.SectionCount
            ? structure.SectionPosition(sectionIndex, world: true)
            : Vector2.Zero;
        return $"structure={structure?.ID.ToString() ?? "nil"} section={sectionIndex} " +
               $"damage={damage:0.00} pos={VecText(position)} repairHull={HullText(targetHull)}";
    }

    public static string HullText(Hull hull)
        => hull == null
            ? "nil"
            : $"{hull.DisplayName}[id={hull.ID} pos={VecText(hull.WorldPosition)}]";

    public static string SubmarineText(Submarine submarine)
        => submarine == null
            ? "nil"
            : $"{submarine.Info?.Name ?? submarine.ToString()}[pos={VecText(submarine.WorldPosition)}]";

    public static string VecText(Vector2 value)
        => $"({value.X:0.0},{value.Y:0.0})";
}
