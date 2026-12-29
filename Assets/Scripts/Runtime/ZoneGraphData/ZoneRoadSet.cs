using System;
using System.Collections.Generic;
using Data;
using Unity.Collections;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Everything the builder reads, copied out of the world so that jobs do not depend on entities or on blobs of a subscene. */
    public struct ZoneRoadSet : IDisposable
    {
        public struct Road
        {
            public ulong Id;
            public ZoneShapeType Type;
            public bool IsClosed;
            public ZoneGraphTagMask Tags;
            /* Ranges in Points and Lanes. */
            public int PointsBegin, PointsEnd;
            public int LanesBegin, LanesEnd;
        }

        public NativeList<Road> Roads;
        public NativeList<ZoneRoadPoint> Points;
        public NativeList<ZoneLaneDesc> Lanes;

        public ZoneRoadSet(AllocatorManager.AllocatorHandle allocator)
        {
            Roads = new NativeList<Road>(allocator);
            Points = new NativeList<ZoneRoadPoint>(allocator);
            Lanes = new NativeList<ZoneLaneDesc>(allocator);
        }

        public void Add(ulong id, ZoneShapeType type, bool isClosed, ZoneGraphTagMask tags, in NativeArray<ZoneRoadPoint> points, ref LaneProfileBlobAsset profile)
        {
            var road = new Road { Id = id, Type = type, IsClosed = isClosed, Tags = tags, PointsBegin = Points.Length, LanesBegin = Lanes.Length };
            Points.AddRange(points);
            for (int i = 0; i < profile.LaneDescriptions.Length; i++) Lanes.Add(profile.LaneDescriptions[i]);
            road.PointsEnd = Points.Length;
            road.LanesEnd = Lanes.Length;
            Roads.Add(road);
        }

        /* Makes the result independent of the order in which the roads were added. Of roads with the same id only the
           first one added stays (an error the caller reports);
           returns how many were dropped. */
        public int SortAndRemoveDuplicates()
        {
            Roads.Sort(new RoadComparer());
            int kept = 0;
            for (int i = 0; i < Roads.Length; i++)
            {
                if (kept > 0 && Roads[i].Id == Roads[kept - 1].Id) continue;
                Roads[kept++] = Roads[i];
            }
            int dropped = Roads.Length - kept;
            Roads.Resize(kept, NativeArrayOptions.UninitializedMemory);
            return dropped;
        }

        /* Equal content gives an equal hash. Call after SortAndRemoveDuplicates; field by field, because structs contain padding. */
        public uint2 ContentHash()
        {
            var hash = new xxHash3.StreamingState(isHash64: true);
            hash.Update(Roads.Length);
            foreach (var road in Roads)
            {
                hash.Update(new uint4((uint)road.Id, (uint)(road.Id >> 32), (uint)road.Type | (road.IsClosed ? 256u : 0u), road.Tags.Mask));
                hash.Update(new uint4((uint)(road.PointsEnd - road.PointsBegin), (uint)(road.LanesEnd - road.LanesBegin), 0, 0));
                for (int i = road.PointsBegin; i < road.PointsEnd; i++)
                {
                    var point = Points[i];
                    hash.Update(new uint4(math.asuint(point.Position), point.Id));
                    hash.Update(new uint4(math.asuint(point.HandleIn), point.Path));
                    hash.Update(new uint4(math.asuint(point.HandleOut), 0));
                    hash.Update(new uint4(math.asuint(point.Up), 0));
                }
                for (int i = road.LanesBegin; i < road.LanesEnd; i++)
                {
                    var lane = Lanes[i];
                    hash.Update(new uint4(math.asuint(lane._width), (uint)lane._direction, lane._tags.Mask, lane._id));
                }
            }
            return hash.DigestHash64();
        }

        public void Dispose()
        {
            Roads.Dispose();
            Points.Dispose();
            Lanes.Dispose();
        }

        private struct RoadComparer : IComparer<Road>
        {
            public int Compare(Road a, Road b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.PointsBegin.CompareTo(b.PointsBegin);
        }
    }
}
