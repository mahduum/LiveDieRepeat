using System;
using System.Diagnostics;
using System.Threading;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Finished lanes of one road. All indices are local to the road, so it can be placed anywhere in a graph. */
    public struct RoadGeometry : IDisposable
    {
        /* RoadId 0: the road has no usable geometry and the lists are not created. */
        public ZoneData Zone;
        public ZoneShapeType Type;
        public UnsafeList<ZoneLaneData> Lanes;
        public UnsafeList<LaneKey> Keys;
        /* The lane's own tags, without those of the road: they decide about links. */
        public UnsafeList<ZoneGraphTagMask> OwnTags;
        public UnsafeList<uint> Hashes;
        public UnsafeList<float3> Points;
        public UnsafeList<float3> Tangents;
        public UnsafeList<float3> Ups;
        public UnsafeList<float> Progressions;
        /* Links between lanes of this road, lane by lane. */
        public UnsafeList<ZoneLaneLinkData> Links;
        public UnsafeList<float3> Boundary;

        public bool HasZone => Zone.RoadId != 0;

#if ENABLE_UNITY_COLLECTIONS_CHECKS
        /* UnsafeLists are not tracked by the safety system, so tests check for leaks with this. */
        private struct LiveCountKey { }
        private static readonly SharedStatic<int> s_liveCount = SharedStatic<int>.GetOrCreate<RoadGeometry, LiveCountKey>();
        public static int LiveCount => s_liveCount.Data;
#endif
        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        private static void Count(int change)
        {
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            Interlocked.Add(ref s_liveCount.Data, change);
#endif
        }

        internal RoadGeometry(in ZoneData zone, in RoadWork work, NativeList<float3> boundary, AllocatorManager.AllocatorHandle allocator)
        {
            Count(1);
            Zone = zone;
            Lanes = Copy(work.Lanes, allocator);
            Keys = Copy(work.Keys, allocator);
            OwnTags = Copy(work.OwnTags, allocator);
            Hashes = new UnsafeList<uint>(Lanes.Length, allocator);
            Points = Copy(work.Points, allocator);
            Tangents = Copy(work.Tangents, allocator);
            Ups = Copy(work.Ups, allocator);
            Progressions = Copy(work.Progressions, allocator);
            Links = Copy(work.Links, allocator);
            Boundary = Copy(boundary, allocator);
            foreach (var lane in Lanes) Hashes.AddNoResize(Hash(lane));
        }

        private readonly unsafe uint Hash(in ZoneLaneData lane)
        {
            var hash = new xxHash3.StreamingState(isHash64: true);
            long size = (long)(lane.PointsEnd - lane.PointsBegin) * sizeof(float3);
            hash.Update(Points.Ptr + lane.PointsBegin, (int)size);
            hash.Update(Tangents.Ptr + lane.PointsBegin, (int)size);
            hash.Update(Ups.Ptr + lane.PointsBegin, (int)size);
            hash.Update(lane.Width);
            hash.Update(lane.Tags.Mask);
            // agents also use the space beside the lane
            for (int i = lane.LinksBegin; i < lane.LinksEnd; i++)
            {
                if ((Links[i].Type & ZoneLaneLinkType.Adjacent) == 0) continue;
                hash.Update((uint)Links[i].Flags);
                hash.Update(Lanes[Links[i].DestinationLaneIndex].Width);
                hash.Update(OwnTags[Links[i].DestinationLaneIndex].Mask);
            }
            return hash.DigestHash64().x;
        }

        private static UnsafeList<T> Copy<T>(NativeList<T> source, AllocatorManager.AllocatorHandle allocator) where T : unmanaged
        {
            var result = new UnsafeList<T>(math.max(1, source.Length), allocator);
            unsafe
            {
                result.AddRangeNoResize(source.GetUnsafeReadOnlyPtr(), source.Length);
            }
            return result;
        }

        public void Dispose()
        {
            if (Lanes.IsCreated) Count(-1);
            Lanes.Dispose();
            Keys.Dispose();
            OwnTags.Dispose();
            Hashes.Dispose();
            Points.Dispose();
            Tangents.Dispose();
            Ups.Dispose();
            Progressions.Dispose();
            Links.Dispose();
            Boundary.Dispose();
        }
    }

    /* Growing lists while one road is built. */
    internal struct RoadWork
    {
        public NativeList<ZoneLaneData> Lanes;
        public NativeList<LaneKey> Keys;
        public NativeList<ZoneGraphTagMask> OwnTags;
        public NativeList<float3> Points, Tangents, Ups;
        public NativeList<float> Progressions;
        public NativeList<ZoneShapeLaneInternalLink> InternalLinks;
        public NativeList<ZoneLaneLinkData> Links;

        public RoadWork(Allocator allocator)
        {
            Lanes = new NativeList<ZoneLaneData>(allocator);
            Keys = new NativeList<LaneKey>(allocator);
            OwnTags = new NativeList<ZoneGraphTagMask>(allocator);
            Points = new NativeList<float3>(allocator);
            Tangents = new NativeList<float3>(allocator);
            Ups = new NativeList<float3>(allocator);
            Progressions = new NativeList<float>(allocator);
            InternalLinks = new NativeList<ZoneShapeLaneInternalLink>(allocator);
            Links = new NativeList<ZoneLaneLinkData>(allocator);
        }
    }
}
