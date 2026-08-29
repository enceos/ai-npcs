using Barotrauma;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Read-only target discovery shared by FIX_HULL's preflight and repair phases.
/// A section is accepted only when it has an exterior side, a real exterior
/// waypoint, and the generated outside stand-off lies within welding reach.
/// Piercing repair beams do not require an unobstructed collision ray.
/// </summary>
public static class ExteriorHullRepairScanner
{
    public const float DefaultWeldingReach = 350f;
    private const float HullSampleDistance = 48f;
    private const float MinimumStandOff = 70f;
    private const float WaypointMatchDistance = 700f;

    public sealed class Target
    {
        public Structure Structure { get; init; }
        public int SectionIndex { get; init; }
        public Vector2 OutwardNormal { get; init; }
        public float StandOffDistance { get; init; }
        public WayPoint ApproachWaypoint { get; init; }
        public float Damage { get; init; }

        public string Key => $"{Structure?.ID ?? 0}:{SectionIndex}";
        public Vector2 SectionWorldPosition =>
            Structure?.SectionPosition(SectionIndex, world: true) ?? Vector2.Zero;
        // Do not snapshot a world coordinate: both the section and the exterior
        // waypoint move with the submarine during the active repair task.
        public Vector2 ApproachWorldPosition =>
            SectionWorldPosition + OutwardNormal * StandOffDistance;
    }

    public sealed class Result
    {
        public Submarine Submarine { get; init; }
        public IReadOnlyList<Target> ReachableTargets { get; init; } = Array.Empty<Target>();
        public int TotalDamagedSectionCount { get; init; }
        public int DamagedSectionCount { get; init; }
        public int ExteriorSectionCount { get; init; }
        public int ReachableSectionCount => ReachableTargets.Count;
        // FIX_HULL owns only exterior-facing structure damage. Damage to an
        // interior partition must not keep the exterior task alive forever.
        public bool HasDamage => ExteriorSectionCount > 0;
        public bool HasReachableDamage => ReachableSectionCount > 0;

        public string FailureReason => TotalDamagedSectionCount == 0
            ? "the structure has no damaged hull sections"
            : ExteriorSectionCount == 0
                ? "the damaged sections do not face the exterior"
                : !HasReachableDamage
                    ? "no damaged exterior section is within welding reach from outside"
                    : "";
    }

    /// <summary>
    /// Chooses the structure occupied by an inside bot. An outside bot chooses
    /// the physically closest loaded structure; the caller then preflights that
    /// exact structure instead of silently switching to a farther damaged one.
    /// </summary>
    public static Submarine ResolveTargetSubmarine(Character character, float weldingReach)
    {
        Submarine occupied = character?.CurrentHull?.Submarine;
        if (occupied != null) { return occupied; }

        Vector2 origin = character?.WorldPosition ?? Vector2.Zero;
        Submarine closestAny = null;
        float closestAnyDistance = float.MaxValue;

        foreach (Submarine submarine in Submarine.Loaded)
        {
            if (submarine == null || submarine.Removed) { continue; }

            float subDistance = Structure.WallList
                .Where(structure => structure?.Submarine == submarine && structure.SectionCount > 0)
                .SelectMany(structure => Enumerable.Range(0, structure.SectionCount)
                    .Select(index => Vector2.DistanceSquared(
                        origin,
                        structure.SectionPosition(index, world: true))))
                .DefaultIfEmpty(Vector2.DistanceSquared(origin, submarine.WorldPosition))
                .Min();
            if (subDistance < closestAnyDistance)
            {
                closestAny = submarine;
                closestAnyDistance = subDistance;
            }
        }

        return closestAny;
    }

    public static Result Scan(
        Submarine submarine,
        Character character,
        float weldingReach,
        ISet<string> temporarilySkippedTargets = null)
    {
        if (submarine == null)
        {
            return new Result();
        }

        float usableReach = Math.Max(weldingReach, MinimumStandOff + 20f);
        List<WayPoint> exteriorWaypoints = WayPoint.WayPointList
            .Where(waypoint => IsExteriorWaypoint(waypoint, submarine))
            .ToList();
        List<Target> targets = new();
        int damaged = 0;
        int exterior = 0;

        foreach (Structure structure in Structure.WallList)
        {
            if (!IsRepairableStructure(structure, submarine)) { continue; }

            for (int sectionIndex = 0; sectionIndex < structure.SectionCount; sectionIndex++)
            {
                float damage = structure.SectionDamage(sectionIndex);
                // Structure.SetDamage clamps completed repairs to exactly zero.
                // Do not use an epsilon here: FIX_HULL deliberately treats even
                // superficial exterior damage as unfinished work.
                if (damage <= 0f) { continue; }
                damaged++;

                WallSection section = structure.Sections[sectionIndex];
                if (section == null || section.IgnoreByAI(character)) { continue; }
                if (!TryGetOutwardNormal(structure, sectionIndex, exteriorWaypoints, out Vector2 outward))
                {
                    continue;
                }
                exterior++;

                float standOff = MathHelper.Clamp(usableReach * 0.55f, MinimumStandOff, usableReach - 20f);
                Vector2 sectionPosition = structure.SectionPosition(sectionIndex, world: true);
                Vector2 approachPosition = sectionPosition + outward * standOff;
                if (Hull.FindHull(approachPosition, useWorldCoordinates: true) != null)
                {
                    continue;
                }
                WayPoint waypoint = exteriorWaypoints
                    .Where(candidate => Vector2.Dot(candidate.WorldPosition - sectionPosition, outward) > -20f)
                    .OrderBy(candidate => Vector2.DistanceSquared(candidate.WorldPosition, approachPosition))
                    .FirstOrDefault();

                if (waypoint == null ||
                    Vector2.DistanceSquared(waypoint.WorldPosition, approachPosition) >
                    WaypointMatchDistance * WaypointMatchDistance)
                {
                    continue;
                }

                var target = new Target
                {
                    Structure = structure,
                    SectionIndex = sectionIndex,
                    OutwardNormal = outward,
                    StandOffDistance = standOff,
                    ApproachWaypoint = waypoint,
                    Damage = damage
                };
                if (temporarilySkippedTargets?.Contains(target.Key) == true) { continue; }

                // Reach is the final preflight gate. RepairThroughWalls beams can
                // cross intervening structures, so collision order and direct
                // line of sight must not reject an otherwise valid approach.
                if (!HasConfirmedWeldingReach(target, usableReach)) { continue; }
                targets.Add(target);
            }
        }

        return new Result
        {
            Submarine = submarine,
            ReachableTargets = targets,
            TotalDamagedSectionCount = damaged,
            DamagedSectionCount = exterior,
            ExteriorSectionCount = exterior
        };
    }

    public static bool HasConfirmedWeldingReach(Target target, float weldingReach)
        => target != null &&
           IsWithinWeldingReach(
               target,
               target.ApproachWorldPosition,
               weldingReach);

    public static bool IsWithinWeldingReach(
        Target target,
        Vector2 sourceWorldPosition,
        float weldingReach)
    {
        if (target?.Structure?.Submarine == null || target.Structure.Removed) { return false; }
        if (weldingReach <= 0f) { return false; }

        return Vector2.DistanceSquared(
                   sourceWorldPosition,
                   target.SectionWorldPosition) <= weldingReach * weldingReach;
    }

    public static List<WayPoint> BuildExteriorRoute(
        Submarine submarine,
        Vector2 startWorldPosition,
        WayPoint destination)
    {
        if (!IsExteriorWaypoint(destination, submarine)) { return new List<WayPoint>(); }

        List<WayPoint> nodes = WayPoint.WayPointList
            .Where(waypoint => IsExteriorWaypoint(waypoint, submarine))
            .ToList();
        HashSet<WayPoint> nodeSet = nodes.ToHashSet();
        if (nodes.Count == 0) { return new List<WayPoint>(); }

        // Traverse backward from the destination first. This identifies its
        // connected exterior component, then chooses the closest start inside
        // that component instead of failing on a nearer disconnected waypoint.
        Dictionary<WayPoint, WayPoint> nextTowardDestination = new();
        Queue<WayPoint> open = new();
        HashSet<WayPoint> visited = new() { destination };
        open.Enqueue(destination);

        while (open.Count > 0)
        {
            WayPoint current = open.Dequeue();
            foreach (MapEntity linked in current.linkedTo)
            {
                if (linked is not WayPoint next || !nodeSet.Contains(next) || !visited.Add(next)) { continue; }
                nextTowardDestination[next] = current;
                open.Enqueue(next);
            }
        }

        WayPoint start = visited
            .OrderBy(waypoint => Vector2.DistanceSquared(waypoint.WorldPosition, startWorldPosition))
            .FirstOrDefault();
        if (start == null) { return new List<WayPoint>(); }

        List<WayPoint> route = new() { start };
        while (route[^1] != destination)
        {
            if (!nextTowardDestination.TryGetValue(route[^1], out WayPoint next))
            {
                return new List<WayPoint>();
            }
            route.Add(next);
        }
        return route;
    }

    private static bool IsRepairableStructure(Structure structure, Submarine submarine)
        => structure != null &&
           !structure.Removed &&
           structure.Submarine == submarine &&
           structure.HasBody &&
           !structure.IsPlatform &&
           !structure.Indestructible &&
           !structure.NoAITarget &&
           structure.MaxHealth > 0f;

    private static bool IsExteriorWaypoint(WayPoint waypoint, Submarine submarine)
        => waypoint != null &&
           !waypoint.Removed &&
           waypoint.Submarine == submarine &&
           waypoint.SpawnType == SpawnType.Path &&
           waypoint.CurrentHull == null;

    private static bool TryGetOutwardNormal(
        Structure structure,
        int sectionIndex,
        IReadOnlyList<WayPoint> exteriorWaypoints,
        out Vector2 outward)
    {
        Vector2 sectionPosition = structure.SectionPosition(sectionIndex, world: true);
        Vector2 tangent;
        if (structure.SectionCount > 1)
        {
            int before = Math.Max(0, sectionIndex - 1);
            int after = Math.Min(structure.SectionCount - 1, sectionIndex + 1);
            tangent = structure.SectionPosition(after, world: true) -
                      structure.SectionPosition(before, world: true);
        }
        else
        {
            tangent = structure.IsHorizontal ? Vector2.UnitX : Vector2.UnitY;
        }
        if (tangent.LengthSquared() < 0.01f) { tangent = Vector2.UnitX; }
        tangent.Normalize();

        Vector2 normal = new(-tangent.Y, tangent.X);
        bool positiveInside = Hull.FindHull(sectionPosition + normal * HullSampleDistance, useWorldCoordinates: true)?.Submarine == structure.Submarine;
        bool negativeInside = Hull.FindHull(sectionPosition - normal * HullSampleDistance, useWorldCoordinates: true)?.Submarine == structure.Submarine;
        if (positiveInside != negativeInside)
        {
            outward = positiveInside ? -normal : normal;
            return true;
        }
        if (positiveInside && negativeInside)
        {
            outward = Vector2.Zero;
            return false;
        }

        // Fully open breaches and unusual structure prefabs can make both hull
        // samples ambiguous. A nearby generated exterior waypoint is a safe
        // fallback because these are generated waypoints on the structure's
        // exterior component and the approach still has to satisfy tool reach.
        WayPoint nearbyExterior = exteriorWaypoints
            .OrderBy(waypoint => Vector2.DistanceSquared(waypoint.WorldPosition, sectionPosition))
            .FirstOrDefault();
        if (nearbyExterior != null &&
            Vector2.DistanceSquared(nearbyExterior.WorldPosition, sectionPosition) <=
            WaypointMatchDistance * WaypointMatchDistance)
        {
            outward = nearbyExterior.WorldPosition - sectionPosition;
            if (outward.LengthSquared() > 1f)
            {
                outward.Normalize();
                return true;
            }
        }

        outward = Vector2.Zero;
        return false;
    }
}
