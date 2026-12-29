using System;
using System.Collections.Generic;
using Data;
using Runtime;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ZoneGraphTestSupport
{
    /* Builds a ZoneGraphStorage blob from code with the same ZoneShapeUtilities calls, in the same order, as
       ZoneGraphBuildSystem. For tests and benchmarks that need a graph without GameObjects or baking. */
    public sealed class ZoneGraphTestBuilder : IDisposable
    {
        private NativeList<float3> _boundaryPoints = new NativeList<float3>(Allocator.Persistent);
        private NativeList<ZoneData> _zones = new NativeList<ZoneData>(Allocator.Persistent);
        private NativeList<ZoneLaneData> _lanes = new NativeList<ZoneLaneData>(Allocator.Persistent);
        private NativeList<float3> _lanePoints = new NativeList<float3>(Allocator.Persistent);
        private NativeList<float3> _tangents = new NativeList<float3>(Allocator.Persistent);
        private NativeList<float3> _ups = new NativeList<float3>(Allocator.Persistent);
        private NativeList<float> _progressions = new NativeList<float>(Allocator.Persistent);
        private NativeList<ZoneShapeLaneInternalLink> _internalLinks = new NativeList<ZoneShapeLaneInternalLink>(Allocator.Persistent);
        private MinMaxAABB _bounds = MinMaxAABB.Empty;
        private readonly Dictionary<ZoneLaneDesc[], BlobAssetReference<LaneProfileBlobAsset>> _profiles =
            new Dictionary<ZoneLaneDesc[], BlobAssetReference<LaneProfileBlobAsset>>();

        public int LaneCount => _lanes.Length;

        public static ZoneLaneDesc Lane(float width, ZoneLaneDirection direction, uint tags = 0) =>
            new ZoneLaneDesc { _width = width, _direction = direction, _tags = new ZoneGraphTagMask(tags) };

        /* Points of a polyline, `spacing` metres apart (0 = only the corners). A corner point has the direction of the
           segment that starts there, like a sampled linear spline. */
        public static ZoneShapePoint[] Polyline(float spacing, params float3[] corners)
        {
            var points = new List<ZoneShapePoint>();
            for (int c = 0; c < corners.Length - 1; c++)
            {
                float length = math.distance(corners[c], corners[c + 1]);
                int steps = spacing > 0f ? math.max(1, (int)math.round(length / spacing)) : 1;
                float3 tangent = math.normalize(corners[c + 1] - corners[c]);
                bool isLast = c == corners.Length - 2;
                for (int i = 0; i < (isLast ? steps + 1 : steps); i++)
                {
                    points.Add(new ZoneShapePoint
                    {
                        Position = math.lerp(corners[c], corners[c + 1], (float)i / steps),
                        Tangent = tangent, Up = math.up(), Right = math.cross(math.up(), tangent),
                    });
                }
            }
            return points.ToArray();
        }

        /* Points of a closed road must end with a copy of the first one. */
        public void AddRoad(ZoneLaneDesc[] profile, ZoneShapePoint[] points, bool isClosed = false)
        {
            using var nativePoints = new NativeArray<ZoneShapePoint>(points, Allocator.Temp);
            ZoneShapeUtilities.AddShapeZoneData(ZoneShapeType.Spline, ref GetProfile(profile).Value, nativePoints, _boundaryPoints,
                _zones, _lanes, _lanePoints, _tangents, _ups, _progressions, ref _bounds, _internalLinks, isClosed);
        }

        public void AddRoad(ZoneLaneDesc[] profile, params float3[] corners) => AddRoad(profile, Polyline(0f, corners));

        public void AddJunction(ZoneLaneDesc[] profile, IReadOnlyList<ZoneShapePoint[]> paths)
        {
            var points = new NativeList<ZoneShapePoint>(Allocator.Temp);
            var ranges = new NativeArray<ZoneShapePathRange>(paths.Count, Allocator.Temp);
            for (int i = 0; i < paths.Count; i++)
            {
                int begin = points.Length;
                foreach (var point in paths[i]) points.Add(point);
                ranges[i] = new ZoneShapePathRange { Begin = begin, End = points.Length };
            }
            ZoneShapeUtilities.AddPolygonZoneData(ref GetProfile(profile).Value, points.AsArray(), ranges, _boundaryPoints, _zones, _lanes,
                _lanePoints, _tangents, _ups, _progressions, ref _bounds, _internalLinks);
        }

        /* Connects the lanes and returns a new blob owned by the caller. */
        public BlobAssetReference<ZoneGraphStorage> Build()
        {
            var links = ZoneShapeUtilities.ConnectLanes(_internalLinks, _lanes, _lanePoints, _tangents, _ups);
            var builder = new BlobBuilder(Allocator.Temp);
            ref var storage = ref builder.ConstructRoot<ZoneGraphStorage>();
            ZoneShapeUtilities.CopyToBlobArray(_boundaryPoints, ref storage.BoundaryPoints, ref builder);
            ZoneShapeUtilities.CopyToBlobArray(_zones, ref storage.Zones, ref builder);
            ZoneShapeUtilities.CopyToBlobArray(_lanes, ref storage.Lanes, ref builder);
            ZoneShapeUtilities.CopyToBlobArray(_lanePoints, ref storage.LanePoints, ref builder);
            ZoneShapeUtilities.CopyToBlobArray(_tangents, ref storage.LaneTangentVectors, ref builder);
            ZoneShapeUtilities.CopyToBlobArray(_ups, ref storage.LaneUpVectors, ref builder);
            ZoneShapeUtilities.CopyToBlobArray(_progressions, ref storage.LanePointProgressions, ref builder);
            ZoneShapeUtilities.CopyToBlobArray(links, ref storage.LaneLinks, ref builder);
            storage.Bounds = _bounds;
            storage.DataHandle = new ZoneGraphDataHandle(0, 1);
            var result = builder.CreateBlobAssetReference<ZoneGraphStorage>(Allocator.Persistent);
            builder.Dispose();
            return result;
        }

        private BlobAssetReference<LaneProfileBlobAsset> GetProfile(ZoneLaneDesc[] lanes)
        {
            if (_profiles.TryGetValue(lanes, out var existing)) return existing;
            var builder = new BlobBuilder(Allocator.Temp);
            ref var root = ref builder.ConstructRoot<LaneProfileBlobAsset>();
            var target = builder.Allocate(ref root.LaneDescriptions, lanes.Length);
            for (int i = 0; i < lanes.Length; i++)
            {
                target[i] = lanes[i];
                root.LanesTotalWidth += lanes[i]._width;
            }
            var blob = builder.CreateBlobAssetReference<LaneProfileBlobAsset>(Allocator.Persistent);
            builder.Dispose();
            _profiles.Add(lanes, blob);
            return blob;
        }

        public void Dispose()
        {
            foreach (var profile in _profiles.Values) profile.Dispose();
            _boundaryPoints.Dispose(); _zones.Dispose(); _lanes.Dispose(); _lanePoints.Dispose(); _tangents.Dispose();
            _ups.Dispose(); _progressions.Dispose(); _internalLinks.Dispose();
        }
    }
}
