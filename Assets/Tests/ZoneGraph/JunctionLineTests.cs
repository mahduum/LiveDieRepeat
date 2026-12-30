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

        private void PaintLines()
        {
            var mesh = new Mesh();
            ZoneGraphMesh.Fill(mesh, ref _game.Graph.Value, null, 0f);
            Vector3[] points = mesh.vertices;
            int[] triangles = mesh.GetTriangles(1);
            Object.DestroyImmediate(mesh);
            _lines.Clear();
            for (int i = 0; i < triangles.Length; i += 3) _lines.Add((Flat(points[triangles[i]]), Flat(points[triangles[i + 1]]), Flat(points[triangles[i + 2]])));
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
        public void Fork_HasNoLinesBetweenItsLanes()
        {
            // both ways on are equally straight, so neither is the opposite side
            var junction = _game.Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint), typeof(ZoneJunctionEntry));
            _game.Entities.SetComponentData(junction, new ZoneRoad { Id = 1UL << 63 | 1, Type = ZoneShapeType.Junction });
            var entries = _game.Entities.GetBuffer<ZoneJunctionEntry>(junction);
            var arms = new[] { (At(0, -10), At(0, 1)), (At(-6, 10), math.normalize(At(0.5f, -1))), (At(6, 10), math.normalize(At(-0.5f, -1))) };
            foreach (var (position, forward) in arms) entries.Add(new ZoneJunctionEntry { Id = (ushort)entries.Length, Position = position, Forward = forward, Up = math.up(), Profile = _game.Profiles.GetProfile(TwoWay) });
            _game.Build();
            PaintLines();
            Assert.IsNotEmpty(_lines);
            AssertLine(At(0, -9), At(0, -5), false);
        }
    }
}
