#pragma once
#include "Commandlets/Commandlet.h"
#include "ZGExportCommandlet.generated.h"

/** Builds the roads of roads.json with the stock ZoneGraph builder and writes lanes and links as JSON in Unity axes and metres.
 *  UnrealEditor-Cmd ZGExport.uproject -run=ZGExport -In=<roads.json> -Out=<reference.json> */
UCLASS()
class UZGExportCommandlet : public UCommandlet
{
	GENERATED_BODY()
public:
	virtual int32 Main(const FString& Params) override;
};
