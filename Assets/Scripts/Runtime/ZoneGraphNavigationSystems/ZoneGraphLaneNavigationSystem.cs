using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* Signal RECEIVER that decides where zone graph agents go (stands in for the Mass StateTree "follow lane" tasks):
         1. agents without a lane are snapped to the nearest lane (every frame until one is found),
         2. CurrentLaneChangedSignal  -> re-cache the new lane,
         3. FollowPointPathDoneSignal -> plan the next short path: to the end of the current lane, continuing onto a random
            outgoing lane, or U-turning onto an adjacent opposite lane at dead ends; stand when there is nowhere to go.
            Only open lanes that pass the agent's LaneFilter are considered; when all lanes ahead are closed, it is a dead end.
       Runs in SignalReceiverSystemGroup, so it sees the signals raised by ZoneGraphPathFollowSystem in the previous frame. */
    [UpdateInGroup(typeof(SignalReceiverSystemGroup))]
    [BurstCompile]
    public partial struct ZoneGraphLaneNavigationSystem : ISystem
    {
        [BurstCompile]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneGraphDataSource>();
            state.RequireForUpdate<ZoneGraphAgentSettings>();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            var graph = SystemAPI.GetSingleton<ZoneGraphDataSource>().Graph;
            if (!graph.IsCreated)
            {
                return;
            }

            var closed = SystemAPI.GetSingleton<ZoneClosedLanes>().Keys.AsReadOnly();

            // Order matters: a lane change must be cached before the path on the new lane is planned.
            state.Dependency = new SnapToLaneJob { Graph = graph, Closed = closed }.ScheduleParallel(state.Dependency);
            state.Dependency = new LaneChangedJob { Graph = graph }.ScheduleParallel(state.Dependency);
            state.Dependency = new PathDoneJob { Graph = graph, Closed = closed }.ScheduleParallel(state.Dependency);
        }

        /* Agents that are not on a lane yet (or whose lane is not in this graph) look for the nearest lane. */
        [BurstCompile]
        [WithPresent(typeof(LaneLost))]
        private partial struct SnapToLaneJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public NativeHashSet<LaneKey>.ReadOnly Closed;

            private void Execute(Entity entity, in LocalTransform transform, in ZoneGraphAgentSettings settings,
                ref ZoneGraphLaneLocationFragment laneLocation, ref ZoneGraphCachedLaneFragment cachedLane,
                ref ZoneGraphShortPath shortPath, ref FMassZoneGraphPathRequestFragment pathRequest,
                ref ZoneGraphAgentRandom random, ref LaneLost lost, EnabledRefRW<LaneLost> isLost)
            {
                if (Graph.Contains(laneLocation.LaneHandle))
                {
                    return;
                }

                // Its lane belongs to an older graph and was not repaired by ZoneGraphPublishSystem, e.g. because it was
                // copied from another world. Until a lane is found the agent has neither lane nor path, so nothing reads the old indices.
                if (laneLocation.LaneHandle.IsValid())
                {
                    laneLocation = new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default };
                    shortPath.Reset();
                }

                if (random.Value.state == 0)
                {
                    random.Value = Random.CreateFromIndex((uint)entity.Index);
                }

                var search = new ZoneGraphQuery.LaneSearch
                {
                    Bounds = new AABB { Center = transform.Position, Extents = settings.QueryRadius },
                    Filter = settings.LaneFilter,
                };
                if (isLost.ValueRO)
                {
                    // not onto the opposite lane or the pavement just because they are near
                    search.OwnTags = lost.OwnTags;
                    search.Direction = lost.Direction;
                }
                if (!ZoneGraphQuery.FindNearestOpenLane(Graph, search, Closed, out var nearest))
                {
                    return; // nothing in range, try again next frame
                }

                laneLocation.Set(ref Graph.GetStorage(nearest.LaneHandle), nearest);
                isLost.ValueRW = false;

                PlanNextPath(Graph, Closed, transform.Position, settings, ref laneLocation, ref cachedLane, ref shortPath,
                    ref pathRequest, ref random);
            }
        }

        /* Receiver of CurrentLaneChangedSignal: the cached lane section belongs to the previous lane, rebuild it. */
        [BurstCompile]
        [WithAll(typeof(CurrentLaneChangedSignal))]
        private partial struct LaneChangedJob : IJobEntity
        {
            public ZoneGraph Graph;

            private void Execute(in ZoneGraphAgentSettings settings, in ZoneGraphLaneLocationFragment laneLocation,
                ref ZoneGraphCachedLaneFragment cachedLane)
            {
                if (!Graph.Contains(laneLocation.LaneHandle)) return;
                cachedLane.CacheLaneData(ref Graph.GetStorage(laneLocation.LaneHandle), laneLocation.LaneHandle, laneLocation.DistanceAlongLane,
                    laneLocation.LaneLength, settings.CacheInflateDistance);
            }
        }

        /* Receiver of FollowPointPathDoneSignal: the short path is used up, plan the next one. */
        [BurstCompile]
        [WithAll(typeof(FollowPointPathDoneSignal))]
        private partial struct PathDoneJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public NativeHashSet<LaneKey>.ReadOnly Closed;

            private void Execute(in LocalTransform transform, in ZoneGraphAgentSettings settings,
                ref ZoneGraphLaneLocationFragment laneLocation, ref ZoneGraphCachedLaneFragment cachedLane,
                ref ZoneGraphShortPath shortPath, ref FMassZoneGraphPathRequestFragment pathRequest,
                ref ZoneGraphAgentRandom random)
            {
                if (!Graph.Contains(laneLocation.LaneHandle))
                {
                    return;
                }

                PlanNextPath(Graph, Closed, transform.Position, settings, ref laneLocation, ref cachedLane,
                    ref shortPath, ref pathRequest, ref random);
            }
        }

        private static void PlanNextPath(in ZoneGraph graph, in NativeHashSet<LaneKey>.ReadOnly closed, float3 position, in ZoneGraphAgentSettings settings,
            ref ZoneGraphLaneLocationFragment laneLocation, ref ZoneGraphCachedLaneFragment cachedLane,
            ref ZoneGraphShortPath shortPath, ref FMassZoneGraphPathRequestFragment pathRequest,
            ref ZoneGraphAgentRandom random)
        {
            cachedLane.CacheLaneData(ref graph.GetStorage(laneLocation.LaneHandle), laneLocation.LaneHandle, laneLocation.DistanceAlongLane,
                laneLocation.LaneLength, settings.CacheInflateDistance);

            var nextLane = ZoneGraphLaneHandle.Default;
            var nextLinkType = ZoneLaneLinkType.None;
            var linkedLanes = new NativeList<ZoneGraphLinkedLane>(4, Allocator.Temp);

            // Continue onto a random outgoing lane...
            ZoneGraphQuery.GetLinkedLanes(graph, laneLocation.LaneHandle, ZoneLaneLinkType.Outgoing,
                ZoneLaneLinkFlags.None, ZoneLaneLinkFlags.None, linkedLanes);
            RemoveForbiddenLanes(graph, closed, settings.LaneFilter, linkedLanes);
            if (linkedLanes.Length == 0)
            {
                // ...or U-turn onto an adjacent lane running in the opposite direction (its start is next to our end).
                ZoneGraphQuery.GetLinkedLanes(graph, laneLocation.LaneHandle, ZoneLaneLinkType.Adjacent,
                    ZoneLaneLinkFlags.OppositeDirection, ZoneLaneLinkFlags.None, linkedLanes);
                RemoveForbiddenLanes(graph, closed, settings.LaneFilter, linkedLanes);
            }

            if (linkedLanes.Length > 0)
            {
                var picked = linkedLanes[random.Value.NextInt(linkedLanes.Length)];
                nextLane = picked.DestinationLaneHandle;
                nextLinkType = picked.Type;
            }

            if (!nextLane.IsValid() && laneLocation.IsAtLaneEnd)
            {
                shortPath.RequestStand(cachedLane, laneLocation.DistanceAlongLane, position);
                return;
            }

            pathRequest.PathRequest = new ZoneGraphShortPathRequest
            {
                StartPosition = position,
                TargetDistance = laneLocation.LaneLength,
                NextLaneHandle = nextLane,
                NextExitLinkType = nextLinkType,
                EndOfPathIntent = nextLane.IsValid() ? MovementAction.Move : MovementAction.Stand,
            };
            float leftoverDistance = shortPath.LeftoverDistance;
            shortPath.RequestPath(cachedLane, pathRequest.PathRequest, laneLocation.DistanceAlongLane, settings.AgentRadius);
            shortPath.ProgressDistance = leftoverDistance;
        }

        private static void RemoveForbiddenLanes(in ZoneGraph graph, in NativeHashSet<LaneKey>.ReadOnly closed, in ZoneGraphTagFilter filter,
            NativeList<ZoneGraphLinkedLane> linkedLanes)
        {
            for (int i = linkedLanes.Length - 1; i >= 0; i--)
            {
                var lane = linkedLanes[i].DestinationLaneHandle;
                if (!filter.Pass(graph.GetStorage(lane).Lanes[lane.Index].Tags) || closed.Contains(graph.GetKey(lane)))
                {
                    linkedLanes.RemoveAt(i);
                }
            }
        }
    }
}
