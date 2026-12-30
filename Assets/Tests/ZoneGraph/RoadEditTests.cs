using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Data;
using NUnit.Framework;
using Runtime;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using ZoneGraphTestSupport;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTests
{
    /* What the player does to roads: ZoneGraphRoads, snapping, generated junctions, closed lanes, saving. */
    [TestFixture(128f)]
    [TestFixture(15f)]
    public class RoadEditTests
    {
        private readonly float _regionSize;
        public RoadEditTests(float regionSize) => _regionSize = regionSize;

        private static readonly ZoneLaneDesc[] Street =
        {
            Lane(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Forward, 2), Lane(ZoneLaneDirection.Backward, 3), Lane(ZoneLaneDirection.Backward, 4),
        };
        private static readonly ZoneLaneDesc[] TwoWay = { Lane(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Backward, 2) };
        private static readonly ZoneLaneDesc[] OneWay = { Lane(ZoneLaneDirection.Forward, 1) };

        private static ZoneLaneDesc Lane(ZoneLaneDirection direction, ushort id)
        {
            var lane = ZoneGraphTestBuilder.Lane(3f, direction, 1);
            lane._id = id;
            return lane;
        }

        private AgentWorld _game;
        private int _geometriesBefore, _blobsBefore;
        private EntityManager Entities => _game.Entities;
        private ref ZoneGraphStorage Graph => ref _game.Graph.Value;

        [SetUp]
        public void SetUp()
        {
            _geometriesBefore = RoadGeometry.LiveCount;
            _blobsBefore = ZoneGraph.LiveBlobCount;
            AgentWorld.RegionSize = _regionSize;
            _game = new AgentWorld();
        }

        [TearDown]
        public void TearDown()
        {
            _game.Dispose();
            AgentWorld.RegionSize = ZoneGraphBuildSettings.DefaultRegionSize;
            Assert.AreEqual(_blobsBefore, ZoneGraph.LiveBlobCount, "graph blobs leaked or freed twice");
            Assert.AreEqual(_geometriesBefore, RoadGeometry.LiveCount, "lane geometry leaked");
        }

        private static ZoneRoadPoint Point(float3 position, float3 handle = default) =>
            new ZoneRoadPoint { Position = position, HandleIn = -handle, HandleOut = handle, Up = math.up() };

        private Entity Add(ZoneLaneDesc[] lanes, params ZoneRoadPoint[] points) => Add(lanes, false, points);

        private Entity Add(ZoneLaneDesc[] lanes, bool isClosed, params ZoneRoadPoint[] points)
        {
            using var native = new NativeArray<ZoneRoadPoint>(points, Allocator.Temp);
            return ZoneGraphRoads.Create(Entities, _game.Profiles.GetProfile(lanes), native, isClosed);
        }

        private Entity AddLine(ZoneLaneDesc[] lanes, float3 from, float3 to) => Add(lanes, Point(from), Point(to));

        private Entity Join(params (Entity road, bool atStart)[] ends)
        {
            using var native = new NativeArray<ZoneRoadEnd>(ends.Select(end => new ZoneRoadEnd { Road = end.road, AtStart = end.atStart }).ToArray(), Allocator.Temp);
            return ZoneGraphRoads.CreateJunction(Entities, native);
        }

        private ulong Id(Entity road) => Entities.GetComponentData<ZoneRoad>(road).Id;

        private int CountLinks(ulong from, ulong to)
        {
            int count = 0;
            for (int i = 0; i < Graph.Lanes.Length; i++)
            {
                if (Graph.LaneKeys[i].Road != from) continue;
                for (int k = Graph.Lanes[i].LinksBegin; k < Graph.Lanes[i].LinksEnd; k++)
                {
                    var link = Graph.LaneLinks[k];
                    if (link.Type != ZoneLaneLinkType.Outgoing || Graph.LaneKeys[link.DestinationLaneIndex].Road != to) continue;
                    float3 end = Graph.LanePoints[Graph.Lanes[i].PointsEnd - 1], start = Graph.LanePoints[Graph.Lanes[link.DestinationLaneIndex].PointsBegin];
                    Assert.That(math.distance(end, start), Is.LessThan(0.001f), "linked lanes with a gap");
                    count++;
                }
            }
            return count;
        }

        /* Largest distance of any lane point from the lanes of another graph. */
        private static float Deviation(ref ZoneGraphStorage points, ref ZoneGraphStorage lanes)
        {
            float worst = 0f;
            for (int i = 0; i < points.LanePoints.Length; i++)
            {
                var search = new ZoneGraphQuery.LaneSearch { Bounds = new AABB { Center = points.LanePoints[i], Extents = 10f } };
                worst = math.max(worst, ZoneGraphQuery.FindNearestLane(ref lanes, search, out _, out float distanceSq) ? math.sqrt(distanceSq) : 10f);
            }
            return worst;
        }

        private BlobAssetReference<ZoneGraphStorage> CopyOfGraph()
        {
            // the published blob is freed by the next build
            using var set = CollectRoads();
            return Build(set);
        }

        private static BlobAssetReference<ZoneGraphStorage> Build(ZoneRoadSet set)
        {
            set.Prepare(ZoneGraphBuildSettings.Default);
            return ZoneGraphBuilder.Build(set, ZoneGraphBuildSettings.Default, new ZoneGraphDataHandle(0, 1));
        }

        private ZoneRoadSet CollectRoads()
        {
            var set = new ZoneRoadSet(Allocator.TempJob);
            using var query = Entities.CreateEntityQuery(typeof(ZoneRoad));
            using var roads = query.ToEntityArray(Allocator.Temp);
            foreach (var road in roads)
            {
                var data = Entities.GetComponentData<ZoneRoad>(road);
                if (data.Type == ZoneShapeType.Junction) set.AddJunction(data.Id, data.Tags, Entities.GetBuffer<ZoneJunctionEntry>(road, true).AsNativeArray());
                else set.Add(data.Id, data.Type, data.IsClosed, data.Tags, Entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), ref data.Profile.Value);
            }
            return set;
        }

        /* Runs frame by frame; the agent must move forward along its way without jumps. */
        private void RunWithoutJumps(Entity agent, int frames, Action<int> eachFrame = null)
        {
            var before = _game.Position(agent);
            for (int i = 0; i < frames; i++)
            {
                eachFrame?.Invoke(i);
                _game.Run(1);
                var now = _game.Position(agent);
                Assert.That(math.distance(before, now), Is.LessThan(AgentWorld.Speed * AgentWorld.DeltaTime * 2.01f), $"jump in frame {i}");
                before = now;
            }
        }

        [Test]
        public void Split_KeepsShapeAgentsAndClosedLanes()
        {
            var road = Add(Street, Point(new float3(0, 0, 0), new float3(0, 0, 20)), Point(new float3(30, 3, 60), new float3(20, 0, 0)), Point(new float3(90, 0, 60)));
            _game.Build();
            var agent = _game.AddAgent(new float3(1.5f, 0, 3));
            var far = _game.AddAgent(new float3(60, 0, 58.5f));
            _game.Run(5);
            LaneKey key = _game.Key(agent), farKey = _game.Key(far);
            Assert.AreEqual(key.Ordinal, farKey.Ordinal, "test setup");
            ZoneGraphRoads.SetLaneClosed(Entities, new LaneKey { Road = Id(road), StartEntry = 1, EndEntry = 0, Ordinal = 4 }, true);

            using var before = CopyOfGraph();
            Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref road, 0, 0.6f, 0f, out var second));
            _game.Build();
            Assert.That(Deviation(ref Graph, ref before.Value), Is.LessThan(0.1f));
            Assert.That(Deviation(ref before.Value, ref Graph), Is.LessThan(0.1f));
            Assert.AreEqual(2, CountLinks(Id(road), Id(second)));
            Assert.AreEqual(2, CountLinks(Id(second), Id(road)));
            Assert.AreEqual(key, _game.Key(agent), "the first part keeps its lanes");
            Assert.AreEqual(new LaneKey { Road = Id(second), StartEntry = 0, EndEntry = 1, Ordinal = farKey.Ordinal }, _game.Key(far));
            var closed = ZoneGraphRoads.GetClosedLanes(Entities);
            Assert.AreEqual(2, closed.Count);
            Assert.IsTrue(closed.Contains(new LaneKey { Road = Id(second), StartEntry = 1, EndEntry = 0, Ordinal = 4 }));
            RunWithoutJumps(agent, 60);
            Assert.AreEqual(Id(second), _game.Key(agent).Road, "drives on into the second part");
        }

        [Test]
        public void SplitWithSetback_ShortensBothParts_AndRefusesTooShortOnes()
        {
            var road = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 100));
            Assert.IsFalse(ZoneGraphRoads.Split(Entities, ref road, 0, 0.05f, 8f, out _));
            Assert.AreEqual(100f, Entities.GetBuffer<ZoneRoadPoint>(road)[1].Position.z, "a refused split must not change anything");
            Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref road, 0, 0.5f, 8f, out var second));
            Assert.AreEqual(42f, Entities.GetBuffer<ZoneRoadPoint>(road)[1].Position.z, 0.01f);
            Assert.AreEqual(58f, Entities.GetBuffer<ZoneRoadPoint>(second)[0].Position.z, 0.01f);
        }

        [Test]
        public void Merge_WorksFromEverySide([Values] bool secondIsReversed, [Values] bool atOurStart)
        {
            var road = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            float3 near = new float3(0, 0, atOurStart ? 0 : 50), far = near + new float3(0, 0, atOurStart ? -50 : 50);
            bool startsNear = !atOurStart ^ secondIsReversed;
            var other = AddLine(TwoWay, startsNear ? near : far, startsNear ? far : near);
            // a road at the far end, to see that its junction follows
            var side = AddLine(TwoWay, far + new float3(20, 0, 0), far + new float3(70, 0, 0));
            var junction = Join((other, !startsNear), (side, true));
            _game.Build();
            var agent = _game.AddAgent(new float3(1.5f, 0, 25));
            _game.Run(3);
            var key = _game.Key(agent);
            Assert.AreEqual(Id(road), key.Road);

            Assert.IsTrue(ZoneGraphRoads.Merge(Entities, ref road, other));
            Assert.IsFalse(Entities.Exists(other));
            _game.Build();
            Assert.AreEqual(key, _game.Key(agent), "the road keeps its lanes");
            RunWithoutJumps(agent, 20);
            var entry = Entities.GetBuffer<ZoneJunctionEntry>(junction)[0];
            Assert.AreEqual(Id(road), entry.RoadId);
            Assert.AreEqual(atOurStart, entry.AtRoadStart);
            var points = Entities.GetBuffer<ZoneRoadPoint>(road);
            Assert.AreEqual(3, points.Length);
            Assert.That(math.distance(points[atOurStart ? 0 : 2].Position, far), Is.LessThan(0.01f));
        }

        [Test]
        public void Merge_RefusesRoadsThatDiffer()
        {
            var road = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var wide = AddLine(Street, new float3(0, 0, 50), new float3(0, 0, 100));
            var away = AddLine(TwoWay, new float3(0, 0, 51), new float3(0, 0, 100));
            var closed = AddLine(TwoWay, new float3(0, 0, 50), new float3(50, 0, 50));
            ZoneGraphRoads.SetLaneClosed(Entities, new LaneKey { Road = Id(closed), StartEntry = 0, EndEntry = 1, Ordinal = 1 }, true);
            foreach (var other in new[] { wide, away, closed, road }) Assert.IsFalse(ZoneGraphRoads.Merge(Entities, ref road, other));
            Assert.AreEqual(2, Entities.GetBuffer<ZoneRoadPoint>(road).Length);
        }

        [Test]
        public void Ring_OpensWithSplit_AndClosesWithMerge()
        {
            float3[] corners = { new float3(0, 0, 0), new float3(0, 0, 60), new float3(60, 0, 60), new float3(60, 0, 0) };
            var ring = Add(TwoWay, true, corners.Select(corner => Point(corner)).ToArray());
            var key = new LaneKey { Road = Id(ring), Ordinal = 1 };
            ZoneGraphRoads.SetLaneClosed(Entities, key, true);
            using var before = CopyOfGraph();

            Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref ring, 1, 0.5f, 0f, out var second));
            Assert.AreEqual(Entity.Null, second);
            Assert.IsFalse(Entities.GetComponentData<ZoneRoad>(ring).IsClosed);
            Assert.AreEqual(6, Entities.GetBuffer<ZoneRoadPoint>(ring).Length);
            CollectionAssert.AreEqual(new[] { new LaneKey { Road = Id(ring), StartEntry = 0, EndEntry = 1, Ordinal = 1 } }, ZoneGraphRoads.GetClosedLanes(Entities).ToNativeArray(Allocator.Temp).ToArray());
            _game.Build();
            Assert.That(Deviation(ref before.Value, ref Graph), Is.LessThan(0.01f));

            Assert.IsTrue(ZoneGraphRoads.Merge(Entities, ref ring, ring));
            Assert.IsTrue(Entities.GetComponentData<ZoneRoad>(ring).IsClosed);
            CollectionAssert.AreEqual(new[] { key }, ZoneGraphRoads.GetClosedLanes(Entities).ToNativeArray(Allocator.Temp).ToArray());
            _game.Build();
            Assert.That(Deviation(ref before.Value, ref Graph), Is.LessThan(0.01f));
            var agent = _game.AddAgent(new float3(-1.5f, 0, 30)); // the other lane
            RunWithoutJumps(agent, 400); // more than one round
        }

        [Test]
        public void TwoHalfRings_MergeIntoARing()
        {
            var a = Add(TwoWay, Point(new float3(0, 0, 0)), Point(new float3(0, 0, 60)), Point(new float3(60, 0, 60)));
            var b = Add(TwoWay, Point(new float3(0, 0, 0)), Point(new float3(60, 0, 0)), Point(new float3(60, 0, 60)));
            Assert.IsTrue(ZoneGraphRoads.Merge(Entities, ref a, b));
            Assert.IsTrue(Entities.GetComponentData<ZoneRoad>(a).IsClosed);
            Assert.AreEqual(4, Entities.GetBuffer<ZoneRoadPoint>(a).Length);
        }

        [Test]
        public void Crossing_AgentsUseEveryTurn()
        {
            var roads = new Entity[4];
            for (int i = 0; i < 4; i++)
            {
                float3 outward = math.rotate(quaternion.RotateY(math.radians(90 * i)), math.forward());
                roads[i] = AddLine(TwoWay, outward * (i % 2 == 0 ? 60 : 12), outward * (i % 2 == 0 ? 12 : 60)); // half of them drawn inwards
            }
            var junction = Join((roads[0], false), (roads[1], true), (roads[2], false), (roads[3], true));
            _game.Build();
            Assert.AreEqual(12, Enumerable.Range(0, Graph.Lanes.Length).Count(i => Graph.LaneKeys[i].Road == Id(junction)));
            foreach (var road in roads)
            {
                Assert.AreEqual(3, CountLinks(Id(road), Id(junction)));
                Assert.AreEqual(3, CountLinks(Id(junction), Id(road)));
            }

            var agents = Enumerable.Range(0, 20).Select(i => _game.AddAgent(math.rotate(quaternion.RotateY(math.radians(90 * i)), new float3(1.5f, 0, 14 + 2 * i)))).ToArray();
            var used = new HashSet<LaneKey>();
            for (int i = 0; i < 1500; i++)
            {
                _game.Run(1);
                foreach (var agent in agents)
                {
                    var key = _game.Key(agent);
                    if (key.Road == Id(junction)) used.Add(key);
                }
            }
            Assert.AreEqual(12, used.Count);
        }

        [Test]
        public void MovedJunction_KeepsItsLanes()
        {
            var a = AddLine(TwoWay, new float3(0, 0, -60), new float3(0, 0, -12));
            var b = AddLine(TwoWay, new float3(0, 0, 60), new float3(0, 0, 12));
            var c = AddLine(TwoWay, new float3(60, 0, 0), new float3(12, 0, 0));
            var junction = Join((a, false), (b, false), (c, false));
            _game.Build();
            var before = Keys(junction);
            Assert.AreEqual(6, before.Count);

            using (var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(60, 0, 20)), Point(new float3(12, 0, 4)) }, Allocator.Temp)) ZoneGraphRoads.SetPoints(Entities, ref c, points);
            var d = AddLine(TwoWay, new float3(-60, 0, 0), new float3(-12, 0, 0));
            using (var ends = new NativeArray<ZoneRoadEnd>(new[] { d, c, b, a }.Select(road => new ZoneRoadEnd { Road = road }).ToArray(), Allocator.Temp)) ZoneGraphRoads.UpdateJunction(Entities, ref junction, ends);
            _game.Build();
            var after = Keys(junction);
            Assert.AreEqual(12, after.Count);
            Assert.IsTrue(before.IsSubsetOf(after));
            foreach (var road in new[] { a, b, c, d }) Assert.AreEqual(3, CountLinks(Id(road), Id(junction)));
        }

        private HashSet<LaneKey> Keys(Entity road)
        {
            var result = new HashSet<LaneKey>();
            for (int i = 0; i < Graph.LaneKeys.Length; i++)
            {
                if (Graph.LaneKeys[i].Road == Id(road)) result.Add(Graph.LaneKeys[i]);
            }
            return result;
        }

        [Test]
        public void LanesWithoutTags_GoWithEveryKind()
        {
            ZoneLaneDesc In(uint tags) => ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, tags);
            ZoneLaneDesc Out(uint tags) => ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Backward, tags);
            // road tag 8 is on every lane and must not count
            uint[] Tags(ZoneLaneDesc[] from, ZoneLaneDesc[] to)
            {
                using var builder = new ZoneGraphTestBuilder();
                builder.AddJunction(8,
                    new ZoneJunctionEntry { Position = new float3(0, 0, -10), Forward = math.forward(), Up = math.up(), Profile = builder.GetProfile(from) },
                    new ZoneJunctionEntry { Position = new float3(0, 0, 10), Forward = math.back(), Up = math.up(), Profile = builder.GetProfile(to), Id = 1 });
                using var graph = builder.Build();
                return graph.IsCreated ? Enumerable.Range(0, graph.Value.Lanes.Length).Select(i => graph.Value.Lanes[i].Tags.Mask).OrderBy(tag => tag).ToArray() : new uint[0];
            }
            CollectionAssert.AreEqual(new uint[] { 8 }, Tags(new[] { In(0) }, new[] { Out(0) }));
            CollectionAssert.AreEqual(new uint[] { 9 }, Tags(new[] { In(1) }, new[] { Out(0) }));
            CollectionAssert.AreEqual(new uint[] { 9 }, Tags(new[] { In(0) }, new[] { Out(1) }));
            CollectionAssert.IsEmpty(Tags(new[] { In(1) }, new[] { Out(2) }));
            CollectionAssert.AreEqual(new uint[] { 9, 10 }, Tags(new[] { In(1), In(2) }, new[] { Out(2), Out(1) }));
        }

        [Test]
        public void ClosedLane_IsNotEntered_AndOpensAgain()
        {
            var first = AddLine(OneWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var second = AddLine(OneWay, new float3(0, 0, 50), new float3(0, 0, 100));
            _game.Build();
            var agent = _game.AddAgent(new float3(0, 0, 40)); // has already chosen the next lane
            _game.Run(3);
            var key = new LaneKey { Road = Id(second), StartEntry = 0, EndEntry = 1, Ordinal = 1 };
            ZoneGraphRoads.SetLaneClosed(Entities, key, true);
            _game.Run(40);
            Assert.AreEqual(50f, _game.Position(agent).z, 0.1f);

            AddLine(OneWay, new float3(200, 0, 0), new float3(200, 0, 50)); // stays closed in the next graph
            _game.Build();
            _game.Run(10);
            Assert.AreEqual(50f, _game.Position(agent).z, 0.1f);

            ZoneGraphRoads.SetLaneClosed(Entities, key, false);
            _game.Run(10);
            Assert.That(_game.Position(agent).z, Is.GreaterThan(53f));
            ZoneGraphRoads.SetLaneClosed(Entities, key, true);
            _game.Run(20);
            Assert.That(_game.Position(agent).z, Is.GreaterThan(66f), "agents on the lane drive on");
        }

        [Test]
        public void LanelessAgent_PrefersOpenLanes()
        {
            var near = AddLine(OneWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var far = AddLine(OneWay, new float3(4, 0, 0), new float3(4, 0, 50));
            var key = new LaneKey { Road = Id(near), StartEntry = 0, EndEntry = 1, Ordinal = 1 };
            ZoneGraphRoads.SetLaneClosed(Entities, key, true);
            _game.Build();
            var agent = _game.AddAgent(new float3(0.5f, 0, 20));
            _game.Run(2);
            Assert.AreEqual(Id(far), _game.Key(agent).Road);
            ZoneGraphRoads.Destroy(Entities, far);
            _game.Build();
            Assert.AreEqual(key, _game.Key(agent), "a closed lane is better than none");
        }

        [Test]
        public void EditedBakedRoad_ReplacesTheOneOfTheScene()
        {
            const ulong baked = (1ul << 63) | 77;
            Entity Load() => _game.AddRoad(baked, TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var scene = Load();
            _game.Build();
            var agent = _game.AddAgent(new float3(1.5f, 0, 10));
            _game.Run(2);
            var key = _game.Key(agent);

            var road = scene;
            using (var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(0, 0, 0)), Point(new float3(0, 0, 80)) }, Allocator.Temp)) ZoneGraphRoads.SetPoints(Entities, ref road, points);
            Assert.AreNotEqual(scene, road);
            _game.Build();
            Assert.AreEqual(1, Graph.Zones.Length);
            Assert.AreEqual(80f, Graph.LanePoints[Graph.Lanes[0].PointsEnd - 1].z, 0.01f);
            Assert.AreEqual(key, _game.Key(agent));

            Entities.DestroyEntity(scene); // unloaded
            scene = Load();
            _game.Build();
            Assert.AreEqual(1, Graph.Zones.Length);
            Assert.AreEqual(80f, Graph.LanePoints[Graph.Lanes[0].PointsEnd - 1].z, 0.01f);

            ZoneGraphRoads.Destroy(Entities, road);
            _game.Build();
            Assert.AreEqual(0, Graph.Zones.Length);
        }

        [Test]
        public void DestroyedBakedRoad_IsGone()
        {
            var road = _game.AddRoad((1ul << 63) | 5, TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            _game.Build();
            ZoneGraphRoads.Destroy(Entities, road);
            _game.Build();
            Assert.AreEqual(0, Graph.Zones.Length);
        }

        [Test]
        public void SavedGame_HasTheSameRoads_AndAgentsDriveOn()
        {
            const ulong baked = (1ul << 63) | 9;
            Entity LoadScene(AgentWorld game) => game.AddRoad(baked, TwoWay, new float3(0, 0, -60), new float3(0, 0, -12));
            var road = LoadScene(_game);
            var unchanged = _game.AddRoad(baked + 1, TwoWay, new float3(300, 0, 0), new float3(300, 0, 50));
            using (var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(5, 0, -60)), Point(new float3(0, 0, -12)) }, Allocator.Temp)) ZoneGraphRoads.SetPoints(Entities, ref road, points);
            var north = AddLine(TwoWay, new float3(0, 0, 60), new float3(0, 0, 12));
            var east = AddLine(TwoWay, new float3(12, 0, 0), new float3(60, 0, 0));
            Join((road, false), (north, false), (east, true));
            var closedKey = new LaneKey { Road = baked + 1, StartEntry = 0, EndEntry = 1, Ordinal = 1 };
            ZoneGraphRoads.SetLaneClosed(Entities, closedKey, true);
            _game.Build();
            var agents = Enumerable.Range(0, 6).Select(i => _game.AddAgent(new float3(-1.5f, 0, 20 + 6 * i))).ToArray();
            _game.Run(25);

            var places = agents.Select(agent => ZoneGraphAgents.GetPlace(Entities, agent)).ToArray();
            byte[] file = Save(_game);

            using var loaded = new AgentWorld();
            LoadScene(loaded);
            loaded.AddRoad(baked + 1, TwoWay, new float3(300, 0, 0), new float3(300, 0, 50));
            using (var reader = new BinaryReader(new MemoryStream(file))) ZoneGraphSave.Read(loaded.World, reader);
            RoadBuilderTests.AssertSameGraph(ref Graph, ref loaded.Graph.Value);
            CollectionAssert.AreEqual(file, Save(loaded));
            Assert.IsTrue(ZoneGraphRoads.GetClosedLanes(loaded.Entities).Contains(closedKey));

            var copies = places.Select(place =>
            {
                var copy = loaded.AddAgent(float3.zero);
                Assert.IsTrue(ZoneGraphAgents.Place(loaded.Entities, copy, place));
                return copy;
            }).ToArray();
            for (int i = 0; i < agents.Length; i++)
            {
                Assert.AreEqual(_game.Key(agents[i]), loaded.Key(copies[i]));
                Assert.That(math.distance(_game.Position(agents[i]), loaded.Position(copies[i])), Is.LessThan(0.05f));
                Assert.AreEqual(places[i].Random, loaded.Entities.GetComponentData<Runtime.ZoneGraphNavigationData.ZoneGraphAgentRandom>(copies[i]).Value.state);
            }
            var driven = new float[copies.Length];
            for (int frame = 0; frame < 100; frame++)
            {
                var before = copies.Select(loaded.Position).ToArray();
                loaded.Run(1);
                for (int i = 0; i < copies.Length; i++)
                {
                    Assert.IsFalse(loaded.IsLost(copies[i]));
                    float step = math.distance(before[i], loaded.Position(copies[i]));
                    Assert.That(step, Is.LessThan(AgentWorld.Speed * AgentWorld.DeltaTime * 2.01f));
                    driven[i] += step;
                }
            }
            foreach (float distance in driven) Assert.That(distance, Is.GreaterThan(100 * AgentWorld.Speed * AgentWorld.DeltaTime * 0.95f));

            var next = ZoneGraphRoads.Create(loaded.Entities, loaded.Profiles.GetProfile(TwoWay), Entities.GetBuffer<ZoneRoadPoint>(north, true).AsNativeArray());
            using var query = Entities.CreateEntityQuery(typeof(ZoneRoad));
            using var all = query.ToComponentDataArray<ZoneRoad>(Allocator.Temp);
            Assert.IsFalse(all.Any(other => other.Id == loaded.Entities.GetComponentData<ZoneRoad>(next).Id), "id used twice");
            Assert.IsTrue(Entities.Exists(unchanged));
        }

        private static byte[] Save(AgentWorld game)
        {
            var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream)) ZoneGraphSave.Write(game.Entities, writer);
            return stream.ToArray();
        }

        [Test]
        public void DamagedFile_ChangesNothing()
        {
            var road = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            Join((road, false), (AddLine(TwoWay, new float3(0, 0, 70), new float3(0, 0, 120)), true));
            _game.Build();
            byte[] file = Save(_game);
            void Fails(byte[] bytes)
            {
                using var reader = new BinaryReader(new MemoryStream(bytes));
                Assert.Throws<InvalidDataException>(() => ZoneGraphSave.Read(_game.World, reader));
            }
            for (int i = 0; i < file.Length; i += 3)
            {
                Fails(file.Take(i).ToArray());
                var changed = (byte[])file.Clone();
                changed[i] ^= 0x55;
                Fails(changed);
            }
            Assert.IsTrue(Entities.Exists(road));
            CollectionAssert.AreEqual(file, Save(_game));
        }

        [Test]
        public void ChangedProfileAsset_IsUsedForSavedRoads()
        {
            var asset = UnityEditor.AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>("Assets/Scenes/ZoneGraphTest/Street.asset");
            Assert.AreNotEqual(0ul, asset.Id);
            Assert.AreNotEqual(OneWay.Length, asset._lanes.Length, "test setup");
            var old = LaneProfileBlobAsset.Create(OneWay, asset.Id); // the asset had a single lane when the game was saved
            using (var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(0, 0, 0)), Point(new float3(0, 0, 50)) }, Allocator.Temp)) ZoneGraphRoads.Create(Entities, old, points);
            old.Dispose();
            byte[] file = Save(_game);
            void Load(params ZoneLaneProfile[] profiles)
            {
                using var reader = new BinaryReader(new MemoryStream(file));
                ZoneGraphSave.Read(_game.World, reader, profiles);
            }
            Load();
            Assert.AreEqual(1, Graph.Lanes.Length);
            Load(null, asset); // a missing asset in the list
            Assert.AreEqual(asset._lanes.Count(lane => lane._direction != ZoneLaneDirection.None), Graph.Lanes.Length);
        }

        /* Bad content with a correct checksum, as from a faulty mod. Whatever is accepted must leave a working game. */
        [Test]
        public void NonsenseFile_IsRefusedOrHarmless()
        {
            var road = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            Join((road, false), (AddLine(TwoWay, new float3(0, 0, 70), new float3(0, 0, 120)), true));
            ZoneGraphRoads.SetLaneClosed(Entities, new LaneKey { Road = Id(road), EndEntry = 1, Ordinal = 1 }, true);
            _game.Build();
            byte[] file = Save(_game);
            const int header = 20;
            int refused = 0;
            for (int i = header; i < file.Length; i++)
            {
                var changed = (byte[])file.Clone();
                changed[i] ^= 0xff;
                ulong checksum = Checksum(changed.Skip(header).ToArray());
                BitConverter.GetBytes(checksum).CopyTo(changed, 12);
                byte[] before = Save(_game);
                using var reader = new BinaryReader(new MemoryStream(changed));
                try
                {
                    ZoneGraphSave.Read(_game.World, reader);
                    _game.Run(1);
                    Save(_game); // still a state that can be saved
                }
                catch (InvalidDataException)
                {
                    refused++;
                    CollectionAssert.AreEqual(before, Save(_game), $"byte {i} was refused after changes");
                }
            }
            Assert.That(refused, Is.GreaterThan(50));
        }

        private static unsafe ulong Checksum(byte[] bytes)
        {
            fixed (byte* data = bytes)
            {
                uint2 hash = xxHash3.Hash64(data, bytes.Length);
                return hash.x | (ulong)hash.y << 32;
            }
        }

        [TestCase(0, 0.8f, 10f)] [TestCase(0, 1f, 0f)] [TestCase(1, 0f, 0f)] [TestCase(1, 0.2f, 10f)] [TestCase(0, 0.99999f, 0f)]
        public void CutOnAControlPoint_LeavesUsableEnds(int curve, float t, float setback)
        {
            foreach (var handle in new[] { float3.zero, new float3(0, 0, 15) })
            {
                var road = Add(TwoWay, Point(new float3(0, 0, 0), handle), Point(new float3(0, 0, 50), handle), Point(new float3(0, 0, 100), handle));
                Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref road, curve, t, setback, out var second));
                foreach (var part in new[] { road, second })
                {
                    var points = Entities.GetBuffer<ZoneRoadPoint>(part, true);
                    for (int i = 1; i < points.Length; i++) Assert.That(math.distance(points[i - 1].Position, points[i].Position), Is.GreaterThan(0.1f));
                }
                var side = AddLine(TwoWay, new float3(12, 0, 50), new float3(60, 0, 50));
                var junction = Join((road, false), (second, true), (side, true));
                _game.Build();
                // without setback both parts touch, there are no lanes straight across
                Assert.AreEqual(setback > 0f ? 6 : 4, Keys(junction).Count);
                foreach (var entity in new[] { junction, road, second, side }) ZoneGraphRoads.Destroy(Entities, entity);
            }
        }

        [Test]
        public void RoadDrawnWithADoublePoint_StillConnects()
        {
            var a = Add(TwoWay, Point(new float3(0, 0, 0)), Point(new float3(0, 0, 50)), Point(new float3(0, 0, 50)));
            var b = AddLine(TwoWay, new float3(0.1f, 0, 50), new float3(0, 0, 100));
            _game.Build();
            Assert.AreEqual(1, CountLinks(Id(a), Id(b)));
            Assert.AreEqual(1, CountLinks(Id(b), Id(a)));
        }

        [Test]
        public void TiltingRoad_KeepsItsShapeWhenSplit()
        {
            var end = Point(new float3(0, 0, 60));
            end.Up = math.normalize(new float3(1, 1, 0));
            var road = Add(Street, Point(float3.zero), end);
            Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref road, 0, 0.25f, 0f, out _));
            _game.Build();
            // a quarter of 45 degrees, the outer lane is 4.5 m from the middle
            float3 expected = new float3(math.cos(math.radians(11.25f)) * 4.5f, -math.sin(math.radians(11.25f)) * 4.5f, 15f);
            Assert.That(math.distance(Graph.LanePoints[Graph.Lanes[0].PointsEnd - 1], expected), Is.LessThan(0.001f));
        }

        private void Update(ref Entity junction, params (Entity road, bool atStart)[] ends)
        {
            using var native = new NativeArray<ZoneRoadEnd>(ends.Select(end => new ZoneRoadEnd { Road = end.road, AtStart = end.atStart }).ToArray(), Allocator.Temp);
            ZoneGraphRoads.UpdateJunction(Entities, ref junction, native);
        }

        private Entity[] Star(int count) => Enumerable.Range(0, count).Select(i =>
        {
            float3 outward = math.rotate(quaternion.RotateY(math.radians(90 * i)), math.forward());
            return AddLine(TwoWay, outward * 60, outward * 12);
        }).ToArray();

        [Test]
        public void NewRoadAtAJunction_DoesNotInheritClosedLanes()
        {
            var roads = Star(4);
            var junction = Join(roads.Select(road => (road, false)).ToArray());
            _game.Build();
            var closed = Keys(junction).First(key => key.StartEntry == 3 && key.EndEntry == 0);
            var kept = Keys(junction).First(key => key.StartEntry == 1 && key.EndEntry == 0);
            ZoneGraphRoads.SetLaneClosed(Entities, closed, true);
            ZoneGraphRoads.SetLaneClosed(Entities, kept, true);
            Update(ref junction, (roads[0], false), (roads[1], false), (roads[2], false));
            CollectionAssert.AreEqual(new[] { kept }, ZoneGraphRoads.GetClosedLanes(Entities).ToNativeArray(Allocator.Temp).ToArray());

            var stream = new BinaryReader(new MemoryStream(Save(_game))); // the used ids are saved as well
            ulong id = Id(junction);
            var ids = roads.Select(Id).ToArray();
            ZoneGraphSave.Read(_game.World, stream);
            Entity ById(ulong wanted)
            {
                using var query = Entities.CreateEntityQuery(typeof(ZoneRoad));
                using var all = query.ToEntityArray(Allocator.Temp);
                return all.First(entity => Id(entity) == wanted);
            }
            junction = ById(id);
            Update(ref junction, ids.Select(road => (ById(road), false)).ToArray());
            _game.Build();
            Assert.AreEqual(12, Keys(junction).Count);
            Assert.IsFalse(Keys(junction).Any(key => key.StartEntry == 3 || key.EndEntry == 3));
        }

        [Test]
        public void BakedJunction_KnowsItsRoads([Values] bool roadIsMovedFirst, [Values] bool isSnapping)
        {
            if (!isSnapping)
            {
                var settings = ZoneGraphBuildSettings.Default;
                settings.SnapDistance = 0f;
                settings.ConnectionTolerance = 0.2f;
                Entities.AddComponentData(Entities.CreateEntity(), settings);
            }
            const ulong baked = 1ul << 63;
            var roads = Enumerable.Range(0, 3).Select(i =>
            {
                float3 outward = math.rotate(quaternion.RotateY(math.radians(90 * i)), math.forward());
                return _game.AddRoad(baked | (ulong)(i + 1), TwoWay, outward * 60, outward * 12);
            }).ToArray();
            var junction = Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint), typeof(ZoneJunctionEntry));
            Entities.SetComponentData(junction, new ZoneRoad { Id = baked | 9, Type = ZoneShapeType.Junction });
            foreach (var road in roads)
            {
                float3 end = Entities.GetBuffer<ZoneRoadPoint>(road)[1].Position;
                var buffer = Entities.GetBuffer<ZoneJunctionEntry>(junction);
                buffer.Add(new ZoneJunctionEntry
                {
                    Position = end + 0.05f, Forward = -math.normalize(end), Up = math.up(), Profile = _game.Profiles.GetProfile(TwoWay),
                    Restrictions = ZoneLaneRestrictions.NoLeftTurn, Id = (ushort)(buffer.Length + 5),
                });
            }
            _game.Build();
            var before = Keys(junction);
            var closed = before.First();
            ZoneGraphRoads.SetLaneClosed(Entities, closed, true);
            // a road that only passes by, nearer to the entry than its own road
            var passing = AddLine(TwoWay, new float3(0, 0, 40), new float3(0.05f, 0.05f, 12.05f));
            if (roadIsMovedFirst)
            {
                using (var away = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(90, 0, 60)), Point(new float3(90, 0, 14)) }, Allocator.Temp)) ZoneGraphRoads.SetPoints(Entities, ref passing, away);
                using var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(3, 0, 60)), Point(new float3(3, 0, 14)) }, Allocator.Temp);
                ZoneGraphRoads.SetPoints(Entities, ref roads[0], points);
            }
            Update(ref junction, roads.Select(road => (road, false)).ToArray());
            ZoneGraphRoads.Destroy(Entities, passing);
            _game.Build();
            CollectionAssert.AreEquivalent(before, Keys(junction));
            Assert.IsTrue(ZoneGraphRoads.GetClosedLanes(Entities).Contains(closed));
            foreach (var road in roads) Assert.That(CountLinks(Id(road), Id(junction)), Is.GreaterThan(0));

            // destroyed and drawn again: a new road, that inherits nothing
            float3 place = Entities.GetBuffer<ZoneRoadPoint>(roads[0], true)[1].Position;
            ZoneGraphRoads.Destroy(Entities, roads[0]);
            roads[0] = AddLine(TwoWay, place * 4f, place);
            Update(ref junction, roads.Select(road => (road, false)).ToArray());
            _game.Build();
            Assert.IsFalse(Keys(junction).Any(key => key.StartEntry == 5 || key.EndEntry == 5));
        }

        [Test]
        public void RoadEndGivenTwice_IsRefused()
        {
            var roads = Star(2);
            Assert.Throws<ArgumentException>(() => Join((roads[0], false), (roads[1], false), (roads[0], false)));
            var junction = Join((roads[0], false), (roads[1], false));
            Assert.Throws<ArgumentException>(() => Update(ref junction, (roads[0], false), (roads[0], false)));
            Assert.AreEqual(2, Entities.GetBuffer<ZoneJunctionEntry>(junction).Length);
            Save(_game);
        }

        /* Replaced junctions must not make every edit search all roads. */
        [Test]
        public void EditingARoad_StaysCheapWithManyReplacedJunctions()
        {
            var roads = new List<Entity>();
            for (int i = 0; i < 150; i++)
            {
                ulong id = (1ul << 63) | (ulong)(i * 3 + 1);
                float x = i * 50;
                var junction = Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint), typeof(ZoneJunctionEntry));
                Entities.SetComponentData(junction, new ZoneRoad { Id = id, Type = ZoneShapeType.Junction });
                for (int side = -1; side <= 1; side += 2)
                {
                    roads.Add(_game.AddRoad(id + (ulong)(side + 3) / 2, TwoWay, new float3(x, 0, side * 40), new float3(x, 0, side * 5)));
                    Entities.GetBuffer<ZoneJunctionEntry>(junction).Add(new ZoneJunctionEntry
                    {
                        Position = new float3(x, 0, side * 5), Forward = new float3(0, 0, -side), Up = math.up(), Profile = _game.Profiles.GetProfile(TwoWay), Id = (ushort)(side + 1),
                    });
                }
            }
            void EditAll()
            {
                for (int i = 0; i < roads.Count; i++)
                {
                    var road = roads[i];
                    ZoneGraphRoads.SetPoints(Entities, ref road, Entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray());
                    roads[i] = road;
                }
            }
            EditAll(); // replaces everything
            var watch = System.Diagnostics.Stopwatch.StartNew();
            EditAll();
            Assert.That(watch.Elapsed.TotalMilliseconds / roads.Count, Is.LessThan(2.0), "ms per edit");
        }

        [Test]
        public void ReversedMerge_KeepsClosedJunctionLanes()
        {
            var a = AddLine(TwoWay, new float3(0, 0, 100), new float3(0, 0, 60));
            var b = AddLine(TwoWay, new float3(0, 0, 12), new float3(0, 0, 60)); // drawn the other way round
            var east = AddLine(TwoWay, new float3(60, 0, 0), new float3(12, 0, 0));
            var south = AddLine(TwoWay, new float3(0, 0, -60), new float3(0, 0, -12));
            var junction = Join((b, true), (east, false), (south, false));
            _game.Build();
            float3 Middle(LaneKey key)
            {
                int lane = ZoneGraphQuery.FindLane(ref Graph, key);
                return (Graph.LanePoints[Graph.Lanes[lane].PointsBegin] + Graph.LanePoints[Graph.Lanes[lane].PointsEnd - 1]) * 0.5f;
            }
            var closed = Keys(junction).Where(key => key.StartEntry == 0 || key.EndEntry == 0).ToArray();
            var places = closed.Select(Middle).ToArray();
            foreach (var key in closed) ZoneGraphRoads.SetLaneClosed(Entities, key, true);
            Assert.IsTrue(ZoneGraphRoads.Merge(Entities, ref a, b));
            Update(ref junction, (a, false), (east, false), (south, false));
            _game.Build();
            var after = ZoneGraphRoads.GetClosedLanes(Entities).ToNativeArray(Allocator.Temp).ToArray();
            Assert.AreEqual(4, after.Length);
            foreach (var key in after) Assert.IsTrue(places.Any(place => math.distance(place, Middle(key)) < 0.01f), key.ToString());
        }

        [Test]
        public void SceneEntityOfAnEditedRoad_StandsForItsCopy()
        {
            var scene = _game.AddRoad((1ul << 63) | 4, TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            foreach (float length in new[] { 80f, 120f })
            {
                var road = scene;
                using var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(0, 0, 0)), Point(new float3(0, 0, length)) }, Allocator.Temp);
                ZoneGraphRoads.SetPoints(Entities, ref road, points);
                _game.Build();
                Assert.AreEqual(1, Graph.Zones.Length);
                Assert.AreEqual(length, Graph.LanePoints[Graph.Lanes[0].PointsEnd - 1].z, 0.01f);
            }
            ZoneGraphRoads.Destroy(Entities, scene);
            _game.Build();
            Assert.AreEqual(0, Graph.Zones.Length);
            Assert.AreEqual(Entity.Null, ZoneGraphRoads.GetCurrentRoad(Entities, scene));
            Assert.Throws<ArgumentException>(() => ZoneGraphRoads.SetProfile(Entities, ref scene, _game.Profiles.GetProfile(Street)));
        }

        [Test]
        public void BadPoints_AreRefusedBeforeAnythingChanges()
        {
            var road = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            foreach (var bad in new[] { new ZoneRoadPoint[0], new[] { Point(float3.zero) }, new[] { Point(float3.zero), Point(new float3(0, float.NaN, 9)) } })
            {
                using var points = new NativeArray<ZoneRoadPoint>(bad, Allocator.Temp);
                Assert.Throws<ArgumentException>(() => ZoneGraphRoads.SetPoints(Entities, ref road, points));
                Assert.Throws<ArgumentException>(() => ZoneGraphRoads.Create(Entities, _game.Profiles.GetProfile(TwoWay), points));
            }
            Assert.AreEqual(50f, Entities.GetBuffer<ZoneRoadPoint>(road)[1].Position.z);
            var other = AddLine(TwoWay, new float3(9, 0, 0), new float3(9, 0, 70));
            ZoneGraphRoads.SetPoints(Entities, ref road, Entities.GetBuffer<ZoneRoadPoint>(other).AsNativeArray());
            Assert.AreEqual(70f, Entities.GetBuffer<ZoneRoadPoint>(road)[1].Position.z);
        }

        [TestCase(6, 6, 90, 0, 3)] [TestCase(6, 12, 90, 0, 6)] [TestCase(12, 6, 90, 0, 3)] [TestCase(6, 6, 90, 4, 7)] [TestCase(6, 12, 180, 5, 0)] [TestCase(6, 12, 175, 0, 0)]
        [TestCase(6, 6, 60, 0, 5.196f)]
        public void Setback_ReachesTheCorner(float width, float next, float angle, float radius, float expected)
        {
            Assert.AreEqual(expected, ZoneGraphRoads.GetSetback(width, next, angle, radius), 0.01f);
        }

        [Test]
        public void DisabledAgent_HearsOfClosedAndOpenedLanes()
        {
            AddLine(OneWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var second = AddLine(OneWay, new float3(0, 0, 50), new float3(0, 0, 100));
            _game.Build();
            var agent = _game.AddAgent(new float3(0, 0, 40)); // has chosen the next lane
            _game.Run(3);
            var key = new LaneKey { Road = Id(second), StartEntry = 0, EndEntry = 1, Ordinal = 1 };
            void ChangeWhileDisabled(bool isClosed)
            {
                Entities.AddComponent<Disabled>(agent);
                ZoneGraphRoads.SetLaneClosed(Entities, key, isClosed);
                _game.Run(3);
                Entities.RemoveComponent<Disabled>(agent);
            }
            ChangeWhileDisabled(true);
            _game.Run(40);
            Assert.AreEqual(50f, _game.Position(agent).z, 0.1f);
            ChangeWhileDisabled(false);
            _game.Run(20);
            Assert.That(_game.Position(agent).z, Is.GreaterThan(55f));
        }

        [Test]
        public void ClosedRoadAhead_IsADeadEnd()
        {
            var first = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var second = AddLine(TwoWay, new float3(0, 0, 50), new float3(0, 0, 100));
            _game.Build();
            ZoneGraphRoads.SetLaneClosed(Entities, new LaneKey { Road = Id(second), StartEntry = 0, EndEntry = 1, Ordinal = 1 }, true);
            var agent = _game.AddAgent(new float3(1.5f, 0, 40));
            _game.Run(40);
            Assert.AreEqual(new LaneKey { Road = Id(first), StartEntry = 1, EndEntry = 0, Ordinal = 2 }, _game.Key(agent), "turns round");
        }

        [Test]
        public void ScenesSnapToEachOther_AndPartAgain()
        {
            const ulong baked = 1ul << 63;
            var a = _game.AddRoad(baked | 1, TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var b = _game.AddRoad(baked | 2, TwoWay, new float3(0.2f, 0, 50), new float3(0, 0, 100));
            float End() => Graph.LanePoints[Graph.Lanes[0].PointsEnd - 1].x;
            _game.Build();
            Assert.AreEqual(1, CountLinks(baked | 1, baked | 2));
            Assert.AreEqual(1.6f, End(), 0.01f);
            Entities.DestroyEntity(b);
            _game.Build();
            Assert.AreEqual(1.5f, End(), 0.001f);
            Assert.IsTrue(Entities.Exists(a));
        }

        [Test]
        public void JunctionShape_IsBaked()
        {
            var profile = UnityEditor.AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>("Assets/Scenes/ZoneGraphTest/CarTwoWay.asset");
            var root = new UnityEngine.GameObject("junction");
            var shape = root.AddComponent<ZoneJunctionShape>();
            var properties = new UnityEditor.SerializedObject(shape);
            var entries = properties.FindProperty("_entries");
            entries.arraySize = 4; // the last one stays incomplete
            for (int i = 0; i < 3; i++)
            {
                var place = new UnityEngine.GameObject("entry").transform;
                place.SetParent(root.transform);
                place.rotation = UnityEngine.Quaternion.Euler(0, 90 * i, 0);
                place.position = place.forward * -12;
                var entry = entries.GetArrayElementAtIndex(i);
                entry.FindPropertyRelative("_place").objectReferenceValue = place;
                entry.FindPropertyRelative("_profile").objectReferenceValue = profile;
            }
            properties.ApplyModifiedPropertiesWithoutUndo();
            var authoring = new UnityEditor.SerializedObject(root.AddComponent<Authoring.ZoneShapeAuthoringComponent>());
            authoring.FindProperty("_zoneShape").objectReferenceValue = shape;
            authoring.ApplyModifiedPropertiesWithoutUndo();
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Warning, new System.Text.RegularExpressions.Regex("without place or lane profile"));
            using var bake = new BakeHarness(new[] { root });
            ref var graph = ref bake.Graph.Value;
            Assert.AreEqual(1, graph.Zones.Length);
            Assert.AreEqual(6, graph.Lanes.Length);
            Assert.AreEqual(6, graph.LaneKeys.ToArray().Distinct().Count(), "entries without ids of their own");
        }

        [Test]
        public void Preview_ShowsTheSnappedRoad_AndLeavesTheGameAlone()
        {
            var fixedRoad = AddLine(TwoWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var moved = AddLine(TwoWay, new float3(100, 0, 50), new float3(100, 0, 90));
            AddLine(TwoWay, new float3(500, 0, 0), new float3(500, 0, 50));
            _game.Build();
            uint generation = Graph.DataHandle.Generation;

            var drawn = new ZoneRoadSet(Allocator.TempJob);
            using (var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(0.1f, 0, 50.1f)), Point(new float3(0, 0, 90)) }, Allocator.Temp))
            {
                drawn.Add(Id(moved), ZoneShapeType.Spline, false, default, points, ref _game.Profiles.GetProfile(TwoWay).Value);
            }
            using (var preview = ZoneGraphRoads.BuildPreview(_game.World, ref drawn))
            {
                Assert.AreEqual(2, preview.Value.Zones.Length, "the drawn road and its neighbour");
                Assert.AreEqual(2, Enumerable.Range(0, preview.Value.LaneLinks.Length).Count(i => preview.Value.LaneLinks[i].Type == ZoneLaneLinkType.Outgoing));
                _game.Build();
                Assert.AreEqual(generation, Graph.DataHandle.Generation);

                using var points = new NativeArray<ZoneRoadPoint>(new[] { Point(new float3(0.1f, 0, 50.1f)), Point(new float3(0, 0, 90)) }, Allocator.Temp);
                ZoneGraphRoads.SetPoints(Entities, ref moved, points);
                _game.Build();
                Assert.That(Deviation(ref preview.Value, ref Graph), Is.LessThan(0.001f), "the player saw something else");
            }
            drawn.Dispose();
            Assert.IsTrue(Entities.Exists(fixedRoad));
        }

        [Test]
        public void SharpEnds_TurnWithTheirNeighbour()
        {
            var a = AddLine(Street, new float3(0, 0, 0), new float3(0, 0, 50));
            Entity AddTurned(float angle) => AddLine(Street, new float3(0, 0, 50), new float3(0, 0, 50) + math.rotate(quaternion.RotateY(math.radians(angle)), new float3(0, 0, 50)));
            var b = AddTurned(0);
            _game.Build();
            Assert.AreEqual(2, CountLinks(Id(a), Id(b)));
            Entities.DestroyEntity(b);
            b = AddTurned(8);
            _game.Build(); // only the direction at the end of a changes
            Assert.AreEqual(2, CountLinks(Id(a), Id(b)));
            Assert.AreEqual(2, CountLinks(Id(b), Id(a)));
        }

        [Test]
        public void RoadStraightAhead_WinsOverAForkAtTheSamePlace()
        {
            var fork = Entity.Null;
            var a = AddLine(Street, new float3(0, 0, 0), new float3(0, 0, 50));
            fork = AddLine(Street, new float3(0, 0, 50), new float3(6, 0, 100));
            var straight = AddLine(Street, new float3(0, 0, 50), new float3(0, 0, 100));
            _game.Build();
            Assert.AreEqual(2, CountLinks(Id(a), Id(straight)));
            Assert.AreEqual(0, CountLinks(Id(a), Id(fork)));
        }

        /* Random edits with ends that nearly meet. The background build must equal a full one, and, independent of the snapping code, every pair of ends that
           is close, straight and alone must be linked lane by lane without a gap. */
        [Test]
        public void RandomEditsWithSnapping_EqualAFullBuild()
        {
            var random = new Random(11);
            var profiles = new[] { Street, TwoWay, TwoWay, TwoWay, OneWay };
            var roads = new List<Entity>();
            var junctions = new List<Entity>();
            int linkedPairs = 0;
            ZoneRoadPoint Near(int place, float direction)
            {
                float3 offset = random.NextFloat3(-1f, 1f) * random.NextFloat(0f, 0.12f);
                float3 handle = math.rotate(quaternion.RotateY(math.radians(random.NextFloat(-4.5f, 4.5f))), new float3(0, 0, random.NextBool() ? 6f : 0f)) * direction;
                return Point(new float3(place % 6 * 30, 0, place / 6 * 40) + offset, handle);
            }
            for (int round = 0; round < 400; round++)
            {
                int kind = random.NextInt(roads.Count < 24 ? 1 : 7);
                int column = random.NextInt(6), row = random.NextInt(6), pick = roads.Count > 0 ? random.NextInt(roads.Count) : 0;
                var from = Near(column + row * 6, 1f);
                var to = Near(column + row * 6 + 6, 1f);
                bool isReversed = random.NextBool();
                if (isReversed) (from, to) = (new ZoneRoadPoint { Position = to.Position, HandleOut = -to.HandleOut, HandleIn = to.HandleOut, Up = to.Up },
                    new ZoneRoadPoint { Position = from.Position, HandleOut = -from.HandleOut, HandleIn = from.HandleOut, Up = from.Up });
                if (kind == 0) roads.Add(Add(profiles[random.NextInt(5)], from, to));
                else if (kind == 1)
                {
                    using var points = new NativeArray<ZoneRoadPoint>(new[] { from, to }, Allocator.Temp);
                    var road = roads[pick];
                    ZoneGraphRoads.SetPoints(Entities, ref road, points);
                }
                else if (kind == 2)
                {
                    var road = roads[pick];
                    ZoneGraphRoads.SetProfile(Entities, ref road, _game.Profiles.GetProfile(profiles[random.NextInt(5)]));
                }
                else if (kind == 3)
                {
                    var road = roads[pick];
                    if (ZoneGraphRoads.Split(Entities, ref road, 0, random.NextFloat(0.2f, 0.8f), random.NextFloat(0f, 3f), out var second) && second != Entity.Null) roads.Add(second);
                }
                else if (kind == 4)
                {
                    int other = random.NextInt(roads.Count);
                    var road = roads[pick];
                    if (other != pick && ZoneGraphRoads.Merge(Entities, ref road, roads[other])) roads.RemoveAt(other);
                }
                else if (kind == 5)
                {
                    foreach (var junction in junctions) ZoneGraphRoads.Destroy(Entities, junction);
                    junctions.Clear();
                    junctions.Add(Join(new[] { (roads[pick], random.NextBool()), (roads[random.NextInt(roads.Count)], false), (roads[0], true) }.Distinct().ToArray()));
                }
                else
                {
                    ZoneGraphRoads.Destroy(Entities, roads[pick]);
                    roads.RemoveAt(pick);
                }
                if (random.NextInt(3) == 0)
                {
                    _game.Step(); // the next edit happens during the build
                    continue;
                }
                _game.Build();
                using var set = CollectRoads();
                using var expected = Build(set);
                RoadBuilderTests.AssertSameGraph(ref expected.Value, ref Graph);
                linkedPairs += CheckLonelyPairs(roads.Concat(junctions).ToArray());
            }
            Assert.That(linkedPairs, Is.GreaterThan(100), "the test hardly tests anything");
        }

        private int CheckLonelyPairs(Entity[] roads)
        {
            var ends = new List<(ulong road, float3 position, float3 normal, ZoneLaneDesc[] lanes, bool isStart)>();
            foreach (var road in roads)
            {
                var data = Entities.GetComponentData<ZoneRoad>(road);
                if (data.Type == ZoneShapeType.Junction)
                {
                    foreach (var entry in Entities.GetBuffer<ZoneJunctionEntry>(road, true)) ends.Add((data.Id, entry.Position, -entry.Forward, null, false));
                    continue;
                }
                if (data.IsClosed) continue;
                var points = Entities.GetBuffer<ZoneRoadPoint>(road, true);
                ZoneRoadPoint a = points[0], b = points[1], y = points[points.Length - 2], z = points[points.Length - 1];
                float3 start = math.any(a.HandleOut != 0f) ? a.HandleOut : b.Position + b.HandleIn - a.Position;
                float3 end = math.any(z.HandleIn != 0f) ? -z.HandleIn : z.Position - y.Position - y.HandleOut;
                var lanes = data.Profile.Value.LaneDescriptions.ToArray();
                ends.Add((data.Id, a.Position, -math.normalize(start), lanes, true));
                ends.Add((data.Id, z.Position, math.normalize(end), lanes, false));
            }
            int pairs = 0;
            for (int i = 0; i < ends.Count; i++)
            {
                for (int k = i + 1; k < ends.Count; k++)
                {
                    var (a, b) = (ends[i], ends[k]);
                    if (a.lanes == null || b.lanes == null || a.road == b.road || math.distance(a.position, b.position) > 0.24f || math.dot(a.normal, -b.normal) < math.cos(math.radians(9.5f))) continue;
                    if (ends.Where((end, index) => index != i && index != k).Any(end => math.distance(end.position, a.position) < 0.5f || math.distance(end.position, b.position) < 0.5f)) continue;
                    var turned = a.isStart == b.isStart ? b.lanes.Reverse().Select(ZoneRoadSet.Mirror).ToArray() : b.lanes;
                    if (a.lanes.Length != turned.Length || Enumerable.Range(0, turned.Length).Any(n => a.lanes[n] != turned[n])) continue;
                    pairs++;
                    int links = CountLinks(a.road, b.road) + CountLinks(b.road, a.road);
                    Assert.That(links, Is.GreaterThanOrEqualTo(a.lanes.Length), $"roads {a.road} and {b.road} near {a.position}");
                }
            }
            return pairs;
        }

        /* A field missing in the hash would make an edit never appear. */
        [Test]
        public void EveryJunctionFieldAndSetting_CountsAsAChange()
        {
            var tags = new ZoneGraphTagMask(0);
            var entry = new ZoneJunctionEntry { Forward = math.forward(), Up = math.up(), Profile = _game.Profiles.GetProfile(TwoWay) };
            var settings = ZoneGraphBuildSettings.Default;
            uint2 Hash()
            {
                using var set = new ZoneRoadSet(Allocator.Temp);
                using var entries = new NativeArray<ZoneJunctionEntry>(new[] { entry }, Allocator.Temp);
                set.AddJunction(1, tags, entries);
                return set.Hash(0, settings);
            }
            var rule = new ZoneRoutingRule { From = 1, To = 2 };
            void SetRule()
            {
                settings.RoutingRules.Clear();
                settings.RoutingRules.Add(rule);
            }
            var changes = new Action[]
            {
                () => tags.Mask = 1, () => entry.Position.x = 1, () => entry.Forward = math.right(), () => entry.Up = math.forward(), () => entry.ReverseProfile = true,
                () => entry.Profile = _game.Profiles.GetProfile(Street), () => entry.Restrictions = ZoneLaneRestrictions.NoLeftTurn, () => entry.Id = 3,
                () => settings.LaneConnectionAngle = 90, () => settings.TurnThresholdAngle = 9, SetRule, () => { rule.From = 7; SetRule(); }, () => { rule.To = 7; SetRule(); },
                () => { rule.FromConnections = ZoneRoutingCount.One; SetRule(); }, () => { rule.ToConnections = ZoneRoutingCount.One; SetRule(); },
                () => { rule.Restrictions = ZoneLaneRestrictions.NoLeftTurn; SetRule(); }, () => { rule.JunctionTags.AnyTags.Mask = 1; SetRule(); },
            };
            var seen = new HashSet<uint2> { Hash() };
            for (int i = 0; i < changes.Length; i++)
            {
                var before = settings;
                changes[i]();
                Assert.IsTrue(seen.Add(Hash()), $"change {i} is ignored");
                if (i >= 8) Assert.IsFalse(settings.Equals(before), $"setting {i} is ignored");
            }
        }

        [Test]
        public void RoutingRule_Applies()
        {
            using var builder = new ZoneGraphTestBuilder();
            var profile = builder.GetProfile(TwoWay);
            void Cross() => builder.AddJunction(4, Enumerable.Range(0, 4).Select(i =>
            {
                float3 outward = math.rotate(quaternion.RotateY(math.radians(90 * i)), math.forward());
                return new ZoneJunctionEntry { Position = outward * 12, Forward = -outward, Up = math.up(), Profile = profile, Id = (ushort)i };
            }).ToArray());
            Cross();
            int CountLanes()
            {
                using var graph = builder.Build();
                return graph.Value.Lanes.Length;
            }
            Assert.AreEqual(12, CountLanes());
            var rule = new ZoneRoutingRule { From = profile.Value.Id, To = profile.Value.Id, Restrictions = ZoneLaneRestrictions.NoLeftTurn };
            builder.Settings.RoutingRules.Add(rule);
            Assert.AreEqual(8, CountLanes());
            rule.JunctionTags.AnyTags.Mask = 2;
            builder.Settings.RoutingRules[0] = rule;
            Assert.AreEqual(12, CountLanes(), "wrong junction tag");
            rule.JunctionTags.AnyTags.Mask = 4;
            rule.FromConnections = ZoneRoutingCount.One;
            builder.Settings.RoutingRules[0] = rule;
            Assert.AreEqual(12, CountLanes(), "three connections are not one");
            rule.FromConnections = ZoneRoutingCount.Many;
            builder.Settings.RoutingRules[0] = rule;
            Assert.AreEqual(8, CountLanes());
        }
    }
}
