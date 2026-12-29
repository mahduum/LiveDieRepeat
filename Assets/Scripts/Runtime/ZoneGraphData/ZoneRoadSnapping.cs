using Data;
using Unity.Collections;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Moves road ends and junction entries that nearly meet onto each other, so that their lanes join without a gap (port of
       FZoneGraphBuilder::FindShapeConnections and the blending in AppendShapeToZoneStorage). Works on the copy of the roads that a build
       uses, the roads themselves stay as they were drawn. Unreal takes the first match it finds; here two ends must be the best match for each other,
       so the result does not depend on the order of the roads. */
    public static class ZoneRoadSnapping
    {
        /* Where an end goes depends on its best match, less than one snap distance away, and on what that one prefers, one more away.
           In snap distances, and a little more because of rounding. */
        internal const float Reach = 2.01f;

        private struct Connector
        {
            public float3 Position;
            /* Points out of the road or junction. */
            public float3 Normal;
            public float3 Up;
            public int Road;
            /* Index in ZoneRoadSet.Points, or in Entries for junctions. */
            public int Element;
            public int LanesBegin, LanesEnd;
            /* The lanes are listed from the right edge to the left edge as seen along Normal, else the other way round. */
            public bool LanesFollowNormal;
            public bool IsJunction, IsRoadStart;
        }

        public static void Snap(ref ZoneRoadSet set, in ZoneGraphBuildSettings settings)
        {
            if (!(settings.SnapDistance > 0f)) return;
            var connectors = new NativeList<Connector>(set.Roads.Length * 2, Allocator.Temp);
            CollectConnectors(set, connectors);

            var cells = new NativeParallelMultiHashMap<int3, int>(math.max(1, connectors.Length), Allocator.Temp);
            for (int i = 0; i < connectors.Length; i++) cells.Add(Cell(connectors[i].Position, settings.SnapDistance), i);

            var best = new NativeArray<int>(connectors.Length, Allocator.Temp);
            float minCos = math.cos(math.radians(settings.SnapAngle));
            for (int i = 0; i < connectors.Length; i++) best[i] = FindBest(i, connectors, cells, set.Lanes, settings.SnapDistance, minCos);

            // all from the drawn positions, so the order does not matter
            for (int i = 0; i < connectors.Length; i++)
            {
                if (best[i] >= 0 && best[best[i]] == i) Move(ref set, connectors[i], connectors[best[i]]);
            }
        }

        private static void CollectConnectors(in ZoneRoadSet set, NativeList<Connector> connectors)
        {
            for (int r = 0; r < set.Roads.Length; r++)
            {
                var road = set.Roads[r];
                if (road.Type == ZoneShapeType.Junction)
                {
                    for (int i = road.EntriesBegin; i < road.EntriesEnd; i++)
                    {
                        var entry = set.Entries[i];
                        Add(connectors, new Connector
                        {
                            Position = entry.Position, Normal = -ZoneShapeUtilities.SafeDirection(entry.Forward, float3.zero), Up = entry.Up, Road = r, Element = i,
                            LanesBegin = entry.LanesBegin, LanesEnd = entry.LanesEnd, IsJunction = true,
                        });
                    }
                    continue;
                }
                if (road.Type != ZoneShapeType.Spline || road.IsClosed || road.PointsEnd - road.PointsBegin < 2) continue;
                var points = set.Points.AsArray().GetSubArray(road.PointsBegin, road.PointsEnd - road.PointsBegin);
                for (int end = 0; end < 2; end++)
                {
                    bool isStart = end == 0;
                    int element = isStart ? road.PointsBegin : road.PointsEnd - 1;
                    float3 direction = ZoneShapeUtilities.GetEndDirection(points, isStart);
                    Add(connectors, new Connector
                    {
                        Position = set.Points[element].Position, Normal = isStart ? -direction : direction, Up = set.Points[element].Up, Road = r, Element = element,
                        LanesBegin = road.LanesBegin, LanesEnd = road.LanesEnd, LanesFollowNormal = !isStart, IsRoadStart = isStart,
                    });
                }
            }
        }

        private static void Add(NativeList<Connector> connectors, Connector connector)
        {
            if (!math.all(math.isfinite(connector.Position)) || !(math.lengthsq(connector.Normal) > 0f)) return; // broken input
            connector.Up = ZoneShapeUtilities.SafeDirection(connector.Up, math.up());
            connectors.Add(connector);
        }

        private static int FindBest(int index, in NativeList<Connector> connectors, in NativeParallelMultiHashMap<int3, int> cells, in NativeList<ZoneLaneDesc> lanes,
            float maxDistance, float minCos)
        {
            var connector = connectors[index];
            int best = -1;
            var bestRank = new int4(int.MaxValue);
            var center = Cell(connector.Position, maxDistance);
            for (int i = 0; i < 27; i++)
            {
                var cell = center + new int3(i % 3, i / 3 % 3, i / 9) - 1;
                foreach (int other in cells.GetValuesForKey(cell))
                {
                    var candidate = connectors[other];
                    if (candidate.Road == connector.Road) continue;
                    float distance = math.distance(connector.Position, candidate.Position), cos = -math.dot(connector.Normal, candidate.Normal);
                    if (!(distance < maxDistance) || !(cos > minCos) || !HaveSameLanes(connector, candidate, lanes)) continue;
                    // Rounded to 1 cm: of several ends at one place, the one straight ahead counts. Seen from both sides the rank is the same.
                    var rank = new int4((int)math.round(distance * 100f), (int)math.round((1f - cos) * 1e5f), math.min(index, other), math.max(index, other));
                    if (!IsLess(rank, bestRank)) continue;
                    bestRank = rank;
                    best = other;
                }
            }
            return best;
        }

        private static bool IsLess(int4 a, int4 b)
        {
            for (int i = 0; i < 4; i++)
            {
                if (a[i] != b[i]) return a[i] < b[i];
            }
            return false;
        }

        /* Whether the lanes continue each other. The two ends look at each other, so lanes listed along both normals run opposite ways. Lane ids do not count. */
        private static bool HaveSameLanes(in Connector a, in Connector b, in NativeList<ZoneLaneDesc> lanes)
        {
            int count = a.LanesEnd - a.LanesBegin;
            if (count != b.LanesEnd - b.LanesBegin) return false;
            bool isMirrored = a.LanesFollowNormal == b.LanesFollowNormal;
            for (int i = 0; i < count; i++)
            {
                var lane = lanes[a.LanesBegin + i];
                var other = isMirrored ? ZoneRoadSet.Mirror(lanes[b.LanesEnd - 1 - i]) : lanes[b.LanesBegin + i];
                if (math.abs(lane._width - other._width) > 0.001f || lane._direction != other._direction || lane._tags.Mask != other._tags.Mask) return false;
            }
            return true;
        }

        private static void Move(ref ZoneRoadSet set, in Connector connector, in Connector partner)
        {
            // Two roads or two junctions meet in the middle. A junction comes to the road, the road stays.
            float blend = connector.IsJunction == partner.IsJunction ? 0.5f : connector.IsJunction ? 1f : 0f;
            if (blend == 0f) return;
            // written so that both ends get exactly the same numbers
            float3 position = blend == 1f ? partner.Position : (connector.Position + partner.Position) * 0.5f;
            float3 normal = blend == 1f ? -partner.Normal : ZoneShapeUtilities.SafeDirection(connector.Normal - partner.Normal, connector.Normal);
            float3 up = blend == 1f ? partner.Up : ZoneShapeUtilities.SafeDirection(connector.Up + partner.Up, connector.Up);

            if (connector.IsJunction)
            {
                var entry = set.Entries[connector.Element];
                entry.Position = position;
                entry.Forward = -normal;
                entry.Up = up;
                set.Entries[connector.Element] = entry;
                return;
            }

            var point = set.Points[connector.Element];
            var road = set.Roads[connector.Road];
            point.Position = position;
            point.Up = up;
            if (connector.IsRoadStart)
            {
                road.StartDirection = -normal;
                if (HasHandle(point.HandleOut)) point.HandleOut = -normal * math.length(point.HandleOut);
            }
            else
            {
                road.EndDirection = normal;
                if (HasHandle(point.HandleIn)) point.HandleIn = -normal * math.length(point.HandleIn);
            }
            set.Points[connector.Element] = point;
            set.Roads[connector.Road] = road;
        }

        private static bool HasHandle(float3 handle) => math.lengthsq(handle) > ZoneShapeUtilities.SamePlaceSq;

        private static int3 Cell(float3 position, float size) => (int3)math.floor(position / size);
    }
}
