using System;
using Data;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime
{
    public enum ZoneShapeType
    {
        Spline,
        /* Junction with hand-drawn paths. */
        Polygon,
        /* Junction whose lanes are found from its entries, see ZoneJunctionBuilder. */
        Junction
    }
}

namespace Runtime.ZoneGraphData
{
    /* One road or junction as it is baked and saved: control points (ZoneRoadPoint buffer), lane profile and tags. Junctions without
       hand-drawn paths have an empty point buffer, no profile and a ZoneJunctionEntry buffer instead.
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

    /* Rules for the lanes that start at an entry (Unreal: EZoneShapeLaneConnectionRestrictions, same values). */
    [Flags]
    public enum ZoneLaneRestrictions : byte
    {
        None = 0,
        NoLeftTurn = 1,
        NoRightTurn = 2,
        /* All lanes lead to the main destination, but only one to each of the others. */
        OneLanePerDestination = 4,
        MergeLanesToOneDestinationLane = 8,
    }

    /* A place where a road meets a junction. The order in the buffer does not matter. */
    [InternalBufferCapacity(0)]
    public struct ZoneJunctionEntry : IBufferElementData
    {
        public float3 Position;
        /* Into the junction. */
        public float3 Forward;
        public float3 Up;
        /* Profile as seen along Forward: a road that ends here has the same one, a road that starts here the reversed one. */
        public BlobAssetReference<LaneProfileBlobAsset> Profile;
        public bool ReverseProfile;
        public ZoneLaneRestrictions Restrictions;
        /* Permanent within the junction, part of the lane keys. */
        public ushort Id;
        /* The road end this entry was made for, 0 if unknown. Only for ZoneGraphRoads. */
        public ulong RoadId;
        public bool AtRoadStart;
    }

    /* A light on a road or junction: agents wait before the lanes that pass the filter while it is not open. A lane that several timers apply to is
       open when all of them are. Runs on the time of the game. */
    [Serializable]
    [InternalBufferCapacity(0)]
    public struct ZoneLaneTimer : IBufferElementData
    {
        public const int MaxPerRoad = 32;

        [Tooltip("Lanes of this road or junction that the timer stops, by their tags. Empty = all.")]
        public ZoneGraphTagFilter LaneFilter;
        [Tooltip("Seconds.")]
        [Min(0f)] public float OpenSeconds;
        [Min(0f)] public float StoppedSeconds;
        [Tooltip("Seconds by which this timer is ahead of others.")]
        public float Offset;

        public readonly bool IsOpen(double time)
        {
            double period = (double)OpenSeconds + StoppedSeconds;
            if (!(StoppedSeconds > 0f) || !(period < double.PositiveInfinity)) return true;
            double phase = math.fmod(time + Offset, period);
            return (phase < 0.0 ? phase + period : phase) < OpenSeconds;
        }
    }

    /* Blob version of IZoneLaneProfile: lane descs ordered from the shape's right edge to its left edge. */
    public struct LaneProfileBlobAsset
    {
        /* Tells profiles apart in routing rules, whatever their lanes are. */
        public ulong Id;
        public BlobArray<ZoneLaneDesc> LaneDescriptions;

        /* The caller owns the blob. Without an id, profiles with the same lanes are the same profile. */
        public static BlobAssetReference<LaneProfileBlobAsset> Create(ZoneLaneDesc[] lanes, ulong id = 0)
        {
            var builder = new BlobBuilder(Allocator.Temp);
            ref var root = ref builder.ConstructRoot<LaneProfileBlobAsset>();
            var target = builder.Allocate(ref root.LaneDescriptions, lanes.Length);
            var hash = new xxHash3.StreamingState(isHash64: true);
            for (int i = 0; i < lanes.Length; i++)
            {
                target[i] = lanes[i];
                ZoneRoadSet.Hash(ref hash, lanes[i]);
            }
            uint2 content = hash.DigestHash64();
            root.Id = id != 0 ? id : content.x | (ulong)content.y << 32;
            var blob = builder.CreateBlobAssetReference<LaneProfileBlobAsset>(Allocator.Persistent);
            builder.Dispose();
            return blob;
        }
    }

    /* Identity of a lane that survives rebuilds, unlike its index. StartEntry and EndEntry are the ids of the road points where
       the lane starts and ends (both the first point in closed roads); path p of a hand-drawn junction has the entries 2p and
       2p + 1. Ordinal is the id of the lane in its profile. In generated junctions the entries are those of ZoneJunctionEntry, and Ordinal
       holds both lane ids: the one it comes from << 16 | the one it leads to. */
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
