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
            var storage = SystemAPI.GetSingleton<ZoneGraphDataSource>().Storage;
            if (closed.Version == _version || !storage.IsCreated) return;
            _version = closed.Version;
            state.Dependency = new ChooseAgainJob { Storage = storage, Closed = closed.Keys.AsReadOnly() }.ScheduleParallel(state.Dependency);
        }

        [BurstCompile]
        [WithPresent(typeof(FollowPointPathDoneSignal))]
        [WithOptions(EntityQueryOptions.IncludeDisabledEntities)] // the change is not reported again when they are enabled
        private partial struct ChooseAgainJob : IJobEntity
        {
            public BlobAssetReference<ZoneGraphStorage> Storage;
            [ReadOnly] public NativeHashSet<LaneKey>.ReadOnly Closed;

            private void Execute(in ZoneGraphLaneLocationFragment location, ref ZoneGraphShortPath path, EnabledRefRW<FollowPointPathDoneSignal> pathDone)
            {
                ref var graph = ref Storage.Value;
                if (!graph.Contains(location.LaneHandle)) return;
                if (graph.Contains(path.NextLaneHandle) && Closed.Contains(graph.LaneKeys[path.NextLaneHandle.Index]))
                {
                    path.NextLaneHandle = ZoneGraphLaneHandle.Default;
                    path.NextExitLinkType = ZoneLaneLinkType.None;
                }
                if (path.NumPoints == 1 && location.IsAtLaneEnd) pathDone.ValueRW = true;
            }
        }
    }
}
