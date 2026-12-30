using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using Data;
using NUnit.Framework;
using Runtime;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.TestTools;
using ZoneGraphTestSupport;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTests
{
    /* The graph as a table of regions: an edit touches only the regions it must, and nobody can see the borders. */
    public class RegionTests
    {
        private const float RegionSize = 50f;
        private static readonly ZoneLaneDesc Forward = ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward);
        private static readonly ZoneLaneDesc Backward = ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Backward);
        private static readonly ZoneLaneDesc[] OneWay = { Forward }, TwoWay = { Forward, Backward };

        private AgentWorld _game;
        private int _geometriesBefore, _blobsBefore;
        private EntityManager Entities => _game.Entities;

        [SetUp]
        public void SetUp()
        {
            _geometriesBefore = RoadGeometry.LiveCount;
            _blobsBefore = ZoneGraph.LiveBlobCount;
            AgentWorld.RegionSize = RegionSize;
            _game = new AgentWorld();
        }

        [TearDown]
        public void TearDown()
        {
            _game.Dispose();
            AgentWorld.RegionSize = ZoneGraphBuildSettings.DefaultRegionSize;
            Assert.AreEqual(_geometriesBefore, RoadGeometry.LiveCount, "lane geometry leaked or freed twice");
            Assert.AreEqual(_blobsBefore, ZoneGraph.LiveBlobCount, "graph blobs leaked or freed twice");
        }

        /* A straight chain of roads of 40 m along x. */
        private Entity[] AddChain(int count, float z = 0f, ulong firstId = 1000)
        {
            var roads = new Entity[count];
            for (int i = 0; i < count; i++) roads[i] = _game.AddRoad(firstId + (ulong)i, TwoWay, new float3(i * 40, 0, z), new float3(i * 40 + 40, 0, z));
            return roads;
        }

        private List<Entity> AddCity(int size)
        {
            using var builder = new ZoneGraphTestBuilder();
            ZoneGraphCityGenerator.AddCity(builder, size);
            var profiles = new Dictionary<string, ZoneLaneDesc[]>();
            var result = new List<Entity>();
            foreach (var road in builder.Roads.Roads)
            {
                var lanes = builder.Roads.Lanes.AsArray().GetSubArray(road.LanesBegin, road.LanesEnd - road.LanesBegin).ToArray();
                string key = string.Join("|", lanes.Select(lane => $"{lane._width} {lane._direction} {lane._tags.Mask}"));
                if (!profiles.TryGetValue(key, out var profile)) profiles.Add(key, profile = lanes);
                var entity = Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint));
                Entities.SetComponentData(entity, new ZoneRoad { Id = road.Id, Type = road.Type, Profile = _game.Profiles.GetProfile(profile) });
                Entities.GetBuffer<ZoneRoadPoint>(entity).AddRange(builder.Roads.Points.AsArray().GetSubArray(road.PointsBegin, road.PointsEnd - road.PointsBegin));
                result.Add(entity);
            }
            return result;
        }

        private ZoneRegion[] CopyRegions()
        {
            var regions = _game.Regions.Regions;
            return Enumerable.Range(0, regions.Length).Select(i => regions[i]).ToArray();
        }

        /* All roads of the world built at once, without regions and without anything remembered. */
        private void AssertSameAsFullBuild(ZoneGraphBuildSettings? settings = null)
        {
            var used = settings ?? ZoneGraphBuildSettings.Default;
            using var set = new ZoneRoadSet(Allocator.TempJob);
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(Entities);
            using var roads = query.ToEntityArray(Allocator.Temp);
            foreach (var road in roads)
            {
                var data = Entities.GetComponentData<ZoneRoad>(road);
                if (data.Id == 0) continue;
                if (Entities.HasBuffer<ZoneJunctionEntry>(road)) set.AddJunction(data.Id, data.Tags, Entities.GetBuffer<ZoneJunctionEntry>(road, true).AsNativeArray());
                else if (data.Profile.IsCreated) set.Add(data.Id, data.Type, data.IsClosed, data.Tags, Entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), ref data.Profile.Value);
            }
            set.Prepare(used);
            using var expected = ZoneGraphBuilder.Build(set, used, new ZoneGraphDataHandle(0, 1));
            RoadBuilderTests.AssertSameGraph(ref expected.Value, ref _game.Graph.Value);
            AssertConsistent();
        }

        /* Every region is a leaf once, with its own bounds, inside all boxes above it. */
        private static void AssertTree(ZoneGraph graph)
        {
            var leaves = new HashSet<int>();
            for (int i = 0; i < graph.Tree.Length; i++)
            {
                var node = graph.Tree[i];
                if (node.Zone >= 0)
                {
                    Assert.IsTrue(leaves.Add(node.Zone), "a region is in the tree twice");
                    var bounds = graph.Regions[node.Zone].Storage.Value.Bounds;
                    Assert.IsTrue(math.all(bounds.Min == node.Min) && math.all(bounds.Max == node.Max), "old bounds in the tree");
                    Assert.AreEqual(i + 1, node.Skip);
                }
                for (int k = i + 1; k < node.Skip; k++)
                {
                    if (math.any(graph.Tree[k].Min < node.Min) || math.any(graph.Tree[k].Max > node.Max)) Assert.Fail("a node reaches out of its parent");
                }
            }
            for (int r = 0; r < graph.Regions.Length; r++) Assert.AreEqual(graph.Regions[r].Storage.IsCreated, leaves.Contains(r));
        }

        /* Lanes of each cell with their links, in the real order, by key: handles depend on the history. */
        private static SortedDictionary<string, string[]> DescribeCells(ZoneGraph graph)
        {
            var result = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
            var linked = new NativeList<ZoneGraphLinkedLane>(Allocator.Temp);
            for (int r = 0; r < graph.Regions.Length; r++)
            {
                if (!graph.Regions[r].Storage.IsCreated) continue;
                ref var storage = ref graph.Regions[r].Storage.Value;
                var lanes = new string[storage.Lanes.Length];
                for (int i = 0; i < lanes.Length; i++)
                {
                    ZoneGraphQuery.GetLinkedLanes(graph, new ZoneGraphLaneHandle(i, storage.DataHandle), ZoneLaneLinkType.All, ZoneLaneLinkFlags.All, ZoneLaneLinkFlags.None, linked);
                    lanes[i] = $"{storage.LaneKeys[i]} {storage.LaneHashes[i]}";
                    foreach (var link in linked) lanes[i] += $" | {link.Type} {link.Flags} {graph.GetKey(link.DestinationLaneHandle)}";
                }
                result.Add(graph.Regions[r].Cell.ToString(), lanes);
            }
            return result;
        }

        /* A world that starts with these roads has the same regions, link order included. */
        private void AssertSameAsFreshWorld(in ZoneGraphBuildSettings settings)
        {
            using var fresh = new AgentWorld();
            fresh.Entities.AddComponentData(fresh.Entities.CreateEntity(), settings);
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(Entities);
            using var roads = query.ToEntityArray(Allocator.Temp);
            foreach (var road in roads)
            {
                var copy = fresh.Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint));
                fresh.Entities.SetComponentData(copy, Entities.GetComponentData<ZoneRoad>(road));
                fresh.Entities.GetBuffer<ZoneRoadPoint>(copy).AddRange(Entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray());
                if (Entities.HasBuffer<ZoneJunctionEntry>(road)) fresh.Entities.AddBuffer<ZoneJunctionEntry>(copy).AddRange(Entities.GetBuffer<ZoneJunctionEntry>(road, true).AsNativeArray());
            }
            fresh.Build();
            var expected = DescribeCells(fresh.Regions);
            var actual = DescribeCells(_game.Regions);
            CollectionAssert.AreEqual(expected.Keys, actual.Keys);
            foreach (var cell in expected) CollectionAssert.AreEqual(cell.Value, actual[cell.Key]);
        }

        /* What a comparison by content cannot see: the table itself. */
        private void AssertConsistent()
        {
            var graph = _game.Regions;
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphDataSource>().WithOptions(EntityQueryOptions.IncludeSystems).Build(Entities);
            var roadRegions = query.GetSingleton<ZoneGraphDataSource>().RoadRegions.AsReadOnly();
            var linked = new NativeList<ZoneGraphLinkedLane>(Allocator.Temp);
            int zones = 0;
            var cells = new HashSet<int2>();
            for (int r = 0; r < graph.Regions.Length; r++)
            {
                var region = graph.Regions[r];
                Assert.AreEqual(region.Storage.IsCreated, region.Generation != 0);
                if (!region.Storage.IsCreated) continue;
                Assert.IsTrue(cells.Add(region.Cell), "two regions for one cell");
                Assert.AreEqual(new ZoneGraphDataHandle((uint)r, region.Generation), region.Storage.Value.DataHandle);
                Assert.That(region.Storage.Value.Zones.Length, Is.GreaterThan(0), "an empty region");
                zones += region.Storage.Value.Zones.Length;
                for (int i = 0; i < region.Storage.Value.Lanes.Length; i++)
                {
                    var lane = new ZoneGraphLaneHandle(i, region.Storage.Value.DataHandle);
                    Assert.IsTrue(graph.Contains(lane));
                    Assert.IsTrue(ZoneGraphQuery.FindLane(graph, roadRegions, graph.GetKey(lane), out var found) && found == lane, "not found by its key");
                    ZoneGraphQuery.GetLinkedLanes(graph, lane, ZoneLaneLinkType.Incoming | ZoneLaneLinkType.Outgoing, ZoneLaneLinkFlags.None, ZoneLaneLinkFlags.None, linked);
                    foreach (var link in linked)
                    {
                        Assert.IsTrue(graph.Contains(link.DestinationLaneHandle));
                        var reverse = link.Type == ZoneLaneLinkType.Incoming ? ZoneLaneLinkType.Outgoing : ZoneLaneLinkType.Incoming;
                        Assert.IsTrue(ZoneGraphQuery.HasLink(graph, lane, link.DestinationLaneHandle, link.Type));
                        Assert.IsTrue(ZoneGraphQuery.HasLink(graph, link.DestinationLaneHandle, lane, reverse), "a link in one direction only");
                    }
                }
            }
            using var known = query.GetSingleton<ZoneGraphDataSource>().RoadRegions.GetKeyArray(Allocator.Temp);
            Assert.AreEqual(zones, known.Length);
            AssertTree(graph);
        }

        [Test]
        public void Edit_KeepsAllOtherRegions()
        {
            var roads = AddCity(12);
            _game.Build();
            AssertSameAsFullBuild();
            var before = CopyRegions();
            Assert.That(before.Length, Is.GreaterThan(100), "test setup");

            var buffer = Entities.GetBuffer<ZoneRoadPoint>(roads[roads.Count / 2]);
            float3 place = buffer[0].Position;
            var point = buffer[1];
            point.Position.y += 0.05f;
            buffer[1] = point;
            _game.Build();
            Assert.AreEqual(1, _game.Builder.SampledRoadCount);
            Assert.AreEqual(1, _game.Builder.BuiltRegionCount);
            var after = CopyRegions();
            Assert.AreEqual(before.Length, after.Length);
            int built = 0, changedBorders = 0;
            for (int i = 0; i < before.Length; i++)
            {
                if (after[i].BorderGeneration != before[i].BorderGeneration)
                {
                    changedBorders++;
                    Assert.That(math.distance(((float2)after[i].Cell + 0.5f) * RegionSize, place.xz), Is.LessThan(3 * RegionSize), "a border far away changed");
                }
                else Assert.IsTrue(after[i].Border == before[i].Border);
                if (after[i].Generation != before[i].Generation) built++;
                else Assert.IsTrue(after[i].Storage == before[i].Storage, "same generation, but another storage");
            }
            Assert.AreEqual(1, built);
            Assert.That(changedBorders, Is.InRange(2, 9));
            AssertSameAsFullBuild();
        }

        [Test]
        public void SnappedNeighbours_AreBuiltAgainInTheirRegions()
        {
            // the ends of a and b nearly meet, on both sides of the border at x = 50
            var a = _game.AddRoad(1, TwoWay, new float3(10, 0, 0), new float3(50, 0, 0));
            _game.AddRoad(2, TwoWay, new float3(50.1f, 0, 0), new float3(95, 0, 0));
            _game.AddRoad(3, TwoWay, new float3(95.2f, 0, 0), new float3(140, 0, 0));
            _game.AddRoad(4, TwoWay, new float3(10, 0, 300), new float3(50, 0, 300));
            _game.Build();
            AssertSameAsFullBuild();
            _game.SetPoints(a, new float3(10, 0, 0), new float3(50.05f, 0, 0));
            _game.Build();
            Assert.AreEqual(2, _game.Builder.SampledRoadCount, "a, and b because it is snapped to a");
            AssertSameAsFullBuild();
            // a takes b away from another end that b was snapped to: a chain of three
            _game.AddRoad(5, TwoWay, new float3(10, 1, 0), new float3(50.12f, 0.02f, 0));
            _game.Build();
            Assert.AreEqual(3, _game.Builder.SampledRoadCount);
            AssertSameAsFullBuild();
            _game.SetPoints(a, new float3(10, 0, 0), new float3(40, 0, 0));
            _game.Build();
            AssertSameAsFullBuild();
            Entities.DestroyEntity(a);
            _game.Build();
            Assert.AreEqual(0, _game.Builder.SampledRoadCount);
            AssertSameAsFullBuild();
        }

        [Test]
        public void EmptyRegion_IsUsedAgain_AndOldHandlesStayInvalid()
        {
            var roads = AddChain(4);
            _game.SetPoints(roads[3], new float3(120, 0, 0), new float3(195, 0, 0)); // alone in its region
            _game.Build();
            int regionOfLast = (int)Handle(1003).DataHandle.Index;
            var oldHandle = Handle(1003);
            Entities.DestroyEntity(roads[3]);
            _game.Build();
            Assert.IsFalse(_game.Regions.Regions[regionOfLast].Storage.IsCreated);
            Assert.IsFalse(_game.Regions.Contains(oldHandle));
            AssertSameAsFullBuild();

            _game.AddRoad(1, TwoWay, new float3(-300, 0, 0), new float3(-260, 0, 0));
            _game.Build();
            Assert.AreEqual(regionOfLast, (int)Handle(1).DataHandle.Index, "the free place is not used");
            Assert.IsFalse(_game.Regions.Contains(oldHandle));
            AssertSameAsFullBuild();

            // the road moves to another region while a neighbour stays linked to its old one
            _game.SetPoints(roads[2], new float3(500, 0, 0), new float3(540, 0, 0));
            _game.AddRoad(2, TwoWay, new float3(-600, 0, 0), new float3(-560, 0, 0));
            _game.Build();
            AssertSameAsFullBuild();
            for (int i = 0; i < 20; i++)
            {
                _game.SetPoints(roads[i % 3], new float3(i * 100, 0, 200), new float3(i * 100 + 40, 0, 200));
                _game.Build();
                AssertSameAsFullBuild();
            }
            Assert.That(_game.Regions.Regions.Length, Is.LessThan(9), "free places pile up");
        }

        private ZoneGraphLaneHandle Handle(ulong road)
        {
            var graph = _game.Regions;
            for (int r = 0; r < graph.Regions.Length; r++)
            {
                if (!graph.Regions[r].Storage.IsCreated) continue;
                ref var storage = ref graph.Regions[r].Storage.Value;
                for (int i = 0; i < storage.Lanes.Length; i++)
                {
                    if (storage.LaneKeys[i].Road == road) return new ZoneGraphLaneHandle(i, storage.DataHandle);
                }
            }
            throw new KeyNotFoundException();
        }

        private struct Marker : IComponentData { }

        /* Everything that can happen to road entities between two builds: chunks change, disappear and appear, with or without a change of the road. */
        [Test]
        public void RandomChangesOfEntities_GiveTheSameGraphAsAFullBuild([Values(1u, 2u, 3u)] uint seed)
        {
            var random = new Random(seed);
            var roads = new List<Entity>();
            ulong nextId = 1;
            float3 Corner() => new float3(random.NextInt(8) * 25, 0, random.NextInt(8) * 25) + random.NextFloat3(-0.15f, 0.15f); // ends that snap or not
            float3[] Corners()
            {
                float3 from = Corner();
                return new[] { from, random.NextInt(12) == 0 ? from : Corner() };
            }
            for (int step = 0; step < 400; step++)
            {
                int pick = roads.Count > 0 ? random.NextInt(roads.Count) : 0;
                switch (roads.Count < 30 ? 0 : random.NextInt(11))
                {
                    case 0: case 1: roads.Add(_game.AddRoad(nextId++, random.NextBool() ? OneWay : TwoWay, Corners())); break;
                    case 2: case 3:
                        Entities.DestroyEntity(roads[pick]);
                        roads.RemoveAt(pick);
                        break;
                    case 4: _game.SetPoints(roads[pick], Corners()); break;
                    case 5:
                        if (Entities.HasComponent<Marker>(roads[pick])) Entities.RemoveComponent<Marker>(roads[pick]);
                        else Entities.AddComponent<Marker>(roads[pick]);
                        break;
                    case 6: if (!Entities.HasComponent<Disabled>(roads[pick])) Entities.AddComponent<Disabled>(roads[pick]); break;
                    case 7: foreach (var road in roads) Entities.RemoveComponent<Disabled>(road); break;
                    case 8: Change(roads[pick], (ref ZoneRoad road) => road.Id = nextId++); break;
                    case 9: Change(roads[pick], (ref ZoneRoad road) => road.Profile = road.Profile.IsCreated ? default : _game.Profiles.GetProfile(TwoWay)); break;
                    case 10: // two roads swap their ids
                        var a = Entities.GetComponentData<ZoneRoad>(roads[0]);
                        var b = Entities.GetComponentData<ZoneRoad>(roads[pick]);
                        (a.Id, b.Id) = (b.Id, a.Id);
                        Entities.SetComponentData(roads[0], a);
                        Entities.SetComponentData(roads[pick], pick == 0 ? a : b);
                        break;
                }
                if (random.NextInt(3) == 0) continue;
                _game.Build();
                AssertSameAsFullBuild();
            }
        }

        /* Junctions, polygons and closed roads too, far from the origin, with regions of any size, and with builds that run while roads change. */
        [Test]
        public void RandomChangesOfAllKinds_GiveTheSameGraphAsAFreshStart([Values(0, 1, 2, 3, 4, 5)] int variant)
        {
            float[] sizes = { 30f, 50f, 0f, 3f, 128f, 17.3f }, offsets = { 0f, 20000f, 0f, -5000f, 0f, -20000f }, snaps = { 0.25f, 1f, 0.05f, 3f, 0.25f, 0.5f };
            var random = new Random((uint)variant * 7919 + 1);
            float offset = offsets[variant], snap = snaps[variant];
            var settings = ZoneGraphBuildSettings.Default;
            settings.SourceId = 1;
            settings.RegionSize = sizes[variant];
            settings.SnapDistance = snap;
            Entities.AddComponentData(Entities.CreateEntity(), settings);
            var roads = new List<Entity>();
            ulong nextId = 1;
            int checks = 0;

            float3 Corner() => new float3(offset, 0, offset) + new float3(random.NextInt(7) * 25, 0, random.NextInt(7) * 25) + random.NextFloat3(-snap * 0.7f, snap * 0.7f);

            void Draw(Entity road)
            {
                var data = Entities.GetComponentData<ZoneRoad>(road);
                if (data.Type == ZoneShapeType.Junction)
                {
                    var entries = Entities.GetBuffer<ZoneJunctionEntry>(road);
                    entries.Clear();
                    float3 center = Corner();
                    int count = random.NextInt(2, 5);
                    for (int i = 0; i < count; i++)
                    {
                        entries.Add(new ZoneJunctionEntry
                        {
                            Position = math.lerp(center, Corner(), 0.2f), Forward = random.NextFloat3Direction() * new float3(1, 0, 1), Up = math.up(),
                            Profile = _game.Profiles.GetProfile(random.NextBool() ? OneWay : TwoWay), ReverseProfile = random.NextBool(), Id = (ushort)i,
                        });
                    }
                    return;
                }
                var points = Entities.GetBuffer<ZoneRoadPoint>(road);
                points.Clear();
                for (int path = 0; path < (data.Type == ZoneShapeType.Polygon ? 2 : 1); path++)
                {
                    int count = data.IsClosed ? 3 : random.NextInt(2, 4);
                    for (int i = 0; i < count; i++)
                    {
                        points.Add(new ZoneRoadPoint
                        {
                            Position = Corner(), Up = math.up(), Path = (ushort)path, Id = (ushort)(i == 0 ? 0 : i == count - 1 ? 1 : i + 1),
                            HandleOut = random.NextInt(4) == 0 ? random.NextFloat3Direction() * 5f : float3.zero,
                        });
                    }
                }
            }

            for (int step = 0; step < 250; step++)
            {
                int pick = roads.Count > 0 ? random.NextInt(roads.Count) : 0;
                switch (roads.Count < 25 ? 0 : random.NextInt(10))
                {
                    case 0: case 1:
                        int kind = random.NextInt(10);
                        var road = Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint));
                        if (kind < 3) Entities.AddBuffer<ZoneJunctionEntry>(road);
                        Entities.SetComponentData(road, new ZoneRoad
                        {
                            Id = nextId++, IsClosed = kind == 3, Type = kind < 3 ? ZoneShapeType.Junction : kind == 4 ? ZoneShapeType.Polygon : ZoneShapeType.Spline,
                            Profile = kind < 3 ? default : _game.Profiles.GetProfile(random.NextBool() ? OneWay : TwoWay),
                        });
                        Draw(road);
                        roads.Add(road);
                        break;
                    case 2: case 3:
                        Entities.DestroyEntity(roads[pick]);
                        roads.RemoveAt(pick);
                        break;
                    case 4: case 5: Draw(roads[pick]); break;
                    case 6: if (!Entities.HasComponent<Disabled>(roads[pick])) Entities.AddComponent<Disabled>(roads[pick]); break;
                    case 7: foreach (var other in roads) Entities.RemoveComponent<Disabled>(other); break;
                    case 8: Change(roads[pick], (ref ZoneRoad data) => data.Id = nextId++); break;
                    case 9: Change(roads[pick], (ref ZoneRoad data) => data.Tags = new ZoneGraphTagMask(random.NextUInt(8))); break;
                }
                if (random.NextBool())
                {
                    _game.Step(); // the build may still run when the next road changes
                    if (random.NextInt(3) != 0) continue;
                }
                _game.Build();
                AssertSameAsFullBuild(settings);
                if (++checks % 7 == 0) AssertSameAsFreshWorld(settings);
            }
        }

        [Test]
        public void SettingsThatAreNoNumbers_DoNotRebuildForEver()
        {
            var settings = ZoneGraphBuildSettings.Default;
            settings.SourceId = 1;
            settings.SnapAngle = float.NaN;
            Entities.AddComponentData(Entities.CreateEntity(), settings);
            AddChain(3);
            _game.Build();
            uint version = _game.Regions.Version;
            for (int i = 0; i < 20; i++) _game.Step();
            _game.Build();
            Assert.AreEqual(version, _game.Regions.Version);
        }

        private delegate void Edit(ref ZoneRoad road);

        private void Change(Entity entity, Edit edit)
        {
            var road = Entities.GetComponentData<ZoneRoad>(entity);
            edit(ref road);
            Entities.SetComponentData(entity, road);
        }

        [Test]
        public void EditedBakedRoad_SurvivesItsScene([Values] bool sceneIsLoadedAgainAtOnce)
        {
            const ulong id = (1ul << 63) | 5;
            var baked = _game.AddRoad(id, OneWay, new float3(0, 0, 0), new float3(0, 0, 40));
            _game.AddRoad((1ul << 63) | 6, OneWay, new float3(20, 0, 0), new float3(20, 0, 40));
            _game.Build();
            var road = baked;
            using (var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(new float3(0, 0, 0), new float3(0, 0, 60)), Allocator.Temp))
                ZoneGraphRoads.SetPoints(Entities, ref road, points);
            _game.Build();
            float Length() => _game.Graph.Value.LanePoints[_game.Graph.Value.Lanes[ZoneGraphQuery.FindLane(ref _game.Graph.Value, new LaneKey { Road = id, StartEntry = 0, EndEntry = 1 })].PointsEnd - 1].z;
            Assert.AreEqual(60f, Length(), 0.01f);
            Entities.DestroyEntity(baked);
            if (sceneIsLoadedAgainAtOnce) _game.AddRoad(id, OneWay, new float3(0, 0, 0), new float3(0, 0, 40));
            _game.Build();
            Assert.AreEqual(2, _game.Graph.Value.Zones.Length);
            Assert.AreEqual(60f, Length(), 0.01f);
            AssertConsistent();
        }

        [Test]
        public void LoadingAnOlderGame_BringsBackTheBakedRoad()
        {
            const ulong id = (1ul << 63) | 5;
            var road = _game.AddRoad(id, OneWay, new float3(0, 0, 0), new float3(0, 0, 40));
            _game.Build();
            using var stream = new MemoryStream();
            ZoneGraphSave.Write(Entities, new BinaryWriter(stream));
            ZoneGraphRoads.Destroy(Entities, road);
            _game.Build();
            Assert.AreEqual(0, _game.Graph.Value.Zones.Length);
            stream.Position = 0;
            ZoneGraphSave.Read(_game.World, new BinaryReader(stream));
            Assert.AreEqual(1, _game.Graph.Value.Zones.Length);
            AssertConsistent();
        }

        [Test]
        public void DoubleId_IsReported_AndEitherRoadMayGo([Values] bool firstGoes, [Values] bool inOwnChunk)
        {
            var a = _game.AddRoad(7, OneWay, new float3(0, 0, 0), new float3(0, 0, 40));
            _game.Build();
            LogAssert.ignoreFailingMessages = true;
            var b = _game.AddRoad(7, TwoWay, new float3(200, 0, 0), new float3(200, 0, 40));
            if (inOwnChunk) Entities.AddComponent<Marker>(b);
            LogAssert.Expect(LogType.Error, new Regex("same id"));
            _game.Build();
            Assert.AreEqual(1, _game.Graph.Value.Zones.Length);
            _game.AddRoad(8, OneWay, new float3(400, 0, 0), new float3(400, 0, 40));
            _game.Build();
            Assert.AreEqual(2, _game.Graph.Value.Zones.Length);
            Entities.DestroyEntity(firstGoes ? a : b);
            _game.Build();
            AssertSameAsFullBuild();
            Assert.AreEqual(firstGoes ? 3 : 2, _game.Graph.Value.Lanes.Length);
        }

        [Test]
        public void ChangedSettings_TakeEffectAtOnce()
        {
            AddCity(5);
            AddChain(5, 500);
            _game.Build();
            var settings = ZoneGraphBuildSettings.Default;
            settings.RegionSize = RegionSize;
            var entity = Entities.CreateEntity(typeof(ZoneGraphBuildSettings));
            Entities.SetComponentData(entity, settings);
            uint version = _game.Regions.Version;
            _game.Build();
            Assert.AreEqual(version, _game.Regions.Version, "the same settings from another asset are no reason to build");

            int last = _game.Regions.Regions.Length;
            foreach (float size in new[] { 100f, 0f, 20f, 128f })
            {
                settings.RegionSize = size;
                Entities.SetComponentData(entity, settings);
                _game.Build();
                Assert.AreNotEqual(last, _game.Regions.Regions.Length);
                last = _game.Regions.Regions.Length;
                if (size == 0f) Assert.AreEqual(1, last);
                AssertSameAsFullBuild(settings);
            }
            foreach (float distance in new[] { 0f, 1f })
            {
                settings.SnapDistance = distance;
                Entities.SetComponentData(entity, settings);
                _game.Build();
                AssertSameAsFullBuild(settings);
                _game.AddRoad(distance == 0f ? 1_000_001ul : 1_000_002ul, TwoWay, new float3(200.3f, 0, 500), new float3(230, 0, 500));
                _game.Build();
                AssertSameAsFullBuild(settings);
            }
        }

        /* A finished build waits to be published, and the world ends, or everything is wanted at once. */
        [Test]
        public void UnpublishedBuild_IsNeitherLostNorLeaked([Values] bool anotherIsRunning, [Values] bool worldEnds, [Values] bool publisherIsCreatedLast)
        {
            AgentWorld game = _game;
            World own = null;
            if (publisherIsCreatedLast)
            {
                own = new World("own");
                own.GetOrCreateSystem<ZoneGraphBuildSystem>();
            }
            var world = own ?? game.World;
            RoadBuilderTests.AddRoadEntity(world.EntityManager, game.Profiles, 1, new float3(0, 0, 0), new float3(0, 0, 40));
            ZoneGraphBuildSystem.CompleteBuild(world);
            var builder = world.GetExistingSystem<ZoneGraphBuildSystem>();
            ref var system = ref world.Unmanaged.GetUnsafeSystemRef<ZoneGraphBuildSystem>(builder);

            RoadBuilderTests.AddRoadEntity(world.EntityManager, game.Profiles, 2, new float3(100, 0, 0), new float3(100, 0, 40));
            builder.Update(world.Unmanaged); // starts
            for (int i = 0; i < 2000 && system.IsBuilding; i++)
            {
                Thread.Sleep(1);
                builder.Update(world.Unmanaged); // finishes, but nobody publishes
            }
            Assert.IsFalse(system.IsBuilding, "test setup");
            if (anotherIsRunning)
            {
                RoadBuilderTests.AddRoadEntity(world.EntityManager, game.Profiles, 3, new float3(200, 0, 0), new float3(200, 0, 40));
                for (int i = 0; i < 50; i++)
                {
                    builder.Update(world.Unmanaged);
                    Thread.Sleep(1);
                }
                Assert.IsTrue(system.IsBuilding, "finished although another one waits");
            }
            if (!worldEnds)
            {
                ZoneGraphBuildSystem.CompleteBuild(world);
                var graph = world.EntityManager.GetComponentData<ZoneGraphDataSource>(world.GetExistingSystem<ZoneGraphPublishSystem>()).Graph;
                int zones = 0;
                foreach (var region in graph.Regions) zones += region.Storage.IsCreated ? region.Storage.Value.Zones.Length : 0;
                Assert.AreEqual(anotherIsRunning ? 3 : 2, zones);
            }
            own?.Dispose(); // else the test ends the world
        }

        [Test]
        public void NearestLane_IsTheSameAsWithoutRegions()
        {
            AddCity(6);
            _game.Build();
            var graph = _game.Regions;
            Assert.That(graph.Regions.Length, Is.GreaterThan(20), "test setup");
            ref var flat = ref _game.Graph.Value;
            var random = new Random(5);
            int found = 0;
            for (int i = 0; i < 1500; i++)
            {
                // half of the points lie where lanes meet, so lanes of several regions are at exactly the same distance
                var lane = flat.Lanes[random.NextInt(flat.Lanes.Length)];
                float3 point = random.NextBool() ? flat.LanePoints[lane.PointsBegin] : random.NextFloat3(flat.Bounds.Min - 10f, flat.Bounds.Max + 10f);
                var search = new ZoneGraphQuery.LaneSearch { Bounds = new AABB { Center = point, Extents = random.NextFloat(1f, 30f) } };
                if (random.NextBool()) search.Filter.AnyTags = new ZoneGraphTagMask(random.NextBool() ? 1u : 2u);
                bool isFound = ZoneGraphQuery.FindNearestLane(ref flat, search, out var expected, out float expectedDistance);
                Assert.AreEqual(isFound, ZoneGraphQuery.FindNearestLane(graph, search, out var actual, out float distance));
                if (!isFound) continue;
                found++;
                Assert.AreEqual(expectedDistance, distance);
                Assert.AreEqual(flat.LaneKeys[expected.LaneHandle.Index], graph.GetKey(actual.LaneHandle));
                Assert.AreEqual(expected.DistanceAlongLane, actual.DistanceAlongLane);
            }
            Assert.That(found, Is.InRange(500, 1499), "test setup");
        }

        /* Where regions lie in the table depends on the order of the edits. Agents must not notice, for example after loading a game. */
        [Test]
        public void AgentsTurnTheSameWay_WhateverTheOrderOfTheRegions()
        {
            using var other = new AgentWorld();
            var corners = new List<(ulong id, float3 from, float3 to)>();
            ulong id = 1;
            for (int x = 0; x < 5; x++)
            {
                for (int z = 0; z < 5; z++)
                {
                    corners.Add((id++, new float3(x, 0, z) * 45, new float3(x + 1, 0, z) * 45));
                    corners.Add((id++, new float3(x, 0, z) * 45, new float3(x, 0, z + 1) * 45));
                }
            }
            foreach (var (road, from, to) in corners) _game.AddRoad(road, OneWay, from, to);
            _game.Build();
            corners.Reverse();
            foreach (var (road, from, to) in corners)
            {
                other.AddRoad(road, OneWay, from, to);
                other.Build();
            }
            Assert.AreNotEqual(Enumerable.Range(0, 20).Select(i => _game.Regions.Regions[i].Cell), Enumerable.Range(0, 20).Select(i => other.Regions.Regions[i].Cell), "test setup");
            var agents = new List<(Entity a, Entity b)>();
            for (uint i = 0; i < 20; i++)
            {
                (Entity a, Entity b) pair = (_game.AddAgent(new float3(i % 3 * 45, 0, i % 4)), other.AddAgent(new float3(i % 3 * 45, 0, i % 4)));
                _game.Entities.SetComponentData(pair.a, new ZoneGraphAgentRandom { Value = Random.CreateFromIndex(i) });
                other.Entities.SetComponentData(pair.b, new ZoneGraphAgentRandom { Value = Random.CreateFromIndex(i) });
                agents.Add(pair);
            }
            for (int frame = 0; frame < 300; frame++)
            {
                _game.Run(1);
                other.Run(1);
                foreach (var (a, b) in agents) Assert.AreEqual(_game.Position(a), other.Position(b), $"frame {frame}");
            }
            Assert.That(agents.Select(pair => _game.Position(pair.a)).Distinct().Count(), Is.GreaterThan(3), "test setup");
        }

        /* One edit reaches over many regions. A road is not cut: it belongs to one region, and both ends are linked into others. */
        [Test]
        public void RoadAcrossManyRegions_ConnectsRegionsFarApart()
        {
            // regions of 50 m: west is in cell 0, east in cell 7, the roads between them in cells 2, 4 and 5, and one road far away
            _game.AddRoad(1, TwoWay, new float3(5, 0, 0), new float3(40, 0, 0));
            _game.AddRoad(2, TwoWay, new float3(360, 0, 0), new float3(395, 0, 0));
            for (ulong i = 0; i < 3; i++) _game.AddRoad(10 + i, TwoWay, new float3(i * 80 + 110, 0, 20), new float3(i * 80 + 140, 0, 20));
            _game.AddRoad(20, TwoWay, new float3(5, 0, 500), new float3(40, 0, 500));
            _game.Build();
            AssertSameAsFullBuild();
            Assert.AreEqual(6, _game.Regions.Regions.Length, "test setup");
            var before = CopyRegions();
            var agent = _game.AddAgent(new float3(6, 0, 0), new ZoneGraphTagFilter());
            _game.Run(2);

            uint version = _game.Regions.Version;
            var bridge = _game.AddRoad(3, TwoWay, new float3(40.1f, 0, 0), new float3(359.9f, 0, 0));
            _game.Build();
            Assert.AreEqual(version + 1, _game.Regions.Version, "all regions of the edit are published at once");
            Assert.AreEqual(3, _game.Builder.SampledRoadCount, "the new road and the two that are snapped to it");
            Assert.AreEqual(3, _game.Builder.BuiltRegionCount, "its own region and those at its two ends");
            AssertSameAsFullBuild();
            var after = CopyRegions();
            foreach (ulong untouched in new ulong[] { 10, 12, 20 })
            {
                int region = (int)Handle(untouched).DataHandle.Index;
                Assert.AreEqual(before[region].Generation, after[region].Generation);
                Assert.IsTrue(before[region].Storage == after[region].Storage);
            }
            Assert.AreEqual(3, new[] { 1ul, 2ul, 3ul }.Select(road => Handle(road).DataHandle.Index).Distinct().Count(), "test setup: three regions");

            // found in all regions that it passes through
            for (int x = 45; x < 360; x += 10)
            {
                var search = new ZoneGraphQuery.LaneSearch { Bounds = new AABB { Center = new float3(x, 0, 0), Extents = 3f } };
                Assert.IsTrue(ZoneGraphQuery.FindNearestLane(_game.Regions, search, out var lane, out _));
                Assert.AreEqual(3ul, _game.Regions.GetKey(lane.LaneHandle).Road);
            }

            // over both borders
            var roads = new List<ulong>();
            for (int i = 0; i < 700 && !roads.Contains(2); i++)
            {
                _game.Run(1);
                if (_game.Regions.Contains(_game.Lane(agent).LaneHandle) && (roads.Count == 0 || roads.Last() != _game.Key(agent).Road)) roads.Add(_game.Key(agent).Road);
            }
            CollectionAssert.AreEqual(new ulong[] { 1, 3, 2 }, roads);

            // moved to other partners: the regions of the old ones, of the new ones and both of its own
            _game.AddRoad(4, TwoWay, new float3(5, 0, 800), new float3(40, 0, 800));
            _game.AddRoad(5, TwoWay, new float3(360, 0, 800), new float3(395, 0, 800));
            _game.Build();
            _game.SetPoints(bridge, new float3(40.1f, 0, 800), new float3(359.9f, 0, 800));
            _game.Build();
            Assert.AreEqual(5, _game.Builder.SampledRoadCount);
            Assert.AreEqual(6, _game.Builder.BuiltRegionCount, "those of the four partners, and the old and the new one of the bridge");
            AssertSameAsFullBuild();

            Entities.DestroyEntity(bridge);
            _game.Build();
            AssertSameAsFullBuild();
        }

        /* The next lane lies in another region. The agent's own region is not built again, only its border. */
        [Test]
        public void NextLaneInARebuiltRegion_IsStillReached([Values] bool isRemoved)
        {
            _game.AddRoad(10, OneWay, new float3(5, 0, 0), new float3(45, 0, 0));
            // another width: the lanes are linked, but the ends do not snap, which would give the first road a new shape when the second one goes
            var second = _game.AddRoad(11, new[] { ZoneGraphTestBuilder.Lane(4f, ZoneLaneDirection.Forward) }, new float3(45, 0, 0), new float3(95, 0, 0));
            _game.Build();
            var agent = _game.AddAgent(new float3(6, 0, 0));
            _game.Run(20);
            uint generation = _game.Lane(agent).LaneHandle.DataHandle.Generation;
            var next = Entities.GetComponentData<ZoneGraphShortPath>(agent).NextLaneHandle;
            Assert.AreEqual(11ul, _game.Regions.GetKey(next).Road, "test setup");
            // a lane with a lower id moves the lane to another index
            _game.AddRoad(1, OneWay, new float3(60, 0, 20), new float3(90, 0, 20));
            if (isRemoved) Entities.DestroyEntity(second);
            _game.Build();
            Assert.AreEqual(generation, _game.Lane(agent).LaneHandle.DataHandle.Generation, "test setup: its own region must stay");
            for (int i = 0; i < 60; i++)
            {
                float before = _game.Position(agent).x;
                _game.Run(1);
                Assert.That(_game.Position(agent).x - before, Is.InRange(0f, AgentWorld.Speed * AgentWorld.DeltaTime * 2.01f));
            }
            Assert.AreEqual(0f, _game.Position(agent).z, 0.01f);
            if (isRemoved) Assert.AreEqual(45f, _game.Position(agent).x, 0.05f);
            else Assert.That(_game.Position(agent).x, Is.GreaterThan(60f));
        }

        /* The work for an edit is that of its regions, however large the map is. */
        [Test]
        public void SameEdit_TouchesTheSameOnASmallAndALargeMap()
        {
            var counts = new List<(int, int)>();
            foreach (int size in new[] { 4, 14 })
            {
                using var game = new AgentWorld();
                (var mine, _game) = (_game, game);
                try
                {
                    var roads = AddCity(size);
                    _game.Build();
                    var road = _game.AddRoad(1_000_000, TwoWay, new float3(100, 0, 100), new float3(130, 0, 100));
                    _game.Build();
                    counts.Add((_game.Builder.SampledRoadCount, _game.Builder.BuiltRegionCount));
                }
                finally
                {
                    _game = mine;
                }
            }
            Assert.AreEqual((1, 1), counts[0]);
            Assert.AreEqual(counts[0], counts[1]);
        }
    }
}
