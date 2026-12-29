using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData//note: move to zonedata.cs?
{
    /* The whole zone graph, built by ZoneGraphBuilder and published as a blob on ZoneGraphDataSource.
       Everything is flat: zones -> lanes -> points/links are referenced by [Begin, End) index ranges.
       LanePoints, LaneUpVectors, LaneTangentVectors and LanePointProgressions are parallel arrays (same length, same index). */
    public struct ZoneGraphStorage//todo make dynamic buffer version, then the storage can be entity with various component buffers
    {
        public BlobArray<ZoneData> Zones;//look up by bvtree, entities? make ranges of entities, can be just an element
        public BlobArray<ZoneLaneData> Lanes;//entities?
        /*Permanent identity of every lane, same index as Lanes*/
        public BlobArray<LaneKey> LaneKeys;
        /*Tags from the lane profile, without those of the road (ZoneLaneData.Tags has both). They tell which lanes belong together*/
        public BlobArray<ZoneGraphTagMask> LaneOwnTags;
        /*Changes when anything about the lane itself changes: points, width, tags, direction. Not its links*/
        public BlobArray<uint> LaneHashes;
        public BlobArray<float3> BoundaryPoints;//for debug drawings and calculating bounds
        public BlobArray<float3> LanePoints;
        public BlobArray<float3> LaneUpVectors;
        public BlobArray<float3> LaneTangentVectors;
        /*Distance travelled along the lane up to this point (0 at the lane start, lane length at the lane end), not `t`. todo but maybe can be inferred from `t`?`*/
        public BlobArray<float> LanePointProgressions;
        public BlobArray<ZoneLaneLinkData> LaneLinks;
        /*All zones combined bounds*/
        public MinMaxAABB Bounds;
        public BlobArray<ZoneTreeNode> ZoneTree;
        public ZoneGraphDataHandle DataHandle;
        /*Linked lanes may lie this far apart*/
        public float ConnectionTolerance;
        public ZoneGraphTagMask LaneConnectionMask;

        /*Every handle must pass this test before its index is used: in another graph the index means another lane or none*/
        public readonly bool Contains(ZoneGraphLaneHandle lane) => lane.IsValid() && lane.DataHandle == DataHandle;
    }

    //todo make a blob of zonegraphstorage? entity that moves may have pointer to a lane
}