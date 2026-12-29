using System;
using System.Collections.Generic;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ZoneGraphTestSupport
{
    /* All regions of a graph joined into one storage, in the order in which ZoneGraphBuilder builds a whole graph. So a graph made of regions can be
       compared with a full build, and tests need not care about regions. The generation is the version of the graph. */
    public sealed class FlatGraph : IDisposable
    {
        private BlobAssetReference<ZoneGraphStorage> _flat;
        private uint _version;

        /* The same blob until the graph changes. Not created while there is no graph. */
        public BlobAssetReference<ZoneGraphStorage> Get(in ZoneGraph graph)
        {
            if (graph.IsCreated && _flat.IsCreated && graph.Version == _version) return _flat;
            Dispose();
            if (!graph.IsCreated) return default;
            _version = graph.Version;
            return _flat = Join(graph);
        }

        public void Dispose()
        {
            if (_flat.IsCreated) _flat.Dispose();
            _flat = default;
        }

        private static BlobAssetReference<ZoneGraphStorage> Join(in ZoneGraph graph)
        {
            var zones = new List<(ulong road, int region, int zone)>();
            var newLane = new Dictionary<(int region, int lane), int>();
            int laneCount = 0, pointCount = 0, boundaryCount = 0;
            for (int r = 0; r < graph.Regions.Length; r++)
            {
                if (!graph.Regions[r].Storage.IsCreated) continue;
                ref var storage = ref graph.Regions[r].Storage.Value;
                for (int z = 0; z < storage.Zones.Length; z++) zones.Add((storage.Zones[z].RoadId, r, z));
                laneCount += storage.Lanes.Length;
                pointCount += storage.LanePoints.Length;
                boundaryCount += storage.BoundaryPoints.Length;
            }
            zones.Sort();
            foreach (var (_, r, z) in zones)
            {
                var zone = graph.Regions[r].Storage.Value.Zones[z];
                for (int lane = zone.LanesBegin; lane < zone.LanesEnd; lane++) newLane.Add((r, lane), newLane.Count);
            }

            using var builder = new BlobBuilder(Allocator.Temp);
            ref var flat = ref builder.ConstructRoot<ZoneGraphStorage>();
            var flatZones = builder.Allocate(ref flat.Zones, zones.Count);
            var lanes = builder.Allocate(ref flat.Lanes, laneCount);
            var keys = builder.Allocate(ref flat.LaneKeys, laneCount);
            var ownTags = builder.Allocate(ref flat.LaneOwnTags, laneCount);
            var hashes = builder.Allocate(ref flat.LaneHashes, laneCount);
            var points = builder.Allocate(ref flat.LanePoints, pointCount);
            var ups = builder.Allocate(ref flat.LaneUpVectors, pointCount);
            var tangents = builder.Allocate(ref flat.LaneTangentVectors, pointCount);
            var progressions = builder.Allocate(ref flat.LanePointProgressions, pointCount);
            var boundary = builder.Allocate(ref flat.BoundaryPoints, boundaryCount);
            var tree = builder.Allocate(ref flat.ZoneTree, zones.Count);
            flat.Bounds = MinMaxAABB.Empty;
            flat.DataHandle = new ZoneGraphDataHandle(0, graph.Version);

            var links = new List<ZoneLaneLinkData>();
            var linked = new NativeList<ZoneGraphLinkedLane>(Allocator.Temp);
            int nextLane = 0, nextPoint = 0, nextBoundary = 0;
            for (int i = 0; i < zones.Count; i++)
            {
                int r = zones[i].region;
                ref var storage = ref graph.Regions[r].Storage.Value;
                var zone = storage.Zones[zones[i].zone];
                int firstLane = nextLane, firstBoundary = nextBoundary;
                for (int source = zone.LanesBegin; source < zone.LanesEnd; source++, nextLane++)
                {
                    var lane = storage.Lanes[source];
                    int firstPoint = nextPoint;
                    for (int k = lane.PointsBegin; k < lane.PointsEnd; k++, nextPoint++)
                    {
                        points[nextPoint] = storage.LanePoints[k];
                        ups[nextPoint] = storage.LaneUpVectors[k];
                        tangents[nextPoint] = storage.LaneTangentVectors[k];
                        progressions[nextPoint] = storage.LanePointProgressions[k];
                    }
                    lane.PointsBegin = firstPoint;
                    lane.PointsEnd = nextPoint;
                    lane.ZoneIndex = i;
                    lane.LinksBegin = links.Count;
                    var handle = new ZoneGraphLaneHandle(source, new ZoneGraphDataHandle((uint)r, graph.Regions[r].Generation));
                    ZoneGraphQuery.GetLinkedLanes(graph, handle, ZoneLaneLinkType.All, ZoneLaneLinkFlags.All, ZoneLaneLinkFlags.None, linked);
                    int firstLink = links.Count;
                    foreach (var link in linked)
                    {
                        if (!graph.Contains(link.DestinationLaneHandle)) throw new InvalidOperationException("A link leads out of the graph.");
                        int target = newLane[((int)link.DestinationLaneHandle.DataHandle.Index, link.DestinationLaneHandle.Index)];
                        links.Add(new ZoneLaneLinkData { DestinationLaneIndex = target, Type = link.Type, Flags = link.Flags });
                    }
                    // those within the road stay first; a full build has the others by type and lane
                    int own = firstLink;
                    while (own < links.Count && links[own].DestinationLaneIndex >= newLane[(r, zone.LanesBegin)]
                                             && links[own].DestinationLaneIndex <= newLane[(r, zone.LanesEnd - 1)]) own++;
                    links.Sort(own, links.Count - own, Comparer<ZoneLaneLinkData>.Create((a, b) => a.Type != b.Type
                        ? (a.Type == ZoneLaneLinkType.Incoming ? -1 : 1) : a.DestinationLaneIndex.CompareTo(b.DestinationLaneIndex)));
                    lane.LinksEnd = links.Count;
                    lanes[nextLane] = lane;
                    keys[nextLane] = storage.LaneKeys[source];
                    ownTags[nextLane] = storage.LaneOwnTags[source];
                    hashes[nextLane] = storage.LaneHashes[source];
                }
                for (int k = zone.BoundaryPointsBegin; k < zone.BoundaryPointsEnd; k++) boundary[nextBoundary++] = storage.BoundaryPoints[k];
                zone.LanesBegin = firstLane;
                zone.LanesEnd = nextLane;
                zone.BoundaryPointsBegin = firstBoundary;
                zone.BoundaryPointsEnd = nextBoundary;
                flatZones[i] = zone;
                tree[i] = new ZoneTreeNode { Min = zone.Bounds.Min, Max = zone.Bounds.Max, Zone = i, Skip = i + 1 }; // a list, not a tree: slow but right
                flat.Bounds.Encapsulate(zone.Bounds);
                flat.LaneConnectionMask = storage.LaneConnectionMask;
            }
            var flatLinks = builder.Allocate(ref flat.LaneLinks, links.Count);
            for (int i = 0; i < links.Count; i++) flatLinks[i] = links[i];
            return builder.CreateBlobAssetReference<ZoneGraphStorage>(Allocator.Persistent);
        }
    }
}
