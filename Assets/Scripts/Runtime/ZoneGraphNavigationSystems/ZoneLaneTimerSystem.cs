using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* Stops and opens the lanes of roads that have timers (ZoneLaneTimer), like traffic lights. The lane states are only touched when a light changes or the road was
       built again. */
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(ZoneGraphPublishSystem))]
    [UpdateBefore(typeof(SignalReceiverSystemGroup))]
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public partial struct ZoneLaneTimerSystem : ISystem
    {
        private struct Light
        {
            /* One bit per timer, set = open. */
            public uint Open;
            public int Region;
            public uint Generation, Resets;
            /* Of the lane filters: which lanes the timers apply to. */
            public uint Filters;
            /* Last frame in which the road had timers. */
            public uint Frame;
        }

        private NativeHashMap<ulong, Light> _lights;
        /* Lanes that a timer stopped, with ZoneLaneStates.Resets at that time. Lanes that somebody else stopped are not opened when the timer is gone. */
        private NativeHashMap<LaneKey, uint> _held;
        private EntityQuery _roads;
        private uint _frame;

        public void OnCreate(ref SystemState state)
        {
            _lights = new NativeHashMap<ulong, Light>(16, Allocator.Persistent);
            _held = new NativeHashMap<LaneKey, uint>(16, Allocator.Persistent);
            _roads = SystemAPI.QueryBuilder().WithAll<ZoneLaneTimer, ZoneRoad>().Build();
            state.RequireForUpdate<ZoneGraphDataSource>();
            state.RequireForUpdate<ZoneRoadRegistry>();
        }

        public void OnDestroy(ref SystemState state)
        {
            state.CompleteDependency();
            _lights.Dispose();
            _held.Dispose();
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnUpdate(ref SystemState state)
        {
            bool hasTimers = !_roads.IsEmptyIgnoreFilter;
            if (!hasTimers && _frame == 0) return; // there never were any
            var source = SystemAPI.GetSingleton<ZoneGraphDataSource>();
            if (!source.Graph.IsCreated) return;
            _frame = hasTimers ? _frame + 1 : 0;
            var states = SystemAPI.GetSingletonRW<ZoneLaneStates>().ValueRO;
            state.Dependency = new SwitchJob
            {
                Graph = source.Graph, RoadRegions = source.RoadRegions.AsReadOnly(), Replaced = SystemAPI.GetSingleton<ZoneRoadRegistry>().Replaced.AsReadOnly(),
                Runtime = SystemAPI.GetComponentLookup<ZoneRuntimeRoad>(true), Stopped = states.Stopped, Lights = _lights, Held = _held, Resets = states.Resets, Frame = _frame, Time = SystemAPI.Time.ElapsedTime,
            }.Schedule(state.Dependency);
            state.Dependency = new ForgetJob { Stopped = states.Stopped, Lights = _lights, Held = _held, Resets = states.Resets, Frame = _frame }.Schedule(state.Dependency);
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct SwitchJob : IJobEntity
        {
            public ZoneGraph Graph;
            [ReadOnly] public NativeHashMap<ulong, int>.ReadOnly RoadRegions;
            [ReadOnly] public NativeHashSet<ulong>.ReadOnly Replaced;
            [ReadOnly] public ComponentLookup<ZoneRuntimeRoad> Runtime;
            public NativeHashSet<LaneKey> Stopped;
            public NativeHashMap<ulong, Light> Lights;
            public NativeHashMap<LaneKey, uint> Held;
            public uint Resets, Frame;
            public double Time;

            private void Execute(Entity entity, in ZoneRoad road, in DynamicBuffer<ZoneLaneTimer> timers)
            {
                if (timers.Length == 0 || (Replaced.Contains(road.Id) && !Runtime.HasComponent(entity)) || !RoadRegions.TryGetValue(road.Id, out int region)) return;
                var light = new Light { Region = region, Generation = Graph.Regions[region].Generation, Resets = Resets, Frame = Frame };
                for (int i = 0; i < timers.Length && i < ZoneLaneTimer.MaxPerRoad; i++)
                {
                    if (timers[i].IsOpen(Time)) light.Open |= 1u << i;
                    var filter = timers[i].LaneFilter;
                    light.Filters = math.hash(new uint4(light.Filters, filter.AnyTags.Mask, filter.AllTags.Mask, filter.NotTags.Mask));
                }
                bool isKnown = Lights.TryGetValue(road.Id, out var before);
                Lights[road.Id] = light;
                if (isKnown && before.Open == light.Open && before.Filters == light.Filters && before.Region == light.Region && before.Generation == light.Generation && before.Resets == light.Resets) return;

                ref var storage = ref Graph.Regions[region].Storage.Value;
                if (isKnown && before.Generation != light.Generation) ReleaseMissingLanes(ref storage, road.Id);
                int zone = ZoneGraphQuery.FindZone(ref storage, road.Id);
                if (zone < 0) return;
                for (int lane = storage.Zones[zone].LanesBegin; lane < storage.Zones[zone].LanesEnd; lane++)
                {
                    bool hasTimer = false, isStopped = false;
                    for (int i = 0; i < timers.Length && i < ZoneLaneTimer.MaxPerRoad; i++)
                    {
                        if (!timers[i].LaneFilter.Pass(storage.Lanes[lane].Tags)) continue;
                        hasTimer = true;
                        isStopped |= (light.Open & (1u << i)) == 0;
                    }
                    var key = storage.LaneKeys[lane];
                    if (!hasTimer) Release(key, Stopped, Held, Resets);
                    else if (isStopped)
                    {
                        Stopped.Add(key);
                        Held[key] = Resets;
                    }
                    else
                    {
                        Stopped.Remove(key);
                        Held.Remove(key);
                    }
                }
            }

            private void ReleaseMissingLanes(ref ZoneGraphStorage storage, ulong road)
            {
                foreach (var key in GetHeld(Held, road))
                {
                    if (ZoneGraphQuery.FindLane(ref storage, key) < 0) Release(key, Stopped, Held, Resets);
                }
            }
        }

        private static NativeList<LaneKey> GetHeld(NativeHashMap<LaneKey, uint> held, ulong road)
        {
            var lanes = new NativeList<LaneKey>(Allocator.Temp);
            foreach (var pair in held)
            {
                if (pair.Key.Road == road) lanes.Add(pair.Key);
            }
            return lanes;
        }

        private static void Release(in LaneKey lane, NativeHashSet<LaneKey> stopped, NativeHashMap<LaneKey, uint> held, uint resets)
        {
            if (!held.TryGetValue(lane, out uint heldSince)) return;
            held.Remove(lane);
            if (heldSince == resets) stopped.Remove(lane);
        }

        /* Lanes whose timers are gone are not stopped any more. */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct ForgetJob : IJob
        {
            public NativeHashSet<LaneKey> Stopped;
            public NativeHashMap<ulong, Light> Lights;
            public NativeHashMap<LaneKey, uint> Held;
            public uint Resets, Frame;

            public void Execute()
            {
                var gone = new NativeList<ulong>(Allocator.Temp);
                foreach (var pair in Lights)
                {
                    if (pair.Value.Frame != Frame) gone.Add(pair.Key);
                }
                foreach (ulong road in gone)
                {
                    Lights.Remove(road);
                    foreach (var key in GetHeld(Held, road)) Release(key, Stopped, Held, Resets);
                }
            }
        }
    }
}
