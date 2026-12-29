using System;
using Data;
using Unity.Entities;
using Unity.Mathematics;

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
    /* One road or hand-drawn junction as it is baked and saved: control points (ZoneRoadPoint buffer), lane profile and tags.
       Lanes are never baked, ZoneGraphBuildSystem builds them in the editor and in the game with the same jobs. */
    public struct ZoneRoad : IComponentData
    {
        /* Permanent and never reused. Baked roads have the top bit set, see ZoneShapeAuthoringComponent. */
        public ulong Id;
        public ZoneShapeType Type;
        /* The last point connects to the first one and the lanes continue into themselves. */
        public bool IsClosed;
        /* Added to the tags of every lane. They count for agent filters, not for lane links: a tag that all lanes of a road
           share must not connect its car lanes with pedestrian lanes. */
        public ZoneGraphTagMask Tags;
        public BlobAssetReference<LaneProfileBlobAsset> Profile;
    }

    /* Control point of a cubic Bezier path in world space. */
    [InternalBufferCapacity(0)]
    public struct ZoneRoadPoint : IBufferElementData
    {
        public float3 Position;
        /* Bezier control points relative to Position, zero = sharp. */
        public float3 HandleIn;
        public float3 HandleOut;
        public float3 Up;
        /* Permanent within the road. The ids of the end points identify lanes, so they must not change when points are added. */
        public ushort Id;
        /* Hand-drawn junctions have several paths, stored one after the other. Always 0 in roads. */
        public ushort Path;
    }

    /* Blob version of IZoneLaneProfile: lane descs ordered from the shape's right edge to its left edge. */
    public struct LaneProfileBlobAsset
    {
        public BlobArray<ZoneLaneDesc> LaneDescriptions;
    }

    /* Identity of a lane that survives rebuilds, unlike its index. StartEntry and EndEntry are the ids of the road points where
       the lane starts and ends (both the first point in closed roads); path p of a hand-drawn junction has the entries 2p and
       2p + 1. Ordinal is the id of the lane in its profile. */
    public struct LaneKey : IEquatable<LaneKey>, IComparable<LaneKey>
    {
        public ulong Road;
        public ushort StartEntry;
        public ushort EndEntry;
        public uint Ordinal;

        private ulong Low => ((ulong)StartEntry << 48) | ((ulong)EndEntry << 32) | Ordinal;

        public bool IsValid() => Road != 0;
        public bool Equals(LaneKey other) => Road == other.Road && Low == other.Low;
        public override bool Equals(object obj) => obj is LaneKey other && Equals(other);
        public override int GetHashCode() => (int)math.hash(new uint4((uint)(Road >> 32), (uint)Road, (uint)(Low >> 32), (uint)Low));
        public int CompareTo(LaneKey other) => Road != other.Road ? Road.CompareTo(other.Road) : Low.CompareTo(other.Low);
        public override string ToString() => $"{Road:x}:{StartEntry}>{EndEntry}#{Ordinal}";
    }
}
