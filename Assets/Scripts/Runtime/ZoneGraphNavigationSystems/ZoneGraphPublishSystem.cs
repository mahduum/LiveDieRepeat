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
       jobs of the last frame go on with the old graph, the repair runs after them, and then what only the old graph had is freed.
       Enabled by ZoneGraphBuildSystem only for frames with a new graph; a writer that always runs would put a barrier between readers. */
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(BeginSimulationEntityCommandBufferSystem))]
    [UpdateBefore(typeof(FixedStepSimulationSystemGroup))]
    [UpdateBefore(typeof(SignalReceiverSystemGroup))]
    [BurstCompile]
    public partial struct ZoneGraphPublishSystem : ISystem
    {
        private ZoneGraphUpdate _next;
        private ZoneGraph _current;

        public void OnCreate(ref SystemState state)
        {
            // On the system's own entity: Unity copies ordinary entities of the editor world into the game when Play Mode starts,
            // which would give the game a second singleton.
            state.EntityManager.AddComponentData(state.SystemHandle, new ZoneGraphDataSource { RoadRegions = new NativeHashMap<ulong, int>(16, Allocator.Persistent) });
            state.EntityManager.AddComponentData(state.SystemHandle, ZoneLaneStates.Create(Allocator.Persistent));
            state.Enabled = false;
        }

        /* Version of the graph, 0 before the first one. */
        public readonly uint Published => _current.Version;
        internal readonly bool HasNext => _next.IsCreated;
        /* Of the running build. Its jobs read the newest graph, so it must end before that is freed at the end of the world. Either system may
           be destroyed first. */
        internal JobHandle BuildHandle;
        /* What the next build starts from. */
        internal readonly ZoneGraph Newest => _next.IsCreated ? _next.Graph : _current;

        /* Takes over the update. */
        internal void SetNext(ZoneGraphUpdate update)
        {
            if (_next.IsCreated) throw new System.InvalidOperationException("The graph before was not published.");
            _next = update;
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            state.Enabled = false;
            if (!_next.IsCreated) return;
            var update = _next;
            var old = _current;
            _current = update.Graph;
            _next = default;
            // Jobs hold a copy of the table and do not see this change. Asking for write access puts all of them into state.Dependency.
            ref var source = ref SystemAPI.GetSingletonRW<ZoneGraphDataSource>().ValueRW;
            source.Graph = _current;
            state.Dependency = new MoveRoadsJob { Update = update, RoadRegions = source.RoadRegions }.Schedule(state.Dependency);
            if (old.IsCreated)
            {
                state.Dependency = new RepairAgentsJob
                {
                    Old = old, New = _current, RoadRegions = source.RoadRegions.AsReadOnly(), States = SystemAPI.GetSingleton<ZoneLaneStates>().AsReadOnly(), Time = SystemAPI.Time.ElapsedTime,
                }.ScheduleParallel(state.Dependency);
            }
            state.Dependency = new RetireJob { Update = update, Old = old }.Schedule(state.Dependency);
        }

        public void OnDestroy(ref SystemState state)
        {
            BuildHandle.Complete();
            state.EntityManager.CompleteAllTrackedJobs();
            if (_next.IsCreated) _next.Abandon();
            if (_current.IsCreated) ZoneGraphUpdate.DisposeAll(_current);
            state.EntityManager.GetComponentData<ZoneGraphDataSource>(state.SystemHandle).RoadRegions.Dispose();
            state.EntityManager.GetComponentData<ZoneLaneStates>(state.SystemHandle).Dispose();
        }

        [BurstCompile]
        private struct MoveRoadsJob : IJob
        {
            public ZoneGraphUpdate Update;
            public NativeHashMap<ulong, int> RoadRegions;

            public void Execute()
            {
                if (Update.IsReset) RoadRegions.Clear();
                foreach (var move in Update.Moves)
                {
                    if (move.Region < 0) RoadRegions.Remove(move.Road);
                    else RoadRegions[move.Road] = move.Region;
                }
            }
        }

        /* Frees the old table and the regions that only it had. */
        [BurstCompile]
        private struct RetireJob : IJob
        {
            public ZoneGraphUpdate Update;
            public ZoneGraph Old;

            public void Execute()
            {
                Update.Retire();
                if (Old.IsCreated) Old.Dispose();
            }
        }

        /* Most agents are in regions that were not built again: nothing changes for them. If a neighbour of the region was built, only their next lane
           is looked at. For the others the lane is found in the new graph. Its key is read from the old graph, which still exists here:
             - lane unchanged: only the handles change, the agent drives on undisturbed,
             - lane changed or gone: the same lane if it still suits the agent, else the nearest suitable one, and a new path from where the
               agent is, planned in this frame by ZoneGraphLaneNavigationSystem,
             - no suitable lane near: the agent stops and is marked LaneLost.
           Disabled agents are repaired too, they could not catch up later. */
        [BurstCompile]
        [WithOptions(EntityQueryOptions.IgnoreComponentEnabledState | EntityQueryOptions.IncludeDisabledEntities)]
        private partial struct RepairAgentsJob : IJobEntity
        {
            public ZoneGraph Old, New;
            [ReadOnly] public NativeHashMap<ulong, int>.ReadOnly RoadRegions;
            [ReadOnly] public ZoneLaneStates.ReadOnly States;
            public double Time;

            private void Execute(in LocalTransform transform, in ZoneGraphAgentSettings settings, ref ZoneGraphLaneLocationFragment location,
                ref ZoneGraphCachedLaneFragment cachedLane, ref ZoneGraphShortPath path, ref MoveTarget moveTarget, ref LaneLost lost,
                EnabledRefRW<LaneLost> isLost, EnabledRefRW<FollowPointPathDoneSignal> pathDone)
            {
                if (!Old.Contains(location.LaneHandle)) return; // had no lane before
                int region = (int)location.LaneHandle.DataHandle.Index;
                if (New.Contains(location.LaneHandle))
                {
                    if (New.Regions[region].BorderGeneration != Old.Regions[region].BorderGeneration) KeepNextLane(location, settings.LaneFilter, ref path, ref pathDone);
                    return;
                }

                ref var oldStorage = ref Old.GetStorage(location.LaneHandle);
                int oldLane = location.LaneHandle.Index;
                bool exists = ZoneGraphQuery.FindLane(New, RoadRegions, oldStorage.LaneKeys[oldLane], out var lane);
                if (exists && New.GetStorage(lane).LaneHashes[lane.Index] == oldStorage.LaneHashes[oldLane])
                {
                    cachedLane.LaneHandle = cachedLane.LaneHandle == location.LaneHandle ? lane : ZoneGraphLaneHandle.Default;
                    location.LaneHandle = lane;
                    path.DebugLaneHandle = lane;
                    KeepNextLane(location, settings.LaneFilter, ref path, ref pathDone);
                    return;
                }

                ZoneGraphQuery.CalculateLaneSegmentIndexAtDistance(ref oldStorage, oldLane, location.DistanceAlongLane, out int segment);
                var search = new ZoneGraphQuery.LaneSearch
                {
                    Bounds = new AABB { Center = transform.Position, Extents = settings.QueryRadius },
                    Filter = settings.LaneFilter,
                    OwnTags = oldStorage.LaneOwnTags[oldLane],
                    Direction = math.normalizesafe(oldStorage.LanePoints[segment + 1] - oldStorage.LanePoints[segment]),
                };
                path.Reset();
                cachedLane.Reset();
                moveTarget.SetPosition(transform);
                ZoneGraphLaneLocation found = default;
                // The old lane only counts where the agent is beside it. At its ends another lane may go on right under the agent, for example
                // when the end moved back or the road was split.
                if ((exists && ZoneGraphQuery.FindNearestOnLane(ref New.GetStorage(lane), lane.Index, search, out found, out _) && !IsAtEnd(ref New.GetStorage(lane), found))
                    || ZoneGraphQuery.FindNearestOpenLane(New, search, States, out found))
                {
                    location.Set(ref New.GetStorage(found.LaneHandle), found);
                    pathDone.ValueRW = true;
                    return;
                }

                location = new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default };
                moveTarget.Start(MovementAction.Stand, Time);
                moveTarget.IntentAtGoal = MovementAction.Stand;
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
            private readonly void KeepNextLane(in ZoneGraphLaneLocationFragment location, in ZoneGraphTagFilter filter, ref ZoneGraphShortPath path,
                ref EnabledRefRW<FollowPointPathDoneSignal> pathDone)
            {
                bool isKept = false;
                if (Old.Contains(path.NextLaneHandle) && ZoneGraphQuery.FindLane(New, RoadRegions, Old.GetKey(path.NextLaneHandle), out var next)
                    && filter.Pass(States.GetTags(ref New.GetStorage(next), next.Index)) && ZoneGraphQuery.HasLink(New, location.LaneHandle, next, path.NextExitLinkType))
                {
                    path.NextLaneHandle = next;
                    isKept = true;
                }
                if (!isKept)
                {
                    path.NextLaneHandle = ZoneGraphLaneHandle.Default; // chosen again at the end of the path
                    path.NextExitLinkType = ZoneLaneLinkType.None;
                }
                // waiting at a dead end: perhaps a road was connected there
                if (path.NumPoints == 1 && location.IsAtLaneEnd) pathDone.ValueRW = true;
            }
        }
    }
}
