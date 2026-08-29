using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;
using System;

namespace AI_NPCs.Shared.AI.Objectives;

public sealed partial class AIObjectiveHelm
{
    private enum PointNavigationTargetKind
    {
        WorldPoint,
        LevelStart,
        LevelEnd,
        SubmarineStandoff
    }

    public static float PointNavigationArrivalToleranceDisplay = 500f;
    public static float PointNavigationArrivalMaximumSpeed = 1.00f;
    public static float PointNavigationArrivalHoldSeconds = 0.50f;
    public static float PointNavigationDirectVisibilityCheckSeconds = 0.50f;
    public static float PointNavigationMovingTargetRefreshSeconds = 0.50f;
    public static float PointNavigationTargetReplanThresholdDisplay = 750f;
    // One full controlled-submarine vertical envelope between our nearest hull edge
    // and the target structure envelope.
    public static float PointNavigationStructureExtraEnvelopeFactor = 0.75f;
    // ADVANCE_SUBMARINE temporarily hands helm authority to the existing evasive
    // controller while external hostile contacts are present. After the ordinary
    // 0.85 s threat retention expires, require this additional continuous safe
    // dwell with the disturbance shield released before navigation resumes.
    public static float AdvanceEvasiveSafeResumeSeconds = 2.00f;

    private PointNavigationTargetKind pointNavigationTargetKind;
    private Vector2 pointNavigationRequestedWorld;
    private Submarine pointNavigationTargetSubmarine;
    private string pointNavigationTargetLabel = "navigation target";
    private Vector2 navigationResolvedRootSim;
    private Vector2 pointNavigationLastPlannedRoot;
    private bool pointNavigationResolved;
    private int pointNavigationSelectedVerticalSide;
    private float pointNavigationArrivalElapsed;
    private double pointNavigationNextRefreshTime;
    private double pointNavigationNextVisibilityCheckTime;
    private string pointNavigationResolutionStatus = "unresolved";
    private string pointNavigationStoppingStatus = "staging=uninitialized";
    // Point-navigation DirectApproach now mirrors the successful docking topology:
    // first enter a physics-derived staging gate below HelmRouteFinishSpeed,
    // then hand off to the actual terminal capture root at the requested arrival speed.
    private bool pointNavigationDirectStagingInitialized;
    private bool pointNavigationFinalApproachActive;
    private Vector2 pointNavigationDirectStagingOffsetSim;
    private Vector2 pointNavigationDirectStagingRootSim;
    private float pointNavigationDirectStagingDistanceSim;
    private bool pointNavigationAdvanceMode;
    private bool advanceEvasiveOverrideActive;
    private HelmPhase advanceEvasiveResumePhase = HelmPhase.Transit;
    private float advanceEvasiveSafeElapsed;
    private string advanceEvasiveStatus = "inactive";
    private bool immediateReplacementComplete;

    public Vector2 PointNavigationFinalWaypointWorld { get; private set; }
    public string PointNavigationTargetLabel => pointNavigationTargetLabel;
    public string PointNavigationResolutionStatus => pointNavigationResolutionStatus;
    public bool AdvanceNavigationEnabled => pointNavigationAdvanceMode;
    public bool AdvanceEvasiveOverrideActive => advanceEvasiveOverrideActive;
    public string AdvanceEvasiveStatus => advanceEvasiveStatus;
    public bool ImmediateReplacementComplete => immediateReplacementComplete;

    public static AIObjectiveHelm CreateNavigateToWorld(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        float worldX,
        float worldY,
        string targetLabel)
    {
        return new AIObjectiveHelm(
            character,
            manager,
            navigationTerminal,
            PointNavigationTargetKind.WorldPoint,
            new Vector2(worldX, worldY),
            null,
            targetLabel,
            false,
            1f);
    }

    public static AIObjectiveHelm CreateNavigateToSubmarine(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        Submarine targetSubmarine,
        string targetLabel)
    {
        return new AIObjectiveHelm(
            character,
            manager,
            navigationTerminal,
            PointNavigationTargetKind.SubmarineStandoff,
            Vector2.Zero,
            targetSubmarine,
            targetLabel,
            false,
            1f);
    }

    public static AIObjectiveHelm CreateNavigateToLevelEndpoint(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        bool navigateBack)
    {
        return new AIObjectiveHelm(
            character,
            manager,
            navigationTerminal,
            navigateBack ? PointNavigationTargetKind.LevelStart : PointNavigationTargetKind.LevelEnd,
            Vector2.Zero,
            null,
            navigateBack ? "level start" : "level destination",
            false,
            1f);
    }

    public static AIObjectiveHelm CreateAdvanceToWorld(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        float worldX,
        float worldY,
        string targetLabel)
    {
        return new AIObjectiveHelm(
            character,
            manager,
            navigationTerminal,
            PointNavigationTargetKind.WorldPoint,
            new Vector2(worldX, worldY),
            null,
            targetLabel,
            true,
            1f);
    }

    public static AIObjectiveHelm CreateAdvanceToSubmarine(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        Submarine targetSubmarine,
        string targetLabel)
    {
        return new AIObjectiveHelm(
            character,
            manager,
            navigationTerminal,
            PointNavigationTargetKind.SubmarineStandoff,
            Vector2.Zero,
            targetSubmarine,
            targetLabel,
            true,
            1f);
    }

    public static AIObjectiveHelm CreateAdvanceToLevelEndpoint(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        bool navigateBack)
    {
        return new AIObjectiveHelm(
            character,
            manager,
            navigationTerminal,
            navigateBack ? PointNavigationTargetKind.LevelStart : PointNavigationTargetKind.LevelEnd,
            Vector2.Zero,
            null,
            navigateBack ? "level start" : "level destination",
            true,
            1f);
    }

    private AIObjectiveHelm(
        Character character,
        AIObjectiveManager manager,
        Item navigationTerminal,
        PointNavigationTargetKind targetKind,
        Vector2 requestedWorld,
        Submarine targetSubmarine,
        string targetLabel,
        bool advanceMode,
        float priorityModifier)
        : base(character, manager, priorityModifier)
    {
        navigationMission = NavigationMission.Navigate;
        requestedTerrainDistanceMetres = 0f;
        reverseTerrainDirection = false;
        this.navigationTerminal = navigationTerminal;
        requestedTargetSubmarine = targetSubmarine;
        requestedCategory = advanceMode ? "advance" : "navigate";
        NavigationTerminal = navigationTerminal;
        TargetSubmarine = targetSubmarine;
        RequestedCategory = requestedCategory;
        rayFixturePredicate = RayFixtureEligible;

        pointNavigationTargetKind = targetKind;
        pointNavigationAdvanceMode = advanceMode;
        advanceEvasiveStatus = advanceMode ? "monitoring" : "inactive";
        pointNavigationRequestedWorld = requestedWorld;
        pointNavigationTargetSubmarine = targetSubmarine;
        pointNavigationTargetLabel = string.IsNullOrWhiteSpace(targetLabel)
            ? "navigation target"
            : targetLabel.Trim();

        for (int i = 0; i < rayProbes.Length; i++)
        {
            rayProbes[i] = new RayProbe
            {
                Name = RayNames[i],
                Direction = Vector2.UnitX,
                LateralOffset = CurtainLaneOffsets[i]
            };
        }
        for (int i = 0; i < predictiveEdgeRayProbes.Length; i++)
        {
            predictiveEdgeRayProbes[i] = new RayProbe
            {
                Name = PredictiveEdgeRayNames[i],
                Direction = Vector2.UnitX,
                LateralOffset = PredictiveEdgeLaneOffsets[i]
            };
        }

        LogStep(
            $"created version={ImplementationVersion} terminal={ItemText(navigationTerminal)} " +
            $"mission={navigationMission} kind={pointNavigationTargetKind} advance={pointNavigationAdvanceMode} " +
            $"requestedWorld={VecText(requestedWorld)} targetSub={SubmarineText(targetSubmarine)} " +
            $"label={pointNavigationTargetLabel} {CharacterStateText()}");
    }

    private static bool IsImmediateEvasiveReplacementReason(string reason)
    {
        return !string.IsNullOrWhiteSpace(reason) &&
               reason.IndexOf("EVASIVE_MANEUVERS", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    public void RequestImmediateManeuverReplacement(string reason)
    {
        if (finished || Abandon || phase == HelmPhase.Cancelled ||
            phase == HelmPhase.Succeeded || phase == HelmPhase.Failed)
        {
            return;
        }

        string resolvedReason = string.IsNullOrWhiteSpace(reason)
            ? "immediately replaced by EVASIVE_MANEUVERS"
            : reason.Trim();

        cancelRequested = false;
        cancelIgnoreTargetGroup = false;
        cancelReason = resolvedReason;
        cancelOutcomeCode = "replaced";
        immediateReplacementComplete = true;

        // This is an emergency command replacement, not a safe-stop handoff.
        // Neutralize the old demand once and relinquish objective ownership now;
        // the new Evasive objective is allowed to take the same helm immediately.
        NeutralizeControls();
        OutcomeCode = "replaced";
        FailureReason = string.Empty;
        StatusText = "Immediately yielding the helm to evasive maneuvers.";
        SetPhase(HelmPhase.Cancelled, resolvedReason + " immediate-no-safe-cancel");
        finished = true;
        Abandon = true;
        LogStep("immediate maneuver replacement complete reason=" + resolvedReason);
    }

    private void ResetPointNavigationRuntimeState()
    {
        pointNavigationArrivalElapsed = 0f;
        pointNavigationNextRefreshTime = 0.0;
        pointNavigationNextVisibilityCheckTime = 0.0;
        pointNavigationResolved = false;
        navigationResolvedRootSim = Vector2.Zero;
        pointNavigationLastPlannedRoot = Vector2.Zero;
        pointNavigationSelectedVerticalSide = 0;
        pointNavigationResolutionStatus = "reset";
        ResetPointNavigationDirectApproachState();
        advanceEvasiveOverrideActive = false;
        advanceEvasiveResumePhase = HelmPhase.Transit;
        advanceEvasiveSafeElapsed = 0f;
        advanceEvasiveStatus = pointNavigationAdvanceMode ? "monitoring" : "inactive";
        PointNavigationFinalWaypointWorld = Vector2.Zero;
        immediateReplacementComplete = false;
    }

    private float PointNavigationTargetReplanThresholdSim()
    {
        float threshold = ConvertUnits.ToSimUnits(
            IsFinite(PointNavigationTargetReplanThresholdDisplay)
                ? MathHelper.Clamp(PointNavigationTargetReplanThresholdDisplay, 50f, 10000f)
                : 750f);
        return threshold * threshold;
    }

    private Submarine PointNavigationStructureTarget()
    {
        if (pointNavigationTargetKind == PointNavigationTargetKind.SubmarineStandoff)
        {
            return pointNavigationTargetSubmarine != null &&
                   !pointNavigationTargetSubmarine.Removed
                ? pointNavigationTargetSubmarine
                : null;
        }

        Level level = Level.Loaded;
        if (level == null) { return null; }
        Submarine endpointOutpost = pointNavigationTargetKind == PointNavigationTargetKind.LevelStart
            ? level.StartOutpost
            : pointNavigationTargetKind == PointNavigationTargetKind.LevelEnd
                ? level.EndOutpost
                : null;
        return endpointOutpost != null && !endpointOutpost.Removed
            ? endpointOutpost
            : null;
    }

    private Vector2 PointNavigationTargetVelocity()
    {
        if (pointNavigationTargetKind == PointNavigationTargetKind.SubmarineStandoff &&
            pointNavigationTargetSubmarine != null &&
            !pointNavigationTargetSubmarine.Removed)
        {
            return pointNavigationTargetSubmarine.Velocity;
        }
        return Vector2.Zero;
    }

    private bool TryResolvePointNavigationTarget(
        bool forceRefresh,
        out Vector2 targetRoot,
        out string reason)
    {
        targetRoot = navigationResolvedRootSim;
        reason = pointNavigationResolutionStatus;
        if (!IsPointNavigation)
        {
            reason = "not a point-navigation mission";
            return false;
        }
        if (!forceRefresh && pointNavigationResolved && Timing.TotalTime < pointNavigationNextRefreshTime)
        {
            return IsFinite(targetRoot);
        }

        pointNavigationNextRefreshTime = Timing.TotalTime + Math.Max(
            0.10f,
            IsFinite(PointNavigationMovingTargetRefreshSeconds)
                ? MathHelper.Clamp(PointNavigationMovingTargetRefreshSeconds, 0.10f, 5f)
                : 0.50f);

        switch (pointNavigationTargetKind)
        {
            case PointNavigationTargetKind.WorldPoint:
                if (!IsFinite(pointNavigationRequestedWorld))
                {
                    reason = "The requested world navigation point is invalid.";
                    return false;
                }
                targetRoot = ConvertUnits.ToSimUnits(pointNavigationRequestedWorld);
                break;

            case PointNavigationTargetKind.LevelStart:
            case PointNavigationTargetKind.LevelEnd:
            {
                Level level = Level.Loaded;
                if (level == null)
                {
                    reason = "The level navigation endpoint is unavailable.";
                    return false;
                }

                // v221: a loaded level endpoint outpost is a structure, not a point.
                // Level.StartPosition/EndPosition is commonly inside (or near the
                // center of) the generated outpost. Navigating the submarine root to
                // that raw coordinate bypassed the structure stand-off resolver and
                // could send the submarine straight into the outpost. Use the same
                // exact horizontally-centered, one-envelope above/below stand-off as
                // named outposts, wrecks and beacons whenever the endpoint outpost
                // exists. Fall back to the raw endpoint only for levels without a
                // loaded endpoint structure.
                Submarine endpointOutpost = PointNavigationStructureTarget();
                if (endpointOutpost != null)
                {
                    if (!TryResolveStructureStandoffRoot(
                            endpointOutpost,
                            out targetRoot,
                            out string standoffReason))
                    {
                        reason =
                            $"The level endpoint outpost has no collision-free centered stand-off: {standoffReason}";
                        return false;
                    }
                    navigationResolvedRootSim = targetRoot;
                    pointNavigationResolved = true;
                    pointNavigationResolutionStatus =
                        $"{pointNavigationTargetKind}-outpost {standoffReason}";
                    reason = pointNavigationResolutionStatus;
                    return true;
                }

                Vector2 world = pointNavigationTargetKind == PointNavigationTargetKind.LevelStart
                    ? level.StartPosition
                    : level.EndPosition;
                if (!IsFinite(world))
                {
                    reason = "The level navigation endpoint is invalid.";
                    return false;
                }
                targetRoot = ConvertUnits.ToSimUnits(world);
                break;
            }

            case PointNavigationTargetKind.SubmarineStandoff:
                if (!TryResolveStructureStandoffRoot(out targetRoot, out reason))
                {
                    return false;
                }
                navigationResolvedRootSim = targetRoot;
                pointNavigationResolved = true;
                pointNavigationResolutionStatus = reason;
                return true;

            default:
                reason = "Unsupported point-navigation target kind.";
                return false;
        }

        if (!IsFinite(targetRoot))
        {
            reason = "The navigation target could not be converted to simulation coordinates.";
            return false;
        }

        navigationResolvedRootSim = targetRoot;
        pointNavigationResolved = true;
        pointNavigationResolutionStatus =
            $"resolved {pointNavigationTargetKind} root={VecText(ConvertUnits.ToDisplayUnits(targetRoot))}";
        reason = pointNavigationResolutionStatus;
        return true;
    }

    private readonly struct NavigationStandoffCandidate
    {
        public NavigationStandoffCandidate(
            Vector2 root,
            int side,
            bool locallyClear,
            bool directClear,
            float distance,
            string status)
        {
            Root = root;
            Side = side;
            LocallyClear = locallyClear;
            DirectClear = directClear;
            Distance = distance;
            Status = status ?? "unknown";
        }

        public Vector2 Root { get; }
        public int Side { get; }
        public bool LocallyClear { get; }
        public bool DirectClear { get; }
        public float Distance { get; }
        public string Status { get; }
    }

    private bool TryResolveStructureStandoffRoot(out Vector2 selectedRoot, out string reason)
    {
        return TryResolveStructureStandoffRoot(
            PointNavigationStructureTarget(),
            out selectedRoot,
            out reason);
    }

    private bool TryResolveStructureStandoffRoot(
        Submarine targetSubmarine,
        out Vector2 selectedRoot,
        out string reason)
    {
        selectedRoot = Vector2.Zero;
        reason = "structure target unavailable";
        if (targetSubmarine == null || targetSubmarine.Removed)
        {
            return false;
        }
        if (!envelopeValid)
        {
            reason = "The controlled submarine envelope is not ready.";
            return false;
        }
        if (!TryGetSubmarineGroupCollidableEnvelope(
                targetSubmarine,
                out Vector2 targetMinimum,
                out Vector2 targetMaximum))
        {
            reason = "The target structure envelope could not be measured.";
            return false;
        }

        Vector2 currentRoot = CurrentRootPosition();
        float controlledHeight = Math.Max(
            RayDistanceEpsilon,
            envelopeMaximumLocal.Y - envelopeMinimumLocal.Y);
        float extraFactor = IsFinite(PointNavigationStructureExtraEnvelopeFactor)
            ? MathHelper.Clamp(PointNavigationStructureExtraEnvelopeFactor, 0f, 4f)
            : 1f;
        float extraGap = controlledHeight * extraFactor;

        // Exact horizontal center alignment. Do not slide the terminal root left or
        // right merely to preserve overlap or gain extra terrain clearance. The
        // controlled envelope center must sit directly above/below the target envelope
        // center. A centered side is accepted whenever the complete rectangle is not
        // actually intersecting geometry; nearby non-contact terrain is allowed.
        float targetCenterX = (targetMinimum.X + targetMaximum.X) * 0.5f;
        float controlledEnvelopeCenterLocalX =
            (envelopeMinimumLocal.X + envelopeMaximumLocal.X) * 0.5f;
        float rootX = targetCenterX - controlledEnvelopeCenterLocalX;
        Vector2 above = new Vector2(
            rootX,
            targetMaximum.Y + extraGap - envelopeMinimumLocal.Y);
        Vector2 below = new Vector2(
            rootX,
            targetMinimum.Y - extraGap - envelopeMaximumLocal.Y);

        NavigationStandoffCandidate aboveCandidate = EvaluateNavigationStandoffCandidate(above, +1);
        NavigationStandoffCandidate belowCandidate = EvaluateNavigationStandoffCandidate(below, -1);

        NavigationStandoffCandidate chosen;
        if (pointNavigationSelectedVerticalSide > 0 && aboveCandidate.LocallyClear)
        {
            chosen = aboveCandidate;
        }
        else if (pointNavigationSelectedVerticalSide < 0 && belowCandidate.LocallyClear)
        {
            chosen = belowCandidate;
        }
        else if (aboveCandidate.LocallyClear && !belowCandidate.LocallyClear)
        {
            chosen = aboveCandidate;
        }
        else if (belowCandidate.LocallyClear && !aboveCandidate.LocallyClear)
        {
            chosen = belowCandidate;
        }
        else if (aboveCandidate.LocallyClear && belowCandidate.LocallyClear)
        {
            float targetCenterY = (targetMinimum.Y + targetMaximum.Y) * 0.5f;
            bool alreadyAbove = currentRoot.Y >= targetCenterY;
            NavigationStandoffCandidate sameSide = alreadyAbove ? aboveCandidate : belowCandidate;
            NavigationStandoffCandidate otherSide = alreadyAbove ? belowCandidate : aboveCandidate;
            chosen = sameSide.DirectClear || !otherSide.DirectClear
                ? sameSide
                : otherSide;
        }
        else
        {
            reason =
                $"Neither one-envelope structure standoff has local clearance. " +
                $"above=({aboveCandidate.Status}) below=({belowCandidate.Status})";
            return false;
        }

        pointNavigationSelectedVerticalSide = chosen.Side;
        selectedRoot = chosen.Root;
        reason =
            $"structure-standoff side={(chosen.Side > 0 ? "above" : "below")} " +
            $"targetEnvelope={VecText(ConvertUnits.ToDisplayUnits(targetMinimum))}.." +
            $"{VecText(ConvertUnits.ToDisplayUnits(targetMaximum))} " +
            $"root={VecText(ConvertUnits.ToDisplayUnits(chosen.Root))} " +
            $"centerXW={ConvertUnits.ToDisplayUnits(targetCenterX):0.0} " +
            $"controlledCenterXW={ConvertUnits.ToDisplayUnits(chosen.Root.X + controlledEnvelopeCenterLocalX):0.0} " +
            $"centerErrorW={ConvertUnits.ToDisplayUnits((chosen.Root.X + controlledEnvelopeCenterLocalX) - targetCenterX):0.000} " +
            $"above=({aboveCandidate.Status}) below=({belowCandidate.Status})";
        return true;
    }

    private NavigationStandoffCandidate EvaluateNavigationStandoffCandidate(Vector2 candidate, int side)
    {
        Vector2 currentRoot = CurrentRootPosition();
        Vector2 pointProbeEnd = candidate + new Vector2(RayDistanceEpsilon * 4f, 0f);
        bool locallyClear = RouteSegmentClear(
            candidate,
            pointProbeEnd,
            out string localStatus,
            allowStartContactExit: false);
        bool directClear = locallyClear && RouteSegmentClear(
            currentRoot,
            candidate,
            out string directStatus,
            allowStartContactExit: true);
        float distance = Vector2.Distance(currentRoot, candidate);
        string status =
            $"local={locallyClear}:{localStatus} direct={directClear} " +
            $"distanceW={ConvertUnits.ToDisplayUnits(distance):0}";
        return new NavigationStandoffCandidate(
            candidate,
            side,
            locallyClear,
            directClear,
            distance,
            status);
    }

    private bool TrySwitchPointNavigationStructureSideAfterRouteFailure(
        out Vector2 alternateRoot,
        out string reason)
    {
        alternateRoot = Vector2.Zero;
        reason = "no alternate point-navigation side";
        if (!IsPointNavigation ||
            PointNavigationStructureTarget() == null ||
            pointNavigationSelectedVerticalSide == 0)
        {
            return false;
        }

        int oldSide = pointNavigationSelectedVerticalSide;
        pointNavigationSelectedVerticalSide = -oldSide;
        pointNavigationResolved = false;
        pointNavigationNextRefreshTime = 0.0;
        if (!TryResolvePointNavigationTarget(forceRefresh: true, out alternateRoot, out reason))
        {
            pointNavigationSelectedVerticalSide = oldSide;
            pointNavigationResolved = false;
            pointNavigationNextRefreshTime = 0.0;
            return false;
        }
        if (pointNavigationSelectedVerticalSide == oldSide)
        {
            return false;
        }
        return true;
    }

    private bool UpdatePointNavigationTargetDuringTransit()
    {
        if (!IsPointNavigation) { return false; }
        if (!TryResolvePointNavigationTarget(
                forceRefresh: false,
                out Vector2 targetRoot,
                out string targetReason))
        {
            RequestSafeFailure(targetReason, "navigation_target_unavailable", false);
            return true;
        }

        navigationResolvedRootSim = targetRoot;
        if (!pointNavigationResolved || pointNavigationLastPlannedRoot == Vector2.Zero)
        {
            pointNavigationLastPlannedRoot = targetRoot;
            return false;
        }
        if (Vector2.DistanceSquared(targetRoot, pointNavigationLastPlannedRoot) <=
            PointNavigationTargetReplanThresholdSim())
        {
            return false;
        }

        pointNavigationLastPlannedRoot = targetRoot;
        plannedStagingRoot = targetRoot;
        ResetRoutePlanning(targetRoot, clearRejections: true);
        SetPhase(
            HelmPhase.PlanRoute,
            $"point-navigation target moved; replanning {pointNavigationTargetLabel}");
        return true;
    }

    private void ResetPointNavigationDirectApproachState()
    {
        pointNavigationDirectStagingInitialized = false;
        pointNavigationFinalApproachActive = false;
        pointNavigationDirectStagingOffsetSim = Vector2.Zero;
        pointNavigationDirectStagingRootSim = Vector2.Zero;
        pointNavigationDirectStagingDistanceSim = 0f;
        pointNavigationStoppingStatus = "staging=uninitialized";
    }

    private float PointNavigationFinalApproachStagingDistance(
        Vector2 approachDirection,
        float terminalSpeed,
        float arrivalTolerance,
        out string status)
    {
        if (approachDirection.LengthSquared() <= RayDistanceEpsilon * RayDistanceEpsilon)
        {
            approachDirection = Vector2.UnitY;
        }
        else
        {
            approachDirection.Normalize();
        }

        float absX = Math.Abs(approachDirection.X);
        float absY = Math.Abs(approachDirection.Y);
        float horizontalBrake = Math.Max(
            horizontalCapability.BrakingAcceleration(approachDirection.X >= 0f ? 1f : -1f),
            MinimumMeasuredAcceleration);
        float verticalBrake = Math.Max(
            verticalCapability.BrakingAcceleration(approachDirection.Y >= 0f ? 1f : -1f),
            MinimumMeasuredAcceleration);
        float brakingAcceleration = Math.Max(
            MinimumMeasuredAcceleration,
            absX * horizontalBrake + absY * verticalBrake);
        float responseDelay = Math.Max(
            absX > RayDistanceEpsilon
                ? horizontalCapability.BrakingDelay(approachDirection.X >= 0f ? 1f : -1f)
                : 0f,
            absY > RayDistanceEpsilon
                ? verticalCapability.BrakingDelay(approachDirection.Y >= 0f ? 1f : -1f)
                : 0f) + ManualCommandResponseReserve;
        float disturbance = Math.Min(
            Math.Max(0f, DirectionalDisturbanceAcceleration(
                approachDirection,
                includeTargetMotion: true)),
            brakingAcceleration * 0.45f);
        float dragCoefficient =
            VanillaHorizontalDragCoefficient * absX * absX * absX +
            VanillaVerticalDragCoefficient * absY * absY * absY;
        float stagingEntrySpeed = Math.Max(
            terminalSpeed,
            HelmRouteFinishSpeed);
        float nominalStoppingDistance = StoppingDistanceToSpeedMagnitude(
            stagingEntrySpeed,
            terminalSpeed,
            brakingAcceleration,
            Math.Max(0f, responseDelay),
            disturbance,
            dragCoefficient,
            margin: 0f);
        float stoppingFactor = Math.Max(0.05f, FinalSuicideBurnStoppingDistanceFactor);
        // Match the previous suicide-burn solve exactly, but invert it once to place
        // a fixed staging gate. At this distance SolveAllowedSpeedToTerminalSpeed
        // would permit HelmRouteFinishSpeed while still reserving the arrival
        // tolerance and the global 1.05 stopping-distance factor.
        float stagingDistance = stoppingFactor *
            (Math.Max(0f, nominalStoppingDistance) + Math.Max(0f, arrivalTolerance));
        stagingDistance = Math.Max(arrivalTolerance, stagingDistance);
        status =
            $"staging=factor={stoppingFactor:0.00} requiredW={ConvertUnits.ToDisplayUnits(stagingDistance):0} " +
            $"entry={stagingEntrySpeed:0.00} terminal={terminalSpeed:0.00} " +
            $"brake={brakingAcceleration:0.000} delay={responseDelay:0.00}";
        return stagingDistance;
    }

    private void InitializePointNavigationDirectApproachStaging(
        Vector2 targetRoot,
        Vector2 targetVelocity)
    {
        ResetPointNavigationDirectApproachState();
        if (!IsPointNavigation || !IsFinite(targetRoot)) { return; }

        Vector2 currentRoot = CurrentRootPosition();
        Vector2 approach = targetRoot - currentRoot;
        float currentDistance = approach.Length();
        Vector2 approachDirection = currentDistance > RayDistanceEpsilon
            ? approach / currentDistance
            : Vector2.UnitY;
        float arrivalTolerance = ConvertUnits.ToSimUnits(
            IsFinite(PointNavigationArrivalToleranceDisplay)
                ? MathHelper.Clamp(PointNavigationArrivalToleranceDisplay, 25f, 5000f)
                : 500f);
        float arrivalSpeed = IsFinite(PointNavigationArrivalMaximumSpeed)
            ? MathHelper.Clamp(PointNavigationArrivalMaximumSpeed, 0.05f, 5f)
            : 0.50f;
        float requiredStagingDistance = PointNavigationFinalApproachStagingDistance(
            approachDirection,
            arrivalSpeed,
            arrivalTolerance,
            out string stagingStatus);

        // If DirectApproach begins after the ideal staging plane (for example after
        // an evasive excursion or late route promotion), brake at the current root
        // instead of manufacturing a staging point behind the submarine. Docking's
        // BrakeForFinalCorridor does the same conceptual job: shed speed first, then
        // commit to the terminal stroke.
        float effectiveStagingDistance = Math.Min(currentDistance, requiredStagingDistance);
        pointNavigationDirectStagingOffsetSim = approachDirection * effectiveStagingDistance;
        pointNavigationDirectStagingRootSim = targetRoot - pointNavigationDirectStagingOffsetSim;
        pointNavigationDirectStagingDistanceSim = effectiveStagingDistance;
        pointNavigationDirectStagingInitialized = true;
        Vector2 entryRelativeVelocity = controlledSubmarine != null
            ? controlledSubmarine.Velocity - targetVelocity
            : Vector2.Zero;
        pointNavigationFinalApproachActive =
            currentDistance <= MpcStagingToleranceSim &&
            entryRelativeVelocity.Length() < HelmRouteFinishSpeed;
        pointNavigationStoppingStatus =
            $"{stagingStatus} stageW={ConvertUnits.ToDisplayUnits(effectiveStagingDistance):0} " +
            $"stageRoot={VecText(ConvertUnits.ToDisplayUnits(pointNavigationDirectStagingRootSim))} " +
            $"mode={(pointNavigationFinalApproachActive ? "final" : "staging")}";
    }

    private Vector2 PointNavigationDirectStagingRoot(Vector2 targetRoot)
    {
        if (!pointNavigationDirectStagingInitialized)
        {
            InitializePointNavigationDirectApproachStaging(
                targetRoot,
                PointNavigationTargetVelocity());
        }
        if (!pointNavigationDirectStagingInitialized)
        {
            return targetRoot;
        }

        pointNavigationDirectStagingRootSim =
            targetRoot - pointNavigationDirectStagingOffsetSim;
        return pointNavigationDirectStagingRootSim;
    }

    private void ActPointNavigationDirectApproach(float deltaTime)
    {
        if (!ValidateActivePairAndHelm()) { return; }
        if (!TryResolvePointNavigationTarget(
                forceRefresh: false,
                out Vector2 targetRoot,
                out string targetReason))
        {
            RequestSafeFailure(targetReason, "navigation_target_unavailable", false);
            return;
        }

        navigationResolvedRootSim = targetRoot;
        Vector2 currentRoot = CurrentRootPosition();
        Vector2 targetVelocity = PointNavigationTargetVelocity();
        Vector2 relativeVelocity = controlledSubmarine.Velocity - targetVelocity;
        float distance = Vector2.Distance(currentRoot, targetRoot);
        float arrivalTolerance = ConvertUnits.ToSimUnits(
            IsFinite(PointNavigationArrivalToleranceDisplay)
                ? MathHelper.Clamp(PointNavigationArrivalToleranceDisplay, 25f, 5000f)
                : 500f);
        float arrivalSpeed = IsFinite(PointNavigationArrivalMaximumSpeed)
            ? MathHelper.Clamp(PointNavigationArrivalMaximumSpeed, 0.05f, 5f)
            : 0.50f;
        float arrivalHold = IsFinite(PointNavigationArrivalHoldSeconds)
            ? MathHelper.Clamp(PointNavigationArrivalHoldSeconds, 0f, 5f)
            : 0.50f;

        Vector2 stagingRoot = PointNavigationDirectStagingRoot(targetRoot);
        float stagingDistance = Vector2.Distance(currentRoot, stagingRoot);
        bool crossedStagingPlane = HasReachedOrPassedStagingPlane(
            currentRoot,
            stagingRoot,
            targetRoot);
        float stagingTolerance = MpcEnabled
            ? MpcStagingToleranceSim
            : WaypointPositionToleranceSim;
        if (!pointNavigationFinalApproachActive &&
            (crossedStagingPlane || stagingDistance <= stagingTolerance) &&
            relativeVelocity.Length() < HelmRouteFinishSpeed)
        {
            pointNavigationFinalApproachActive = true;
            pointNavigationArrivalElapsed = 0f;
            pointNavigationStoppingStatus =
                $"staging=handoff stageW={ConvertUnits.ToDisplayUnits(pointNavigationDirectStagingDistanceSim):0} " +
                $"entry={relativeVelocity.Length():0.00}/{HelmRouteFinishSpeed:0.00} terminal={arrivalSpeed:0.00}";
            routeDebugStatus = "point-navigation-final-handoff";
            ResetNavigationProgress(distance);
            // Deliberately stay in DirectApproach. The point-navigation MPC target
            // builder switches from the docking-style two-target staging horizon to
            // the single terminal capture target on the next solve.
        }

        bool arrivalReady =
            pointNavigationFinalApproachActive &&
            distance <= arrivalTolerance &&
            relativeVelocity.Length() <= arrivalSpeed &&
            !mpcDebugShieldEmergency;
        pointNavigationArrivalElapsed = arrivalReady
            ? pointNavigationArrivalElapsed + Math.Max(0f, deltaTime)
            : 0f;

        if (arrivalReady && pointNavigationArrivalElapsed >= arrivalHold)
        {
            EngagePointNavigationMaintainPosition(targetRoot);
            FinishSuccess($"Reached {pointNavigationTargetLabel} and engaged maintain position.");
            return;
        }

        if (Timing.TotalTime >= pointNavigationNextVisibilityCheckTime)
        {
            pointNavigationNextVisibilityCheckTime = Timing.TotalTime + Math.Max(
                0.10f,
                IsFinite(PointNavigationDirectVisibilityCheckSeconds)
                    ? MathHelper.Clamp(PointNavigationDirectVisibilityCheckSeconds, 0.10f, 5f)
                    : 0.50f);
            if (!RouteSegmentClear(
                    currentRoot,
                    targetRoot,
                    out string directStatus,
                    allowStartContactExit: true))
            {
                pointNavigationLastPlannedRoot = targetRoot;
                plannedStagingRoot = targetRoot;
                ResetRoutePlanning(targetRoot, clearRejections: false);
                SetPhase(
                    HelmPhase.PlanRoute,
                    "point-navigation direct approach became blocked: " + directStatus);
                return;
            }
        }

        Vector2 guidanceRoot = pointNavigationFinalApproachActive
            ? targetRoot
            : stagingRoot;
        float guidanceDistance = Vector2.Distance(currentRoot, guidanceRoot);
        routeDebugStatus =
            $"point-navigation direct mode={(pointNavigationFinalApproachActive ? "final" : "staging")} " +
            $"target={VecText(ConvertUnits.ToDisplayUnits(targetRoot))} " +
            $"stage={VecText(ConvertUnits.ToDisplayUnits(stagingRoot))} " +
            $"distanceW={ConvertUnits.ToDisplayUnits(distance):0} " +
            $"stageDistanceW={ConvertUnits.ToDisplayUnits(guidanceDistance):0} " +
            $"relativeSpeed={relativeVelocity.Length():0.00}/" +
            $"{(pointNavigationFinalApproachActive ? arrivalSpeed : HelmRouteFinishSpeed):0.00} " +
            $"capture={pointNavigationArrivalElapsed:0.00}/{arrivalHold:0.00}s " +
            $"{pointNavigationStoppingStatus} " +
            pointNavigationResolutionStatus;
        StatusText = pointNavigationFinalApproachActive
            ? $"Making the final approach to {pointNavigationTargetLabel}; " +
              $"distance={ConvertUnits.ToDisplayUnits(distance):0} world units."
            : $"Approaching the braking point for {pointNavigationTargetLabel}; " +
              $"staging distance={ConvertUnits.ToDisplayUnits(guidanceDistance):0} world units.";

        ApplyGuidance(
            guidanceRoot,
            targetVelocity,
            finalMode: pointNavigationFinalApproachActive,
            allowContactException: false,
            deltaTime,
            avoidanceEndpointRoot: guidanceRoot);
    }

    private void EngagePointNavigationMaintainPosition(Vector2 targetRootSim)
    {
        if (steering == null || !IsFinite(targetRootSim)) { return; }
        Vector2 targetWorld = ConvertUnits.ToDisplayUnits(targetRootSim);
        PointNavigationFinalWaypointWorld = targetWorld;
        steering.SteeringInput = Vector2.Zero;
        steering.TargetVelocity = Vector2.Zero;
        steering.AutoPilot = true;
        steering.MaintainPos = true;
        steering.PosToMaintain = targetWorld;
        previousAutoPilot = true;
        movementCommanded = true;
        LogStep(
            $"point-navigation handed to maintain-position target={VecText(targetWorld)} " +
            $"label={pointNavigationTargetLabel} resolution=({pointNavigationResolutionStatus})");
    }
}
