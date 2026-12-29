using System;
using System.Linq;
using Data;
using NUnit.Framework;
using Runtime;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Splines;
using UnityEngine.TestTools;
using ZoneGraphEditor;
using ZoneGraphTestSupport;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTests
{
    /* One builder for editor and game: tessellation, permanent ids, independence of order, loading and unloading. */
    public class RoadBuilderTests
    {
        private static readonly ZoneLaneDesc[] TwoWay = { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward), ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Backward) };

        [Test]
        public void RoadOrder_DoesNotChangeTheGraph()
        {
            using var builder = new ZoneGraphTestBuilder();
            ZoneGraphCityGenerator.AddCity(builder, 5);
            using var expected = builder.Build();
            var random = new Random(7);
            for (int i = builder.Roads.Roads.Length - 1; i > 0; i--)
            {
                int k = random.NextInt(i + 1);
                (builder.Roads.Roads[i], builder.Roads.Roads[k]) = (builder.Roads.Roads[k], builder.Roads.Roads[i]);
            }
            using var actual = builder.Build();
            AssertSameGraph(ref expected.Value, ref actual.Value);
        }

        [Test]
        public void RandomCurves_StayWithinTolerance()
        {
            var random = new Random(3);
            var samples = new NativeList<ZoneShapePoint>(Allocator.Temp);
            for (int curve = 0; curve < 200; curve++)
            {
                float size = math.pow(10f, random.NextFloat(0f, 2.5f)); // 1 m to 300 m
                float3 Handle() => random.NextInt(4) == 0 ? float3.zero : random.NextFloat3Direction() * random.NextFloat(0f, size);
                using var points = new NativeArray<ZoneRoadPoint>(new[]
                {
                    new ZoneRoadPoint { Position = random.NextFloat3(-size, size), HandleOut = Handle(), Up = math.up() },
                    new ZoneRoadPoint { Position = random.NextFloat3(-size, size), HandleIn = Handle(), Up = math.up() },
                }, Allocator.Temp);
                const float tolerance = 0.01f;
                samples.Clear();
                Assert.IsTrue(ZoneShapeUtilities.SamplePath(points, false, 0f, tolerance, samples));

                float3 p0 = points[0].Position, p1 = p0 + points[0].HandleOut, p3 = points[1].Position, p2 = p3 + points[1].HandleIn;
                bool isStraight = math.all(p1 == p0) && math.all(p2 == p3);
                Assert.AreEqual(isStraight, samples.Length == 2, "only straight curves have one piece");
                for (int i = 0; i <= 2000; i++)
                {
                    float t = i / 2000f, s = 1f - t;
                    float3 exact = s * s * s * p0 + 3f * s * s * t * p1 + 3f * s * t * t * p2 + t * t * t * p3;
                    // the exact point lies near the piece with the same parameter, or on the straight line
                    int piece = math.min((int)(t * (samples.Length - 1)), samples.Length - 2);
                    float distance = math.distance(exact, ClosestOnSegment(exact, samples[piece].Position, samples[piece + 1].Position));
                    Assert.That(distance, Is.LessThanOrEqualTo(tolerance + size * 1e-5f), $"curve {curve}, t {t}");
                }
            }
        }

        [Test]
        public void TiltBetweenTwoPoints_KeepsTheRoadEdge([Values(30f, 90f, 150f)] float degrees)
        {
            const float halfWidth = 4.5f, tolerance = 0.002f, length = 20f;
            float angle = math.radians(degrees);
            using var points = new NativeArray<ZoneRoadPoint>(new[]
            {
                new ZoneRoadPoint { Up = math.up() },
                new ZoneRoadPoint { Position = new float3(0, 0, length), Up = new float3(-math.sin(angle), math.cos(angle), 0) },
            }, Allocator.Temp);
            var samples = new NativeList<ZoneShapePoint>(Allocator.Temp);
            ZoneShapeUtilities.SamplePath(points, false, halfWidth, tolerance, samples);
            for (int i = 0; i <= 1000; i++)
            {
                float t = i / 1000f;
                var exact = new float3(halfWidth * math.cos(t * angle), halfWidth * math.sin(t * angle), t * length);
                int piece = math.min((int)(t * (samples.Length - 1)), samples.Length - 2);
                float3 Edge(int k) => samples[k].Position + samples[k].Right * halfWidth;
                Assert.That(math.distance(exact, ClosestOnSegment(exact, Edge(piece), Edge(piece + 1))), Is.LessThan(tolerance * 1.05f), $"t {t}");
            }
        }

        [Test]
        public void StraightRoad_NeedsOnlyTwoPoints()
        {
            using var builder = new ZoneGraphTestBuilder();
            builder.AddRoad(TwoWay, float3.zero, new float3(0, 0, 100));
            using var blob = builder.Build();
            Assert.AreEqual(4, blob.Value.LanePoints.Length);
        }

        /* A wide road along a tight curve: its lane must start exactly beside the start of the curve. */
        [Test]
        public void WideRoadOnTightCurve_StartsBesideTheCurveStart()
        {
            using var builder = new ZoneGraphTestBuilder();
            const float radius = 5f, handle = radius * 0.5523f, offset = 4.5f;
            builder.AddRoad(new[] { ZoneGraphTestBuilder.Lane(9f, ZoneLaneDirection.None), ZoneGraphTestBuilder.Lane(9f, ZoneLaneDirection.Forward) }, new[]
            {
                new ZoneRoadPoint { HandleOut = new float3(0, 0, handle), Up = math.up() },
                new ZoneRoadPoint { Position = new float3(radius, 0, radius), HandleIn = new float3(-handle, 0, 0), Up = math.up(), Id = 1 },
            });
            using var blob = builder.Build();
            GraphBaselineTests.AssertPoint(new float3(-offset, 0, 0), blob.Value.LanePoints[0], 0.001f);
            GraphBaselineTests.AssertPoint(new float3(radius, 0, radius + offset), blob.Value.LanePoints[blob.Value.LanePoints.Length - 1], 0.001f);
        }

        [Test]
        public void BrokenPoints_LeaveOutOnlyTheirRoad([Values(float.NaN, float.PositiveInfinity)] float value)
        {
            using var builder = new ZoneGraphTestBuilder();
            builder.AddRoad(TwoWay, float3.zero, new float3(0, value, 10));
            builder.AddRoad(TwoWay, float3.zero, new float3(0, 0, 10));
            using var blob = builder.Build();
            Assert.AreEqual(2, blob.Value.Lanes.Length);
            Assert.AreEqual(2ul, blob.Value.Zones[0].RoadId);
        }

        [Test]
        public void RoadTags_ReachLanesButDoNotLinkThem()
        {
            using var builder = new ZoneGraphTestBuilder();
            const uint car = 1, pedestrian = 2, district = 8;
            builder.AddRoad(new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, car) }, ZoneGraphTestBuilder.Polyline(float3.zero, new float3(0, 0, 10)), roadTags: district);
            builder.AddRoad(new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, pedestrian) }, ZoneGraphTestBuilder.Polyline(new float3(0, 0, 10), new float3(0, 0, 20)), roadTags: district);
            builder.AddRoad(new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, car) }, ZoneGraphTestBuilder.Polyline(new float3(0, 0, 10), new float3(5, 0, 20)));
            using var blob = builder.Build();
            Assert.AreEqual(car | district, blob.Value.Lanes[0].Tags.Mask);
            CollectionAssert.AreEqual(new[] { 2 }, GraphBaselineTests.Links(ref blob.Value, 0, ZoneLaneLinkType.Outgoing));
        }

        [Test]
        public void ConnectionMask_LimitsWhichTagsLink()
        {
            using var builder = new ZoneGraphTestBuilder();
            const uint car = 1, pedestrian = 2, busy = 8;
            builder.AddRoad(new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, car | busy) }, float3.zero, new float3(0, 0, 10));
            builder.AddRoad(new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, pedestrian | busy) }, new float3(0, 0, 10), new float3(0, 0, 20));
            using (var all = builder.Build()) Assert.AreEqual(1, GraphBaselineTests.Links(ref all.Value, 0, ZoneLaneLinkType.Outgoing).Count);
            builder.Settings.LaneConnectionMask = new ZoneGraphTagMask(car | pedestrian);
            using (var masked = builder.Build()) CollectionAssert.IsEmpty(GraphBaselineTests.Links(ref masked.Value, 0, ZoneLaneLinkType.Outgoing));
        }

        [Test]
        public void LaneKeys_AreUniqueAndFollowTheProfileLane()
        {
            using var builder = new ZoneGraphTestBuilder();
            ZoneGraphCityGenerator.AddCity(builder, 4);
            using (var city = builder.Build())
            {
                var keys = Enumerable.Range(0, city.Value.LaneKeys.Length).Select(i => city.Value.LaneKeys[i]).ToArray();
                Assert.AreEqual(city.Value.Lanes.Length, keys.Distinct().Count());
            }

            // a cycle path is added on the right: the car lanes keep their keys
            var profile = ScriptableObject.CreateInstance<ZoneLaneProfile>();
            profile._lanes = TwoWay.ToArray();
            Validate(profile);
            var before = KeysOf(profile);
            profile._lanes = new[] { ZoneGraphTestBuilder.Lane(1f, ZoneLaneDirection.Forward) }.Concat(profile._lanes).ToArray();
            profile._lanes[0]._id = profile._lanes[2]._id; // the inspector copies an existing element
            (profile._lanes[0], profile._lanes[2]) = (profile._lanes[2], profile._lanes[0]);
            Validate(profile);
            CollectionAssert.IsSubsetOf(before, KeysOf(profile));

            // a deleted lane does not come back as another one
            var all = KeysOf(profile);
            var newest = profile._lanes.OrderByDescending(lane => lane._id).First();
            profile._lanes = profile._lanes.Where(lane => lane._id != newest._id).ToArray();
            Validate(profile);
            profile._lanes = profile._lanes.Append(profile._lanes[^1]).ToArray();
            Validate(profile);
            Assert.AreEqual(2, KeysOf(profile).Count(key => Array.IndexOf(all, key) >= 0));
        }

        [Test]
        public void BakedIds_SurviveRebakingAndNewKnots()
        {
            var spline = new Spline { new BezierKnot(new float3(0, 0, 0)), new BezierKnot(new float3(0, 0, 30)) };
            var road = ZoneGraphRoadSet.CreateRoad("road", Profile(TwoWay), false, spline);
            using var bake = new BakeHarness(new[] { road });
            var before = bake.Graph.Value.LaneKeys[0];
            uint generation = bake.Graph.Value.DataHandle.Generation;
            Assert.AreEqual(generation, bake.Graph.Value.DataHandle.Generation, "rebuilt although nothing changed");

            var container = road.GetComponent<SplineContainer>();
            container.Spline.Insert(1, new BezierKnot(new float3(5, 0, 15)));
            bake.BakeAfterComponentChange(container);
            Assert.AreNotEqual(generation, bake.Graph.Value.DataHandle.Generation, "not rebuilt");
            Assert.Greater(bake.Graph.Value.LanePoints.Length, 4);
            Assert.AreEqual(before, bake.Graph.Value.LaneKeys[0]);
        }

        /* Saved scene: ids must be the same every time it is opened, and different for every road. */
        [Test]
        public void IdsOfSavedScene_AreStableAndUnique()
        {
            ulong[] Read()
            {
                var scene = EditorSceneManager.OpenPreviewScene(ZoneGraphTestSceneBuilder.ContentScene);
                try
                {
                    return scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<Authoring.ZoneShapeAuthoringComponent>())
                        .Select(component => Authoring.PermanentId.Of(component)).ToArray();
                }
                finally
                {
                    EditorSceneManager.ClosePreviewScene(scene);
                }
            }
            var first = Read();
            Assert.AreEqual(ZoneGraphRoadSet.Load().roads.Length, first.Distinct().Count());
            CollectionAssert.AreEqual(first, Read());
        }

        [Test]
        public void ChangedLastRoadAndSettings_RebuildTheGraph()
        {
            using var world = new World("road test");
            using var builder = new ZoneGraphTestBuilder();
            using var flat = new FlatGraph();
            var entities = world.EntityManager;
            BlobAssetReference<ZoneGraphStorage> Graph()
            {
                ZoneGraphBuildSystem.CompleteBuild(world);
                using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphDataSource>().WithOptions(EntityQueryOptions.IncludeSystems).Build(entities);
                return flat.Get(query.GetSingleton<ZoneGraphDataSource>().Graph);
            }

            Assert.IsFalse(Graph().IsCreated, "a world without roads needs no graph");
            var a = AddRoadEntity(entities, builder, 5, new float3(0, 0, 0), new float3(0, 0, 10));
            var b = AddRoadEntity(entities, builder, 3, new float3(0, 0, 10.1f), new float3(0, 0, 20));
            Assert.AreEqual(2, Graph().Value.Zones.Length);
            Assert.AreEqual(3ul, Graph().Value.Zones[0].RoadId, "sorted by id");
            Assert.AreEqual(1, GraphBaselineTests.Links(ref Graph().Value, 2, ZoneLaneLinkType.Outgoing).Count);

            var debug = world.GetOrCreateSystem<BakeWorld.ZoneGraphDebugSystem>();
            uint generation = Graph().Value.DataHandle.Generation;
            for (int i = 0; i < 5; i++)
            {
                debug.Update(world.Unmanaged); // draws after every build and must not cause the next one
                entities.GetBuffer<ZoneRoadPoint>(a); // write access without a change
                Assert.AreEqual(generation, Graph().Value.DataHandle.Generation, "rebuilt although nothing changed");
            }

            var settings = ZoneGraphBuildSettings.Default;
            settings.SnapDistance = 0.05f;
            var settingsEntity = entities.CreateEntity(typeof(ZoneGraphBuildSettings));
            entities.SetComponentData(settingsEntity, settings);
            Assert.AreEqual(0, GraphBaselineTests.Links(ref Graph().Value, 2, ZoneLaneLinkType.Outgoing).Count, "settings are ignored");

            // one of the roads is edited, each in its own chunk
            entities.AddComponent<Unity.Transforms.LocalToWorld>(b);
            Graph();
            var points = entities.GetBuffer<ZoneRoadPoint>(b);
            points[1] = new ZoneRoadPoint { Position = new float3(0, 0, 25), Up = math.up(), Id = 1 };
            Assert.AreEqual(2, Graph().Value.Zones.Length, "roads that did not change are lost");
            Assert.AreEqual(25f, Graph().Value.LanePoints[1].z, 0.01f, "the edit is ignored");

            entities.DestroyEntity(b);
            Assert.AreEqual(1, Graph().Value.Zones.Length);
            entities.DestroyEntity(a);
            Assert.AreEqual(0, Graph().Value.Zones.Length);
        }

        [Test]
        public void DreamteckRoad_FollowsItsSpline([Values] bool closed)
        {
            var road = new GameObject("dreamteck road");
            try
            {
                var computer = road.AddComponent<Dreamteck.Splines.SplineComputer>();
                computer.type = Dreamteck.Splines.Spline.Type.CatmullRom;
                computer.SetPoints(new[] { new Vector3(0, 0, 0), new Vector3(0, 0, 30), new Vector3(30, 0, 30), new Vector3(30, 0, 0) }
                    .Select(position => new Dreamteck.Splines.SplinePoint(position)).ToArray());
                if (closed) computer.Close();
                computer.RebuildImmediate(true, true);
                Assert.AreEqual(closed, computer.isClosed);
                var shape = road.AddComponent<ZoneDreamteckSplineShape>();
                var properties = new UnityEditor.SerializedObject(shape);
                properties.FindProperty("_splineComputer").objectReferenceValue = computer;
                properties.ApplyModifiedPropertiesWithoutUndo();

                var path = shape.GetPaths().Single();
                Assert.AreEqual(closed, path.IsClosed);
                using var builder = new ZoneGraphTestBuilder();
                builder.AddRoad(TwoWay, path.Points.Select((point, i) => { point.Id = (ushort)i; return point; }).ToArray(), path.IsClosed);
                using var blob = builder.Build();
                ref var graph = ref blob.Value;
                Assert.AreEqual(2, graph.Lanes.Length);
                CollectionAssert.AreEqual(closed ? new[] { 0 } : new int[0], GraphBaselineTests.Links(ref graph, 0, ZoneLaneLinkType.Outgoing));
                for (int i = 0; i < graph.LanePoints.Length; i++)
                {
                    float3 centre = graph.LanePoints[i] - new float3(0, 0.2f, 0);
                    float distance = Vector3.Distance(computer.Project(centre).position, centre);
                    Assert.AreEqual(1.5f, distance, 0.1f, $"lane point {i} at {centre}"); // Project is approximate
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(road);
            }
        }

        [Test]
        public void RoadsWithTheSameId_AreReportedAndOneStays()
        {
            using var world = new World("road test");
            using var builder = new ZoneGraphTestBuilder();
            AddRoadEntity(world.EntityManager, builder, 5, new float3(0, 0, 0), new float3(0, 0, 10));
            AddRoadEntity(world.EntityManager, builder, 5, new float3(0, 0, 0), new float3(0, 0, 10));
            LogAssert.Expect(LogType.Error, new System.Text.RegularExpressions.Regex("same id"));
            ZoneGraphBuildSystem.CompleteBuild(world);
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphDataSource>().WithOptions(EntityQueryOptions.IncludeSystems).Build(world.EntityManager);
            Assert.AreEqual(1, query.GetSingleton<ZoneGraphDataSource>().Graph.Regions[0].Storage.Value.Zones.Length);
        }

        internal static Entity AddRoadEntity(EntityManager entities, ZoneGraphTestBuilder builder, ulong id, params float3[] corners)
        {
            var entity = entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint));
            entities.SetComponentData(entity, new ZoneRoad { Id = id, Profile = builder.GetProfile(TwoWay) });
            foreach (var point in ZoneGraphTestBuilder.Polyline(corners)) entities.GetBuffer<ZoneRoadPoint>(entity).Add(point);
            return entity;
        }

        /* Field by field: blobs contain padding. */
        internal static void AssertSameGraph(ref ZoneGraphStorage expected, ref ZoneGraphStorage actual)
        {
            Assert.AreEqual(expected.Zones.Length, actual.Zones.Length);
            Assert.AreEqual(expected.Lanes.Length, actual.Lanes.Length);
            Assert.AreEqual(expected.LanePoints.Length, actual.LanePoints.Length);
            Assert.AreEqual(expected.LaneLinks.Length, actual.LaneLinks.Length);
            for (int i = 0; i < expected.Lanes.Length; i++)
            {
                Assert.AreEqual(expected.LaneKeys[i], actual.LaneKeys[i]);
                Assert.IsTrue(expected.LaneHashes[i] == actual.LaneHashes[i] && expected.LaneOwnTags[i] == actual.LaneOwnTags[i], $"lane {i}");
                var (a, b) = (expected.Lanes[i], actual.Lanes[i]);
                Assert.IsTrue(a.PointsBegin == b.PointsBegin && a.PointsEnd == b.PointsEnd && a.LinksBegin == b.LinksBegin && a.LinksEnd == b.LinksEnd
                              && a.ZoneIndex == b.ZoneIndex && a.Width == b.Width && a.Tags == b.Tags, $"lane {i}");
            }
            for (int i = 0; i < expected.LanePoints.Length; i++)
            {
                Assert.IsTrue(math.all(expected.LanePoints[i] == actual.LanePoints[i]) && math.all(expected.LaneTangentVectors[i] == actual.LaneTangentVectors[i])
                              && math.all(expected.LaneUpVectors[i] == actual.LaneUpVectors[i]) && expected.LanePointProgressions[i] == actual.LanePointProgressions[i], $"point {i}");
            }
            Assert.AreEqual(expected.BoundaryPoints.Length, actual.BoundaryPoints.Length);
            for (int i = 0; i < expected.BoundaryPoints.Length; i++) Assert.AreEqual(expected.BoundaryPoints[i], actual.BoundaryPoints[i], $"boundary point {i}");
            for (int i = 0; i < expected.Zones.Length; i++)
            {
                var (a, b) = (expected.Zones[i], actual.Zones[i]);
                Assert.IsTrue(a.RoadId == b.RoadId && a.Tags == b.Tags && a.LanesBegin == b.LanesBegin && a.LanesEnd == b.LanesEnd
                              && a.BoundaryPointsBegin == b.BoundaryPointsBegin && a.BoundaryPointsEnd == b.BoundaryPointsEnd && a.Bounds.Equals(b.Bounds), $"zone {i}");
            }
            Assert.AreEqual(expected.Bounds, actual.Bounds);
            for (int i = 0; i < expected.LaneLinks.Length; i++) Assert.AreEqual(expected.LaneLinks[i], actual.LaneLinks[i], $"link {i}");
        }

        private static ZoneLaneProfile Profile(ZoneLaneDesc[] lanes)
        {
            var profile = ScriptableObject.CreateInstance<ZoneLaneProfile>();
            profile._lanes = lanes.ToArray();
            return profile;
        }

        private static void Validate(ZoneLaneProfile profile) =>
            typeof(ZoneLaneProfile).GetMethod("OnValidate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(profile, null);

        private static LaneKey[] KeysOf(ZoneLaneProfile profile)
        {
            using var builder = new ZoneGraphTestBuilder();
            builder.AddRoad(profile._lanes, float3.zero, new float3(0, 0, 10));
            using var blob = builder.Build();
            return Enumerable.Range(0, blob.Value.LaneKeys.Length).Select(i => blob.Value.LaneKeys[i]).ToArray();
        }

        private static float3 ClosestOnSegment(float3 point, float3 a, float3 b) => math.lerp(a, b, ZoneGraphQuery.ClosestTimeOnSegment(point, a, b));
    }
}
