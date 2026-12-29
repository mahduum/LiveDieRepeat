using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* Replaces the graph at the start of a frame, before anything uses lanes, and repairs the lane handles of all agents. Never waits:
       jobs of the last frame go on with the old graph, the repair runs after them, and then the old graph is freed.
       Enabled by ZoneGraphBuildSystem only for frames with a new graph; a writer that always runs would put a barrier between readers. */
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(BeginSimulationEntityCommandBufferSystem))]
    [UpdateBefore(typeof(FixedStepSimulationSystemGroup))]
    [UpdateBefore(typeof(SignalReceiverSystemGroup))]
    [BurstCompile]
    public partial struct ZoneGraphPublishSystem : ISystem
    {
        private BlobAssetReference<ZoneGraphStorage> _next, _current;

        public void OnCreate(ref SystemState state)
        {
            // On the system's own entity: Unity copies ordinary entities of the editor world into the game when Play Mode starts,
            // which would give the game a second singleton.
            state.EntityManager.AddComponent<ZoneGraphDataSource>(state.SystemHandle);
            state.EntityManager.AddComponentData(state.SystemHandle, new ZoneClosedLanes { Keys = new NativeHashSet<LaneKey>(16, Allocator.Persistent) });
            state.Enabled = false;
        }

        public readonly ZoneGraphDataHandle Published => _current.IsCreated ? _current.Value.DataHandle : default;

        /* Takes over the blob. */
        internal void SetNext(BlobAssetReference<ZoneGraphStorage> graph)
        {
            if (_next.IsCreated) _next.Dispose(); // never published
            _next = graph;
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            state.Enabled = false;
            if (!_next.IsCreated) return;
            var old = _current;
            _current = _next;
            _next = default;
            // Jobs hold a copy of the reference and do not see this change. Asking for write access puts all of them into state.Dependency.
            SystemAPI.GetSingletonRW<ZoneGraphDataSource>().ValueRW.Storage = _current;
            if (!old.IsCreated) return;

            state.Dependency = new RepairAgentsJob { Old = old, New = _current, Closed = SystemAPI.GetSingleton<ZoneClosedLanes>().Keys.AsReadOnly() }.ScheduleParallel(state.Dependency);
            state.Dependency = new FreeGraphJob { Graph = old }.Schedule(state.Dependency);
        }

        public void OnDestroy(ref SystemState state)
        {
            state.EntityManager.CompleteAllTrackedJobs();
            if (_next.IsCreated) _next.Dispose();
            if (_current.IsCreated) _current.Dispose();
            state.EntityManager.GetComponentData<ZoneClosedLanes>(state.SystemHandle).Keys.Dispose();
        }

        [BurstCompile]
        private struct FreeGraphJob : IJob
        {
            public BlobAssetReference<ZoneGraphStorage> Graph;
            public void Execute() => Graph.Dispose();
        }

        /* Finds the lane of every agent in the new graph. Its key is read from the old graph, which still exists here:
             - lane unchanged: only the handles change, the agent drives on undisturbed,
             - lane changed or gone: the same lane if it still suits the agent, else the nearest suitable one, and a new path from where the
               agent is, planned in this frame by ZoneGraphLaneNavigationSystem,
             - no suitable lane near: the agent stops and is marked LaneLost.
           Disabled agents are repaired too, they could not catch up later. */
        [BurstCompile]
        [WithOptions(EntityQueryOptions.IgnoreComponentEnabledState | EntityQueryOptions.IncludeDisabledEntities)]
        private partial struct RepairAgentsJob : IJobEntity
        {
            public BlobAssetReference<ZoneGraphStorage> Old, New;
            [ReadOnly] public NativeHashSet<LaneKey>.ReadOnly Closed;

            private void Execute(in LocalTransform transform, in ZoneGraphAgentSettings settings, ref ZoneGraphLaneLocationFragment location,
                ref ZoneGraphCachedLaneFragment cachedLane, ref ZoneGraphShortPath path, ref MoveTarget moveTarget, ref LaneLost lost,
                EnabledRefRW<LaneLost> isLost, EnabledRefRW<FollowPointPathDoneSignal> pathDone)
            {
                ref var oldGraph = ref Old.Value;
                ref var graph = ref New.Value;
                if (!oldGraph.Contains(location.LaneHandle)) return; // had no lane before

                int oldLane = location.LaneHandle.Index;
                int lane = ZoneGraphQuery.FindLane(ref graph, oldGraph.LaneKeys[oldLane]);
                if (lane >= 0 && graph.LaneHashes[lane] == oldGraph.LaneHashes[oldLane])
                {
                    var handle = new ZoneGraphLaneHandle(lane, graph.DataHandle);
                    cachedLane.LaneHandle = cachedLane.LaneHandle == location.LaneHandle ? handle : ZoneGraphLaneHandle.Default;
                    location.LaneHandle = handle;
                    path.DebugLaneHandle = handle;
                    KeepNextLane(ref oldGraph, ref graph, lane, settings.LaneFilter, ref path);
                    // waiting at a dead end: perhaps a road was connected there
                    if (path.NumPoints == 1 && location.IsAtLaneEnd) pathDone.ValueRW = true;
                    return;
                }

                ZoneGraphQuery.CalculateLaneSegmentIndexAtDistance(ref oldGraph, oldLane, location.DistanceAlongLane, out int segment);
                var search = new ZoneGraphQuery.LaneSearch
                {
                    Bounds = new AABB { Center = transform.Position, Extents = settings.QueryRadius },
                    Filter = settings.LaneFilter,
                    OwnTags = oldGraph.LaneOwnTags[oldLane],
                    Direction = math.normalizesafe(oldGraph.LanePoints[segment + 1] - oldGraph.LanePoints[segment]),
                };
                path.Reset();
                cachedLane.Reset();
                ZoneGraphLaneLocation found = default;
                // The old lane only counts where the agent is beside it. At its ends another lane may go on right under the agent, for example
                // when the end moved back or the road was split.
                if ((lane >= 0 && ZoneGraphQuery.FindNearestOnLane(ref graph, lane, search, out found, out _) && !IsAtEnd(ref graph, found))
                    || ZoneGraphQuery.FindNearestOpenLane(ref graph, search, Closed, out found))
                {
                    location.Set(ref graph, found);
                    pathDone.ValueRW = true;
                    return;
                }

                location = new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default };
                moveTarget.CurrentAction = moveTarget.IntentAtGoal = MovementAction.Stand;
                moveTarget.DesiredSpeed = 0.0f;
                lost.OwnTags = search.OwnTags;
                lost.Direction = search.Direction;
                isLost.ValueRW = true;
            }

            private static bool IsAtEnd(ref ZoneGraphStorage graph, in ZoneGraphLaneLocation location)
            {
                ZoneGraphQuery.GetLaneLength(ref graph, (uint)location.LaneHandle.Index, out float length);
                return location.DistanceAlongLane < 0.01f || location.DistanceAlongLane > length - 0.01f;
            }

            /* The lane after this one only matters when the agent gets there, so its shape may change. The link must still exist. */
            private static void KeepNextLane(ref ZoneGraphStorage oldGraph, ref ZoneGraphStorage graph, int lane, in ZoneGraphTagFilter filter,
                ref ZoneGraphShortPath path)
            {
                if (oldGraph.Contains(path.NextLaneHandle))
                {
                    int next = ZoneGraphQuery.FindLane(ref graph, oldGraph.LaneKeys[path.NextLaneHandle.Index]);
                    if (next >= 0 && filter.Pass(graph.Lanes[next].Tags) && ZoneGraphQuery.HasLink(ref graph, lane, next, path.NextExitLinkType))
                    {
                        path.NextLaneHandle = new ZoneGraphLaneHandle(next, graph.DataHandle);
                        return;
                    }
                }
                path.NextLaneHandle = ZoneGraphLaneHandle.Default; // chosen again at the end of the path
                path.NextExitLinkType = ZoneLaneLinkType.None;
            }
        }
    }
}
