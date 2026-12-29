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

    /* Saving and restoring agents. Main thread only. */
    public static class ZoneGraphAgents
    {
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
            if (place.Random != 0) entities.SetComponentData(agent, new ZoneGraphAgentRandom { Value = new Random { state = place.Random } });
            var location = new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default };
            var source = GetSource(entities);
            bool isFound = ZoneGraphQuery.FindLane(source.Graph, source.RoadRegions.AsReadOnly(), place.Lane, out var handle);
            if (isFound)
            {
                ref var storage = ref source.Graph.GetStorage(handle);
                int lane = handle.Index;
                ZoneGraphQuery.GetLaneLength(ref storage, (uint)lane, out float length);
                float distance = math.clamp(place.DistanceAlongLane, 0f, length);
                ZoneGraphQuery.CalculateLaneSegmentIndexAtDistance(ref storage, lane, distance, out int segment);
                float begin = storage.LanePointProgressions[segment], end = storage.LanePointProgressions[segment + 1];
                float t = end > begin ? (distance - begin) / (end - begin) : 0f;
                float3 direction = math.normalizesafe(storage.LanePoints[segment + 1] - storage.LanePoints[segment], math.forward());
                location.LaneHandle = handle;
                location.DistanceAlongLane = distance;
                location.LaneLength = length;

                var transform = entities.GetComponentData<LocalTransform>(agent);
                transform.Position = math.lerp(storage.LanePoints[segment], storage.LanePoints[segment + 1], t);
                transform.Rotation = quaternion.LookRotationSafe(direction, storage.LaneUpVectors[segment]);
                entities.SetComponentData(agent, transform);
            }
            entities.SetComponentData(agent, location);
            var path = entities.GetComponentData<ZoneGraphShortPath>(agent);
            path.Reset();
            path.LeftoverDistance = 0f;
            entities.SetComponentData(agent, path);
            var cachedLane = entities.GetComponentData<ZoneGraphCachedLaneFragment>(agent);
            cachedLane.Reset();
            entities.SetComponentData(agent, cachedLane);
            entities.SetComponentEnabled<LaneLost>(agent, false);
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
