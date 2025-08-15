using Barotrauma;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.IO;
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
}
