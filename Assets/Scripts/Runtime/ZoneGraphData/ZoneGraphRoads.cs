using Unity.Collections;
using Unity.Entities;

namespace Runtime.ZoneGraphData
{
    /* Last id given to a road created in the game. Ids are never reused. Baked roads have the top bit set and do not count here. */
    public struct ZoneRoadIdCounter : IComponentData
    {
        public ulong Last;
    }

    /* Creates roads while the game runs. A road is an ordinary entity: change its ZoneRoadPoint buffer or destroy the entity, and
       ZoneGraphBuildSystem rebuilds the graph. */
    public static class ZoneGraphRoads
    {
        /* The caller owns the profile blob and keeps it as long as the road exists. */
        public static Entity Create(EntityManager entities, BlobAssetReference<LaneProfileBlobAsset> profile, NativeArray<ZoneRoadPoint> points,
            bool isClosed = false, ZoneGraphTagMask tags = default)
        {
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAllRW<ZoneRoadIdCounter>()
                .WithOptions(EntityQueryOptions.IncludeSystems).Build(entities);
            ulong id = ++query.GetSingletonRW<ZoneRoadIdCounter>().ValueRW.Last;
            var entity = entities.CreateEntity(ComponentType.ReadWrite<ZoneRoad>(), ComponentType.ReadWrite<ZoneRoadPoint>());
            entities.SetComponentData(entity, new ZoneRoad { Id = id, IsClosed = isClosed, Tags = tags, Profile = profile });
            entities.GetBuffer<ZoneRoadPoint>(entity).AddRange(points);
            return entity;
        }
    }
}
