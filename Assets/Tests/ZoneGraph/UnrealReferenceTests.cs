using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using UnityEngine;
using ZoneGraphEditor;

namespace ZoneGraphTests
{
    /* Compares the baked reference roads with the lanes the stock Unreal 5.8.3 builder makes from the same file
       (Reference/unreal_reference.json, see Reference/README.md). */
    public class UnrealReferenceTests
    {
        [Serializable] private class Link { public int lane; public int type; public int flags; }
        [Serializable] private class Lane { public string zone; public float width; public uint tags; public float length; public Link[] links; public Vector3[] points, tangents, ups; }
        [Serializable] private class Reference { public Lane[] lanes; }

        private const string ReferencePath = "Assets/Tests/ZoneGraph/Reference/unreal_reference.json";
        private const string Ring = "Ring";
        private const float Tolerance = 0.05f;

        private BakeHarness _bake;
        private Lane[] _expected;
        private int[] _unityLane; // Unreal lane index -> Unity lane index

        [OneTimeSetUp]
        public void BakeAndMatch()
        {
            _expected = JsonUtility.FromJson<Reference>(File.ReadAllText(ReferencePath)).lanes;
            var set = ZoneGraphRoadSet.Load();
            _bake = new BakeHarness(set.CreateRoads(set.CreateProfiles()));
            ref var graph = ref _bake.Graph.Value;
            Assert.AreEqual(_expected.Length, graph.Lanes.Length, "lane count");

            _unityLane = new int[_expected.Length];
            for (int e = 0; e < _expected.Length; e++)
            {
                _unityLane[e] = -1;
                float best = float.MaxValue;
                for (int u = 0; u < graph.Lanes.Length; u++)
                {
                    var points = _expected[e].points;
                    // the middle of the lane tells apart lanes that share both ends; ends tell directions apart
                    float distance = math.distance(points[0], graph.LanePoints[graph.Lanes[u].PointsBegin])
                        + DistanceToLane(ref graph, u, PointAt(points, 0.5f));
                    if (distance < best) (best, _unityLane[e]) = (distance, u);
                }
            }
            Assert.AreEqual(_expected.Length, _unityLane.Distinct().Count(), "every Unreal lane needs its own Unity lane");
        }

        [OneTimeTearDown]
        public void Dispose() => _bake?.Dispose();

        [Test]
        public void WidthAndTags_MatchUnreal()
        {
            ref var graph = ref _bake.Graph.Value;
            for (int e = 0; e < _expected.Length; e++)
            {
                var lane = graph.Lanes[_unityLane[e]];
                Assert.AreEqual(_expected[e].width, lane.Width, 0.001f, _expected[e].zone);
                Assert.AreEqual(_expected[e].tags, lane.Tags.Mask, _expected[e].zone);
            }
        }

        [Test]
        public void OpenRoads_GeometryMatchesUnreal() => CompareGeometry(lane => !lane.zone.StartsWith(Ring));

        /* Closed roads end one sample short of their start: known bug, see the plan. */
        [Test, Category("Phase1Bug")]
        public void ClosedRoad_GeometryMatchesUnreal() => CompareGeometry(lane => lane.zone.StartsWith(Ring));

        [Test]
        public void Links_MatchUnreal()
        {
            ref var graph = ref _bake.Graph.Value;
            var expected = new SortedSet<string>();
            var actual = new SortedSet<string>();
            for (int e = 0; e < _expected.Length; e++)
            {
                foreach (var link in _expected[e].links)
                {
                    if (IsComparable(e, link.lane)) expected.Add(Name(e, link.lane, (uint)link.type, (uint)link.flags));
                }

                var lane = graph.Lanes[_unityLane[e]];
                for (int i = lane.LinksBegin; i < lane.LinksEnd; i++)
                {
                    var link = graph.LaneLinks[i];
                    int destination = Array.IndexOf(_unityLane, link.DestinationLaneIndex);
                    if (IsComparable(e, destination)) actual.Add(Name(e, destination, (uint)link.Type, (uint)link.Flags));
                }
            }
            CollectionAssert.IsNotEmpty(expected);
            CollectionAssert.AreEqual(expected, actual,
                $"only Unreal: {string.Join("; ", expected.Except(actual))}\nonly Unity: {string.Join("; ", actual.Except(expected))}");
        }

        /* Not compared: links between junction paths (one zone in Unity, separate zones in the Unreal file), and a ring lane
           linked to itself (never in Unreal; whether Unity should do it is an open decision in the plan). */
        private bool IsComparable(int a, int b) => a != b && !(_expected[a].zone.StartsWith("Junction") && _expected[b].zone.StartsWith("Junction"));

        private string Name(int from, int to, uint type, uint flags) =>
            $"{_expected[from].zone}#{from} -> {_expected[to].zone}#{to} {(ZoneLaneLinkType)type} {(ZoneLaneLinkFlags)flags}";

        private void CompareGeometry(Func<Lane, bool> filter)
        {
            ref var graph = ref _bake.Graph.Value;
            var problems = new List<string>();
            for (int e = 0; e < _expected.Length; e++)
            {
                var expected = _expected[e];
                if (!filter(expected)) continue;
                var lane = graph.Lanes[_unityLane[e]];
                float worst = math.max(math.distance(expected.points[0], graph.LanePoints[lane.PointsBegin]),
                    math.distance(expected.points[^1], graph.LanePoints[lane.PointsEnd - 1]));
                foreach (var point in expected.points) worst = math.max(worst, DistanceToLane(ref graph, _unityLane[e], point));
                for (int i = lane.PointsBegin; i < lane.PointsEnd; i++) worst = math.max(worst, DistanceToPolyline(expected.points, graph.LanePoints[i]));
                if (worst > Tolerance) problems.Add($"{expected.zone}#{e}: {worst:F3} m");
                float length = graph.LanePointProgressions[lane.PointsEnd - 1];
                if (math.abs(length - expected.length) > 0.005f * expected.length) problems.Add($"{expected.zone}#{e}: length {length} instead of {expected.length}");
                CompareDirection(problems, $"{expected.zone}#{e} start tangent", expected.tangents[0], graph.LaneTangentVectors[lane.PointsBegin]);
                CompareDirection(problems, $"{expected.zone}#{e} end tangent", expected.tangents[^1], graph.LaneTangentVectors[lane.PointsEnd - 1]);
                CompareDirection(problems, $"{expected.zone}#{e} start up", expected.ups[0], graph.LaneUpVectors[lane.PointsBegin]);
                CompareDirection(problems, $"{expected.zone}#{e} end up", expected.ups[^1], graph.LaneUpVectors[lane.PointsEnd - 1]);
            }
            CollectionAssert.IsEmpty(problems);
        }

        private static void CompareDirection(List<string> problems, string name, float3 expected, float3 actual)
        {
            // 0.05 is about 3 degrees; written so that NaN counts as a problem
            if (!(math.distance(expected, actual) <= 0.05f)) problems.Add($"{name}: {actual} instead of {expected}");
        }

        private static float DistanceToLane(ref ZoneGraphStorage graph, int lane, float3 point)
        {
            float nearest = float.MaxValue;
            for (int i = graph.Lanes[lane].PointsBegin; i < graph.Lanes[lane].PointsEnd - 1; i++)
            {
                nearest = math.min(nearest, DistanceToSegment(point, graph.LanePoints[i], graph.LanePoints[i + 1]));
            }
            return nearest;
        }

        private static float DistanceToPolyline(Vector3[] points, float3 point)
        {
            float nearest = float.MaxValue;
            for (int i = 0; i < points.Length - 1; i++) nearest = math.min(nearest, DistanceToSegment(point, points[i], points[i + 1]));
            return nearest;
        }

        private static float DistanceToSegment(float3 point, float3 a, float3 b) =>
            math.distance(point, math.lerp(a, b, ZoneGraphQuery.ClosestTimeOnSegment(point, a, b)));

        private static float3 PointAt(Vector3[] points, float fraction)
        {
            float total = 0f;
            for (int i = 0; i < points.Length - 1; i++) total += Vector3.Distance(points[i], points[i + 1]);
            float remaining = total * fraction;
            for (int i = 0; i < points.Length - 1; i++)
            {
                float length = Vector3.Distance(points[i], points[i + 1]);
                if (remaining <= length) return math.lerp(points[i], points[i + 1], length > 0f ? remaining / length : 0f);
                remaining -= length;
            }
            return points[^1];
        }
    }
}
