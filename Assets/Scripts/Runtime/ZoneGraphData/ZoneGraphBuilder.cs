using Data;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Builds a whole graph as one storage: for the preview, tools and tests. The game and the editor world build by regions with
       ZoneGraphRegionBuilder, from the same parts. */
    public static class ZoneGraphBuilder
    {
        /* Builds at once and returns a blob owned by the caller. `roads` must be prepared (ZoneRoadSet.Prepare). */
        public static BlobAssetReference<ZoneGraphStorage> Build(in ZoneRoadSet roads, in ZoneGraphBuildSettings settings, ZoneGraphDataHandle handle)
        {
            var geometry = new NativeList<RoadGeometry>(Allocator.TempJob);
            geometry.Resize(roads.Roads.Length, NativeArrayOptions.ClearMemory);
            var all = new NativeList<int>(roads.Roads.Length, Allocator.TempJob);
            for (int i = 0; i < roads.Roads.Length; i++) all.Add(i);
            BuildRoadJob.Schedule(roads, settings, all, geometry, Allocator.TempJob, 8, default).Complete();
            var output = new NativeReference<BlobAssetReference<ZoneGraphStorage>>(Allocator.TempJob);
            new AssembleJob { Roads = geometry.AsArray(), Settings = settings, Handle = handle, Output = output }.Run();
            var result = output.Value;
            geometry.Dispose();
            all.Dispose();
            output.Dispose();
            return result;
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct AssembleJob : IJob
        {
            public NativeArray<RoadGeometry> Roads;
            public ZoneGraphBuildSettings Settings;
            public ZoneGraphDataHandle Handle;
            [WriteOnly] public NativeReference<BlobAssetReference<ZoneGraphStorage>> Output;

            public void Execute()
            {
                Output.Value = ZoneGraphAssembler.Assemble(Roads, Settings, Handle);
                for (int i = 0; i < Roads.Length; i++) Roads[i].Dispose();
            }
        }
    }

    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public struct BuildRoadJob : IJobParallelForDefer
    {
        [ReadOnly] public NativeArray<ZoneRoadSet.Road> Roads;
        [ReadOnly] public NativeArray<ZoneRoadPoint> Points;
        [ReadOnly] public NativeArray<ZoneLaneDesc> Lanes;
        [ReadOnly] public NativeArray<ZoneRoadSet.Entry> Entries;
        public ZoneGraphBuildSettings Settings;
        public AllocatorManager.AllocatorHandle Allocator;
        /* No road twice, so no two workers write the same element. */
        [ReadOnly] public NativeArray<int> RoadsToBuild;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<RoadGeometry> Output;

        /* The lists may still be filled by `dependency`: `geometry` gets one element per road, and those listed in `roadsToBuild` are built.
           Fewer, larger batches occupy fewer workers. The caller owns the geometry. */
        public static JobHandle Schedule(in ZoneRoadSet roads, in ZoneGraphBuildSettings settings, NativeList<int> roadsToBuild, NativeList<RoadGeometry> geometry,
            AllocatorManager.AllocatorHandle allocator, int batchSize, JobHandle dependency) => new BuildRoadJob
        {
            Roads = roads.Roads.AsDeferredJobArray(), Points = roads.Points.AsDeferredJobArray(), Lanes = roads.Lanes.AsDeferredJobArray(),
            Entries = roads.Entries.AsDeferredJobArray(),
            Settings = settings, Allocator = allocator, RoadsToBuild = roadsToBuild.AsDeferredJobArray(), Output = geometry.AsDeferredJobArray(),
        }.Schedule(roadsToBuild, batchSize, dependency);

        public void Execute(int job)
        {
            int index = RoadsToBuild[job];
            var road = Roads[index];
            Output[index] = road.Type == ZoneShapeType.Junction
                ? ZoneJunctionBuilder.Build(road, Entries.GetSubArray(road.EntriesBegin, road.EntriesEnd - road.EntriesBegin), Lanes, Settings, Allocator)
                : ZoneShapeUtilities.BuildRoad(road, Points.GetSubArray(road.PointsBegin, road.PointsEnd - road.PointsBegin),
                Lanes.GetSubArray(road.LanesBegin, road.LanesEnd - road.LanesBegin), Settings, Allocator);
        }
    }

    /* Puts the roads behind each other, links lanes of different roads and writes the blob. Links of a lane, in this order: those within
       the road, then lanes ending at its start (Incoming), then lanes starting at its end (Outgoing), both by lane index. */
    internal static class ZoneGraphAssembler
    {
        public static BlobAssetReference<ZoneGraphStorage> Assemble(in NativeArray<RoadGeometry> roads, in ZoneGraphBuildSettings settings, ZoneGraphDataHandle handle)
        {
            int zoneCount = 0, laneCount = 0, pointCount = 0, boundaryCount = 0, innerLinkCount = 0;
            foreach (var road in roads)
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
            var ownTags = builder.Allocate(ref storage.LaneOwnTags, laneCount);
            var hashes = builder.Allocate(ref storage.LaneHashes, laneCount);
            var tree = builder.Allocate(ref storage.ZoneTree, ZoneTreeBuilder.NodeCount(zoneCount));
            var points = builder.Allocate(ref storage.LanePoints, pointCount);
            var tangents = builder.Allocate(ref storage.LaneTangentVectors, pointCount);
            var ups = builder.Allocate(ref storage.LaneUpVectors, pointCount);
            var progressions = builder.Allocate(ref storage.LanePointProgressions, pointCount);
            var boundary = builder.Allocate(ref storage.BoundaryPoints, boundaryCount);
            storage.Bounds = MinMaxAABB.Empty;
            storage.DataHandle = handle;
            storage.LaneConnectionMask = settings.LaneConnectionMask;

            var ends = new LaneEndGrid(laneCount);
            var zoneBounds = new NativeArray<MinMaxAABB>(zoneCount, Allocator.Temp);
            int zoneIndex = 0, laneBegin = 0, pointBegin = 0, boundaryBegin = 0;
            foreach (var road in roads)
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
                }
                CopyTo(road.Keys, ref keys, laneBegin);
                CopyTo(road.OwnTags, ref ownTags, laneBegin);
                CopyTo(road.Hashes, ref hashes, laneBegin);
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
                zoneBounds[zoneIndex] = zone.Bounds;
                zone.IsHandDrawn = road.Type == ZoneShapeType.Polygon;
                zone.IsJunction = road.Type != ZoneShapeType.Spline;
                zones[zoneIndex++] = zone;
                storage.Bounds.Encapsulate(zone.Bounds);
            }

            var nodes = ZoneTreeBuilder.Build(zoneBounds);
            for (int i = 0; i < nodes.Length; i++) tree[i] = nodes[i];

            var links = new NativeList<ZoneLaneLinkData>(innerLinkCount + laneCount * 2, Allocator.Temp);
            var found = new NativeList<int>(8, Allocator.Temp);
            int source = 0;
            foreach (var road in roads)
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
                        ends.Find(position, math.max(settings.ConnectionTolerance, ZoneGraphBuildSettings.HandDrawnTolerance), end == 0, found);
                        foreach (int other in found)
                        {
                            float tolerance = zones[lane.ZoneIndex].IsHandDrawn || zones[lanes[other].ZoneIndex].IsHandDrawn
                                ? ZoneGraphBuildSettings.HandDrawnTolerance : settings.ConnectionTolerance;
                            float3 otherPosition = points[end == 0 ? lanes[other].PointsEnd - 1 : lanes[other].PointsBegin];
                            if (lanes[other].ZoneIndex == lane.ZoneIndex || !(math.distance(position, otherPosition) < tolerance)
                                || !ZoneShapeUtilities.AreLaneTagsCompatible(ownTags[source], ownTags[other], settings.LaneConnectionMask)) continue;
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
            var result = builder.CreateBlobAssetReference<ZoneGraphStorage>(Allocator.Persistent);
            builder.Dispose();
            return result;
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
