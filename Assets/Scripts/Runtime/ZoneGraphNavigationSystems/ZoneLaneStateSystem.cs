using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* After lanes were closed or opened or got other tags: agents that already chose a lane they may not enter any more choose again when they get there,
       and agents that stand at the end of their lane look whether they can go on. */
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(ZoneGraphPublishSystem))]
    [UpdateBefore(typeof(SignalReceiverSystemGroup))]
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public partial struct ZoneLaneStateSystem : ISystem
    {
        private uint _version;

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneLaneStates>();
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnUpdate(ref SystemState state)
        {
            var states = SystemAPI.GetSingleton<ZoneLaneStates>();
            var graph = SystemAPI.GetSingleton<ZoneGraphDataSource>().Graph;
            if (states.Version == _version || !graph.IsCreated) return;
            _version = states.Version;
            state.Dependency = new ChooseAgainJob { Graph = graph, States = states.AsReadOnly() }.ScheduleParallel(state.Dependency);
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        [WithPresent(typeof(FollowPointPathDoneSignal))]
        [WithOptions(EntityQueryOptions.IncludeDisabledEntities)] // the change is not reported again when they are enabled
        private partial struct ChooseAgainJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public ZoneLaneStates.ReadOnly States;

            private void Execute(in ZoneGraphAgentSettings settings, in ZoneGraphLaneLocationFragment location, ref ZoneGraphShortPath path, EnabledRefRW<FollowPointPathDoneSignal> pathDone)
            {
                if (!Graph.Contains(location.LaneHandle)) return;
                if (Graph.Contains(path.NextLaneHandle) && !States.MayEnter(Graph, path.NextLaneHandle, settings.LaneFilter))
                {
                    path.NextLaneHandle = ZoneGraphLaneHandle.Default;
                    path.NextExitLinkType = ZoneLaneLinkType.None;
                }
                if (path.NumPoints == 1 && location.IsAtLaneEnd) pathDone.ValueRW = true;
            }
        }
    }
}
