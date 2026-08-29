using Barotrauma;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo("Barotrauma")]
[assembly: IgnoresAccessChecksTo("DedicatedServer")]
[assembly: IgnoresAccessChecksTo("BarotraumaCore")]

namespace AI_NPCs;

public partial class Plugin : IAssemblyPlugin {

	public void Initialize() {
		LuaCsLogger.LogMessage($"Patching Server");
		PatchShared();
	}

	public void PreInitPatching() { }

	public void OnLoadCompleted() {
		AI_NPCs.Shared.AI.Objectives.AIObjectiveFindSafetyDoorAssistBridge.LogLoaded();
	}

	public void Dispose() {
		AI_NPCs.Shared.Bestiary.BestiaryDiscoveryService.Shutdown();
		AI_NPCs.Shared.Memory.AIMemoryService.Dispose();
		ChatGPTAppServerBridge.Dispose();
		AINPCsExtraOrders.Shutdown();
	}
}
