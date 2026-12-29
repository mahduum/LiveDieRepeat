using UnrealBuildTool;
public class ZGExport : ModuleRules
{
	public ZGExport(ReadOnlyTargetRules Target) : base(Target)
	{
		PCHUsage = PCHUsageMode.UseExplicitOrSharedPCHs;
		PublicDependencyModuleNames.AddRange(new string[] { "Core", "CoreUObject", "Engine", "UnrealEd", "ZoneGraph", "Json" });
	}
}
