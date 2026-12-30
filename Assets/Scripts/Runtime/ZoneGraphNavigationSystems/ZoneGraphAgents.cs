using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* Where an agent is, in a form that can be saved. */
    public struct ZoneAgentPlace
    {
        public LaneKey Lane;
        public float DistanceAlongLane;
        /* State of the agent's random generator. The turn it had already chosen is not saved, it chooses again. */
        public uint Random;
    }

    /* Adds components to an entity: with an EntityManager in the game, with a baker in the editor. */
    public interface IZoneAgentTarget
    {
        void Add<T>(in T value) where T : unmanaged, IComponentData;
        void AddDisabled<T>(in T value) where T : unmanaged, IComponentData, IEnableableComponent;
        void AddShared<T>(in T value) where T : unmanaged, ISharedComponentData;
    }

    /* Making, saving and restoring agents. Main thread only. */
    public static class ZoneGraphAgents
    {
        /* All components of an agent except its LocalTransform. The agent looks for the nearest lane from where it is. With random seed 0 the seed comes from the
           index of the entity. With steering they avoid each other, without it they follow their path exactly. For many agents, make one and instantiate it. */
        public static void AddComponents<T>(ref T target, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour = default, uint randomSeed = 0, ZoneAgentSteering? steering = null) where T : IZoneAgentTarget
        {
            target.Add(settings);
            var shared = behaviour;
            shared.Steers = steering.HasValue;
            target.AddShared(shared);
            if (steering.HasValue)
            {
                target.AddShared(steering.Value);
                target.Add(new ZoneAgentMotion());
                target.Add(new ZoneAgentStanding());
            }
            target.Add(new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default });
            target.Add(new ZoneGraphCachedLaneFragment { LaneHandle = ZoneGraphLaneHandle.Default });
            target.Add(new ZoneGraphShortPath { NextLaneHandle = ZoneGraphLaneHandle.Default });
            target.Add(new FMassZoneGraphPathRequestFragment());
            target.Add(new MoveTarget());
            target.Add(new ZoneGraphAgentRandom { Value = new Random { state = randomSeed } });
            target.AddDisabled(ZoneWaiting.Start);
            // signals this agent can receive, disabled until raised
            target.AddDisabled(new CurrentLaneChangedSignal());
            target.AddDisabled(new FollowPointPathDoneSignal());
            target.AddDisabled(new LaneLost());
        }

        public static void AddComponents(EntityManager entities, Entity entity, in ZoneGraphAgentSettings settings, in ZoneAgentBehaviour behaviour = default, uint randomSeed = 0, ZoneAgentSteering? steering = null)
        {
            var target = new EntityTarget { Entities = entities, Entity = entity };
            AddComponents(ref target, settings, behaviour, randomSeed, steering);
        }

        private struct EntityTarget : IZoneAgentTarget
        {
            public EntityManager Entities;
            public Entity Entity;

            public void Add<T>(in T value) where T : unmanaged, IComponentData => Entities.AddComponentData(Entity, value);

            public void AddDisabled<T>(in T value) where T : unmanaged, IComponentData, IEnableableComponent
            {
                Entities.AddComponentData(Entity, value);
                Entities.SetComponentEnabled<T>(Entity, false);
            }

            public void AddShared<T>(in T value) where T : unmanaged, ISharedComponentData => Entities.AddSharedComponent(Entity, value);
        }

        /* Lane is not valid for an agent without a lane. */
        public static ZoneAgentPlace GetPlace(EntityManager entities, Entity agent)
        {
            var place = new ZoneAgentPlace { Random = entities.GetComponentData<ZoneGraphAgentRandom>(agent).Value.state };
            var location = entities.GetComponentData<ZoneGraphLaneLocationFragment>(agent);
            var graph = GetSource(entities).Graph;
            if (graph.Contains(location.LaneHandle))
            {
                place.Lane = graph.GetKey(location.LaneHandle);
                place.DistanceAlongLane = location.DistanceAlongLane;
            }
            return place;
        }

        /* Puts the agent on its lane; one that was changing lanes is already put on the new one. False when the lane does not exist: the agent then looks for the nearest lane from where it is. */
        public static bool Place(EntityManager entities, Entity agent, in ZoneAgentPlace place)
        {
            // an agent that was just made has no seed yet, normally it gets one when it finds its first lane
            uint random = place.Random != 0 ? place.Random : entities.GetComponentData<ZoneGraphAgentRandom>(agent).Value.state;
            entities.SetComponentData(agent, new ZoneGraphAgentRandom { Value = random != 0 ? new Random { state = random } : Random.CreateFromIndex((uint)agent.Index) });
            var location = new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default };
            var source = GetSource(entities);
            bool isFound = ZoneGraphQuery.FindLane(source.Graph, source.RoadRegions.AsReadOnly(), place.Lane, out var handle);
            if (isFound)
            {
                ref var storage = ref source.Graph.GetStorage(handle);
                var spot = ZoneGraphQuery.GetLocation(ref storage, handle.Index, place.DistanceAlongLane);
                location.Set(ref storage, spot);
                var transform = entities.GetComponentData<LocalTransform>(agent);
                transform.Position = spot.Position;
                transform.Rotation = quaternion.LookRotationSafe(spot.Direction, spot.Up);
                entities.SetComponentData(agent, transform);
            }
            entities.SetComponentData(agent, location);
            var target = entities.GetComponentData<MoveTarget>(agent);
            target.StandStill(entities.GetComponentData<LocalTransform>(agent), entities.World.Time.ElapsedTime);
            entities.SetComponentData(agent, target);
            if (entities.HasComponent<ZoneAgentMotion>(agent))
            {
                entities.SetComponentData(agent, new ZoneAgentMotion());
                entities.SetComponentData(agent, new ZoneAgentStanding());
            }
            var path = entities.GetComponentData<ZoneGraphShortPath>(agent);
            path.Reset();
            path.LeftoverDistance = 0f;
            entities.SetComponentData(agent, path);
            var cachedLane = entities.GetComponentData<ZoneGraphCachedLaneFragment>(agent);
            cachedLane.Reset();
            entities.SetComponentData(agent, cachedLane);
            entities.SetComponentEnabled<LaneLost>(agent, false);
            entities.SetComponentEnabled<ZoneWaiting>(agent, false);
            entities.SetComponentEnabled<FollowPointPathDoneSignal>(agent, isFound);
            return isFound;
        }

        private static ZoneGraphDataSource GetSource(EntityManager entities)
        {
            entities.CompleteDependencyBeforeRO<ZoneGraphDataSource>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphDataSource>().WithOptions(EntityQueryOptions.IncludeSystems).Build(entities);
            return query.GetSingleton<ZoneGraphDataSource>();
        }
    }
}
