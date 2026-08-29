using Barotrauma;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.IO;
using System;
using MoonSharp.Interpreter;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
[assembly: IgnoresAccessChecksTo("DedicatedServer")]

namespace AI_NPCs;

public partial class Plugin : IAssemblyPlugin {

	public const string AuthorName = "RubbingMyAxe";

	public const string ModName = "AI NPCs";

	public const string ModIdentifier = "RubbingMyAxe.AI_NPCs";

	public const string ModVersion = "0.0.0";

	public static string ModDir;

	public static ImmutableArray<string> Dependencies { get; } = ImmutableArray<string>.Empty;

	private static void PatchShared() {
		LuaCsLogger.LogMessage($"Patching Shared");
		HarmonyLib.Harmony harmony = new(ModIdentifier);
		harmony.PatchAll();
		FindModFolder();
		AINPCsExtraOrders.EnableAutomatically();
	}

	public static void FindModFolder()
    {
		GameMain.LuaCs.PluginPackageManager.TryGetPackageForPlugin<Plugin>(out ContentPackage? package);

		if (package != null)
		{
			ModDir = Path.GetFullPath(package.Dir);
		}
		else
		{
			LuaCsLogger.LogMessage($"Couldn't find " + ModName + " mod folder");
		}
	}

	public static bool IsOrderReportSpeechEnabled()
	{
		try
		{
			Script lua = GameMain.LuaCs?.Lua;
			if (lua == null) { return true; }

			DynValue aiNpc = lua.Globals.Get("AI_NPC");
			if (aiNpc.Type != DataType.Table) { return true; }

			DynValue config = aiNpc.Table.Get("Config");
			if (config.Type != DataType.Table) { return true; }

			DynValue enabled = config.Table.Get("EnableOrderReportSpeech");
			return enabled.Type != DataType.Boolean || enabled.Boolean;
		}
		catch
		{
			return true;
		}
	}

	public static bool IsLuaDebugOrdersEnabled()
	{
		return IsLuaBooleanConfigEnabled("DebugOrders");
	}

	public static bool IsLuaDebugCombatOrdersEnabled()
	{
		return IsLuaBooleanConfigEnabled("DebugCombatOrders");
	}

	internal static bool IsLuaBooleanConfigEnabled(string key)
	{
		try
		{
			Script lua = GameMain.LuaCs?.Lua;
			if (lua == null) { return false; }

			DynValue aiNpc = lua.Globals.Get("AI_NPC");
			if (aiNpc.Type != DataType.Table) { return false; }

			DynValue config = aiNpc.Table.Get("Config");
			if (config.Type != DataType.Table) { return false; }

			DynValue enabled = config.Table.Get(key);
			return enabled.Type == DataType.Boolean && enabled.Boolean;
		}
		catch
		{
			return false;
		}
	}

	public static bool QueueNaturalOrderReport(Character character, string message, string key, string extraInfo, double delay = 10.0, string fallbackMessage = null)
	{
		try
		{
			Script lua = GameMain.LuaCs?.Lua;
			if (lua == null) { return false; }

			DynValue aiNpc = lua.Globals.Get("AI_NPC");
			if (aiNpc.Type != DataType.Table) { return false; }

			DynValue orders = aiNpc.Table.Get("Orders");
			if (orders.Type != DataType.Table) { return false; }

			DynValue fn = orders.Table.Get("QueueCSharpNaturalOrderReport");
			if (fn.Type != DataType.Function) { return false; }

			DynValue result = GameMain.LuaCs.CallLuaFunction(
				fn,
				UserData.Create(character),
				message ?? string.Empty,
				key ?? string.Empty,
				extraInfo ?? string.Empty,
				delay,
				fallbackMessage ?? message ?? string.Empty);
			return result.Type != DataType.Boolean || result.Boolean;
		}
		catch (Exception ex)
		{
			LuaCsLogger.LogMessage("[AI_NPC Orders/FAIL] QueueNaturalOrderReport bridge failed: " + ex.Message);
			return false;
		}
	}

	public static bool TransitionGuardToHold(Character character, ushort guardedTargetId, string fallbackMessage)
	{
		try
		{
			Script lua = GameMain.LuaCs?.Lua;
			if (lua == null) { return false; }
			DynValue aiNpc = lua.Globals.Get("AI_NPC");
			if (aiNpc.Type != DataType.Table) { return false; }
			DynValue orders = aiNpc.Table.Get("Orders");
			if (orders.Type != DataType.Table) { return false; }
			DynValue fn = orders.Table.Get("TransitionDeadGuardToHold");
			if (fn.Type != DataType.Function) { return false; }
			DynValue result = GameMain.LuaCs.CallLuaFunction(
				fn,
				UserData.Create(character),
				(double)guardedTargetId,
				fallbackMessage ?? "Guard target is down. Holding position.");
			return result.Type != DataType.Boolean || result.Boolean;
		}
		catch (Exception ex)
		{
			if (IsLuaDebugCombatOrdersEnabled())
			{
				LuaCsLogger.LogMessage("[AI_NPC Combat Orders/FAIL] TransitionGuardToHold bridge failed: " + ex.Message);
			}
			return false;
		}
	}

	public static bool AbortOrderToWait(Character character, string orderIdentifier)
	{
		try
		{
			Script lua = GameMain.LuaCs?.Lua;
			if (lua == null) { return false; }

			DynValue aiNpc = lua.Globals.Get("AI_NPC");
			if (aiNpc.Type != DataType.Table) { return false; }

			DynValue orders = aiNpc.Table.Get("Orders");
			if (orders.Type != DataType.Table) { return false; }

			DynValue fn = orders.Table.Get("AbortOrderToWait");
			if (fn.Type != DataType.Function) { return false; }

			DynValue result = GameMain.LuaCs.CallLuaFunction(
				fn,
				UserData.Create(character),
				orderIdentifier ?? string.Empty);
			return result.Type != DataType.Boolean || result.Boolean;
		}
		catch (Exception ex)
		{
			LuaCsLogger.LogMessage("[AI_NPC Orders/FAIL] AbortOrderToWait bridge failed: " + ex.Message);
			return false;
		}
	}
}
