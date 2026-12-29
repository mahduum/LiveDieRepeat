using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Data;
using NUnit.Framework;
using Runtime.ZoneGraphData;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using ZoneGraphTestSupport;

namespace ZoneGraphTests
{
    /* Generated junctions and snapping against the stock Unreal 5.8.3 builder (Reference/junctions.json, Reference/unreal_junctions.json). */
    public class UnrealJunctionTests
    {
        [Serializable] private class LaneEntry { public float width; public int direction; public uint tags; }
        [Serializable] private class Profile { public string name; public LaneEntry[] lanes; }
        [Serializable] private class Knot { public Vector3 position, tangent; }
        [Serializable] private class Path { public Knot[] knots; }
        [Serializable] private class Road { public string name, profile; public Path[] paths; }
        [Serializable] private class Entry { public Vector3 position, forward, up; public string profile; public bool reverse; public int restrictions; }
        [Serializable] private class Junction { public string name; public uint tags; public Entry[] entries; }
        [Serializable] private class Input { public Profile[] profiles; public Road[] roads; public Junction[] junctions; }
        [Serializable] private class Link { public int lane, type, flags; }
        [Serializable] private class Lane { public string zone; public float width; public uint tags; public float length; public int startEntry, endEntry; public Link[] links; public Vector3[] points, tangents, ups; }
        [Serializable] private class Output { public Lane[] lanes; }

        private const string Folder = "Assets/Tests/ZoneGraph/Reference/";
        private const float EndTolerance = 0.002f, PathTolerance = 0.06f;

        private ZoneGraphTestBuilder _builder;
        private BlobAssetReference<ZoneGraphStorage> _graph;
        private Lane[] _expected;
        private readonly List<string> _zones = new List<string>(); // by road id - 1
        private readonly List<string> _problems = new List<string>();
        private int[] _unityLane;
        private Dictionary<string, uint> _junctionTags;

        [OneTimeSetUp]
        public void BuildAndMatch()
        {
            var input = JsonUtility.FromJson<Input>(File.ReadAllText(Folder + "junctions.json"));
            _expected = JsonUtility.FromJson<Output>(File.ReadAllText(Folder + "unreal_junctions.json")).lanes;
            var profiles = input.profiles.ToDictionary(p => p.name, p => p.lanes.Select(lane =>
                ZoneGraphTestBuilder.Lane(lane.width, (ZoneLaneDirection)lane.direction, lane.tags)).ToArray());
            _junctionTags = input.junctions.ToDictionary(junction => junction.name, junction => junction.tags);
            _builder = new ZoneGraphTestBuilder();
            foreach (var road in input.roads)
            {
                var knots = road.paths[0].knots;
                _builder.AddRoad(profiles[road.profile], knots.Select((knot, i) => new ZoneRoadPoint
                {
                    Position = knot.position, HandleIn = -knot.tangent, HandleOut = knot.tangent, Up = math.up(), Id = (ushort)i,
                }).ToArray());
                _zones.Add(road.name + "/0");
            }
            foreach (var junction in input.junctions)
            {
                _builder.AddJunction(junction.tags, junction.entries.Select((entry, i) => new ZoneJunctionEntry
                {
                    Position = entry.position, Forward = entry.forward, Up = entry.up, Profile = _builder.GetProfile(profiles[entry.profile]),
                    ReverseProfile = entry.reverse, Restrictions = (ZoneLaneRestrictions)entry.restrictions, Id = (ushort)i,
                }).ToArray());
                _zones.Add(junction.name);
            }
            _graph = _builder.Build();

            ref var graph = ref _graph.Value;
            _unityLane = Enumerable.Repeat(-1, _expected.Length).ToArray();
            var free = new HashSet<int>(Enumerable.Range(0, graph.Lanes.Length));
            for (int e = 0; e < _expected.Length; e++)
            {
                foreach (int u in free)
                {
                    if (Zone(ref graph, u) != _expected[e].zone || Distance(ref graph, u, _expected[e]) > EndTolerance) continue;
                    _unityLane[e] = u;
                    break;
                }
                if (_unityLane[e] < 0) _problems.Add($"only Unreal: {_expected[e].zone} {_expected[e].startEntry}>{_expected[e].endEntry} {_expected[e].points[0]} to {_expected[e].points[^1]}");
                free.Remove(_unityLane[e]);
            }
            foreach (int u in free) _problems.Add($"only Unity: {Zone(ref graph, u)} {graph.LaneKeys[u].StartEntry}>{graph.LaneKeys[u].EndEntry}");
        }

        [OneTimeTearDown]
        public void Dispose()
        {
            if (_graph.IsCreated) _graph.Dispose();
            _builder?.Dispose();
        }

        [Test]
        public void SameLanes() => Assert.IsEmpty(_problems, string.Join("\n", _problems));

        [Test]
        public void SameWidthTagsAndEntries() => Check((ref ZoneGraphStorage graph, int u, Lane expected) =>
        {
            var lane = graph.Lanes[u];
            var key = graph.LaneKeys[u];
            bool isJunction = !expected.zone.Contains("/");
            return math.abs(lane.Width - expected.width) < 0.001f && lane.Tags.Mask == expected.tags
                && (!isJunction || (key.StartEntry == expected.startEntry && key.EndEntry == expected.endEntry));
        });

        [Test]
        public void SamePath() => Check((ref ZoneGraphStorage graph, int u, Lane expected) =>
        {
            var lane = graph.Lanes[u];
            float worst = 0f;
            for (int i = lane.PointsBegin; i < lane.PointsEnd; i++) worst = math.max(worst, DistanceToPath(expected.points, graph.LanePoints[i]));
            var own = Enumerable.Range(lane.PointsBegin, lane.PointsEnd - lane.PointsBegin).Select(i => (Vector3)_graph.Value.LanePoints[i]).ToArray();
            foreach (var point in expected.points) worst = math.max(worst, DistanceToPath(own, point));
            return worst < PathTolerance
                && math.distance(graph.LaneTangentVectors[lane.PointsBegin], expected.tangents[0]) < 0.01f
                && math.distance(graph.LaneTangentVectors[lane.PointsEnd - 1], expected.tangents[^1]) < 0.01f
                && math.distance(graph.LaneUpVectors[lane.PointsBegin], expected.ups[0]) < 0.01f
                && math.distance(graph.LaneUpVectors[lane.PointsEnd - 1], expected.ups[^1]) < 0.01f;
        });

        /* The same crossing gets the same lanes whichever way it is turned, and in whatever order its entries were made. */
        [Test]
        public void SymmetricalCrossing_DoesNotDependOnItsRotation([Values(0, 4, 8, 12)] int restrictions)
        {
            var four = new[] { ZoneLaneDirection.Forward, ZoneLaneDirection.Forward, ZoneLaneDirection.Backward, ZoneLaneDirection.Backward }
                .Select(direction => ZoneGraphTestBuilder.Lane(3.5f, direction, 1)).ToArray();
            string first = null;
            for (int turn = 0; turn < 24; turn++)
            {
                using var builder = new ZoneGraphTestBuilder();
                var entries = Enumerable.Range(0, 4).Select(i =>
                {
                    float angle = math.radians(turn * 15f + 1f + i * 90f);
                    var outward = new float3(math.sin(angle), 0, math.cos(angle));
                    return new ZoneJunctionEntry
                    {
                        Position = new float3(300, 5, -200) + outward * 16f, Forward = -outward, Up = math.up(), Profile = builder.GetProfile(four),
                        Restrictions = (ZoneLaneRestrictions)restrictions, Id = (ushort)i,
                    };
                }).ToArray();
                if (turn % 3 == 1) (entries[0], entries[2]) = (entries[2], entries[0]);
                builder.AddJunction(0, entries);
                using var graph = builder.Build();
                ref var keys = ref graph.Value.LaneKeys;
                var names = new List<string>();
                for (int i = 0; i < keys.Length; i++) names.Add(keys[i].ToString());
                names.Sort();
                string all = string.Join(" ", names);
                first ??= all;
                Assert.IsNotEmpty(all);
                Assert.AreEqual(first, all, $"turned by {turn * 15} degrees");
            }
        }

        [Test]
        public void SameLinks()
        {
            ref var graph = ref _graph.Value;
            var expected = new List<string>();
            var actual = new List<string>();
            for (int e = 0; e < _expected.Length; e++)
            {
                foreach (var link in _expected[e].links.Where(link => !IsOnlyRoadTag(_expected[e], _expected[link.lane]))) expected.Add(Name(e, link.lane, (ZoneLaneLinkType)link.type, (ZoneLaneLinkFlags)link.flags));
                if (_unityLane[e] < 0) continue;
                var lane = graph.Lanes[_unityLane[e]];
                for (int i = lane.LinksBegin; i < lane.LinksEnd; i++)
                {
                    var link = graph.LaneLinks[i];
                    actual.Add(Name(e, Array.IndexOf(_unityLane, link.DestinationLaneIndex), link.Type, link.Flags));
                }
            }
            string[] onlyUnreal = expected.Except(actual).ToArray(), onlyUnity = actual.Except(expected).ToArray();
            Assert.IsTrue(onlyUnreal.Length + onlyUnity.Length == 0 && expected.Count == actual.Count,
                $"{expected.Count} and {actual.Count} links\n{onlyUnreal.Length} only Unreal: {string.Join("; ", onlyUnreal.Take(12))}\n{onlyUnity.Length} only Unity: {string.Join("; ", onlyUnity.Take(12))}");
        }

        /* Unreal also links car lanes with pedestrian lanes when the junction as a whole has a tag. Here that tag does not count. */
        private bool IsOnlyRoadTag(Lane a, Lane b) => a.zone == b.zone && _junctionTags.TryGetValue(a.zone, out uint tags) && (a.tags & b.tags & ~tags) == 0;

        private string Name(int from, int to, ZoneLaneLinkType type, ZoneLaneLinkFlags flags) => $"{_expected[from].zone}#{from}>{to} {type} {flags}";

        private delegate bool Comparison(ref ZoneGraphStorage graph, int unityLane, Lane expected);

        private void Check(Comparison isSame)
        {
            ref var graph = ref _graph.Value;
            var problems = new List<string>();
            for (int e = 0; e < _expected.Length; e++)
            {
                if (_unityLane[e] >= 0 && !isSame(ref graph, _unityLane[e], _expected[e])) problems.Add($"{_expected[e].zone}#{e}");
            }
            Assert.IsEmpty(problems, string.Join(" ", problems));
        }

        private string Zone(ref ZoneGraphStorage graph, int lane) => _zones[(int)graph.LaneKeys[lane].Road - 1];

        private static float Distance(ref ZoneGraphStorage graph, int u, Lane expected) => math.max(
            math.distance(graph.LanePoints[graph.Lanes[u].PointsBegin], expected.points[0]),
            math.distance(graph.LanePoints[graph.Lanes[u].PointsEnd - 1], expected.points[^1]));

        private static float DistanceToPath(Vector3[] path, float3 point)
        {
            float nearest = float.MaxValue;
            for (int i = 0; i < path.Length - 1; i++)
            {
                nearest = math.min(nearest, math.distance(point, math.lerp(path[i], path[i + 1], ZoneGraphQuery.ClosestTimeOnSegment(point, path[i], path[i + 1]))));
            }
            return nearest;
        }
    }
}
