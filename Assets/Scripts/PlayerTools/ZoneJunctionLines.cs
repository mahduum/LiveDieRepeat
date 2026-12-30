using Runtime.ZoneGraphData;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace PlayerTools
{
    /* Finds the lines to paint in a junction. Lines between lanes go on from one side to the opposite one where two lanes are neighbours on both sides; where lanes merge or
       split there are none between them. The edge of the road is painted where no other lane of the junction covers it, so it is open where a side road begins. */
    public static class ZoneJunctionLines
    {
        /* A line along a part of a lane, From and To are distances along it. */
        public struct Line
        {
            public int Lane;
            public float From, To;
            /* Metres to the right of the middle of the lane, where the lane starts and where it ends: they differ if the next road has lanes of another width. */
            public float SideAtStart, SideAtEnd;
        }

        private struct Entry
        {
            public ushort Id;
            public int Arm;
        }

        private struct Arm
        {
            public float3 Position;
            /* Into the junction. */
            public float3 Forward;
            /* Index of the arm on the opposite side, or -1. */
            public int Opposite;
        }

        private struct Lane
        {
            public int From, To;
            public bool GoesAcross;
            /* Of its whole surface. */
            public float3 Min, Max;
        }

        private const float SamePlace = 0.05f, SameDirection = 0.01f, SameEdge = 0.25f, StepLength = 0.5f, ProbeDistance = 0.04f;
        /* More than 45 degrees is a turn. */
        private const float MinAcrossCos = 0.7071f;

        /* Adds the lines of one junction to `lines`. */
        public static unsafe void Find(ref ZoneGraphStorage graph, int zoneIndex, NativeList<Line> lines)
            => new FindJob { Graph = (ZoneGraphStorage*)UnsafeUtility.AddressOf(ref graph), ZoneIndex = zoneIndex, Lines = lines }.Run();

        /* A job only for the sake of Burst: the preview of a new road looks for its lines in every frame. */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private unsafe struct FindJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public ZoneGraphStorage* Graph;
            public int ZoneIndex;
            public NativeList<Line> Lines;

            // made in the job, so they are still empty when it starts
            [NativeDisableContainerSafetyRestriction] private NativeList<Entry> _entries;
            [NativeDisableContainerSafetyRestriction] private NativeList<Arm> _arms;
            [NativeDisableContainerSafetyRestriction] private NativeList<Lane> _lanes;

            public void Execute()
            {
                _entries = new NativeList<Entry>(8, Allocator.Temp);
                _arms = new NativeList<Arm>(8, Allocator.Temp);
                _lanes = new NativeList<Lane>(32, Allocator.Temp);
                ref var graph = ref *Graph;
                var zone = graph.Zones[ZoneIndex];
                CollectArmsAndLanes(ref graph, zone);
                FindOppositeArms();
                FindLanesGoingAcross();
                for (int i = 0; i < _lanes.Length; i++)
                {
                    AddEdge(ref graph, zone.LanesBegin, i, false);
                    AddEdge(ref graph, zone.LanesBegin, i, true);
                }
            }

            private void CollectArmsAndLanes(ref ZoneGraphStorage graph, in ZoneData zone)
            {
                for (int i = zone.LanesBegin; i < zone.LanesEnd; i++)
                {
                    var data = graph.Lanes[i];
                    var key = graph.LaneKeys[i];
                    var lane = new Lane
                    {
                        From = GetArm(key.StartEntry, graph.LanePoints[data.PointsBegin], graph.LaneTangentVectors[data.PointsBegin], zone.IsHandDrawn),
                        To = GetArm(key.EndEntry, graph.LanePoints[data.PointsEnd - 1], -graph.LaneTangentVectors[data.PointsEnd - 1], zone.IsHandDrawn),
                        Min = float.MaxValue, Max = float.MinValue,
                    };
                    for (int k = data.PointsBegin; k < data.PointsEnd; k++)
                    {
                        lane.Min = math.min(lane.Min, graph.LanePoints[k] - data.Width * 0.5f);
                        lane.Max = math.max(lane.Max, graph.LanePoints[k] + data.Width * 0.5f);
                    }
                    _lanes.Add(lane);
                }
            }

            /* In hand-drawn junctions every path has its own entries, also if several begin at the same place. */
            private int GetArm(ushort entry, float3 position, float3 forward, bool isHandDrawn)
            {
                foreach (var known in _entries)
                {
                    if (known.Id == entry) return known.Arm;
                }
                int arm = 0;
                while (arm < _arms.Length && !(isHandDrawn && math.distancesq(position, _arms[arm].Position) < SamePlace * SamePlace && math.dot(forward, _arms[arm].Forward) > 1f - SameDirection)) arm++;
                if (arm == _arms.Length) _arms.Add(new Arm { Position = position, Forward = forward, Opposite = -1 });
                _entries.Add(new Entry { Id = entry, Arm = arm });
                return arm;
            }

            /* Two arms are opposite if each is the straightest way on from the other. With only two arms there is no other way, whatever the angle. */
            private void FindOppositeArms()
            {
                for (int i = 0; i < _arms.Length; i++)
                {
                    var arm = _arms[i];
                    float best = _arms.Length == 2 ? -2f : MinAcrossCos;
                    foreach (var lane in _lanes)
                    {
                        int other = lane.From == i ? lane.To : lane.To == i ? lane.From : -1;
                        if (other < 0 || other == arm.Opposite) continue;
                        float score = -math.dot(arm.Forward, _arms[other].Forward);
                        if (score < best - SameDirection) continue;
                        arm.Opposite = score > best + SameDirection || arm.Opposite == -1 ? other : -2; // -2: a fork, none of the ways is the main one
                        best = math.max(best, score);
                    }
                    _arms[i] = arm;
                }
            }

            private void FindLanesGoingAcross()
            {
                for (int i = 0; i < _lanes.Length; i++)
                {
                    var lane = _lanes[i];
                    lane.GoesAcross = _arms[lane.From].Opposite == lane.To && _arms[lane.To].Opposite == lane.From;
                    _lanes[i] = lane;
                }
            }

            private void AddEdge(ref ZoneGraphStorage graph, int lanesBegin, int index, bool isRight)
            {
                var data = graph.Lanes[lanesBegin + index];
                float side = data.Width * (isRight ? 0.5f : -0.5f);
                var line = new Line { Lane = lanesBegin + index, To = graph.LanePointProgressions[data.PointsEnd - 1], SideAtStart = side, SideAtEnd = side };
                int neighbour = _lanes[index].GoesAcross ? FindNeighbour(ref graph, lanesBegin, index, isRight, ref line) : -1;
                if (neighbour < 0)
                {
                    AddUncoveredParts(ref graph, lanesBegin, line, index, -1, isRight ? ProbeDistance : -ProbeDistance);
                    return;
                }
                if (neighbour < index) return; // the neighbour has added it
                // Nobody turns across the line between lanes for different traffic, such as a pavement, except at the side roads.
                if (ZoneShapeUtilities.AreLaneTagsCompatible(graph.LaneOwnTags[lanesBegin + index], graph.LaneOwnTags[lanesBegin + neighbour], graph.LaneConnectionMask)) Lines.Add(line);
                else AddUncoveredParts(ref graph, lanesBegin, line, index, neighbour, 0f);
            }

            /* The lane beside this edge on both sides of the junction, or -1. Sets where the line between them runs. */
            private int FindNeighbour(ref ZoneGraphStorage graph, int lanesBegin, int index, bool isRight, ref Line line)
            {
                var data = graph.Lanes[lanesBegin + index];
                int first = data.PointsBegin, last = data.PointsEnd - 1;
                float3 start = GetEdge(ref graph, data, first, isRight), end = GetEdge(ref graph, data, last, isRight);
                for (int i = 0; i < _lanes.Length; i++)
                {
                    if (i == index || !_lanes[i].GoesAcross) continue;
                    var other = graph.Lanes[lanesBegin + i];
                    int otherFirst = other.PointsBegin, otherLast = other.PointsEnd - 1;
                    // A lane keeps the width it starts with, so at its end the edge can be beside that of the next lane.
                    float reach = math.min(data.Width, other.Width) * SameEdge, reachSq = reach * reach;
                    float3 otherStart = GetEdge(ref graph, other, otherFirst, !isRight), otherEnd = GetEdge(ref graph, other, otherLast, !isRight);
                    if (math.distancesq(start, otherStart) < reachSq && math.distancesq(end, otherEnd) < reachSq)
                    {
                        line.SideAtStart = GetSide(ref graph, first, (start + otherStart) * 0.5f);
                        line.SideAtEnd = GetSide(ref graph, last, (end + otherEnd) * 0.5f);
                        return i;
                    }
                    otherStart = GetEdge(ref graph, other, otherFirst, isRight);
                    otherEnd = GetEdge(ref graph, other, otherLast, isRight);
                    if (math.distancesq(start, otherEnd) < reachSq && math.distancesq(end, otherStart) < reachSq)
                    {
                        line.SideAtStart = GetSide(ref graph, first, start);
                        line.SideAtEnd = GetSide(ref graph, last, otherStart); // where the other one starts, its own edge is the exact one
                        return i;
                    }
                }
                return -1;
            }

            private static float GetSide(ref ZoneGraphStorage graph, int point, float3 place)
                => math.dot(place - graph.LanePoints[point], GetRight(graph.LaneUpVectors[point], graph.LaneTangentVectors[point]));

            /* `probe`: how far to the right of the line to look. */
            private void AddUncoveredParts(ref ZoneGraphStorage graph, int lanesBegin, in Line whole, int index, int neighbour, float probe)
            {
                int steps = math.max(1, (int)math.ceil(whole.To / StepLength));
                float step = whole.To / steps, from = 0f;
                bool wasOpen = false;
                for (int i = 0; i < steps; i++)
                {
                    float distance = (i + 0.5f) * step;
                    bool isOpen = IsUncovered(ref graph, lanesBegin, whole, index, neighbour, probe, distance);
                    if (i == 0) wasOpen = isOpen;
                    if (isOpen == wasOpen) continue;
                    float before = distance - step, after = distance;
                    for (int k = 0; k < 4; k++) // to 3 cm
                    {
                        float middle = (before + after) * 0.5f;
                        if (IsUncovered(ref graph, lanesBegin, whole, index, neighbour, probe, middle) == wasOpen) before = middle; else after = middle;
                    }
                    if (wasOpen) AddPart(whole, from, after);
                    from = after;
                    wasOpen = isOpen;
                }
                if (wasOpen) AddPart(whole, from, whole.To);
            }

            private void AddPart(Line line, float from, float to)
            {
                line.From = from;
                line.To = to;
                Lines.Add(line);
            }

            private bool IsUncovered(ref ZoneGraphStorage graph, int lanesBegin, in Line line, int index, int neighbour, float probe, float distance)
            {
                var data = graph.Lanes[line.Lane];
                int point = data.PointsBegin;
                GetPlace(ref graph, data, distance, ref point, out var centre, out var right, out _);
                return !IsCovered(ref graph, lanesBegin, index, neighbour, centre + right * (GetSideAt(ref graph, line, distance) + probe));
            }

            private static float3 GetEdge(ref ZoneGraphStorage graph, in ZoneLaneData lane, int point, bool isRight)
                => graph.LanePoints[point] + GetRight(graph.LaneUpVectors[point], graph.LaneTangentVectors[point]) * (lane.Width * (isRight ? 0.5f : -0.5f));

            private bool IsCovered(ref ZoneGraphStorage graph, int lanesBegin, int index, int neighbour, float3 place)
            {
                for (int i = 0; i < _lanes.Length; i++)
                {
                    if (i == index || i == neighbour) continue;
                    // beside a line between lanes only the lanes that turn off count
                    if (neighbour >= 0 && _lanes[i].GoesAcross && (_lanes[i].From == _lanes[index].From || _lanes[i].From == _lanes[index].To)) continue;
                    if (math.any(place < _lanes[i].Min) || math.any(place > _lanes[i].Max)) continue;
                    var data = graph.Lanes[lanesBegin + i];
                    float reachSq = data.Width * data.Width * 0.25f;
                    for (int k = data.PointsBegin; k < data.PointsEnd - 1; k++)
                    {
                        float3 a = graph.LanePoints[k], b = graph.LanePoints[k + 1];
                        if (math.distancesq(place, math.lerp(a, b, ZoneGraphQuery.ClosestTimeOnSegment(place, a, b))) < reachSq) return true;
                    }
                }
                return false;
            }
        }

        public static float GetSideAt(ref ZoneGraphStorage graph, in Line line, float distance)
        {
            float length = graph.LanePointProgressions[graph.Lanes[line.Lane].PointsEnd - 1];
            return length > 0f ? math.lerp(line.SideAtStart, line.SideAtEnd, distance / length) : line.SideAtStart;
        }

        /* `point`: where to begin to search, a point of the lane at or before the distance; moves on with it. */
        public static void GetPlace(ref ZoneGraphStorage graph, in ZoneLaneData lane, float distance, ref int point, out float3 centre, out float3 right, out float3 up)
        {
            while (point < lane.PointsEnd - 2 && graph.LanePointProgressions[point + 1] <= distance) point++;
            float begin = graph.LanePointProgressions[point], end = graph.LanePointProgressions[point + 1], t = end > begin ? math.saturate((distance - begin) / (end - begin)) : 0f;
            centre = math.lerp(graph.LanePoints[point], graph.LanePoints[point + 1], t);
            up = math.normalizesafe(math.lerp(graph.LaneUpVectors[point], graph.LaneUpVectors[point + 1], t), math.up());
            right = GetRight(up, math.lerp(graph.LaneTangentVectors[point], graph.LaneTangentVectors[point + 1], t));
        }

        public static float3 GetRight(float3 up, float3 tangent) => math.normalizesafe(math.cross(up, tangent));
    }
}
