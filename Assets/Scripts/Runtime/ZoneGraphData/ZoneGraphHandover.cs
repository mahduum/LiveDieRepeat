using Unity.Entities;
using Unity.Jobs;

namespace Runtime.ZoneGraphData
{
    /* How ZoneGraphBuildSystem hands a new graph to ZoneGraphPublishSystem. On the entity of ZoneGraphPublishSystem, which owns the graphs in it.
       Only for the main thread. Always use it through EntityManager with the handle of that system, never through SystemAPI or a query of a
       system: its jobs would then count as jobs that use this component, and the next access would wait for them. */
    public struct ZoneGraphHandover : IComponentData
    {
        internal ZoneGraphUpdate Next;
        /* The same graph as in ZoneGraphDataSource. Reading it there would wait for the jobs that publish it. */
        internal ZoneGraph Current;
        /* Of the running build. Its jobs read the newest graph, so it must end before that is freed at the end of the world. Either system may
           be destroyed first. */
        internal JobHandle BuildHandle;

        /* Version of the published graph, 0 before the first one. */
        public readonly uint Published => Current.Version;
        internal readonly bool HasNext => Next.IsCreated;
        /* What the next build starts from. */
        internal readonly ZoneGraph Newest => Next.IsCreated ? Next.Graph : Current;

        /* Takes over the update. */
        internal void SetNext(ZoneGraphUpdate update)
        {
            if (Next.IsCreated) throw new System.InvalidOperationException("The graph before was not published.");
            Next = update;
        }
    }
}
