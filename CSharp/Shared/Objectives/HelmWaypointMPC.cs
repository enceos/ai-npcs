using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using FarseerPhysics.Dynamics;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;

namespace AI_NPCs.Shared.AI.Objectives
{
    /// <summary>
    /// A position/velocity gate used by the helm objective's nonlinear MPC.
    /// Positions and velocities use Barotrauma/Farseer simulation units.
    /// </summary>
    internal readonly struct HelmMPCTarget
    {
        public HelmMPCTarget(
            Vector2 position,
            Vector2 velocity,
            float tolerance,
            float maximumRelativeSpeed = -1f,
            bool terminal = false,
            bool alignVelocityToLineOfSight = false)
            : this(
                position,
                velocity,
                tolerance,
                maximumRelativeSpeed,
                terminal,
                alignVelocityToLineOfSight,
                trackRouteCorridor: false,
                routeCorridorStart: Vector2.Zero,
                routeCorridorEnd: Vector2.Zero,
                limitSpeedAlongDirection: false,
                speedLimitDirection: Vector2.Zero,
                maximumSpeedAlongDirection: -1f,
                trackTargetVelocity: false,
                targetVelocityTrackingWeight: -1d)
        {
        }

        public HelmMPCTarget(
            Vector2 position,
            Vector2 velocity,
            float tolerance,
            float maximumRelativeSpeed,
            bool terminal,
            bool alignVelocityToLineOfSight,
            bool trackRouteCorridor,
            Vector2 routeCorridorStart,
            Vector2 routeCorridorEnd,
            bool limitSpeedAlongDirection = false,
            Vector2 speedLimitDirection = default(Vector2),
            float maximumSpeedAlongDirection = -1f,
            double routeCorridorCrossTrackPositionWeight = -1d,
            double routeCorridorCrossTrackVelocityWeight = -1d,
            bool trackTargetVelocity = false,
            double targetVelocityTrackingWeight = -1d,
            Vector2? velocityTrackingReference = null)
        {
            Position = position;
            Velocity = velocity;
            Tolerance = Math.Max(0.001f, tolerance);
            MaximumRelativeSpeed = maximumRelativeSpeed;
            Terminal = terminal;
            AlignVelocityToLineOfSight = alignVelocityToLineOfSight;
            RouteCorridorStart = routeCorridorStart;
            Vector2 corridorDelta = routeCorridorEnd - routeCorridorStart;
            float corridorLengthSquared = corridorDelta.LengthSquared();
            TrackRouteCorridor = trackRouteCorridor &&
                IsFinite(routeCorridorStart) &&
                IsFinite(routeCorridorEnd) &&
                corridorLengthSquared > 0.00000001f;
            RouteCorridorTangent = TrackRouteCorridor
                ? corridorDelta / (float)Math.Sqrt(corridorLengthSquared)
                : Vector2.Zero;
            RouteCorridorCrossTrackPositionWeight =
                TrackRouteCorridor && IsFinite(routeCorridorCrossTrackPositionWeight) &&
                routeCorridorCrossTrackPositionWeight >= 0d
                    ? routeCorridorCrossTrackPositionWeight
                    : -1d;
            RouteCorridorCrossTrackVelocityWeight =
                TrackRouteCorridor && IsFinite(routeCorridorCrossTrackVelocityWeight) &&
                routeCorridorCrossTrackVelocityWeight >= 0d
                    ? routeCorridorCrossTrackVelocityWeight
                    : -1d;

            float speedDirectionLengthSquared = speedLimitDirection.LengthSquared();
            LimitSpeedAlongDirection = limitSpeedAlongDirection &&
                IsFinite(speedLimitDirection) &&
                IsFinite(maximumSpeedAlongDirection) &&
                maximumSpeedAlongDirection >= 0f &&
                speedDirectionLengthSquared > 0.00000001f;
            SpeedLimitDirection = LimitSpeedAlongDirection
                ? speedLimitDirection / (float)Math.Sqrt(speedDirectionLengthSquared)
                : Vector2.Zero;
            MaximumSpeedAlongDirection = LimitSpeedAlongDirection
                ? Math.Max(0f, maximumSpeedAlongDirection)
                : -1f;
            TrackTargetVelocity = trackTargetVelocity && IsFinite(velocity);
            TargetVelocityTrackingWeight =
                TrackTargetVelocity && IsFinite(targetVelocityTrackingWeight) &&
                targetVelocityTrackingWeight >= 0d
                    ? targetVelocityTrackingWeight
                    : -1d;
            VelocityTrackingReference =
                TrackTargetVelocity && velocityTrackingReference.HasValue &&
                IsFinite(velocityTrackingReference.Value)
                    ? velocityTrackingReference.Value
                    : Velocity;
        }

        public Vector2 Position { get; }
        public Vector2 Velocity { get; }
        public float Tolerance { get; }
        public float MaximumRelativeSpeed { get; }
        public bool Terminal { get; }
        // Helm LOS course lock. A far fixed waypoint is usually outside the
        // finite MPC horizon, so pure distance cost does not uniquely prefer a
        // velocity vector collinear with the waypoint bearing. When enabled,
        // predicted cross-track relative velocity is explicitly penalized.
        public bool AlignVelocityToLineOfSight { get; }
        // Route-centerline cue. Terrain follow uses the controller defaults; non-terrain helm
        // Transit may opt into softer per-target weights. The tangent is precomputed,
        // so each MPC integration step needs only two 2D cross products and no route
        // scan, allocation, or geometry query inside the optimizer.
        public bool TrackRouteCorridor { get; }
        public Vector2 RouteCorridorStart { get; }
        public Vector2 RouteCorridorTangent { get; }
        // Per-target corridor weights let helm Transit use a deliberately softer
        // centerline cue without weakening the established terrain-follow weights.
        // Negative values mean "use the controller defaults" for compatibility.
        public double RouteCorridorCrossTrackPositionWeight { get; }
        public double RouteCorridorCrossTrackVelocityWeight { get; }
        // Terrain-turn anticipation can constrain only the component of velocity
        // that carries the submarine through an upcoming corner. This avoids a
        // world-X-only speed clamp and still permits the vertical/lateral velocity
        // needed to rotate onto the outgoing route.
        public bool LimitSpeedAlongDirection { get; }
        public Vector2 SpeedLimitDirection { get; }
        public float MaximumSpeedAlongDirection { get; }
        // Evasive maneuvering uses moving tactical gates. This opt-in term keeps
        // the predicted submarine velocity close to the gate's requested velocity
        // throughout the horizon instead of checking speed only at gate crossing.
        public bool TrackTargetVelocity { get; }
        public double TargetVelocityTrackingWeight { get; }
        public Vector2 VelocityTrackingReference { get; }

        public Vector2 PositionAt(float elapsed) => Position + Velocity * elapsed;

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(double value) =>
            !double.IsNaN(value) && !double.IsInfinity(value);

        private static bool IsFinite(Vector2 value) =>
            IsFinite(value.X) && IsFinite(value.Y);
    }

    internal struct HelmMPCState
    {
        public Vector2 Position;
        public Vector2 Velocity;
        public Vector2 ActuatorAcceleration;

        public HelmMPCState(
            Vector2 position,
            Vector2 velocity,
            Vector2 actuatorAcceleration)
        {
            Position = position;
            Velocity = velocity;
            ActuatorAcceleration = actuatorAcceleration;
        }
    }

    /// <summary>
    /// The single deterministic model shared by MPC prediction and actuator-state
    /// estimation. Acceleration limits are positive magnitudes for each direction.
    /// </summary>
    internal sealed class HelmMPCVehicleModel
    {
        private const float MinimumAcceleration = 0.0001f;
        private const float MinimumTimeConstant = 0.05f;

        public Vector2 PositiveAcceleration = new Vector2(0.015f, 0.008f);
        public Vector2 NegativeAcceleration = new Vector2(0.015f, 0.008f);
        public Vector2 PositiveTimeConstant = new Vector2(0.275f, 1.0f);
        public Vector2 NegativeTimeConstant = new Vector2(0.275f, 1.0f);
        public Vector2 ConstantAcceleration;
        public float HorizontalDragCoefficient = 0.01f;
        public float VerticalDragCoefficient = 0.05f;
        public Func<Vector2, Vector2, float, Vector2> CurrentAccelerationAt;
        public HelmMPCObstacleField ObstacleField;
        public bool AllowObstacleStartExit = true;

        public Vector2 DragAcceleration(Vector2 velocity)
        {
            return new Vector2(
                -Math.Sign(velocity.X) * velocity.X * velocity.X * HorizontalDragCoefficient,
                -Math.Sign(velocity.Y) * velocity.Y * velocity.Y * VerticalDragCoefficient);
        }

        public Vector2 KnownDisturbance(Vector2 position, Vector2 velocity, float deltaTime)
        {
            Vector2 current = CurrentAccelerationAt == null
                ? Vector2.Zero
                : CurrentAccelerationAt(position, velocity, deltaTime);
            return DragAcceleration(velocity) + ConstantAcceleration + current;
        }

        public Vector2 TargetActuatorAcceleration(Vector2 unitCommand)
        {
            unitCommand = HelmWaypointMPCController.ClampLength(unitCommand, 1f);
            return new Vector2(
                MapAxis(unitCommand.X, PositiveAcceleration.X, NegativeAcceleration.X),
                MapAxis(unitCommand.Y, PositiveAcceleration.Y, NegativeAcceleration.Y));
        }

        public Vector2 UnitCommandForAcceleration(Vector2 acceleration)
        {
            return HelmWaypointMPCController.ClampLength(
                new Vector2(
                    InverseMapAxis(acceleration.X, PositiveAcceleration.X, NegativeAcceleration.X),
                    InverseMapAxis(acceleration.Y, PositiveAcceleration.Y, NegativeAcceleration.Y)),
                1f);
        }

        /// <summary>
        /// Maximum instantaneous actuator acceleration magnitude that can be
        /// produced exactly along <paramref name="direction"/> while respecting
        /// the unit-disk helm command limit. This converts a geometric bearing
        /// into physical acceleration before any X/Y command is chosen, so unequal
        /// engine/ballast authority cannot bias a diagonal seed.
        /// </summary>
        public float MaximumAccelerationMagnitudeAlongDirection(Vector2 direction)
        {
            if (!IsFinite(direction.X) || !IsFinite(direction.Y) ||
                direction.LengthSquared() <= 0.00000001f)
            {
                return 0f;
            }

            direction.Normalize();
            float horizontal = direction.X >= 0f
                ? Math.Max(PositiveAcceleration.X, MinimumAcceleration)
                : Math.Max(NegativeAcceleration.X, MinimumAcceleration);
            float vertical = direction.Y >= 0f
                ? Math.Max(PositiveAcceleration.Y, MinimumAcceleration)
                : Math.Max(NegativeAcceleration.Y, MinimumAcceleration);
            float inverseMagnitudeSquared =
                direction.X * direction.X / (horizontal * horizontal) +
                direction.Y * direction.Y / (vertical * vertical);
            if (!IsFinite(inverseMagnitudeSquared) ||
                inverseMagnitudeSquared <= 0.00000001f)
            {
                return 0f;
            }
            return 1f / MathF.Sqrt(inverseMagnitudeSquared);
        }

        public Vector2 MaximumCommandOpposingDirection(Vector2 direction)
        {
            if (!IsFinite(direction.X) ||
                !IsFinite(direction.Y) ||
                direction.LengthSquared() <= 0.00000001f)
            {
                return Vector2.Zero;
            }

            direction.Normalize();
            // Minimize direction dot acceleration over the unit command disk.
            // The directional derivative of that objective is the axis gain in
            // the command sign that opposes the queried direction.
            Vector2 gradient = new Vector2(
                direction.X * (direction.X >= 0f
                    ? Math.Max(NegativeAcceleration.X, MinimumAcceleration)
                    : Math.Max(PositiveAcceleration.X, MinimumAcceleration)),
                direction.Y * (direction.Y >= 0f
                    ? Math.Max(NegativeAcceleration.Y, MinimumAcceleration)
                    : Math.Max(PositiveAcceleration.Y, MinimumAcceleration)));
            if (gradient.LengthSquared() <= 0.00000001f)
            {
                return Vector2.Zero;
            }

            return -Vector2.Normalize(gradient);
        }

        public Vector2 EmergencyBrakeCommand(HelmMPCState state)
        {
            Vector2 disturbance = KnownDisturbance(
                state.Position,
                state.Velocity,
                0.05f);
            if (state.Velocity.LengthSquared() <= 0.00000001f)
            {
                return UnitCommandForAcceleration(-disturbance);
            }

            return MaximumCommandOpposingDirection(
                state.Velocity);
        }

        public HelmMPCState Step(HelmMPCState state, Vector2 unitCommand, float deltaTime)
        {
            Vector2 target = TargetActuatorAcceleration(unitCommand);
            state.ActuatorAcceleration.X = Approach(
                state.ActuatorAcceleration.X,
                target.X,
                TimeConstant(target.X, state.ActuatorAcceleration.X, PositiveTimeConstant.X, NegativeTimeConstant.X),
                deltaTime);
            state.ActuatorAcceleration.Y = Approach(
                state.ActuatorAcceleration.Y,
                target.Y,
                TimeConstant(target.Y, state.ActuatorAcceleration.Y, PositiveTimeConstant.Y, NegativeTimeConstant.Y),
                deltaTime);

            state.Velocity +=
                (state.ActuatorAcceleration + KnownDisturbance(state.Position, state.Velocity, deltaTime)) *
                deltaTime;
            state.Position += state.Velocity * deltaTime;
            return state;
        }

        private static float MapAxis(float command, float positive, float negative)
        {
            command = MathHelper.Clamp(command, -1f, 1f);
            return command >= 0f
                ? command * Math.Max(positive, MinimumAcceleration)
                : command * Math.Max(negative, MinimumAcceleration);
        }

        private static float InverseMapAxis(float acceleration, float positive, float negative)
        {
            float magnitude = acceleration >= 0f
                ? Math.Max(positive, MinimumAcceleration)
                : Math.Max(negative, MinimumAcceleration);
            return MathHelper.Clamp(acceleration / magnitude, -1f, 1f);
        }

        private static float TimeConstant(
            float target,
            float current,
            float positive,
            float negative)
        {
            int direction = Math.Abs(target) > 0.000001f
                ? Math.Sign(target)
                : Math.Abs(current) > 0.000001f
                    ? Math.Sign(current)
                    : 1;
            float value = direction >= 0 ? positive : negative;
            return IsFinite(value) && value > 0f
                ? Math.Max(value, MinimumTimeConstant)
                : MinimumTimeConstant;
        }

        private static float Approach(float current, float target, float timeConstant, float deltaTime)
        {
            float amount = 1f - (float)Math.Exp(
                -Math.Max(0f, deltaTime) / Math.Max(timeConstant, MinimumTimeConstant));
            return MathHelper.Lerp(current, target, MathHelper.Clamp(amount, 0f, 1f));
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// Warm-started cross-entropy shooting NMPC. It evaluates ordered moving
    /// waypoint gates, actuator lag, drag, buoyancy, spatial currents, and
    /// configuration-space obstacle constraints, then returns only the first
    /// command of the best sequence.
    /// </summary>
    internal sealed class HelmWaypointMPCController
    {
        private const int ControlKnots = 24;
        private const float KnotDuration = 0.25f;
        private const int IntegrationSubsteps = 2;
        private const int MaximumSamples = 256;
        private const int MaximumIterations = 8;
        private const int MaximumTargets = 12;
        private const float EliteFraction = 0.125f;
        private const float DistributionLearningRate = 0.70f;
        private const float InitialStandardDeviation = 0.80f;
        private const float MinimumStandardDeviation = 0.04f;

        private const double RemainingWaypointPenalty = 1.0e13;
        private const double RouteDistanceWeight = 1.0e7;
        private const double ClosestApproachWeight = 2.0e7;
        private const double MovingAwayWeight = 1.0e6;
        // Far helm waypoints can lie hundreds of simulation units beyond the
        // six-second shooting horizon. Penalize lateral velocity relative to the
        // active line of sight strongly enough that "making progress sideways"
        // cannot tie a geometrically straight intercept. Obstacle cost remains
        // substantially stronger and can still force a necessary avoidance turn.
        private const double LineOfSightCrossTrackVelocityWeight = 4.0e8;
        // Shared heuristic mechanics operate in PHYSICAL acceleration space.
        // The velocity term is intentionally modest: it damps existing velocity
        // error without turning a distant zero-velocity waypoint into a brake
        // command. The correction cap is expressed as a fraction of the maximum
        // acceleration available along the requested bearing.
        private const float GlobalHeuristicVelocityDamping = 0.20f;
        private const float GlobalHeuristicMaximumVelocityCorrectionFactor = 0.55f;
        // Helm LOS targets receive an additional cross-track cancellation term.
        // This policy remains opt-in; only the actuator-aware inversion is global.
        private const float LineOfSightHeuristicLateralDamping = 0.55f;
        private const float LineOfSightHeuristicMaximumLateralCorrectionFactor = 1.00f;
        // Default terrain route-corridor tracking is deliberately lightweight and
        // softer than hard obstacle avoidance. Helm Transit may override these
        // per target with still softer weights while preserving the same arithmetic.
        private const double RouteCorridorCrossTrackPositionWeight = 4.0e6;
        private const double RouteCorridorCrossTrackVelocityWeight = 3.0e7;
        private const double FinishTimeWeight = 1.0e8;
        private const double VelocityConstraintWeight = 1.0e9;
        private const double TerminalActuatorWeight = 1.0e8;
        private const double ObstacleClearanceWeight = 2.5e9;
        private const double TargetVelocityTrackingWeight = 1.5e8;
        private const double ControlChangeWeight = 1.0e-2;
        private const double InvalidStatePenalty = 1.0e18;

        private sealed class Candidate
        {
            public readonly Vector2[] Controls = new Vector2[ControlKnots];
            public double Cost;
        }

        private sealed class CandidateComparer : IComparer<Candidate>
        {
            public static readonly CandidateComparer Instance = new CandidateComparer();

            public int Compare(Candidate left, Candidate right)
            {
                if (ReferenceEquals(left, right)) { return 0; }
                if (left == null) { return 1; }
                if (right == null) { return -1; }
                return left.Cost.CompareTo(right.Cost);
            }
        }

        private readonly Random random = new Random(1337);
        private readonly Vector2[] mean = new Vector2[ControlKnots];
        private readonly Vector2[] standardDeviation = new Vector2[ControlKnots];
        private readonly Vector2[] bestPlan = new Vector2[ControlKnots];
        private readonly Vector2[] routeSeed = new Vector2[ControlKnots];
        private readonly float[] routeSeedCumulative = new float[MaximumTargets];
        private readonly Candidate[] candidates = CreateCandidates();

        private bool hasWarmStart;
        private int routeSignature = int.MinValue;
        private float replanTimer;
        private Vector2 lastNominalUnitCommand;
        private double lastBestCost = double.PositiveInfinity;

        // High-rate diagnostics expose the optimizer's internal starting points
        // without changing control authority. These values are snapshots from the
        // most recent actual CEM replan; hold ticks intentionally retain them.
        public Vector2 LastHeuristicUnitCommand { get; private set; }
        public Vector2 LastEquilibriumUnitCommand { get; private set; }
        public Vector2 LastRouteSeedUnitCommand { get; private set; }
        public double LastBestCost => lastBestCost;
        /// <summary>
        /// True when every sampled CEM trajectory hit the hard invalid-state penalty
        /// and the controller returned the deterministic emergency-brake command
        /// instead of an arbitrary colliding candidate.
        /// </summary>
        public bool LastUsedInfeasibleFallback { get; private set; }

        public string Status { get; private set; } = "idle";

        public Vector2 Update(
            float deltaTime,
            HelmMPCState measuredState,
            IReadOnlyList<HelmMPCTarget> targets,
            HelmMPCVehicleModel model,
            Vector2 lastAppliedUnitCommand,
            int targetSignature,
            float requestedReplanInterval,
            int requestedSamples,
            int requestedIterations)
        {
            if (targets == null || targets.Count == 0 || model == null)
            {
                Reset();
                return Vector2.Zero;
            }

            if (targetSignature != routeSignature)
            {
                ResetWarmStart();
                routeSignature = targetSignature;
            }

            float replanInterval = IsFinite(requestedReplanInterval)
                ? MathHelper.Clamp(requestedReplanInterval, 0.05f, 1f)
                : 0.20f;
            replanTimer -= Math.Max(0f, deltaTime);
            if (replanTimer > 0f && hasWarmStart)
            {
                Status =
                    $"hold targets={Math.Min(targets.Count, MaximumTargets)} " +
                    $"u=({lastNominalUnitCommand.X * 100f:0.0}," +
                    $"{lastNominalUnitCommand.Y * 100f:0.0})";
                return lastNominalUnitCommand;
            }
            replanTimer = replanInterval;

            PrepareWarmStart(measuredState, targets, model, replanInterval);
            int sampleCount = Math.Clamp(requestedSamples, 32, MaximumSamples);
            int iterationCount = Math.Clamp(requestedIterations, 1, MaximumIterations);
            Vector2 command = Solve(
                measuredState,
                targets,
                model,
                ClampLength(lastAppliedUnitCommand, 1f),
                sampleCount,
                iterationCount);
            lastNominalUnitCommand = ClampLength(command, 1f);
            Status =
                $"targets={targets.Count} cost={lastBestCost:0.###e+0} " +
                $"obstacles={(model.ObstacleField?.ObstacleCount ?? 0)} " +
                $"fallback={(LastUsedInfeasibleFallback ? "infeasible-brake" : "none")} " +
                $"u=({lastNominalUnitCommand.X * 100f:0.0},{lastNominalUnitCommand.Y * 100f:0.0})";
            return lastNominalUnitCommand;
        }

        public void Reset()
        {
            ResetWarmStart();
            routeSignature = int.MinValue;
            LastUsedInfeasibleFallback = false;
            Status = "reset";
        }

        /// <summary>
        /// Returns the command stored in the winning six-second plan at the
        /// requested elapsed time. Diagnostic-only: it never advances controller
        /// state or changes the warm start.
        /// </summary>
        public Vector2 BestPlanCommandAt(float elapsedSeconds)
        {
            if (!hasWarmStart) { return Vector2.Zero; }
            float horizon = ControlKnots * KnotDuration;
            float elapsed = IsFinite(elapsedSeconds)
                ? MathHelper.Clamp(elapsedSeconds, 0f, Math.Max(0f, horizon - 0.0001f))
                : 0f;
            int knot = Math.Clamp((int)(elapsed / KnotDuration), 0, ControlKnots - 1);
            return bestPlan[knot];
        }

        /// <summary>
        /// Replays the winning plan through the same vehicle model used by CEM and
        /// returns a predicted state at the requested time. Diagnostic-only.
        /// </summary>
        public HelmMPCState PredictBestPlanState(
            HelmMPCState initialState,
            HelmMPCVehicleModel model,
            float elapsedSeconds)
        {
            if (!hasWarmStart || model == null ||
                !IsFinite(elapsedSeconds) || elapsedSeconds <= 0f)
            {
                return initialState;
            }

            float horizon = ControlKnots * KnotDuration;
            float targetElapsed = MathHelper.Clamp(elapsedSeconds, 0f, horizon);
            float elapsed = 0f;
            float integrationStep = KnotDuration / IntegrationSubsteps;
            HelmMPCState state = initialState;
            while (elapsed + 0.000001f < targetElapsed)
            {
                int knot = Math.Clamp((int)(elapsed / KnotDuration), 0, ControlKnots - 1);
                float knotBoundary = Math.Min(targetElapsed, (knot + 1) * KnotDuration);
                float step = Math.Min(integrationStep, knotBoundary - elapsed);
                if (step <= 0.000001f)
                {
                    elapsed = knotBoundary;
                    continue;
                }
                state = model.Step(state, bestPlan[knot], step);
                elapsed += step;
            }
            return state;
        }

        private static Candidate[] CreateCandidates()
        {
            Candidate[] result = new Candidate[MaximumSamples];
            for (int i = 0; i < result.Length; i++) { result[i] = new Candidate(); }
            return result;
        }

        private void ResetWarmStart()
        {
            Array.Clear(mean, 0, mean.Length);
            Array.Clear(bestPlan, 0, bestPlan.Length);
            Array.Clear(routeSeed, 0, routeSeed.Length);
            for (int i = 0; i < standardDeviation.Length; i++)
            {
                standardDeviation[i] = new Vector2(InitialStandardDeviation, InitialStandardDeviation);
            }
            hasWarmStart = false;
            replanTimer = 0f;
            lastNominalUnitCommand = Vector2.Zero;
            lastBestCost = double.PositiveInfinity;
            LastHeuristicUnitCommand = Vector2.Zero;
            LastEquilibriumUnitCommand = Vector2.Zero;
            LastRouteSeedUnitCommand = Vector2.Zero;
        }

        private void PrepareWarmStart(
            HelmMPCState state,
            IReadOnlyList<HelmMPCTarget> targets,
            HelmMPCVehicleModel model,
            float replanInterval)
        {
            Vector2 heuristic = BuildHeuristicCommand(state, targets[0], model);
            LastHeuristicUnitCommand = heuristic;
            if (!hasWarmStart)
            {
                for (int i = 0; i < ControlKnots; i++)
                {
                    mean[i] = heuristic;
                    standardDeviation[i] = new Vector2(
                        InitialStandardDeviation,
                        InitialStandardDeviation);
                }
                hasWarmStart = true;
                return;
            }

            int shift = Math.Clamp(
                (int)Math.Round(replanInterval / KnotDuration),
                1,
                ControlKnots - 1);
            for (int i = 0; i < ControlKnots - shift; i++)
            {
                mean[i] = bestPlan[i + shift];
                standardDeviation[i] = standardDeviation[i + shift];
            }
            Vector2 tailDeviation = new Vector2(
                Math.Max(MinimumStandardDeviation, InitialStandardDeviation * 0.35f),
                Math.Max(MinimumStandardDeviation, InitialStandardDeviation * 0.35f));
            for (int i = ControlKnots - shift; i < ControlKnots; i++)
            {
                mean[i] = bestPlan[ControlKnots - 1];
                standardDeviation[i] = tailDeviation;
            }

            int seedKnots = Math.Min(4, ControlKnots);
            for (int i = 0; i < seedKnots; i++)
            {
                mean[i] = ClampLength(Vector2.Lerp(mean[i], heuristic, 0.30f), 1f);
            }
        }

        private Vector2 Solve(
            HelmMPCState initialState,
            IReadOnlyList<HelmMPCTarget> targets,
            HelmMPCVehicleModel model,
            Vector2 lastAppliedUnitCommand,
            int sampleCount,
            int iterationCount)
        {
            int eliteCount = Math.Max(2, (int)Math.Ceiling(sampleCount * EliteFraction));
            double globalBestCost = double.PositiveInfinity;
            LastUsedInfeasibleFallback = false;
            Vector2 heuristic = BuildHeuristicCommand(initialState, targets[0], model);
            Vector2 equilibrium = BuildEquilibriumCommand(initialState, model);
            LastHeuristicUnitCommand = heuristic;
            LastEquilibriumUnitCommand = equilibrium;
            BuildRouteSeed(initialState, targets, heuristic, equilibrium);
            LastRouteSeedUnitCommand = routeSeed[0];

            for (int iteration = 0; iteration < iterationCount; iteration++)
            {
                for (int sample = 0; sample < sampleCount; sample++)
                {
                    Vector2[] controls = candidates[sample].Controls;
                    if (sample == 0)
                    {
                        Array.Copy(mean, controls, ControlKnots);
                    }
                    else if (sample == 1)
                    {
                        for (int knot = 0; knot < ControlKnots; knot++) { controls[knot] = heuristic; }
                    }
                    else if (sample == 2)
                    {
                        for (int knot = 0; knot < ControlKnots; knot++) { controls[knot] = equilibrium; }
                    }
                    else if (sample == 3)
                    {
                        Array.Copy(routeSeed, controls, ControlKnots);
                    }
                    else
                    {
                        for (int knot = 0; knot < ControlKnots; knot++)
                        {
                            Vector2 sampled = new Vector2(
                                mean[knot].X + standardDeviation[knot].X * NextGaussian(),
                                mean[knot].Y + standardDeviation[knot].Y * NextGaussian());
                            sampled.X = MathHelper.Clamp(sampled.X, -1f, 1f);
                            sampled.Y = MathHelper.Clamp(sampled.Y, -1f, 1f);
                            controls[knot] = ClampLength(sampled, 1f);
                        }
                    }

                    double cost = Evaluate(
                        initialState,
                        controls,
                        targets,
                        model,
                        lastAppliedUnitCommand);
                    candidates[sample].Cost = cost;
                    if (cost < globalBestCost)
                    {
                        globalBestCost = cost;
                        Array.Copy(controls, bestPlan, ControlKnots);
                    }
                }

                Array.Sort(candidates, 0, sampleCount, CandidateComparer.Instance);
                UpdateDistribution(eliteCount);
            }

            // A saturated invalid-state cost means every sampled trajectory crossed
            // a hard obstacle (or became non-finite). Returning whichever colliding
            // sample happened to win the tie is unsafe and was observed to keep the
            // submarine driving into the seabed. Fall back to the vehicle model's
            // deterministic maximum-authority brake until the next CEM replan.
            if (double.IsNaN(globalBestCost) ||
                double.IsInfinity(globalBestCost) ||
                globalBestCost >= InvalidStatePenalty * 0.999)
            {
                Vector2 emergencyBrake = model.EmergencyBrakeCommand(initialState);
                emergencyBrake = ClampLength(emergencyBrake, 1f);
                for (int knot = 0; knot < ControlKnots; knot++)
                {
                    bestPlan[knot] = emergencyBrake;
                    mean[knot] = emergencyBrake;
                }
                LastUsedInfeasibleFallback = true;
                lastBestCost = InvalidStatePenalty;
                return emergencyBrake;
            }

            lastBestCost = globalBestCost;
            Array.Copy(bestPlan, mean, ControlKnots);
            return bestPlan[0];
        }

        private void BuildRouteSeed(
            HelmMPCState initialState,
            IReadOnlyList<HelmMPCTarget> targets,
            Vector2 firstTargetHeuristic,
            Vector2 equilibrium)
        {
            int targetCount = Math.Min(targets.Count, MaximumTargets);
            float totalDistance = 0f;
            Vector2 previous = initialState.Position;
            for (int i = 0; i < targetCount; i++)
            {
                totalDistance += Vector2.Distance(previous, targets[i].Position);
                routeSeedCumulative[i] = totalDistance;
                previous = targets[i].Position;
            }

            if (targetCount == 0 || totalDistance <= 0.000001f)
            {
                for (int i = 0; i < ControlKnots; i++) { routeSeed[i] = equilibrium; }
                return;
            }

            int segmentIndex = 0;
            for (int knot = 0; knot < ControlKnots; knot++)
            {
                float elapsed = (knot + 0.5f) * KnotDuration;
                float routeDistance = totalDistance * (knot + 0.5f) / ControlKnots;
                while (segmentIndex + 1 < targetCount &&
                       routeDistance > routeSeedCumulative[segmentIndex])
                {
                    segmentIndex++;
                }

                Vector2 segmentStart = segmentIndex == 0
                    ? initialState.Position
                    : targets[segmentIndex - 1].PositionAt(elapsed);
                Vector2 segmentEnd = targets[segmentIndex].PositionAt(elapsed);
                Vector2 fallback = segmentIndex == 0
                    ? targets[0].Position - initialState.Position
                    : targets[segmentIndex].Position - targets[segmentIndex - 1].Position;
                Vector2 direction = NormalizeOrFallback(segmentEnd - segmentStart, fallback);
                Vector2 command = ClampLength(direction + equilibrium * 0.35f, 1f);
                if (segmentIndex == 0 && knot < 4)
                {
                    command = ClampLength(
                        Vector2.Lerp(command, firstTargetHeuristic, 1f - knot / 4f),
                        1f);
                }
                routeSeed[knot] = command;
            }
        }

        private void UpdateDistribution(int eliteCount)
        {
            for (int knot = 0; knot < ControlKnots; knot++)
            {
                Vector2 eliteMean = Vector2.Zero;
                for (int elite = 0; elite < eliteCount; elite++)
                {
                    eliteMean += candidates[elite].Controls[knot];
                }
                eliteMean /= eliteCount;

                Vector2 variance = Vector2.Zero;
                for (int elite = 0; elite < eliteCount; elite++)
                {
                    Vector2 difference = candidates[elite].Controls[knot] - eliteMean;
                    variance.X += difference.X * difference.X;
                    variance.Y += difference.Y * difference.Y;
                }
                variance /= eliteCount;
                Vector2 eliteStd = new Vector2(
                    (float)Math.Sqrt(Math.Max(0f, variance.X)),
                    (float)Math.Sqrt(Math.Max(0f, variance.Y)));

                mean[knot] = ClampLength(
                    Vector2.Lerp(mean[knot], eliteMean, DistributionLearningRate),
                    1f);
                standardDeviation[knot] = Vector2.Lerp(
                    standardDeviation[knot],
                    eliteStd,
                    DistributionLearningRate);
                standardDeviation[knot].X = Math.Max(
                    standardDeviation[knot].X,
                    MinimumStandardDeviation);
                standardDeviation[knot].Y = Math.Max(
                    standardDeviation[knot].Y,
                    MinimumStandardDeviation);
            }
        }

        private double Evaluate(
            HelmMPCState initialState,
            IReadOnlyList<Vector2> controls,
            IReadOnlyList<HelmMPCTarget> targets,
            HelmMPCVehicleModel model,
            Vector2 lastAppliedUnitCommand)
        {
            HelmMPCState state = initialState;
            int targetIndex = 0;
            float elapsed = 0f;
            float integrationStep = KnotDuration / IntegrationSubsteps;
            float closestToActive = Vector2.Distance(
                state.Position,
                targets[0].PositionAt(0f));
            double controlChangeCost = 0.0;
            double constraintCost = 0.0;
            double lineOfSightVelocityCost = 0.0;
            double routeCorridorCost = 0.0;
            double targetVelocityCost = 0.0;
            double obstacleCost = 0.0;
            Vector2 previousControl = lastAppliedUnitCommand;

            for (int knot = 0; knot < controls.Count; knot++)
            {
                Vector2 control = controls[knot];
                Vector2 controlDifference = control - previousControl;
                controlChangeCost += controlDifference.LengthSquared();
                previousControl = control;

                for (int substep = 0; substep < IntegrationSubsteps; substep++)
                {
                    HelmMPCState stepStart = state;
                    float stepStartTime = elapsed;
                    HelmMPCState nextState = model.Step(state, control, integrationStep);
                    elapsed += integrationStep;
                    if (!IsFinite(nextState.Position) ||
                        !IsFinite(nextState.Velocity) ||
                        !IsFinite(nextState.ActuatorAcceleration))
                    {
                        return InvalidStatePenalty;
                    }

                    if (model.ObstacleField != null &&
                        model.ObstacleField.ObstacleCount > 0)
                    {
                        HelmMPCObstacleSample obstacleSample =
                            model.ObstacleField.SampleSegment(
                                stepStart.Position,
                                nextState.Position,
                                stepStartTime,
                                elapsed,
                                model.AllowObstacleStartExit);
                        if (obstacleSample.Collision)
                        {
                            return InvalidStatePenalty;
                        }

                        float softClearance = model.ObstacleField.SoftClearance;
                        if (softClearance > 0.000001f &&
                            obstacleSample.Clearance < softClearance)
                        {
                            float proximity = MathHelper.Clamp(
                                (softClearance - obstacleSample.Clearance) /
                                softClearance,
                                0f,
                                1f);
                            obstacleCost +=
                                proximity * proximity *
                                ObstacleClearanceWeight *
                                integrationStep;
                        }
                    }

                    if (targetIndex < targets.Count &&
                        targets[targetIndex].AlignVelocityToLineOfSight)
                    {
                        HelmMPCTarget courseTarget = targets[targetIndex];
                        Vector2 toTarget =
                            courseTarget.PositionAt(elapsed) - nextState.Position;
                        float targetDistance = toTarget.Length();
                        if (targetDistance > 0.000001f)
                        {
                            Vector2 lineOfSight = toTarget / targetDistance;
                            Vector2 relativeVelocity =
                                nextState.Velocity - courseTarget.Velocity;
                            float alongTrackVelocity =
                                Vector2.Dot(relativeVelocity, lineOfSight);
                            Vector2 crossTrackVelocity =
                                relativeVelocity - lineOfSight * alongTrackVelocity;

                            // Fade only inside the immediate gate so terminal/braking
                            // behavior can dominate after the course is already made.
                            // Outside four tolerances the full alignment cost applies.
                            float alignmentScale = MathHelper.Clamp(
                                (targetDistance - courseTarget.Tolerance) /
                                Math.Max(courseTarget.Tolerance * 3f, 0.000001f),
                                0f,
                                1f);
                            lineOfSightVelocityCost +=
                                crossTrackVelocity.LengthSquared() *
                                LineOfSightCrossTrackVelocityWeight *
                                alignmentScale * integrationStep;
                        }
                    }

                    if (targetIndex < targets.Count &&
                        targets[targetIndex].TrackRouteCorridor)
                    {
                        HelmMPCTarget corridorTarget = targets[targetIndex];
                        Vector2 tangent = corridorTarget.RouteCorridorTangent;
                        Vector2 offset = nextState.Position - corridorTarget.RouteCorridorStart;
                        float crossTrackPosition =
                            tangent.X * offset.Y - tangent.Y * offset.X;
                        Vector2 corridorRelativeVelocity =
                            nextState.Velocity - corridorTarget.Velocity;
                        float crossTrackVelocity =
                            tangent.X * corridorRelativeVelocity.Y -
                            tangent.Y * corridorRelativeVelocity.X;
                        double corridorPositionWeight =
                            corridorTarget.RouteCorridorCrossTrackPositionWeight >= 0d
                                ? corridorTarget.RouteCorridorCrossTrackPositionWeight
                                : RouteCorridorCrossTrackPositionWeight;
                        double corridorVelocityWeight =
                            corridorTarget.RouteCorridorCrossTrackVelocityWeight >= 0d
                                ? corridorTarget.RouteCorridorCrossTrackVelocityWeight
                                : RouteCorridorCrossTrackVelocityWeight;
                        routeCorridorCost +=
                            crossTrackPosition * crossTrackPosition *
                            corridorPositionWeight * integrationStep;
                        routeCorridorCost +=
                            crossTrackVelocity * crossTrackVelocity *
                            corridorVelocityWeight * integrationStep;
                    }

                    if (targetIndex < targets.Count &&
                        targets[targetIndex].TrackTargetVelocity)
                    {
                        HelmMPCTarget velocityTarget = targets[targetIndex];
                        Vector2 velocityError =
                            nextState.Velocity - velocityTarget.VelocityTrackingReference;
                        double velocityWeight =
                            velocityTarget.TargetVelocityTrackingWeight >= 0d
                                ? velocityTarget.TargetVelocityTrackingWeight
                                : TargetVelocityTrackingWeight;
                        targetVelocityCost +=
                            velocityError.LengthSquared() *
                            velocityWeight * integrationStep;
                    }

                    Vector2 localStartPosition = stepStart.Position;
                    float localStartTime = stepStartTime;
                    while (targetIndex < targets.Count)
                    {
                        HelmMPCTarget target = targets[targetIndex];
                        Vector2 relativeStart =
                            localStartPosition - target.PositionAt(localStartTime);
                        Vector2 relativeEnd =
                            nextState.Position - target.PositionAt(elapsed);
                        float distanceSquared = DistancePointToSegmentSquared(
                            Vector2.Zero,
                            relativeStart,
                            relativeEnd,
                            out float fraction);
                        closestToActive = Math.Min(
                            closestToActive,
                            (float)Math.Sqrt(Math.Max(0f, distanceSquared)));
                        if (distanceSquared > target.Tolerance * target.Tolerance)
                        {
                            break;
                        }

                        float crossingTime = MathHelper.Lerp(localStartTime, elapsed, fraction);
                        float velocityFraction = MathHelper.Clamp(
                            (crossingTime - stepStartTime) /
                            Math.Max(integrationStep, 0.000001f),
                            0f,
                            1f);
                        Vector2 crossingVelocity = Vector2.Lerp(
                            stepStart.Velocity,
                            nextState.Velocity,
                            velocityFraction);
                        bool speedConstraintViolated = false;
                        Vector2 crossingRelativeVelocity =
                            crossingVelocity - target.Velocity;
                        if (target.MaximumRelativeSpeed >= 0f)
                        {
                            float speedExcess = Math.Max(
                                crossingRelativeVelocity.Length() -
                                target.MaximumRelativeSpeed,
                                0f);
                            constraintCost +=
                                speedExcess * speedExcess * VelocityConstraintWeight;
                            speedConstraintViolated |= speedExcess > 0f;
                        }
                        if (target.LimitSpeedAlongDirection)
                        {
                            // One-sided directional cap: only momentum continuing
                            // along the old incoming course is restricted. Motion
                            // opposite that direction (braking) or sideways into the
                            // new route remains available to the optimizer.
                            float forwardSpeed = Vector2.Dot(
                                crossingRelativeVelocity,
                                target.SpeedLimitDirection);
                            float directionalExcess = Math.Max(
                                forwardSpeed - target.MaximumSpeedAlongDirection,
                                0f);
                            constraintCost +=
                                directionalExcess * directionalExcess *
                                VelocityConstraintWeight;
                            speedConstraintViolated |= directionalExcess > 0f;
                        }
                        if (speedConstraintViolated)
                        {
                            // A high-speed geometric pass does not complete a
                            // speed-constrained gate; it must be recrossed safely.
                            break;
                        }

                        Vector2 crossingPosition = Vector2.Lerp(
                            localStartPosition,
                            nextState.Position,
                            fraction);
                        targetIndex++;
                        if (targetIndex >= targets.Count)
                        {
                            double terminalCost =
                                crossingTime * FinishTimeWeight +
                                constraintCost +
                                lineOfSightVelocityCost +
                                routeCorridorCost +
                                targetVelocityCost +
                                obstacleCost +
                                controlChangeCost * ControlChangeWeight;
                            HelmMPCTarget finalTarget = targets[targets.Count - 1];
                            if (finalTarget.Terminal &&
                                finalTarget.MaximumRelativeSpeed >= 0f &&
                                finalTarget.MaximumRelativeSpeed <= 0.20f)
                            {
                                Vector2 finalPosition = finalTarget.PositionAt(crossingTime);
                                Vector2 desiredActuator = -model.KnownDisturbance(
                                    finalPosition,
                                    finalTarget.Velocity,
                                    integrationStep);
                                terminalCost +=
                                    (nextState.ActuatorAcceleration - desiredActuator)
                                    .LengthSquared() * TerminalActuatorWeight;
                            }
                            return terminalCost;
                        }

                        localStartPosition = crossingPosition;
                        localStartTime = crossingTime;
                        closestToActive = Vector2.Distance(
                            crossingPosition,
                            targets[targetIndex].PositionAt(crossingTime));
                    }

                    state = nextState;
                }
            }

            int remainingTargets = targets.Count - targetIndex;
            double remainingDistance = RemainingRouteLength(
                state.Position,
                elapsed,
                targetIndex,
                targets);
            double movingAwayPenalty = 0.0;
            if (targetIndex < targets.Count)
            {
                HelmMPCTarget target = targets[targetIndex];
                Vector2 toTarget = target.PositionAt(elapsed) - state.Position;
                if (toTarget.LengthSquared() > 0.00000001f)
                {
                    Vector2 relativeVelocity = state.Velocity - target.Velocity;
                    float closingSpeed = Vector2.Dot(relativeVelocity, Vector2.Normalize(toTarget));
                    if (closingSpeed < 0f) { movingAwayPenalty = -closingSpeed; }
                }
            }

            return remainingTargets * RemainingWaypointPenalty +
                   remainingDistance * RouteDistanceWeight +
                   closestToActive * ClosestApproachWeight +
                   movingAwayPenalty * MovingAwayWeight +
                   constraintCost +
                   lineOfSightVelocityCost +
                   routeCorridorCost +
                   targetVelocityCost +
                   obstacleCost +
                   controlChangeCost * ControlChangeWeight;
        }

        private static Vector2 BuildHeuristicCommand(
            HelmMPCState state,
            HelmMPCTarget target,
            HelmMPCVehicleModel model)
        {
            Vector2 displacement = target.Position - state.Position;
            if (displacement.LengthSquared() <= 0.00000001f)
            {
                return BuildEquilibriumCommand(state, model);
            }

            Vector2 direction = Vector2.Normalize(displacement);
            float distance = displacement.Length();

            // v192: ALL MPC heuristic seeds are formulated in physical acceleration
            // space first, then inverted through the learned anisotropic actuator
            // model. This replaces the old global assumption that an X/Y joystick
            // vector was itself an X/Y acceleration vector. In particular, a strong
            // ballast axis now receives less command than a weaker engine axis when
            // both are asked to produce one diagonal physical acceleration.
            float alongBearingAcceleration =
                model.MaximumAccelerationMagnitudeAlongDirection(direction);
            if (!IsFinite(alongBearingAcceleration) ||
                alongBearingAcceleration <= 0.00000001f)
            {
                return BuildEquilibriumCommand(state, model);
            }

            Vector2 desiredNetAcceleration =
                direction * alongBearingAcceleration;
            Vector2 relativeVelocity = state.Velocity -
                (target.TrackTargetVelocity
                    ? target.VelocityTrackingReference
                    : target.Velocity);

            // Preserve the useful part of the old global velocity-error heuristic,
            // but express it as acceleration and bound it relative to real actuator
            // capability. This damps drift/overspeed without letting a distant
            // nominally stationary waypoint cancel the forward acceleration seed.
            Vector2 globalVelocityCorrection = ClampLength(
                -relativeVelocity * GlobalHeuristicVelocityDamping,
                alongBearingAcceleration *
                    GlobalHeuristicMaximumVelocityCorrectionFactor);
            desiredNetAcceleration += globalVelocityCorrection;

            if (target.AlignVelocityToLineOfSight &&
                distance > target.Tolerance * 2f)
            {
                // Helm LOS policy: additionally cancel cross-track velocity so
                // a far single waypoint has a unique straight-line seed. Terrain
                // following does not set AlignVelocityToLineOfSight and therefore
                // keeps its multi-waypoint/tangent policy.
                float alongTrackVelocity = Vector2.Dot(relativeVelocity, direction);
                Vector2 crossTrackVelocity =
                    relativeVelocity - direction * alongTrackVelocity;
                Vector2 lateralCorrection = ClampLength(
                    crossTrackVelocity * LineOfSightHeuristicLateralDamping,
                    alongBearingAcceleration *
                        LineOfSightHeuristicMaximumLateralCorrectionFactor);
                desiredNetAcceleration -= lateralCorrection;
            }

            Vector2 disturbance = model.KnownDisturbance(
                state.Position,
                state.Velocity,
                KnotDuration / IntegrationSubsteps);
            return model.UnitCommandForAcceleration(
                desiredNetAcceleration - disturbance);
        }

        private static Vector2 BuildEquilibriumCommand(
            HelmMPCState state,
            HelmMPCVehicleModel model)
        {
            Vector2 disturbance = model.KnownDisturbance(
                state.Position,
                state.Velocity,
                KnotDuration / IntegrationSubsteps);
            return model.UnitCommandForAcceleration(-disturbance);
        }

        private float NextGaussian()
        {
            double first = Math.Max(1.0 - random.NextDouble(), 0.000000000001);
            double second = 1.0 - random.NextDouble();
            return (float)(Math.Sqrt(-2.0 * Math.Log(first)) *
                           Math.Cos(2.0 * Math.PI * second));
        }

        private static double RemainingRouteLength(
            Vector2 position,
            float elapsed,
            int targetIndex,
            IReadOnlyList<HelmMPCTarget> targets)
        {
            if (targetIndex >= targets.Count) { return 0.0; }
            double length = Vector2.Distance(
                position,
                targets[targetIndex].PositionAt(elapsed));
            for (int i = targetIndex; i + 1 < targets.Count; i++)
            {
                length += Vector2.Distance(
                    targets[i].PositionAt(elapsed),
                    targets[i + 1].PositionAt(elapsed));
            }
            return length;
        }

        internal static float DistancePointToSegmentSquared(
            Vector2 point,
            Vector2 segmentStart,
            Vector2 segmentEnd,
            out float segmentFraction)
        {
            Vector2 segment = segmentEnd - segmentStart;
            float lengthSquared = segment.LengthSquared();
            if (lengthSquared <= 0.00000001f)
            {
                segmentFraction = 0f;
                return Vector2.DistanceSquared(point, segmentStart);
            }
            segmentFraction = MathHelper.Clamp(
                Vector2.Dot(point - segmentStart, segment) / lengthSquared,
                0f,
                1f);
            Vector2 closest = segmentStart + segment * segmentFraction;
            return Vector2.DistanceSquared(point, closest);
        }

        internal static Vector2 ClampLength(Vector2 value, float maximumLength)
        {
            if (maximumLength <= 0f) { return Vector2.Zero; }
            float lengthSquared = value.LengthSquared();
            if (lengthSquared <= maximumLength * maximumLength) { return value; }
            float length = (float)Math.Sqrt(lengthSquared);
            return length <= 0.00000001f
                ? Vector2.Zero
                : value * (maximumLength / length);
        }

        private static Vector2 NormalizeOrFallback(Vector2 value, Vector2 fallback)
        {
            if (value.LengthSquared() > 0.00000001f) { return Vector2.Normalize(value); }
            if (fallback.LengthSquared() > 0.00000001f) { return Vector2.Normalize(fallback); }
            return Vector2.UnitX;
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(Vector2 value) =>
            IsFinite(value.X) && IsFinite(value.Y);
    }


    internal readonly struct HelmMPCObstacleSample
    {
        public HelmMPCObstacleSample(
            bool collision,
            float clearance,
            string tag)
        {
            Collision = collision;
            Clearance = clearance;
            Tag = tag ?? "obstacle";
        }

        public bool Collision { get; }
        public float Clearance { get; }
        public string Tag { get; }
    }

    /// <summary>
    /// Immutable-for-the-solve configuration-space obstacle snapshot.
    ///
    /// Static terrain segments and obstacle AABBs are inflated by the controlled
    /// submarine's complete axis-aligned navigation envelope. Candidate rollouts
    /// therefore test the root trajectory against configuration-space polygons
    /// instead of sampling a handful of hull points.
    ///
    /// Moving AABBs are handled in relative coordinates using their measured
    /// constant velocity. A spatial hash keeps the per-substep query cost bounded.
    /// </summary>
    internal sealed class HelmMPCObstacleField
    {
        private const float GeometryEpsilon = 0.00001f;

        private readonly struct Bounds
        {
            public Bounds(Vector2 minimum, Vector2 maximum)
            {
                Minimum = minimum;
                Maximum = maximum;
            }

            public Vector2 Minimum { get; }
            public Vector2 Maximum { get; }

            public Bounds Expanded(float amount)
            {
                Vector2 expansion = new Vector2(Math.Max(0f, amount));
                return new Bounds(Minimum - expansion, Maximum + expansion);
            }

            public bool Intersects(Bounds other) =>
                Minimum.X <= other.Maximum.X &&
                Maximum.X >= other.Minimum.X &&
                Minimum.Y <= other.Maximum.Y &&
                Maximum.Y >= other.Minimum.Y;
        }

        private sealed class Obstacle
        {
            public Vector2[] Polygon;
            public Vector2 Velocity;
            public Bounds MotionBounds;
            public string Tag;
        }

        private readonly List<Obstacle> obstacles = new List<Obstacle>();
        private readonly Dictionary<long, List<int>> grid =
            new Dictionary<long, List<int>>();

        private Vector2 envelopeMinimum;
        private Vector2 envelopeMaximum;
        private float hardMargin;
        private float cellSize = 8f;
        private float predictionHorizon = 6f;
        private int[] visitMarks = Array.Empty<int>();
        private int queryStamp;
        private float queryTimeOffset;

        public int ObstacleCount => obstacles.Count;
        public int SnapshotVersion { get; private set; }
        public float SoftClearance { get; private set; }

        public void BeginSnapshot(
            Vector2 controlledEnvelopeMinimum,
            Vector2 controlledEnvelopeMaximum,
            float requestedHardMargin,
            float requestedSoftClearance,
            float requestedPredictionHorizon,
            float requestedCellSize)
        {
            obstacles.Clear();
            grid.Clear();
            visitMarks = Array.Empty<int>();
            queryStamp = 0;
            queryTimeOffset = 0f;

            envelopeMinimum = controlledEnvelopeMinimum;
            envelopeMaximum = controlledEnvelopeMaximum;
            hardMargin = Math.Max(0f, requestedHardMargin);
            SoftClearance = Math.Max(0f, requestedSoftClearance);
            predictionHorizon = Math.Max(0f, requestedPredictionHorizon);
            cellSize = Math.Max(0.5f, requestedCellSize);
        }

        public void SetQueryTimeOffset(float elapsedSinceSnapshot)
        {
            queryTimeOffset = IsFinite(elapsedSinceSnapshot)
                ? Math.Max(0f, elapsedSinceSnapshot)
                : 0f;
        }

        /// <summary>
        /// Debug-only snapshot of the already-inflated root configuration-space
        /// polygons. Tactical overlays can therefore show the exact terrain keepout
        /// MPC is using without rebuilding or approximating the geometry. The caller
        /// controls the cap; this method is never used by the solver hot path.
        /// </summary>
        public void CopyDebugPolygons(
            List<Vector2[]> destination,
            int maximumCount)
        {
            if (destination == null) { return; }
            destination.Clear();
            int count = Math.Min(
                obstacles.Count,
                Math.Max(0, maximumCount));
            for (int obstacleIndex = 0; obstacleIndex < count; obstacleIndex++)
            {
                Obstacle obstacle = obstacles[obstacleIndex];
                if (obstacle?.Polygon == null || obstacle.Polygon.Length < 2)
                {
                    continue;
                }
                Vector2 motionOffset = obstacle.Velocity * queryTimeOffset;
                Vector2[] polygon = new Vector2[obstacle.Polygon.Length];
                for (int pointIndex = 0; pointIndex < polygon.Length; pointIndex++)
                {
                    polygon[pointIndex] = obstacle.Polygon[pointIndex] + motionOffset;
                }
                destination.Add(polygon);
            }
        }

        public void AddStaticSegment(
            Vector2 start,
            Vector2 end,
            string tag)
        {
            AddSegment(start, end, Vector2.Zero, extraInflation: 0f, tag);
        }

        public void AddMovingSegment(
            Vector2 start,
            Vector2 end,
            Vector2 velocity,
            float extraInflation,
            string tag)
        {
            AddSegment(start, end, velocity, extraInflation, tag);
        }

        public void AddAabb(
            Vector2 obstacleMinimum,
            Vector2 obstacleMaximum,
            Vector2 velocity,
            float extraInflation,
            string tag)
        {
            if (!IsFinite(obstacleMinimum) ||
                !IsFinite(obstacleMaximum) ||
                obstacleMinimum.X > obstacleMaximum.X ||
                obstacleMinimum.Y > obstacleMaximum.Y)
            {
                return;
            }

            float inflation = hardMargin + Math.Max(0f, extraInflation);
            Vector2 controlledMinimum =
                envelopeMinimum - new Vector2(inflation, inflation);
            Vector2 controlledMaximum =
                envelopeMaximum + new Vector2(inflation, inflation);

            // Root positions for which root + controlledEnvelope overlaps the
            // obstacle AABB. This is the exact Minkowski difference for AABBs.
            Vector2 forbiddenMinimum =
                obstacleMinimum - controlledMaximum;
            Vector2 forbiddenMaximum =
                obstacleMaximum - controlledMinimum;

            AddConvexPolygon(
                new[]
                {
                    new Vector2(forbiddenMinimum.X, forbiddenMinimum.Y),
                    new Vector2(forbiddenMaximum.X, forbiddenMinimum.Y),
                    new Vector2(forbiddenMaximum.X, forbiddenMaximum.Y),
                    new Vector2(forbiddenMinimum.X, forbiddenMaximum.Y)
                },
                velocity,
                tag);
        }

        public void EndSnapshot()
        {
            visitMarks = new int[obstacles.Count];
            for (int index = 0; index < obstacles.Count; index++)
            {
                Obstacle obstacle = obstacles[index];
                Bounds initial = PolygonBounds(obstacle.Polygon);
                Vector2 travel = obstacle.Velocity * predictionHorizon;
                Vector2 movedMinimum = initial.Minimum + travel;
                Vector2 movedMaximum = initial.Maximum + travel;
                obstacle.MotionBounds = new Bounds(
                    Vector2.Min(initial.Minimum, movedMinimum),
                    Vector2.Max(initial.Maximum, movedMaximum))
                    .Expanded(SoftClearance);

                int minimumCellX = Cell(obstacle.MotionBounds.Minimum.X);
                int maximumCellX = Cell(obstacle.MotionBounds.Maximum.X);
                int minimumCellY = Cell(obstacle.MotionBounds.Minimum.Y);
                int maximumCellY = Cell(obstacle.MotionBounds.Maximum.Y);
                for (int x = minimumCellX; x <= maximumCellX; x++)
                {
                    for (int y = minimumCellY; y <= maximumCellY; y++)
                    {
                        long key = CellKey(x, y);
                        if (!grid.TryGetValue(key, out List<int> bucket))
                        {
                            bucket = new List<int>();
                            grid.Add(key, bucket);
                        }
                        bucket.Add(index);
                    }
                }
            }

            SnapshotVersion++;
        }

        public HelmMPCObstacleSample SampleSegment(
            Vector2 rootStart,
            Vector2 rootEnd,
            float startTime,
            float endTime,
            bool allowStartInsideExit = false)
        {
            if (obstacles.Count == 0)
            {
                return new HelmMPCObstacleSample(
                    collision: false,
                    clearance: float.PositiveInfinity,
                    tag: "clear");
            }
            if (!IsFinite(rootStart) ||
                !IsFinite(rootEnd) ||
                !IsFinite(startTime) ||
                !IsFinite(endTime))
            {
                return new HelmMPCObstacleSample(
                    collision: true,
                    clearance: 0f,
                    tag: "invalid-predicted-segment");
            }

            Bounds queryBounds = new Bounds(
                Vector2.Min(rootStart, rootEnd),
                Vector2.Max(rootStart, rootEnd))
                .Expanded(SoftClearance);

            int minimumCellX = Cell(queryBounds.Minimum.X);
            int maximumCellX = Cell(queryBounds.Maximum.X);
            int minimumCellY = Cell(queryBounds.Minimum.Y);
            int maximumCellY = Cell(queryBounds.Maximum.Y);
            int stamp = NextQueryStamp();
            float minimumClearance = float.PositiveInfinity;
            string nearestTag = "clear";

            for (int x = minimumCellX; x <= maximumCellX; x++)
            {
                for (int y = minimumCellY; y <= maximumCellY; y++)
                {
                    if (!grid.TryGetValue(CellKey(x, y), out List<int> bucket))
                    {
                        continue;
                    }

                    for (int bucketIndex = 0;
                         bucketIndex < bucket.Count;
                         bucketIndex++)
                    {
                        int obstacleIndex = bucket[bucketIndex];
                        if (visitMarks[obstacleIndex] == stamp)
                        {
                            continue;
                        }
                        visitMarks[obstacleIndex] = stamp;

                        Obstacle obstacle = obstacles[obstacleIndex];
                        if (!queryBounds.Intersects(obstacle.MotionBounds))
                        {
                            continue;
                        }

                        // In the obstacle's constant-velocity frame its polygon is
                        // stationary and the controlled root follows this segment.
                        Vector2 relativeStart =
                            rootStart -
                            obstacle.Velocity *
                            (queryTimeOffset + startTime);
                        Vector2 relativeEnd =
                            rootEnd -
                            obstacle.Velocity *
                            (queryTimeOffset + endTime);

                        bool startInside = PointInConvexPolygon(
                            relativeStart,
                            obstacle.Polygon);
                        bool endInside = PointInConvexPolygon(
                            relativeEnd,
                            obstacle.Polygon);
                        if (allowStartInsideExit && startInside)
                        {
                            float startDepth =
                                DistancePointToPolygonBoundary(
                                    relativeStart,
                                    obstacle.Polygon);
                            float endDepth = endInside
                                ? DistancePointToPolygonBoundary(
                                    relativeEnd,
                                    obstacle.Polygon)
                                : 0f;
                            if (!endInside ||
                                endDepth + GeometryEpsilon < startDepth)
                            {
                                minimumClearance = Math.Min(
                                    minimumClearance,
                                    0f);
                                nearestTag = obstacle.Tag;
                                continue;
                            }
                        }

                        float clearance = DistanceSegmentToConvexPolygon(
                            relativeStart,
                            relativeEnd,
                            obstacle.Polygon,
                            out bool collision);
                        if (collision)
                        {
                            return new HelmMPCObstacleSample(
                                collision: true,
                                clearance: 0f,
                                tag: obstacle.Tag);
                        }
                        if (clearance < minimumClearance)
                        {
                            minimumClearance = clearance;
                            nearestTag = obstacle.Tag;
                        }
                    }
                }
            }

            return new HelmMPCObstacleSample(
                collision: false,
                clearance: minimumClearance,
                tag: nearestTag);
        }

        private void AddSegment(
            Vector2 start,
            Vector2 end,
            Vector2 velocity,
            float extraInflation,
            string tag)
        {
            if (!IsFinite(start) || !IsFinite(end) || !IsFinite(velocity))
            {
                return;
            }

            float inflation = hardMargin + Math.Max(0f, extraInflation);
            Vector2 controlledMinimum =
                envelopeMinimum - new Vector2(inflation, inflation);
            Vector2 controlledMaximum =
                envelopeMaximum + new Vector2(inflation, inflation);

            // Configuration obstacle = terrain segment (+) negative controlled
            // rectangle. The convex hull of these eight points is the exact
            // swept-root forbidden polygon for an axis-aligned submarine.
            Vector2[] negativeCorners =
            {
                new Vector2(-controlledMaximum.X, -controlledMaximum.Y),
                new Vector2(-controlledMaximum.X, -controlledMinimum.Y),
                new Vector2(-controlledMinimum.X, -controlledMinimum.Y),
                new Vector2(-controlledMinimum.X, -controlledMaximum.Y)
            };
            Vector2[] points = new Vector2[8];
            for (int corner = 0; corner < 4; corner++)
            {
                points[corner] = start + negativeCorners[corner];
                points[corner + 4] = end + negativeCorners[corner];
            }

            AddConvexPolygon(ConvexHull(points), velocity, tag);
        }

        private void AddConvexPolygon(
            Vector2[] polygon,
            Vector2 velocity,
            string tag)
        {
            if (polygon == null || polygon.Length < 3 || !IsFinite(velocity))
            {
                return;
            }
            for (int i = 0; i < polygon.Length; i++)
            {
                if (!IsFinite(polygon[i])) { return; }
            }

            obstacles.Add(new Obstacle
            {
                Polygon = polygon,
                Velocity = velocity,
                Tag = string.IsNullOrWhiteSpace(tag) ? "obstacle" : tag
            });
        }

        private int NextQueryStamp()
        {
            queryStamp++;
            if (queryStamp != int.MaxValue) { return queryStamp; }

            Array.Clear(visitMarks, 0, visitMarks.Length);
            queryStamp = 1;
            return queryStamp;
        }

        private int Cell(float value) =>
            (int)Math.Floor(value / cellSize);

        private static long CellKey(int x, int y) =>
            ((long)x << 32) ^ (uint)y;

        private static Bounds PolygonBounds(IReadOnlyList<Vector2> polygon)
        {
            Vector2 minimum =
                new Vector2(float.PositiveInfinity, float.PositiveInfinity);
            Vector2 maximum =
                new Vector2(float.NegativeInfinity, float.NegativeInfinity);
            for (int i = 0; i < polygon.Count; i++)
            {
                minimum = Vector2.Min(minimum, polygon[i]);
                maximum = Vector2.Max(maximum, polygon[i]);
            }
            return new Bounds(minimum, maximum);
        }

        private static Vector2[] ConvexHull(IReadOnlyList<Vector2> points)
        {
            List<Vector2> sorted = points
                .Distinct()
                .OrderBy(point => point.X)
                .ThenBy(point => point.Y)
                .ToList();
            if (sorted.Count <= 3) { return sorted.ToArray(); }

            List<Vector2> lower = new List<Vector2>();
            foreach (Vector2 point in sorted)
            {
                while (lower.Count >= 2 &&
                       Cross(
                           lower[lower.Count - 1] - lower[lower.Count - 2],
                           point - lower[lower.Count - 1]) <= GeometryEpsilon)
                {
                    lower.RemoveAt(lower.Count - 1);
                }
                lower.Add(point);
            }

            List<Vector2> upper = new List<Vector2>();
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                Vector2 point = sorted[i];
                while (upper.Count >= 2 &&
                       Cross(
                           upper[upper.Count - 1] - upper[upper.Count - 2],
                           point - upper[upper.Count - 1]) <= GeometryEpsilon)
                {
                    upper.RemoveAt(upper.Count - 1);
                }
                upper.Add(point);
            }

            lower.RemoveAt(lower.Count - 1);
            upper.RemoveAt(upper.Count - 1);
            lower.AddRange(upper);
            return lower.ToArray();
        }

        private static float DistanceSegmentToConvexPolygon(
            Vector2 segmentStart,
            Vector2 segmentEnd,
            IReadOnlyList<Vector2> polygon,
            out bool collision)
        {
            collision =
                PointInConvexPolygon(segmentStart, polygon) ||
                PointInConvexPolygon(segmentEnd, polygon);
            if (collision) { return 0f; }

            float minimumDistanceSquared = float.PositiveInfinity;
            for (int i = 0; i < polygon.Count; i++)
            {
                Vector2 edgeStart = polygon[i];
                Vector2 edgeEnd = polygon[(i + 1) % polygon.Count];
                if (SegmentsIntersect(
                        segmentStart,
                        segmentEnd,
                        edgeStart,
                        edgeEnd))
                {
                    collision = true;
                    return 0f;
                }

                minimumDistanceSquared = Math.Min(
                    minimumDistanceSquared,
                    DistanceSegmentToSegmentSquared(
                        segmentStart,
                        segmentEnd,
                        edgeStart,
                        edgeEnd));
            }

            return float.IsPositiveInfinity(minimumDistanceSquared)
                ? float.PositiveInfinity
                : (float)Math.Sqrt(Math.Max(0f, minimumDistanceSquared));
        }

        private static bool PointInConvexPolygon(
            Vector2 point,
            IReadOnlyList<Vector2> polygon)
        {
            float sign = 0f;
            for (int i = 0; i < polygon.Count; i++)
            {
                Vector2 start = polygon[i];
                Vector2 end = polygon[(i + 1) % polygon.Count];
                float cross = Cross(end - start, point - start);
                if (Math.Abs(cross) <= GeometryEpsilon) { continue; }
                float currentSign = Math.Sign(cross);
                if (sign == 0f) { sign = currentSign; }
                else if (currentSign != sign) { return false; }
            }
            return true;
        }

        private static bool SegmentsIntersect(
            Vector2 firstStart,
            Vector2 firstEnd,
            Vector2 secondStart,
            Vector2 secondEnd)
        {
            float firstSideStart = Cross(
                firstEnd - firstStart,
                secondStart - firstStart);
            float firstSideEnd = Cross(
                firstEnd - firstStart,
                secondEnd - firstStart);
            float secondSideStart = Cross(
                secondEnd - secondStart,
                firstStart - secondStart);
            float secondSideEnd = Cross(
                secondEnd - secondStart,
                firstEnd - secondStart);

            if (((firstSideStart > GeometryEpsilon &&
                  firstSideEnd < -GeometryEpsilon) ||
                 (firstSideStart < -GeometryEpsilon &&
                  firstSideEnd > GeometryEpsilon)) &&
                ((secondSideStart > GeometryEpsilon &&
                  secondSideEnd < -GeometryEpsilon) ||
                 (secondSideStart < -GeometryEpsilon &&
                  secondSideEnd > GeometryEpsilon)))
            {
                return true;
            }

            return
                Math.Abs(firstSideStart) <= GeometryEpsilon &&
                    PointOnSegment(secondStart, firstStart, firstEnd) ||
                Math.Abs(firstSideEnd) <= GeometryEpsilon &&
                    PointOnSegment(secondEnd, firstStart, firstEnd) ||
                Math.Abs(secondSideStart) <= GeometryEpsilon &&
                    PointOnSegment(firstStart, secondStart, secondEnd) ||
                Math.Abs(secondSideEnd) <= GeometryEpsilon &&
                    PointOnSegment(firstEnd, secondStart, secondEnd);
        }

        private static bool PointOnSegment(
            Vector2 point,
            Vector2 start,
            Vector2 end)
        {
            return point.X >= Math.Min(start.X, end.X) - GeometryEpsilon &&
                   point.X <= Math.Max(start.X, end.X) + GeometryEpsilon &&
                   point.Y >= Math.Min(start.Y, end.Y) - GeometryEpsilon &&
                   point.Y <= Math.Max(start.Y, end.Y) + GeometryEpsilon;
        }

        private static float DistancePointToPolygonBoundary(
            Vector2 point,
            IReadOnlyList<Vector2> polygon)
        {
            float minimumDistanceSquared = float.PositiveInfinity;
            for (int i = 0; i < polygon.Count; i++)
            {
                minimumDistanceSquared = Math.Min(
                    minimumDistanceSquared,
                    DistancePointToSegmentSquared(
                        point,
                        polygon[i],
                        polygon[(i + 1) % polygon.Count]));
            }

            return float.IsPositiveInfinity(minimumDistanceSquared)
                ? float.PositiveInfinity
                : (float)Math.Sqrt(
                    Math.Max(0f, minimumDistanceSquared));
        }

        private static float DistanceSegmentToSegmentSquared(
            Vector2 firstStart,
            Vector2 firstEnd,
            Vector2 secondStart,
            Vector2 secondEnd)
        {
            if (SegmentsIntersect(
                    firstStart,
                    firstEnd,
                    secondStart,
                    secondEnd))
            {
                return 0f;
            }

            return Math.Min(
                Math.Min(
                    DistancePointToSegmentSquared(
                        firstStart,
                        secondStart,
                        secondEnd),
                    DistancePointToSegmentSquared(
                        firstEnd,
                        secondStart,
                        secondEnd)),
                Math.Min(
                    DistancePointToSegmentSquared(
                        secondStart,
                        firstStart,
                        firstEnd),
                    DistancePointToSegmentSquared(
                        secondEnd,
                        firstStart,
                        firstEnd)));
        }

        private static float DistancePointToSegmentSquared(
            Vector2 point,
            Vector2 segmentStart,
            Vector2 segmentEnd)
        {
            Vector2 segment = segmentEnd - segmentStart;
            float lengthSquared = segment.LengthSquared();
            if (lengthSquared <= GeometryEpsilon * GeometryEpsilon)
            {
                return Vector2.DistanceSquared(point, segmentStart);
            }

            float amount = MathHelper.Clamp(
                Vector2.Dot(point - segmentStart, segment) / lengthSquared,
                0f,
                1f);
            return Vector2.DistanceSquared(
                point,
                segmentStart + segment * amount);
        }

        private static float Cross(Vector2 first, Vector2 second) =>
            first.X * second.Y - first.Y * second.X;

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(Vector2 value) =>
            IsFinite(value.X) && IsFinite(value.Y);
    }

    internal readonly struct HelmMPCSafetyResult
    {
        public HelmMPCSafetyResult(
            Vector2 command,
            bool intervened,
            bool emergency,
            float minimumClearance,
            string reason,
            string obstacleTag = "clear")
        {
            Command = command;
            Intervened = intervened;
            Emergency = emergency;
            MinimumClearance = minimumClearance;
            Reason = reason ?? "clear";
            ObstacleTag = string.IsNullOrWhiteSpace(obstacleTag) ? "clear" : obstacleTag;
        }

        public Vector2 Command { get; }
        public bool Intervened { get; }
        public bool Emergency { get; }
        public float MinimumClearance { get; }
        public string Reason { get; }
        public string ObstacleTag { get; }
    }

    /// <summary>
    /// Short-horizon nonlinear safety filter. It accepts the nominal MPC command
    /// only if that first command, followed by model-based emergency braking,
    /// remains collision-free. Otherwise it chooses the safe alternative closest
    /// to the nominal command. The ray curtain remains the independent last layer.
    /// </summary>
    internal sealed class HelmMPCSafetyShield
    {
        private const float MinimumStep = 0.02f;
        private const float MinimumHorizon = 0.50f;
        private const float DefaultClearance = 1000000f;
        private readonly Vector2[] candidates = new Vector2[9];

        public HelmMPCSafetyResult Filter(
            HelmMPCState initialState,
            Vector2 nominalUnitCommand,
            HelmMPCVehicleModel model,
            HelmMPCObstacleField obstacleField,
            float firstCommandHold,
            float predictionHorizon,
            float integrationStep)
        {
            if (!IsFinite(nominalUnitCommand))
            {
                nominalUnitCommand = Vector2.Zero;
            }
            nominalUnitCommand =
                HelmWaypointMPCController.ClampLength(
                    nominalUnitCommand,
                    1f);
            if (model == null ||
                obstacleField == null ||
                obstacleField.ObstacleCount == 0)
            {
                return new HelmMPCSafetyResult(
                    nominalUnitCommand,
                    intervened: false,
                    emergency: false,
                    minimumClearance: float.PositiveInfinity,
                    reason: "no-obstacles");
            }

            Vector2 forward = initialState.Velocity;
            if (forward.LengthSquared() <= 0.00000001f)
            {
                forward =
                    model.TargetActuatorAcceleration(nominalUnitCommand) +
                    model.KnownDisturbance(
                        initialState.Position,
                        initialState.Velocity,
                        integrationStep);
            }
            if (forward.LengthSquared() <= 0.00000001f)
            {
                forward = Vector2.UnitX;
            }
            forward.Normalize();
            Vector2 left = new Vector2(-forward.Y, forward.X);
            Vector2 right = -left;

            Vector2 brake =
                model.MaximumCommandOpposingDirection(forward);
            Vector2 leftCommand =
                model.MaximumCommandOpposingDirection(-left);
            Vector2 rightCommand =
                model.MaximumCommandOpposingDirection(-right);

            candidates[0] = nominalUnitCommand;
            candidates[1] = nominalUnitCommand * 0.55f;
            candidates[2] = Vector2.Zero;
            candidates[3] = brake;
            candidates[4] =
                HelmWaypointMPCController.ClampLength(
                    brake + leftCommand * 0.70f,
                    1f);
            candidates[5] =
                HelmWaypointMPCController.ClampLength(
                    brake + rightCommand * 0.70f,
                    1f);
            candidates[6] = leftCommand;
            candidates[7] = rightCommand;
            candidates[8] = -nominalUnitCommand;

            float bestScore = float.PositiveInfinity;
            float bestClearance = 0f;
            Vector2 bestCommand = brake;
            bool foundSafe = false;
            string bestReason = "no-safe-candidate";
            string bestObstacleTag = "clear";
            string nominalObstacleTag = "clear";

            for (int index = 0; index < candidates.Length; index++)
            {
                Vector2 candidate =
                    HelmWaypointMPCController.ClampLength(
                        candidates[index],
                        1f);
                if (!SimulateRecoverableFirstCommand(
                        initialState,
                        candidate,
                        model,
                        obstacleField,
                        firstCommandHold,
                        predictionHorizon,
                        integrationStep,
                        out float minimumClearance,
                        out string reason,
                        out string obstacleTag))
                {
                    if (index == 0) { nominalObstacleTag = obstacleTag; }
                    continue;
                }

                if (index == 0)
                {
                    return new HelmMPCSafetyResult(
                        nominalUnitCommand,
                        intervened: false,
                        emergency: false,
                        minimumClearance,
                        reason,
                        obstacleTag);
                }

                float difference =
                    Vector2.DistanceSquared(
                        candidate,
                        nominalUnitCommand);
                float clearancePenalty =
                    minimumClearance >= obstacleField.SoftClearance ||
                    obstacleField.SoftClearance <= 0.000001f
                        ? 0f
                        : (obstacleField.SoftClearance - minimumClearance) /
                          obstacleField.SoftClearance;
                float score =
                    difference +
                    clearancePenalty * clearancePenalty * 0.35f +
                    candidate.LengthSquared() * 0.0001f;
                if (score >= bestScore) { continue; }

                bestScore = score;
                bestClearance = minimumClearance;
                bestCommand = candidate;
                bestReason = reason;
                bestObstacleTag = obstacleTag;
                foundSafe = true;
            }

            if (foundSafe)
            {
                string observedObstacleTag =
                    !string.IsNullOrWhiteSpace(nominalObstacleTag) &&
                    nominalObstacleTag != "clear"
                        ? nominalObstacleTag
                        : bestObstacleTag;
                return new HelmMPCSafetyResult(
                    bestCommand,
                    intervened: true,
                    emergency: false,
                    minimumClearance: bestClearance,
                    reason: "shield:" + bestReason,
                    obstacleTag: observedObstacleTag);
            }

            return new HelmMPCSafetyResult(
                brake,
                intervened: true,
                emergency: true,
                minimumClearance: 0f,
                reason: "shield:no-recoverable-command",
                obstacleTag: nominalObstacleTag);
        }

        public static float PredictStoppingDistance(
            HelmMPCState initialState,
            Vector2 obstacleDirection,
            Vector2 obstacleVelocity,
            float obstacleAccelerationToward,
            Vector2 commandDuringLatency,
            float commandLatency,
            HelmMPCVehicleModel model,
            float integrationStep,
            float maximumPredictionTime)
        {
            if (model == null ||
                obstacleDirection.LengthSquared() <= 0.00000001f)
            {
                return 0f;
            }

            obstacleDirection.Normalize();
            float step = IsFinite(integrationStep) &&
                         integrationStep > 0f
                ? Math.Max(MinimumStep, integrationStep)
                : 0.05f;
            float maximumTime = IsFinite(maximumPredictionTime) &&
                                maximumPredictionTime > 0f
                ? Math.Max(step, maximumPredictionTime)
                : 20f;
            float accelerationToward =
                IsFinite(obstacleAccelerationToward)
                    ? Math.Max(0f, obstacleAccelerationToward)
                    : 0f;
            Vector2 brake =
                model.MaximumCommandOpposingDirection(
                    obstacleDirection);
            commandDuringLatency =
                HelmWaypointMPCController.ClampLength(
                    commandDuringLatency,
                    1f);
            float latency = IsFinite(commandLatency)
                ? Math.Max(0f, commandLatency)
                : 0f;
            HelmMPCState state = initialState;
            Vector2 startPosition = initialState.Position;
            float maximumForwardTravel = 0f;
            float stableNonClosingTime = 0f;

            for (float elapsed = 0f;
                 elapsed < maximumTime;
                 elapsed += step)
            {
                float nextElapsed = elapsed + step;
                Vector2 command = elapsed < latency
                    ? commandDuringLatency
                    : brake;
                HelmMPCState nextState =
                    model.Step(state, command, step);
                if (!IsFinite(nextState.Position) ||
                    !IsFinite(nextState.Velocity) ||
                    !IsFinite(nextState.ActuatorAcceleration))
                {
                    return float.PositiveInfinity;
                }

                Vector2 obstacleDisplacement =
                    obstacleVelocity * nextElapsed -
                    obstacleDirection *
                    (0.5f * accelerationToward *
                     nextElapsed * nextElapsed);
                float forwardTravel = Vector2.Dot(
                    nextState.Position -
                    startPosition -
                    obstacleDisplacement,
                    obstacleDirection);
                maximumForwardTravel =
                    Math.Max(maximumForwardTravel, forwardTravel);

                Vector2 obstacleInstantVelocity =
                    obstacleVelocity -
                    obstacleDirection *
                    accelerationToward * nextElapsed;
                float closingSpeed = Vector2.Dot(
                    nextState.Velocity -
                    obstacleInstantVelocity,
                    obstacleDirection);
                float projectedRelativeAcceleration =
                    Vector2.Dot(
                        nextState.ActuatorAcceleration +
                        model.KnownDisturbance(
                            nextState.Position,
                            nextState.Velocity,
                            step),
                        obstacleDirection) +
                    accelerationToward;

                if (closingSpeed <= 0.001f &&
                    projectedRelativeAcceleration <= 0.001f)
                {
                    stableNonClosingTime += step;
                    if (stableNonClosingTime >= 0.20f)
                    {
                        return Math.Max(0f, maximumForwardTravel);
                    }
                }
                else
                {
                    stableNonClosingTime = 0f;
                }

                state = nextState;
            }

            return float.PositiveInfinity;
        }

        private static bool SimulateRecoverableFirstCommand(
            HelmMPCState initialState,
            Vector2 firstCommand,
            HelmMPCVehicleModel model,
            HelmMPCObstacleField obstacleField,
            float firstCommandHold,
            float predictionHorizon,
            float integrationStep,
            out float minimumClearance,
            out string reason,
            out string obstacleTag)
        {
            float step = IsFinite(integrationStep) &&
                         integrationStep > 0f
                ? Math.Max(MinimumStep, integrationStep)
                : 0.05f;
            float horizon = IsFinite(predictionHorizon) &&
                            predictionHorizon > 0f
                ? Math.Max(MinimumHorizon, predictionHorizon)
                : 4.0f;
            float hold = IsFinite(firstCommandHold)
                ? MathHelper.Clamp(
                    firstCommandHold,
                    0f,
                    horizon)
                : Math.Min(0.25f, horizon);
            HelmMPCState state = initialState;
            minimumClearance = DefaultClearance;
            string nearestTag = "clear";
            obstacleTag = "clear";
            reason = "safe";

            for (float elapsed = 0f;
                 elapsed < horizon;
                 elapsed += step)
            {
                Vector2 command = elapsed < hold
                    ? firstCommand
                    : model.EmergencyBrakeCommand(state);
                float nextElapsed = Math.Min(
                    horizon,
                    elapsed + step);
                float actualStep = nextElapsed - elapsed;
                HelmMPCState nextState =
                    model.Step(state, command, actualStep);
                if (!IsFinite(nextState.Position) ||
                    !IsFinite(nextState.Velocity) ||
                    !IsFinite(nextState.ActuatorAcceleration))
                {
                    minimumClearance = 0f;
                    obstacleTag = "invalid-predicted-state";
                    reason = "non-finite-state";
                    return false;
                }

                HelmMPCObstacleSample sample =
                    obstacleField.SampleSegment(
                        state.Position,
                        nextState.Position,
                        elapsed,
                        nextElapsed,
                        allowStartInsideExit: true);
                if (sample.Collision)
                {
                    minimumClearance = 0f;
                    obstacleTag = sample.Tag;
                    reason = "collision:" + sample.Tag;
                    return false;
                }
                if (sample.Clearance < minimumClearance)
                {
                    minimumClearance = sample.Clearance;
                    nearestTag = sample.Tag;
                }
                state = nextState;
            }

            obstacleTag = nearestTag;
            reason =
                $"safe-clearance={minimumClearance:0.###} nearest={nearestTag}";
            return true;
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(Vector2 value) =>
            IsFinite(value.X) && IsFinite(value.Y);
    }

    /// <summary>
    /// Estimates delayed actuator acceleration after known drag, buoyancy, current,
    /// and residual drift have been removed from measured acceleration.
    /// </summary>
    internal sealed class HelmMPCActuatorEstimator
    {
        private const float Bandwidth = 6f;
        private Vector2 estimate;

        public Vector2 Estimate => estimate;

        public void Reset() => estimate = Vector2.Zero;

        /// <summary>
        /// Overrides only the vertical delayed-actuator state. The ballast-aware
        /// objective uses the live hull water volumes to observe this state directly
        /// instead of trying to infer it from acceleration after buoyancy subtraction.
        /// </summary>
        public void SetEstimateY(float value)
        {
            if (IsFinite(value)) { estimate.Y = value; }
        }

        public void UpdateFromMeasuredAcceleration(
            Vector2 measuredAcceleration,
            Vector2 knownDisturbance,
            float deltaTime,
            Vector2 maximumMagnitude)
        {
            if (deltaTime <= 0.0001f || deltaTime > 0.25f ||
                !IsFinite(measuredAcceleration) || !IsFinite(knownDisturbance))
            {
                return;
            }

            Vector2 sample = measuredAcceleration - knownDisturbance;
            sample.X = MathHelper.Clamp(sample.X, -maximumMagnitude.X, maximumMagnitude.X);
            sample.Y = MathHelper.Clamp(sample.Y, -maximumMagnitude.Y, maximumMagnitude.Y);
            float blend = 1f - (float)Math.Exp(-Bandwidth * deltaTime);
            estimate = Vector2.Lerp(estimate, sample, MathHelper.Clamp(blend, 0f, 1f));
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool IsFinite(Vector2 value) =>
            IsFinite(value.X) && IsFinite(value.Y);
    }

    /// <summary>
    /// Physical ballast state derived from the hull groups controlled by the
    /// navigation terminal's vertical output. Buoyancy values are total vertical
    /// accelerations using the same neutral-water rule as SubmarineBody.
    /// </summary>
    internal readonly struct HelmMPCBallastSnapshot
    {
        public HelmMPCBallastSnapshot(
            bool valid,
            int pumpCount,
            int ballastHullCount,
            float totalHullVolume,
            float totalWaterVolume,
            float ballastHullVolume,
            float ballastWaterVolume,
            float neutralBallastLevel,
            float liveBuoyancyAccelerationY,
            float neutralCommandBuoyancyAccelerationY,
            float fullUpBuoyancyAccelerationY,
            float fullDownBuoyancyAccelerationY,
            float effectivePumpRatePerSecond,
            float positiveFullTravelSeconds,
            float negativeFullTravelSeconds)
        {
            Valid = valid;
            PumpCount = pumpCount;
            BallastHullCount = ballastHullCount;
            TotalHullVolume = totalHullVolume;
            TotalWaterVolume = totalWaterVolume;
            BallastHullVolume = ballastHullVolume;
            BallastWaterVolume = ballastWaterVolume;
            NeutralBallastLevel = neutralBallastLevel;
            LiveBuoyancyAccelerationY = liveBuoyancyAccelerationY;
            NeutralCommandBuoyancyAccelerationY = neutralCommandBuoyancyAccelerationY;
            FullUpBuoyancyAccelerationY = fullUpBuoyancyAccelerationY;
            FullDownBuoyancyAccelerationY = fullDownBuoyancyAccelerationY;
            EffectivePumpRatePerSecond = effectivePumpRatePerSecond;
            PositiveFullTravelSeconds = positiveFullTravelSeconds;
            NegativeFullTravelSeconds = negativeFullTravelSeconds;
        }

        public bool Valid { get; }
        public int PumpCount { get; }
        public int BallastHullCount { get; }
        public float TotalHullVolume { get; }
        public float TotalWaterVolume { get; }
        public float BallastHullVolume { get; }
        public float BallastWaterVolume { get; }
        public float NeutralBallastLevel { get; }
        public float LiveBuoyancyAccelerationY { get; }
        public float NeutralCommandBuoyancyAccelerationY { get; }
        public float FullUpBuoyancyAccelerationY { get; }
        public float FullDownBuoyancyAccelerationY { get; }
        public float EffectivePumpRatePerSecond { get; }
        public float PositiveFullTravelSeconds { get; }
        public float NegativeFullTravelSeconds { get; }

        public float CurrentActuatorAccelerationY =>
            LiveBuoyancyAccelerationY - NeutralCommandBuoyancyAccelerationY;

        public float PositiveActuatorRangeY => Math.Max(
            0f,
            FullUpBuoyancyAccelerationY - NeutralCommandBuoyancyAccelerationY);

        public float NegativeActuatorRangeY => Math.Max(
            0f,
            NeutralCommandBuoyancyAccelerationY - FullDownBuoyancyAccelerationY);

        public float BallastWaterFraction => BallastHullVolume <= 0.0001f
            ? 0f
            : MathHelper.Clamp(BallastWaterVolume / BallastHullVolume, 0f, 1.5f);
    }

    internal static class HelmMPCBuoyancy
    {
        public static float GetAccelerationY(Submarine submarine)
        {
            if (submarine == null || Submarine.LockY) { return 0f; }
            if (!TryGetConnectedHullTotals(submarine, out float waterVolume, out float totalVolume))
            {
                return 0f;
            }
            return AccelerationYForWaterVolume(waterVolume, totalVolume);
        }

        /// <summary>
        /// Separates water in helm-controlled ballast hulls from all other water.
        /// This makes flooding in an airlock/compartment part of the neutral
        /// environmental buoyancy while the current ballast fill is represented as
        /// the MPC actuator state.
        /// </summary>
        public static bool TryGetBallastSnapshot(
            Submarine submarine,
            float neutralBallastLevel,
            IReadOnlyList<Pump> pumps,
            IReadOnlyList<Hull> ballastHulls,
            out HelmMPCBallastSnapshot snapshot)
        {
            snapshot = default;
            if (submarine == null || Submarine.LockY ||
                pumps == null || pumps.Count == 0 ||
                ballastHulls == null || ballastHulls.Count == 0)
            {
                return false;
            }

            if (!TryGetConnectedHullTotals(
                submarine,
                out float totalWaterVolume,
                out float totalHullVolume))
            {
                return false;
            }

            HashSet<Submarine> connected = new HashSet<Submarine>(submarine.GetConnectedSubs());
            connected.Add(submarine);
            float ballastWaterVolume = 0f;
            float ballastHullVolume = 0f;
            int ballastHullCount = 0;
            foreach (Hull hull in ballastHulls)
            {
                if (hull?.Submarine == null || !connected.Contains(hull.Submarine)) { continue; }
                Body body = hull.Submarine.PhysicsBody?.FarseerBody;
                if (body == null || body.BodyType != BodyType.Dynamic || hull.Volume <= 0f) { continue; }
                ballastWaterVolume += Math.Max(0f, hull.WaterVolume);
                ballastHullVolume += hull.Volume;
                ballastHullCount++;
            }
            if (ballastHullVolume <= 0.0001f || ballastHullCount == 0) { return false; }

            neutralBallastLevel = IsFinite(neutralBallastLevel)
                ? MathHelper.Clamp(neutralBallastLevel, 0f, 1f)
                : 0.5f;
            float nonBallastWaterVolume = Math.Max(
                0f,
                totalWaterVolume - ballastWaterVolume);
            float neutralWaterVolume =
                nonBallastWaterVolume + ballastHullVolume * neutralBallastLevel;
            float fullUpWaterVolume = nonBallastWaterVolume;
            float fullDownWaterVolume = nonBallastWaterVolume + ballastHullVolume;

            float liveBuoyancy = AccelerationYForWaterVolume(
                totalWaterVolume,
                totalHullVolume);
            float neutralBuoyancy = AccelerationYForWaterVolume(
                neutralWaterVolume,
                totalHullVolume);
            float fullUpBuoyancy = AccelerationYForWaterVolume(
                fullUpWaterVolume,
                totalHullVolume);
            float fullDownBuoyancy = AccelerationYForWaterVolume(
                fullDownWaterVolume,
                totalHullVolume);

            // Pump.MaxFlow is applied once per fixed update after multiplying by
            // deltaTime * Timing.FixedUpdateRate. Convert it to a conservative
            // water-volume-per-second upper bound. Disabled/unpowered pumps provide
            // no predictive slew authority.
            float effectivePumpRatePerSecond = 0f;
            int effectivePumpCount = 0;
            foreach (Pump pump in pumps)
            {
                if (pump?.Item?.CurrentHull == null || pump.Item.Removed ||
                    pump.Disabled || !pump.IsOn || !pump.HasPower)
                {
                    continue;
                }
                float maxFlow = Math.Abs(pump.MaxFlow);
                if (!IsFinite(maxFlow) || maxFlow <= 0f) { continue; }
                float conditionFraction = pump.Item.MaxCondition > 0f
                    ? MathHelper.Clamp(pump.Item.Condition / pump.Item.MaxCondition, 0f, 1f)
                    : 1f;
                float conditionFactor = MathHelper.Lerp(0.5f, 1f, conditionFraction);
                // Vanilla Pump.Update scales MaxFlow by the current voltage (up to
                // Powered.MaxOverVoltageFactor = 2). Reproduce that factor here so
                // a brownout cannot make MPC assume faster ballast travel than the
                // pump can physically deliver.
                float powerFactor = Math.Min(
                    pump.PowerConsumption <= 0f || pump.MinVoltage <= 0f
                        ? 1f
                        : Math.Max(0f, pump.Voltage),
                    2f);
                effectivePumpRatePerSecond +=
                    maxFlow * powerFactor * conditionFactor *
                    Math.Max(1f, Timing.FixedUpdateRate);
                effectivePumpCount++;
            }

            float positiveWaterTravel = ballastHullVolume * neutralBallastLevel;
            float negativeWaterTravel = ballastHullVolume * (1f - neutralBallastLevel);
            float positiveTravelSeconds = effectivePumpRatePerSecond > 0.0001f
                ? positiveWaterTravel / effectivePumpRatePerSecond
                : float.PositiveInfinity;
            float negativeTravelSeconds = effectivePumpRatePerSecond > 0.0001f
                ? negativeWaterTravel / effectivePumpRatePerSecond
                : float.PositiveInfinity;

            bool valid =
                IsFinite(liveBuoyancy) &&
                IsFinite(neutralBuoyancy) &&
                IsFinite(fullUpBuoyancy) &&
                IsFinite(fullDownBuoyancy) &&
                fullUpBuoyancy > neutralBuoyancy + 0.0001f &&
                fullDownBuoyancy < neutralBuoyancy - 0.0001f;
            if (!valid) { return false; }

            snapshot = new HelmMPCBallastSnapshot(
                true,
                effectivePumpCount,
                ballastHullCount,
                totalHullVolume,
                totalWaterVolume,
                ballastHullVolume,
                ballastWaterVolume,
                neutralBallastLevel,
                liveBuoyancy,
                neutralBuoyancy,
                fullUpBuoyancy,
                fullDownBuoyancy,
                effectivePumpRatePerSecond,
                positiveTravelSeconds,
                negativeTravelSeconds);
            return true;
        }

        private static bool TryGetConnectedHullTotals(
            Submarine submarine,
            out float waterVolume,
            out float totalVolume)
        {
            waterVolume = 0f;
            totalVolume = 0f;
            if (submarine == null) { return false; }

            HashSet<Submarine> connected = new HashSet<Submarine>(submarine.GetConnectedSubs());
            connected.Add(submarine);
            foreach (Hull hull in Hull.HullList)
            {
                if (hull?.Submarine == null || !connected.Contains(hull.Submarine)) { continue; }
                Body body = hull.Submarine.PhysicsBody?.FarseerBody;
                if (body == null || body.BodyType != BodyType.Dynamic || hull.Volume <= 0f) { continue; }
                waterVolume += Math.Max(0f, hull.WaterVolume);
                totalVolume += hull.Volume;
            }
            return totalVolume > 0.0001f;
        }

        private static float AccelerationYForWaterVolume(
            float waterVolume,
            float totalVolume)
        {
            if (totalVolume <= 0.0001f) { return 0f; }
            float waterPercentage = Math.Max(0f, waterVolume) / totalVolume;
            float buoyancy = SubmarineBody.NeutralBallastPercentage - waterPercentage;
            buoyancy = buoyancy > 0f ? buoyancy * 2f : Math.Max(buoyancy, -0.5f);
            return buoyancy * 10f;
        }

        private static bool IsFinite(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value);
    }

    /// <summary>
    /// Spatial LevelTrigger current field. Actual current contact uses the trigger's
    /// Triggerers collection; future prediction uses a conservative bounding-radius
    /// overlap and the source's exact falloff/force-mode equations.
    /// </summary>
    internal sealed class HelmMPCCurrentField
    {
        private readonly struct Snapshot
        {
            public Snapshot(LevelTrigger trigger, float fluctuation)
            {
                Trigger = trigger;
                Fluctuation = fluctuation;
            }

            public LevelTrigger Trigger { get; }
            public float Fluctuation { get; }
        }

        private readonly List<LevelTrigger> triggers = new List<LevelTrigger>();
        private readonly List<Snapshot> snapshots = new List<Snapshot>();
        private readonly List<Submarine> group = new List<Submarine>();
        private Submarine submarine;
        private Level level;
        private double nextMapRefresh;
        private double nextSnapshotRefresh;
        private double nextGroupRefresh;

        public int SnapshotCount => snapshots.Count;

        public void SetSubmarine(Submarine value)
        {
            if (ReferenceEquals(submarine, value)) { return; }
            submarine = value;
            level = null;
            nextMapRefresh = 0.0;
            nextSnapshotRefresh = 0.0;
            nextGroupRefresh = 0.0;
            triggers.Clear();
            snapshots.Clear();
            group.Clear();
        }

        public void Reset()
        {
            SetSubmarine(null);
        }

        public void Refresh(bool force)
        {
            RefreshGroup(force);
            Level loaded = Level.Loaded;
            double now = Timing.TotalTime;
            if (force || !ReferenceEquals(level, loaded) || now >= nextMapRefresh)
            {
                level = loaded;
                nextMapRefresh = now + 10.0;
                triggers.Clear();
                snapshots.Clear();
                nextSnapshotRefresh = 0.0;
                LevelObjectManager manager = loaded?.LevelObjectManager;
                if (manager != null)
                {
                    foreach (LevelObject levelObject in manager.GetAllObjects())
                    {
                        if (levelObject?.Triggers == null) { continue; }
                        foreach (LevelTrigger trigger in levelObject.Triggers)
                        {
                            if (trigger?.PhysicsBody == null ||
                                (trigger.PhysicsBody.CollidesWith & Physics.CollisionWall) ==
                                    default ||
                                trigger.Force.LengthSquared() <= 0.01f)
                            {
                                continue;
                            }
                            triggers.Add(trigger);
                        }
                    }
                }
            }

            if (!force && now < nextSnapshotRefresh) { return; }
            nextSnapshotRefresh = now + 0.20;
            snapshots.Clear();
            foreach (LevelTrigger trigger in triggers)
            {
                if (trigger?.PhysicsBody == null) { continue; }
                float fluctuation = trigger.ForceMode == LevelTrigger.TriggerForceMode.LimitVelocity
                    ? 1f
                    : RecoverFluctuation(trigger);
                if (fluctuation > 0.000001f)
                {
                    snapshots.Add(new Snapshot(trigger, fluctuation));
                }
            }
        }

        public Vector2 Sample(Vector2 predictedRoot, Vector2 predictedVelocity, float integrationStep)
        {
            if (submarine == null) { return Vector2.Zero; }
            // The objective refreshes the current snapshot once before each MPC solve.
            // Do not query the level-object manager for every simulated candidate step.
            if (snapshots.Count == 0 || group.Count == 0) { return Vector2.Zero; }

            Vector2 liveRoot = submarine.PhysicsBody?.FarseerBody?.Position ?? predictedRoot;
            bool measuredRoot = Vector2.DistanceSquared(predictedRoot, liveRoot) <= 0.000001f;
            float totalMass = 0f;
            for (int i = 0; i < group.Count; i++)
            {
                Body body = group[i]?.PhysicsBody?.FarseerBody;
                if (body != null && body.BodyType == BodyType.Dynamic) { totalMass += body.Mass; }
            }
            if (totalMass <= 0.000001f) { return Vector2.Zero; }

            Vector2 equivalentForce = Vector2.Zero;
            float physicsStep = Math.Max((float)Timing.Step, 0.000001f);
            foreach (Snapshot snapshot in snapshots)
            {
                LevelTrigger trigger = snapshot.Trigger;
                if (trigger?.PhysicsBody == null ||
                    (trigger.ParentTrigger != null && !trigger.ParentTrigger.IsTriggered))
                {
                    continue;
                }

                foreach (Submarine member in group)
                {
                    Body body = member?.PhysicsBody?.FarseerBody;
                    if (body == null || body.BodyType != BodyType.Dynamic || body.Mass <= 0f)
                    {
                        continue;
                    }

                    Vector2 memberPosition = predictedRoot + (body.Position - liveRoot);
                    if (measuredRoot)
                    {
                        if (!trigger.Triggerers.Contains(member)) { continue; }
                    }
                    else if (!MayOverlap(trigger, member, memberPosition))
                    {
                        continue;
                    }

                    float distanceFactor = 1f;
                    if (trigger.ForceFalloff)
                    {
                        distanceFactor = 1f -
                            ConvertUnits.ToDisplayUnits(
                                Vector2.Distance(memberPosition, trigger.PhysicsBody.SimPosition) -
                                member.PhysicsBody.GetMaxExtent() / 2f) /
                            Math.Max(trigger.ColliderRadius, 0.001f);
                        distanceFactor = MathHelper.Clamp(distanceFactor, 0f, 1f);
                        if (distanceFactor <= 0f) { continue; }
                    }

                    Vector2 scaled = trigger.Force * snapshot.Fluctuation * distanceFactor;
                    switch (trigger.ForceMode)
                    {
                        case LevelTrigger.TriggerForceMode.Force:
                            equivalentForce += ApplyForceVelocityLimit(
                                predictedVelocity,
                                body.Mass,
                                scaled,
                                trigger.ForceVelocityLimit,
                                physicsStep);
                            break;
                        case LevelTrigger.TriggerForceMode.Acceleration:
                            equivalentForce += ApplyForceVelocityLimit(
                                predictedVelocity,
                                body.Mass,
                                scaled * body.Mass,
                                trigger.ForceVelocityLimit,
                                physicsStep);
                            break;
                        case LevelTrigger.TriggerForceMode.Impulse:
                            equivalentForce += ApplyImpulseVelocityLimit(
                                predictedVelocity,
                                body.Mass,
                                scaled,
                                trigger.ForceVelocityLimit) / physicsStep;
                            break;
                        case LevelTrigger.TriggerForceMode.LimitVelocity:
                            float maximumVelocity =
                                trigger.ForceVelocityLimit * snapshot.Fluctuation * distanceFactor;
                            if (predictedVelocity.LengthSquared() > maximumVelocity * maximumVelocity &&
                                predictedVelocity.LengthSquared() > 0.00000001f)
                            {
                                equivalentForce +=
                                    Vector2.Normalize(-predictedVelocity) *
                                    trigger.Force.Length() * body.Mass *
                                    snapshot.Fluctuation * distanceFactor;
                            }
                            break;
                    }
                }
            }

            return equivalentForce / totalMass;
        }

        private void RefreshGroup(bool force)
        {
            double now = Timing.TotalTime;
            if (!force && now < nextGroupRefresh) { return; }
            nextGroupRefresh = now + 0.50;
            group.Clear();
            if (submarine == null) { return; }
            foreach (Submarine connected in submarine.GetConnectedSubs())
            {
                if (connected != null && !group.Contains(connected)) { group.Add(connected); }
            }
            if (!group.Contains(submarine)) { group.Add(submarine); }
        }

        private static bool MayOverlap(
            LevelTrigger trigger,
            Submarine member,
            Vector2 predictedPosition)
        {
            float memberRadius = member == null
                ? 0f
                : new Vector2(
                    member.Borders.Width * 0.5f,
                    member.Borders.Height * 0.5f).Length();
            float centerDistance = ConvertUnits.ToDisplayUnits(
                Vector2.Distance(predictedPosition, trigger.PhysicsBody.SimPosition));
            return centerDistance <= Math.Max(0f, trigger.ColliderRadius) + memberRadius;
        }

        private static float RecoverFluctuation(LevelTrigger trigger)
        {
            Vector2 exposed = trigger.GetWaterFlowVelocity();
            if (exposed.LengthSquared() <= 0.00000001f) { return 0f; }
            Vector2 baseFlow;
            switch (trigger.ForceMode)
            {
                case LevelTrigger.TriggerForceMode.Force:
                    baseFlow = trigger.Force;
                    break;
                case LevelTrigger.TriggerForceMode.Acceleration:
                    baseFlow = trigger.Force * 1000f;
                    break;
                case LevelTrigger.TriggerForceMode.Impulse:
                    baseFlow = trigger.Force / Math.Max((float)Timing.Step, 0.000001f);
                    break;
                default:
                    return 1f;
            }
            if (trigger.ForceVelocityLimit < 1000f)
            {
                baseFlow = HelmWaypointMPCController.ClampLength(
                    baseFlow,
                    ConvertUnits.ToDisplayUnits(trigger.ForceVelocityLimit));
            }
            float length = baseFlow.Length();
            return length <= 0.000001f
                ? 0f
                : MathHelper.Clamp(exposed.Length() / length, 0f, 1f);
        }

        private static Vector2 ApplyForceVelocityLimit(
            Vector2 velocity,
            float mass,
            Vector2 force,
            float maximumVelocity,
            float physicsStep)
        {
            if (maximumVelocity >= 1000f || force.LengthSquared() < 0.01f || mass <= 0f)
            {
                return force;
            }
            Vector2 addition = force / mass * physicsStep;
            Vector2 next = velocity + addition;
            if (next.LengthSquared() > maximumVelocity * maximumVelocity)
            {
                float speed = velocity.Length();
                if (Vector2.Dot(velocity, force) > 0f)
                {
                    force = HelmWaypointMPCController.ClampLength(
                        addition,
                        Math.Max(maximumVelocity - speed, 0f)) * mass / physicsStep;
                }
                else if (Vector2.Dot(next, force) > 0f)
                {
                    force = HelmWaypointMPCController.ClampLength(
                        addition,
                        maximumVelocity + speed) * mass / physicsStep;
                }
            }
            return force;
        }

        private static Vector2 ApplyImpulseVelocityLimit(
            Vector2 velocity,
            float mass,
            Vector2 impulse,
            float maximumVelocity)
        {
            if (maximumVelocity >= 1000f || mass <= 0f) { return impulse; }
            Vector2 next = velocity + impulse / mass;
            if (next.LengthSquared() > maximumVelocity * maximumVelocity)
            {
                next = HelmWaypointMPCController.ClampLength(next, maximumVelocity);
            }
            return (next - velocity) * mass;
        }
    }
}
