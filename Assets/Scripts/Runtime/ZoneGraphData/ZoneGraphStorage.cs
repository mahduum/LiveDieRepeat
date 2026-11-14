using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData//note: move to zonedata.cs?
{
    /* The whole baked zone graph, built by ZoneGraphBuildSystem and stored as a blob on ZoneGraphDataSource.
       Everything is flat: zones -> lanes -> points/links are referenced by [Begin, End) index ranges.
       LanePoints, LaneUpVectors, LaneTangentVectors and LanePointProgressions are parallel arrays (same length, same index). */
    public struct ZoneGraphStorage//todo make dynamic buffer version, then the storage can be entity with various component buffers
    {
        public BlobArray<ZoneData> Zones;//look up by bvtree, entities? make ranges of entities, can be just an element
        public BlobArray<ZoneLaneData> Lanes;//entities?
        public BlobArray<float3> BoundaryPoints;//for debug drawings and calculating bounds
        public BlobArray<float3> LanePoints;
        public BlobArray<float3> LaneUpVectors;
        public BlobArray<float3> LaneTangentVectors;
        /*Distance travelled along the lane up to this point (0 at the lane start, lane length at the lane end), not `t`. todo but maybe can be inferred from `t`?`*/
        public BlobArray<float> LanePointProgressions;
        public BlobArray<ZoneLaneLinkData> LaneLinks;
        /*All zones combined bounds*/
        public MinMaxAABB Bounds;
        //ZoneGraphBVTree ZoneBVTree; todo
        public ZoneGraphDataHandle DataHandle;//for lookup by zone graph subsytem
    }

    //todo make a blob of zonegraphstorage? entity that moves may have pointer to a lane
}