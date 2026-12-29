using Data;
using Unity.Entities;
using Unity.Mathematics;
using Utilities;

/* Data a baked shape entity carries and the graph builder reads. Lives in the runtime assembly because the builder
   (ZoneShapeUtilities) needs it; ZoneShapeAuthoringComponent fills it. */
namespace Runtime
{
    public enum ZoneShapeType
    {
        Spline,
        Polygon
    }
}

namespace Runtime.ZoneGraphData
{
    /* Polygon shapes only: [Begin, End) range of one path inside the entity's ZoneShapePoint buffer. */
    public struct ZoneShapePathRange : IBufferElementData
    {
        public int Begin;
        public int End;
    }
    /* Marks a baked sub shape entity and stores its type. Enableable so it can later mean "registered in the hash grid"
       (the Unreal builder registers shapes in a grid before building); currently always enabled. */
    public struct RegisteredShapeComponent : IComponentData, IEnableableComponent//todo enableable??
    {
        public ZoneShapeType ShapeType;
        /* The road is a ring: its last point repeats the first one and its lanes continue into themselves. */
        public bool IsClosed;
    }

    /* World bounds of the sub shape curve (without lane width), meant for hash grid registration. */
    public struct HashGrid2dBoundsComponent : IComponentData
    {
        public MinMaxAABB Bounds;
    }

    /* Grid cell the shape was registered to (needed to remove/move it in the grid). Not filled yet. */
    public struct CellLocationComponent : IComponentData
    {
        public HierarchicalHashGrid2D<Entity>.CellLocation CellLocation;
    }

    /* Lane profile of the shape, shared (de-duplicated by the baker blob store) between shapes with identical profiles. */
    public struct LaneProfileComponent : IComponentData
    {
        public BlobAssetReference<LaneProfileBlobAsset> LaneProfile;
    }

    /* Blob version of IZoneLaneProfile: lane descs ordered from the shape's right edge to its left edge. */
    public struct LaneProfileBlobAsset
    {
        public float LanesTotalWidth;
        public BlobArray<ZoneLaneDesc> LaneDescriptions;
    }
    
    /* Placeholder for incremental rebuilds: list of sub shape entities that changed. Not used yet. */
    public struct ZoneShapeChangesComponent : IBufferElementData
    {
        public Entity ChangedEntity;
    }
}
