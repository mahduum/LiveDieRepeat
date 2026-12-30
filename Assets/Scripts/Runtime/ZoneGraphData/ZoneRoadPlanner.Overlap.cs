using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Finds roads that would lie on each other, with their full width. Hand-drawn junctions do not count. */
    public sealed partial class ZoneRoadPlanner
    {
        /* Edges that only touch, and rounding where roads meet, are no overlap (m). */
        private const float OverlapTolerance = 0.3f;
        private const float SampleDistance = 1f;

        /* A road as a line with a width, which may change evenly along it. */
        private readonly struct Band
        {
            public readonly ZoneRoadPath Path;
            public readonly float StartHalfWidth, EndHalfWidth;
            public readonly bool IsClosed;
            /* Of a taper: the roads there belong to it. */
            public readonly JunctionChange Node;
            /* Of a road that changes. */
            public readonly RoadChange Part;
            public readonly int Piece;

            public Band(ZoneRoadPath path, float width, bool isClosed, RoadChange part = null, int piece = 0) : this(path, width, width, isClosed, part, piece, null) { }

            public Band(ZoneRoadPath path, float startWidth, float endWidth, bool isClosed, RoadChange part, int piece, JunctionChange node)
            {
                Path = path;
                StartHalfWidth = startWidth * 0.5f;
                EndHalfWidth = endWidth * 0.5f;
                IsClosed = isClosed;
                Node = node;
                Part = part;
                Piece = piece;
            }

            public float MaxHalfWidth => math.max(StartHalfWidth, EndHalfWidth);
            public float GetHalfWidth(float along) => math.lerp(StartHalfWidth, EndHalfWidth, math.saturate(along / math.max(1e-3f, Path.Length)));
            /* Whether the road ends at that taper. */
            public bool BelongsTo(JunctionChange node) => node != null && Part != null && (node.Ends.Contains((Part, Piece, true)) || node.Ends.Contains((Part, Piece, false)));
        }

        /* Where a point is, seen from a road. */
        private struct PlaceBeside
        {
            public float Along, Distance, Height;
            /* Positive on the right side in the direction of the road. */
            public float Sideways;
            public float3 Direction;
            /* False before the start or behind the end. */
            public bool IsBeside;
        }

        /* Parts of the path less than `ignoredLength` before or behind `ignoredAlong` do not count. If nothing else is left, IsBeside is false. */
        private static PlaceBeside GetPlaceBeside(ZoneRoadPath path, bool isClosed, float3 point, float ignoredAlong = 0f, float ignoredLength = -1f)
        {
            float2 p = point.xz;
            float best = float.MaxValue, bestT = 0f;
            int chord = 0, last = path.Positions.Length - 2;
            for (int i = 0; i <= last; i++)
            {
                if (ignoredLength > 0f)
                {
                    float between = math.abs((path.Distances[i] + path.Distances[i + 1]) * 0.5f - ignoredAlong);
                    if ((isClosed ? math.min(between, path.Length - between) : between) < ignoredLength) continue;
                }
                float2 a = path.Positions[i].xz, d = path.Positions[i + 1].xz - a;
                float t = math.saturate(math.dot(p - a, d) / math.max(1e-9f, math.lengthsq(d)));
                float distanceSq = math.distancesq(p, a + d * t);
                if (distanceSq >= best) continue;
                best = distanceSq;
                bestT = t;
                chord = i;
            }
            float3 from = path.Positions[chord], to = path.Positions[chord + 1], place = math.lerp(from, to, bestT);
            var result = new PlaceBeside
            {
                Along = math.lerp(path.Distances[chord], path.Distances[chord + 1], bestT), Distance = math.sqrt(best), Height = point.y - place.y,
                Direction = ZoneShapeUtilities.SafeDirection(to - from, float3.zero),
            };
            float2 offset = p - place.xz;
            result.Sideways = result.Distance * math.sign(offset.x * result.Direction.z - offset.y * result.Direction.x);
            result.IsBeside = best < float.MaxValue && (isClosed || !(chord == 0 && math.dot(p - path.Positions[0].xz, result.Direction.xz) < OverlapTolerance)
                && !(chord == last && math.dot(p - path.Positions[last + 1].xz, result.Direction.xz) > -OverlapTolerance));
            return result;
        }

        private bool IsInside(in Band band, float3 point, float ignoredAlong = 0f, float ignoredLength = -1f)
        {
            float reach = band.MaxHalfWidth;
            if (math.any(point.xz < band.Path.Bounds.Min.xz - reach) || math.any(point.xz > band.Path.Bounds.Max.xz + reach)) return false;
            var place = GetPlaceBeside(band.Path, band.IsClosed, point, ignoredAlong, ignoredLength);
            return place.IsBeside && place.Distance < band.GetHalfWidth(place.Along) - OverlapTolerance && math.abs(place.Height) < Options.ClearHeight;
        }

        /* The new pieces and those that get wider, with their tapers, against themselves, each other, all roads around and the junctions these have.
           `passesOver`: a new road may cross others from side to side. For a road that gets wider (`tapers` are given) those are the ones that cross it already. */
        private bool FindOverlap(List<RoadChange> parts, bool passesOver, out float3 place, List<JunctionChange> tapers = null)
        {
            var changed = new List<Band>();
            var others = new List<Band>();
            var known = new HashSet<Road>();
            foreach (var part in parts)
            {
                if (part.Road != null) known.Add(part.Road);
                for (int i = 0; i < part.Pieces.Count; i++)
                {
                    bool isRing = part.Data.IsClosed && part.Cuts.Count == 0;
                    using var points = new NativeArray<ZoneRoadPoint>(part.Pieces[i], Allocator.Temp);
                    var band = new Band(new ZoneRoadPath(points, isRing), part.GetWidth(i), isRing, part, i);
                    (part.Road == null || part.Lane != null && part.Lane.Piece == i ? changed : others).Add(band);
                }
            }
            if (tapers != null) AddTaperBands(tapers, changed);
            foreach (var road in _roads)
            {
                if (road.IsLine && !known.Contains(road)) others.Add(new Band(road.Path, road.Width, road.Data.IsClosed));
            }

            var crossings = new List<(float3 position, float radius)>();
            for (int i = 0; i < changed.Count; i++)
            {
                if (LiesOnItself(changed[i], out place)) return true;
                for (int k = i + 1; k < changed.Count; k++)
                {
                    if (!changed[i].BelongsTo(changed[k].Node) && !changed[k].BelongsTo(changed[i].Node) && FindOverlap(changed[i], changed[k], null, out place)) return true;
                }
            }
            foreach (var other in others)
            {
                crossings.Clear();
                if (passesOver)
                {
                    foreach (var band in changed)
                    {
                        if (tapers == null) FindPlacesPassedOver(band, other, crossings); else FindPlacesPassedOver(other, band, crossings);
                    }
                }
                foreach (var band in changed)
                {
                    if (!other.BelongsTo(band.Node) && FindOverlap(band, other, crossings, out place)) return true;
                }
            }
            return LiesOnJunction(parts, changed, tapers != null, out place);
        }

        /* The space between a road that gets wider and the one it goes on as. */
        private static void AddTaperBands(List<JunctionChange> nodes, List<Band> result)
        {
            foreach (var node in nodes)
            {
                if (node.MovesEntries || node.Ends.Count != 2) continue;
                var (partA, pieceA, atStartA) = node.Ends[0];
                var (partB, pieceB, atStartB) = node.Ends[1];
                ZoneRoadPoint[] a = partA.Pieces[pieceA], b = partB.Pieces[pieceB];
                using var points = new NativeArray<ZoneRoadPoint>(new[] { new ZoneRoadPoint { Position = a[atStartA ? 0 : a.Length - 1].Position }, new ZoneRoadPoint { Position = b[atStartB ? 0 : b.Length - 1].Position } }, Allocator.Temp);
                result.Add(new Band(new ZoneRoadPath(points, false), partA.GetWidth(pieceA), partB.GetWidth(pieceB), false, null, 0, node));
            }
        }

        /* Junctions in which the roads of the plan do not end. Where crossings are connected RunsThroughJunction has looked at the new road already; one that
           passes over must not end there. */
        private bool LiesOnJunction(List<RoadChange> parts, List<Band> changed, bool getsWider, out float3 place)
        {
            foreach (var junction in _roads)
            {
                if (junction.Entries == null || junction.Entries.Length < 2) continue;
                bool isConnected = false;
                foreach (var part in parts)
                {
                    isConnected |= part.StartNode?.Junction == junction || part.EndNode?.Junction == junction;
                    if (part.Road != null) isConnected |= FindJunctionAtRoadEnd(part.Road, true) == junction || FindJunctionAtRoadEnd(part.Road, false) == junction;
                }
                if (isConnected) continue;
                foreach (var entry in junction.Entries)
                {
                    using var points = new NativeArray<ZoneRoadPoint>(new[] { new ZoneRoadPoint { Position = junction.Centre }, new ZoneRoadPoint { Position = entry.Position } }, Allocator.Temp);
                    var arm = new Band(new ZoneRoadPath(points, false), entry.Profile.IsCreated ? GetWidth(entry.Profile) : 0f, false);
                    foreach (var band in changed)
                    {
                        if (getsWider ? FindOverlap(band, arm, null, out place) : HasEndInside(band, arm, out place)) return true;
                    }
                }
            }
            place = default;
            return false;
        }

        private bool HasEndInside(in Band band, in Band other, out float3 place)
        {
            foreach (float along in stackalloc[] { 0f, band.Path.Length })
            {
                float3 centre = band.Path.GetPosition(along), right = math.normalizesafe(math.cross(math.up(), band.Path.GetDirection(along))) * band.GetHalfWidth(along);
                for (int k = -2; k <= 2; k++)
                {
                    place = centre + right * (k * 0.5f);
                    if (IsInside(other, place)) return true;
                }
            }
            place = default;
            return false;
        }

        private bool FindOverlap(in Band a, in Band b, List<(float3 position, float radius)> crossings, out float3 place)
        {
            place = default;
            float reach = a.MaxHalfWidth + b.MaxHalfWidth;
            if (math.any(a.Path.Bounds.Min.xz - reach > b.Path.Bounds.Max.xz) || math.any(a.Path.Bounds.Max.xz + reach < b.Path.Bounds.Min.xz)) return false;
            // both ways: the corners of either road may be the only part inside the other one
            return HasPointInside(a, b, crossings, out place) || HasPointInside(b, a, crossings, out place);
        }

        /* A loop, or two parts side by side. What is close along the road does not count: the inside of a sharp bend always lies on itself. */
        private bool LiesOnItself(in Band band, out float3 place)
        {
            place = default;
            return TurnsBack(band.Path) && HasPointInside(band, band, null, out place, band.MaxHalfWidth * math.PI + SampleDistance);
        }

        /* A road that turns by less than half a circle in all cannot come back to itself. */
        private static bool TurnsBack(ZoneRoadPath path)
        {
            const float minTurn = 150f;
            float turn = 0f;
            float3 last = float3.zero;
            for (int i = 0; i < path.Positions.Length - 1; i++)
            {
                float3 direction = math.normalizesafe(path.Positions[i + 1] - path.Positions[i]);
                if (math.all(direction == float3.zero)) continue;
                if (math.any(last != float3.zero)) turn += math.degrees(math.acos(math.clamp(math.dot(last, direction), -1f, 1f)));
                if (turn > minTurn) return true;
                last = direction;
            }
            return false;
        }

        private bool HasPointInside(in Band a, in Band b, List<(float3 position, float radius)> ignored, out float3 place, float ignoredLength = -1f)
        {
            int steps = math.max(2, (int)math.ceil(a.Path.Length / SampleDistance));
            for (int i = 0; i <= steps; i++)
            {
                float along = a.Path.Length * i / steps;
                float3 centre = a.Path.GetPosition(along);
                float free = GetPlaceBeside(b.Path, b.IsClosed, centre, along, ignoredLength).Distance - a.MaxHalfWidth - b.MaxHalfWidth;
                if (free > 0f)
                {
                    // Nothing can be inside before the centre has come that much closer. Not beside itself: what is ignored changes from place to place.
                    if (ignoredLength < 0f) i += (int)math.min(steps, free / (a.Path.Length / steps));
                    continue;
                }
                float3 direction = a.Path.GetDirection(along);
                float3 right = math.normalizesafe(math.cross(math.up(), direction)) * a.GetHalfWidth(along);
                for (int k = -2; k <= 2; k++)
                {
                    place = centre + right * (k * 0.5f);
                    if (!IsInside(b, place, along, ignoredLength)) continue;
                    bool isIgnored = false;
                    if (ignored != null) foreach (var (position, radius) in ignored) isIgnored |= math.distance(position.xz, place.xz) < radius;
                    if (!isIgnored) return true;
                }
            }
            place = default;
            return false;
        }

        /* Only places where the road comes out again on the other side. */
        private static void FindPlacesPassedOver(in Band road, in Band other, List<(float3 position, float radius)> result)
        {
            var path = road.Path;
            if (math.any(path.Bounds.Min.xz > other.Path.Bounds.Max.xz) || math.any(path.Bounds.Max.xz < other.Path.Bounds.Min.xz)) return;
            float minSine = math.sin(math.radians(MinAngle));
            for (int i = 0; i < path.Positions.Length - 1; i++)
            {
                float2 a = path.Positions[i].xz, d = path.Positions[i + 1].xz - a;
                for (int k = 0; k < other.Path.Positions.Length - 1; k++)
                {
                    float2 c = other.Path.Positions[k].xz, e = other.Path.Positions[k + 1].xz - c;
                    float cross = d.x * e.y - d.y * e.x, sine = math.abs(cross) / math.max(1e-9f, math.length(d) * math.length(e));
                    if (sine < minSine) continue;
                    float t = ((c.x - a.x) * e.y - (c.y - a.y) * e.x) / cross, u = ((c.x - a.x) * d.y - (c.y - a.y) * d.x) / cross;
                    if (t < 0f || t > 1f || u < 0f || u > 1f) continue;
                    // the two bands share a parallelogram; its longer diagonal is not longer than this
                    float along = math.lerp(path.Distances[i], path.Distances[i + 1], t), radius = (road.MaxHalfWidth + other.MaxHalfWidth) / sine;
                    if (along < radius || path.Length - along < radius) continue;
                    result.Add((math.lerp(path.Positions[i], path.Positions[i + 1], t), radius + 0.5f));
                }
            }
        }

        /* Whether an unconnected end of the drawing would lie on a road. */
        public bool LiesEndOnRoad(in ZoneRoadDrawing drawing, bool atStart)
        {
            if (!TryGetDrawnPath(drawing, out var path)) return false;
            float halfWidth = GetWidth(drawing.Profile) * 0.5f;
            foreach (float distance in stackalloc[] { 0f, 1f })
            {
                float along = atStart ? distance : path.Length - distance;
                float3 centre = path.GetPosition(along), right = math.normalizesafe(math.cross(math.up(), path.GetDirection(along))) * halfWidth;
                for (int k = -2; k <= 2; k++)
                {
                    foreach (var road in _roads)
                    {
                        if (road.IsLine && IsInside(new Band(road.Path, road.Width, road.Data.IsClosed), centre + right * (k * 0.5f))) return true;
                    }
                }
            }
            return false;
        }

        private static bool TryGetDrawnPath(in ZoneRoadDrawing drawing, out ZoneRoadPath path)
        {
            path = null;
            if (drawing.Positions.Count < 2) return false;
            using var points = new NativeArray<ZoneRoadPoint>(MakeSmoothPoints(drawing.Positions.ToArray()), Allocator.Temp);
            path = new ZoneRoadPath(points, false);
            return path.Length >= MinPiece;
        }
    }
}
