using System.Collections.Generic;
using Data;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* One more lane for roads that are there: a road drawn alongside another one, with some overlap, widens it along the drawn stretch. The lanes it has stay
       where they are. */
    public sealed partial class ZoneRoadPlanner
    {
        /* So much of a drawing must run alongside roads or through their junctions. */
        private const float MinParallelPart = 0.8f;
        /* Shorter stretches do not count (m). */
        private const float MinStretch = 8f;

        private sealed class AddedLane
        {
            public int Piece;
            public float Width;
            /* 1 = on the right in the direction of the road, -1 = on the left. */
            public int Side;
            public BlobAssetReference<LaneProfileBlobAsset> Profile;
        }

        /* Part of a road beside which the drawing runs. In a ring it goes from From onwards, past the start if To is smaller. */
        private struct ParallelStretch
        {
            public Road Road;
            public float From, To, Length;
            public int Side;
        }

        /* Made for plans, by content. */
        private readonly List<BlobAssetReference<LaneProfileBlobAsset>> _widerProfiles = new List<BlobAssetReference<LaneProfileBlobAsset>>();

        public void Dispose()
        {
            foreach (var profile in _widerProfiles) profile.Dispose();
            _widerProfiles.Clear();
        }

        /* The option to add a lane instead of a road, if the drawing runs alongside others. */
        public bool TryFindLaneOption(in ZoneRoadDrawing drawing, out ZoneConnection option)
        {
            option = default;
            var stretches = FindParallelStretches(drawing);
            if (stretches.Count == 0) return false;
            var longest = stretches[0];
            foreach (var stretch in stretches) if (stretch.Length > longest.Length) longest = stretch;
            option = new ZoneConnection
            {
                Type = ZoneConnectionType.AddLane, Road = longest.Road.Data.Id, AtStart = longest.Side < 0, Position = drawing.Positions[drawing.Positions.Count - 1], Score = float.MinValue,
            };
            return true;
        }

        private List<ParallelStretch> FindParallelStretches(in ZoneRoadDrawing drawing)
        {
            var result = new List<ParallelStretch>();
            if (!TryGetDrawnPath(drawing, out var path)) return result;
            int steps = math.max(2, (int)math.ceil(path.Length / SampleDistance));
            float step = path.Length / steps, halfWidth = GetWidth(drawing.Profile) * 0.5f, minCos = math.cos(math.radians(MinAngle));
            var isCovered = new bool[steps + 1];
            // between two roads the drawing belongs to the nearer one; in the middle it stays with the one it was at
            // at a corner that is drawn rounder than it is, the directions differ for a moment
            const float cornerCos = 0.5f;
            var candidates = new List<(Road road, PlaceBeside[] places, bool[] isNear)>();
            foreach (var road in _roads)
            {
                if (road.Entries != null)
                {
                    for (int i = 0; i <= steps; i++) isCovered[i] |= IsInJunction(road, path.GetPosition(step * i));
                    continue;
                }
                float reach = halfWidth + road.Width * 0.5f - OverlapTolerance;
                if (!road.IsLine || math.any(path.Bounds.Min.xz - reach > road.Path.Bounds.Max.xz) || math.any(path.Bounds.Max.xz + reach < road.Path.Bounds.Min.xz)) continue;
                var places = new PlaceBeside[steps + 1];
                var isNear = new bool[steps + 1];
                bool isAnyNear = false;
                for (int i = 0; i <= steps; i++)
                {
                    var place = places[i] = GetPlaceBeside(road.Path, road.Data.IsClosed, path.GetPosition(step * i));
                    isNear[i] = place.IsBeside && place.Distance < reach && math.abs(math.dot(place.Direction, path.GetDirection(step * i))) >= cornerCos && math.abs(place.Height) < Options.ClearHeight;
                    isAnyNear |= isNear[i];
                }
                if (isAnyNear) candidates.Add((road, places, isNear));
            }
            var nearest = new int[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                const float clearlyNearer = 0.5f;
                nearest[i] = -1;
                float best = float.MaxValue;
                for (int k = 0; k < candidates.Count; k++)
                {
                    if (!candidates[k].isNear[i]) continue;
                    float gap = candidates[k].places[i].Distance - candidates[k].road.Width * 0.5f - (i > 0 && nearest[i - 1] == k ? clearlyNearer : 0f);
                    if (gap >= best) continue;
                    best = gap;
                    nearest[i] = k;
                }
            }

            for (int c = 0; c < candidates.Count; c++)
            {
                var (road, places, _) = candidates[c];
                float maxJump = halfWidth * 2f + road.Width + step;
                // the longest unbroken run
                int runLength = 0, bestLength = 0, gap = 0, maxGap = (int)math.ceil((halfWidth * 2f + road.Width) / step);
                float sideways = 0f, bestSideways = 0f;
                PlaceBeside first = default, last = default, bestFirst = default, bestLast = default;
                bool isForward = true, bestIsForward = true;
                for (int i = 0; i <= steps; i++)
                {
                    if (nearest[i] != c)
                    {
                        runLength = gap = 0;
                        continue;
                    }
                    var place = places[i];
                    float cos = math.dot(place.Direction, path.GetDirection(step * i));
                    bool goesForward = cos > 0f;
                    if (math.abs(cos) < minCos)
                    {
                        if (runLength > 0 && ++gap <= maxGap) runLength++; else runLength = gap = 0;
                        continue;
                    }
                    float jump = math.abs(place.Along - last.Along);
                    if (road.Data.IsClosed) jump = math.min(jump, road.Path.Length - jump);
                    // from one side of a hairpin to the other
                    if (runLength > 0 && (goesForward != isForward || jump > maxJump + gap * step * 1.5f)) runLength = 0;
                    for (int k = runLength > 0 ? i - gap : i; k <= i; k++) isCovered[k] = true;
                    gap = 0;
                    if (runLength++ == 0)
                    {
                        first = place;
                        sideways = 0f;
                        isForward = goesForward;
                    }
                    last = place;
                    sideways += place.Sideways;
                    if (runLength <= bestLength) continue;
                    (bestLength, bestFirst, bestLast, bestSideways, bestIsForward) = (runLength, first, last, sideways, isForward);
                }
                float length = (bestLength - 1) * step;
                if (length < MinStretch) continue;
                result.Add(new ParallelStretch
                {
                    Road = road, Length = length, Side = bestSideways >= 0f ? 1 : -1, From = bestIsForward ? bestFirst.Along : bestLast.Along, To = bestIsForward ? bestLast.Along : bestFirst.Along,
                });
            }
            int covered = 0;
            foreach (bool sample in isCovered) if (sample) covered++;
            if (covered < MinParallelPart * isCovered.Length) result.Clear();
            result.RemoveAll(IsWithoutFittingLane(drawing.Profile));
            return result;
        }

        private static System.Predicate<ParallelStretch> IsWithoutFittingLane(BlobAssetReference<LaneProfileBlobAsset> drawn) => stretch => FindLaneToCopy(stretch.Road.Data.Profile, drawn, stretch.Side) < 0;

        private bool IsInJunction(Road junction, float3 point)
        {
            foreach (var entry in junction.Entries)
            {
                float halfWidth = entry.Profile.IsCreated ? GetWidth(entry.Profile) * 0.5f : 0f;
                if (GetDistanceToSegment(point.xz, junction.Centre.xz, entry.Position.xz) < halfWidth && math.abs(point.y - junction.Centre.y) < Options.ClearHeight) return true;
            }
            return false;
        }

        /* The outermost lane on that side that is for the same traffic as the drawn road: beside a pavement, a street lane goes between the pavement and the street. */
        private static int FindLaneToCopy(BlobAssetReference<LaneProfileBlobAsset> profile, BlobAssetReference<LaneProfileBlobAsset> drawn, int side)
        {
            uint tags = GetMainTraffic(drawn);
            ref var lanes = ref profile.Value.LaneDescriptions;
            for (int i = 0; i < lanes.Length; i++)
            {
                int index = side > 0 ? i : lanes.Length - 1 - i; // listed from the right edge to the left one
                if (lanes[index]._direction != ZoneLaneDirection.None && ((lanes[index]._tags.Mask & tags) != 0 || lanes[index]._tags.Mask == tags)) return index;
            }
            return -1;
        }

        /* The tags of the lanes that take up most of the width: of a street with pavements, those of the street. */
        private static uint GetMainTraffic(BlobAssetReference<LaneProfileBlobAsset> profile)
        {
            ref var lanes = ref profile.Value.LaneDescriptions;
            uint best = 0;
            float bestWidth = 0f;
            for (int i = 0; i < lanes.Length; i++)
            {
                float width = 0f, fromMiddle = 0f;
                for (int k = 0; k < lanes.Length; k++)
                {
                    if (lanes[k]._direction == ZoneLaneDirection.None || lanes[k]._tags.Mask != lanes[i]._tags.Mask) continue;
                    width += lanes[k]._width;
                    fromMiddle += math.abs(k - (lanes.Length - 1) * 0.5f);
                }
                width -= fromMiddle * 0.001f; // of two with the same width, the inner one
                if (width <= bestWidth) continue;
                bestWidth = width;
                best = lanes[i]._tags.Mask;
            }
            return best;
        }

        /* Keeps the id of the profile: rules and the choice of lanes in junctions go by it. */
        private BlobAssetReference<LaneProfileBlobAsset> GetWiderProfile(BlobAssetReference<LaneProfileBlobAsset> profile, int copied, int side)
        {
            var lanes = new List<ZoneLaneDesc>(profile.Value.LaneDescriptions.ToArray());
            // lanes without own ids are known by their place, which would change
            using (var native = new NativeArray<ZoneLaneDesc>(lanes.ToArray(), Allocator.Temp))
            {
                if (!ZoneShapeUtilities.HasUniqueLaneIds(native))
                {
                    for (int i = 0; i < lanes.Count; i++)
                    {
                        var lane = lanes[i];
                        lane._id = (ushort)i;
                        lanes[i] = lane;
                    }
                }
            }
            var added = lanes[copied];
            foreach (var lane in lanes) added._id = (ushort)math.max(added._id, lane._id + 1);
            lanes.Insert(side > 0 ? copied : copied + 1, added);

            var wider = LaneProfileBlobAsset.Create(lanes.ToArray(), profile.Value.Id);
            foreach (var known in _widerProfiles)
            {
                if (!ZoneRoadRegistry.IsSame(ref known.Value, ref wider.Value)) continue;
                wider.Dispose();
                return known;
            }
            _widerProfiles.Add(wider);
            return wider;
        }

        private Plan MakeLanePlan(in ZoneRoadDrawing drawing)
        {
            var plan = new Plan { AddsLane = true };
            float3 end = drawing.Positions[drawing.Positions.Count - 1];
            var stretches = FindParallelStretches(drawing);
            if (stretches.Count == 0) return plan.Fail(ZoneRoadProblem.Gone, end);

            var parts = new List<RoadChange>();
            var nodes = new List<JunctionChange>();
            foreach (var stretch in stretches)
            {
                // all of them first: the width counts for the tapers they share
                var road = stretch.Road;
                int copied = FindLaneToCopy(road.Data.Profile, drawing.Profile, stretch.Side);
                GetOrAddRoadChange(road, parts).Lane = new AddedLane
                {
                    Side = stretch.Side, Width = road.Data.Profile.Value.LaneDescriptions[copied]._width, Profile = GetWiderProfile(road.Data.Profile, copied, stretch.Side),
                };
            }
            foreach (var stretch in stretches) LimitLaneToStretch(stretch, parts, nodes);
            foreach (var stretch in stretches) MakeRoomAtJunctions(GetOrAddRoadChange(stretch.Road, parts), parts, nodes);

            foreach (var node in nodes)
            {
                if (!node.MovesEntries && !TryUpdateSetback(node, 0f)) return plan.Fail(ZoneRoadProblem.AngleTooSmall, node.Position);
            }
            foreach (var part in parts)
            {
                var problem = CutIntoPieces(part, out float3 place);
                if (problem != ZoneRoadProblem.None) return plan.Fail(problem, place);
                if (part.Lane == null) continue;
                bool isRing = part.Data.IsClosed && part.Cuts.Count == 0;
                part.Pieces[part.Lane.Piece] = MoveSideways(part.Pieces[part.Lane.Piece], isRing, part.Lane.Side * part.Lane.Width * 0.5f);
            }
            if (FindOverlap(parts, true, out var overlap, nodes)) return plan.Fail(ZoneRoadProblem.Overlap, overlap);
            plan.Parts.AddRange(parts);
            plan.Nodes.AddRange(nodes);
            return plan;
        }

        /* Cuts the road where the added lane begins and ends, or connects it at the ends of the road. */
        private void LimitLaneToStretch(in ParallelStretch stretch, List<RoadChange> parts, List<JunctionChange> nodes)
        {
            var road = stretch.Road;
            var part = GetOrAddRoadChange(road, parts);

            // the rest of the road must be long enough for a taper, else the lane goes on to the end
            float setback = math.max(Options.LaneTaper, road.Width) * 0.5f, minRest = setback + 2f * MinPiece, length = road.Path.Length;
            if (road.Data.IsClosed)
            {
                if (length - stretch.Length < minRest + setback) return; // all round; the drawing may be longer than the ring
                float covered = stretch.To >= stretch.From ? stretch.To - stretch.From : stretch.To - stretch.From + length;
                if (length - covered < minRest + setback) return;
                AddTaper(part, stretch.From, nodes);
                AddTaper(part, stretch.To, nodes);
                part.Lane.Piece = stretch.From < stretch.To ? 0 : 1; // pieces begin at the cuts in order
                return;
            }
            float from = stretch.From, to = stretch.To;
            // a hand-drawn junction cannot follow a road that gets wider
            bool isStartFixed = IsAtHandDrawnJunction(road, true), isEndFixed = IsAtHandDrawnJunction(road, false);
            if (isStartFixed) from = math.max(from, minRest);
            if (isEndFixed) to = math.min(to, length - minRest);
            if (isStartFixed || from >= minRest)
            {
                AddTaper(part, from, nodes);
                part.Lane.Piece = 1;
            }
            else AddJunctionAtRoadEnd(part, true, parts, nodes);
            if (isEndFixed || length - to >= minRest) AddTaper(part, to, nodes);
            else AddJunctionAtRoadEnd(part, false, parts, nodes);
        }

        private void AddTaper(RoadChange part, float along, List<JunctionChange> nodes)
        {
            var node = new JunctionChange { Position = part.Path.GetPosition(along), MinSetback = Options.LaneTaper * 0.5f };
            AddCut(part, along, node);
            nodes.Add(node);
        }

        /* A road that went on without a junction where this one ends has other lanes now, so the two need one. An existing junction only gets the new width. */
        private void AddJunctionAtRoadEnd(RoadChange part, bool atStart, List<RoadChange> parts, List<JunctionChange> nodes)
        {
            if ((atStart ? part.StartNode : part.EndNode) != null) return; // shared with another road that gets a lane
            var junction = FindJunctionAtRoadEnd(part.Road, atStart);
            if (junction != null)
            {
                SetNode(part, atStart, GetOrAddMovedJunction(junction, nodes));
                return;
            }
            float3 place = part.Road.GetEnd(atStart);
            var ends = GetLooseEnds(place);
            if (ends.Count < 2) return;
            var node = new JunctionChange { Position = place, MinSetback = Options.LaneTaper * 0.5f };
            foreach (var (road, isStart) in ends)
            {
                SetNode(GetOrAddRoadChange(road, parts), isStart, node);
                node.Arms.Add((-GetOutward(road.Points, isStart), road.Width + (GetOrAddRoadChange(road, parts).Lane?.Width ?? 0f)));
            }
            nodes.Add(node);
        }

        private static void SetNode(RoadChange part, bool atStart, JunctionChange node)
        {
            if (atStart) part.StartNode = node; else part.EndNode = node;
        }

        private static JunctionChange GetOrAddMovedJunction(Road junction, List<JunctionChange> nodes)
        {
            foreach (var known in nodes)
            {
                if (known.Junction == junction) return known;
            }
            var node = new JunctionChange { Junction = junction, Position = junction.Centre, MovesEntries = true };
            nodes.Add(node);
            return node;
        }

        /* The other roads at a junction end further back where the wider road now is. */
        private void MakeRoomAtJunctions(RoadChange part, List<RoadChange> parts, List<JunctionChange> nodes)
        {
            foreach (bool atStart in new[] { true, false })
            {
                var node = atStart ? part.StartNode : part.EndNode;
                if (node == null || !node.MovesEntries) continue;
                float3 away = -GetOutward(part.Points, atStart), forward = atStart ? away : -away;
                float3 side = math.normalizesafe(math.cross(math.up(), forward)) * part.Lane.Side;
                foreach (var road in _roads)
                {
                    if (!road.IsLine || road.Data.IsClosed) continue;
                    foreach (bool isStart in new[] { true, false })
                    {
                        if (road == part.Road && isStart == atStart || System.Array.FindIndex(node.Junction.Entries, entry => IsEntryOfRoadEnd(entry, road, isStart)) < 0) continue;
                        float3 direction = -GetOutward(road.Points, isStart);
                        float sine = math.dot(direction, side);
                        if (sine < math.sin(math.radians(MinAngle))) continue;
                        var other = GetOrAddRoadChange(road, parts);
                        SetNode(other, isStart, node);
                        float room = part.Lane.Width / math.max(0.5f, sine);
                        if (isStart) other.ShortenStart = math.max(other.ShortenStart, room); else other.ShortenEnd = math.max(other.ShortenEnd, room);
                    }
                }
            }
        }

        /* Positive = to the right. A moved curve is only nearly parallel to the old one, so curves are cut until it is close enough: the lanes must stay where
           they are. */
        private static ZoneRoadPoint[] MoveSideways(ZoneRoadPoint[] points, bool isClosed, float distance)
        {
            const float maxError = 0.02f;
            const int maxRounds = 4;
            using var native = new NativeArray<ZoneRoadPoint>(points, Allocator.Temp);
            var path = new ZoneRoadPath(native, isClosed);
            for (int round = 0;; round++)
            {
                var moved = MovePointsSideways(points, isClosed, distance);
                if (round == maxRounds) return moved;
                var finer = new List<ZoneRoadPoint>();
                bool isCut = false;
                int count = points.Length, curves = isClosed ? count : count - 1;
                for (int i = 0; i < curves; i++)
                {
                    int next = (i + 1) % count;
                    if (i == 0) finer.Add(points[0]);
                    float error = 0f;
                    if (!IsStraight(points[i], points[next]))
                    {
                        foreach (float t in stackalloc[] { 0.25f, 0.5f, 0.75f })
                        {
                            float3 place = ZoneGraphRoads.EvaluateCurve(moved[i], moved[next], t);
                            error = math.max(error, math.abs(GetPlaceBeside(path, isClosed, place).Distance - math.abs(distance)));
                        }
                    }
                    if (error > maxError)
                    {
                        isCut = true;
                        var end = points[next];
                        var from = finer[finer.Count - 1];
                        var middle = CutInHalf(ref from, ref end);
                        finer[finer.Count - 1] = from;
                        finer.Add(middle);
                        if (next == 0) finer[0] = WithHandleIn(finer[0], end.HandleIn); else finer.Add(end);
                    }
                    else if (next != 0) finer.Add(points[next]);
                }
                if (!isCut) return moved;
                points = finer.ToArray();
            }
        }

        private static ZoneRoadPoint WithHandleIn(ZoneRoadPoint point, float3 handle)
        {
            point.HandleIn = handle;
            return point;
        }

        private static bool IsStraight(in ZoneRoadPoint from, in ZoneRoadPoint to)
        {
            float3 line = math.normalizesafe(to.Position - from.Position);
            return math.length(math.cross(line, from.HandleOut)) < 1e-3f && math.length(math.cross(line, to.HandleIn)) < 1e-3f;
        }

        /* Both halves together have the shape of the whole. */
        private static ZoneRoadPoint CutInHalf(ref ZoneRoadPoint from, ref ZoneRoadPoint to)
        {
            float3 p1 = from.Position + from.HandleOut, p2 = to.Position + to.HandleIn, a = (from.Position + p1) * 0.5f, b = (p1 + p2) * 0.5f, c = (p2 + to.Position) * 0.5f;
            float3 d = (a + b) * 0.5f, e = (b + c) * 0.5f, middle = (d + e) * 0.5f;
            from.HandleOut = a - from.Position;
            to.HandleIn = c - to.Position;
            return new ZoneRoadPoint { Position = middle, HandleIn = d - middle, HandleOut = e - middle, Up = ZoneShapeUtilities.TurnUp(ZoneShapeUtilities.SafeDirection(from.Up, math.up()), ZoneShapeUtilities.SafeDirection(to.Up, math.up()), 0.5f) };
        }

        /* Handles grow or shrink with their curve. */
        private static ZoneRoadPoint[] MovePointsSideways(ZoneRoadPoint[] points, bool isClosed, float distance)
        {
            int count = points.Length;
            var result = (ZoneRoadPoint[])points.Clone();
            for (int i = 0; i < count; i++)
            {
                bool hasNext = isClosed || i < count - 1, hasPrevious = isClosed || i > 0;
                ZoneRoadPoint point = points[i], next = points[(i + 1) % count], previous = points[(i + count - 1) % count];
                float3 forward = hasNext ? GetDirectionAtPoint(point.Position, point.HandleOut, next.Position + next.HandleIn, next.Position) : float3.zero;
                float3 arriving = hasPrevious ? -GetDirectionAtPoint(point.Position, point.HandleIn, previous.Position + previous.HandleOut, previous.Position) : forward;
                if (!hasNext) forward = arriving;
                float3 middle = math.normalizesafe(forward + arriving, forward);
                float3 right = math.normalizesafe(math.cross(point.Up, middle));
                result[i].Position += right * (distance / math.max(0.5f, math.dot(middle, forward))); // corners stay sharp
            }
            for (int i = 0; i < (isClosed ? count : count - 1); i++)
            {
                int next = (i + 1) % count;
                float scale = math.distance(result[i].Position, result[next].Position) / math.max(1e-3f, math.distance(points[i].Position, points[next].Position));
                result[i].HandleOut = points[i].HandleOut * scale;
                result[next].HandleIn = points[next].HandleIn * scale;
            }
            return result;
        }

        private static float3 GetDirectionAtPoint(float3 position, float3 handle, float3 farHandle, float3 far)
        {
            if (math.lengthsq(handle) > 1e-6f) return math.normalize(handle);
            return math.normalizesafe(farHandle - position, math.normalizesafe(far - position));
        }
    }
}
