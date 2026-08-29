using Barotrauma;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace AI_NPCs;

internal static partial class AINPCsExtraOrders
{
	internal const int DefaultOrderCapacity = 3;
	internal const int ExpandedOrderCapacity = 6;

	private const string PatchOwnerId = Plugin.ModIdentifier + ".ExtraOrders";
	private static readonly MethodInfo ManualPriorityGetter = AccessTools.PropertyGetter(typeof(CharacterInfo), nameof(CharacterInfo.HighestManualOrderPriority));
	private static readonly MethodInfo CapacityResolverMethod = AccessTools.Method(typeof(AINPCsExtraOrders), nameof(ResolveOrderCapacity));
	private static readonly MethodInfo AssignManualPriorityMethod = AccessTools.Method(typeof(Order), nameof(Order.WithManualPriority), new[] { typeof(int) });
	private static readonly List<MethodBase> compatibilityTargets = new();
	private static readonly HashSet<MethodBase> capacityCallSites = new();

	private static Harmony patchSet;
	private static bool isInitialized;
	private static bool isEnabled;
	private static bool blockedByCompatibility;

	internal static void EnableAutomatically()
	{
		if (isInitialized) { return; }
		isInitialized = true;
		blockedByCompatibility = false;

		try
		{
			CollectOrderCompatibilityTargets();
			CollectClientCompatibilityTargets(compatibilityTargets);
			if (TryFindCompetingOrderPatch(out string conflict))
			{
				blockedByCompatibility = true;
				LuaCsLogger.LogMessage("[AI_NPC ExtraOrders/COMPAT] disabled before activation: " + conflict);
				return;
			}

			patchSet = new Harmony(PatchOwnerId);
			InstallSharedCapacityPatches();
			InstallClientIconPatches();
			isEnabled = true;
			LuaCsLogger.LogMessage("[AI_NPC ExtraOrders/STEP] automatic six-order support active");
		}
		catch (Exception ex)
		{
			isEnabled = false;
			blockedByCompatibility = true;
			try { patchSet?.UnpatchSelf(); } catch { }
			patchSet = null;
			LuaCsLogger.LogMessage("[AI_NPC ExtraOrders/FAIL] activation failed; default order behavior retained: " + ex.Message);
		}
	}

	internal static void Shutdown()
	{
		if (!isInitialized) { return; }
		DisposeClientIconLayouts(isEnabled && !blockedByCompatibility);
		try { patchSet?.UnpatchSelf(); } catch { }
		patchSet = null;
		isEnabled = false;
		isInitialized = false;
		compatibilityTargets.Clear();
		capacityCallSites.Clear();
	}

	public static int ResolveOrderCapacity()
	{
		return isEnabled ? ExpandedOrderCapacity : DefaultOrderCapacity;
	}

	private static void OverrideManualPriorityCeiling(ref int __result)
	{
		if (isEnabled)
		{
			__result = ExpandedOrderCapacity;
		}
	}

	private static void CollectOrderCompatibilityTargets()
	{
		AddOrderCompatibilityTarget(ManualPriorityGetter);
		AddOrderCompatibilityTarget(AccessTools.Method(typeof(CharacterInfo), nameof(CharacterInfo.GetManualOrderPriority), new[] { typeof(Order) }));
		AddOrderCompatibilityTarget(AccessTools.Method(typeof(AIObjectiveManager), nameof(AIObjectiveManager.GetOrderPriority), new[] { typeof(AIObjective) }));
	}

	private static void InstallSharedCapacityPatches()
	{
		RequireTarget(ManualPriorityGetter, "CharacterInfo.HighestManualOrderPriority");
		patchSet.Patch(ManualPriorityGetter,
			postfix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(OverrideManualPriorityCeiling)));

		PatchCapacityReferences(AccessTools.Method(typeof(CharacterInfo), nameof(CharacterInfo.GetManualOrderPriority), new[] { typeof(Order) }), required: true);
		PatchCapacityReferences(AccessTools.Method(typeof(AIObjectiveManager), nameof(AIObjectiveManager.GetOrderPriority), new[] { typeof(AIObjective) }), required: true);
		PatchCapacityReferences(AccessTools.Method(typeof(Character), "ChangeTeam", new[] { typeof(CharacterTeamType) }));
		PatchCapacityReferences(AccessTools.Method(typeof(Character), "UpdateTeam", Type.EmptyTypes));
		PatchCapacityReferences(AccessTools.Method(typeof(HumanAIController), "ReportProblems", Type.EmptyTypes));
		PatchCapacityReferences(AccessTools.Method(typeof(CrewManager), "SaveActiveOrders", new[] { typeof(System.Xml.Linq.XElement) }));
		PatchCapacityReferences(AccessTools.Method(typeof(ShipIssueWorker), "SetOrder", new[] { typeof(Character) }));
		PatchCapacityReferences(AccessTools.Method(typeof(AbandonedOutpostMission), "LoadHuman", new[] { typeof(HumanPrefab), typeof(System.Xml.Linq.XElement), typeof(Submarine) }));

		MethodInfo shipCommandUpdate = AccessTools.Method(typeof(ShipCommandManager), "UpdateCommandDecision", new[] { typeof(float) });
		if (shipCommandUpdate != null)
		{
			patchSet.Patch(shipCommandUpdate,
				transpiler: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(RewriteShipCommandPriority)));
		}

#if SERVER
		PatchCapacityReferences(AccessTools.Method(typeof(CombatMission), "CheckTeamCharacters", Type.EmptyTypes));
#endif
	}

	internal static void PatchCapacityReferences(MethodBase method, bool required = false)
	{
		if (method == null)
		{
			if (required) { throw new MissingMethodException("A required extra-order call site was not found."); }
			return;
		}
		if (!capacityCallSites.Add(method)) { return; }
		patchSet.Patch(method,
			transpiler: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(RewriteManualPriorityReferences)));
	}

	private static IEnumerable<CodeInstruction> RewriteManualPriorityReferences(IEnumerable<CodeInstruction> instructions)
	{
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(ManualPriorityGetter))
			{
				yield return CreateCapacityResolverCall(instruction);
			}
			else
			{
				yield return instruction;
			}
		}
	}

	private static IEnumerable<CodeInstruction> RewriteShipCommandPriority(IEnumerable<CodeInstruction> instructions)
	{
		List<CodeInstruction> list = instructions.ToList();
		for (int i = 0; i < list.Count; i++)
		{
			if (LoadsDefaultCapacity(list[i]) && i + 1 < list.Count && list[i + 1].Calls(AssignManualPriorityMethod))
			{
				list[i] = CreateCapacityResolverCall(list[i]);
			}
			else if (list[i].Calls(ManualPriorityGetter))
			{
				list[i] = CreateCapacityResolverCall(list[i]);
			}
		}
		return list;
	}

	internal static CodeInstruction CreateCapacityResolverCall(CodeInstruction source)
	{
		var replacement = new CodeInstruction(OpCodes.Call, CapacityResolverMethod);
		replacement.labels.AddRange(source.labels);
		replacement.blocks.AddRange(source.blocks);
		return replacement;
	}

	internal static bool LoadsDefaultCapacity(CodeInstruction instruction)
	{
		if (instruction.opcode == OpCodes.Ldc_I4_3) { return true; }
		if (instruction.opcode == OpCodes.Ldc_I4 && instruction.operand is int value) { return value == DefaultOrderCapacity; }
		if (instruction.opcode == OpCodes.Ldc_I4_S && instruction.operand is sbyte shortValue) { return shortValue == DefaultOrderCapacity; }
		return false;
	}

	private static void RunSceneCompatibilityCheck()
	{
		if (!isEnabled) { return; }
		if (TryFindCompetingOrderPatch(out string conflict))
		{
			DisableForCompatibilityConflict(conflict);
			return;
		}
		CheckClientIconCompatibility();
	}

	private static bool TryFindCompetingOrderPatch(out string conflict)
	{
		foreach (MethodBase method in compatibilityTargets)
		{
			Patches patches = Harmony.GetPatchInfo(method);
			if (patches == null) { continue; }
			foreach (string owner in patches.Owners)
			{
				if (IsOwnedPatch(owner)) { continue; }
				conflict = "foreign Harmony owner '" + owner + "' patches " + DescribePatchTarget(method);
				return true;
			}
		}
		conflict = null;
		return false;
	}

	internal static void DisableForCompatibilityConflict(string reason)
	{
		if (!isEnabled) { return; }
		isEnabled = false;
		blockedByCompatibility = true;
		try { patchSet?.UnpatchSelf(); } catch (Exception ex)
		{
			LuaCsLogger.LogMessage("[AI_NPC ExtraOrders/FAIL] compatibility unpatch failed: " + ex.Message);
		}
		patchSet = null;
		LuaCsLogger.LogMessage("[AI_NPC ExtraOrders/COMPAT] disabled automatically: " + reason);
	}

	internal static bool IsEnabled => isEnabled;

	private static void AddOrderCompatibilityTarget(MethodBase method)
	{
		if (method != null && !compatibilityTargets.Contains(method))
		{
			compatibilityTargets.Add(method);
		}
	}

	internal static void AddClientCompatibilityTarget(List<MethodBase> targets, MethodBase method)
	{
		if (method != null && !targets.Contains(method))
		{
			targets.Add(method);
		}
	}

	private static bool IsOwnedPatch(string owner) =>
		string.Equals(owner, PatchOwnerId, StringComparison.Ordinal);

	private static string DescribePatchTarget(MethodBase method) =>
		(method.DeclaringType?.FullName ?? "<unknown>") + "." + method.Name;

	private static void RequireTarget(MethodBase method, string name)
	{
		if (method == null) { throw new MissingMethodException(name); }
	}

	static partial void CollectClientCompatibilityTargets(List<MethodBase> targets);
	static partial void InstallClientIconPatches();
	static partial void CheckClientIconCompatibility();
	static partial void DisposeClientIconLayouts(bool restoreOwnedLayouts);
}
