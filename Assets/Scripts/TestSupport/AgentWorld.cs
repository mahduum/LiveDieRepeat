using System;
using Data;
using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace ZoneGraphTestSupport
{
    /* A small game: roads as entities, the background build and agents. */
    public sealed class AgentWorld : IDisposable
    {
        public const float DeltaTime = 0.1f, Speed = 7f;
        /* For all worlds that are made from now on. Test classes set it to run with few and with many regions. */
        public static float RegionSize = ZoneGraphBuildSettings.DefaultRegionSize;

        public readonly World World = new World("ZoneGraph game test");
        public readonly ZoneGraphTestBuilder Profiles = new ZoneGraphTestBuilder();
        private readonly EntityQuery _source;
        private readonly FlatGraph _flat = new FlatGraph();
        private double _time;

        public EntityManager Entities => World.EntityManager;
        public ZoneGraph Regions => _source.GetSingleton<ZoneGraphDataSource>().Graph;
        /* All regions in one. */
        public BlobAssetReference<ZoneGraphStorage> Graph => _flat.Get(Regions);
        /* Read by the main thread without waiting for jobs. */
        public uint Published => World.Unmanaged.GetUnsafeSystemRef<ZoneGraphPublishSystem>(World.GetExistingSystem<ZoneGraphPublishSystem>()).Published;
        public ref ZoneGraphBuildSystem Builder =>
            ref World.Unmanaged.GetUnsafeSystemRef<ZoneGraphBuildSystem>(World.GetExistingSystem<ZoneGraphBuildSystem>());

        public AgentWorld()
        {
            AddAgentSystems(World);
            var simulation = World.GetExistingSystemManaged<SimulationSystemGroup>();
            simulation.AddSystemToUpdateList(World.GetOrCreateSystem<ZoneGraphBuildSystem>());
            simulation.AddSystemToUpdateList(World.GetOrCreateSystem<ZoneGraphPublishSystem>());
            simulation.AddSystemToUpdateList(World.GetOrCreateSystem<ZoneClosedLaneSystem>());
            simulation.SortSystems();
            _source = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphDataSource>().WithOptions(EntityQueryOptions.IncludeSystems).Build(Entities);
            var settings = ZoneGraphBuildSettings.Default;
            settings.RegionSize = RegionSize;
            settings.SourceId = ulong.MaxValue; // others win
            Entities.AddComponentData(Entities.CreateEntity(), settings);
        }

        public void Dispose()
        {
            _flat.Dispose();
            World.Dispose();
            Profiles.Dispose();
        }

        /* Lanes are numbered by id, so a road with a lower id moves the lanes of all others to other indices. */
        public Entity AddRoad(ulong id, ZoneLaneDesc[] lanes, bool isClosed, uint tags, params float3[] corners)
        {
            var road = Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint));
            Entities.SetComponentData(road, new ZoneRoad { Id = id, IsClosed = isClosed, Tags = new ZoneGraphTagMask(tags), Profile = Profiles.GetProfile(lanes) });
            SetPoints(road, corners);
            return road;
        }

        public Entity AddRoad(ulong id, ZoneLaneDesc[] lanes, params float3[] corners) => AddRoad(id, lanes, false, 0, corners);

        public void SetPoints(Entity road, params float3[] corners)
        {
            var points = Entities.GetBuffer<ZoneRoadPoint>(road);
            points.Clear();
            foreach (var point in ZoneGraphTestBuilder.Polyline(corners)) points.Add(point);
        }

        public void SetLanes(Entity road, ZoneLaneDesc[] lanes)
        {
            var data = Entities.GetComponentData<ZoneRoad>(road);
            data.Profile = Profiles.GetProfile(lanes);
            Entities.SetComponentData(road, data);
        }

        /* Edits appear in the next frame, however long the build takes. */
        public void Build() => ZoneGraphBuildSystem.CompleteBuild(World);

        public void Step()
        {
            _time += DeltaTime;
            World.SetTime(new TimeData(_time, DeltaTime));
            World.GetExistingSystemManaged<SimulationSystemGroup>().Update();
        }

        public void Run(int frames)
        {
            for (int i = 0; i < frames; i++) Step();
            Entities.CompleteAllTrackedJobs();
        }

        public Entity AddAgent(float3 position, ZoneGraphTagFilter filter = default) => AddAgent(Entities, position, filter);
        public float3 Position(Entity agent) => Entities.GetComponentData<LocalTransform>(agent).Position;
        public ZoneGraphLaneLocationFragment Lane(Entity agent) => Entities.GetComponentData<ZoneGraphLaneLocationFragment>(agent);
        public bool IsLost(Entity agent) => Entities.IsComponentEnabled<LaneLost>(agent);
        public LaneKey Key(Entity agent) => Regions.GetKey(Lane(agent).LaneHandle);

        /* The components of ZoneGraphAgentAuthoring. */
        public static Entity AddAgent(EntityManager entities, float3 position, ZoneGraphTagFilter filter)
        {
            var agent = entities.CreateEntity(typeof(LocalTransform), typeof(ZoneGraphAgentSettings), typeof(ZoneGraphLaneLocationFragment),
                typeof(ZoneGraphCachedLaneFragment), typeof(ZoneGraphShortPath), typeof(FMassZoneGraphPathRequestFragment), typeof(MoveTarget),
                typeof(ZoneGraphAgentRandom), typeof(CurrentLaneChangedSignal), typeof(FollowPointPathDoneSignal), typeof(LaneLost));
            entities.SetComponentData(agent, LocalTransform.FromPosition(position));
            entities.SetComponentData(agent, new ZoneGraphAgentSettings { Speed = Speed, QueryRadius = 5f, CacheInflateDistance = 2f, AgentRadius = 0.5f, LaneFilter = filter });
            entities.SetComponentData(agent, new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default });
            entities.SetComponentData(agent, new ZoneGraphCachedLaneFragment { LaneHandle = ZoneGraphLaneHandle.Default });
            entities.SetComponentData(agent, new ZoneGraphShortPath { NextLaneHandle = ZoneGraphLaneHandle.Default });
            entities.SetComponentEnabled<CurrentLaneChangedSignal>(agent, false);
            entities.SetComponentEnabled<FollowPointPathDoneSignal>(agent, false);
            entities.SetComponentEnabled<LaneLost>(agent, false);
            return agent;
        }

        /* The systems that move agents. */
        public static void AddAgentSystems(World world)
        {
            var simulation = world.GetOrCreateSystemManaged<SimulationSystemGroup>();
            var receivers = world.GetOrCreateSystemManaged<SignalReceiverSystemGroup>();
            receivers.AddSystemToUpdateList(world.GetOrCreateSystem<ZoneGraphLaneNavigationSystem>());
            simulation.AddSystemToUpdateList(receivers);
            simulation.AddSystemToUpdateList(world.GetOrCreateSystem<SignalClearSystem>());
            simulation.AddSystemToUpdateList(world.GetOrCreateSystem<ZoneGraphPathFollowSystem>());
            simulation.AddSystemToUpdateList(world.GetOrCreateSystem<ZoneGraphAgentMoveSystem>());
            simulation.SortSystems();
        }
    }
}
