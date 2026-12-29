using System.Linq;
using System.Reflection;
using Data;
using NUnit.Framework;
using Runtime.ZoneGraphAgents;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Splines;
using ZoneGraphEditor;
using ZoneGraphTestSupport;

namespace ZoneGraphTests
{
    /* One test per graph bug that phase 1 fixed. */
    public class Phase1GraphBugTests
    {
        private static ZoneLaneProfile Profile(params ZoneLaneDesc[] lanes)
        {
            var profile = ScriptableObject.CreateInstance<ZoneLaneProfile>();
            profile._lanes = lanes;
            return profile;
        }

        private static ZoneLaneDesc Forward(float width, uint tags = 0) => ZoneGraphTestBuilder.Lane(width, ZoneLaneDirection.Forward, tags);
        private static ZoneLaneDesc Backward(float width, uint tags = 0) => ZoneGraphTestBuilder.Lane(width, ZoneLaneDirection.Backward, tags);

        [Test]
        public void SavedLaneTags_KeepCarAndPedestrianLanesApart()
        {
            // Instantiate copies exactly what Unity would save
            var car = Object.Instantiate(Profile(Forward(3f, 1u)));
            var pedestrian = Object.Instantiate(Profile(Forward(3f, 2u)));
            Assert.AreEqual(1u, car._lanes[0]._tags.Mask, "the car tag was lost when the profile was saved");

            using var builder = new ZoneGraphTestBuilder();
            builder.AddRoad(car._lanes, new float3(0, 0, 0), new float3(0, 0, 20));
            builder.AddRoad(pedestrian._lanes, new float3(0, 0, 20), new float3(0, 0, 40));
            using var blob = builder.Build();
            CollectionAssert.IsEmpty(GraphBaselineTests.Links(ref blob.Value, 0, ZoneLaneLinkType.Outgoing));
        }

        [Test]
        public void TestSceneProfiles_KeepTheirTags()
        {
            foreach (var expected in ZoneGraphRoadSet.Load().profiles)
            {
                var saved = AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>($"{ZoneGraphTestSceneBuilder.Folder}/{expected.name}.asset");
                CollectionAssert.AreEqual(expected.lanes.Select(lane => lane.tags).ToArray(), saved._lanes.Select(lane => lane._tags.Mask).ToArray(),
                    $"{expected.name}: run Tools > ZoneGraph > Rebuild Test Scene");
            }
        }

        [Test]
        public void AgentAuthoring_BakesDesignersLaneFilter()
        {
            var filterField = typeof(ZoneGraphAgentAuthoring).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .FirstOrDefault(field => field.FieldType == typeof(ZoneGraphTagFilter));
            Assert.IsNotNull(filterField, "agents cannot be limited to lane tags");

            var agent = new GameObject("agent", typeof(ZoneGraphAgentAuthoring));
            var properties = new SerializedObject(agent.GetComponent<ZoneGraphAgentAuthoring>());
            var anyTags = properties.FindProperty($"{filterField.Name}.{nameof(ZoneGraphTagFilter.AnyTags)}.{nameof(ZoneGraphTagMask.Mask)}");
            Assert.IsNotNull(anyTags, "the lane filter is not saved");
            anyTags.uintValue = 2u;
            properties.ApplyModifiedPropertiesWithoutUndo();
            using var bake = new BakeHarness(new[] { agent });
            Assert.AreEqual(2u, bake.GetSingleton<Runtime.ZoneGraphNavigationData.ZoneGraphAgentSettings>().LaneFilter.AnyTags.Mask);
        }

        [Test]
        public void MovedRoad_IsBakedAgain([Values] bool moveParent)
        {
            var road = CreateStraightRoad(TangentMode.Broken, 10f, Forward(3f));
            var parent = new GameObject("parent");
            road.transform.SetParent(parent.transform);
            using var bake = new BakeHarness(new[] { new GameObject("data", typeof(ZoneGraphDataAuthoring)), parent });
            GraphBaselineTests.AssertPoint(new float3(0, 0, 0), bake.Graph.Value.LanePoints[0], message: "before the move");

            var moved = moveParent ? parent.transform : road.transform;
            moved.position = new Vector3(25, 0, 0);
            bake.BakeAfterComponentChange(moved);
            GraphBaselineTests.AssertPoint(new float3(25, 0, 0), bake.Graph.Value.LanePoints[0], message: "after the move");
        }

        /* Without points as the first shape ConnectLanes throws, after another shape the distances of later lanes shift. A shape
           with one point, or with two equal ones, has no direction and must not become a lane either. */
        [Test]
        public void ShapeWithoutLength_IsSkipped([Values] bool isFirst, [Values(0, 1, 2)] int equalPoints)
        {
            using var builder = new ZoneGraphTestBuilder();
            var lane = new[] { Forward(3f) };
            if (!isFirst) builder.AddRoad(lane, new float3(50, 0, 0), new float3(50, 0, 10));
            var point = ZoneGraphTestBuilder.Polyline(0f, float3.zero, new float3(0, 0, 1))[0];
            builder.AddRoad(lane, Enumerable.Repeat(point, equalPoints).ToArray());
            builder.AddRoad(lane, new float3(0, 0, 0), new float3(0, 0, 30));
            using var blob = builder.Build();
            ref var graph = ref blob.Value;

            Assert.AreEqual(isFirst ? 1 : 2, graph.Lanes.Length, "lanes");
            Assert.AreEqual(graph.LanePoints.Length, graph.LanePointProgressions.Length);
            Assert.AreEqual(30f, graph.LanePointProgressions[graph.Lanes[graph.Lanes.Length - 1].PointsEnd - 1], 0.01f);
        }

        [Test]
        public void JunctionPathWithoutLength_IsSkipped([Values] bool hasUsablePath)
        {
            using var builder = new ZoneGraphTestBuilder();
            var lane = new[] { Forward(3f) };
            var good = ZoneGraphTestBuilder.Polyline(0f, new float3(0, 0, 0), new float3(0, 0, 10));
            var paths = new System.Collections.Generic.List<ZoneShapePoint[]> { new ZoneShapePoint[0], new[] { good[0] }, new[] { good[0], good[0] } };
            if (hasUsablePath) paths.Insert(1, good);
            builder.AddJunction(lane, paths);
            builder.AddRoad(lane, new float3(0, 0, 10), new float3(0, 0, 40));
            using var blob = builder.Build();
            ref var graph = ref blob.Value;
            int expected = hasUsablePath ? 2 : 1;
            Assert.AreEqual(expected, graph.Zones.Length);
            Assert.AreEqual(expected, graph.Lanes.Length);
            Assert.AreEqual(30f, graph.LanePointProgressions[graph.Lanes[expected - 1].PointsEnd - 1], 0.01f);
        }

        /* Several knots in one place, an easy mistake while drawing: the lane must start and end where it would without them. */
        [Test]
        public void RepeatedKnots_DoNotMoveLaneEnds([Values] bool closed)
        {
            var corners = closed
                ? new[] { new float3(0, 0, 0), new float3(0, 0, 20), new float3(20, 0, 20), new float3(20, 0, 0), new float3(0, 0, 0) }
                : new[] { new float3(0, 0, 0), new float3(0, 0, 0), new float3(20, 0, 0), new float3(20, 0, 0) };
            var spline = new Spline { Closed = closed };
            foreach (var corner in corners) spline.Add(new BezierKnot(corner), TangentMode.Linear);
            var road = ZoneGraphRoadSet.CreateRoad("road", Profile(Forward(3f), Backward(3f)), false, 0.1f, spline);
            using var bake = new BakeHarness(new[] { new GameObject("data", typeof(ZoneGraphDataAuthoring)), road });
            ref var graph = ref bake.Graph.Value;
            GraphBaselineTests.AssertPoint(closed ? new float3(1.5f, 0, 1.5f) : new float3(0, 0, -1.5f), graph.LanePoints[graph.Lanes[0].PointsBegin]);
            GraphBaselineTests.AssertPoint(closed ? new float3(1.5f, 0, 1.5f) : new float3(20, 0, -1.5f), graph.LanePoints[graph.Lanes[0].PointsEnd - 1]);
        }

        /* The first knot has no handle, the curve still starts exactly along +Z. */
        [Test]
        public void CurveFromKnotWithoutHandle_StartsInItsOwnDirection()
        {
            var spline = new Spline();
            spline.Add(new BezierKnot(new float3(0, 0, 0)), TangentMode.Broken);
            spline.Add(new BezierKnot(new float3(10, 0, 20), new float3(-10, 0, -10), new float3(10, 0, 10), quaternion.identity), TangentMode.Broken);
            var road = ZoneGraphRoadSet.CreateRoad("road", Profile(Forward(3f), new ZoneLaneDesc { _width = 15f, _direction = ZoneLaneDirection.None }), false, 0.01f, spline);
            using var bake = new BakeHarness(new[] { new GameObject("data", typeof(ZoneGraphDataAuthoring)), road });
            GraphBaselineTests.AssertPoint(new float3(7.5f, 0, 0), bake.Graph.Value.LanePoints[0], 0.06f);
        }

        [Test]
        public void EmptiedRoad_LeavesTheGraph()
        {
            var road = CreateStraightRoad(TangentMode.Broken, 10f, Forward(3f));
            using var bake = new BakeHarness(new[] { new GameObject("data", typeof(ZoneGraphDataAuthoring)), road });
            Assert.AreEqual(1, bake.Graph.Value.Lanes.Length);
            var container = road.GetComponent<SplineContainer>();
            container.Spline.Clear();
            bake.BakeAfterComponentChange(container);
            Assert.AreEqual(0, bake.Graph.Value.Lanes.Length);
        }

        [Test]
        public void LinearSpline_KeepsLanesApart()
        {
            var road = CreateStraightRoad(TangentMode.Linear, 0f, Forward(3f), Backward(3f));
            using var bake = new BakeHarness(new[] { new GameObject("data", typeof(ZoneGraphDataAuthoring)), road });
            ref var graph = ref bake.Graph.Value;
            GraphBaselineTests.AssertPoint(new float3(1.5f, 0, 0), graph.LanePoints[graph.Lanes[0].PointsBegin], message: "forward lane start");
            GraphBaselineTests.AssertPoint(new float3(-1.5f, 0, 0), graph.LanePoints[graph.Lanes[1].PointsEnd - 1], message: "backward lane end");
            GraphBaselineTests.AssertPoint(new float3(1.5f, 0, 30), graph.LanePoints[graph.Lanes[0].PointsEnd - 1], message: "forward lane end");
            GraphBaselineTests.AssertPoint(new float3(-1.5f, 0, 30), graph.LanePoints[graph.Lanes[1].PointsBegin], message: "backward lane start");
            for (int lane = 0; lane < 2; lane++)
            {
                for (int i = graph.Lanes[lane].PointsBegin; i < graph.Lanes[lane].PointsEnd; i++)
                {
                    GraphBaselineTests.AssertPoint(new float3(0, 0, lane == 0 ? 1 : -1), graph.LaneTangentVectors[i], message: $"tangent of point {i}");
                }
            }
        }

        [Test]
        public void SharpCorner_LanesKeepTheirOffset()
        {
            using var builder = new ZoneGraphTestBuilder();
            builder.AddRoad(new[] { Forward(3f), Backward(3f) },
                ZoneGraphTestBuilder.Polyline(0.1f, new float3(0, 0, 0), new float3(0, 0, 20), new float3(20, 0, 20)));
            using var blob = builder.Build();
            ref var graph = ref blob.Value;

            // Mitred result: the right-hand lane turns at (1.5, 18.5), the left-hand lane at (-1.5, 21.5).
            AssertPassesThrough(ref graph, 0, 0.05f, new float3(1.5f, 0, 0), new float3(1.5f, 0, 10), new float3(1.5f, 0, 18.5f), new float3(10, 0, 18.5f), new float3(20, 0, 18.5f));
            AssertPassesThrough(ref graph, 1, 0.05f, new float3(-1.5f, 0, 0), new float3(-1.5f, 0, 10), new float3(-1.5f, 0, 21.5f), new float3(10, 0, 21.5f), new float3(20, 0, 21.5f));
        }

        /* The same through the spline sampler, whose samples can miss the knot at the corner. */
        [Test]
        public void SharpCornerOfSpline_IsNotCut()
        {
            var spline = new Spline();
            foreach (var corner in new[] { new float3(0, 0, 0), new float3(0, 0, 20.037f), new float3(13.41f, 0, 20.037f) })
            {
                spline.Add(new BezierKnot(corner), TangentMode.Linear);
            }
            var road = ZoneGraphRoadSet.CreateRoad("road", Profile(Forward(3f), Backward(3f)), false, 0.1f, spline);
            using var bake = new BakeHarness(new[] { new GameObject("data", typeof(ZoneGraphDataAuthoring)), road });
            ref var graph = ref bake.Graph.Value;
            AssertPassesThrough(ref graph, 0, 0.01f, new float3(1.5f, 0, 10), new float3(1.5f, 0, 18.537f), new float3(10, 0, 18.537f));
            AssertPassesThrough(ref graph, 1, 0.01f, new float3(-1.5f, 0, 10), new float3(-1.5f, 0, 21.537f), new float3(10, 0, 21.537f));
        }

        [Test]
        public void LaneProfileAssets_UseMetres()
        {
            foreach (var guid in AssetDatabase.FindAssets("t:ZoneLaneProfile"))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                foreach (var lane in AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>(path)._lanes)
                {
                    if (lane._direction == ZoneLaneDirection.None) continue; // spacers may be narrow
                    Assert.That(lane._width, Is.InRange(0.5f, 10f), $"{path}: lane width in metres");
                }
            }
        }

        private static GameObject CreateStraightRoad(TangentMode mode, float tangent, params ZoneLaneDesc[] lanes)
        {
            var spline = new Spline();
            foreach (var z in new[] { 0f, 30f })
            {
                spline.Add(new BezierKnot(new float3(0, 0, z), new float3(0, 0, -tangent), new float3(0, 0, tangent), quaternion.identity), mode);
            }
            return ZoneGraphRoadSet.CreateRoad("road", Profile(lanes), false, 0.1f, spline);
        }

        private static void AssertPassesThrough(ref ZoneGraphStorage graph, int lane, float tolerance, params float3[] points)
        {
            foreach (var point in points)
            {
                float nearest = float.MaxValue;
                for (int i = graph.Lanes[lane].PointsBegin; i < graph.Lanes[lane].PointsEnd - 1; i++)
                {
                    float3 a = graph.LanePoints[i], b = graph.LanePoints[i + 1];
                    nearest = math.min(nearest, math.distance(point, math.lerp(a, b, ZoneGraphQuery.ClosestTimeOnSegment(point, a, b))));
                }
                Assert.That(nearest, Is.LessThanOrEqualTo(tolerance), $"lane {lane} misses {point}");
            }
        }
    }
}
