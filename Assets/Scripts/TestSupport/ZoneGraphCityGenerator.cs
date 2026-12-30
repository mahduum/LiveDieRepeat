using System.Collections.Generic;
using Data;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace ZoneGraphTestSupport
{
    /* Deterministic grid city for load tests: streets with two car and two pedestrian lanes between junctions, and a
       junction with every car turn (straight, left, right) at each crossing. Pedestrians turn right at every corner, or cross
       straight ahead or left where there is no street on their right. */
    public static class ZoneGraphCityGenerator
    {
        public const uint Car = 1u, Pedestrian = 2u;
        public const float LaneWidth = 3.5f;

        private static readonly ZoneLaneDesc[] Street =
        {
            ZoneGraphTestBuilder.Lane(2f, ZoneLaneDirection.Forward, Pedestrian),
            ZoneGraphTestBuilder.Lane(LaneWidth, ZoneLaneDirection.Forward, Car),
            ZoneGraphTestBuilder.Lane(LaneWidth, ZoneLaneDirection.Backward, Car),
            ZoneGraphTestBuilder.Lane(2f, ZoneLaneDirection.Backward, Pedestrian),
        };
        private static readonly ZoneLaneDesc[] Turn = { ZoneGraphTestBuilder.Lane(LaneWidth, ZoneLaneDirection.Forward, Car) };
        private static readonly ZoneLaneDesc[] PedestrianTurn = { ZoneGraphTestBuilder.Lane(2f, ZoneLaneDirection.Forward, Pedestrian) };
        private const float PedestrianOffset = LaneWidth + 1f; // centre of the outer lane

        /* Number of lanes AddCity creates for a city of `size` x `size` junctions. */
        public static int CountLanes(int size)
        {
            int streets = 2 * size * (size - 1);
            int lanes = streets * Street.Length;
            for (int x = 0; x < size; x++)
            {
                for (int z = 0; z < size; z++)
                {
                    int arms = (x > 0 ? 1 : 0) + (x < size - 1 ? 1 : 0) + (z > 0 ? 1 : 0) + (z < size - 1 ? 1 : 0);
                    lanes += arms * (arms - 1) + arms; // car turns + one path per arriving pedestrian lane
                }
            }
            return lanes;
        }

        /* Smallest city with at least `lanes` lanes. */
        public static int SizeForLanes(int lanes)
        {
            int size = 2;
            while (CountLanes(size) < lanes) size++;
            return size;
        }

        /* The same kind of grid made by a player: streets as entities, with generated junctions. Returns the streets. */
        public static List<Entity> AddPlayerCity(AgentWorld game, int size, ZoneLaneDesc[] lanes = null)
        {
            var entities = game.Entities;
            const float block = 60f, setback = 10f;
            var street = game.Profiles.GetProfile(lanes ?? new[]
            {
                ZoneGraphTestBuilder.Lane(3.5f, ZoneLaneDirection.Forward, Car),
                ZoneGraphTestBuilder.Lane(3.5f, ZoneLaneDirection.Backward, Car),
            });
            var roads = new List<Entity>();
            var ends = new Dictionary<int2, List<ZoneRoadEnd>>();
            void AddEnd(int2 junction, ZoneRoadEnd end)
            {
                if (!ends.TryGetValue(junction, out var list)) ends.Add(junction, list = new List<ZoneRoadEnd>());
                list.Add(end);
            }
            for (int x = 0; x < size; x++)
            {
                for (int z = 0; z < size; z++)
                {
                    foreach (var step in new[] { new int2(1, 0), new int2(0, 1) })
                    {
                        var to = new int2(x, z) + step;
                        if (math.any(to >= size)) continue;
                        float3 start = new float3(x, 0, z) * block, direction = new float3(step.x, 0, step.y);
                        using var points = new NativeArray<ZoneRoadPoint>(
                            ZoneGraphTestBuilder.Polyline(start + direction * setback, start + direction * (block - setback)), Allocator.Temp);
                        var road = ZoneGraphRoads.Create(entities, street, points);
                        roads.Add(road);
                        AddEnd(new int2(x, z), new ZoneRoadEnd { Road = road, AtStart = true });
                        AddEnd(to, new ZoneRoadEnd { Road = road });
                    }
                }
            }
            foreach (var list in ends.Values)
            {
                using var array = new NativeArray<ZoneRoadEnd>(list.ToArray(), Allocator.Temp);
                ZoneGraphRoads.CreateJunction(entities, array);
            }
            return roads;
        }

        public static void AddCity(ZoneGraphTestBuilder builder, int size, float blockLength = 60f, float junctionHalfSize = 10f)
        {
            var directions = new[] { new float3(1, 0, 0), new float3(0, 0, 1), new float3(-1, 0, 0), new float3(0, 0, -1) };
            for (int x = 0; x < size; x++)
            {
                for (int z = 0; z < size; z++)
                {
                    var centre = new float3(x, 0, z) * blockLength;
                    for (int d = 0; d < 2; d++)
                    {
                        if ((d == 0 ? x : z) == size - 1) continue;
                        builder.AddRoad(Street, centre + directions[d] * junctionHalfSize,
                            centre + directions[d] * (blockLength - junctionHalfSize));
                    }

                    var arms = new List<float3>();
                    if (x < size - 1) arms.Add(directions[0]);
                    if (z < size - 1) arms.Add(directions[1]);
                    if (x > 0) arms.Add(directions[2]);
                    if (z > 0) arms.Add(directions[3]);

                    var paths = new List<ZoneRoadPoint[]>();
                    foreach (var from in arms)
                    {
                        foreach (var to in arms)
                        {
                            if (math.all(from == to)) continue;
                            // drive on the right: enter along -from, leave along +to
                            paths.Add(JunctionPath(centre, from, to, junctionHalfSize, LaneWidth * 0.5f));
                        }
                    }
                    if (paths.Count > 0) builder.AddJunction(Turn, paths);

                    var walks = new List<ZoneRoadPoint[]>();
                    foreach (var from in arms)
                    {
                        float3 right = math.cross(math.up(), -from);
                        foreach (var to in new[] { right, -from, -right })
                        {
                            if (!arms.Exists(arm => math.distance(arm, to) < 0.01f)) continue;
                            walks.Add(JunctionPath(centre, from, to, junctionHalfSize, PedestrianOffset));
                            break;
                        }
                    }
                    if (walks.Count > 0) builder.AddJunction(PedestrianTurn, walks);
                }
            }
        }

        private static ZoneRoadPoint[] JunctionPath(float3 centre, float3 from, float3 to, float halfSize, float offset) => Bezier(
            centre + from * halfSize + math.cross(math.up(), -from) * offset, -from,
            centre + to * halfSize + math.cross(math.up(), to) * offset, to);

        private static ZoneRoadPoint[] Bezier(float3 start, float3 startDirection, float3 end, float3 endDirection)
        {
            float handle = math.distance(start, end) * 0.39f;
            return new[]
            {
                new ZoneRoadPoint { Position = start, HandleOut = startDirection * handle, Up = math.up() },
                new ZoneRoadPoint { Position = end, HandleIn = -endDirection * handle, Up = math.up(), Id = 1 },
            };
        }
    }
}
