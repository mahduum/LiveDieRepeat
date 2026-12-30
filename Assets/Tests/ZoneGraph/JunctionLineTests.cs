using System.Collections.Generic;
using Data;
using NUnit.Framework;
using PlayerTools;
using Runtime;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using ZoneGraphTestSupport;

namespace ZoneGraphTests
{
    /* The lines painted in junctions, seen as the player sees them: is there a line at a place or not. */
    public class JunctionLineTests
    {
        private static readonly ZoneLaneDesc[] TwoWay = { Lane(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Backward, 2) };
        private static readonly ZoneLaneDesc[] Wide = { Lane(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Forward, 2), Lane(ZoneLaneDirection.Backward, 3), Lane(ZoneLaneDirection.Backward, 4) };

        private AgentWorld _game;
        private RoadToolSession _tool;
        private readonly List<(float2, float2, float2)> _lines = new List<(float2, float2, float2)>();

        private static ZoneLaneDesc Lane(ZoneLaneDirection direction, ushort id) => new ZoneLaneDesc { _width = 3f, _direction = direction, _id = id, _tags = new ZoneGraphTagMask(1) };

        [SetUp]
        public void SetUp()
        {
            _game = new AgentWorld();
            _tool = new RoadToolSession(_game.World, ZoneConnectOptions.Default);
        }

        [TearDown]
        public void TearDown()
        {
            _tool.Dispose();
            _game.Dispose();
        }

        private static float3 At(float x, float z) => new float3(x, 0, z);

        private void AddRoad(ZoneLaneDesc[] lanes, params float3[] corners)
        {
            using var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(corners), Allocator.Temp);
            ZoneGraphRoads.Create(_game.Entities, _game.Profiles.GetProfile(lanes), points, false);
        }

        private void Draw(ZoneLaneDesc[] lanes, float3 from, float3 to)
        {
            _tool.SetProfile(_game.Profiles.GetProfile(lanes));
            _tool.Cursor = from;
            _tool.Refresh();
            Assert.IsTrue(_tool.PlaceStartOrBuild());
            _tool.Cursor = to;
            _tool.Refresh();
            Assert.AreEqual(ZoneRoadProblem.None, _tool.Plan.Problem);
            Assert.IsTrue(_tool.PlaceStartOrBuild());
            _game.Build();
            PaintLines();
        }

        private void PaintLines() => PaintLines(ref _game.Graph.Value);

        private void PaintLines(ref ZoneGraphStorage graph)
        {
            var mesh = new Mesh();
            ZoneGraphMesh.Fill(mesh, ref graph, null, 0f);
            Vector3[] points = mesh.vertices;
            int[] triangles = mesh.GetTriangles(1);
            Object.DestroyImmediate(mesh);
            _lines.Clear();
            for (int i = 0; i < triangles.Length; i += 3)
            {
                Vector3 a = points[triangles[i]], b = points[triangles[i + 1]], c = points[triangles[i + 2]];
                Assert.That(Vector3.Cross(b - a, c - a).y, Is.GreaterThan(-1e-4f), "visible from above");
                Assert.That(math.min(a.y, math.min(b.y, c.y)), Is.GreaterThan(0.01f), "above the surface");
                _lines.Add((Flat(a), Flat(b), Flat(c)));
            }
        }

        private bool HasLine(float x, float z)
        {
            var place = new float2(x, z);
            foreach (var (a, b, c) in _lines)
            {
                float u = Cross(b - a, place - a), v = Cross(c - b, place - b), w = Cross(a - c, place - c);
                if (u >= 0f && v >= 0f && w >= 0f || u <= 0f && v <= 0f && w <= 0f) return true;
            }
            return false;
        }

        private static float2 Flat(Vector3 point) => new float2(point.x, point.z);
        private static float Cross(float2 a, float2 b) => a.x * b.y - a.y * b.x;

        /* Every 0.4 m, so that no gap is missed. */
        private void AssertLine(float3 from, float3 to, bool expected)
        {
            int steps = (int)math.ceil(math.distance(from, to) / 0.4f);
            for (int i = 0; i <= steps; i++)
            {
                // slightly off the middle, where the triangles of two lines meet
                float3 place = math.lerp(from, to, (i + 0.31f) / (steps + 1f));
                Assert.AreEqual(expected, HasLine(place.x + 0.013f, place.z + 0.017f), $"line at {place}");
            }
        }

        [Test]
        public void SideRoad_LeavesTheLinesOfTheMainRoad_AndOpensItsEdge()
        {
            AddRoad(Wide, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(TwoWay, At(0, -1), At(0, -60));
            foreach (float z in new[] { -3f, 0f, 3f }) AssertLine(At(-50, z), At(50, z), true);
            AssertLine(At(-50, 6), At(50, 6), true);
            AssertLine(At(-2.5f, -6), At(2.5f, -6), false);
        }

        [Test]
        public void Crossing_HasTheLinesOfBothRoads()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(TwoWay, At(0, -60), At(0, 60));
            AssertLine(At(-50, 0), At(50, 0), true);
            AssertLine(At(0, -50), At(0, 50), true);
            Assert.IsFalse(HasLine(1.5f, 1.5f));
            foreach (float side in new[] { -3f, 3f })
            {
                foreach (int half in new[] { -1, 1 }) // in the middle is the line of the other road
                {
                    AssertLine(At(half * 0.3f, side), At(half * 2, side), false);
                    AssertLine(At(side, half * 0.3f), At(side, half * 2), false);
                }
            }
        }

        [Test]
        public void AddedLane_KeepsTheOtherLines_AndHasNoneWhereItMerges()
        {
            AddRoad(Wide, At(-80, 0), At(80, 0));
            _game.Build();
            Draw(TwoWay, At(-30, -7), At(30, -7));
            foreach (float z in new[] { 6f, 3f, 0f, -3f }) AssertLine(At(-70, z), At(70, z), true);
            AssertLine(At(-24, -9), At(24, -9), true); // the tapers are 10 m long, their middle is where the lane was drawn to
            AssertLine(At(-24, -6), At(24, -6), true);
            for (float x = 25.5f; x < 35f; x += 1f)
            {
                // the edge of the road goes from -9 to -6 without a gap
                int found = 0;
                for (float z = -9.05f; z <= -5.95f; z += 0.05f) found += HasLine(x, z) ? 1 : 0;
                Assert.That(found, Is.InRange(1, 8), $"one line at x = {x}");
            }
        }

        [Test]
        public void WideRoad_GoesOnAsANarrowOne_WithTheLineBetweenDirections()
        {
            AddRoad(Wide, At(-60, 0), At(0, 0));
            _game.Build();
            Draw(TwoWay, At(0, 0), At(60, 0));
            AssertLine(At(-50, 0), At(50, 0), true);
            foreach (float x in new[] { -5f, 0.1f, 5f }) Assert.That(CountLines(x, -8f, 8f, false), Is.EqualTo(3), $"both edges and the middle at x = {x}");
        }

        [Test]
        public void SideRoad_HasRoundCorners()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(TwoWay, At(0, -1), At(0, -60));
            for (float z = -3.2f; z > -10f; z -= 0.25f) // further away are arrows
            {
                Assert.That(CountLines(z, -15f, -0.2f, true), Is.EqualTo(1), $"left corner at z = {z}");
                Assert.That(CountLines(z, 0.2f, 15f, true), Is.EqualTo(1), $"right corner at z = {z}");
            }
        }

        [Test]
        public void OtherLaneWidths_AreMetExactly([Values] bool isOneWay)
        {
            var narrow = isOneWay ? new[] { Lane(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Forward, 2) } : TwoWay;
            var broad = (ZoneLaneDesc[])narrow.Clone();
            for (int i = 0; i < broad.Length; i++) broad[i]._width = 3.5f;
            PaintJunction(Entry(0, At(-6, 0), At(1, 0), narrow), Entry(1, At(6, 0), At(-1, 0), Turned(broad)));
            AssertLine(At(-6, 0), At(6, 0), true);
            foreach (float x in new[] { -5.5f, -3f, 0f, 3f, 5.5f }) Assert.That(CountLines(x, -1f, 1f, false), Is.EqualTo(1), $"one line at x = {x}");
        }

        [Test]
        public void Pavement_IsOpenAtTheSideRoad()
        {
            var street = new[] { Pavement(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Forward, 2), Lane(ZoneLaneDirection.Backward, 3), Pavement(ZoneLaneDirection.Backward, 4) };
            PaintJunction(Entry(0, At(-10, 0), At(1, 0), street), Entry(1, At(10, 0), At(-1, 0), street), Entry(2, At(0, -10), At(0, 1), TwoWay));
            AssertLine(At(-10, 0), At(10, 0), true);
            AssertLine(At(-10, 3), At(10, 3), true); // the side without the road
            AssertLine(At(-0.8f, -3), At(0.8f, -3), false);
        }

        [Test]
        public void HandDrawnPaths_SideBySide([Values] bool isOpposite)
        {
            var paths = new[] { ZoneGraphTestBuilder.Polyline(At(-10, 1.5f), At(10, 1.5f)), isOpposite ? ZoneGraphTestBuilder.Polyline(At(10, -1.5f), At(-10, -1.5f)) : ZoneGraphTestBuilder.Polyline(At(-10, -1.5f), At(10, -1.5f)) };
            PaintPaths(new[] { Lane(ZoneLaneDirection.Forward, 1) }, paths);
            foreach (float z in new[] { -3f, 0f, 3f }) AssertLine(At(-9.9f, z), At(9.9f, z), true);
        }

        [Test]
        public void HandDrawnPaths_ThatPart_HaveOnlyTheLinesOfTheStraightOne()
        {
            PaintPaths(TwoWay, ZoneGraphTestBuilder.Polyline(At(0, 0), At(30, 0)), ZoneGraphTestBuilder.Polyline(At(0, 0), At(5, 0), At(30, -14)));
            AssertLine(At(0, 0), At(30, 0), true);
            AssertLine(At(12f, -3.92f), At(20f, -8.4f), false); // the middle of the other one
        }

        [Test]
        public void Fork_HasNoLinesBetweenItsLanes()
        {
            // both ways on are equally straight, so neither is the opposite side
            var arms = new[] { (At(0, -10), At(0, 1)), (At(-6, 10), At(0.5f, -1)), (At(6, 10), At(-0.5f, -1)) };
            foreach (var order in new[] { new[] { 0, 1, 2 }, new[] { 1, 0, 2 }, new[] { 2, 1, 0 } })
            {
                var entries = new ZoneJunctionEntry[3];
                for (int i = 0; i < 3; i++) entries[i] = Entry((ushort)i, arms[order[i]].Item1, arms[order[i]].Item2, TwoWay);
                PaintJunction(entries);
                Assert.IsNotEmpty(_lines);
                AssertLine(At(0, -9), At(0, -5), false);
            }
        }

        private static ZoneLaneDesc Pavement(ZoneLaneDirection direction, ushort id) => new ZoneLaneDesc { _width = 2f, _direction = direction, _id = id, _tags = new ZoneGraphTagMask(2) };

        /* The lanes as seen from the other end of the road. */
        private static ZoneLaneDesc[] Turned(ZoneLaneDesc[] lanes)
        {
            var turned = (ZoneLaneDesc[])lanes.Clone();
            System.Array.Reverse(turned);
            for (int i = 0; i < turned.Length; i++) turned[i]._direction = turned[i]._direction == ZoneLaneDirection.Forward ? ZoneLaneDirection.Backward : ZoneLaneDirection.Forward;
            return turned;
        }

        private ZoneJunctionEntry Entry(ushort id, float3 position, float3 forward, ZoneLaneDesc[] lanes)
            => new ZoneJunctionEntry { Id = id, Position = position, Forward = math.normalize(forward), Up = math.up(), Profile = _game.Profiles.GetProfile(lanes) };

        private void PaintJunction(params ZoneJunctionEntry[] entries)
        {
            using var builder = new ZoneGraphTestBuilder();
            builder.AddJunction(0, entries);
            using var graph = builder.Build();
            PaintLines(ref graph.Value);
        }

        private void PaintPaths(ZoneLaneDesc[] lanes, params ZoneRoadPoint[][] paths)
        {
            using var builder = new ZoneGraphTestBuilder();
            builder.AddJunction(lanes, paths);
            using var graph = builder.Build();
            PaintLines(ref graph.Value);
        }

        /* How many lines one meets going from one side to the other, along x at one z or the other way round. */
        private int CountLines(float at, float from, float to, bool alongX)
        {
            int count = 0;
            bool wasLine = false;
            for (float t = from; t <= to; t += 0.03f)
            {
                bool isLine = alongX ? HasLine(t, at) : HasLine(at, t);
                if (isLine && !wasLine) count++;
                wasLine = isLine;
            }
            return count;
        }
    }
}
