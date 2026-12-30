using System.Collections.Generic;
using System.Linq;
using Data;
using NUnit.Framework;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using ZoneGraphTestSupport;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTests
{
    /* Queries and path search over the whole graph, compared with slow and simple versions. */
    [TestFixture(128f)]
    [TestFixture(15f)]
    public class QueryTests
    {
        private readonly float _regionSize;
        public QueryTests(float regionSize) => _regionSize = regionSize;

        private const uint Car = 1, Walk = 2;
        private static readonly ZoneLaneDesc[] Street =
        {
            Lane(2f, ZoneLaneDirection.Forward, 1, Walk), Lane(3f, ZoneLaneDirection.Forward, 2, Car), Lane(3f, ZoneLaneDirection.Forward, 3, Car),
            Lane(3f, ZoneLaneDirection.Backward, 4, Car), Lane(2f, ZoneLaneDirection.Backward, 5, Walk),
        };
        private static readonly ZoneLaneDesc[] OneWay = { Lane(3f, ZoneLaneDirection.Forward, 1, Car) };
        private static readonly ZoneLaneDesc[] TwoLanes = { Lane(3f, ZoneLaneDirection.Forward, 1, Car), Lane(3f, ZoneLaneDirection.Forward, 2, Car) };
        private static readonly ZoneGraphTagFilter Cars = new ZoneGraphTagFilter { AnyTags = new ZoneGraphTagMask(Car) };

        private static ZoneLaneDesc Lane(float width, ZoneLaneDirection direction, ushort id, uint tags)
        {
            var lane = ZoneGraphTestBuilder.Lane(width, direction, tags);
            lane._id = id;
            return lane;
        }

        private AgentWorld _game;
        private EntityManager Entities => _game.Entities;

        [SetUp]
        public void SetUp()
        {
            AgentWorld.RegionSize = _regionSize;
            _game = new AgentWorld();
        }

        [TearDown]
        public void TearDown()
        {
            _game.Dispose();
            AgentWorld.RegionSize = ZoneGraphBuildSettings.DefaultRegionSize;
        }

        private void BuildCity(int size)
        {
            ZoneGraphCityGenerator.AddPlayerCity(_game, size, Street);
            _game.Build();
        }

        private static List<ZoneGraphLaneHandle> AllLanes(ZoneGraph graph)
        {
            var result = new List<ZoneGraphLaneHandle>();
            for (int r = 0; r < graph.Regions.Length; r++)
            {
                if (!graph.Regions[r].Storage.IsCreated) continue;
                for (int i = 0; i < graph.Regions[r].Storage.Value.Lanes.Length; i++) result.Add(new ZoneGraphLaneHandle(i, new ZoneGraphDataHandle((uint)r, graph.Regions[r].Generation)));
            }
            return result.OrderBy(graph.GetKey).ToList();
        }

        private ZoneLaneStates.ReadOnly States()
        {
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneLaneStates>().WithOptions(EntityQueryOptions.IncludeSystems).Build(Entities);
            return query.GetSingleton<ZoneLaneStates>().AsReadOnly();
        }

        private static float Length(ZoneGraph graph, ZoneGraphLaneHandle lane)
        {
            ZoneGraphQuery.GetLaneLength(ref graph.GetStorage(lane), (uint)lane.Index, out float length);
            return length;
        }

        private static ZoneGraphLaneLocation At(ZoneGraph graph, ZoneGraphLaneHandle lane, float distance) => ZoneGraphQuery.GetLocation(ref graph.GetStorage(lane), lane.Index, distance);

        [Test]
        public void Advance_InSteps_EqualsTheWholeWay()
        {
            BuildCity(3);
            var graph = _game.Regions;
            var random = new Random(4);
            foreach (var lane in AllLanes(graph))
            {
                float length = Length(graph, lane), distance = 0f;
                var location = At(graph, lane, 0f);
                Assert.Less(math.distance(location.Position, graph.GetStorage(lane).LanePoints[graph.GetStorage(lane).Lanes[lane.Index].PointsBegin]), 1e-4f);
                while (distance < length + 5f)
                {
                    float step = random.NextFloat(-0.5f, 4f);
                    location = ZoneGraphQuery.Advance(ref graph.GetStorage(lane), location, step);
                    distance += math.max(0f, step);
                    var expected = At(graph, lane, distance);
                    Assert.Less(math.distance(expected.Position, location.Position), 0.002f);
                    Assert.AreEqual(math.min(distance, length), location.DistanceAlongLane, 0.002f);
                    Assert.AreEqual(lane, location.LaneHandle);
                }
            }
        }

        [Test]
        public void OverlapQueries_AreTheSameAsLookingAtEveryLane()
        {
            BuildCity(4);
            var graph = _game.Regions;
            var random = new Random(9);
            var all = AllLanes(graph);
            var lanes = new NativeList<ZoneGraphLaneHandle>(Allocator.Temp);
            var sections = new NativeList<ZoneGraphQuery.LaneSection>(Allocator.Temp);
            var filters = new[] { default, Cars, new ZoneGraphTagFilter { NotTags = new ZoneGraphTagMask(Car) } };
            int hits = 0, covered = 0;
            for (int i = 0; i < 150; i++)
            {
                var filter = filters[i % 3];
                var center = random.NextFloat3(new float3(-10, -1, -10), new float3(190, 1, 190));
                var box = new AABB { Center = center, Extents = random.NextFloat3(new float3(0.1f, 1f, 0.1f), new float3(12, 2, 12)) };
                float radius = random.NextFloat(0.5f, 8f);
                var expected = new List<LaneKey>();
                var expectedSections = new List<(LaneKey, float, float)>();
                foreach (var lane in all)
                {
                    ref var storage = ref graph.GetStorage(lane);
                    var data = storage.Lanes[lane.Index];
                    if (!filter.Pass(data.Tags)) continue;
                    float length = Length(graph, lane), nearest = float.MaxValue, at = 0f;
                    bool touches = false;
                    for (float distance = 0f; distance <= length + 0.02f; distance += 0.02f)
                    {
                        var position = At(graph, lane, distance).Position;
                        touches |= box.Contains(position);
                        if (math.distance(center, position) >= nearest) continue;
                        nearest = math.distance(center, position);
                        at = math.min(distance, length);
                    }
                    if (touches) expected.Add(storage.LaneKeys[lane.Index]);
                    if (nearest < radius - data.Width * 0.5f) expectedSections.Add((storage.LaneKeys[lane.Index], math.max(0f, at - radius), math.min(length, at + radius)));
                }
                ZoneGraphQuery.FindOverlappingLanes(graph, box, filter, lanes);
                var found = lanes.AsArray().ToArray().Select(graph.GetKey).ToList();
                CollectionAssert.IsSubsetOf(expected, found);
                foreach (var extra in found.Except(expected)) // only touched between two samples
                {
                    var bigger = new AABB { Center = box.Center, Extents = box.Extents + 0.02f };
                    var lane = all.First(handle => graph.GetKey(handle).Equals(extra));
                    Assert.IsTrue(Enumerable.Range(0, (int)(Length(graph, lane) / 0.01f) + 2).Any(k => bigger.Contains(At(graph, lane, k * 0.01f).Position)));
                }
                CollectionAssert.IsOrdered(found.Select(key => key.Road));
                hits += found.Count;

                ZoneGraphQuery.FindLaneOverlaps(graph, center, radius, filter, sections);
                var foundSections = sections.AsArray().ToArray().ToDictionary(section => graph.GetKey(section.Lane));
                Assert.That(foundSections.Count, Is.EqualTo(expectedSections.Count).Within(1));
                foreach (var (key, start, end) in expectedSections)
                {
                    Assert.IsTrue(foundSections.TryGetValue(key, out var section));
                    Assert.AreEqual(start, section.Start, 0.1f);
                    Assert.AreEqual(end, section.End, 0.1f);
                    covered++;
                }
            }
            Assert.That(hits, Is.GreaterThan(200));
            Assert.That(covered, Is.GreaterThan(50));
        }

        /* Dijkstra with lists: the length of the shortest way, or infinity. */
        private static float FindLength(ZoneGraph graph, ZoneGraphLaneLocation start, ZoneGraphLaneLocation goal, ZoneGraphPathfinder.Options options)
        {
            var open = new Dictionary<(ZoneGraphLaneHandle lane, bool isFirst), (float cost, float entry)> { [(start.LaneHandle, true)] = (0f, start.DistanceAlongLane) };
            var done = new HashSet<(ZoneGraphLaneHandle, bool)>();
            float best = float.PositiveInfinity;
            var links = new NativeList<ZoneGraphLinkedLane>(Allocator.Temp);
            void Reach((ZoneGraphLaneHandle, bool) node, float cost, float entry)
            {
                if (!done.Contains(node) && (!open.TryGetValue(node, out var known) || known.cost > cost)) open[node] = (cost, entry);
            }
            while (open.Count > 0)
            {
                var (node, (cost, entry)) = open.OrderBy(pair => pair.Value.cost).First();
                if (cost >= best) break;
                open.Remove(node);
                done.Add(node);
                var lane = node.lane;
                float length = Length(graph, lane);
                if (lane == goal.LaneHandle && entry <= goal.DistanceAlongLane) best = math.min(best, cost + goal.DistanceAlongLane - entry);
                bool isDeadEnd = true;
                float3 end = At(graph, lane, length).Position;
                ZoneGraphQuery.GetLinkedLanes(graph, lane, ZoneLaneLinkType.All, ZoneLaneLinkFlags.All, ZoneLaneLinkFlags.None, links);
                foreach (var link in links)
                {
                    if (link.Type != ZoneLaneLinkType.Outgoing || !options.States.MayEnter(graph, link.DestinationLaneHandle, options.LaneFilter)) continue;
                    isDeadEnd = false;
                    Reach((link.DestinationLaneHandle, false), cost + length - entry + math.distance(end, At(graph, link.DestinationLaneHandle, 0f).Position), 0f);
                }
                foreach (var link in links)
                {
                    if (link.Type != ZoneLaneLinkType.Adjacent || !link.HasFlags(ZoneLaneLinkFlags.Left | ZoneLaneLinkFlags.Right)
                        || !options.States.MayEnter(graph, link.DestinationLaneHandle, options.LaneFilter)) continue;
                    var other = link.DestinationLaneHandle;
                    if (link.HasFlags(ZoneLaneLinkFlags.OppositeDirection))
                    {
                        if (isDeadEnd) Reach((other, false), cost + length - entry + math.distance(end, At(graph, other, 0f).Position), 0f);
                        continue;
                    }
                    if (!ZoneShapeUtilities.AreLaneTagsCompatible(graph.GetStorage(lane).LaneOwnTags[lane.Index], graph.GetStorage(other).LaneOwnTags[other.Index], ZoneGraphTagMask.All)) continue;
                    float otherEntry = entry / length * Length(graph, other);
                    Reach((other, node.isFirst), cost + math.max(options.LaneChangeCost, math.distance(At(graph, lane, entry).Position, At(graph, other, otherEntry).Position)), otherEntry);
                }
            }
            return best;
        }

        /* Follows the path and adds up its steps. */
        private static void AssertIsWay(ZoneGraph graph, ZoneGraphLaneLocation start, ZoneGraphLaneLocation goal, NativeList<ZonePathLane> path)
        {
            Assert.AreEqual(start.LaneHandle, path[0].Lane);
            Assert.AreEqual(ZoneLaneLinkType.None, path[0].Link);
            Assert.AreEqual(goal.LaneHandle, path[^1].Lane);
            Assert.That(path[^1].EntryDistance, Is.LessThanOrEqualTo(goal.DistanceAlongLane));
            for (int i = 1; i < path.Length; i++) Assert.IsTrue(ZoneGraphQuery.HasLink(graph, path[i - 1].Lane, path[i].Lane, path[i].Link));
        }

        [Test]
        public void Path_IsTheShortestWay([Values(1u, 2u, 3u, 4u)] uint seed)
        {
            BuildCity(4);
            var random = new Random(seed);
            foreach (var lane in AllLanes(_game.Regions))
            {
                if (random.NextInt(6) == 0) ZoneGraphRoads.SetLaneClosed(Entities, _game.Regions.GetKey(lane), true);
            }
            var graph = _game.Regions;
            var lanes = AllLanes(graph);
            var options = new ZoneGraphPathfinder.Options { States = States(), LaneChangeCost = seed == 1 ? 0.5f : 6f, LaneFilter = seed == 2 ? Cars : default };
            var path = new NativeList<ZonePathLane>(Allocator.Temp);
            int ways = 0, none = 0;
            for (int i = 0; i < 50; i++)
            {
                var from = lanes[random.NextInt(lanes.Count)];
                var to = random.NextInt(8) == 0 ? from : lanes[random.NextInt(lanes.Count)];
                var start = At(graph, from, random.NextFloat() * Length(graph, from));
                var goal = At(graph, to, random.NextFloat() * Length(graph, to));
                float expected = FindLength(graph, start, goal, options);
                bool isFound = ZoneGraphPathfinder.FindPath(graph, start, goal, options, path, out float length);
                Assert.AreEqual(!float.IsInfinity(expected), isFound);
                if (!isFound)
                {
                    none++;
                    continue;
                }
                ways++;
                Assert.AreEqual(expected, length, 0.01f + expected * 1e-5f);
                AssertIsWay(graph, start, goal, path);
                for (int k = 1; k < path.Length; k++) Assert.IsTrue(options.States.MayEnter(graph, path[k].Lane, options.LaneFilter));
            }
            Assert.That(ways, Is.GreaterThan(10));
            Assert.That(none, Is.GreaterThan(0));
        }

        [Test]
        public void Path_DoesNotDependOnRegions()
        {
            BuildCity(5);
            using var other = new AgentWorld();
            using (var query = new EntityQueryBuilder(Allocator.Temp).WithAllRW<ZoneGraphBuildSettings>().Build(other.Entities)) query.GetSingletonRW<ZoneGraphBuildSettings>().ValueRW.RegionSize = 40f;
            ZoneGraphCityGenerator.AddPlayerCity(other, 5, Street);
            other.Build();
            var lanes = AllLanes(_game.Regions);
            var otherLanes = AllLanes(other.Regions);
            var random = new Random(5);
            var options = new ZoneGraphPathfinder.Options { LaneChangeCost = 3f };
            for (int i = 0; i < 40; i++)
            {
                int from = random.NextInt(lanes.Count), to = random.NextInt(lanes.Count);
                string Describe(ZoneGraph graph, List<ZoneGraphLaneHandle> list)
                {
                    var path = new NativeList<ZonePathLane>(Allocator.Temp);
                    ZoneGraphPathfinder.FindPath(graph, At(graph, list[from], 1f), At(graph, list[to], 2f), options, path, out float length);
                    return length + ": " + string.Join(", ", path.AsArray().ToArray().Select(step => $"{graph.GetKey(step.Lane)} {step.Link} {step.EntryDistance}"));
                }
                Assert.AreEqual(Describe(_game.Regions, lanes), Describe(other.Regions, otherLanes));
            }
        }

        [Test]
        public void Path_ToAPlaceBehind_LeadsRoundTheRing()
        {
            _game.AddRoad(1, OneWay, true, 0, new float3(0, 0, 0), new float3(0, 0, 20), new float3(20, 0, 20), new float3(20, 0, 0), new float3(0, 0, 0));
            _game.AddRoad(2, OneWay, new float3(100, 0, 0), new float3(100, 0, 50));
            _game.Build();
            var graph = _game.Regions;
            var lanes = AllLanes(graph);
            var path = new NativeList<ZonePathLane>(Allocator.Temp);
            Assert.IsTrue(ZoneGraphPathfinder.FindPath(graph, At(graph, lanes[0], 30f), At(graph, lanes[0], 10f), default, path, out float length));
            Assert.AreEqual(2, path.Length);
            Assert.AreEqual(Length(graph, lanes[0]) - 20f, length, 0.01f);
            Assert.IsTrue(ZoneGraphPathfinder.FindPath(graph, At(graph, lanes[0], 10f), At(graph, lanes[0], 30f), default, path, out length));
            Assert.AreEqual(20f, length, 0.01f);
            Assert.IsFalse(ZoneGraphPathfinder.FindPath(graph, At(graph, lanes[1], 30f), At(graph, lanes[1], 10f), default, path, out _));
            Assert.IsFalse(ZoneGraphPathfinder.FindPath(graph, At(graph, lanes[1], 30f), At(graph, lanes[0], 10f), default, path, out _));
        }

        /* Only one of the two lanes goes on. A change that costs less than the lanes lie apart must not confuse the search. */
        [Test]
        public void Path_ChangesLanes([Values(0f, 0.1f, 20f)] float changeCost)
        {
            _game.AddRoad(1, TwoLanes, new float3(0, 0, 0), new float3(0, 0, 40));
            _game.AddRoad(2, OneWay, new float3(-1.5f, 0, 40), new float3(-1.5f, 0, 80));
            _game.AddRoad(3, OneWay, new float3(1.5f, 0, 40), new float3(1.5f, 0, 60));
            _game.Build();
            var graph = _game.Regions;
            var lanes = AllLanes(graph);
            var target = lanes.First(lane => graph.GetKey(lane).Road == 2);
            var path = new NativeList<ZonePathLane>(Allocator.Temp);
            var kinds = new List<ZoneLaneLinkType[]>();
            foreach (var lane in lanes.Where(lane => graph.GetKey(lane).Road == 1))
            {
                Assert.IsTrue(ZoneGraphPathfinder.FindPath(graph, At(graph, lane, 10f), At(graph, target, 5f), new ZoneGraphPathfinder.Options { LaneChangeCost = changeCost }, path, out float length));
                kinds.Add(path.AsArray().ToArray().Select(step => step.Link).ToArray());
                Assert.AreEqual(35f + (path.Length == 3 ? math.max(3f, changeCost) : 0f), length, 0.01f);
            }
            kinds.Sort((a, b) => a.Length.CompareTo(b.Length));
            CollectionAssert.AreEqual(new[] { ZoneLaneLinkType.None, ZoneLaneLinkType.Outgoing }, kinds[0]);
            CollectionAssert.AreEqual(new[] { ZoneLaneLinkType.None, ZoneLaneLinkType.Adjacent, ZoneLaneLinkType.Outgoing }, kinds[1]);
        }

        /* ---- extra tags and stops ---- */

        private const uint Flood = 1u << 9;
        private static readonly ZoneGraphTagFilter Dry = new ZoneGraphTagFilter { NotTags = new ZoneGraphTagMask(Flood) };

        [Test]
        public void ExtraTags_KeepAgentsOut_UntilTheyAreRemoved()
        {
            var first = _game.AddRoad(1, OneWay, new float3(0, 0, 0), new float3(0, 0, 30));
            _game.AddRoad(2, OneWay, new float3(0, 0, 30), new float3(0, 0, 90));
            _game.Build();

            var key = AllLanes(_game.Regions).Select(_game.Regions.GetKey).First(lane => lane.Road == 2);
            ZoneGraphRoads.SetLaneTags(Entities, key, new ZoneGraphTagMask(Flood));
            Assert.AreEqual(Flood, ZoneGraphRoads.GetLaneTags(Entities, key).Mask);
            var careful = _game.AddAgent(new float3(0, 0, 1), Dry);
            var careless = _game.AddAgent(new float3(0, 0, 1));
            _game.Run(60);
            Assert.AreEqual(30f, _game.Position(careful).z, 0.01f);
            Assert.AreEqual(2, _game.Key(careless).Road);
            _game.AddRoad(3, OneWay, new float3(50, 0, 0), new float3(50, 0, 30)); // another graph
            _game.SetPoints(first, new float3(0, 0, -5), new float3(0, 0, 30));
            _game.Build();
            _game.Run(20);
            Assert.AreEqual(30f, _game.Position(careful).z, 0.01f, "forgotten by a rebuild");
            ZoneGraphRoads.SetLaneTags(Entities, key, default);
            _game.Run(20);
            Assert.AreEqual(2, _game.Key(careful).Road);
        }

        [Test]
        public void ExtraTags_CountForTheFirstLaneAndForLanesAlreadyChosen()
        {
            _game.AddRoad(1, OneWay, new float3(0, 0, 0), new float3(0, 0, 30));
            _game.AddRoad(2, OneWay, new float3(0, 0, 30), new float3(0, 0, 90));
            _game.AddRoad(3, OneWay, new float3(4, 0, 0), new float3(4, 0, 30));
            _game.Build();
            var keys = AllLanes(_game.Regions).Select(_game.Regions.GetKey).ToArray();
            ZoneGraphRoads.SetLaneTags(Entities, keys[2], new ZoneGraphTagMask(Flood));
            var agent = _game.AddAgent(new float3(3.9f, 0, 1), Dry);
            _game.Run(2);
            Assert.AreEqual(1, _game.Key(agent).Road, "on a lane it may not use");
            ZoneGraphRoads.SetLaneTags(Entities, keys[1], new ZoneGraphTagMask(Flood)); // the agent is on its way there
            _game.Run(80);
            Assert.AreEqual(1, _game.Key(agent).Road);
        }

        /* Stops and tags follow the lane as closing does, and only closing keeps roads from being merged when the lights differ. */
        [Test]
        public void StatesFollowSplitAndMerge_AndAreForgottenWithTheRoad()
        {
            var profile = _game.Profiles.GetProfile(TwoLanes);
            Entity Line(float from, float to)
            {
                using var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(new float3(0, 0, from), new float3(0, 0, to)), Allocator.Temp);
                return ZoneGraphRoads.Create(Entities, profile, points);
            }
            LaneKey Key(Entity entity) => new LaneKey { Road = Entities.GetComponentData<ZoneRoad>(entity).Id, StartEntry = 0, EndEntry = 1, Ordinal = 2 };
            var road = Line(0, 80);
            ZoneGraphRoads.SetLaneStopped(Entities, Key(road), true);
            ZoneGraphRoads.SetLaneTags(Entities, Key(road), new ZoneGraphTagMask(Flood));
            Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref road, 0, 0.5f, 0f, out var second));
            foreach (var part in new[] { road, second })
            {
                Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(part)));
                Assert.AreEqual(Flood, ZoneGraphRoads.GetLaneTags(Entities, Key(part)).Mask);
            }
            var gone = Key(second);
            ZoneGraphRoads.SetLaneTags(Entities, gone, default);
            Assert.IsFalse(ZoneGraphRoads.Merge(Entities, ref road, second), "different tags");
            ZoneGraphRoads.SetLaneTags(Entities, gone, new ZoneGraphTagMask(Flood));
            ZoneGraphRoads.SetLaneStopped(Entities, gone, false);
            Assert.IsTrue(ZoneGraphRoads.Merge(Entities, ref road, second), "a light must not keep roads from being merged");
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(road)));
            Assert.AreEqual(0, ZoneGraphRoads.GetLaneTags(Entities, gone).Mask);
            var key = Key(road);
            ZoneGraphRoads.Destroy(Entities, road);
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, key));
            Assert.AreEqual(0, ZoneGraphRoads.GetLaneTags(Entities, key).Mask);
        }
    }
}
