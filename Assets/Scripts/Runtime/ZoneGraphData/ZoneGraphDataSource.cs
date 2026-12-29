using Unity.Entities;

namespace Runtime.ZoneGraphData
{
    /* Singleton holding the baked zone graph. Baked empty by ZoneGraphDataAuthoring, the Storage blob is filled
       by ZoneGraphBuildSystem during baking. Runtime systems read it with SystemAPI.GetSingleton<ZoneGraphDataSource>(). */
    public struct ZoneGraphDataSource : IComponentData
    {
        public BlobAssetReference<ZoneGraphStorage> Storage;
    }
}
