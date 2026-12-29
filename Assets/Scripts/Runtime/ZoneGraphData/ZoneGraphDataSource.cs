using Unity.Entities;

namespace Runtime.ZoneGraphData
{
    /* Singleton with the current zone graph, on the entity of ZoneGraphPublishSystem, which owns the blob. Rules for readers:
         - Call SystemAPI.GetSingleton<ZoneGraphDataSource>() in every OnUpdate, schedule jobs against state.Dependency and assign their
           handle to it. This is what keeps the old graph alive until all jobs that read it are done.
         - Copy the Storage reference into the job, never the component or a lookup of it. Do not keep the reference across frames.
         - Lane handles kept across frames must pass ZoneGraphStorage.Contains before use.
       An own EntityQuery needs EntityQueryOptions.IncludeSystems to find the singleton. */
    public struct ZoneGraphDataSource : IComponentData
    {
        public BlobAssetReference<ZoneGraphStorage> Storage;
    }
}
