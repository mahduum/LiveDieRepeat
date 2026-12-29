using Unity.Collections;
using Unity.Entities;

namespace Runtime.ZoneGraphData
{
    /* Singleton with the current zone graph, on the entity of ZoneGraphPublishSystem, which owns everything in it. Rules for readers:
         - Call SystemAPI.GetSingleton<ZoneGraphDataSource>() in every OnUpdate, schedule jobs against state.Dependency and assign their
           handle to it. This is what keeps the old graph alive until all jobs that read it are done.
         - Copy the Graph into the job, never the component or a lookup of it. Do not keep it across frames.
         - Lane handles kept across frames must pass ZoneGraph.Contains before use.
       An own EntityQuery needs EntityQueryOptions.IncludeSystems to find the singleton. */
    public struct ZoneGraphDataSource : IComponentData
    {
        public ZoneGraph Graph;
        /* Region of every road, to find lanes by key. In jobs: [ReadOnly]. */
        public NativeHashMap<ulong, int> RoadRegions;
    }
}
