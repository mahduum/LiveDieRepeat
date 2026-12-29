using System;
using System.Collections.Generic;
using Data;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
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
            /* Junctions only: range in Entries. */
            public int EntriesBegin, EntriesEnd;
            /* Set by ZoneRoadSnapping where the end was turned, else zero. Travel direction of the road. */
            public float3 StartDirection, EndDirection;
        }

        public struct Entry
        {
            public float3 Position, Forward, Up;
            public ulong ProfileId;
            /* Range in Lanes, already reversed if the entry is. */
            public int LanesBegin, LanesEnd;
            public ZoneLaneRestrictions Restrictions;
            public ushort Id;
        }

        public NativeList<Road> Roads;
        public NativeList<ZoneRoadPoint> Points;
        public NativeList<ZoneLaneDesc> Lanes;
        public NativeList<Entry> Entries;

        public ZoneRoadSet(AllocatorManager.AllocatorHandle allocator)
        {
            Roads = new NativeList<Road>(allocator);
            Points = new NativeList<ZoneRoadPoint>(allocator);
            Lanes = new NativeList<ZoneLaneDesc>(allocator);
            Entries = new NativeList<Entry>(allocator);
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

        public void AddJunction(ulong id, ZoneGraphTagMask tags, in NativeArray<ZoneJunctionEntry> entries)
        {
            var road = new Road { Id = id, Type = ZoneShapeType.Junction, Tags = tags, PointsBegin = Points.Length, PointsEnd = Points.Length,
                LanesBegin = Lanes.Length, LanesEnd = Lanes.Length, EntriesBegin = Entries.Length };
            foreach (var source in entries)
            {
                if (!source.Profile.IsCreated) continue;
                ref var profile = ref source.Profile.Value;
                var entry = new Entry { Position = source.Position, Forward = source.Forward, Up = source.Up, ProfileId = profile.Id,
                    Restrictions = source.Restrictions, Id = source.Id, LanesBegin = Lanes.Length };
                int count = profile.LaneDescriptions.Length;
                for (int i = 0; i < count; i++)
                {
                    Lanes.Add(source.ReverseProfile ? Mirror(profile.LaneDescriptions[count - 1 - i]) : profile.LaneDescriptions[i]);
                }
                entry.LanesEnd = Lanes.Length;
                Entries.Add(entry);
            }
            road.EntriesEnd = Entries.Length;
            Roads.Add(road);
        }

        /* The road with everything that belongs to it. */
        internal readonly ZoneRoadCopy Copy(int index, AllocatorManager.AllocatorHandle allocator)
        {
            var road = Roads[index];
            int lanesEnd = road.EntriesEnd > road.EntriesBegin ? Entries[road.EntriesEnd - 1].LanesEnd : road.LanesEnd;
            var copy = new ZoneRoadCopy
            {
                Road = road,
                Points = Slice(Points, road.PointsBegin, road.PointsEnd, allocator),
                Lanes = Slice(Lanes, road.LanesBegin, lanesEnd, allocator),
                Entries = Slice(Entries, road.EntriesBegin, road.EntriesEnd, allocator),
            };
            copy.Road = Shift(road, -road.PointsBegin, -road.LanesBegin, -road.EntriesBegin);
            for (int i = 0; i < copy.Entries.Length; i++) copy.Entries[i] = Shift(copy.Entries[i], -road.LanesBegin);
            return copy;
        }

        internal void Add(in ZoneRoadCopy copy)
        {
            int lanes = Lanes.Length;
            Roads.Add(Shift(copy.Road, Points.Length, lanes, Entries.Length));
            foreach (var point in copy.Points) Points.Add(point);
            foreach (var lane in copy.Lanes) Lanes.Add(lane);
            foreach (var entry in copy.Entries) Entries.Add(Shift(entry, lanes));
        }

        private static Road Shift(Road road, int points, int lanes, int entries)
        {
            road.PointsBegin += points;
            road.PointsEnd += points;
            road.LanesBegin += lanes;
            road.LanesEnd += lanes;
            road.EntriesBegin += entries;
            road.EntriesEnd += entries;
            return road;
        }

        private static Entry Shift(Entry entry, int lanes)
        {
            entry.LanesBegin += lanes;
            entry.LanesEnd += lanes;
            return entry;
        }

        private static UnsafeList<T> Slice<T>(in NativeList<T> list, int begin, int end, AllocatorManager.AllocatorHandle allocator) where T : unmanaged
        {
            var result = new UnsafeList<T>(math.max(1, end - begin), allocator);
            for (int i = begin; i < end; i++) result.AddNoResize(list[i]);
            return result;
        }

        /* The lane as seen from the other end of the road. */
        public static ZoneLaneDesc Mirror(ZoneLaneDesc lane)
        {
            lane._direction = lane._direction == ZoneLaneDirection.Forward ? ZoneLaneDirection.Backward
                : lane._direction == ZoneLaneDirection.Backward ? ZoneLaneDirection.Forward : lane._direction;
            return lane;
        }

        /* Must be called once before a build. Returns how many roads were dropped because of a double id. */
        public int Prepare(in ZoneGraphBuildSettings settings)
        {
            int dropped = SortAndRemoveDuplicates();
            ZoneRoadSnapping.Snap(ref this, settings);
            return dropped;
        }

        /* Makes the result independent of the order in which the roads were added. Of roads with the same id only the
           first one added stays (an error the caller reports);
           returns how many were dropped. */
        private int SortAndRemoveDuplicates()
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

        /* Equal content and settings give an equal hash. Field by field, because structs contain padding. */
        public readonly uint2 Hash(int roadIndex, in ZoneGraphBuildSettings settings)
        {
            var road = Roads[roadIndex];
            var hash = new xxHash3.StreamingState(isHash64: true);
            hash.Update(new float3(settings.ConnectionTolerance, settings.LaneSimplificationTolerance, settings.TessellationTolerance));
            hash.Update(settings.LaneConnectionMask.Mask);
            hash.Update(new uint4((uint)road.Id, (uint)(road.Id >> 32), (uint)road.Type | (road.IsClosed ? 256u : 0u), road.Tags.Mask));
            hash.Update(new int2(road.PointsEnd - road.PointsBegin, road.LanesEnd - road.LanesBegin));
            for (int i = road.PointsBegin; i < road.PointsEnd; i++)
            {
                var point = Points[i];
                hash.Update(new float3x4(point.Position, point.HandleIn, point.HandleOut, point.Up));
                hash.Update(new uint2(point.Id, point.Path));
            }
            for (int i = road.LanesBegin; i < road.LanesEnd; i++) Hash(ref hash, Lanes[i]);
            hash.Update(new float3x2(road.StartDirection, road.EndDirection));
            if (road.Type == ZoneShapeType.Junction)
            {
                hash.Update(new float2(settings.LaneConnectionAngle, settings.TurnThresholdAngle));
                hash.Update(settings.RoutingRules.Length);
                foreach (var rule in settings.RoutingRules) rule.Hash(ref hash);
                for (int i = road.EntriesBegin; i < road.EntriesEnd; i++)
                {
                    var entry = Entries[i];
                    hash.Update(new float3x3(entry.Position, entry.Forward, entry.Up));
                    hash.Update(new uint4((uint)entry.ProfileId, (uint)(entry.ProfileId >> 32), entry.Id | (uint)entry.Restrictions << 16, (uint)(entry.LanesEnd - entry.LanesBegin)));
                    for (int k = entry.LanesBegin; k < entry.LanesEnd; k++) Hash(ref hash, Lanes[k]);
                }
            }
            return hash.DigestHash64();
        }

        internal static void Hash(ref xxHash3.StreamingState hash, in ZoneLaneDesc lane) =>
            hash.Update(new uint4(math.asuint(lane._width), (uint)lane._direction, lane._tags.Mask, lane._id));

        public void Dispose()
        {
            Roads.Dispose();
            Points.Dispose();
            Lanes.Dispose();
            Entries.Dispose();
        }

        private struct RoadComparer : IComparer<Road>
        {
            public int Compare(Road a, Road b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.PointsBegin.CompareTo(b.PointsBegin);
        }
    }

    /* One road outside a ZoneRoadSet, all ranges start at 0. */
    internal struct ZoneRoadCopy : IDisposable
    {
        public ZoneRoadSet.Road Road;
        public UnsafeList<ZoneRoadPoint> Points;
        public UnsafeList<ZoneLaneDesc> Lanes;
        public UnsafeList<ZoneRoadSet.Entry> Entries;

        public void Dispose()
        {
            Points.Dispose();
            Lanes.Dispose();
            Entries.Dispose();
        }
    }
}
