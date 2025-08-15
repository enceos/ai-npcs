using Barotrauma;
using HarmonyLib;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
namespace AI_NPCs.Shared.AI.Objectives;

[HarmonyPatch(typeof(AIObjectiveManager), nameof(AIObjectiveManager.CreateObjective))]

public class AIObjectiveManager_CreateObjective {

	static void Postfix(AIObjectiveManager __instance, ref AIObjective? __result, Order order, float priorityModifier = 1f) {
		// Look for orders from this mod.
		AIObjective? aiObjective = null;
		switch (order.Identifier.Value.ToLowerInvariant()) {
			case "chat_commands": {
				//LuaCsLogger.LogMessage($"Creating AIObjectiveChatCommands");
				aiObjective = new AIObjectiveChatCommands(__instance.character, __instance, priorityModifier);
				break;
			}
		}
		if (aiObjective != null) {
			aiObjective.Identifier = order.Identifier;
			aiObjective.IgnoreAtOutpost = false;
			__result = aiObjective;
		}
	}

}
