using Barotrauma;
using HarmonyLib;
using System.Globalization;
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
				aiObjective = new AIObjectiveChatCommands(__instance.character, __instance, priorityModifier);
				break;
			}
			case "mine_ore": {
				aiObjective = new AIObjectiveMineNearbyOre(__instance.character, __instance, priorityModifier);
				break;
			}
			case "gather": {
				aiObjective = new AIObjectiveGatherNearby(__instance.character, __instance, priorityModifier);
				break;
			}
			case "hunt": {
				float searchRadius = AIObjectiveHunt.DefaultSearchRadius;
				AIObjectiveHunt.HuntMode mode = AIObjectiveHunt.HuntMode.Roaming;
				ushort guardedTargetId = 0;
				string option = order.Option.IsEmpty ? string.Empty : order.Option.Value;
				string[] parts = option.Split(':');
				if (parts.Length >= 3 && parts[0].Equals("guard", System.StringComparison.OrdinalIgnoreCase)) {
					mode = AIObjectiveHunt.HuntMode.Guard;
					ushort.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out guardedTargetId);
					option = parts[2];
				}
				if (float.TryParse(option, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedRadius) &&
					float.IsFinite(parsedRadius) && parsedRadius >= 0f) { searchRadius = parsedRadius; }
				aiObjective = new AIObjectiveHunt(__instance.character, __instance, priorityModifier, searchRadius, mode, guardedTargetId);
				break;
			}
			case "hold_position": {
				float searchRadius = 0f;
				if (!order.Option.IsEmpty &&
					float.TryParse(order.Option.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedRadius) &&
					float.IsFinite(parsedRadius) && parsedRadius >= 0f) { searchRadius = parsedRadius; }
				aiObjective = new AIObjectiveHunt(__instance.character, __instance, priorityModifier, searchRadius, AIObjectiveHunt.HuntMode.HoldPosition);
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
