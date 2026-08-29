using Barotrauma;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Low-frequency strategic routing for the helm objective. This class only
/// selects paths through Barotrauma's exterior waypoint graph. Physical route
/// validation and live collision avoidance remain the responsibility of
/// AIObjectiveHelm's rectangular envelope probes.
/// </summary>
internal static class HelmRoutePlanner
{
    internal readonly struct EdgeKey : IEquatable<EdgeKey>
    {
        public int First { get; }
        public int Second { get; }

        public EdgeKey(int first, int second)
        {
            if (first <= second)
            {
                First = first;
                Second = second;
            }
            else
            {
                First = second;
                Second = first;
            }
        }

        public bool Equals(EdgeKey other) => First == other.First && Second == other.Second;
        public override bool Equals(object value) => value is EdgeKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(First, Second);
        public override string ToString() => $"{First}<->{Second}";
    }

    internal sealed class RouteNode
    {
        public int WaypointId { get; init; }
        public Vector2 SimPosition { get; init; }
    }

    internal sealed class PlanResult
    {
        public bool Success { get; init; }
        public string FailureCode { get; init; }
        public string Detail { get; init; }
        public float Cost { get; init; }
        public double ElapsedMilliseconds { get; init; }
        public List<RouteNode> Nodes { get; init; } = new List<RouteNode>();
    }

    private static Level cachedLevel;
    private static PathFinder cachedPathFinder;
    private static int cachedWaypointCount = -1;

    internal static PlanResult FindRoute(
        Vector2 startSim,
        Vector2 endSim,
        ISet<EdgeKey> rejectedEdges,
        ISet<int> rejectedStartNodes)
    {
        Stopwatch stopwatch = Stopwatch.StartNew();
        try
        {
            PathFinder finder = GetPathFinder();
            if (finder == null)
            {
                return Failure("route_graph_unavailable", "The level has no exterior waypoint graph.", stopwatch);
            }

            PathFinder.GetNodePenaltyHandler previousEdgePenalty = finder.GetNodePenalty;
            PathFinder.GetSingleNodePenaltyHandler previousNodePenalty = finder.GetSingleNodePenalty;
            try
            {
                finder.GetSingleNodePenalty = node =>
                {
                    if (node?.Waypoint == null) { return null; }
                    return 0f;
                };
                finder.GetNodePenalty = (node, nextNode) =>
                {
                    if (node?.Waypoint == null || nextNode?.Waypoint == null) { return null; }
                    EdgeKey edge = new EdgeKey(node.Waypoint.ID, nextNode.Waypoint.ID);
                    if (rejectedEdges != null && rejectedEdges.Contains(edge)) { return null; }

                    // Let PathFinder optimize geometric path cost. Previous
                    // cave/side-path surcharges could prefer a much longer
                    // centerline route even when the shorter corridor was open.
                    return 0f;
                };

                Func<PathNode, bool> startFilter = node =>
                    node?.Waypoint != null &&
                    (rejectedStartNodes == null || !rejectedStartNodes.Contains(node.Waypoint.ID));
                SteeringPath path = finder.FindPath(
                    startSim,
                    endSim,
                    null,
                    "(AI NPC HELM strategic route)",
                    0f,
                    startFilter,
                    null,
                    null,
                    false,
                    0f);
                if (path == null || path.Unreachable || path.Nodes == null || path.Nodes.Count == 0)
                {
                    return Failure(
                        "route_unreachable",
                        "The vanilla exterior waypoint graph has no route to the requested helm destination.",
                        stopwatch);
                }

                List<RouteNode> nodes = new List<RouteNode>(path.Nodes.Count);
                foreach (WayPoint waypoint in path.Nodes)
                {
                    if (waypoint == null) { continue; }
                    if (nodes.Count > 0 && Vector2.DistanceSquared(nodes[^1].SimPosition, waypoint.SimPosition) < 0.0001f)
                    {
                        continue;
                    }
                    nodes.Add(new RouteNode
                    {
                        WaypointId = waypoint.ID,
                        SimPosition = waypoint.SimPosition
                    });
                }
                if (nodes.Count == 0)
                {
                    return Failure("route_unreachable", "The vanilla route contained no usable exterior waypoints.", stopwatch);
                }

                stopwatch.Stop();
                return new PlanResult
                {
                    Success = true,
                    FailureCode = "",
                    Detail = $"nodes={nodes.Count} cost={path.Cost:0.0}",
                    Cost = path.Cost,
                    ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                    Nodes = nodes
                };
            }
            finally
            {
                finder.GetNodePenalty = previousEdgePenalty;
                finder.GetSingleNodePenalty = previousNodePenalty;
            }
        }
        catch (Exception ex)
        {
            return Failure(
                "route_planner_error",
                "Vanilla waypoint routing failed: " + ex.GetBaseException().Message,
                stopwatch);
        }
    }

    private static PathFinder GetPathFinder()
    {
        Level level = Level.Loaded;
        List<WayPoint> waypoints = WayPoint.WayPointList;
        if (level == null || waypoints == null || waypoints.Count == 0) { return null; }
        if (!ReferenceEquals(level, cachedLevel) || cachedPathFinder == null || cachedWaypointCount != waypoints.Count)
        {
            cachedLevel = level;
            cachedWaypointCount = waypoints.Count;
            cachedPathFinder = new PathFinder(waypoints, false);
        }
        return cachedPathFinder;
    }

    private static PlanResult Failure(string code, string detail, Stopwatch stopwatch)
    {
        stopwatch.Stop();
        return new PlanResult
        {
            Success = false,
            FailureCode = code,
            Detail = detail,
            ElapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds
        };
    }
}
