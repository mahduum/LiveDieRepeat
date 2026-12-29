using System.Collections.Generic;
using Data;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Geometry of one road: control points -> sampled centre line -> lanes and the links between lanes of the same road (port of
       UE::ZoneShape::Utilities). Links between roads are made by ZoneGraphBuilder. Burst compatible. */
    public static class ZoneShapeUtilities
    {
        /* Shorter paths have no usable direction and are skipped. */
        internal const float MinPathLength = 0.01f;

        /* Control points closer than this (squared) are in the same place. */
        internal const float SamePlaceSq = 1e-8f;

        /* More pieces than this per curve only occur with broken input. */
        private const int MaxPiecesPerCurve = 4096;

        /* Builds one road. The result has no zone when the road has no length, no lanes or points that are not finite. */
        public static RoadGeometry BuildRoad(in ZoneRoadSet.Road road, in NativeArray<ZoneRoadPoint> points, in NativeArray<ZoneLaneDesc> profile,
            in ZoneGraphBuildSettings settings, AllocatorManager.AllocatorHandle allocator)
        {
            float totalWidth = 0.0f;
            foreach (var laneDesc in profile) totalWidth += laneDesc._width;
            float halfWidth = totalWidth * 0.5f;

            var work = new RoadWork(Allocator.Temp);
            var boundary = new NativeList<float3>(Allocator.Temp);
            var sampled = new NativeList<ZoneShapePoint>(Allocator.Temp);
            var path = new NativeList<ZoneShapePoint>(Allocator.Temp);
            var kept = new NativeList<int>(Allocator.Temp);
            bool isPolygon = road.Type == ZoneShapeType.Polygon;
            bool isClosed = road.IsClosed && !isPolygon;

            for (int begin = 0, end; begin < points.Length; begin = end)
            {
                end = begin + 1;
                while (end < points.Length && points[end].Path == points[begin].Path) end++;

                var pathPoints = points.GetSubArray(begin, end - begin);
                sampled.Clear();
                if (!SamplePath(pathPoints, isClosed, halfWidth, settings.TessellationTolerance, sampled)
                    || !PreparePath(sampled.AsArray(), halfWidth, isClosed, settings.TessellationTolerance, path))
                {
                    continue;
                }

                TurnEnd(path, 0, road.StartDirection);
                TurnEnd(path, path.Length - 1, road.EndDirection);
                AppendPathBoundary(path.AsArray(), halfWidth, boundary);
                ushort first = isPolygon ? (ushort)(pathPoints[0].Path * 2) : pathPoints[0].Id;
                ushort last = isPolygon ? (ushort)(first + 1) : isClosed ? first : pathPoints[pathPoints.Length - 1].Id;
                AppendLanes(road, profile, path.AsArray(), isClosed, first, last, settings, kept, ref work);
            }

            if (work.Lanes.Length == 0) return default;
            AppendGeometricLinks(ref work, settings, isPolygon ? ZoneGraphBuildSettings.HandDrawnTolerance : settings.ConnectionTolerance);

            var zone = new ZoneData { RoadId = road.Id, Tags = road.Tags, Bounds = MinMaxAABB.Empty, LanesEnd = work.Lanes.Length };
            if (isPolygon)
            {
                var hull = new NativeList<float3>(Allocator.Temp);
                AppendConvexHullXZ(boundary.AsArray(), hull);
                boundary = hull;
            }
            zone.BoundaryPointsEnd = boundary.Length;
            // lanes too: the hull of a junction ignores height
            foreach (var point in boundary) zone.Bounds.Encapsulate(point);
            foreach (var point in work.Points) zone.Bounds.Encapsulate(point);
            return new RoadGeometry(zone, work, boundary, allocator) { Type = road.Type };
        }

        /* Lanes of a snapped end start exactly on the line across the road that both sides agreed on, also at a sharp end. */
        private static void TurnEnd(NativeList<ZoneShapePoint> path, int index, float3 direction)
        {
            if (math.all(direction == 0f)) return;
            var point = path[index];
            point.Tangent = direction;
            point.Right = SafeDirection(math.cross(point.Up, direction), point.Right);
            path[index] = point;
        }

        /* Samples a cubic Bezier path so that it stays within `tolerance` of the curve, and the edges of a road of the given half
           width within `tolerance` of the edges of the tilting road. Every control point is a sample; closed paths end with a copy
           of the first one. Tangent is the exact direction of the curve, Right is perpendicular to it. */
        public static bool SamplePath(in NativeArray<ZoneRoadPoint> points, bool isClosed, float halfWidth, float tolerance, NativeList<ZoneShapePoint> outSamples)
        {
            int curveCount = isClosed ? points.Length : points.Length - 1;
            for (int i = 0; i < curveCount; i++)
            {
                var from = points[i];
                var to = points[(i + 1) % points.Length];
                float3 p0 = from.Position, p1 = p0 + from.HandleOut, p3 = to.Position, p2 = p3 + to.HandleIn;
                if (!math.all(math.isfinite(p0) & math.isfinite(p1) & math.isfinite(p2) & math.isfinite(p3))) return false;

                if (math.distancesq(p0, p1) < SamePlaceSq && math.distancesq(p0, p2) < SamePlaceSq && math.distancesq(p0, p3) < SamePlaceSq)
                {
                    continue; // several points drawn on top of each other
                }

                float3 fromUp = SafeDirection(from.Up, math.up()), toUp = SafeDirection(to.Up, fromUp);
                bool isStraight = math.lengthsq(from.HandleOut) < SamePlaceSq && math.lengthsq(to.HandleIn) < SamePlaceSq;
                // Wang's bound for the distance between a cubic and its chords, and the same for the circle an edge describes
                float bend = isStraight ? 0.0f : math.max(math.length(p0 - 2.0f * p1 + p2), math.length(p1 - 2.0f * p2 + p3));
                float tilt = Angle(fromUp, toUp);
                float pieces = math.max(math.sqrt(0.75f * bend / tolerance), tilt * math.sqrt(halfWidth / (8.0f * tolerance)));
                int pieceCount = (int)math.clamp(math.ceil(pieces), 1.0f, MaxPiecesPerCurve);

                for (int k = outSamples.Length == 0 ? 0 : 1; k <= pieceCount; k++)
                {
                    float t = (float)k / pieceCount, s = 1.0f - t;
                    float3 position, tangent;
                    if (isStraight)
                    {
                        position = math.lerp(p0, p3, t);
                        tangent = p3 - p0;
                    }
                    else
                    {
                        position = s * s * s * p0 + 3.0f * s * s * t * p1 + 3.0f * s * t * t * p2 + t * t * t * p3;
                        tangent = s * s * (p1 - p0) + 2.0f * s * t * (p2 - p1) + t * t * (p3 - p2);
                        // without a handle the derivative is zero at the end, but the curve still has a direction there
                        if (k == 0) tangent = FirstDirection(p1 - p0, p2 - p0, p3 - p0);
                        if (k == pieceCount) tangent = FirstDirection(p3 - p2, p3 - p1, p3 - p0);
                    }
                    if (k == 0) position = p0;
                    if (k == pieceCount) position = p3;
                    var up = TurnUp(fromUp, toUp, t);
                    outSamples.Add(new ZoneShapePoint
                    {
                        Position = position,
                        Tangent = SafeDirection(tangent, float3.zero),
                        Up = up,
                        Right = SafeDirection(math.cross(up, tangent), float3.zero),
                    });
                }
            }
            return outSamples.Length >= 2;
        }

        private static float Angle(float3 a, float3 b) => math.acos(math.clamp(math.dot(a, b), -1.0f, 1.0f));

        /* Turns evenly from one unit vector to the other. */
        internal static float3 TurnUp(float3 from, float3 to, float t)
        {
            float tilt = Angle(from, to);
            bool turnsEvenly = tilt > 0.001f && tilt < math.PI - 0.001f; // else lerp is as good, or there is no best way
            return SafeDirection(turnsEvenly ? math.sin((1.0f - t) * tilt) * from + math.sin(t * tilt) * to : math.lerp(from, to, t), from);
        }

        private static float3 FirstDirection(float3 a, float3 b, float3 c)
        {
            return math.lengthsq(a) > SamePlaceSq ? a : math.lengthsq(b) > SamePlaceSq ? b : c;
        }

        /* Travel direction of an open path at its start or end. */
        internal static float3 GetEndDirection(in NativeArray<ZoneRoadPoint> points, bool atStart)
        {
            for (int i = 0; i < points.Length - 1; i++)
            {
                var from = points[atStart ? i : points.Length - 2 - i];
                var to = points[atStart ? i + 1 : points.Length - 1 - i];
                float3 p0 = from.Position, p1 = p0 + from.HandleOut, p3 = to.Position, p2 = p3 + to.HandleIn;
                float3 direction = atStart ? FirstDirection(p1 - p0, p2 - p0, p3 - p0) : FirstDirection(p3 - p2, p3 - p1, p3 - p0);
                if (math.lengthsq(direction) >= SamePlaceSq) return SafeDirection(direction, float3.zero); // else drawn on top of each other, as in SamplePath
            }
            return float3.zero;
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
        private static bool PreparePath(in NativeArray<ZoneShapePoint> points, float halfWidth, bool isClosed, float tolerance, NativeList<ZoneShapePoint> outPath)
        {
            outPath.Clear();
            var kept = new NativeList<int>(points.Length, Allocator.Temp);
            SimplifyPath(points, tolerance, kept, halfWidth);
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

        /* One lane per non-None ZoneLaneDesc of the profile. Lane descs are laid out from the path's right edge
           (+Right * halfWidth) towards the left edge, offset = halfWidth - (accumulated width + laneWidth/2). Every lane is
           offset from the prepared path first and then simplified on its own, as in Unreal. Backward lanes get their points
           reversed so every lane is stored in its own travel direction. */
        private static void AppendLanes(in ZoneRoadSet.Road road, in NativeArray<ZoneLaneDesc> profile, in NativeArray<ZoneShapePoint> path,
            bool isClosed, ushort firstEntry, ushort lastEntry, in ZoneGraphBuildSettings settings, NativeList<int> keptPoints, ref RoadWork work)
        {
            float currentWidth = 0.0f;
            foreach (var laneDesc in profile) currentWidth += laneDesc._width * 0.5f; // offset of the right edge
            bool hasLaneIds = HasUniqueLaneIds(profile);
            var offsetPath = new NativeArray<ZoneShapePoint>(path.Length, Allocator.Temp);

            for (int i = 0; i < profile.Length; i++)
            {
                ZoneLaneDesc laneDesc = profile[i];
                float laneOffset = currentWidth - laneDesc._width * 0.5f;
                currentWidth -= laneDesc._width;
                if (laneDesc._direction == ZoneLaneDirection.None) continue;

                int laneIndex = work.Lanes.Length;
                if (road.Type != ZoneShapeType.Polygon) // junction paths are linked by AppendGeometricLinks
                {
                    AddAdjacentLaneLinks(laneIndex, i, profile, work.InternalLinks);
                }

                bool isForward = laneDesc._direction == ZoneLaneDirection.Forward;
                for (int k = 0; k < path.Length; k++)
                {
                    // backward lanes: add points in reverse so they follow the travel direction
                    var point = path[isForward ? k : path.Length - 1 - k];
                    point.Position += point.Right * laneOffset;
                    point.Tangent = isForward ? point.Tangent : -point.Tangent;
                    offsetPath[k] = point;
                }
                var lane = AppendLane(offsetPath, laneDesc._width, laneDesc._tags, road.Tags, settings.LaneSimplificationTolerance, keptPoints, ref work);
                // two points are a ring lane that shrank to nothing on the inside of the ring
                if (isClosed && keptPoints.Length > 2 && math.distance(work.Points[lane.PointsBegin], work.Points[lane.PointsEnd - 1]) < settings.ConnectionTolerance)
                {
                    work.InternalLinks.Add(SelfLink(laneIndex, ZoneLaneLinkType.Incoming));
                    work.InternalLinks.Add(SelfLink(laneIndex, ZoneLaneLinkType.Outgoing));
                }

                work.Keys.Add(new LaneKey
                {
                    Road = road.Id,
                    StartEntry = isForward ? firstEntry : lastEntry,
                    EndEntry = isForward ? lastEntry : firstEntry,
                    Ordinal = hasLaneIds ? laneDesc._id : (uint)i,
                });
            }
        }

        /* Simplifies one lane and adds it. The caller adds its key. */
        internal static ZoneLaneData AppendLane(in NativeArray<ZoneShapePoint> path, float width, ZoneGraphTagMask ownTags, ZoneGraphTagMask roadTags,
            float tolerance, NativeList<int> keptPoints, ref RoadWork work)
        {
            SimplifyPath(path, tolerance, keptPoints);
            var lane = new ZoneLaneData { Width = width, Tags = ownTags | roadTags, PointsBegin = work.Points.Length };
            float distance = 0.0f;
            for (int k = 0; k < keptPoints.Length; k++)
            {
                var point = path[keptPoints[k]];
                if (k > 0 && k < keptPoints.Length - 1)
                {
                    float3 next = path[keptPoints[k + 1]].Position;
                    point.Tangent = SafeDirection(next - path[keptPoints[k - 1]].Position,
                        math.normalizesafe(next - point.Position, math.forward()));
                }
                if (k > 0) distance += math.distance(path[keptPoints[k - 1]].Position, point.Position);
                work.Points.Add(point.Position);
                work.Ups.Add(point.Up);
                work.Tangents.Add(point.Tangent);
                work.Progressions.Add(distance);
            }
            lane.PointsEnd = work.Points.Length;
            work.Lanes.Add(lane);
            work.OwnTags.Add(ownTags);
            return lane;
        }

        internal static bool HasUniqueLaneIds(in NativeArray<ZoneLaneDesc> profile)
        {
            for (int i = 0; i < profile.Length; i++)
            {
                for (int k = i + 1; k < profile.Length; k++)
                {
                    if (profile[i]._id == profile[k]._id) return false;
                }
            }
            return true;
        }

        /* A ring lane continues into itself (Unreal leaves rings unlinked). */
        private static ZoneShapeLaneInternalLink SelfLink(int laneIndex, ZoneLaneLinkType type) => new ZoneShapeLaneInternalLink
        {
            LaneIndex = laneIndex,
            LinkData = new ZoneLaneLinkData { DestinationLaneIndex = laneIndex, Type = type }
        };

        /* Finishes the links between lanes of one road and stores them lane by lane (part of FZoneGraphBuilder::ConnectLanes):
             1. internal links: adjacent lanes of a spline, and ring lanes to themselves,
             2. lanes that start at the same point -> Adjacent | Splitting, that end at the same point -> Adjacent | Merging,
             3. if there are no internal adjacent links (junctions), lanes running side by side -> Adjacent | Left or Right
                (+ OppositeDirection). */
        internal static void AppendGeometricLinks(ref RoadWork work, in ZoneGraphBuildSettings settings, float tolerance)
        {
            float toleranceSq = tolerance * tolerance;
            int nextInternal = 0;
            for (int source = 0; source < work.Lanes.Length; source++)
            {
                var lane = work.Lanes[source];
                lane.LinksBegin = work.Links.Length;
                bool hasAdjacent = false;
                while (nextInternal < work.InternalLinks.Length && work.InternalLinks[nextInternal].LaneIndex == source)
                {
                    var link = work.InternalLinks[nextInternal++].LinkData;
                    hasAdjacent |= link.Type == ZoneLaneLinkType.Adjacent;
                    work.Links.Add(link);
                }

                float3 start = work.Points[lane.PointsBegin], end = work.Points[lane.PointsEnd - 1];
                float3 startLeft = math.cross(work.Tangents[lane.PointsBegin], work.Ups[lane.PointsBegin]);
                float3 endLeft = math.cross(work.Tangents[lane.PointsEnd - 1], work.Ups[lane.PointsEnd - 1]);
                float sideRadiusSq = math.square(lane.Width + tolerance); // assumes lanes of the same width

                for (int other = 0; other < work.Lanes.Length; other++)
                {
                    if (other == source || !AreLaneTagsCompatible(work.OwnTags[source], work.OwnTags[other], settings.LaneConnectionMask)) continue;
                    float3 otherStart = work.Points[work.Lanes[other].PointsBegin], otherEnd = work.Points[work.Lanes[other].PointsEnd - 1];
                    float startSq = math.distancesq(start, otherStart), endSq = math.distancesq(end, otherEnd);
                    bool splits = startSq < toleranceSq, merges = endSq < toleranceSq;
                    if (splits) work.Links.Add(AdjacentLink(other, ZoneLaneLinkFlags.Splitting));
                    if (merges) work.Links.Add(AdjacentLink(other, ZoneLaneLinkFlags.Merging));
                    if (splits || merges || hasAdjacent) continue;

                    bool isOpposite = !(InRange(startSq, toleranceSq, sideRadiusSq) && InRange(endSq, toleranceSq, sideRadiusSq));
                    if (isOpposite && !(InRange(math.distancesq(start, otherEnd), toleranceSq, sideRadiusSq)
                                        && InRange(math.distancesq(end, otherStart), toleranceSq, sideRadiusSq))) continue;

                    bool startIsLeft = math.dot(startLeft, (isOpposite ? otherEnd : otherStart) - start) > 0.0f;
                    bool endIsLeft = math.dot(endLeft, (isOpposite ? otherStart : otherEnd) - end) > 0.0f;
                    if (startIsLeft != endIsLeft) continue; // the lanes cross
                    work.Links.Add(AdjacentLink(other, (startIsLeft ? ZoneLaneLinkFlags.Left : ZoneLaneLinkFlags.Right)
                                                       | (isOpposite ? ZoneLaneLinkFlags.OppositeDirection : ZoneLaneLinkFlags.None)));
                }
                lane.LinksEnd = work.Links.Length;
                work.Lanes[source] = lane;
            }
        }

        private static ZoneLaneLinkData AdjacentLink(int lane, ZoneLaneLinkFlags flags) =>
            new ZoneLaneLinkData { DestinationLaneIndex = lane, Type = ZoneLaneLinkType.Adjacent, Flags = flags };

        /* Douglas-Peucker simplification (Unreal: UE::ZoneShape::Utilities::SimplifyShape). Curves are sampled densely
           (SamplePath), but agents' short paths and cached lanes only hold a few points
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

        /*Links to lanes within the same zone (spline shape), that is why they are internal.
          laneDescIndex indexes the profile (including None spacers), currentLaneIndex is the lane index. Neighbouring
          lane descs map to currentLaneIndex +/- 1 only because spacers are skipped (no lane is created for them), so a link
          is only added when the neighbouring desc is a real lane.*/
        public static void AddAdjacentLaneLinks(int currentLaneIndex,
            int laneDescIndex, in NativeArray<ZoneLaneDesc> laneDescriptions, NativeList<ZoneShapeLaneInternalLink> internalLinks)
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

        /* Lanes are connected when they share a tag of the connection mask. A lane without any of these tags is compatible with
           everything, so profiles that do not use tags connect too (unlike in Unreal). */
        public static bool AreLaneTagsCompatible(ZoneGraphTagMask source, ZoneGraphTagMask destination, ZoneGraphTagMask connectionMask)
        {
            uint a = source.Mask & connectionMask.Mask, b = destination.Mask & connectionMask.Mask;
            return a == 0 || b == 0 || (a & b) != 0;
        }

        private static bool InRange(float value, float min, float max) => value >= min && value <= max;
    }
}
