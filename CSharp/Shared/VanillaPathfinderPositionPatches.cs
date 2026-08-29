using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System;
using System.Collections;
using System.Linq;
using System.Reflection;

namespace AI_NPCs;

/// <summary>
/// Runtime equivalents of the two Barotrauma 1.13.4.0 PathNode-position source
/// patches shipped in the investigation bundles. The vanilla assembly is never
/// modified: Harmony invokes this prefix before the public PathFinder.FindPath
/// overload and the original method then runs normally.
/// </summary>
[HarmonyPatch]
internal static class VanillaPathfinderPositionPatches
{
    private const string FlipXInvalidationConfigKey =
        "DebugFlipXPathFinderCacheInvalidationPatch";
    private const string LiveWaypointConfigKey =
        "DebugPathNodeLiveWaypointPositionPatch";

    private static MethodBase findPathMethod;
    private static FieldInfo pathFinderNodesField;
    private static FieldInfo pathNodeWaypointField;
    private static FieldInfo pathNodePositionField;
    private static FieldInfo pathNodeConnectionsField;
    private static FieldInfo pathNodeDistancesField;

    private static bool runtimeDisabled;
    private static bool failureLogged;
    private static bool togglesInitialized;
    private static bool flipXInvalidationEnabled;
    private static bool liveWaypointPositionEnabled;
    private static double nextToggleRefreshAt;

    [HarmonyPrepare]
    private static bool Prepare()
    {
        try
        {
            Type pathFinderType = AccessTools.TypeByName("Barotrauma.PathFinder");
            Type pathNodeType = AccessTools.TypeByName("Barotrauma.PathNode");
            if (pathFinderType == null || pathNodeType == null)
            {
                LogFailureOnce("Barotrauma.PathFinder or Barotrauma.PathNode was not found");
                return false;
            }

            pathFinderNodesField = AccessTools.Field(pathFinderType, "nodes");
            pathNodeWaypointField = AccessTools.Field(pathNodeType, "Waypoint");
            pathNodePositionField = AccessTools.Field(pathNodeType, "Position");
            pathNodeConnectionsField = AccessTools.Field(pathNodeType, "connections");
            pathNodeDistancesField = AccessTools.Field(pathNodeType, "distances");
            findPathMethod = AccessTools.GetDeclaredMethods(pathFinderType)
                .FirstOrDefault(method =>
                    method.Name == "FindPath" &&
                    method.GetParameters().Length == 10 &&
                    method.GetParameters()[0].ParameterType == typeof(Vector2) &&
                    method.GetParameters()[1].ParameterType == typeof(Vector2));

            if (findPathMethod == null ||
                pathFinderNodesField == null ||
                pathNodeWaypointField == null ||
                pathNodePositionField == null ||
                pathNodeConnectionsField == null ||
                pathNodeDistancesField == null)
            {
                LogFailureOnce("the Barotrauma 1.13.4.0 PathFinder layout did not match the runtime patch");
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            LogFailureOnce("patch discovery failed: " + ex.Message);
            return false;
        }
    }

    [HarmonyTargetMethod]
    private static MethodBase TargetMethod() => findPathMethod;

    [HarmonyPrefix]
    private static void Prefix(object __instance)
    {
        if (runtimeDisabled || __instance == null) { return; }

        try
        {
            RefreshTogglesIfDue();
            if (!flipXInvalidationEnabled && !liveWaypointPositionEnabled) { return; }

            IList nodes = pathFinderNodesField.GetValue(__instance) as IList;
            if (nodes == null) { return; }

            int refreshedNodes = RefreshCachedPositions(nodes);
            if (refreshedNodes == 0) { return; }

            int refreshedEdges = 0;
            if (flipXInvalidationEnabled)
            {
                refreshedEdges = RefreshCachedEdgeDistances(nodes);
            }

            LuaCsLogger.LogMessage(
                "[AI_NPC Pathfinder Patches/C#/STEP] refreshed cached PathNode coordinates " +
                "mode=" + ActiveModeText() +
                " nodes=" + refreshedNodes +
                " edges=" + refreshedEdges);
        }
        catch (Exception ex)
        {
            runtimeDisabled = true;
            LogFailureOnce("runtime refresh failed; both pathfinder patches were disabled: " + ex.Message);
        }
    }

    private static int RefreshCachedPositions(IList nodes)
    {
        int refreshed = 0;
        for (int index = 0; index < nodes.Count; index++)
        {
            object node = nodes[index];
            if (node == null) { continue; }
            WayPoint waypoint = pathNodeWaypointField.GetValue(node) as WayPoint;
            if (waypoint == null) { continue; }

            object cachedValue = pathNodePositionField.GetValue(node);
            if (!(cachedValue is Vector2 cachedPosition)) { continue; }

            Vector2 livePosition = waypoint.SimPosition;
            if (cachedPosition.X == livePosition.X && cachedPosition.Y == livePosition.Y)
            {
                continue;
            }

            // PathNode.Position is readonly in vanilla 1.13.4.0. Instance readonly
            // fields remain writable through FieldInfo, which was verified against
            // the installed Barotrauma.dll before this patch was authored.
            pathNodePositionField.SetValue(node, livePosition);
            refreshed++;
        }
        return refreshed;
    }

    private static int RefreshCachedEdgeDistances(IList nodes)
    {
        int refreshed = 0;
        for (int nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
        {
            object node = nodes[nodeIndex];
            if (!TryGetCachedPosition(node, out Vector2 sourcePosition)) { continue; }

            IList connections = pathNodeConnectionsField.GetValue(node) as IList;
            IList distances = pathNodeDistancesField.GetValue(node) as IList;
            if (connections == null || distances == null) { continue; }

            int count = Math.Min(connections.Count, distances.Count);
            for (int index = 0; index < count; index++)
            {
                object connectedNode = connections[index];
                if (!TryGetCachedPosition(connectedNode, out Vector2 targetPosition)) { continue; }
                distances[index] = Vector2.Distance(sourcePosition, targetPosition);
                refreshed++;
            }
        }
        return refreshed;
    }

    private static bool TryGetCachedPosition(object node, out Vector2 position)
    {
        position = Vector2.Zero;
        if (node == null) { return false; }
        object value = pathNodePositionField.GetValue(node);
        if (!(value is Vector2 vector)) { return false; }
        position = vector;
        return true;
    }

    private static void RefreshTogglesIfDue()
    {
        double now = Timing.TotalTime;
        if (togglesInitialized && now < nextToggleRefreshAt) { return; }
        nextToggleRefreshAt = now + 1.0;

        bool newFlipXInvalidation =
            Plugin.IsLuaBooleanConfigEnabled(FlipXInvalidationConfigKey);
        bool newLiveWaypointPosition =
            Plugin.IsLuaBooleanConfigEnabled(LiveWaypointConfigKey);
        bool changed = togglesInitialized &&
            (newFlipXInvalidation != flipXInvalidationEnabled ||
             newLiveWaypointPosition != liveWaypointPositionEnabled);

        flipXInvalidationEnabled = newFlipXInvalidation;
        liveWaypointPositionEnabled = newLiveWaypointPosition;
        if (changed || (!togglesInitialized &&
            (flipXInvalidationEnabled || liveWaypointPositionEnabled)))
        {
            LuaCsLogger.LogMessage(
                "[AI_NPC Pathfinder Patches/C#/STEP] runtime toggle state " +
                "FlipXCacheInvalidation=" + flipXInvalidationEnabled +
                " LiveWaypointPosition=" + liveWaypointPositionEnabled +
                " activeMode=" + ActiveModeText());
        }
        togglesInitialized = true;
    }

    private static string ActiveModeText()
    {
        if (flipXInvalidationEnabled && liveWaypointPositionEnabled)
        {
            return "flipx-cache-invalidation (live toggle also enabled)";
        }
        if (flipXInvalidationEnabled) { return "flipx-cache-invalidation"; }
        if (liveWaypointPositionEnabled) { return "live-waypoint-position"; }
        return "off";
    }

    private static void LogFailureOnce(string message)
    {
        if (failureLogged) { return; }
        failureLogged = true;
        LuaCsLogger.LogMessage("[AI_NPC Pathfinder Patches/C#/FAIL] " + message);
    }
}
