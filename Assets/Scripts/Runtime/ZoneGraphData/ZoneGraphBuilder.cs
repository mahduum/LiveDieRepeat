using Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Builds a ZoneGraphStorage blob from roads. The only builder: used by the editor, at load and by tests. */
    public static class ZoneGraphBuilder
    {
        /* Schedules the build. `roads` must be sorted (SortAndRemoveDuplicates). `geometry` has one element per road; the caller
           disposes it (DisposeGeometryJob) and owns the blob in `output`. */
        public static JobHandle Schedule(in ZoneRoadSet roads, in ZoneGraphBuildSettings settings, ZoneGraphDataHandle handle,
            NativeArray<RoadGeometry> geometry, NativeReference<BlobAssetReference<ZoneGraphStorage>> output,
            AllocatorManager.AllocatorHandle geometryAllocator, JobHandle dependency = default)
        {
            var build = new BuildRoadJob
            {
                Roads = roads.Roads.AsArray(), Points = roads.Points.AsArray(), Lanes = roads.Lanes.AsArray(),
                Settings = settings, Allocator = geometryAllocator, Output = geometry,
            }.ScheduleParallel(geometry.Length, 8, dependency);
            return new AssembleGraphJob { Roads = geometry, Settings = settings, Handle = handle, Output = output }.Schedule(build);
        }

        /* Builds at once and returns a blob owned by the caller. */
        public static BlobAssetReference<ZoneGraphStorage> Build(in ZoneRoadSet roads, in ZoneGraphBuildSettings settings, ZoneGraphDataHandle handle)
        {
            var geometry = new NativeArray<RoadGeometry>(roads.Roads.Length, Allocator.TempJob);
            var output = new NativeReference<BlobAssetReference<ZoneGraphStorage>>(Allocator.TempJob);
            Schedule(roads, settings, handle, geometry, output, Allocator.TempJob).Complete();
            var result = output.Value;
            output.Dispose();
            new DisposeGeometryJob { Roads = geometry }.Run();
            geometry.Dispose();
            return result;
        }
    }

    [BurstCompile]
    public struct BuildRoadJob : IJobFor
    {
        [ReadOnly] public NativeArray<ZoneRoadSet.Road> Roads;
        [ReadOnly] public NativeArray<ZoneRoadPoint> Points;
        [ReadOnly] public NativeArray<ZoneLaneDesc> Lanes;
        public ZoneGraphBuildSettings Settings;
        public AllocatorManager.AllocatorHandle Allocator;
        [WriteOnly] public NativeArray<RoadGeometry> Output;

        public void Execute(int index)
        {
            var road = Roads[index];
            Output[index] = ZoneShapeUtilities.BuildRoad(road, Points.GetSubArray(road.PointsBegin, road.PointsEnd - road.PointsBegin),
                Lanes.GetSubArray(road.LanesBegin, road.LanesEnd - road.LanesBegin), Settings, Allocator);
        }
    }

    [BurstCompile]
    public struct DisposeGeometryJob : IJob
    {
        public NativeArray<RoadGeometry> Roads;

        public void Execute()
        {
            for (int i = 0; i < Roads.Length; i++) Roads[i].Dispose();
        }
    }

    /* Puts the roads behind each other, links lanes of different roads and writes the blob. Links of a lane, in this order: those within
       the road, then lanes ending at its start (Incoming), then lanes starting at its end (Outgoing), both by lane index. */
    [BurstCompile]
    public struct AssembleGraphJob : IJob
    {
        [ReadOnly] public NativeArray<RoadGeometry> Roads;
        public ZoneGraphBuildSettings Settings;
        public ZoneGraphDataHandle Handle;
        [WriteOnly] public NativeReference<BlobAssetReference<ZoneGraphStorage>> Output;

        public void Execute()
        {
            int zoneCount = 0, laneCount = 0, pointCount = 0, boundaryCount = 0, innerLinkCount = 0;
            foreach (var road in Roads)
            {
                if (!road.HasZone) continue;
                zoneCount++;
                laneCount += road.Lanes.Length;
                pointCount += road.Points.Length;
                boundaryCount += road.Boundary.Length;
                innerLinkCount += road.Links.Length;
            }

            var builder = new BlobBuilder(Allocator.Temp);
            ref var storage = ref builder.ConstructRoot<ZoneGraphStorage>();
            var zones = builder.Allocate(ref storage.Zones, zoneCount);
            var lanes = builder.Allocate(ref storage.Lanes, laneCount);
            var keys = builder.Allocate(ref storage.LaneKeys, laneCount);
            var points = builder.Allocate(ref storage.LanePoints, pointCount);
            var tangents = builder.Allocate(ref storage.LaneTangentVectors, pointCount);
            var ups = builder.Allocate(ref storage.LaneUpVectors, pointCount);
            var progressions = builder.Allocate(ref storage.LanePointProgressions, pointCount);
            var boundary = builder.Allocate(ref storage.BoundaryPoints, boundaryCount);
            storage.Bounds = MinMaxAABB.Empty;
            storage.DataHandle = Handle;
            storage.ConnectionTolerance = Settings.ConnectionTolerance;

            var ends = new LaneEndGrid(laneCount);
            var linkTags = new NativeArray<ZoneGraphTagMask>(laneCount, Allocator.Temp);
            int zoneIndex = 0, laneBegin = 0, pointBegin = 0, boundaryBegin = 0;
            foreach (var road in Roads)
            {
                if (!road.HasZone) continue;
                for (int i = 0; i < road.Lanes.Length; i++)
                {
                    var lane = road.Lanes[i];
                    ends.Add(laneBegin + i, road.Points[lane.PointsBegin], road.Points[lane.PointsEnd - 1]);
                    lane.PointsBegin += pointBegin;
                    lane.PointsEnd += pointBegin;
                    lane.ZoneIndex = zoneIndex;
                    lanes[laneBegin + i] = lane; // link range still local
                    linkTags[laneBegin + i] = road.LinkTags[i];
                }
                CopyTo(road.Keys, ref keys, laneBegin);
                CopyTo(road.Points, ref points, pointBegin);
                CopyTo(road.Tangents, ref tangents, pointBegin);
                CopyTo(road.Ups, ref ups, pointBegin);
                CopyTo(road.Progressions, ref progressions, pointBegin);
                CopyTo(road.Boundary, ref boundary, boundaryBegin);

                var zone = road.Zone;
                zone.LanesBegin = laneBegin;
                zone.LanesEnd = laneBegin += road.Lanes.Length;
                zone.BoundaryPointsBegin = boundaryBegin;
                zone.BoundaryPointsEnd = boundaryBegin += road.Boundary.Length;
                pointBegin += road.Points.Length;
                zones[zoneIndex++] = zone;
                storage.Bounds.Encapsulate(zone.Bounds);
            }

            var links = new NativeList<ZoneLaneLinkData>(innerLinkCount + laneCount * 2, Allocator.Temp);
            var found = new NativeList<int>(8, Allocator.Temp);
            int source = 0;
            foreach (var road in Roads)
            {
                if (!road.HasZone) continue;
                int roadBegin = source;
                for (int i = 0; i < road.Lanes.Length; i++, source++)
                {
                    ref var lane = ref lanes[source];
                    int innerBegin = lane.LinksBegin, innerEnd = lane.LinksEnd;
                    lane.LinksBegin = links.Length;
                    for (int k = innerBegin; k < innerEnd; k++)
                    {
                        var link = road.Links[k];
                        link.DestinationLaneIndex += roadBegin;
                        links.Add(link);
                    }
                    for (int end = 0; end < 2; end++)
                    {
                        // our start touches their end, our end touches their start
                        float3 position = points[end == 0 ? lane.PointsBegin : lane.PointsEnd - 1];
                        ends.Find(position, Settings.ConnectionTolerance, end == 0, found);
                        foreach (int other in found)
                        {
                            if (lanes[other].ZoneIndex == lane.ZoneIndex
                                || !ZoneShapeUtilities.AreLaneTagsCompatible(linkTags[source], linkTags[other], Settings.LaneConnectionMask)) continue;
                            links.Add(new ZoneLaneLinkData
                            {
                                DestinationLaneIndex = other,
                                Type = end == 0 ? ZoneLaneLinkType.Incoming : ZoneLaneLinkType.Outgoing,
                            });
                        }
                    }
                    lane.LinksEnd = links.Length;
                }
            }

            var blobLinks = builder.Allocate(ref storage.LaneLinks, links.Length);
            for (int i = 0; i < links.Length; i++) blobLinks[i] = links[i];
            Output.Value = builder.CreateBlobAssetReference<ZoneGraphStorage>(Allocator.Persistent);
            builder.Dispose();
        }

        private static unsafe void CopyTo<T>(in UnsafeList<T> source, ref BlobBuilderArray<T> target, int begin) where T : unmanaged
        {
            UnityEngine.Assertions.Assert.IsTrue(begin + source.Length <= target.Length);
            if (source.Length > 0) UnsafeUtility.MemCpy((T*)target.GetUnsafePtr() + begin, source.Ptr, (long)source.Length * sizeof(T));
        }
    }

    /* Finds lane starts or lane ends near a point. Allocated in Temp memory, for use inside one job. */
    internal struct LaneEndGrid
    {
        private const float CellSize = 1.0f;

        private struct End
        {
            public float3 Position;
            public int Lane;
        }

        private NativeParallelMultiHashMap<int3, End> _cells; // x, z, 0 = start or 1 = end

        public LaneEndGrid(int laneCount)
        {
            _cells = new NativeParallelMultiHashMap<int3, End>(math.max(1, laneCount * 2), Allocator.Temp);
        }

        public void Add(int lane, float3 start, float3 end)
        {
            _cells.Add(new int3(Cell(start.xz), 0), new End { Position = start, Lane = lane });
            _cells.Add(new int3(Cell(end.xz), 1), new End { Position = end, Lane = lane });
        }

        /* Lanes whose end (or start) is closer than `radius`, in ascending order. */
        public void Find(float3 position, float radius, bool findEnds, NativeList<int> outLanes)
        {
            outLanes.Clear();
            int2 min = Cell(position.xz - radius), max = Cell(position.xz + radius);
            for (int x = min.x; x <= max.x; x++)
            {
                for (int z = min.y; z <= max.y; z++)
                {
                    foreach (var end in _cells.GetValuesForKey(new int3(x, z, findEnds ? 1 : 0)))
                    {
                        if (math.distancesq(end.Position, position) < radius * radius) outLanes.Add(end.Lane);
                    }
                }
            }
            if (outLanes.Length > 1) outLanes.Sort(); // the map returns values in no particular order
        }

        private static int2 Cell(float2 position) => (int2)math.floor(position / CellSize);
    }
}
