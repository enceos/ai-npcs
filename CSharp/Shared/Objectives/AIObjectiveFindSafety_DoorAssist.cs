using Barotrauma;
using HarmonyLib;
using MoonSharp.Interpreter;
using System;
using System.Runtime.CompilerServices;

namespace AI_NPCs.Shared.AI.Objectives;

/// <summary>
/// Lets vanilla AIObjectiveFindSafety remain responsible for movement and target
/// selection while dispatching the existing Lua door assistant only while that
/// objective is actively acting. Expensive route/door discovery is cached in Lua.
/// </summary>
public static class AIObjectiveFindSafetyDoorAssistBridge
{
    public const string ImplementationVersion = "find-safety-door-assist-v1-20260827-5s-cache";

    private const float DispatchInterval = 0.5f;

    private sealed class AssistState
    {
        public float Elapsed;
        public bool HasDispatched;
        public string LastError;
    }

    private static readonly ConditionalWeakTable<AIObjectiveFindSafety, AssistState> States = new();

    public static void LogLoaded()
    {
        LuaCsLogger.LogMessage(
            "[AI_NPC FIND_SAFETY/C#/STEP] vanilla AIObjectiveFindSafety door patch active " +
            ImplementationVersion +
            " activeDispatch=0.5s routeDoorControlCache=5.0s");
    }

    public static void Update(AIObjectiveFindSafety objective, float deltaTime)
    {
        if (!HasAuthority() || objective == null) { return; }

        Character character = objective.character;
        if (character == null) { return; }

        AssistState state = States.GetValue(objective, _ => new AssistState());
        if (float.IsFinite(deltaTime) && deltaTime > 0f)
        {
            state.Elapsed += Math.Min(deltaTime, DispatchInterval);
        }

        if (state.HasDispatched && state.Elapsed < DispatchInterval) { return; }
        state.HasDispatched = true;
        state.Elapsed = 0f;

        if (TryCallLua("UpdateFindSafetyDoorAssistFromPatch", character, objective, null, out string error))
        {
            state.LastError = null;
            return;
        }

        if (!string.Equals(state.LastError, error, StringComparison.Ordinal))
        {
            state.LastError = error;
            LuaCsLogger.LogMessage(
                "[AI_NPC FIND_SAFETY/C#/FAIL] active door-assist dispatch failed " +
                ImplementationVersion + " error=" + error);
        }
    }

    public static void Cleanup(AIObjectiveFindSafety objective, string reason)
    {
        if (!HasAuthority() || objective == null || !States.Remove(objective)) { return; }
        Character character = objective.character;
        if (character == null) { return; }

        if (!TryCallLua("StopFindSafetyDoorAssistFromPatch", character, objective, reason, out string error))
        {
            LuaCsLogger.LogMessage(
                "[AI_NPC FIND_SAFETY/C#/FAIL] door-assist cleanup dispatch failed " +
                ImplementationVersion + " reason=" + reason + " error=" + error);
        }
    }

    private static bool TryCallLua(
        string functionName,
        Character character,
        AIObjectiveFindSafety objective,
        string reason,
        out string error)
    {
        error = null;
        try
        {
            LuaCsSetup luaCs = LuaCsSetup.Instance;
            Script lua = luaCs?.Lua;
            if (lua == null)
            {
                error = "Lua runtime unavailable";
                return false;
            }

            DynValue aiNpc = lua.Globals.Get("AI_NPC");
            if (aiNpc.Type != DataType.Table)
            {
                error = "AI_NPC table unavailable";
                return false;
            }

            DynValue orders = aiNpc.Table.Get("Orders");
            if (orders.Type != DataType.Table)
            {
                error = "AI_NPC.Orders table unavailable";
                return false;
            }

            DynValue callback = orders.Table.Get(functionName);
            if (callback.Type != DataType.Function)
            {
                error = "Lua callback unavailable: " + functionName;
                return false;
            }

            if (reason == null)
            {
                luaCs.CallLuaFunction(
                    callback,
                    UserData.Create(character),
                    UserData.Create(objective));
            }
            else
            {
                luaCs.CallLuaFunction(
                    callback,
                    UserData.Create(character),
                    UserData.Create(objective),
                    reason);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return false;
        }
    }

    private static bool HasAuthority()
    {
#if CLIENT
        return GameMain.Client == null;
#else
        return true;
#endif
    }
}

[HarmonyPatch(typeof(AIObjectiveFindSafety), nameof(AIObjectiveFindSafety.Act))]
internal static class AIObjectiveFindSafety_Act_DoorAssistPatch
{
    [HarmonyPostfix]
    private static void Postfix(AIObjectiveFindSafety __instance, float deltaTime)
    {
        AIObjectiveFindSafetyDoorAssistBridge.Update(__instance, deltaTime);
    }
}

[HarmonyPatch(typeof(AIObjectiveFindSafety), nameof(AIObjectiveFindSafety.Reset))]
internal static class AIObjectiveFindSafety_Reset_DoorAssistPatch
{
    [HarmonyPrefix]
    private static void Prefix(AIObjectiveFindSafety __instance)
    {
        AIObjectiveFindSafetyDoorAssistBridge.Cleanup(__instance, "objective reset");
    }
}

[HarmonyPatch(typeof(AIObjective), nameof(AIObjective.OnDeselected))]
internal static class AIObjectiveFindSafety_Deselected_DoorAssistPatch
{
    [HarmonyPrefix]
    private static void Prefix(AIObjective __instance)
    {
        if (__instance is AIObjectiveFindSafety findSafety)
        {
            AIObjectiveFindSafetyDoorAssistBridge.Cleanup(findSafety, "objective deselected");
        }
    }
}
