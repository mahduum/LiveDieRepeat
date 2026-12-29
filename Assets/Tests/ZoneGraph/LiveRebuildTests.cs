using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using Data;
using NUnit.Framework;
using Runtime;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine.TestTools;
using ZoneGraphTestSupport;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTests
{
    /* The graph changes while the game runs: background build, publishing, and what happens to agents. */
    [TestFixture(128f)]
    [TestFixture(15f)]
    public class LiveRebuildTests
    {
        private readonly float _regionSize;
        public LiveRebuildTests(float regionSize) => _regionSize = regionSize;

        private const uint Car = 1u, Pedestrian = 2u, Downtown = 4u;
        private const float Step = AgentWorld.Speed * AgentWorld.DeltaTime;
        private static readonly ZoneLaneDesc Forward = ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward);
        private static readonly ZoneLaneDesc Backward = ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Backward);
        private static readonly ZoneLaneDesc[] OneWay = { Forward }, OneWayBack = { Backward }, TwoWay = { Forward, Backward };
        private static readonly float3[] FarAway = { new float3(500, 0, 0), new float3(500, 0, 100) };

        private AgentWorld _game;
        private int _geometriesBefore, _blobsBefore;

        [SetUp]
        public void SetUp()
        {
            _geometriesBefore = RoadGeometry.LiveCount;
            _blobsBefore = ZoneGraph.LiveBlobCount;
            AgentWorld.RegionSize = _regionSize;
            _game = new AgentWorld();
        }

        /* In every test, also after quitting during a build. */
        [TearDown]
        public void TearDown()
        {
            _game.Dispose();
            AgentWorld.RegionSize = ZoneGraphBuildSettings.DefaultRegionSize;
            Assert.AreEqual(_blobsBefore, ZoneGraph.LiveBlobCount, "graph blobs leaked or freed twice");
            Assert.AreEqual(_geometriesBefore, RoadGeometry.LiveCount, "lane geometry leaked or freed twice");
        }

        [Test]
        public void NearestLane_IsTheSameAsWithoutTree()
        {
            using var builder = new ZoneGraphTestBuilder();
            ZoneGraphCityGenerator.AddCity(builder, 5);
            using var blob = builder.Build();
            ref var graph = ref blob.Value;
            var random = new Random(5);
            int found = 0;
            for (int i = 0; i < 1500; i++)
            {
                // half of the points lie where lanes meet, so several lanes are at exactly the same distance
                var lane = graph.Lanes[random.NextInt(graph.Lanes.Length)];
                float3 point = random.NextBool() ? graph.LanePoints[lane.PointsBegin] : random.NextFloat3(graph.Bounds.Min - 10f, graph.Bounds.Max + 10f);
                var search = new ZoneGraphQuery.LaneSearch { Bounds = new AABB { Center = point, Extents = random.NextFloat(1f, 30f) } };
                if (random.NextBool()) search.Filter.AnyTags = new ZoneGraphTagMask(random.NextBool() ? Car : Pedestrian);
                if (random.NextBool()) search.OwnTags = new ZoneGraphTagMask(Car);
                if (random.NextBool()) search.Direction = math.normalize(new float3(random.NextFloat2Direction(), 0).xzy);

                ZoneGraphLaneLocation expected = default;
                float nearest = float.MaxValue;
                for (int k = 0; k < graph.Lanes.Length; k++)
                {
                    if (!ZoneGraphQuery.FindNearestOnLane(ref graph, k, search, out var location, out float distance) || distance >= nearest) continue;
                    nearest = distance;
                    expected = location;
                }
                bool isFound = ZoneGraphQuery.FindNearestLane(ref graph, search, out var actual, out float actualDistance);
                Assert.AreEqual(nearest < float.MaxValue, isFound);
                if (!isFound) continue;
                found++;
                Assert.AreEqual(expected.LaneHandle.Index, actual.LaneHandle.Index);
                Assert.AreEqual(nearest, actualDistance);
                if (math.any(search.Direction != 0f)) Assert.That(math.dot(actual.Direction, search.Direction), Is.GreaterThan(0.5f));
            }
            Assert.That(found, Is.InRange(500, 1499), "test setup");
        }

        [Test]
        public void LaneKeys_LeadBackToTheirLane()
        {
            using var builder = new ZoneGraphTestBuilder();
            ZoneGraphCityGenerator.AddCity(builder, 4);
            using var blob = builder.Build();
            for (int i = 0; i < blob.Value.Lanes.Length; i++) Assert.AreEqual(i, ZoneGraphQuery.FindLane(ref blob.Value, blob.Value.LaneKeys[i]));
            Assert.AreEqual(-1, ZoneGraphQuery.FindLane(ref blob.Value, new LaneKey { Road = 999999 }));
        }

        [Test]
        public void RandomEdits_GiveTheSameGraphAsAFullBuild()
        {
            var random = new Random(11);
            var profiles = new[] { OneWay, TwoWay, new[] { Forward, Backward, ZoneGraphTestBuilder.Lane(2f, ZoneLaneDirection.Forward, Pedestrian) } };
            var roads = new List<Entity>();
            float3 Corner() => new float3(random.NextInt(6) * 20, 0, random.NextInt(6) * 20); // roads often meet
            float3[] Corners()
            {
                float3 a = Corner(), b = Corner();
                return new[] { a, math.lerp(a, b, 0.5f) + random.NextFloat3(-3, 3), b }; // broken when a and b are the same and the middle too
            }
            for (int edit = 0; edit < 300; edit++)
            {
                int kind = roads.Count < 5 ? 0 : random.NextInt(4);
                int pick = roads.Count > 0 ? random.NextInt(roads.Count) : 0;
                if (kind == 0)
                {
                    using var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(Corners()), Allocator.Temp);
                    roads.Add(ZoneGraphRoads.Create(_game.Entities, _game.Profiles.GetProfile(profiles[random.NextInt(3)]), points, false, new ZoneGraphTagMask(random.NextUInt(4))));
                }
                else if (kind == 1) _game.SetPoints(roads[pick], Corners());
                else if (kind == 2) _game.SetLanes(roads[pick], profiles[random.NextInt(3)]);
                else
                {
                    _game.Entities.DestroyEntity(roads[pick]);
                    roads.RemoveAt(pick);
                }
                if (random.NextInt(3) == 0) continue; // several edits in one build
                _game.Build();
                Assert.That(_game.Builder.SampledRoadCount, Is.LessThan(10), "unchanged roads were built again");

                using var set = new ZoneRoadSet(Allocator.TempJob);
                foreach (var road in roads)
                {
                    var data = _game.Entities.GetComponentData<ZoneRoad>(road);
                    set.Add(data.Id, data.Type, data.IsClosed, data.Tags, _game.Entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), ref data.Profile.Value);
                }
                set.Prepare(ZoneGraphBuildSettings.Default);
                using var expected = ZoneGraphBuilder.Build(set, ZoneGraphBuildSettings.Default, new ZoneGraphDataHandle(0, 1));
                RoadBuilderTests.AssertSameGraph(ref expected.Value, ref _game.Graph.Value);
            }
        }

        [Test]
        public void EditDuringABuild_AppearsWithTheNextOne_AndNobodyWaits()
        {
            var agent = OnRoad(new float3(0, 0, 0), new float3(0, 0, 100));
            _game.Run(3);
            uint generation = _game.Graph.Value.DataHandle.Generation;

            using var gate = new ManualResetEventSlim(false);
            BlockingJob.Gate = gate;
            _game.Builder.BuildDependency = new BlockingJob().Schedule();
            _game.AddRoad(1, OneWay, FarAway);
            float before = _game.Position(agent).z;
            var watch = Stopwatch.StartNew();
            _game.Step(); // copies the roads and starts the build
            Assert.IsTrue(_game.Builder.IsBuilding);
            _game.AddRoad(2, OneWay, FarAway);
            _game.Run(20);
            Assert.That(watch.ElapsedMilliseconds, Is.LessThan(BlockingJob.LimitMilliseconds / 2), "the game waited for the build");
            Assert.IsFalse(gate.IsSet);
            Assert.AreEqual(generation, _game.Graph.Value.DataHandle.Generation, "published too early");
            Assert.AreEqual(21 * Step, _game.Position(agent).z - before, 0.1f, "agents drive on with the old graph");

            gate.Set();
            var zones = new List<int>();
            for (int i = 0; i < 2000 && (zones.Count == 0 || zones[zones.Count - 1] < 3); i++)
            {
                Thread.Sleep(1);
                _game.Run(1);
                if (zones.Count == 0 || zones[zones.Count - 1] != _game.Graph.Value.Zones.Length) zones.Add(_game.Graph.Value.Zones.Length);
            }
            CollectionAssert.IsSubsetOf(new[] { 2, 3 }, zones);
            Assert.AreEqual(generation + 2, _game.Graph.Value.DataHandle.Generation);
        }

        [Test]
        public void WorldMayEndDuringABuild()
        {
            using var gate = new ManualResetEventSlim(false);
            BlockingJob.Gate = gate;
            _game.Builder.BuildDependency = new BlockingJob().Schedule();
            _game.AddRoad(1, TwoWay, FarAway);
            _game.Step();
            Assert.IsTrue(_game.Builder.IsBuilding);
            gate.Set();
            _game.World.Dispose();
            _game.Profiles.Dispose();
            _game = new AgentWorld();
        }

        [Test]
        public void EditorWorld_ShowsAnEditInOneUpdate()
        {
            using var world = new World("editor test", WorldFlags.Editor);
            RoadBuilderTests.AddRoadEntity(world.EntityManager, _game.Profiles, 1, FarAway);
            var build = world.GetOrCreateSystem<ZoneGraphBuildSystem>();
            var publish = world.GetOrCreateSystem<ZoneGraphPublishSystem>();
            build.Update(world.Unmanaged);
            publish.Update(world.Unmanaged);
            Assert.AreEqual(1, world.EntityManager.GetComponentData<ZoneGraphDataSource>(publish).Graph.Regions[0].Storage.Value.Zones.Length);
        }

        /* In a chunk of its own: only a build that looks at all roads can tell which of the two stays. */
        [Test]
        public void EditorWorld_ReportsADoubleIdInOneUpdate()
        {
            using var world = new World("editor test", WorldFlags.Editor);
            RoadBuilderTests.AddRoadEntity(world.EntityManager, _game.Profiles, 1, FarAway);
            var build = world.GetOrCreateSystem<ZoneGraphBuildSystem>();
            var publish = world.GetOrCreateSystem<ZoneGraphPublishSystem>();
            build.Update(world.Unmanaged);
            publish.Update(world.Unmanaged);
            var road = RoadBuilderTests.AddRoadEntity(world.EntityManager, _game.Profiles, 1, FarAway);
            world.EntityManager.AddComponent<LocalTransform>(road);
            UnityEngine.TestTools.LogAssert.Expect(UnityEngine.LogType.Error, new System.Text.RegularExpressions.Regex("same id"));
            build.Update(world.Unmanaged);
        }

        [Test]
        public void ReplacedGraph_IsFreed()
        {
            _game.AddRoad(5, OneWay, FarAway);
            _game.Build();
            var old = _game.Regions.Regions[0].Storage;
            Assert.AreEqual(1, old.Value.Zones.Length);
            _game.AddRoad(6, OneWay, FarAway);
            _game.Build();
            Assert.Throws<InvalidOperationException>(() => old.Value.Zones.Length.ToString());
        }

        /* Roads with lower ids come and go, which moves all lanes to other indices, in the middle of paths and at their ends. */
        [Test]
        public void AgentsOnUnchangedRoads_MoveExactlyAsWithoutRebuilds()
        {
            using var quiet = new AgentWorld();
            var agents = new List<(Entity rebuilt, Entity quiet)>();
            foreach (var game in new[] { _game, quiet })
            {
                // a tree of roads with choices, a ring and a dead end
                game.AddRoad(1000, TwoWay, new float3(0, 0, 0), new float3(0, 0, 13));
                game.AddRoad(1001, TwoWay, new float3(0, 0, 13), new float3(9, 0, 20), new float3(11, 0, 29));
                game.AddRoad(1002, TwoWay, new float3(0, 0, 13), new float3(-9, 0, 20), new float3(-11, 0, 29));
                game.AddRoad(1003, OneWay, true, 0, new float3(50, 0, 0), new float3(50, 0, 17), new float3(67, 0, 17), new float3(67, 0, 0), new float3(50, 0, 0));
                game.AddRoad(1004, OneWay, new float3(100, 0, 0), new float3(100, 0, 30));
                game.Build();
            }
            var starts = new[] { new float3(1.5f, 0, 1), new float3(-1.5f, 0, 12), new float3(9, 0, 20), new float3(-9, 0, 20), new float3(50, 0, 3), new float3(100, 0, 5) };
            for (uint i = 0; i < starts.Length; i++)
            {
                (Entity, Entity) pair = (_game.AddAgent(starts[i]), quiet.AddAgent(starts[i]));
                _game.Entities.SetComponentData(pair.Item1, new ZoneGraphAgentRandom { Value = Random.CreateFromIndex(i) });
                quiet.Entities.SetComponentData(pair.Item2, new ZoneGraphAgentRandom { Value = Random.CreateFromIndex(i) });
                agents.Add(pair);
            }
            var extra = new List<Entity>();
            uint first = _game.Graph.Value.DataHandle.Generation;
            for (int frame = 0; frame < 300; frame++)
            {
                if (frame % 3 == 0)
                {
                    if (extra.Count < 5) extra.Add(_game.AddRoad((ulong)frame + 1, TwoWay, FarAway));
                    else
                    {
                        _game.Entities.DestroyEntity(extra[0]);
                        extra.RemoveAt(0);
                    }
                    _game.Build();
                }
                _game.Run(1);
                quiet.Run(1);
                foreach (var (a, b) in agents)
                {
                    Assert.AreEqual(quiet.Position(b), _game.Position(a), $"frame {frame}");
                    Assert.AreEqual(quiet.Key(b), _game.Key(a));
                }
            }
            Assert.That(_game.Graph.Value.DataHandle.Generation, Is.GreaterThan(first + 90), "test setup");
        }

        [Test]
        public void RoadAtADeadEnd_WakesTheWaitingAgent()
        {
            var agent = OnRoad(new float3(0, 0, 0), new float3(0, 0, 10));
            _game.Run(40);
            Assert.AreEqual(10f, _game.Position(agent).z, 0.05f, "test setup");
            _game.AddRoad(1, OneWay, new float3(0, 0, 10), new float3(0, 0, 60));
            _game.Build();
            _game.Run(20);
            Assert.That(_game.Position(agent).z, Is.GreaterThan(20f));
            Assert.AreEqual(1ul, _game.Key(agent).Road);
        }

        [Test]
        public void RemovedLane_NeverLeadsToTheOppositeOne()
        {
            var road = _game.AddRoad(1000, TwoWay, new float3(0, 0, 0), new float3(0, 0, 100));
            _game.Build();
            var agent = _game.AddAgent(new float3(1.5f, 0, 0));
            _game.Run(10);
            var stop = _game.Position(agent);
            Assert.AreEqual(1.5f, stop.x, 0.01f, "test setup");

            _game.SetLanes(road, new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.None), Backward }); // the other lane stays where it is
            AssertStands(agent, stop);
            _game.AddRoad(1, OneWay, FarAway); // and stays lost through later rebuilds
            AssertStands(agent, stop);
            _game.SetLanes(road, TwoWay);
            _game.Build();
            _game.Run(20);
            Assert.IsFalse(_game.IsLost(agent));
            Assert.That(_game.Position(agent).z, Is.GreaterThan(stop.z + 10f), "the agent does not drive on");
            Assert.AreEqual(1.5f, _game.Position(agent).x, 0.05f);
        }

        [Test]
        public void ReversedRing_DoesNotTurnTheAgentRound()
        {
            var corners = new[] { new float3(0, 0, 0), new float3(0, 0, 20), new float3(20, 0, 20), new float3(20, 0, 0), new float3(0, 0, 0) };
            var road = _game.AddRoad(1000, OneWay, true, 0, corners);
            _game.Build();
            var agent = _game.AddAgent(new float3(0, 0, 5));
            _game.Run(5);
            var key = _game.Key(agent);
            var stop = _game.Position(agent);
            _game.SetLanes(road, OneWayBack);
            _game.Build();
            Assert.AreEqual(0, ZoneGraphQuery.FindLane(ref _game.Graph.Value, key), "test setup: the lane keeps its key");
            AssertStands(agent, stop);
        }

        [Test]
        public void RemovedCarLane_DoesNotPutTheCarOnThePavement([Values] bool otherCarLane)
        {
            var car = ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, Car);
            var pavement = ZoneGraphTestBuilder.Lane(2f, ZoneLaneDirection.Forward, Pedestrian);
            var gone = _game.AddRoad(1000, new[] { car }, false, Downtown, new float3(0, 0, 0), new float3(0, 0, 100));
            _game.AddRoad(1001, new[] { pavement }, false, Downtown, new float3(2.5f, 0, 0), new float3(2.5f, 0, 100));
            if (otherCarLane) _game.AddRoad(1002, new[] { car }, false, Downtown, new float3(-3, 0, 0), new float3(-3, 0, 100));
            _game.Build();
            var agent = _game.AddAgent(new float3(0, 0, 0));
            _game.Run(10);
            Assert.AreEqual(1000ul, _game.Key(agent).Road, "test setup");
            var stop = _game.Position(agent);
            _game.Entities.DestroyEntity(gone);
            if (!otherCarLane)
            {
                AssertStands(agent, stop);
                _game.Entities.SetComponentEnabled<LaneLost>(agent, false); // the game allows any lane
                _game.Run(5);
                Assert.AreEqual(1001ul, _game.Key(agent).Road);
                return;
            }
            _game.Build();
            Assert.AreEqual(1002ul, _game.Key(agent).Road);
            RunWithoutJumps(agent, 30);
            Assert.AreEqual(-3f, _game.Position(agent).x, 0.05f);
        }

        [Test]
        public void MovedRoad_IsFollowedWithoutAJump()
        {
            var road = _game.AddRoad(1000, OneWay, new float3(0, 0, 0), new float3(0, 0, 100));
            _game.Build();
            var agent = _game.AddAgent(new float3(0, 0, 0));
            _game.Run(10);
            _game.SetPoints(road, new float3(2, 0, 0), new float3(2, 0, 100));
            _game.Build();
            RunWithoutJumps(agent, 30);
            Assert.AreEqual(2f, _game.Position(agent).x, 0.05f);
        }

        [Test]
        public void RemovedLink_IsNotUsed()
        {
            var agent = OnRoad(new float3(0, 0, 0), new float3(0, 0, 20));
            var next = _game.AddRoad(1001, OneWay, new float3(0, 0, 20), new float3(0, 0, 60));
            _game.Build();
            _game.Run(10); // 1001 is chosen
            _game.SetPoints(next, new float3(0, 0, 25), new float3(0, 0, 60));
            _game.Build();
            RunWithoutJumps(agent, 40);
            Assert.AreEqual(20f, _game.Position(agent).z, 0.05f);
        }

        [Test]
        public void JointBehindTheAgent_DoesNotSendItBack()
        {
            var first = _game.AddRoad(1000, OneWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var second = _game.AddRoad(1001, OneWay, new float3(0, 0, 50), new float3(0, 0, 100));
            _game.Build();
            var agent = _game.AddAgent(new float3(0, 0, 46.5f));
            _game.Run(3); // to about 48.6
            Assert.AreEqual(1000ul, _game.Key(agent).Road, "test setup");
            _game.SetPoints(first, new float3(0, 0, 0), new float3(0, 0, 47));
            _game.SetPoints(second, new float3(0, 0, 47), new float3(0, 0, 100));
            _game.Build();
            Assert.AreEqual(1001ul, _game.Key(agent).Road);
            for (int i = 0; i < 10; i++)
            {
                float before = _game.Position(agent).z;
                _game.Run(1);
                Assert.That(_game.Position(agent).z, Is.GreaterThan(before));
            }
        }

        [Test]
        public void LostAgent_SearchesInTheDirectionOfItsLane_NotOfItsBody()
        {
            var road = _game.AddRoad(1000, TwoWay, new float3(0, 0, 0), new float3(0, 0, 100));
            _game.Build();
            var agent = _game.AddAgent(new float3(1.5f, 0, 10));
            _game.Run(5);
            var transform = _game.Entities.GetComponentData<LocalTransform>(agent);
            transform.Rotation = quaternion.LookRotation(math.back(), math.up());
            _game.Entities.SetComponentData(agent, transform);
            _game.SetLanes(road, new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.None), Backward });
            AssertStands(agent, transform.Position);
            _game.SetLanes(road, TwoWay);
            _game.Build();
            _game.Run(20);
            Assert.That(_game.Position(agent).z, Is.GreaterThan(transform.Position.z + 10f));
        }

        /* A job of the last frames still reads the old graph while the new one is published: it must neither wait nor find freed memory. */
        [Test]
        public void Publishing_KeepsTheOldGraphForRunningJobs()
        {
            OnRoad(new float3(0, 0, 0), new float3(0, 0, 100));
            _game.Run(3);
            uint old = _game.Graph.Value.DataHandle.Generation;
            using var gate = new ManualResetEventSlim(false);
            SlowReaderSystem.Gate = gate;
            SlowReaderSystem.SeenGeneration = 0;
            SlowReaderSystem.TimedOut = false;
            var reader = _game.World.GetOrCreateSystem<SlowReaderSystem>();
            _game.AddRoad(1, OneWay, FarAway);
            reader.Update(_game.World.Unmanaged); // last, because creating entities waits for all jobs
            for (int i = 0; i < 1000 && _game.Published == old; i++)
            {
                _game.Step();
                Thread.Sleep(1);
            }
            Assert.AreNotEqual(old, _game.Published, "not published");
            Assert.AreEqual(0, SlowReaderSystem.SeenGeneration, "the main thread waited for the reader");
            Assert.IsFalse(SlowReaderSystem.TimedOut);
            Thread.Sleep(50); // time for a wrongly scheduled job to free the graph
            gate.Set();
            _game.Entities.CompleteAllTrackedJobs();
            Assert.AreEqual(old, SlowReaderSystem.SeenGeneration);
        }

        [Test]
        public void RoadsWithTheSameId_TakeOverFromEachOther()
        {
            LogAssert.ignoreFailingMessages = true; // reports the double id
            var a = _game.AddRoad(7, OneWay, new float3(0, 0, 0), new float3(0, 0, 50));
            var b = _game.AddRoad(7, TwoWay, FarAway);
            _game.AddRoad(8, OneWay, FarAway);
            _game.Build();
            bool firstWins = _game.Graph.Value.Zones[0].LanesEnd == 1;
            _game.Entities.DestroyEntity(firstWins ? a : b);
            _game.Build();
            Assert.AreEqual(2, _game.Graph.Value.Zones.Length);
            Assert.AreEqual(firstWins ? 2 : 1, _game.Graph.Value.Zones[0].LanesEnd);
        }

        /* A field missing in the hash would make an edit never appear. */
        [Test]
        public void EveryRoadFieldAndSetting_CountsAsAChange()
        {
            var road = new ZoneRoad { Id = 1 };
            var point = new ZoneRoadPoint { Up = math.up() };
            var lane = Forward;
            var settings = ZoneGraphBuildSettings.Default;
            uint2 Hash()
            {
                using var set = new ZoneRoadSet(Allocator.Temp);
                using var points = new NativeArray<ZoneRoadPoint>(new[] { point, new ZoneRoadPoint { Position = new float3(0, 0, 9), Up = math.up(), Id = 1 } }, Allocator.Temp);
                set.Add(road.Id, road.Type, road.IsClosed, road.Tags, points, ref _game.Profiles.GetProfile(new[] { lane }).Value);
                return set.Hash(0, settings);
            }
            var seen = new HashSet<uint2> { Hash() };
            var changes = new Action[]
            {
                () => road.Id = 2, () => road.Type = ZoneShapeType.Polygon, () => road.IsClosed = true, () => road.Tags = new ZoneGraphTagMask(1),
                () => point.Position.x = 1, () => point.HandleIn.y = 1, () => point.HandleOut.z = 1, () => point.Up = math.right(), () => point.Id = 5, () => point.Path = 1,
                () => lane._width = 2, () => lane._direction = ZoneLaneDirection.Backward, () => lane._tags = new ZoneGraphTagMask(4), () => lane._id = 9,
                () => settings.ConnectionTolerance = 0.1f, () => settings.LaneSimplificationTolerance = 0.1f, () => settings.TessellationTolerance = 0.1f,
                () => settings.LaneConnectionMask = new ZoneGraphTagMask(1),
            };
            for (int i = 0; i < changes.Length; i++)
            {
                changes[i]();
                Assert.IsTrue(seen.Add(Hash()), $"change {i} is ignored");
            }
        }

        [Test]
        public void DisabledAgent_KeepsItsLane()
        {
            var agent = OnRoad(new float3(0, 0, 0), new float3(0, 0, 100));
            _game.Run(10);
            var before = _game.Position(agent);
            _game.Entities.AddComponent<Disabled>(agent);
            for (ulong id = 1; id < 4; id++)
            {
                _game.AddRoad(id, OneWay, FarAway);
                _game.Build();
            }
            _game.Entities.RemoveComponent<Disabled>(agent);
            _game.Run(10);
            Assert.AreEqual(before.z + 10 * Step, _game.Position(agent).z, 0.05f);
        }

        private Entity OnRoad(params float3[] corners)
        {
            _game.AddRoad(1000, OneWay, corners);
            _game.Build();
            return _game.AddAgent(corners[0]);
        }

        /* Builds and runs a while: the agent is lost and does not move. */
        private void AssertStands(Entity agent, float3 position)
        {
            _game.Build();
            _game.Run(10);
            Assert.IsTrue(_game.IsLost(agent), "not marked as lost");
            Assert.IsFalse(_game.Lane(agent).LaneHandle.IsValid());
            Assert.AreEqual(position, _game.Position(agent));
            Assert.AreEqual(0f, _game.Entities.GetComponentData<MoveTarget>(agent).DesiredSpeed);
        }

        private void RunWithoutJumps(Entity agent, int frames)
        {
            for (int i = 0; i < frames; i++)
            {
                var before = _game.Position(agent);
                _game.Run(1);
                Assert.That(math.distance(before, _game.Position(agent)), Is.LessThanOrEqualTo(Step * 2.01f), "the agent jumped");
            }
        }

        private struct BlockingJob : IJob
        {
            public const int LimitMilliseconds = 5000;
            public static ManualResetEventSlim Gate;
            public void Execute() => Gate.Wait(LimitMilliseconds);
        }
    }

    /* Reads the graph in a job that lasts until the test opens the gate. */
    [DisableAutoCreation]
    internal partial struct SlowReaderSystem : ISystem
    {
        public static ManualResetEventSlim Gate;
        public static uint SeenGeneration;
        public static bool TimedOut;

        private struct ReadJob : IJob
        {
            public ZoneGraph Graph;

            public void Execute()
            {
                TimedOut = !Gate.Wait(5000);
                SeenGeneration = Graph.Version;
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            state.Dependency = new ReadJob { Graph = SystemAPI.GetSingleton<ZoneGraphDataSource>().Graph }.Schedule(state.Dependency);
            JobHandle.ScheduleBatchedJobs();
        }
    }
}
