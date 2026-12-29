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
    /* Collects roads from code and builds them with ZoneGraphBuilder. For tests and benchmarks that need a graph without GameObjects or
       baking. Road ids count up from 1, so zones and lanes come out in the order in which the roads were added. */
    public sealed class ZoneGraphTestBuilder : IDisposable
    {
        public ZoneRoadSet Roads = new ZoneRoadSet(Allocator.Persistent);
        public ZoneGraphBuildSettings Settings = ZoneGraphBuildSettings.Default;
        private readonly Dictionary<ZoneLaneDesc[], BlobAssetReference<LaneProfileBlobAsset>> _profiles =
            new Dictionary<ZoneLaneDesc[], BlobAssetReference<LaneProfileBlobAsset>>();
        private ulong _lastId;

        public static ZoneLaneDesc Lane(float width, ZoneLaneDirection direction, uint tags = 0) =>
            new ZoneLaneDesc { _width = width, _direction = direction, _tags = new ZoneGraphTagMask(tags) };

        /* Sharp control points. */
        public static ZoneRoadPoint[] Polyline(params float3[] corners)
        {
            var points = new ZoneRoadPoint[corners.Length];
            for (int i = 0; i < corners.Length; i++)
            {
                points[i] = new ZoneRoadPoint { Position = corners[i], Up = math.up(), Id = (ushort)(i == 0 ? 0 : i == corners.Length - 1 ? 1 : i + 1) };
            }
            return points;
        }

        public void AddRoad(ZoneLaneDesc[] profile, params float3[] corners) => AddRoad(profile, Polyline(corners));

        public void AddRoad(ZoneLaneDesc[] profile, ZoneRoadPoint[] points, bool isClosed = false, uint roadTags = 0) =>
            Add(ZoneShapeType.Spline, isClosed, roadTags, points, profile);

        public void AddJunction(ZoneLaneDesc[] profile, IReadOnlyList<ZoneRoadPoint[]> paths)
        {
            var points = new List<ZoneRoadPoint>();
            for (int p = 0; p < paths.Count; p++)
            {
                foreach (var pathPoint in paths[p])
                {
                    var point = pathPoint;
                    point.Path = (ushort)p;
                    points.Add(point);
                }
            }
            Add(ZoneShapeType.Polygon, false, 0, points.ToArray(), profile);
        }

        private void Add(ZoneShapeType type, bool isClosed, uint roadTags, ZoneRoadPoint[] points, ZoneLaneDesc[] profile)
        {
            using var nativePoints = new NativeArray<ZoneRoadPoint>(points, Allocator.Temp);
            Roads.Add(++_lastId, type, isClosed, new ZoneGraphTagMask(roadTags), nativePoints, ref GetProfile(profile).Value);
        }

        /* Returns a new blob owned by the caller. */
        public BlobAssetReference<ZoneGraphStorage> Build()
        {
            Roads.SortAndRemoveDuplicates();
            return ZoneGraphBuilder.Build(Roads, Settings, new ZoneGraphDataHandle(0, 1));
        }

        public BlobAssetReference<LaneProfileBlobAsset> GetProfile(ZoneLaneDesc[] lanes)
        {
            if (_profiles.TryGetValue(lanes, out var existing)) return existing;
            var builder = new BlobBuilder(Allocator.Temp);
            ref var root = ref builder.ConstructRoot<LaneProfileBlobAsset>();
            var target = builder.Allocate(ref root.LaneDescriptions, lanes.Length);
            for (int i = 0; i < lanes.Length; i++) target[i] = lanes[i];
            var blob = builder.CreateBlobAssetReference<LaneProfileBlobAsset>(Allocator.Persistent);
            builder.Dispose();
            _profiles.Add(lanes, blob);
            return blob;
        }

        public void Dispose()
        {
            foreach (var profile in _profiles.Values) profile.Dispose();
            Roads.Dispose();
        }
    }
}
