using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace AI_NPCs;

internal static partial class AINPCsExtraOrders
{
	private const string LayoutMarker = "AI_NPCs.ExtraOrders.IconLayout.v1";
	private const string SceneCheckCoroutine = "AI_NPCs.ExtraOrders.SceneCheck";
	private const int DefaultIconSpacing = 2;
	private const int CompactIconSpacing = 1;

	private static readonly FieldInfo CrewRosterField = AccessTools.Field(typeof(CrewManager), "crewList");
	private static readonly MethodInfo CurrentIconsGetter = AccessTools.Method(typeof(CrewManager), "GetCurrentOrderIconList", new[] { typeof(GUIComponent) });
	private static readonly MethodInfo PreviousIconsGetter = AccessTools.Method(typeof(CrewManager), "GetPreviousOrderIconGroup", new[] { typeof(GUIComponent) });
	private static readonly List<OwnedLayout> ownedLayouts = new();
	private static WeakReference<GUIListBox> unclippedCrewRoster;
	private static bool originalCrewRosterClipping;

	private static MethodInfo currentIconInsertionTarget;
	private static MethodInfo previousIconInsertionTarget;

	private sealed class OwnedLayout
	{
		internal readonly WeakReference<GUIListBox> List;
		internal readonly Point OriginalParentSize;
		internal readonly int OriginalSpacing;
		internal readonly object OriginalUserData;
		internal readonly Point? OriginalCurrentTaskOffset;
		internal readonly int? OriginalCurrentTaskRowX;
		internal int AppliedParentWidth;
		internal int AppliedSpacing;
		internal Point? AppliedCurrentTaskOffset;

		internal OwnedLayout(GUIListBox list, Point originalParentSize, int originalSpacing, object originalUserData,
			Point? originalCurrentTaskOffset, int? originalCurrentTaskRowX)
		{
			List = new WeakReference<GUIListBox>(list);
			OriginalParentSize = originalParentSize;
			OriginalSpacing = originalSpacing;
			OriginalUserData = originalUserData;
			OriginalCurrentTaskOffset = originalCurrentTaskOffset;
			OriginalCurrentTaskRowX = originalCurrentTaskRowX;
			AppliedCurrentTaskOffset = originalCurrentTaskOffset;
		}
	}

	private static object CreateLayoutMarker(OwnedLayout state) => new object[]
	{
		LayoutMarker,
		state.OriginalParentSize,
		state.OriginalSpacing,
		state.OriginalCurrentTaskOffset,
		state.OriginalCurrentTaskRowX
	};

	private static bool TryReadLayoutMarker(object value, out Point originalParentSize, out int originalSpacing,
		out Point? originalCurrentTaskOffset, out int? originalCurrentTaskRowX)
	{
		originalParentSize = Point.Zero;
		originalSpacing = DefaultIconSpacing;
		originalCurrentTaskOffset = null;
		originalCurrentTaskRowX = null;
		if (value is not object[] data || data.Length < 5 || !Equals(data[0], LayoutMarker) ||
			data[1] is not Point storedSize || data[2] is not int storedSpacing)
		{
			return false;
		}
		originalParentSize = storedSize;
		originalSpacing = storedSpacing;
		originalCurrentTaskOffset = data[3] is Point storedOffset ? storedOffset : null;
		originalCurrentTaskRowX = data[4] is int storedRowX ? storedRowX : null;
		return true;
	}

	private static bool IsOwnedLayoutMarker(object value) =>
		Equals(value, LayoutMarker) ||
		TryReadLayoutMarker(value, out _, out _, out _, out _);

	static partial void CollectClientCompatibilityTargets(List<MethodBase> targets)
	{
		currentIconInsertionTarget = AccessTools.Method(typeof(CrewManager), "AddCurrentOrderIcon", new[] { typeof(Character), typeof(Order) });
		previousIconInsertionTarget = AccessTools.Method(typeof(CrewManager), "AddPreviousOrderIcon", new[] { typeof(Character), typeof(GUIComponent), typeof(Order) });

		AddClientCompatibilityTarget(targets, currentIconInsertionTarget);
		AddClientCompatibilityTarget(targets, previousIconInsertionTarget);
		AddClientCompatibilityTarget(targets, AccessTools.Method(typeof(CrewManager), "OnOrdersRearranged", new[] { typeof(GUIListBox), typeof(object) }));
		AddClientCompatibilityTarget(targets, AccessTools.Method(typeof(CrewManager), "CreateOrder", new[] { typeof(OrderPrefab), typeof(Hull) }));
	}

	static partial void InstallClientIconPatches()
	{
		if (currentIconInsertionTarget == null || previousIconInsertionTarget == null || CrewRosterField == null ||
			CurrentIconsGetter == null || PreviousIconsGetter == null)
		{
			throw new MissingMethodException("The current CrewManager order-icon layout could not be located.");
		}

		patchSet.Patch(currentIconInsertionTarget,
			prefix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(PrepareCurrentIconLayout)),
			postfix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(FinalizeCurrentIconLayout)),
			transpiler: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(RewriteCurrentIconCapacity)));

		patchSet.Patch(previousIconInsertionTarget,
			prefix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(PreparePreviousIconLayout)),
			postfix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(FinalizePreviousIconLayout)),
			transpiler: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(RewritePreviousIconCapacity)));

		MethodInfo componentRemoveChild = AccessTools.Method(typeof(GUIComponent), nameof(GUIComponent.RemoveChild), new[] { typeof(GUIComponent) });
		MethodInfo listRemoveChild = AccessTools.Method(typeof(GUIListBox), nameof(GUIListBox.RemoveChild), new[] { typeof(GUIComponent) });
		if (componentRemoveChild == null || listRemoveChild == null)
		{
			throw new MissingMethodException("The GUI order-icon removal hooks could not be located.");
		}
		patchSet.Patch(componentRemoveChild,
			postfix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(RefreshLayoutAfterIconRemoval)));
		patchSet.Patch(listRemoveChild,
			postfix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(RefreshLayoutAfterIconRemoval)));

		MethodInfo startRound = AccessTools.Method(typeof(GameSession), nameof(GameSession.StartRound),
			new[] { typeof(LevelData), typeof(bool), typeof(SubmarineInfo), typeof(SubmarineInfo) });
		if (startRound == null)
		{
			throw new MissingMethodException("GameSession.StartRound(LevelData, bool, SubmarineInfo, SubmarineInfo)");
		}
		patchSet.Patch(startRound,
			postfix: new HarmonyMethod(typeof(AINPCsExtraOrders), nameof(ScheduleSceneCompatibilityCheck)));

		PatchCapacityReferences(AccessTools.Method(typeof(CrewManager), "GetManualOrderPriority", new[] { typeof(Character), typeof(Order) }));
		PatchCapacityReferences(AccessTools.Method(typeof(CrewManager), "CreateOrder", new[] { typeof(OrderPrefab), typeof(Hull) }));
		PatchCapacityReferences(AccessTools.Method(typeof(CrewManager), "OnOrdersRearranged", new[] { typeof(GUIListBox), typeof(object) }));
		PatchCapacityReferences(AccessTools.Method(typeof(HintManager), "OnStartedControlling", Type.EmptyTypes));
	}

	static partial void CheckClientIconCompatibility()
	{
		try
		{
			CrewManager manager = GameMain.GameSession?.CrewManager;
			if (manager == null || CrewRosterField.GetValue(manager) is not GUIListBox crewList) { return; }

			foreach (GUIComponent characterComponent in crewList.Content.Children)
			{
				if (!TryResolveIconContainers(manager, characterComponent, out GUIListBox currentList, out GUILayoutGroup previousGroup)) { continue; }
				if (!ValidateCharacterOrderLayout(currentList, previousGroup, out string conflict))
				{
					DisableForCompatibilityConflict(conflict);
					return;
				}
			}
		}
		catch (Exception ex)
		{
			DisableForCompatibilityConflict("order-icon compatibility check failed: " + ex.Message);
		}
	}

	static partial void DisposeClientIconLayouts(bool restoreOwnedLayouts)
	{
		if (restoreOwnedLayouts)
		{
			RestoreOriginalLayouts();
		}
		RestoreCrewRosterClipping();
		ownedLayouts.Clear();
	}

	private static IEnumerable<CodeInstruction> RewriteCurrentIconCapacity(IEnumerable<CodeInstruction> instructions)
	{
		return RewriteIconCapacity(instructions, "CrewManager.AddCurrentOrderIcon");
	}

	private static IEnumerable<CodeInstruction> RewritePreviousIconCapacity(IEnumerable<CodeInstruction> instructions)
	{
		return RewriteIconCapacity(instructions, "CrewManager.AddPreviousOrderIcon");
	}

	private static IEnumerable<CodeInstruction> RewriteIconCapacity(IEnumerable<CodeInstruction> instructions, string methodName)
	{
		bool replacedLimit = false;
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.Calls(ManualPriorityGetter))
			{
				yield return CreateCapacityResolverCall(instruction);
			}
			else if (!replacedLimit && LoadsDefaultCapacity(instruction))
			{
				replacedLimit = true;
				yield return CreateCapacityResolverCall(instruction);
			}
			else
			{
				yield return instruction;
			}
		}
		if (!replacedLimit)
		{
			throw new InvalidOperationException(methodName + " no longer contains the expected vanilla three-icon limit.");
		}
	}

	private static void PrepareCurrentIconLayout(CrewManager __instance, Character character)
	{
		PrepareCharacterOrderLayout(__instance, character, null);
	}

	private static void ScheduleSceneCompatibilityCheck()
	{
		CoroutineManager.StartCoroutine(RunSceneCompatibilityCheckNextFrame(), SceneCheckCoroutine);
	}

	private static IEnumerable<CoroutineStatus> RunSceneCompatibilityCheckNextFrame()
	{
		yield return CoroutineStatus.Running;
		RunSceneCompatibilityCheck();
	}

	private static void FinalizeCurrentIconLayout(CrewManager __instance, Character character)
	{
		FinalizeCharacterOrderLayout(__instance, character, null);
	}

	private static void PreparePreviousIconLayout(CrewManager __instance, Character character, GUIComponent characterComponent)
	{
		PrepareCharacterOrderLayout(__instance, character, characterComponent);
	}

	private static void FinalizePreviousIconLayout(CrewManager __instance, Character character, GUIComponent characterComponent)
	{
		FinalizeCharacterOrderLayout(__instance, character, characterComponent);
	}

	private static void RefreshLayoutAfterIconRemoval(GUIComponent __instance)
	{
		if (!IsEnabled) { return; }
		for (int i = ownedLayouts.Count - 1; i >= 0; i--)
		{
			OwnedLayout state = ownedLayouts[i];
			if (!state.List.TryGetTarget(out GUIListBox currentList))
			{
				ownedLayouts.RemoveAt(i);
				continue;
			}
			if (currentList.Parent is not GUILayoutGroup parent || FindPreviousIconGroup(currentList) is not GUILayoutGroup previousGroup) { continue; }
			if (!ReferenceEquals(__instance, currentList) && !ReferenceEquals(__instance, previousGroup)) { continue; }
			ApplySixOrderGeometry(currentList, previousGroup, parent, state);
			return;
		}
	}

	private static void PrepareCharacterOrderLayout(CrewManager manager, Character character, GUIComponent characterComponent)
	{
		if (!IsEnabled) { return; }
		try
		{
			characterComponent ??= FindCrewEntry(manager, character);
			if (!TryResolveIconContainers(manager, characterComponent, out GUIListBox currentList, out GUILayoutGroup previousGroup)) { return; }
			if (currentList.Parent is not GUILayoutGroup parent) { return; }

			OwnedLayout state = FindOwnedLayout(currentList);
			if (state == null)
			{
				if (IsOwnedLayoutMarker(parent.UserData))
				{
					if (!MatchesExpandedLayout(parent, currentList))
					{
						DisableForCompatibilityConflict("the marked order-icon layout was changed by another mod");
						return;
					}
					state = RestoreLayoutStateFromMarker(currentList, parent);
					parent.UserData = CreateLayoutMarker(state);
				}
				else
				{
					if (parent.UserData != null || !MatchesDefaultLayout(parent, currentList, previousGroup))
					{
						DisableForCompatibilityConflict("another mod already controls order-icon size or spacing");
						return;
					}
					RecalculateOrderLayout(parent, previousGroup);
					state = new OwnedLayout(currentList, parent.RectTransform.NonScaledSize, currentList.Spacing, parent.UserData,
						CaptureCurrentTaskOffset(currentList), CaptureCurrentTaskRowX(currentList));
					int scaledWidth = Math.Max(1, (int)(parent.Rect.Width * ((float)ExpandedOrderCapacity / DefaultOrderCapacity)));
					parent.RectTransform.NonScaledSize = new Point(scaledWidth, parent.Rect.Height);
					currentList.Spacing = CompactIconSpacing;
					parent.UserData = CreateLayoutMarker(state);
				}
				ownedLayouts.Add(state);
			}

			AllowCurrentTaskOverflow(manager);
			ApplySixOrderGeometry(currentList, previousGroup, parent, state);
		}
		catch (Exception ex)
		{
			DisableForCompatibilityConflict("failed to prepare the six-order icon layout: " + ex.Message);
		}
	}

	private static void FinalizeCharacterOrderLayout(CrewManager manager, Character character, GUIComponent characterComponent)
	{
		if (!IsEnabled) { return; }
		try
		{
			characterComponent ??= FindCrewEntry(manager, character);
			if (!TryResolveIconContainers(manager, characterComponent, out GUIListBox currentList, out GUILayoutGroup previousGroup)) { return; }
			if (currentList.Parent is not GUILayoutGroup parent) { return; }
			OwnedLayout state = FindOwnedLayout(currentList);
			if (state != null)
			{
				ApplySixOrderGeometry(currentList, previousGroup, parent, state);
			}
		}
		catch (Exception ex)
		{
			DisableForCompatibilityConflict("failed to normalize the six-order icon layout: " + ex.Message);
		}
	}

	private static void ApplySixOrderGeometry(GUIListBox currentList, GUILayoutGroup previousGroup, GUILayoutGroup parent, OwnedLayout state)
	{
		float nodeWidth = CalculateIconWidth(parent, currentList.Spacing, ExpandedOrderCapacity);
		int width = Math.Max(1, (int)nodeWidth);

		foreach (GUIComponent icon in currentList.Content.Children)
		{
			SetWidth(icon, width);
			GUIComponent glow = icon.GetChildByUserData("glow");
			if (glow != null)
			{
				SetWidth(glow, Math.Max(1, (int)(1.5f * nodeWidth)));
			}
		}
		foreach (GUIComponent icon in previousGroup.Children)
		{
			SetWidth(icon, width);
		}

		int currentIconCount = currentList.Content.CountChildren;
		int occupiedIconCount = currentIconCount + previousGroup.CountChildren;
		float listWidth = ((float)currentIconCount / ExpandedOrderCapacity) * parent.Rect.Width + currentIconCount * currentList.Spacing;
		Point listSize = currentList.RectTransform.NonScaledSize;
		currentList.RectTransform.NonScaledSize = new Point(Math.Max(0, (int)listWidth), listSize.Y);
		RecalculateOrderLayout(parent, previousGroup);
		PositionCurrentTaskIcon(currentList, occupiedIconCount, nodeWidth, state);

		state.AppliedParentWidth = parent.Rect.Width;
		state.AppliedSpacing = currentList.Spacing;
	}

	private static void RecalculateOrderLayout(GUILayoutGroup orderGroup, GUILayoutGroup previousGroup = null)
	{
		orderGroup.Recalculate();
		previousGroup?.Recalculate();
		if (orderGroup.Parent is GUILayoutGroup crewEntryLayout) { crewEntryLayout.Recalculate(); }
	}

	private static OwnedLayout RestoreLayoutStateFromMarker(GUIListBox currentList, GUILayoutGroup parent)
	{
		if (TryReadLayoutMarker(parent.UserData, out Point originalSize, out int originalSpacing,
			out Point? originalOffset, out int? originalRowX))
		{
			return new OwnedLayout(currentList, originalSize, originalSpacing, null, originalOffset, originalRowX)
			{
				AppliedParentWidth = parent.Rect.Width,
				AppliedSpacing = currentList.Spacing,
				AppliedCurrentTaskOffset = CaptureCurrentTaskOffset(currentList)
			};
		}

		Point expandedSize = parent.RectTransform.NonScaledSize;
		int expandedSpacing = currentList.Spacing;
		Point? expandedOffset = CaptureCurrentTaskOffset(currentList);
		Point recoveredOriginalSize = expandedSize;
		recoveredOriginalSize.X = Math.Max(1, recoveredOriginalSize.X / 2);
		int recoveredOriginalSpacing = Math.Max(DefaultIconSpacing, expandedSpacing * 2);

		parent.RectTransform.NonScaledSize = recoveredOriginalSize;
		currentList.Spacing = recoveredOriginalSpacing;
		if (GetCurrentTaskIcon(currentList) is GUIComponent currentTaskIcon)
		{
			currentTaskIcon.RectTransform.AbsoluteOffset = Point.Zero;
		}
		RecalculateOrderLayout(parent, FindPreviousIconGroup(currentList));
		int? recoveredOriginalRowX = CaptureCurrentTaskRowX(currentList);

		parent.RectTransform.NonScaledSize = expandedSize;
		currentList.Spacing = expandedSpacing;
		if (expandedOffset.HasValue && GetCurrentTaskIcon(currentList) is GUIComponent restoredCurrentTaskIcon)
		{
			restoredCurrentTaskIcon.RectTransform.AbsoluteOffset = expandedOffset.Value;
		}
		RecalculateOrderLayout(parent, FindPreviousIconGroup(currentList));

		return new OwnedLayout(currentList, recoveredOriginalSize, recoveredOriginalSpacing, null, Point.Zero, recoveredOriginalRowX)
		{
			AppliedParentWidth = parent.Rect.Width,
			AppliedSpacing = currentList.Spacing,
			AppliedCurrentTaskOffset = expandedOffset
		};
	}

	private static bool ValidateCharacterOrderLayout(GUIListBox currentList, GUILayoutGroup previousGroup, out string conflict)
	{
		if (currentList.Parent is not GUILayoutGroup parent)
		{
			conflict = null;
			return true;
		}

		OwnedLayout state = FindOwnedLayout(currentList);
		if (state == null)
		{
			if (IsOwnedLayoutMarker(parent.UserData))
			{
				if (!MatchesExpandedLayout(parent, currentList))
				{
					conflict = "a surviving AI NPCs order-icon marker has nonmatching geometry";
					return false;
				}
				state = RestoreLayoutStateFromMarker(currentList, parent);
				parent.UserData = CreateLayoutMarker(state);
				ownedLayouts.Add(state);
			}
			else if (parent.UserData != null || !MatchesDefaultLayout(parent, currentList, previousGroup))
			{
				conflict = "another mod changed the live order-icon frame or spacing";
				return false;
			}
			conflict = null;
			return true;
		}

		if (!IsOwnedLayoutMarker(parent.UserData) ||
			Math.Abs(parent.Rect.Width - state.AppliedParentWidth) > 3 ||
			currentList.Spacing != state.AppliedSpacing ||
			!CurrentTaskIconMatchesAppliedOffset(currentList, state) ||
			!IconsMatchCapacity(currentList, previousGroup, parent, ExpandedOrderCapacity))
		{
			conflict = "another mod changed order-icon size or distance after AI NPCs initialized";
			return false;
		}

		conflict = null;
		return true;
	}

	private static bool MatchesDefaultLayout(GUILayoutGroup parent, GUIListBox currentList, GUILayoutGroup previousGroup)
	{
		if (parent.Rect.Height <= 0) { return true; }
		float ratio = parent.Rect.Width / (float)parent.Rect.Height;
		return ratio >= 2.6f && ratio <= 3.4f &&
			currentList.Spacing == DefaultIconSpacing &&
			CurrentTaskIconUsesVanillaOffset(currentList) &&
			IconsMatchCapacity(currentList, previousGroup, parent, DefaultOrderCapacity);
	}

	private static bool MatchesExpandedLayout(GUILayoutGroup parent, GUIListBox currentList)
	{
		if (parent.Rect.Height <= 0) { return false; }
		float ratio = parent.Rect.Width / (float)parent.Rect.Height;
		return ratio >= 5.5f && ratio <= 6.6f && currentList.Spacing == CompactIconSpacing;
	}

	private static bool IconsMatchCapacity(GUIListBox currentList, GUILayoutGroup previousGroup, GUILayoutGroup parent, int maxOrders)
	{
		float expected = CalculateIconWidth(parent, currentList.Spacing, maxOrders);
		float tolerance = Math.Max(3.0f, Math.Abs(expected) * 0.08f);
		foreach (GUIComponent icon in currentList.Content.Children)
		{
			if (Math.Abs(icon.Rect.Width - expected) > tolerance) { return false; }
		}
		foreach (GUIComponent icon in previousGroup.Children)
		{
			if (Math.Abs(icon.Rect.Width - expected) > tolerance) { return false; }
		}
		return true;
	}

	private static float CalculateIconWidth(GUILayoutGroup parent, int spacing, int maxOrders) =>
		(1.0f / maxOrders) * parent.Rect.Width - (maxOrders - 1) * spacing;

	private static void PositionCurrentTaskIcon(GUIListBox currentList, int occupiedIconCount, float iconWidth, OwnedLayout state)
	{
		if (!state.OriginalCurrentTaskRowX.HasValue ||
			GetCurrentTaskIcon(currentList) is not GUIComponent currentTaskIcon ||
			GetCrewEntry(currentList) is not GUIComponent crewEntry) { return; }
		int overflowIconWidths = Math.Max(0, Math.Min(occupiedIconCount, ExpandedOrderCapacity) - DefaultOrderCapacity);
		int desiredRowX = state.OriginalCurrentTaskRowX.Value + (int)Math.Round(overflowIconWidths * iconWidth);
		int currentRowX = currentTaskIcon.Rect.X - crewEntry.Rect.X;
		Point offset = currentTaskIcon.RectTransform.AbsoluteOffset;
		offset.X += desiredRowX - currentRowX;
		currentTaskIcon.RectTransform.AbsoluteOffset = offset;
		state.AppliedCurrentTaskOffset = offset;
	}

	private static int? CaptureCurrentTaskRowX(GUIListBox currentList)
	{
		return GetCurrentTaskIcon(currentList) is GUIComponent currentTaskIcon &&
			GetCrewEntry(currentList) is GUIComponent crewEntry
			? currentTaskIcon.Rect.X - crewEntry.Rect.X
			: null;
	}

	private static GUILayoutGroup FindPreviousIconGroup(GUIListBox currentList)
	{
		if (currentList?.Parent == null) { return null; }
		foreach (GUIComponent child in currentList.Parent.Children)
		{
			if (child is GUILayoutGroup previousGroup) { return previousGroup; }
		}
		return null;
	}

	private static void AllowCurrentTaskOverflow(CrewManager manager)
	{
		if (CrewRosterField.GetValue(manager) is not GUIListBox crewRoster) { return; }
		if (unclippedCrewRoster != null &&
			unclippedCrewRoster.TryGetTarget(out GUIListBox ownedRoster) &&
			ReferenceEquals(ownedRoster, crewRoster))
		{
			crewRoster.HideChildrenOutsideFrame = false;
			return;
		}

		RestoreCrewRosterClipping();
		originalCrewRosterClipping = crewRoster.HideChildrenOutsideFrame;
		unclippedCrewRoster = new WeakReference<GUIListBox>(crewRoster);
		crewRoster.HideChildrenOutsideFrame = false;
	}

	private static void RestoreCrewRosterClipping()
	{
		if (unclippedCrewRoster != null && unclippedCrewRoster.TryGetTarget(out GUIListBox crewRoster))
		{
			crewRoster.HideChildrenOutsideFrame = originalCrewRosterClipping;
		}
		unclippedCrewRoster = null;
	}

	private static GUIComponent GetCurrentTaskIcon(GUIListBox currentList) =>
		currentList?.Parent?.Parent?
			.GetChildByUserData("extraicons")?
			.GetChildByUserData("objectiveicon");

	private static GUIComponent GetCrewEntry(GUIListBox currentList) =>
		currentList?.Parent?.Parent?.Parent;

	private static Point? CaptureCurrentTaskOffset(GUIListBox currentList) =>
		GetCurrentTaskIcon(currentList)?.RectTransform.AbsoluteOffset;

	private static bool CurrentTaskIconUsesVanillaOffset(GUIListBox currentList) =>
		CaptureCurrentTaskOffset(currentList) is not Point offset || offset == Point.Zero;

	private static bool CurrentTaskIconMatchesAppliedOffset(GUIListBox currentList, OwnedLayout state)
	{
		Point? currentOffset = CaptureCurrentTaskOffset(currentList);
		return currentOffset.HasValue == state.AppliedCurrentTaskOffset.HasValue &&
			(!currentOffset.HasValue || currentOffset.Value == state.AppliedCurrentTaskOffset.Value);
	}

	private static void SetWidth(GUIComponent component, int width)
	{
		Point size = component.RectTransform.NonScaledSize;
		component.RectTransform.NonScaledSize = new Point(width, size.Y > 0 ? size.Y : component.Rect.Height);
	}

	private static GUIComponent FindCrewEntry(CrewManager manager, Character character)
	{
		if (manager == null || character == null) { return null; }
		return CrewRosterField.GetValue(manager) is GUIListBox crewList
			? crewList.Content.GetChildByUserData(character)
			: null;
	}

	private static bool TryResolveIconContainers(CrewManager manager, GUIComponent characterComponent, out GUIListBox currentList, out GUILayoutGroup previousGroup)
	{
		currentList = null;
		previousGroup = null;
		if (manager == null || characterComponent == null) { return false; }
		currentList = CurrentIconsGetter.Invoke(manager, new object[] { characterComponent }) as GUIListBox;
		previousGroup = PreviousIconsGetter.Invoke(manager, new object[] { characterComponent }) as GUILayoutGroup;
		return currentList != null && previousGroup != null;
	}

	private static OwnedLayout FindOwnedLayout(GUIListBox list)
	{
		for (int i = ownedLayouts.Count - 1; i >= 0; i--)
		{
			if (!ownedLayouts[i].List.TryGetTarget(out GUIListBox candidate))
			{
				ownedLayouts.RemoveAt(i);
				continue;
			}
			if (ReferenceEquals(candidate, list)) { return ownedLayouts[i]; }
		}
		return null;
	}

	private static void RestoreOriginalLayouts()
	{
		foreach (OwnedLayout state in ownedLayouts)
		{
			if (!state.List.TryGetTarget(out GUIListBox list) || list.Parent is not GUILayoutGroup parent) { continue; }
			if (!IsOwnedLayoutMarker(parent.UserData)) { continue; }
			parent.RectTransform.NonScaledSize = state.OriginalParentSize;
			list.Spacing = state.OriginalSpacing;
			if (state.OriginalCurrentTaskOffset.HasValue && GetCurrentTaskIcon(list) is GUIComponent currentTaskIcon)
			{
				currentTaskIcon.RectTransform.AbsoluteOffset = state.OriginalCurrentTaskOffset.Value;
			}
			parent.UserData = state.OriginalUserData;
			RecalculateOrderLayout(parent, FindPreviousIconGroup(list));
		}
	}
}
