using Barotrauma;
using System.Runtime.CompilerServices;

[assembly: IgnoresAccessChecksTo(nameof(Barotrauma))]
[assembly: IgnoresAccessChecksTo("DedicatedServer")]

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
