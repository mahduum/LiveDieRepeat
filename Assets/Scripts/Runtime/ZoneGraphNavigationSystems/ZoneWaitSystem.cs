using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using Random = Unity.Mathematics.Random;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* Plans for agents that wait before a stopped lane (ZoneWaiting). Before a crossing they stand at places beside each other (Unreal: waiting slots of MassCrowdSubsystem), before
       other lanes at the end of their own. Which places are taken is not stored: they are collected from the waiting agents in every frame, so an agent that is
       destroyed, disabled or moved never blocks one. */
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(SignalClearSystem))] // the signals raised here are read in the next frame
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public partial struct ZoneWaitSystem : ISystem
    {
        private EntityQuery _waiting;

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneGraphDataSource>();
            _waiting = SystemAPI.QueryBuilder().WithAll<ZoneWaiting>().Build();
            state.RequireForUpdate(_waiting); // agents that can wait: whether one does is not looked at, that would mean waiting for jobs
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnUpdate(ref SystemState state)
        {
            var graph = SystemAPI.GetSingleton<ZoneGraphDataSource>().Graph;
            if (!graph.IsCreated) return;
            var states = SystemAPI.GetSingleton<ZoneLaneStates>().AsReadOnly();
            double time = SystemAPI.Time.ElapsedTime;
            var holders = new NativeParallelMultiHashMap<LaneKey, Holder>(_waiting.CalculateEntityCountWithoutFiltering(), state.WorldUpdateAllocator);
            state.Dependency = new WaitJob { Graph = graph, States = states, Time = time }.ScheduleParallel(state.Dependency);
            state.Dependency = new CollectPlacesJob { Graph = graph, Holders = holders }.Schedule(state.Dependency);
            state.Dependency = new GivePlacesJob { Graph = graph, States = states, Holders = holders, Time = time }.Schedule(state.Dependency);
        }

        /* Agents of different kinds may count the places before one crossing differently, so it is the position that is taken and not the number. */
        private struct Holder
        {
            public Entity Entity;
            public float3 Position;
            public float Size;
        }

        /* Neighbouring places of one size are more than half their size apart. With `isFirstOnly` only agents that come before this one count. */
        private static bool IsTaken(NativeParallelMultiHashMap<LaneKey, Holder> holders, in LaneKey lane, float3 position, float size, Entity self, bool isFirstOnly)
        {
            foreach (var holder in holders.GetValuesForKey(lane))
            {
                float distance = (size + holder.Size) * 0.25f;
                if (holder.Entity != self && (!isFirstOnly || holder.Entity.Index < self.Index) && math.distancesq(position, holder.Position) <= distance * distance) return true;
            }
            return false;
        }

        /* Ends the waiting, or takes the next step that does not need a place. */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        [WithPresent(typeof(FollowPointPathDoneSignal))]
        private partial struct WaitJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public ZoneLaneStates.ReadOnly States;
            public double Time;

            private void Execute(in LocalTransform transform, in MoveTarget moveTarget, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour, in ZoneGraphLaneLocationFragment location, ref ZoneGraphCachedLaneFragment cachedLane,
                ref ZoneGraphShortPath path, ref ZoneWaiting waiting, EnabledRefRW<ZoneWaiting> isWaiting, EnabledRefRW<FollowPointPathDoneSignal> pathDone)
            {
                var next = path.NextLaneHandle;
                float3 position = behaviour.GetPathStart(transform, moveTarget);
                if (!Graph.Contains(location.LaneHandle) || !Graph.Contains(next) || !ZoneCrossings.MustStop(Graph, States, behaviour, location.LaneHandle, next) || !States.MayEnter(Graph, next, settings.LaneFilter)
                    || !ZoneGraphQuery.HasLink(Graph, location.LaneHandle, next, path.NextExitLinkType))
                {
                    waiting = ZoneWaiting.Start;
                    isWaiting.ValueRW = false;
                    path.bDone = 1; // on the way to its place it must not go on to the next lane from there
                    pathDone.ValueRW = true;
                    return;
                }

                bool isCrossing = ZoneCrossings.IsCrossing(Graph, States, behaviour, next);
                switch (waiting.State)
                {
                    case ZoneWaiting.Step.Claiming when !isCrossing:
                        ZoneCrossings.Stand(Graph, settings, location, position, ref cachedLane, ref path);
                        waiting.State = ZoneWaiting.Step.Standing;
                        break;
                    case ZoneWaiting.Step.Walking when path.IsDone():
                        if (path.bPartialResult != 0) ZoneCrossings.WalkToPlace(Graph, settings, behaviour, location, waiting.Slot, position, ref cachedLane, ref path);
                        else
                        {
                            ZoneCrossings.Stand(Graph, settings, location, position, ref cachedLane, ref path);
                            waiting.State = ZoneWaiting.Step.Standing;
                        }
                        break;
                    case ZoneWaiting.Step.Retry when Time >= waiting.RetryTime:
                        waiting.State = ZoneWaiting.Step.Claiming;
                        break;
                }
            }
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct CollectPlacesJob : IJobEntity
        {
            public ZoneGraph Graph;
            public NativeParallelMultiHashMap<LaneKey, Holder> Holders;

            private void Execute(Entity entity, in ZoneAgentBehaviour behaviour, in ZoneGraphShortPath path, in ZoneWaiting waiting)
            {
                if (waiting.Slot < 0 || waiting.Slot >= ZoneCrossings.CountPlaces(Graph, behaviour, path.NextLaneHandle)) return;
                Holders.Add(Graph.GetKey(path.NextLaneHandle), new Holder { Entity = entity, Position = ZoneCrossings.GetPlace(Graph, behaviour, path.NextLaneHandle, waiting.Slot), Size = behaviour.SlotSize });
            }
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct GivePlacesJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public ZoneLaneStates.ReadOnly States;
            public NativeParallelMultiHashMap<LaneKey, Holder> Holders;
            public double Time;

            private void Execute(Entity entity, in LocalTransform transform, in MoveTarget moveTarget, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour, in ZoneGraphLaneLocationFragment location,
                ref ZoneGraphCachedLaneFragment cachedLane, ref ZoneGraphShortPath path, ref ZoneWaiting waiting)
            {
                var lane = Graph.GetKey(path.NextLaneHandle);
                int count = ZoneCrossings.CountPlaces(Graph, behaviour, path.NextLaneHandle);
                // two agents have the same place after one of them was disabled for a while
                if (waiting.Slot >= 0 && (waiting.Slot >= count || IsTaken(Holders, lane, ZoneCrossings.GetPlace(Graph, behaviour, path.NextLaneHandle, waiting.Slot), behaviour.SlotSize, entity, true)))
                {
                    waiting.Slot = -1;
                    waiting.State = ZoneWaiting.Step.Claiming;
                }
                if (waiting.State != ZoneWaiting.Step.Claiming) return;
                float3 position = behaviour.GetPathStart(transform, moveTarget);

                // The farthest one, so that those who come later do not have to pass between standing agents (Unreal's rule).
                float farthest = -1f;
                for (int i = 0; i < count; i++)
                {
                    float3 place = ZoneCrossings.GetPlace(Graph, behaviour, path.NextLaneHandle, i);
                    float distance = math.distancesq(place, transform.Position);
                    if (distance <= farthest || IsTaken(Holders, lane, place, behaviour.SlotSize, entity, false)) continue;
                    farthest = distance;
                    waiting.Slot = i;
                }
                if (waiting.Slot >= 0)
                {
                    Holders.Add(lane, new Holder { Entity = entity, Position = ZoneCrossings.GetPlace(Graph, behaviour, path.NextLaneHandle, waiting.Slot), Size = behaviour.SlotSize });
                    waiting.State = ZoneWaiting.Step.Walking;
                    ZoneCrossings.WalkToPlace(Graph, settings, behaviour, location, waiting.Slot, position, ref cachedLane, ref path);
                    return;
                }
                waiting.State = ZoneWaiting.Step.Retry;
                // not from the agent's own random stream, which decides where it goes
                waiting.RetryTime = Time + Random.CreateFromIndex(math.hash(new int2(entity.Index, (int)(Time * 100)))).NextFloat(0.5f, 1f);
                ZoneCrossings.Stand(Graph, settings, location, position, ref cachedLane, ref path);
            }
        }
    }

    /* Waiting places before a crossing. They follow from the crossing lane alone (Unreal: CreateWaitSlots). */
    public static class ZoneCrossings
    {
        /* Agents get their place when they are this near. */
        public const float ApproachDistance = 5f;
        public const int MaxPlaces = 32;

        public static bool IsCrossing(in ZoneGraph graph, in ZoneLaneStates.ReadOnly states, in ZoneAgentBehaviour behaviour, ZoneGraphLaneHandle lane) =>
            behaviour.CrossingTags.Mask != 0 && states.GetTags(ref graph.GetStorage(lane), lane.Index).ContainsAny(behaviour.CrossingTags);

        /* Agents that are already on a crossing walk on to its end, also when it is made of several lanes. */
        public static bool MustStop(in ZoneGraph graph, in ZoneLaneStates.ReadOnly states, in ZoneAgentBehaviour behaviour, ZoneGraphLaneHandle current, ZoneGraphLaneHandle next) =>
            states.IsStopped(graph.GetKey(next)) && !(IsCrossing(graph, states, behaviour, current) && IsCrossing(graph, states, behaviour, next));

        public static int CountPlaces(in ZoneGraph graph, in ZoneAgentBehaviour behaviour, ZoneGraphLaneHandle crossing)
        {
            ref var storage = ref graph.GetStorage(crossing);
            float space = storage.Lanes[crossing.Index].Width + math.csum(ZoneGraphQuery.GetFreeSpace(ref storage, crossing.Index));
            return behaviour.SlotSize > 0f ? math.clamp((int)math.round(space / behaviour.SlotSize), 1, MaxPlaces) : 1;
        }

        public static float3 GetPlace(in ZoneGraph graph, in ZoneAgentBehaviour behaviour, ZoneGraphLaneHandle crossing, int slot)
        {
            ref var storage = ref graph.GetStorage(crossing);
            var lane = storage.Lanes[crossing.Index];
            float2 space = ZoneGraphQuery.GetFreeSpace(ref storage, crossing.Index) + lane.Width * 0.5f;
            float3 forward = storage.LaneTangentVectors[lane.PointsBegin];
            float3 left = math.cross(forward, storage.LaneUpVectors[lane.PointsBegin]);
            float u = (slot + 0.5f) / CountPlaces(graph, behaviour, crossing);
            // On the right three quarters of the width and in zigzag, so that those who come across can pass.
            return storage.LanePoints[lane.PointsBegin] - forward * (behaviour.SlotOffset + (slot & 1) * behaviour.SlotSize * 0.5f)
                   - left * (space.y + behaviour.SlotSize * 0.5f - math.csum(space) * u * 0.75f);
        }

        internal static void WalkToPlace(in ZoneGraph graph, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour, in ZoneGraphLaneLocationFragment location, int slot, float3 position,
            ref ZoneGraphCachedLaneFragment cachedLane, ref ZoneGraphShortPath path)
        {
            cachedLane.CacheLaneData(ref graph.GetStorage(location.LaneHandle), location.LaneHandle, location.DistanceAlongLane, location.LaneLength, settings.CacheInflateDistance);
            path.RequestPath(cachedLane, new ZoneGraphShortPathRequest
            {
                StartPosition = position, TargetDistance = location.LaneLength - behaviour.SlotOffset, EndOfPathIntent = MovementAction.Stand,
                NextLaneHandle = path.NextLaneHandle, NextExitLinkType = path.NextExitLinkType,
                EndOfPathPosition = GetPlace(graph, behaviour, path.NextLaneHandle, slot), IsEndOfPathPositionSet = 1,
                IsBesideCentre = behaviour.WalksBesideCentre,
            }, location.DistanceAlongLane, settings.AgentRadius);
        }

        /* Stands where it is and keeps the lane it waits for. */
        internal static void Stand(in ZoneGraph graph, in ZoneGraphAgentSettings settings, in ZoneGraphLaneLocationFragment location, float3 position,
            ref ZoneGraphCachedLaneFragment cachedLane, ref ZoneGraphShortPath path)
        {
            var (next, link) = (path.NextLaneHandle, path.NextExitLinkType);
            cachedLane.CacheLaneData(ref graph.GetStorage(location.LaneHandle), location.LaneHandle, location.DistanceAlongLane, location.LaneLength, settings.CacheInflateDistance);
            path.RequestStand(cachedLane, location.DistanceAlongLane, position);
            path.NextLaneHandle = next;
            path.NextExitLinkType = link;
        }
    }
}
