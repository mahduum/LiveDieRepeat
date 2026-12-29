using System.Collections.Generic;
using System.Linq;
using Data;
using NUnit.Framework;
using Runtime.ZoneGraphData;
using Unity.Entities;
using Unity.Mathematics;
using UnityEditor.SceneManagement;
using UnityEngine;
using ZoneGraphEditor;
using ZoneGraphTestSupport;

namespace ZoneGraphTests
{
    /* What already works and must keep working. */
    public class GraphBaselineTests
    {
        [Test]
        public void ReferenceRoads_BakeToExpectedZonesAndLanes()
        {
            var set = ZoneGraphRoadSet.Load();
            using var bake = new BakeHarness(set.CreateRoads(set.CreateProfiles()));
            ref var graph = ref bake.Graph.Value;

            Assert.AreEqual(set.roads.Length, graph.Zones.Length, "one zone per road");
            int expectedLanes = set.roads.Sum(road =>
                road.paths.Length * set.profiles.First(profile => profile.name == road.profile).lanes.Length);
            Assert.AreEqual(expectedLanes, graph.Lanes.Length);
            Assert.AreEqual(graph.LanePoints.Length, graph.LanePointProgressions.Length);
        }

        [Test]
        public void TestScene_HasLaneProfilesAndAgents()
        {
            var scene = EditorSceneManager.OpenPreviewScene(ZoneGraphTestSceneBuilder.ContentScene);
            try
            {
                var roots = scene.GetRootGameObjects();
                var shapes = roots.SelectMany(root => root.GetComponentsInChildren<Runtime.ZoneShape>()).ToArray();
                Assert.AreEqual(ZoneGraphRoadSet.Load().roads.Length, shapes.Length);
                foreach (var shape in shapes) Assert.IsNotNull(shape.GetZoneLaneProfile() as Object, $"{shape.name} has no lane profile");
                int agents = roots.Sum(root => root.GetComponentsInChildren<Runtime.ZoneGraphAgents.ZoneGraphAgentAuthoring>().Length);
                Assert.AreEqual(ZoneGraphTestSceneBuilder.AgentCount, agents);
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(scene);
            }
        }

        /* Each of the six turns shares its start with one other turn and its end with another one. */
        [Test]
        public void HandDrawnJunction_LinksSplittingAndMergingPaths()
        {
            var set = ZoneGraphRoadSet.Load();
            using var bake = new BakeHarness(set.CreateRoads(set.CreateProfiles()));
            ref var graph = ref bake.Graph.Value;
            int junctionLanes = 0;
            for (int i = 0; i < graph.Lanes.Length; i++)
            {
                var zone = graph.Zones[graph.Lanes[i].ZoneIndex];
                if (zone.LanesEnd - zone.LanesBegin != 6) continue; // only the junction has six lanes
                junctionLanes++;
                foreach (var flag in new[] { ZoneLaneLinkFlags.Splitting, ZoneLaneLinkFlags.Merging })
                {
                    var partners = new List<int>();
                    for (int k = graph.Lanes[i].LinksBegin; k < graph.Lanes[i].LinksEnd; k++)
                    {
                        if (graph.LaneLinks[k].Type == ZoneLaneLinkType.Adjacent && graph.LaneLinks[k].HasFlags(flag)) partners.Add(graph.LaneLinks[k].DestinationLaneIndex);
                    }
                    Assert.AreEqual(1, partners.Count, $"lane {i} {flag}");
                    int own = flag == ZoneLaneLinkFlags.Splitting ? graph.Lanes[i].PointsBegin : graph.Lanes[i].PointsEnd - 1;
                    int other = flag == ZoneLaneLinkFlags.Splitting ? graph.Lanes[partners[0]].PointsBegin : graph.Lanes[partners[0]].PointsEnd - 1;
                    AssertPoint(graph.LanePoints[own], graph.LanePoints[other]);
                }
            }
            Assert.AreEqual(6, junctionLanes);
        }

        [Test]
        public void StraightRoad_LanesHaveUnrealOffsetsAndDirections()
        {
            using var builder = new ZoneGraphTestBuilder();
            builder.AddRoad(new[] { ZoneGraphTestBuilder.Lane(2f, ZoneLaneDirection.Forward), ZoneGraphTestBuilder.Lane(4f, ZoneLaneDirection.Backward) },
                new float3(0, 0, 0), new float3(0, 0, 50));
            using var blob = builder.Build();
            ref var graph = ref blob.Value;

            // total width 6, first lane on the right (+x) edge
            AssertPoint(new float3(2, 0, 0), graph.LanePoints[graph.Lanes[0].PointsBegin]);
            AssertPoint(new float3(2, 0, 50), graph.LanePoints[graph.Lanes[0].PointsEnd - 1]);
            AssertPoint(new float3(-1, 0, 50), graph.LanePoints[graph.Lanes[1].PointsBegin]);
            AssertPoint(new float3(-1, 0, 0), graph.LanePoints[graph.Lanes[1].PointsEnd - 1]);
        }

        [Test]
        public void TouchingRoads_AreLinkedInDrivingDirection()
        {
            var lane = new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward) };
            using var builder = new ZoneGraphTestBuilder();
            builder.AddRoad(lane, new float3(0, 0, 0), new float3(0, 0, 50));
            builder.AddRoad(lane, new float3(0, 0, 50), new float3(0, 0, 90));
            using var blob = builder.Build();

            CollectionAssert.AreEqual(new[] { 1 }, Links(ref blob.Value, 0, ZoneLaneLinkType.Outgoing));
            CollectionAssert.AreEqual(new[] { 0 }, Links(ref blob.Value, 1, ZoneLaneLinkType.Incoming));
            CollectionAssert.IsEmpty(Links(ref blob.Value, 1, ZoneLaneLinkType.Outgoing));
        }

        [Test]
        public void City_HasPredictedLanesAndNoDeadEnds()
        {
            const int size = 4;
            using var builder = new ZoneGraphTestBuilder();
            ZoneGraphCityGenerator.AddCity(builder, size);
            using var blob = builder.Build();
            ref var graph = ref blob.Value;

            Assert.AreEqual(ZoneGraphCityGenerator.CountLanes(size), graph.Lanes.Length);
            for (int i = 0; i < graph.Lanes.Length; i++)
            {
                var outgoing = Links(ref graph, i, ZoneLaneLinkType.Outgoing);
                Assert.IsNotEmpty(outgoing, $"lane {i} is a dead end");
                foreach (int next in outgoing) Assert.AreEqual(graph.Lanes[i].Tags.Mask, graph.Lanes[next].Tags.Mask, $"lane {i} changes kind");
                if (graph.Lanes[i].Tags.Mask != ZoneGraphCityGenerator.Car) continue;
                Assert.IsNotEmpty(Links(ref graph, i, ZoneLaneLinkType.Incoming), $"car lane {i} cannot be entered");
            }
        }

        [Test, Category("Slow")]
        public void City_With65000Lanes_Builds()
        {
            int size = ZoneGraphCityGenerator.SizeForLanes(65000);
            using var builder = new ZoneGraphTestBuilder();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            ZoneGraphCityGenerator.AddCity(builder, size);
            double shapes = watch.Elapsed.TotalSeconds;
            using var blob = builder.Build();
            Debug.Log($"City {size}x{size}: {blob.Value.Lanes.Length} lanes, {blob.Value.LaneLinks.Length} links, shapes {shapes:F2} s, links and blob {watch.Elapsed.TotalSeconds - shapes:F2} s");
            Assert.GreaterOrEqual(blob.Value.Lanes.Length, 65000);
        }

        internal static List<int> Links(ref ZoneGraphStorage graph, int lane, ZoneLaneLinkType type)
        {
            var result = new List<int>();
            for (int i = graph.Lanes[lane].LinksBegin; i < graph.Lanes[lane].LinksEnd; i++)
            {
                if (graph.LaneLinks[i].Type == type) result.Add(graph.LaneLinks[i].DestinationLaneIndex);
            }
            return result;
        }

        internal static void AssertPoint(float3 expected, float3 actual, float tolerance = 0.01f, string message = null) =>
            Assert.That(math.distance(expected, actual), Is.LessThanOrEqualTo(tolerance), $"{message} expected {expected} but was {actual}");
    }
}
