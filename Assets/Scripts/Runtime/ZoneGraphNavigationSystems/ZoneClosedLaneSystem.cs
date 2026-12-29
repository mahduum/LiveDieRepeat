using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* After lanes were closed or opened: agents that already chose a closed lane choose again when they get there, and agents that wait at the end of
       their lane look whether they can drive on. */
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(ZoneGraphPublishSystem))]
    [UpdateBefore(typeof(SignalReceiverSystemGroup))]
    [BurstCompile]
    public partial struct ZoneClosedLaneSystem : ISystem
    {
        private uint _version;

        [BurstCompile]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneClosedLanes>();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            var closed = SystemAPI.GetSingleton<ZoneClosedLanes>();
            var graph = SystemAPI.GetSingleton<ZoneGraphDataSource>().Graph;
            if (closed.Version == _version || !graph.IsCreated) return;
            _version = closed.Version;
            state.Dependency = new ChooseAgainJob { Graph = graph, Closed = closed.Keys.AsReadOnly() }.ScheduleParallel(state.Dependency);
        }

        [BurstCompile]
        [WithPresent(typeof(FollowPointPathDoneSignal))]
        [WithOptions(EntityQueryOptions.IncludeDisabledEntities)] // the change is not reported again when they are enabled
        private partial struct ChooseAgainJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public NativeHashSet<LaneKey>.ReadOnly Closed;

            private void Execute(in ZoneGraphLaneLocationFragment location, ref ZoneGraphShortPath path, EnabledRefRW<FollowPointPathDoneSignal> pathDone)
            {
                if (!Graph.Contains(location.LaneHandle)) return;
                if (Graph.Contains(path.NextLaneHandle) && Closed.Contains(Graph.GetKey(path.NextLaneHandle)))
                {
                    path.NextLaneHandle = ZoneGraphLaneHandle.Default;
                    path.NextExitLinkType = ZoneLaneLinkType.None;
                }
                if (path.NumPoints == 1 && location.IsAtLaneEnd) pathDone.ValueRW = true;
            }
        }
    }
}
