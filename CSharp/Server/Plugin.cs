using Barotrauma;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo("Barotrauma")]
[assembly: IgnoresAccessChecksTo("DedicatedServer")]
[assembly: IgnoresAccessChecksTo("BarotraumaCore")]

namespace AI_NPCs;

public partial class Plugin : IAssemblyPlugin {

	public void Initialize() {
		PatchShared();
	}

	public void PreInitPatching() { }

	public void OnLoadCompleted() {
	}

	public void Dispose() {
	}
}
