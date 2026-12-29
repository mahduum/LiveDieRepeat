#include "ZGExportCommandlet.h"
#include "Dom/JsonObject.h"
#include "Engine/World.h"
#include "Misc/FileHelper.h"
#include "Misc/Parse.h"
#include "Modules/ModuleManager.h"
#include "Serialization/JsonReader.h"
#include "Serialization/JsonSerializer.h"
#include "UObject/UnrealType.h"
#include "ZoneGraphBuilder.h"
#include "ZoneGraphData.h"
#include "ZoneGraphSettings.h"
#include "ZoneGraphSubsystem.h"
#include "ZoneShapeActor.h"
#include "ZoneShapeComponent.h"

IMPLEMENT_MODULE(FDefaultModuleImpl, ZGExport);
DEFINE_LOG_CATEGORY_STATIC(LogZGExport, Log, All);

namespace
{
	// Unity: x right, y up, z forward, metres. Unreal: X forward, Y right, Z up, centimetres. Both left-handed.
	FVector ToUnreal(const TSharedPtr<FJsonObject>& V) { return FVector(V->GetNumberField(TEXT("z")), V->GetNumberField(TEXT("x")), V->GetNumberField(TEXT("y"))) * 100.0; }
	FString ToUnity(const FVector& V, const double Scale) { return FString::Printf(TEXT("{\"x\":%.5f,\"y\":%.5f,\"z\":%.5f}"), V.Y * Scale, V.Z * Scale, V.X * Scale); }
}

int32 UZGExportCommandlet::Main(const FString& Params)
{
	FString In, Out, Text;
	TSharedPtr<FJsonObject> Root;
	if (!FParse::Value(*Params, TEXT("In="), In) || !FParse::Value(*Params, TEXT("Out="), Out) || !FFileHelper::LoadFileToString(Text, *In)
		|| !FJsonSerializer::Deserialize(TJsonReaderFactory<>::Create(Text), Root))
	{
		UE_LOG(LogZGExport, Error, TEXT("Usage: -run=ZGExport -In=<roads.json> -Out=<file>"));
		return 1;
	}

	// Lane profiles are looked up in the project settings: replace them for this process (never saved).
	UZoneGraphSettings* Settings = GetMutableDefault<UZoneGraphSettings>();
	FArrayProperty* Property = FindFProperty<FArrayProperty>(UZoneGraphSettings::StaticClass(), TEXT("LaneProfiles"));
	TArray<FZoneLaneProfile>& Profiles = *Property->ContainerPtrToValuePtr<TArray<FZoneLaneProfile>>(Settings);
	Profiles.Reset();
	for (const TSharedPtr<FJsonValue>& Value : Root->GetArrayField(TEXT("profiles")))
	{
		FZoneLaneProfile& Profile = Profiles.AddDefaulted_GetRef();
		Profile.Name = FName(*Value->AsObject()->GetStringField(TEXT("name")));
		for (const TSharedPtr<FJsonValue>& LaneValue : Value->AsObject()->GetArrayField(TEXT("lanes")))
		{
			FZoneLaneDesc& Lane = Profile.Lanes.AddDefaulted_GetRef();
			Lane.Width = LaneValue->AsObject()->GetNumberField(TEXT("width")) * 100.0;
			const int32 Direction = LaneValue->AsObject()->GetIntegerField(TEXT("direction"));
			Lane.Direction = Direction == 1 ? EZoneLaneDirection::Forward : Direction == 2 ? EZoneLaneDirection::Backward : EZoneLaneDirection::None;
			Lane.Tags = FZoneGraphTagMask(uint32(LaneValue->AsObject()->GetIntegerField(TEXT("tags"))));
		}
	}

	UWorld* World = UWorld::CreateWorld(EWorldType::Editor, false);
	AZoneGraphData* Data = World->SpawnActor<AZoneGraphData>();
	// Shapes look for their connections in the builder of the world's subsystem, where they register when spawned.
	UZoneGraphSubsystem* Subsystem = World->GetSubsystem<UZoneGraphSubsystem>();
	check(Subsystem);
	FZoneGraphBuilder& Builder = Subsystem->GetBuilder();
	TArray<FString> ZoneNames;
	for (const TSharedPtr<FJsonValue>& Value : Root->GetArrayField(TEXT("roads")))
	{
		const TSharedPtr<FJsonObject> Road = Value->AsObject();
		const FString ProfileName = Road->GetStringField(TEXT("profile"));
		const FZoneLaneProfile* Profile = Profiles.FindByPredicate([&](const FZoneLaneProfile& P) { return P.Name == FName(*ProfileName); });
		check(Profile);
		// Unreal has no hand-drawn polygon paths: every path of a junction becomes its own spline shape here.
		int32 PathIndex = 0;
		for (const TSharedPtr<FJsonValue>& PathValue : Road->GetArrayField(TEXT("paths")))
		{
			AZoneShape* Actor = World->SpawnActor<AZoneShape>();
			UZoneShapeComponent* Shape = Actor->FindComponentByClass<UZoneShapeComponent>();
			Shape->SetShapeType(FZoneShapeType::Spline);
			Shape->SetCommonLaneProfile(FZoneLaneProfileRef(*Profile));
			TArray<FZoneShapePoint>& Points = Shape->GetMutablePoints();
			Points.Reset();
			for (const TSharedPtr<FJsonValue>& KnotValue : PathValue->AsObject()->GetArrayField(TEXT("knots")))
			{
				FZoneShapePoint& Point = Points.Emplace_GetRef(ToUnreal(KnotValue->AsObject()->GetObjectField(TEXT("position"))));
				Point.Type = FZoneShapePointType::Bezier;
				Point.SetOutControlPoint(Point.Position + ToUnreal(KnotValue->AsObject()->GetObjectField(TEXT("tangent"))));
			}
			if (Road->GetBoolField(TEXT("closed")))
			{
				Points.Add(FZoneShapePoint(Points[0])); // splines have no closed flag
			}
			Shape->UpdateShape();
			Builder.OnZoneShapeComponentChanged(*Shape); // it moved since it was spawned
			ZoneNames.Add(FString::Printf(TEXT("%s/%d"), *Road->GetStringField(TEXT("name")), PathIndex++));
		}
	}
	const TArray<TSharedPtr<FJsonValue>>* Junctions = nullptr;
	if (Root->TryGetArrayField(TEXT("junctions"), Junctions))
	{
		for (const TSharedPtr<FJsonValue>& Value : *Junctions)
		{
			AZoneShape* Actor = World->SpawnActor<AZoneShape>();
			UZoneShapeComponent* Shape = Actor->FindComponentByClass<UZoneShapeComponent>();
			Shape->SetShapeType(FZoneShapeType::Polygon);
			Shape->SetPolygonRoutingType(EZoneShapePolygonRoutingType::Bezier);
			Shape->SetTags(FZoneGraphTagMask(uint32(Value->AsObject()->GetIntegerField(TEXT("tags")))));
			TArray<FZoneShapePoint>& Points = Shape->GetMutablePoints();
			Points.Reset();
			for (const TSharedPtr<FJsonValue>& EntryValue : Value->AsObject()->GetArrayField(TEXT("entries")))
			{
				const TSharedPtr<FJsonObject> Entry = EntryValue->AsObject();
				const FString ProfileName = Entry->GetStringField(TEXT("profile"));
				const FZoneLaneProfile* Profile = Profiles.FindByPredicate([&](const FZoneLaneProfile& P) { return P.Name == FName(*ProfileName); });
				check(Profile);
				FZoneShapePoint& Point = Points.Emplace_GetRef(ToUnreal(Entry->GetObjectField(TEXT("position"))));
				Point.Type = FZoneShapePointType::LaneProfile;
				Point.SetRotationFromForwardAndUp(ToUnreal(Entry->GetObjectField(TEXT("forward"))).GetSafeNormal(), ToUnreal(Entry->GetObjectField(TEXT("up"))).GetSafeNormal());
				Point.LaneProfile = uint8(Shape->AddUniquePerPointLaneProfile(FZoneLaneProfileRef(*Profile)));
				Point.bReverseLaneProfile = Entry->GetBoolField(TEXT("reverse"));
				Point.LaneConnectionRestrictions = Entry->GetIntegerField(TEXT("restrictions"));
			}
			Shape->UpdateShape();
			Builder.OnZoneShapeComponentChanged(*Shape); // it moved since it was spawned
			ZoneNames.Add(Value->AsObject()->GetStringField(TEXT("name")));
		}
	}
	Builder.BuildAll({ Data }, true);

	const FZoneGraphStorage& Storage = Data->GetStorage();
	if (Storage.Zones.Num() != ZoneNames.Num())
	{
		UE_LOG(LogZGExport, Error, TEXT("Built %d zones for %d paths"), Storage.Zones.Num(), ZoneNames.Num());
		return 2;
	}
	TArray<FString> Lanes;
	for (const FZoneLaneData& Lane : Storage.Lanes)
	{
		TArray<FString> Points, Tangents, Ups, Links;
		for (int32 i = Lane.PointsBegin; i < Lane.PointsEnd; i++) 
		{
			Points.Add(ToUnity(Storage.LanePoints[i], 0.01));
			Tangents.Add(ToUnity(Storage.LaneTangentVectors[i], 1.0));
			Ups.Add(ToUnity(Storage.LaneUpVectors[i], 1.0));
		}
		for (int32 i = Lane.LinksBegin; i < Lane.LinksEnd; i++)
		{
			const FZoneLaneLinkData& Link = Storage.LaneLinks[i];
			Links.Add(FString::Printf(TEXT("{\"lane\":%d,\"type\":%d,\"flags\":%d}"), Link.DestLaneIndex, int32(Link.Type), int32(Link.Flags)));
		}
		Lanes.Add(FString::Printf(TEXT("  {\"zone\":\"%s\",\"width\":%.3f,\"tags\":%u,\"length\":%.5f,\"startEntry\":%d,\"endEntry\":%d,\n   \"links\":[%s],\n   \"points\":[%s],\n   \"tangents\":[%s],\n   \"ups\":[%s]}"),
			*ZoneNames[Lane.ZoneIndex], Lane.Width * 0.01f, Lane.Tags.GetValue(), Storage.LanePointProgressions[Lane.PointsEnd - 1] * 0.01f, int32(Lane.StartEntryId), int32(Lane.EndEntryId),
			*FString::Join(Links, TEXT(",")), *FString::Join(Points, TEXT(",")),
			*FString::Join(Tangents, TEXT(",")), *FString::Join(Ups, TEXT(","))));
	}
	const FString Json = TEXT("{\"comment\":\"Written by the stock ZoneGraph builder of Unreal 5.8.3 from the file next to it, in Unity axes and metres. Junction paths are separate spline shapes.\",\n \"lanes\":[\n")
		+ FString::Join(Lanes, TEXT(",\n")) + TEXT("\n]}\n");
	const bool bSaved = FFileHelper::SaveStringToFile(Json, *Out, FFileHelper::EEncodingOptions::ForceUTF8WithoutBOM);
	UE_LOG(LogZGExport, Display, TEXT("Exported %d zones, %d lanes, %d links: %d"), Storage.Zones.Num(), Storage.Lanes.Num(), Storage.LaneLinks.Num(), bSaved);
	return bSaved ? 0 : 3;
}
