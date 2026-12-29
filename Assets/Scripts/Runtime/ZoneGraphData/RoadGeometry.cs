using System;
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
        public UnsafeList<ZoneLaneData> Lanes;
        public UnsafeList<LaneKey> Keys;
        /* The lane's own tags, without those of the road: they decide about links. */
        public UnsafeList<ZoneGraphTagMask> LinkTags;
        public UnsafeList<float3> Points;
        public UnsafeList<float3> Tangents;
        public UnsafeList<float3> Ups;
        public UnsafeList<float> Progressions;
        /* Links between lanes of this road, lane by lane. */
        public UnsafeList<ZoneLaneLinkData> Links;
        public UnsafeList<float3> Boundary;

        public bool HasZone => Zone.RoadId != 0;

        internal RoadGeometry(in ZoneData zone, in RoadWork work, NativeList<float3> boundary, AllocatorManager.AllocatorHandle allocator)
        {
            Zone = zone;
            Lanes = Copy(work.Lanes, allocator);
            Keys = Copy(work.Keys, allocator);
            LinkTags = Copy(work.LinkTags, allocator);
            Points = Copy(work.Points, allocator);
            Tangents = Copy(work.Tangents, allocator);
            Ups = Copy(work.Ups, allocator);
            Progressions = Copy(work.Progressions, allocator);
            Links = Copy(work.Links, allocator);
            Boundary = Copy(boundary, allocator);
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
            Lanes.Dispose();
            Keys.Dispose();
            LinkTags.Dispose();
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
        public NativeList<ZoneGraphTagMask> LinkTags;
        public NativeList<float3> Points, Tangents, Ups;
        public NativeList<float> Progressions;
        public NativeList<ZoneShapeLaneInternalLink> InternalLinks;
        public NativeList<ZoneLaneLinkData> Links;

        public RoadWork(Allocator allocator)
        {
            Lanes = new NativeList<ZoneLaneData>(allocator);
            Keys = new NativeList<LaneKey>(allocator);
            LinkTags = new NativeList<ZoneGraphTagMask>(allocator);
            Points = new NativeList<float3>(allocator);
            Tangents = new NativeList<float3>(allocator);
            Ups = new NativeList<float3>(allocator);
            Progressions = new NativeList<float>(allocator);
            InternalLinks = new NativeList<ZoneShapeLaneInternalLink>(allocator);
            Links = new NativeList<ZoneLaneLinkData>(allocator);
        }
    }
}
