using Unity.Entities;

namespace Runtime.ZoneGraphData
{
    /* Singleton holding the zone graph. Created and written only by ZoneGraphBuildSystem, which owns the blob. Runtime systems read it with SystemAPI.GetSingleton<ZoneGraphDataSource>().
       It is on a system entity: an own EntityQuery needs EntityQueryOptions.IncludeSystems to find it. */
    public struct ZoneGraphDataSource : IComponentData
    {
        public BlobAssetReference<ZoneGraphStorage> Storage;
    }
}
