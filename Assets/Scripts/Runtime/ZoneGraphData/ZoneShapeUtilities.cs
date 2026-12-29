using System.Collections.Generic;
using System.Linq;
using Data;
using DataUtilities;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Build-time helpers for the zone graph (port of Unreal's ZoneGraphBuilder / UE::ZoneShape::Utilities).
       The live path is: AddShapeZoneData (per shape) -> ConnectLanes (once for all lanes) -> CopyToBlobArray. */
    public static class ZoneShapeUtilities
    {
        /* Max distance between two lane ends that still connect. */
        public const float ConnectionTolerance = 0.2f;

        /* Max distance (m) a removed point may lie from the simplified lane. */
        public const float LaneSimplificationTolerance = 0.05f;

        /* Same for the centre line, before lanes are offset from it. Only removes samples that carry no shape: directions
           taken from neighbouring samples 1 cm apart would be dominated by float rounding far from the origin. */
        private const float PathSimplificationTolerance = 0.002f;

        /* Shorter paths have no usable direction and are skipped. */
        private const float MinPathLength = 0.01f;

        /*Appends one spline shape (= one zone) to the flat build lists:
          1. Boundary: left edge forward then right edge backward, so the points form a closed outline.
          2. Lanes (AppendLanes), including internal adjacent links between neighbouring lanes of the spline.
          3. Progressions (distance along lane per point) and bounds.
          A shape without length (no points, or all in one place) is skipped. Closed shapes must repeat their first point at
          the end; their lanes are linked to themselves (Unreal leaves rings unlinked).*/
        public static void AddShapeZoneData(
            ZoneShapeType shapeType,
            ref LaneProfileBlobAsset laneProfile,
            in NativeArray<ZoneShapePoint> shapePoints,
            NativeList<float3> boundaryPoints,
            NativeList<ZoneData> zones,
            NativeList<ZoneLaneData> lanes,
            NativeList<float3> lanePoints,
            NativeList<float3> laneTangentVectors,
            NativeList<float3> laneUpVectors,
            NativeList<float> lanePointProgressions,
            ref MinMaxAABB storageBounds, NativeList<ZoneShapeLaneInternalLink>/*out list*/ internalLinks/*,zone tags*/,
            bool isClosed = false)
        {
            var path = new NativeList<ZoneShapePoint>(Allocator.Temp);
            if (!PreparePath(shapePoints, laneProfile.LanesTotalWidth * 0.5f, isClosed, path))
            {
                path.Dispose();
                return;
            }

            //todo somewhere points should be adjusted for snapped connections... here or before
            //since this only appends data, keep the corrections out of it
            //todo reserve snapping logic for later

            int zoneIndex = zones.Length;
            var zone = new ZoneData();
            //todo set zone tags

            zone.BoundaryPointsBegin = boundaryPoints.Length;
            AppendPathBoundary(path.AsArray(), laneProfile.LanesTotalWidth * 0.5f, boundaryPoints);
            zone.BoundaryPointsEnd = boundaryPoints.Length;

            zone.LanesBegin = lanes.Length;
            AppendLanes(zoneIndex, shapeType, ref laneProfile, path.AsArray(), isClosed, lanes, lanePoints,
                laneTangentVectors, laneUpVectors, internalLinks);
            zone.LanesEnd = lanes.Length;
            path.Dispose();

            FinishZone(ref zone, zones, lanes, lanePoints, lanePointProgressions, boundaryPoints, ref storageBounds);
        }

        /*Appends one polygon shape (= ONE zone for all its paths, e.g. an intersection). Every path (a [Begin, End) range of
          shapePoints, typically one spline per connection through the intersection) gets lanes from the profile. Lanes of
          different paths are not linked as adjacent here; ConnectLanes links them by touching start/end points
          (splitting/merging) and by running side by side. The zone boundary is the XZ convex hull of all path boundaries. Paths without length
          are skipped; a polygon without any usable path adds no zone.*/
        public static void AddPolygonZoneData(
            ref LaneProfileBlobAsset laneProfile,
            in NativeArray<ZoneShapePoint> shapePoints,
            in NativeArray<ZoneShapePathRange> paths,
            NativeList<float3> boundaryPoints,
            NativeList<ZoneData> zones,
            NativeList<ZoneLaneData> lanes,
            NativeList<float3> lanePoints,
            NativeList<float3> laneTangentVectors,
            NativeList<float3> laneUpVectors,
            NativeList<float> lanePointProgressions,
            ref MinMaxAABB storageBounds, NativeList<ZoneShapeLaneInternalLink> internalLinks)
        {
            int zoneIndex = zones.Length;
            var zone = new ZoneData();
            float halfWidth = laneProfile.LanesTotalWidth * 0.5f;
            var pathBoundaries = new NativeList<float3>(Allocator.Temp);
            var preparedPath = new NativeList<ZoneShapePoint>(Allocator.Temp);

            zone.LanesBegin = lanes.Length;
            for (int p = 0; p < paths.Length; p++)
            {
                var path = paths[p];
                if (!PreparePath(shapePoints.GetSubArray(path.Begin, path.End - path.Begin), halfWidth, false, preparedPath))
                {
                    continue;
                }

                AppendPathBoundary(preparedPath.AsArray(), halfWidth, pathBoundaries);
                AppendLanes(zoneIndex, ZoneShapeType.Polygon, ref laneProfile, preparedPath.AsArray(), false, lanes, lanePoints,
                    laneTangentVectors, laneUpVectors, internalLinks);
            }
            zone.LanesEnd = lanes.Length;
            preparedPath.Dispose();
            if (pathBoundaries.Length == 0)
            {
                pathBoundaries.Dispose();
                return;
            }

            zone.BoundaryPointsBegin = boundaryPoints.Length;
            AppendConvexHullXZ(pathBoundaries.AsArray(), boundaryPoints);
            zone.BoundaryPointsEnd = boundaryPoints.Length;
            pathBoundaries.Dispose();

            FinishZone(ref zone, zones, lanes, lanePoints, lanePointProgressions, boundaryPoints, ref storageBounds);
        }

        /*Unit vector along v, or the fallback when v has no direction (zero, NaN or infinite).*/
        public static float3 SafeDirection(float3 v, float3 fallback)
        {
            float lengthSq = math.lengthsq(v);
            return math.isfinite(lengthSq) && lengthSq > 1e-12f ? v / math.sqrt(lengthSq) : fallback;
        }

        /*Reduces the sampled points to the ones that shape the road and replaces Right by the direction in which lanes are
          offset: perpendicular to the road at its ends, mitred at the points between, so that lanes keep their distance from
          the centre line around corners (port of CalculateEdgeNormals and CalculateMiters). Right is therefore longer than 1
          at a corner. Returns false for a path without length.*/
        private static bool PreparePath(in NativeArray<ZoneShapePoint> points, float halfWidth, bool isClosed, NativeList<ZoneShapePoint> outPath)
        {
            outPath.Clear();
            var kept = new NativeList<int>(points.Length, Allocator.Temp);
            SimplifyPath(points, PathSimplificationTolerance, kept, halfWidth);
            foreach (int index in kept)
            {
                var point = points[index];
                point.Up = SafeDirection(point.Up, math.up());
                outPath.Add(point);
            }
            kept.Dispose();

            int last = outPath.Length - 1;
            if (last < 1 || (last == 1 && math.distance(outPath[0].Position, outPath[1].Position) < MinPathLength))
            {
                return false;
            }

            float3 startEdge = outPath[1].Position - outPath[0].Position;
            float3 endEdge = outPath[last].Position - outPath[last - 1].Position;
            var start = outPath[0];
            var end = outPath[last];
            start.Tangent = SafeDirection(start.Tangent, math.normalizesafe(startEdge, math.forward()));
            end.Tangent = SafeDirection(end.Tangent, math.normalizesafe(endEdge, math.forward()));
            float3 edgeNormal = SafeDirection(math.cross(start.Up, startEdge), math.right());
            start.Right = SafeDirection(start.Right, edgeNormal);

            for (int i = 1; i < last; i++)
            {
                // Both edges with this point's Up. Unreal takes each edge's Up from its first point, which makes lanes lag
                // behind a road that tilts.
                var point = outPath[i];
                float3 previousNormal = SafeDirection(math.cross(point.Up, point.Position - outPath[i - 1].Position), edgeNormal);
                edgeNormal = SafeDirection(math.cross(point.Up, outPath[i + 1].Position - point.Position), previousNormal);
                point.Right = Miter(previousNormal, edgeNormal);
                outPath[i] = point;
            }

            edgeNormal = SafeDirection(math.cross(end.Up, endEdge), edgeNormal);
            end.Right = SafeDirection(end.Right, edgeNormal);
            if (isClosed)
            {
                // the seam is a corner like any other
                start.Right = end.Right = Miter(end.Right, start.Right);
            }
            outPath[0] = start;
            outPath[last] = end;
            return true;
        }

        /*Offset direction at a corner between two edges with the given unit normals.*/
        private static float3 Miter(float3 previousNormal, float3 nextNormal)
        {
            const float maxMiter = 20.0f; // avoids overshoot on very sharp corners
            float3 average = (previousNormal + nextNormal) * 0.5f;
            float lengthSq = math.lengthsq(average);
            return lengthSq > 1e-4f ? average * math.min(1.0f / lengthSq, maxMiter) : nextNormal; // else: the road turns back
        }

        /*Left edge forward, then right edge backward: a closed outline around a path of the given half width.*/
        private static void AppendPathBoundary(in NativeArray<ZoneShapePoint> path, float halfWidth, NativeList<float3> boundaryPoints)
        {
            for (int i = 0; i < path.Length; i++)
            {
                boundaryPoints.Add(path[i].Position - path[i].Right * halfWidth);
            }

            for (int i = path.Length - 1; i >= 0; i--)//adding points in reverse so they follow each other
            {
                boundaryPoints.Add(path[i].Position + path[i].Right * halfWidth);
            }
        }

        /*One lane per non-None ZoneLaneDesc of the profile. Lane descs are laid out from the path's right edge
          (+Right * halfWidth) towards the left edge, offset = halfWidth - (accumulated width + laneWidth/2). Every lane is
          offset from the prepared path first and then simplified on its own, as in Unreal. Backward lanes get their points
          reversed so every lane is stored in its own travel direction. Lane tags come from the lane desc.*/
        private static void AppendLanes(
            int zoneIndex,
            ZoneShapeType shapeType,
            ref LaneProfileBlobAsset laneProfile,
            in NativeArray<ZoneShapePoint> path,
            bool isClosed,
            NativeList<ZoneLaneData> lanes,
            NativeList<float3> lanePoints,
            NativeList<float3> laneTangentVectors,
            NativeList<float3> laneUpVectors,
            NativeList<ZoneShapeLaneInternalLink> internalLinks)
        {
            float halfWidth = laneProfile.LanesTotalWidth * 0.5f;
            float currentWidth = 0.0f;
            var offsetPath = new NativeArray<ZoneShapePoint>(path.Length, Allocator.Temp);
            var keptPoints = new NativeList<int>(path.Length, Allocator.Temp);

            for (int i = 0; i < laneProfile.LaneDescriptions.Length; i++)
            {
                ZoneLaneDesc laneDesc = laneProfile.LaneDescriptions[i];

                if (laneDesc._direction == ZoneLaneDirection.None)
                {
                    currentWidth += laneDesc._width;
                    continue;
                }

                var lane = new ZoneLaneData
                {
                    ZoneIndex = zoneIndex,
                    Width = laneDesc._width,
                    Tags = laneDesc._tags,
                };
                var currentLaneIndex = lanes.Length;

                if (shapeType != ZoneShapeType.Polygon)// polygon paths are linked geometrically in ConnectLanes
                {
                    AddAdjacentLaneLinks(currentLaneIndex, i, ref laneProfile.LaneDescriptions, internalLinks);
                }

                float laneOffset/*offset from curve center*/ = halfWidth - (currentWidth + laneDesc._width * 0.5f);
                bool isForward = laneDesc._direction == ZoneLaneDirection.Forward;
                for (int k = 0; k < path.Length; k++)
                {
                    // backward lanes: add points in reverse so they follow the travel direction
                    var point = path[isForward ? k : path.Length - 1 - k];
                    point.Position += point.Right * laneOffset;
                    point.Tangent = isForward ? point.Tangent : -point.Tangent;
                    offsetPath[k] = point;
                }
                SimplifyPath(offsetPath, LaneSimplificationTolerance, keptPoints);

                lane.PointsBegin = lanePoints.Length;
                for (int k = 0; k < keptPoints.Length; k++)
                {
                    var point = offsetPath[keptPoints[k]];
                    lanePoints.Add(point.Position);
                    laneUpVectors.Add(point.Up);
                    if (k > 0 && k < keptPoints.Length - 1)
                    {
                        float3 next = offsetPath[keptPoints[k + 1]].Position;
                        point.Tangent = SafeDirection(next - offsetPath[keptPoints[k - 1]].Position,
                            math.normalizesafe(next - point.Position, math.forward()));
                    }
                    laneTangentVectors.Add(point.Tangent);
                }
                lane.PointsEnd = lanePoints.Length;

                // two points are a ring lane that shrank to nothing on the inside of the ring
                if (isClosed && keptPoints.Length > 2 && math.distance(lanePoints[lane.PointsBegin], lanePoints[lane.PointsEnd - 1]) < ConnectionTolerance)
                {
                    AddSelfLinks(currentLaneIndex, internalLinks);
                }

                currentWidth += laneDesc._width;
                lanes.Add(lane);
            }

            keptPoints.Dispose();
            offsetPath.Dispose();
        }

        /*A ring lane continues into itself.*/
        private static void AddSelfLinks(int laneIndex, NativeList<ZoneShapeLaneInternalLink> internalLinks)
        {
            internalLinks.Add(new ZoneShapeLaneInternalLink
            {
                LaneIndex = laneIndex,
                LinkData = new ZoneLaneLinkData { DestinationLaneIndex = laneIndex, Type = ZoneLaneLinkType.Incoming }
            });
            internalLinks.Add(new ZoneShapeLaneInternalLink
            {
                LaneIndex = laneIndex,
                LinkData = new ZoneLaneLinkData { DestinationLaneIndex = laneIndex, Type = ZoneLaneLinkType.Outgoing }
            });
        }

        /* Douglas-Peucker simplification (Unreal: UE::ZoneShape::Utilities::SimplifyShape). Shapes are sampled densely
           (ZoneShape._pointsSpacing, 1 cm by default) but agents' short paths and cached lanes only hold a few points
           (ZoneGraphShortPath.MaxPoints = 3), so without simplification an agent could only advance a couple of centimeters
           per path and would re-plan every frame. Outputs the indices of the kept points in order; first and last are
           always kept. With a halfWidth, a point also stays when leaving it out would move the edge of a road that wide
           (a straight road that tilts sideways). */
        public static void SimplifyPath(in NativeArray<ZoneShapePoint> points, float tolerance, NativeList<int> outKeptIndices, float halfWidth = 0.0f)
        {
            outKeptIndices.Clear();
            if (points.Length <= 2)
            {
                for (int i = 0; i < points.Length; i++) outKeptIndices.Add(i);
                return;
            }

            var keep = new NativeArray<bool>(points.Length, Allocator.Temp);
            keep[0] = true;
            keep[points.Length - 1] = true;
            float toleranceSq = tolerance * tolerance;

            var stack = new NativeList<int2>(Allocator.Temp);
            stack.Add(new int2(0, points.Length - 1));
            while (stack.Length > 0)
            {
                var range = stack[stack.Length - 1];
                stack.RemoveAt(stack.Length - 1);

                var start = points[range.x];
                var end = points[range.y];
                float maxDistanceSq = -1.0f;
                int farthest = -1;
                for (int i = range.x + 1; i < range.y; i++)
                {
                    float t = ZoneGraphQuery.ClosestTimeOnSegment(points[i].Position, start.Position, end.Position);
                    float distanceSq = math.distancesq(points[i].Position, math.lerp(start.Position, end.Position, t));
                    if (halfWidth > 0.0f)
                    {
                        float tiltSq = math.distancesq(points[i].Up, math.lerp(start.Up, end.Up, t));
                        distanceSq = math.max(distanceSq, tiltSq * halfWidth * halfWidth);
                    }
                    if (distanceSq > maxDistanceSq)
                    {
                        maxDistanceSq = distanceSq;
                        farthest = i;
                    }
                }

                if (farthest != -1 && maxDistanceSq > toleranceSq)
                {
                    keep[farthest] = true;
                    stack.Add(new int2(range.x, farthest));
                    stack.Add(new int2(farthest, range.y));
                }
            }

            for (int i = 0; i < points.Length; i++)
            {
                if (keep[i]) outKeptIndices.Add(i);
            }

            stack.Dispose();
            keep.Dispose();
        }

        /*Progressions for the zone's lanes, zone bounds from its boundary, then adds the zone.*/
        private static void FinishZone(ref ZoneData zone, NativeList<ZoneData> zones, NativeList<ZoneLaneData> lanes,
            NativeList<float3> lanePoints, NativeList<float> lanePointProgressions, NativeList<float3> boundaryPoints,
            ref MinMaxAABB storageBounds)
        {
            for (int i = zone.LanesBegin; i < zone.LanesEnd; i++)
            {
                var lane = lanes[i];
                CalculateLaneProgressions(lane.PointsBegin, lane.PointsEnd, lanePoints, lanePointProgressions);
            }

            // start from Empty, a default MinMaxAABB would always contain the world origin
            zone.Bounds = MinMaxAABB.Empty;
            for (int i = zone.BoundaryPointsBegin; i < zone.BoundaryPointsEnd; i++)
            {
                zone.Bounds.Encapsulate(boundaryPoints[i]);
            }

            zones.Add(zone);
            storageBounds.Encapsulate(zone.Bounds);
        }

        private struct XZComparer : IComparer<float3>
        {
            public int Compare(float3 a, float3 b)
            {
                int cx = a.x.CompareTo(b.x);
                return cx != 0 ? cx : a.z.CompareTo(b.z);
            }
        }

        private static float CrossXZ(float3 o, float3 a, float3 b)
        {
            return (a.x - o.x) * (b.z - o.z) - (a.z - o.z) * (b.x - o.x);
        }

        /*Andrew's monotone chain convex hull on the XZ plane (Y of the input points is kept), appended as a closed loop
          (first point not repeated).*/
        public static void AppendConvexHullXZ(in NativeArray<float3> points, NativeList<float3> outHull)
        {
            if (points.Length < 3)
            {
                outHull.AddRange(points);
                return;
            }

            var sorted = new NativeArray<float3>(points, Allocator.Temp);
            sorted.Sort(new XZComparer());
            var hull = new NativeList<float3>(points.Length * 2, Allocator.Temp);

            // lower hull
            for (int i = 0; i < sorted.Length; i++)
            {
                while (hull.Length >= 2 && CrossXZ(hull[hull.Length - 2], hull[hull.Length - 1], sorted[i]) <= 0.0f)
                {
                    hull.RemoveAt(hull.Length - 1);
                }
                hull.Add(sorted[i]);
            }

            // upper hull
            int lowerCount = hull.Length + 1;
            for (int i = sorted.Length - 2; i >= 0; i--)
            {
                while (hull.Length >= lowerCount && CrossXZ(hull[hull.Length - 2], hull[hull.Length - 1], sorted[i]) <= 0.0f)
                {
                    hull.RemoveAt(hull.Length - 1);
                }
                hull.Add(sorted[i]);
            }

            hull.RemoveAt(hull.Length - 1); // last point equals the first one
            outHull.AddRange(hull.AsArray());
            hull.Dispose();
            sorted.Dispose();
        }

        /*Appends the distance along the lane for every point of [pointsBegin, pointsEnd). Must be called once per lane,
          in lane order, so that lanePointProgressions stays index-aligned with lanePoints.*/
        public static void CalculateLaneProgressions(int pointsBegin, int pointsEnd, in NativeList<float3> lanePoints, NativeList<float> lanePointProgressions)
        {
            float totalDistance = 0.0f;
            for (int i = pointsBegin; i < pointsEnd - 1; i++)
            {
                lanePointProgressions.Add(totalDistance);
                totalDistance += math.distance(lanePoints[i], lanePoints[i + 1]);
            }
            lanePointProgressions.Add(totalDistance);
        }

        /*Links to lanes within the same zone (spline shape), that is why they are internal.
          laneDescIndex indexes the profile (including None spacers), currentLaneIndex is the global lane index. Neighbouring
          lane descs map to currentLaneIndex +/- 1 only because spacers are skipped (no lane is created for them), so a link
          is only added when the neighbouring desc is a real lane.*/
        public static void AddAdjacentLaneLinks(int currentLaneIndex,
            int laneDescIndex, ref BlobArray<ZoneLaneDesc> laneDescriptions, NativeList<ZoneShapeLaneInternalLink> internalLinks)
        {
            var lanesCount = laneDescriptions.Length;
            var laneDescription = laneDescriptions[laneDescIndex]; 
            
            // Assign left/right based on current lane direction. Lanes are later arranged so that they all point forward.
            ZoneLaneLinkFlags previousLinkFlags = ZoneLaneLinkFlags.None;
            ZoneLaneLinkFlags nextLinkFlags = ZoneLaneLinkFlags.None;

            if (laneDescription._direction == ZoneLaneDirection.Forward)
            {
                nextLinkFlags = ZoneLaneLinkFlags.Left;//going to the left, so next lane will be to the left
                previousLinkFlags = ZoneLaneLinkFlags.Right;//and previous to the right
            }
            else if (laneDescription._direction == ZoneLaneDirection.Backward)
            {
                nextLinkFlags = ZoneLaneLinkFlags.Right;//going to the left, so next lane will be to the left
                previousLinkFlags = ZoneLaneLinkFlags.Left;//and previous to the right
            }
            else if (laneDescription._direction == ZoneLaneDirection.None)
            {
                Debug.LogError("This lane direction shouldn't be implemented!");
            }
            else
            {
                Debug.LogError("This lane direction is not implemented!");
            }

            if ((laneDescIndex + 1) < lanesCount) //next lane to the left:
            {
                var nextLaneDescription = laneDescriptions[laneDescIndex + 1];
                if (nextLaneDescription._direction !=
                    ZoneLaneDirection.None) //if it is not a simple division empty space
                {
                    if (laneDescription._direction != nextLaneDescription._direction)
                    {
                        nextLinkFlags |= ZoneLaneLinkFlags.OppositeDirection;
                    }
                    
                    internalLinks.Add(new ZoneShapeLaneInternalLink
                    {
                        LaneIndex = currentLaneIndex,
                        LinkData = new ZoneLaneLinkData()
                        {
                            DestinationLaneIndex = currentLaneIndex + 1,
                            Type = ZoneLaneLinkType.Adjacent,
                            Flags = nextLinkFlags
                        }
                    });
                }
            }

            if ((laneDescIndex - 1) >= 0)
            {
                var previousLaneDescription = laneDescriptions[laneDescIndex - 1];
                // Same spacer check as for the next lane: a None desc creates no lane, so currentLaneIndex - 1 would point to
                // an unrelated lane (the lane before the spacer, or even the last lane of the previous zone).
                if (previousLaneDescription._direction == ZoneLaneDirection.None)
                {
                    return;
                }

                if (laneDescription._direction != previousLaneDescription._direction)
                {
                    previousLinkFlags |= ZoneLaneLinkFlags.OppositeDirection;
                }
                
                internalLinks.Add(new ZoneShapeLaneInternalLink
                {
                    LaneIndex = currentLaneIndex,
                    LinkData = new ZoneLaneLinkData()
                    {
                        DestinationLaneIndex = currentLaneIndex - 1,
                        Type = ZoneLaneLinkType.Adjacent,
                        Flags = previousLinkFlags
                    }
                });
            }
        }
        
        /*Key stored in the temporary link grid: start or end point of a lane.*/
        public struct LanePointID
        {
            public enum LaneExtremity : uint
            {
                Start = 0,
                End = 1,
            }
            
            public int LaneIndex;
            public LaneExtremity Extremity;
            
            public LanePointID(int laneIndex, LaneExtremity extremity)
            {
                LaneIndex = laneIndex;
                Extremity = extremity;
            }
        }
        
        /*Builds ZoneGraphStorage.LaneLinks and fills LinksBegin/LinksEnd of every lane (port of FZoneGraphBuilder::ConnectLanes).
          Per source lane, links are appended in this order:
            1. internal links: adjacent lanes of the same spline, and ring lanes to themselves,
            2. lanes whose END touches our START in another zone      -> Incoming,
               lanes whose START touches our START in the same zone   -> Adjacent | Splitting,
            3. lanes whose START touches our END in another zone      -> Outgoing,
               lanes whose END touches our END in the same zone       -> Adjacent | Merging,
            4. if no internal adjacent links exist (polygons), same-zone lanes running side by side -> Adjacent Left/Right
               (+ OppositeDirection).
          "Touches" = within connectionTolerance, found through a temporary hash grid of all lane start/end points.
          Returned list is Allocator.Temp.*/
        public static NativeList<ZoneLaneLinkData> ConnectLanes(NativeList<ZoneShapeLaneInternalLink> internalLinks,
            NativeList<ZoneLaneData> lanes,
            NativeList<float3> lanePoints,
            NativeList<float3> laneTangentVectors,
            NativeList<float3> laneUpVectors)
        {
            //need zone storage for reading and writing... instead pass only arrays that will
            //go into storage, but we will use then for data to facilitate copying:
            //Lanes, LanePoints, lane tangent and up vectors LaneLinks to fill
            var zoneLaneLinks = new NativeList<ZoneLaneLinkData>(Allocator.Temp);
            internalLinks.Sort(new ZoneShapeLaneInternalLinkComparer());
            
            //lookup for first link by lane
            NativeHashMap<int, int> firstLinkByLane = new NativeHashMap<int, int>(internalLinks.Length, Allocator.Temp);

            int previousLaneIndex = -1;
            for (int linkIndex = 0; linkIndex < internalLinks.Length; linkIndex++)
            {
                var link = internalLinks[linkIndex];
                if (link.LaneIndex != previousLaneIndex /*take just first link*/)
                {
                    firstLinkByLane.Add(link.LaneIndex, linkIndex);
                    previousLaneIndex = link.LaneIndex;
                }
            }

            NativeHierarchicalHashGrid2D<LanePointID> linkGrid =
                new NativeHierarchicalHashGrid2D<LanePointID>(1, 1, 10.0f);

            const float connectionTolerance = ConnectionTolerance;
            float connectionToleranceSq = math.pow(connectionTolerance, 2);
            float3 connectionToleranceExtent =
                new float3(connectionTolerance, connectionTolerance, connectionTolerance);

            //add lanes extreme points to grid
            for (int laneIndex = 0; laneIndex < lanes.Length; laneIndex++)
            {
                var zoneLaneData = lanes[laneIndex];
                linkGrid.Add(new LanePointID(laneIndex, LanePointID.LaneExtremity.Start),
                    new AABB()
                    {
                        Center = lanePoints[zoneLaneData.PointsBegin],
                        Extents = float3.zero
                    });
                
                linkGrid.Add(new LanePointID(laneIndex, LanePointID.LaneExtremity.End),
                    new AABB()
                    {
                        Center = lanePoints[zoneLaneData.PointsEnd - 1],
                        Extents = float3.zero
                    });
            }
            
            Debug.Log($"Link grid all items count: {linkGrid.AllItemsCount()}");

            //Build lane connections:
            NativeList<LanePointID> tempQueryResults = new NativeList<LanePointID>(Allocator.Temp);
            Debug.Log($"Searching links, all lanes count: {lanes.Length}");
            for (int laneIndex = 0; laneIndex < lanes.Length; laneIndex++)
            {
                var sourceLane = lanes[laneIndex];
                sourceLane.LinksBegin = zoneLaneLinks.Length;
                
                //add internal links
                int adjacentLaneCount = 0;
                if (firstLinkByLane.TryGetValue(laneIndex, out var firstLink))
                {
                    for (int linkIndex = firstLink; linkIndex < internalLinks.Length; linkIndex++)
                    {
                        var link = internalLinks[linkIndex];
                        if (link.LaneIndex != laneIndex)
                        {
                            break;
                        }
                        
                        zoneLaneLinks.Add(link.LinkData);
                        if (link.LinkData.Type == ZoneLaneLinkType.Adjacent)
                        {
                            adjacentLaneCount++;
                        }
                    }
                }
                
                // Add links to connected lanes
                var sourceStartPosition = lanePoints[sourceLane.PointsBegin];
                var sourceEndPosition = lanePoints[sourceLane.PointsEnd - 1];
                
                // Lanes touching the source lane start point
                tempQueryResults.Clear();
                
                linkGrid.Query(
                    new AABB()
                    {
                        Center = sourceStartPosition,
                        Extents = connectionToleranceExtent, 
                    },
                    tempQueryResults);

                // all the points close enough to current lane extremity that can be liked against
                foreach (var laneID in tempQueryResults)
                {
                    if (laneID.LaneIndex == laneIndex)
                    {
                        //skip self (always found, the grid contains our own start point)
                        continue;
                    }

                    var destinationLane = lanes[laneID.LaneIndex];
                    var destinationStartPosition = lanePoints[destinationLane.PointsBegin];
                    var destinationEndPosition = lanePoints[destinationLane.PointsEnd - 1];

                    bool srcLaneDataTagContainsAnyDestLaneTags = AreLaneTagsCompatible(sourceLane.Tags, destinationLane.Tags);
                    if (srcLaneDataTagContainsAnyDestLaneTags)
                    {
                        if (sourceLane.ZoneIndex != destinationLane.ZoneIndex &&
                            laneID.Extremity == LanePointID.LaneExtremity.End &&
                            math.distancesq(sourceStartPosition, destinationEndPosition) < connectionToleranceSq)
                        {
                            // if our point is end extremity then we measure against end point position
                            // Incoming lane, connects to start with its end and has the same direction
                            var laneLink = new ZoneLaneLinkData()
                            {
                                DestinationLaneIndex = laneID.LaneIndex,
                                Type = ZoneLaneLinkType.Incoming,
                                Flags = ZoneLaneLinkFlags.None,
                            };
                            
                            //adding to the current source lane slice section
                            zoneLaneLinks.Add(laneLink);
                        }
                        else if
                            (sourceLane.ZoneIndex ==
                             destinationLane
                                 .ZoneIndex /*same zone, for example splitting in polygon or adjacent in spline*/
                             && laneID.Extremity == LanePointID.LaneExtremity.Start
                             && math.distancesq(sourceStartPosition, destinationStartPosition) < connectionToleranceSq)
                        {
                            // Splitting lane
                            var laneLink = new ZoneLaneLinkData()
                            {
                                DestinationLaneIndex = laneID.LaneIndex,
                                Type = ZoneLaneLinkType.Adjacent,
                                Flags = ZoneLaneLinkFlags.Splitting,//two starts diverging at common point
                            };
                            
                            //adding to the current source lane slice section
                            zoneLaneLinks.Add(laneLink);
                        }
                    }
                }
                
                // Lanes touching the source lane end point
                tempQueryResults.Clear();
                linkGrid.Query(
                    new AABB()
                    {
                        Center = sourceEndPosition,
                        Extents = connectionToleranceExtent, 
                    },
                    tempQueryResults);
                
                // all the points close enough to current lane extremity that can be liked against
                foreach (var laneID in tempQueryResults)
                {
                    if (laneID.LaneIndex == laneIndex)
                    {
                        //skip self
                        continue;
                    }

                    var destinationLane = lanes[laneID.LaneIndex];
                    var destinationStartPosition = lanePoints[destinationLane.PointsBegin];
                    var destinationEndPosition = lanePoints[destinationLane.PointsEnd - 1];

                    bool srcLaneDataTagContainsAnyDestLaneTags = AreLaneTagsCompatible(sourceLane.Tags, destinationLane.Tags);
                    if (srcLaneDataTagContainsAnyDestLaneTags)
                    {
                        if (sourceLane.ZoneIndex != destinationLane.ZoneIndex &&
                            laneID.Extremity == LanePointID.LaneExtremity.Start &&
                            math.distancesq(sourceEndPosition, destinationStartPosition) < connectionToleranceSq)
                        {
                            // if our point is end extremity then we measure against end point position
                            // Outgoing lane, connects to end with its start and has the same direction
                            var laneLink = new ZoneLaneLinkData()
                            {
                                DestinationLaneIndex = laneID.LaneIndex,
                                Type = ZoneLaneLinkType.Outgoing,
                                Flags = ZoneLaneLinkFlags.None,
                            };
                            
                            //adding to the current source lane slice section
                            zoneLaneLinks.Add(laneLink);
                        }
                        else if
                            (sourceLane.ZoneIndex ==
                             destinationLane
                                 .ZoneIndex /*same zone, for example splitting in polygon or adjacent in spline*/
                             && laneID.Extremity == LanePointID.LaneExtremity.End
                             && math.distancesq(sourceEndPosition, destinationEndPosition) < connectionToleranceSq)
                        {
                            // Splitting lane
                            var laneLink = new ZoneLaneLinkData()
                            {
                                DestinationLaneIndex = laneID.LaneIndex,
                                Type = ZoneLaneLinkType.Adjacent,
                                Flags = ZoneLaneLinkFlags.Merging,//two ends coming to common point
                            };
                            
                            //adding to the current source lane slice section
                            zoneLaneLinks.Add(laneLink);
                        }
                    }
                }
                
                //continue;//todo

                
                // Potentially adjacent lanes in a polygon shape, we don't add adjacent links for polygon shape, or 
                // we shouldn't add them in a way that is used for spline shapes todo: check if they can be added and debug whether adding them should be disabled in append shapes for polygons
                if (adjacentLaneCount == 0)//it is assumed for now that polygons should have no adjacent internal links added to them in earlier code
                {
                    float adjacentRadius = sourceLane.Width + connectionTolerance;// assumes adjacent lanes have same width
                    float adjacentRadiusSq = math.pow(adjacentRadius, 2f);
                    float3 adjacentExtent = new float3(adjacentRadius, adjacentRadius, adjacentRadius);
                    
                    tempQueryResults.Clear();
                    linkGrid.Query(
                        new AABB()
                        {
                            Center = sourceEndPosition,
                            Extents = adjacentExtent
                        },
                        tempQueryResults);

                    float3 sourceStartSide /*to the left*/ = math.cross(laneTangentVectors[sourceLane.PointsBegin], laneUpVectors[sourceLane.PointsBegin]);
                    float3 sourceEndSide /*to the left*/ = math.cross(laneTangentVectors[sourceLane.PointsEnd - 1], laneUpVectors[sourceLane.PointsEnd - 1]);
                    
                    //todo
                    foreach (var laneID in tempQueryResults)
                    {
                        //skip self
                        if (laneID.LaneIndex == laneIndex)
                        {
                            continue;
                        }
                        
                        var destinationLane = lanes[laneID.LaneIndex];
                        if (sourceLane.ZoneIndex == destinationLane.ZoneIndex
                            &&
                            AreLaneTagsCompatible(sourceLane.Tags, destinationLane.Tags))
                        {
                            // If the link already exists, do not create a duplicate one.
                            bool linkExists = false;
                            for (int linkIndex = sourceLane.LinksBegin; linkIndex < zoneLaneLinks.Length; linkIndex++)
                            {
                                var link = zoneLaneLinks[linkIndex];
                                if (link.DestinationLaneIndex == laneID.LaneIndex)
                                {
                                    linkExists = true;
                                    break;
                                }
                            }

                            if (linkExists)
                            {
                                continue;
                            }
                            
                            var destinationStartPosition = lanePoints[destinationLane.PointsBegin];
                            var destinationEndPosition = lanePoints[destinationLane.PointsEnd - 1];
                            
                            // Using range checks since we assume that the points should not be overlapping:
                            if (InRange(math.distancesq(sourceStartPosition, destinationStartPosition),
                                    connectionToleranceSq, adjacentRadiusSq)
                                && InRange(math.distancesq(sourceEndPosition, destinationEndPosition),
                                    connectionToleranceSq, adjacentRadiusSq))
                            {
                                // Same direction adjacent lanes
                                bool startIsLeft = math.dot(sourceStartSide, destinationStartPosition - sourceStartPosition) > 0.0f;
                                bool endIsLeft = math.dot(sourceEndSide, destinationEndPosition - sourceEndPosition) > 0.0f;
                                
                                // Expect the adjacent lane points to be same side of the lane at start and end.
                                if (startIsLeft == endIsLeft)
                                {
                                    var link = new ZoneLaneLinkData()
                                    {
                                        DestinationLaneIndex = laneID.LaneIndex,
                                        Type = ZoneLaneLinkType.Adjacent,
                                        Flags = (startIsLeft ? ZoneLaneLinkFlags.Left : ZoneLaneLinkFlags.Right)
                                    };
                                    
                                    zoneLaneLinks.Add(link);
                                }
                            }
                            else if (InRange(math.distancesq(sourceStartPosition, destinationEndPosition),
                                         connectionToleranceSq, adjacentRadiusSq)
                                     && InRange(math.distancesq(sourceEndPosition, destinationStartPosition),
                                         connectionToleranceSq, adjacentRadiusSq))
                            {
                                // Opposite direction adjacent lanes
                                bool startIsLeft = math.dot(sourceStartSide, destinationEndPosition - sourceStartPosition) > 0.0f;
                                bool endIsLeft = math.dot(sourceEndSide, destinationStartPosition - sourceEndPosition) > 0.0f;
                                
                                // Expect the adjacent lane points to be same side of the lane at start and end.
                                if (startIsLeft == endIsLeft)
                                {
                                    var link = new ZoneLaneLinkData()
                                    {
                                        DestinationLaneIndex = laneID.LaneIndex,
                                        Type = ZoneLaneLinkType.Adjacent,
                                        Flags = (startIsLeft ? ZoneLaneLinkFlags.Left : ZoneLaneLinkFlags.Right) | ZoneLaneLinkFlags.OppositeDirection
                                    };
                                    
                                    zoneLaneLinks.Add(link);
                                }
                            }
                        }
                    }
                }

                sourceLane.LinksEnd = zoneLaneLinks.Length;
                
                // when all link data is set swap the updated lane data
                lanes[laneIndex] = sourceLane;
            }

            // The grid allocates Persistent native containers and was never disposed (leaked on every bake).
            linkGrid.Dispose();

            return zoneLaneLinks;
        }

        /*Lanes are connected only when they share at least one tag (Unreal additionally masks with
          BuildSettings.LaneConnectionMask, not ported). A lane without any tag is treated as compatible with everything,
          so profiles that do not use tags keep connecting as before.*/
        public static bool AreLaneTagsCompatible(ZoneGraphTagMask sourceTags, ZoneGraphTagMask destinationTags)
        {
            return sourceTags == ZoneGraphTagMask.None
                   || destinationTags == ZoneGraphTagMask.None
                   || sourceTags.ContainsAny(destinationTags);
        }

        public static bool InRange(float value, float min, float max)
        {
            return (value >= min && value <= max);
        }
        
        /*Allocates destination in the blob and memcpy's the whole list into it.
          todo make this extension method*/
        public static unsafe void CopyToBlobArray<T>(NativeList<T> source, ref BlobArray<T> destination, ref BlobBuilder blobBuilder) where T : unmanaged
        {
            BlobBuilderArray<T> arrayBuilder = blobBuilder.Allocate(
                ref destination,
                source.Length
            );

            // for (int i = 0; i < source.Length; i++)
            // {
            //     arrayBuilder[i] = source[i];
            // }
            void* destinationPtr = arrayBuilder.GetUnsafePtr();
            void* sourcePtr = source.GetUnsafePtr();
            UnsafeUtility.MemCpy(destinationPtr, sourcePtr, source.Length * UnsafeUtility.SizeOf<T>());
        }
    }
}