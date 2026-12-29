using UnrealBuildTool;
public class ZGExportEditorTarget : TargetRules
{
	public ZGExportEditorTarget(TargetInfo Target) : base(Target)
	{
		Type = TargetType.Editor; DefaultBuildSettings = BuildSettingsVersion.Latest; IncludeOrderVersion = EngineIncludeOrderVersion.Latest;
		ExtraModuleNames.Add("ZGExport");
	}
}
