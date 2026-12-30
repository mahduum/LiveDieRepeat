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
            outgoing lane (ZoneAgentBehaviour.LaneWeights), or U-turning onto an adjacent opposite lane at dead ends; stand when there is nowhere to go.
            Only open lanes that pass the agent's LaneFilter are considered; when all lanes ahead are closed, it is a dead end.
            The next lane is chosen once and kept while the agent is on its way there. If it is stopped, the agent waits before it, which is up to
            ZoneWaitSystem.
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

            var states = SystemAPI.GetSingleton<ZoneLaneStates>().AsReadOnly();

            // Order matters: a lane change must be cached before the path on the new lane is planned.
            state.Dependency = new SnapToLaneJob { Graph = graph, States = states, Time = SystemAPI.Time.ElapsedTime }.ScheduleParallel(state.Dependency);
            state.Dependency = new LaneChangedJob { Graph = graph }.ScheduleParallel(state.Dependency);
            state.Dependency = new PathDoneJob { Graph = graph, States = states }.ScheduleParallel(state.Dependency);
        }

        /* Agents that are not on a lane yet (or whose lane is not in this graph) look for the nearest lane. */
        [BurstCompile]
        [WithPresent(typeof(LaneLost), typeof(ZoneWaiting))]
        private partial struct SnapToLaneJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public ZoneLaneStates.ReadOnly States;
            public double Time;

            private void Execute(Entity entity, in LocalTransform transform, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour,
                ref ZoneGraphLaneLocationFragment laneLocation, ref ZoneGraphCachedLaneFragment cachedLane,
                ref ZoneGraphShortPath shortPath, ref FMassZoneGraphPathRequestFragment pathRequest,
                ref ZoneGraphAgentRandom random, ref LaneLost lost, EnabledRefRW<LaneLost> isLost, ref ZoneWaiting waiting, EnabledRefRW<ZoneWaiting> isWaiting, ref MoveTarget moveTarget)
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
                    moveTarget.StandStill(transform, Time);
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
                if (!ZoneGraphQuery.FindNearestOpenLane(Graph, search, States, out var nearest))
                {
                    return; // nothing in range, try again next frame
                }

                laneLocation.Set(ref Graph.GetStorage(nearest.LaneHandle), nearest);
                isLost.ValueRW = false;
                moveTarget.SetPosition(transform);

                isWaiting.ValueRW = false;
                PlanNextPath(Graph, States, transform.Position, settings, behaviour, ref laneLocation, ref cachedLane, ref shortPath,
                    ref pathRequest, ref random, ref waiting, ref isWaiting);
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
        [WithDisabled(typeof(ZoneWaiting))]
        private partial struct PathDoneJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public ZoneLaneStates.ReadOnly States;

            private void Execute(in LocalTransform transform, in MoveTarget moveTarget, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour,
                ref ZoneGraphLaneLocationFragment laneLocation, ref ZoneGraphCachedLaneFragment cachedLane,
                ref ZoneGraphShortPath shortPath, ref FMassZoneGraphPathRequestFragment pathRequest,
                ref ZoneGraphAgentRandom random, ref ZoneWaiting waiting, EnabledRefRW<ZoneWaiting> isWaiting)
            {
                if (!Graph.Contains(laneLocation.LaneHandle))
                {
                    return;
                }

                PlanNextPath(Graph, States, behaviour.GetPathStart(transform, moveTarget), settings, behaviour, ref laneLocation, ref cachedLane,
                    ref shortPath, ref pathRequest, ref random, ref waiting, ref isWaiting);
            }
        }

        private static void PlanNextPath(in ZoneGraph graph, in ZoneLaneStates.ReadOnly states, float3 position, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour,
            ref ZoneGraphLaneLocationFragment laneLocation, ref ZoneGraphCachedLaneFragment cachedLane,
            ref ZoneGraphShortPath shortPath, ref FMassZoneGraphPathRequestFragment pathRequest,
            ref ZoneGraphAgentRandom random, ref ZoneWaiting waiting, ref EnabledRefRW<ZoneWaiting> isWaiting)
        {
            cachedLane.CacheLaneData(ref graph.GetStorage(laneLocation.LaneHandle), laneLocation.LaneHandle, laneLocation.DistanceAlongLane,
                laneLocation.LaneLength, settings.CacheInflateDistance);

            var nextLane = shortPath.NextLaneHandle;
            var nextLinkType = shortPath.NextExitLinkType;
            if (!graph.Contains(nextLane) || !states.MayEnter(graph, nextLane, settings.LaneFilter) || !ZoneGraphQuery.HasLink(graph, laneLocation.LaneHandle, nextLane, nextLinkType))
            {
                ChooseNextLane(graph, states, settings, behaviour, laneLocation.LaneHandle, ref random, out nextLane, out nextLinkType);
            }

            if (!nextLane.IsValid() && laneLocation.IsAtLaneEnd)
            {
                shortPath.RequestStand(cachedLane, laneLocation.DistanceAlongLane, position);
                return;
            }

            float target = laneLocation.LaneLength;
            bool endsBeforeCrossing = false;
            if (nextLane.IsValid() && ZoneCrossings.IsCrossing(graph, states, behaviour, nextLane))
            {
                float approach = laneLocation.LaneLength - ZoneCrossings.ApproachDistance;
                if (laneLocation.DistanceAlongLane < approach - 0.05f)
                {
                    target = approach;
                    endsBeforeCrossing = true;
                }
                else if (ZoneCrossings.MustStop(graph, states, behaviour, laneLocation.LaneHandle, nextLane))
                {
                    shortPath.Reset();
                    shortPath.NextLaneHandle = nextLane;
                    shortPath.NextExitLinkType = nextLinkType;
                    waiting = ZoneWaiting.Start;
                    isWaiting.ValueRW = true;
                    return;
                }
            }

            pathRequest.PathRequest = new ZoneGraphShortPathRequest
            {
                StartPosition = position,
                TargetDistance = target,
                NextLaneHandle = nextLane,
                NextExitLinkType = nextLinkType,
                EndOfPathIntent = nextLane.IsValid() ? MovementAction.Move : MovementAction.Stand,
                IsBesideCentre = behaviour.WalksBesideCentre,
                EndOfPathOffset = behaviour.WalksBesideCentre ? random.Value.NextFloat(-settings.AgentRadius, settings.AgentRadius) : 0.0f,
            };
            float leftoverDistance = shortPath.LeftoverDistance;
            shortPath.RequestPath(cachedLane, pathRequest.PathRequest, laneLocation.DistanceAlongLane, settings.AgentRadius);
            shortPath.ProgressDistance = leftoverDistance;
            if (endsBeforeCrossing) shortPath.bPartialResult = 1;
        }

        private static void ChooseNextLane(in ZoneGraph graph, in ZoneLaneStates.ReadOnly states, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour, ZoneGraphLaneHandle lane,
            ref ZoneGraphAgentRandom random, out ZoneGraphLaneHandle nextLane, out ZoneLaneLinkType nextLinkType)
        {
            nextLane = ZoneGraphLaneHandle.Default;
            nextLinkType = ZoneLaneLinkType.None;
            var linkedLanes = new NativeList<ZoneGraphLinkedLane>(4, Allocator.Temp);

            // Continue onto a random outgoing lane...
            ZoneGraphQuery.GetLinkedLanes(graph, lane, ZoneLaneLinkType.Outgoing, ZoneLaneLinkFlags.None, ZoneLaneLinkFlags.None, linkedLanes);
            RemoveForbiddenLanes(graph, states, settings.LaneFilter, linkedLanes);
            int picked = Pick(graph, states, behaviour, linkedLanes, ref random);
            if (picked < 0)
            {
                // ...or U-turn onto an adjacent lane running in the opposite direction (its start is next to our end).
                ZoneGraphQuery.GetLinkedLanes(graph, lane, ZoneLaneLinkType.Adjacent, ZoneLaneLinkFlags.OppositeDirection, ZoneLaneLinkFlags.None, linkedLanes);
                RemoveForbiddenLanes(graph, states, settings.LaneFilter, linkedLanes);
                picked = Pick(graph, states, behaviour, linkedLanes, ref random);
            }
            if (picked < 0) return;
            nextLane = linkedLanes[picked].DestinationLaneHandle;
            nextLinkType = linkedLanes[picked].Type;
        }

        /* Lanes with weight 0 are never picked. */
        private static int Pick(in ZoneGraph graph, in ZoneLaneStates.ReadOnly states, in ZoneAgentBehaviour behaviour, NativeList<ZoneGraphLinkedLane> lanes, ref ZoneGraphAgentRandom random)
        {
            if (lanes.Length == 0) return -1;
            if (behaviour.LaneWeights.Length == 0) return random.Value.NextInt(lanes.Length);
            var sums = new NativeArray<float>(lanes.Length, Allocator.Temp);
            float total = 0f;
            for (int i = 0; i < lanes.Length; i++) sums[i] = total += math.max(0f, GetWeight(graph, states, behaviour, lanes[i].DestinationLaneHandle));
            if (!(total > 0f)) return -1;
            float value = random.Value.NextFloat() * total;
            int last = -1;
            for (int i = 0; i < sums.Length; i++)
            {
                if (sums[i] <= (i > 0 ? sums[i - 1] : 0f)) continue;
                last = i;
                if (value < sums[i]) break;
            }
            return last;
        }

        /* Lanes through a junction count like the lane that they lead to (Unreal: FCrowdBranchingLaneData). */
        private static float GetWeight(in ZoneGraph graph, in ZoneLaneStates.ReadOnly states, in ZoneAgentBehaviour behaviour, ZoneGraphLaneHandle lane)
        {
            ref var storage = ref graph.GetStorage(lane);
            float weight = 1f;
            if (storage.Zones[storage.Lanes[lane.Index].ZoneIndex].IsJunction)
            {
                var next = new NativeList<ZoneGraphLinkedLane>(4, Allocator.Temp);
                ZoneGraphQuery.GetLinkedLanes(graph, lane, ZoneLaneLinkType.Outgoing, ZoneLaneLinkFlags.None, ZoneLaneLinkFlags.None, next);
                if (next.Length == 1)
                {
                    var handle = next[0].DestinationLaneHandle;
                    if (FindWeight(behaviour, states.GetTags(ref graph.GetStorage(handle), handle.Index), ref weight)) return weight;
                }
            }
            FindWeight(behaviour, states.GetTags(ref storage, lane.Index), ref weight);
            return weight;
        }

        private static bool FindWeight(in ZoneAgentBehaviour behaviour, ZoneGraphTagMask tags, ref float weight)
        {
            foreach (var entry in behaviour.LaneWeights)
            {
                if (!tags.ContainsAny(entry.Tags)) continue;
                weight = entry.Weight;
                return true;
            }
            return false;
        }

        private static void RemoveForbiddenLanes(in ZoneGraph graph, in ZoneLaneStates.ReadOnly states, in ZoneGraphTagFilter filter,
            NativeList<ZoneGraphLinkedLane> linkedLanes)
        {
            for (int i = linkedLanes.Length - 1; i >= 0; i--)
            {
                if (!states.MayEnter(graph, linkedLanes[i].DestinationLaneHandle, filter)) linkedLanes.RemoveAt(i);
            }
        }
    }
}
