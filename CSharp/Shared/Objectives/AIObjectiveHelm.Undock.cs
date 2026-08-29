using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace AI_NPCs.Shared.AI.Objectives;

public sealed partial class AIObjectiveHelm
{
    public static float UndockClearanceEnvelopeFactor = 1.5f;
    public static float UndockReleaseTimeoutSeconds = 5.0f;
    public static float UndockReleaseRetrySeconds = 0.20f;
    public static float UndockBrakeHoldSeconds = 0.50f;

    private sealed class UndockPortPair
    {
        public DockingPort Source;
        public DockingPort Target;
        public double NextSignalTime;
        public bool DirectFallbackUsed;
    }

    private sealed class UndockTargetCandidate
    {
        public Submarine Target;
        public readonly List<UndockPortPair> Pairs = new List<UndockPortPair>();
        public int Priority;
        public bool ForwardFacing;
        public bool Vehicle;
        public float DistanceSquared;
        public string Name = "unknown target";
    }

    private string requestedUndockTargetName = "";
    private string requestedUndockTargetCategory = "";
    private readonly List<UndockPortPair> undockReleasePairs = new List<UndockPortPair>();
    private Submarine undockSelectedTarget;
    private Vector2 undockDepartureDirection = Vector2.UnitX;
    private float undockBrakeHoldElapsed;
    private bool undockSkipDepartureClearance;

    public bool IntendedConnectionReleased { get; private set; }
    public bool UndockReleaseSignalSent { get; private set; }
    public string UndockSelectedTargetName { get; private set; } = "";
    public string UndockAmbiguousTargetOne { get; private set; } = "";
    public string UndockAmbiguousTargetTwo { get; private set; } = "";
    public string UndockRemainingTargetNames { get; private set; } = "";
    public Vector2 UndockFinalWaypointWorld { get; private set; }

    public static AIObjectiveHelm CreateUndock(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        string requestedTargetName,
        string requestedTargetCategory)
    {
        AIObjectiveHelm objective = new AIObjectiveHelm(
            character,
            manager,
            navigationTerminal,
            "undock",
            0f,
            false,
            1f);
        objective.requestedUndockTargetName = NormalizeUndockText(requestedTargetName);
        objective.requestedUndockTargetCategory = NormalizeUndockText(requestedTargetCategory);
        return objective;
    }

    private void ActEnumerateUndockConnections()
    {
        if (!EnsureHelmControl())
        {
            BeginHelmRecovery();
            return;
        }
        if (!EnsureDockingSourcesDiscovered(out string discoveryReason))
        {
            LogFail("undock source discovery failed: " + discoveryReason);
            FinishFailure(
                "The undocking controller cannot access the required vanilla docking API.",
                "vanilla_api_unavailable");
            return;
        }

        List<UndockTargetCandidate> candidates = BuildUndockCandidates();
        if (candidates.Count == 0)
        {
            FinishFailure("We aren't docked to anything.", "not_docked");
            return;
        }

        bool specified = !string.IsNullOrWhiteSpace(requestedUndockTargetName) ||
                         !string.IsNullOrWhiteSpace(requestedUndockTargetCategory);
        UndockTargetCandidate selected;
        if (specified)
        {
            List<(UndockTargetCandidate Candidate, int Score)> matches = candidates
                .Select(candidate => (
                    Candidate: candidate,
                    Score: UndockRequestedMatchScore(candidate)))
                .Where(match => match.Score > 0)
                .OrderByDescending(match => match.Score)
                .ThenBy(match => match.Candidate.Priority)
                .ThenBy(match => match.Candidate.DistanceSquared)
                .ThenBy(match => match.Candidate.Target?.ID ?? ushort.MaxValue)
                .ToList();
            if (matches.Count == 0)
            {
                FinishFailure(
                    "We aren't docked to the requested target.",
                    "target_not_connected");
                return;
            }

            selected = matches[0].Candidate;
        }
        else
        {
            List<UndockTargetCandidate> ordered = candidates
                .OrderBy(candidate => candidate.Priority)
                .ThenBy(candidate => candidate.DistanceSquared)
                .ThenBy(candidate => candidate.Target?.ID ?? ushort.MaxValue)
                .ToList();
            int bestPriority = ordered[0].Priority;
            List<UndockTargetCandidate> tied = ordered
                .Where(candidate => candidate.Priority == bestPriority)
                .ToList();
            if (tied.Count > 1 && tied[0].ForwardFacing && tied[1].ForwardFacing &&
                tied[0].Vehicle && tied[1].Vehicle)
            {
                FinishAmbiguousUndockSelection(
                    tied[0],
                    tied[1],
                    "ambiguous_forward_targets");
                return;
            }
            selected = ordered[0];
        }

        SelectUndockCandidate(selected, specified);
        StatusText = $"Releasing the docking connection to {UndockSelectedTargetName}.";
        SetPhase(
            HelmPhase.Disengage,
            $"selected undock target={UndockSelectedTargetName} type={selected.Target?.Info?.Type} " +
            $"priority={selected.Priority} forward={selected.ForwardFacing} ports={selected.Pairs.Count} " +
            $"specified={specified}");
    }

    private List<UndockTargetCandidate> BuildUndockCandidates()
    {
        Dictionary<Submarine, UndockTargetCandidate> grouped =
            new Dictionary<Submarine, UndockTargetCandidate>();
        IEnumerable<DockingPort> sources = steering?.DockingSources ?? Enumerable.Empty<DockingPort>();
        foreach (DockingPort source in sources)
        {
            DockingPort target = source?.DockingTarget;
            Submarine sourceSub = source?.Item?.Submarine;
            Submarine targetSub = target?.Item?.Submarine;
            if (source == null || target == null || source.Item == null || target.Item == null ||
                source.Item.Removed || target.Item.Removed || !source.Docked || !target.Docked ||
                sourceSub != controlledSubmarine || targetSub == null || targetSub == controlledSubmarine)
            {
                continue;
            }

            if (!grouped.TryGetValue(targetSub, out UndockTargetCandidate candidate))
            {
                candidate = new UndockTargetCandidate
                {
                    Target = targetSub,
                    Name = UndockTargetName(targetSub),
                    ForwardFacing = IsUndockForwardFacing(targetSub),
                    Vehicle = IsUndockVehicle(targetSub),
                    DistanceSquared = controlledSubmarine == null
                        ? float.PositiveInfinity
                        : Vector2.DistanceSquared(
                            targetSub.WorldPosition,
                            controlledSubmarine.WorldPosition)
                };
                candidate.Priority = UndockAutomaticPriority(candidate);
                grouped.Add(targetSub, candidate);
            }
            candidate.Pairs.Add(new UndockPortPair
            {
                Source = source,
                Target = target
            });
        }
        return grouped.Values.ToList();
    }

    private void FinishAmbiguousUndockSelection(
        UndockTargetCandidate first,
        UndockTargetCandidate second,
        string code)
    {
        UndockAmbiguousTargetOne = first?.Name ?? "the first submarine";
        UndockAmbiguousTargetTwo = second?.Name ?? "the second submarine";
        FinishFailure(
            $"We are docked to both {UndockAmbiguousTargetOne} and {UndockAmbiguousTargetTwo}. " +
            "Which one should I undock from?",
            code);
    }

    private void SelectUndockCandidate(UndockTargetCandidate selected, bool specified)
    {
        undockSelectedTarget = selected.Target;
        UndockSelectedTargetName = selected.Name;
        undockReleasePairs.Clear();
        undockReleasePairs.AddRange(selected.Pairs);

        Vector2 away = Vector2.Zero;
        foreach (UndockPortPair pair in selected.Pairs)
        {
            Vector2 sourcePosition = ConvertUnits.ToSimUnits(pair.Source.Item.WorldPosition);
            Vector2 targetPosition = ConvertUnits.ToSimUnits(pair.Target.Item.WorldPosition);
            Vector2 pairAway = sourcePosition - targetPosition;
            if (pairAway.LengthSquared() <= RayDistanceEpsilon * RayDistanceEpsilon)
            {
                Vector2 axis = pair.Source.IsHorizontal ? Vector2.UnitX : Vector2.UnitY;
                pairAway = -axis * pair.Source.GetDir();
            }
            away += NormalizeOrFallback(pairAway, Vector2.UnitX);
        }
        undockDepartureDirection = NormalizeOrFallback(
            away,
            NormalizeOrFallback(CurrentRootPosition() -
                (undockSelectedTarget?.PhysicsBody?.FarseerBody?.Position ?? Vector2.Zero),
                Vector2.UnitX));
        LogStep(
            $"undock selection target={UndockSelectedTargetName} specified={specified} " +
            $"pairs={undockReleasePairs.Count} away={VecText(undockDepartureDirection)}");
    }

    private int UndockRequestedMatchScore(UndockTargetCandidate candidate)
    {
        if (candidate?.Target == null) { return 0; }
        bool hasName = !string.IsNullOrWhiteSpace(requestedUndockTargetName);
        bool hasCategory = !string.IsNullOrWhiteSpace(requestedUndockTargetCategory);
        int score = 0;

        if (hasName)
        {
            string normalizedName = NormalizeUndockText(candidate.Name);
            string requested = requestedUndockTargetName;
            if (requested == "enemy" && candidate.Target.Info?.Type == SubmarineType.EnemySubmarine)
            {
                score = 950;
            }
            else if ((requested == "player" || requested == "home" ||
                      requested == "main" || requested == "mothership") &&
                     candidate.Target.Info?.Type == SubmarineType.Player &&
                     !candidate.ForwardFacing)
            {
                score = 950;
            }
            else if (requested == "shuttle" && candidate.ForwardFacing && candidate.Vehicle)
            {
                score = 950;
            }
            else if (normalizedName == requested)
            {
                score = 1000;
            }
            else if (normalizedName.Contains(requested, StringComparison.Ordinal) ||
                     requested.Contains(normalizedName, StringComparison.Ordinal))
            {
                score = 900;
            }
            else
            {
                string[] words = requested.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0 && words.All(word => normalizedName.Contains(word, StringComparison.Ordinal)))
                {
                    score = 800;
                }
            }
            if (score == 0) { return 0; }
        }

        if (hasCategory)
        {
            if (!UndockCategoryMatches(candidate, requestedUndockTargetCategory)) { return 0; }
            score += 100;
        }
        return Math.Max(score, 100);
    }

    private static bool UndockCategoryMatches(UndockTargetCandidate candidate, string category)
    {
        SubmarineType? type = candidate?.Target?.Info?.Type;
        return category switch
        {
            "outpost" => type == SubmarineType.Outpost,
            "outpostmodule" or "outpost module" => type == SubmarineType.OutpostModule,
            "beacon" or "beaconstation" or "beacon station" => type == SubmarineType.BeaconStation,
            "ruin" => type == SubmarineType.Ruin,
            "wreck" => type == SubmarineType.Wreck,
            "enemy" or "enemy submarine" => type == SubmarineType.EnemySubmarine,
            "player" or "player submarine" or
            "home" or "home submarine" or
            "main" or "main submarine" or
            "mothership" => type == SubmarineType.Player && !candidate.ForwardFacing,
            "shuttle" => candidate.ForwardFacing && candidate.Vehicle,
            "sub" or "submarine" or "ship" or "vessel" => candidate.Vehicle,
            _ => NormalizeUndockText(candidate.Name).Contains(category, StringComparison.Ordinal)
        };
    }

    private int UndockAutomaticPriority(UndockTargetCandidate candidate)
    {
        Submarine target = candidate.Target;
        SubmarineType? type = target?.Info?.Type;
        if (type == SubmarineType.Outpost) { return 10; }
        if (type == SubmarineType.OutpostModule) { return 20; }
        if (type == SubmarineType.BeaconStation || type == SubmarineType.Ruin) { return 30; }
        if (type == SubmarineType.Wreck) { return 40; }
        if (type == SubmarineType.Player && !candidate.ForwardFacing) { return 45; }

        bool backwards = target != null && controlledSubmarine != null &&
                         target.FlippedX != controlledSubmarine.FlippedX;
        if (backwards && candidate.Vehicle) { return 50; }
        if (backwards) { return 60; }
        if (candidate.ForwardFacing) { return 70; }
        return 80;
    }

    private bool IsUndockForwardFacing(Submarine target)
    {
        if (target == null || controlledSubmarine == null) { return false; }
        Vector2 mainForward = controlledSubmarine.FlippedX ? -Vector2.UnitX : Vector2.UnitX;
        bool locatedForward = Vector2.Dot(
            target.WorldPosition - controlledSubmarine.WorldPosition,
            mainForward) > 0f;
        return target.FlippedX == controlledSubmarine.FlippedX && locatedForward;
    }

    private static bool IsUndockVehicle(Submarine target)
    {
        SubmarineType? type = target?.Info?.Type;
        return type == SubmarineType.Player || type == SubmarineType.EnemySubmarine;
    }

    private static string UndockTargetName(Submarine target)
    {
        string name = Convert.ToString(target?.Info?.Name);
        return string.IsNullOrWhiteSpace(name) ? "unnamed submarine" : name.Trim();
    }

    private static string NormalizeUndockText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { return ""; }
        char[] normalized = value.Trim().ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : ' ')
            .ToArray();
        return string.Join(
            " ",
            new string(normalized).Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private void ActDisengage()
    {
        if (!EnsureHelmControl())
        {
            BeginHelmRecovery();
            return;
        }
        NeutralizeControls();
        if (undockReleasePairs.Count == 0 || undockSelectedTarget == null)
        {
            FinishFailure("The selected docking connection is no longer available.", "selected_connection_invalidated");
            return;
        }

        foreach (UndockPortPair pair in undockReleasePairs)
        {
            TrySendUndockSignal(pair, force: true);
        }
        verificationElapsed = 0f;
        StatusText = $"Waiting for {undockReleasePairs.Count} docking connection(s) to release.";
        SetPhase(
            HelmPhase.VerifyRelease,
            $"sent idempotent undock request(s) target={UndockSelectedTargetName} pairs={undockReleasePairs.Count}");
    }

    private void ActVerifyRelease(float deltaTime)
    {
        if (!EnsureHelmControl())
        {
            BeginHelmRecovery();
            return;
        }
        NeutralizeControls();
        verificationElapsed += Math.Max(0f, deltaTime);

        bool allReleased = true;
        foreach (UndockPortPair pair in undockReleasePairs)
        {
            if (UndockPairReleased(pair)) { continue; }
            allReleased = false;
            if (!UndockPairStillExact(pair))
            {
                FinishFailure(
                    "The selected docking connection changed before it could be released.",
                    "selected_connection_invalidated");
                return;
            }
            TrySendUndockSignal(pair, force: false);
        }

        if (!allReleased)
        {
            if (verificationElapsed >= Math.Max(1f, UndockReleaseTimeoutSeconds))
            {
                FinishFailure("The docking connection did not release.", "release_timeout");
            }
            return;
        }

        RefreshSubmarineGroups();
        if (controlledGroup.Contains(undockSelectedTarget))
        {
            FinishFailure(
                "The selected target is still attached through another docking connection.",
                "still_connected");
            return;
        }

        IntendedConnectionReleased = true;
        UndockRemainingTargetNames = CollectRemainingUndockTargetNames();
        UndockFinalWaypointWorld = ConvertUnits.ToDisplayUnits(CurrentRootPosition());
        undockSkipDepartureClearance = controlledGroup.Any(submarine =>
            submarine != null && submarine != controlledSubmarine &&
            submarine.PhysicsBody?.FarseerBody?.BodyType == BodyType.Static);

        if (undockSkipDepartureClearance)
        {
            StatusText = "The selected connection is released; another static connection is still holding us.";
            SetPhase(
                HelmPhase.BrakeAfterUndock,
                $"release verified; departure skipped because retained static connection(s) remain: " +
                UndockRemainingTargetNames);
            return;
        }

        StatusText = "The docking connection is open. Building the departure envelope.";
        SetPhase(
            HelmPhase.BuildGeometry,
            $"release verified target={UndockSelectedTargetName}; topology refreshed; " +
            $"retained={UndockRemainingTargetNames}; away={VecText(undockDepartureDirection)}");
    }

    private void TrySendUndockSignal(UndockPortPair pair, bool force)
    {
        if (pair?.Source?.Item == null || !UndockPairStillExact(pair)) { return; }
        double now = Timing.TotalTime;
        if (!force && now < pair.NextSignalTime) { return; }
        pair.NextSignalTime = now + Math.Max(0.11f, UndockReleaseRetrySeconds);

        Connection setState = pair.Source.Item.Connections?
            .FirstOrDefault(connection =>
                connection.Name == "set_state");
        try
        {
            UndockReleaseSignalSent = true;
            if (setState != null)
            {
                pair.Source.ReceiveSignal(new Signal("0", sender: character), setState);
                LogStep(
                    $"undock set_state=0 sent source={PortText(pair.Source)} " +
                    $"target={PortText(pair.Target)}");
            }
            else if (!pair.DirectFallbackUsed)
            {
                pair.DirectFallbackUsed = true;
                pair.Source.Undock(true);
                LogStep(
                    $"undock direct vanilla fallback used source={PortText(pair.Source)} " +
                    $"target={PortText(pair.Target)}");
            }
        }
        catch (Exception ex)
        {
            LogFail("undock signal failed: " + ex.GetBaseException().Message);
        }
    }

    private static bool UndockPairStillExact(UndockPortPair pair)
    {
        return pair?.Source != null && pair.Target != null &&
               pair.Source.Docked && pair.Target.Docked &&
               pair.Source.DockingTarget == pair.Target &&
               pair.Target.DockingTarget == pair.Source;
    }

    private static bool UndockPairReleased(UndockPortPair pair)
    {
        if (pair?.Source == null || pair.Target == null) { return false; }
        return !pair.Source.Docked && !pair.Target.Docked &&
               pair.Source.DockingTarget == null && pair.Target.DockingTarget == null &&
               !pair.Source.IsLocked && !pair.Target.IsLocked;
    }

    private string CollectRemainingUndockTargetNames()
    {
        HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<DockingPort> sources = steering?.DockingSources ?? Enumerable.Empty<DockingPort>();
        foreach (DockingPort source in sources)
        {
            Submarine target = source?.DockingTarget?.Item?.Submarine;
            if (source?.Item?.Submarine == controlledSubmarine && source.Docked && target != null)
            {
                names.Add(UndockTargetName(target));
            }
        }
        return names.Count == 0 ? "none" : string.Join(", ", names.OrderBy(name => name));
    }

    private void CompleteUndockInitialClearance(string reason)
    {
        UndockFinalWaypointWorld = ConvertUnits.ToDisplayUnits(CurrentRootPosition());
        undockBrakeHoldElapsed = 0f;
        StatusText = "Clear of the docking connection. Braking to a stop.";
        SetPhase(
            HelmPhase.BrakeAfterUndock,
            reason + $"; undock target={UndockSelectedTargetName} " +
            $"clearance={UndockClearanceEnvelopeFactor:0.00}-envelopes");
    }

    private void ActBrakeAfterUndock(float deltaTime)
    {
        if (controlledSubmarine == null || steering == null || !EnsureHelmControl())
        {
            NeutralizeControls();
            FinishFailure(
                "The connection released, but I couldn't hold the helm to stop safely.",
                "helm_control_lost");
            return;
        }

        ApplyBrake(Vector2.Zero, allowContactException: false, deltaTime);
        float speed = controlledSubmarine.Velocity.Length();
        if (speed > NeutralSpeedThreshold)
        {
            undockBrakeHoldElapsed = 0f;
            StatusText = "Clear of the docking connection. Braking to a stop.";
            return;
        }

        undockBrakeHoldElapsed += Math.Max(0f, deltaTime);
        if (undockBrakeHoldElapsed < Math.Max(0.1f, UndockBrakeHoldSeconds)) { return; }

        NeutralizeControls();
        UndockFinalWaypointWorld = ConvertUnits.ToDisplayUnits(CurrentRootPosition());
        string remaining = string.IsNullOrWhiteSpace(UndockRemainingTargetNames) ||
                           UndockRemainingTargetNames == "none"
            ? ""
            : $" Retained connection(s): {UndockRemainingTargetNames}.";
        FinishSuccess(
            $"Released the docking connection to {UndockSelectedTargetName} and stopped safely." + remaining);
    }

    private void ResetUndockRuntimeState()
    {
        undockReleasePairs.Clear();
        undockSelectedTarget = null;
        undockDepartureDirection = Vector2.UnitX;
        undockBrakeHoldElapsed = 0f;
        undockSkipDepartureClearance = false;
        IntendedConnectionReleased = false;
        UndockReleaseSignalSent = false;
        UndockSelectedTargetName = "";
        UndockAmbiguousTargetOne = "";
        UndockAmbiguousTargetTwo = "";
        UndockRemainingTargetNames = "";
        UndockFinalWaypointWorld = Vector2.Zero;
    }
}
