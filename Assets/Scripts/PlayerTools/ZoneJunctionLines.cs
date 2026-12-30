using Runtime.ZoneGraphData;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace PlayerTools
{
    /* Finds the lines to paint in a junction. Lines between lanes go on from one side to the opposite one where a lane leads to exactly one lane there, and that lane is
       reached by no other from this side. The edge of the road is painted where no other lane of the junction covers it, so it is open where a side road begins. */
    public static class ZoneJunctionLines
    {
        /* A part of one edge of a lane, in distances along the lane. */
        public struct Line
        {
            public int Lane;
            public bool IsRight;
            public float From, To;
        }

        private struct Arm
        {
            public ushort Entry;
            /* Into the junction. */
            public float3 Forward;
            /* Index of the arm on the opposite side, or -1. */
            public int Opposite;
        }

        private struct Lane
        {
            public int From, To;
            public bool GoesAcross, IsOneToOne;
            /* Of its whole surface. */
            public float3 Min, Max;
        }

        private const float SamePlace = 0.05f, SameDirection = 0.01f, StepLength = 0.5f, ProbeDistance = 0.1f;
        /* More than 45 degrees is a turn. */
        private const float MinAcrossCos = 0.7071f;

        /* Adds the lines of one junction to `lines`. */
        public static unsafe void Find(ref ZoneGraphStorage graph, int zoneIndex, NativeList<Line> lines)
            => new FindJob { Graph = (ZoneGraphStorage*)UnsafeUtility.AddressOf(ref graph), ZoneIndex = zoneIndex, Lines = lines }.Run();

        /* A job only for the sake of Burst: the preview of a new road looks for its lines in every frame. */
        [BurstCompile]
        private unsafe struct FindJob : IJob
        {
            [NativeDisableUnsafePtrRestriction] public ZoneGraphStorage* Graph;
            public int ZoneIndex;
            public NativeList<Line> Lines;

            // made in the job, so they are still empty when it starts
            [NativeDisableContainerSafetyRestriction] private NativeList<Arm> _arms;
            [NativeDisableContainerSafetyRestriction] private NativeList<Lane> _lanes;

            public void Execute()
            {
                _arms = new NativeList<Arm>(8, Allocator.Temp);
                _lanes = new NativeList<Lane>(32, Allocator.Temp);
                ref var graph = ref *Graph;
                var zone = graph.Zones[ZoneIndex];
                CollectArmsAndLanes(ref graph, zone);
                FindOppositeArms();
                FindOneToOneLanes(ref graph, zone.LanesBegin);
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
                        From = GetArm(key.StartEntry, graph.LaneTangentVectors[data.PointsBegin]), To = GetArm(key.EndEntry, -graph.LaneTangentVectors[data.PointsEnd - 1]),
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

            private int GetArm(ushort entry, float3 forward)
            {
                for (int i = 0; i < _arms.Length; i++)
                {
                    if (_arms[i].Entry == entry) return i;
                }
                _arms.Add(new Arm { Entry = entry, Forward = forward, Opposite = -1 });
                return _arms.Length - 1;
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

            private void FindOneToOneLanes(ref ZoneGraphStorage graph, int lanesBegin)
            {
                for (int i = 0; i < _lanes.Length; i++)
                {
                    var lane = _lanes[i];
                    lane.GoesAcross = _arms[lane.From].Opposite == lane.To && _arms[lane.To].Opposite == lane.From;
                    lane.IsOneToOne = lane.GoesAcross;
                    var data = graph.Lanes[lanesBegin + i];
                    for (int k = 0; k < _lanes.Length && lane.IsOneToOne; k++)
                    {
                        if (k == i || _lanes[k].From != lane.From || _lanes[k].To != lane.To) continue;
                        var other = graph.Lanes[lanesBegin + k];
                        lane.IsOneToOne = !IsSamePlace(graph.LanePoints[data.PointsBegin], graph.LanePoints[other.PointsBegin])
                            && !IsSamePlace(graph.LanePoints[data.PointsEnd - 1], graph.LanePoints[other.PointsEnd - 1]);
                    }
                    _lanes[i] = lane;
                }
            }

            private static bool IsSamePlace(float3 a, float3 b) => math.distancesq(a, b) < SamePlace * SamePlace;

            private void AddEdge(ref ZoneGraphStorage graph, int lanesBegin, int index, bool isRight)
            {
                int laneIndex = lanesBegin + index;
                var data = graph.Lanes[laneIndex];
                float length = graph.LanePointProgressions[data.PointsEnd - 1];
                if (_lanes[index].IsOneToOne && IsBetweenLanes(ref graph, lanesBegin, index, isRight))
                {
                    Lines.Add(new Line { Lane = laneIndex, IsRight = isRight, From = 0f, To = length });
                    return;
                }

                int steps = math.max(1, (int)math.ceil(length / StepLength));
                float side = (data.Width * 0.5f + ProbeDistance) * (isRight ? 1f : -1f), step = length / steps;
                int point = data.PointsBegin, first = -1;
                for (int i = 0; i <= steps; i++)
                {
                    if (i < steps)
                    {
                        GetPlace(ref graph, data, (i + 0.5f) * step, ref point, out var centre, out var right, out _);
                        if (!IsCovered(ref graph, lanesBegin, index, centre + right * side))
                        {
                            if (first < 0) first = i;
                            continue;
                        }
                    }
                    if (first >= 0) Lines.Add(new Line { Lane = laneIndex, IsRight = isRight, From = first * step, To = i * step });
                    first = -1;
                }
            }

            /* Whether another lane that goes across begins or ends beside this edge. */
            private bool IsBetweenLanes(ref ZoneGraphStorage graph, int lanesBegin, int index, bool isRight)
            {
                var lane = _lanes[index];
                var data = graph.Lanes[lanesBegin + index];
                float3 start = GetEdge(ref graph, data, data.PointsBegin, isRight), end = GetEdge(ref graph, data, data.PointsEnd - 1, isRight);
                for (int i = 0; i < _lanes.Length; i++)
                {
                    var other = _lanes[i];
                    if (i == index || !other.GoesAcross || other.From != lane.From && other.From != lane.To) continue;
                    var otherData = graph.Lanes[lanesBegin + i];
                    for (int k = 0; k < 2; k++)
                    {
                        float3 otherStart = GetEdge(ref graph, otherData, otherData.PointsBegin, k == 0), otherEnd = GetEdge(ref graph, otherData, otherData.PointsEnd - 1, k == 0);
                        if (IsSamePlace(start, otherStart) || IsSamePlace(start, otherEnd) || IsSamePlace(end, otherStart) || IsSamePlace(end, otherEnd)) return true;
                    }
                }
                return false;
            }

            private static float3 GetEdge(ref ZoneGraphStorage graph, in ZoneLaneData lane, int point, bool isRight)
                => graph.LanePoints[point] + GetRight(graph.LaneUpVectors[point], graph.LaneTangentVectors[point]) * (lane.Width * (isRight ? 0.5f : -0.5f));

            private bool IsCovered(ref ZoneGraphStorage graph, int lanesBegin, int except, float3 place)
            {
                for (int i = 0; i < _lanes.Length; i++)
                {
                    if (i == except || math.any(place < _lanes[i].Min) || math.any(place > _lanes[i].Max)) continue;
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
