using System.Collections.Generic;
using System.Linq;
using Data;
using NUnit.Framework;
using PlayerTools;
using Runtime;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using ZoneGraphTestSupport;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTests
{
    /* Connection options, plans and the player's road tool. `designer`: the existing roads are baked ones, which must make no difference. */
    [TestFixture(128f, true)]
    [TestFixture(128f, false)]
    [TestFixture(15f, true)]
    public class RoadToolTests
    {
        private static readonly ZoneLaneDesc[] TwoWay = { Lane(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Backward, 2) };
        private static readonly ZoneLaneDesc[] Wide = { Lane(ZoneLaneDirection.Forward, 1), Lane(ZoneLaneDirection.Forward, 2), Lane(ZoneLaneDirection.Backward, 3), Lane(ZoneLaneDirection.Backward, 4) };
        private static readonly ZoneLaneDesc[] Rail = { new ZoneLaneDesc { _width = 3f, _direction = ZoneLaneDirection.Forward, _id = 1, _tags = new ZoneGraphTagMask(8) }, new ZoneLaneDesc { _width = 3f, _direction = ZoneLaneDirection.Backward, _id = 2, _tags = new ZoneGraphTagMask(8) } };

        private static ZoneLaneDesc Lane(ZoneLaneDirection direction, ushort id) => new ZoneLaneDesc { _width = 3f, _direction = direction, _id = id, _tags = new ZoneGraphTagMask(1) };

        private const ulong Baked = 1UL << 63;

        private readonly float _regionSize;
        private readonly bool _isDesigner;
        private AgentWorld _game;
        private RoadToolSession _tool;
        private ulong _lastBaked;
        private int _geometriesBefore, _blobsBefore;

        public RoadToolTests(float regionSize, bool isDesigner)
        {
            _regionSize = regionSize;
            _isDesigner = isDesigner;
        }

        private EntityManager Entities => _game.Entities;
        private ref ZoneGraphStorage Graph => ref _game.Graph.Value;

        [SetUp]
        public void SetUp()
        {
            _geometriesBefore = RoadGeometry.LiveCount;
            _blobsBefore = ZoneGraph.LiveBlobCount;
            AgentWorld.RegionSize = _regionSize;
            _game = new AgentWorld();
            _lastBaked = Baked;
            _tool = new RoadToolSession(_game.World, ZoneConnectOptions.Default);
            _tool.SetProfile(_game.Profiles.GetProfile(TwoWay));
        }

        [TearDown]
        public void TearDown()
        {
            _tool.Dispose();
            _game.Dispose();
            AgentWorld.RegionSize = ZoneGraphBuildSettings.DefaultRegionSize;
            Assert.AreEqual(_blobsBefore, ZoneGraph.LiveBlobCount, "graph blobs leaked or freed twice");
            Assert.AreEqual(_geometriesBefore, RoadGeometry.LiveCount, "lane geometry leaked");
        }

        #region Helpers

        private ulong AddRoad(ZoneLaneDesc[] lanes, params float3[] corners) => AddRoad(lanes, false, corners);

        private ulong AddRoad(ZoneLaneDesc[] lanes, bool isClosed, params float3[] corners)
        {
            if (_isDesigner)
            {
                _game.AddRoad(++_lastBaked, lanes, isClosed, 0, corners);
                return _lastBaked;
            }
            using var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(corners), Allocator.Temp);
            return Entities.GetComponentData<ZoneRoad>(ZoneGraphRoads.Create(Entities, _game.Profiles.GetProfile(lanes), points, isClosed)).Id;
        }

        private static float3 At(float x, float z) => new float3(x, 0, z);

        private void Move(float3 cursor)
        {
            _tool.Cursor = cursor;
            _tool.Refresh();
        }

        private static void Pick(ZoneConnectionChoice choice, ZoneConnectionType type)
        {
            int index = choice.Options.ToList().FindIndex(option => option.Type == type);
            Assert.That(index, Is.GreaterThanOrEqualTo(0), $"no option {type}: {string.Join(", ", choice.Options.Select(option => option.Type))}");
            choice.Select(index);
        }

        /* Draws from one place to another; the ends are connected as asked. */
        private void Draw(float3 from, ZoneConnectionType start, float3 to, ZoneConnectionType end)
        {
            Move(from);
            Pick(_tool.Start, start);
            Assert.IsTrue(_tool.PlaceStartOrBuild());
            Move(to);
            Pick(_tool.End, end);
            Pick(_tool.Start, start);
            _tool.Refresh();
        }

        private void BuildRoad()
        {
            Assert.AreEqual(ZoneRoadProblem.None, _tool.Plan.Problem);
            ulong[] before = Ids();
            var preview = CopyPreview(out int previewLanes, out var touched);
            Assert.IsTrue(_tool.PlaceStartOrBuild());
            _game.Build();
            CheckGraph();
            // what was shown is what was built
            int lanes = 0;
            var after = Ids();
            for (int i = 0; i < Graph.Lanes.Length; i++)
            {
                ulong id = Graph.LaneKeys[i].Road;
                if (touched.Contains(id) && before.Contains(id) || !before.Contains(id)) lanes++;
            }
            Assert.AreEqual(previewLanes, lanes, "lanes shown and built");
            foreach (var point in preview)
            {
                var search = new ZoneGraphQuery.LaneSearch { Bounds = new AABB { Center = point, Extents = 10f } };
                Assert.IsTrue(ZoneGraphQuery.FindNearestLane(ref Graph, search, out _, out float distanceSq));
                Assert.That(math.sqrt(distanceSq), Is.LessThan(0.05f), $"shown at {point}, but not built");
            }
        }

        private List<float3> CopyPreview(out int lanes, out HashSet<ulong> touched)
        {
            touched = new HashSet<ulong>(_tool.PreviewIds);
            ref var graph = ref _tool.Preview.Value;
            lanes = 0;
            var points = new List<float3>();
            for (int i = 0; i < graph.Lanes.Length; i++)
            {
                if (!touched.Contains(graph.LaneKeys[i].Road)) continue;
                lanes++;
                for (int k = graph.Lanes[i].PointsBegin; k < graph.Lanes[i].PointsEnd; k++) points.Add(graph.LanePoints[k]);
            }
            return points;
        }

        private ulong[] Ids()
        {
            var ids = new HashSet<ulong>();
            using var query = Entities.CreateEntityQuery(typeof(ZoneRoad));
            using var roads = query.ToEntityArray(Allocator.Temp);
            foreach (var road in roads)
            {
                var current = ZoneGraphRoads.GetCurrentRoad(Entities, road); // null for a baked road that was removed
                if (current != Entity.Null) ids.Add(Entities.GetComponentData<ZoneRoad>(current).Id);
            }
            return ids.ToArray();
        }

        /* Linked lanes touch, and no number is broken. */
        private void CheckGraph()
        {
            for (int i = 0; i < Graph.LanePoints.Length; i++) Assert.IsTrue(math.all(math.isfinite(Graph.LanePoints[i])));
            for (int i = 0; i < Graph.Lanes.Length; i++)
            {
                for (int k = Graph.Lanes[i].LinksBegin; k < Graph.Lanes[i].LinksEnd; k++)
                {
                    var link = Graph.LaneLinks[k];
                    if (link.Type != ZoneLaneLinkType.Outgoing) continue;
                    float3 end = Graph.LanePoints[Graph.Lanes[i].PointsEnd - 1], start = Graph.LanePoints[Graph.Lanes[link.DestinationLaneIndex].PointsBegin];
                    Assert.That(math.distance(end, start), Is.LessThan(0.3f), "linked lanes with a gap");
                }
            }
        }

        /* Whether somebody can drive from a lane near one place to a lane near the other. */
        private bool CanDrive(float3 from, float3 to)
        {
            var starts = LanesNear(from);
            var goals = LanesNear(to);
            Assert.IsNotEmpty(starts, $"no lane at {from}");
            Assert.IsNotEmpty(goals, $"no lane at {to}");
            var open = new Queue<int>(starts);
            var seen = new HashSet<int>(starts);
            while (open.Count > 0)
            {
                int lane = open.Dequeue();
                if (goals.Contains(lane)) return true;
                for (int k = Graph.Lanes[lane].LinksBegin; k < Graph.Lanes[lane].LinksEnd; k++)
                {
                    var link = Graph.LaneLinks[k];
                    if (link.Type == ZoneLaneLinkType.Outgoing && seen.Add(link.DestinationLaneIndex)) open.Enqueue(link.DestinationLaneIndex);
                }
            }
            return false;
        }

        private List<int> LanesNear(float3 place)
        {
            var result = new List<int>();
            for (int i = 0; i < Graph.Lanes.Length; i++)
            {
                for (int k = Graph.Lanes[i].PointsBegin; k < Graph.Lanes[i].PointsEnd - 1; k++)
                {
                    float t = ZoneGraphQuery.ClosestTimeOnSegment(place, Graph.LanePoints[k], Graph.LanePoints[k + 1]);
                    if (math.distance(math.lerp(Graph.LanePoints[k], Graph.LanePoints[k + 1], t), place) > 2f) continue;
                    result.Add(i);
                    break;
                }
            }
            return result;
        }

        private void AssertBothWays(float3 a, float3 b)
        {
            Assert.IsTrue(CanDrive(a, b), $"{a} -> {b}");
            Assert.IsTrue(CanDrive(b, a), $"{b} -> {a}");
        }

        /* From the finished graph alone: lanes of different roads, junctions left out, are never on top of each other. `drawnCrossing`: where the level had roads
           that cross without a junction. */
        private void AssertNoOverlaps(float3? drawnCrossing = null)
        {
            var lanes = new List<int>();
            for (int i = 0; i < Graph.Lanes.Length; i++) if (!Graph.Zones[Graph.Lanes[i].ZoneIndex].IsJunction) lanes.Add(i);
            foreach (int a in lanes)
            {
                foreach (int b in lanes)
                {
                    if (Graph.LaneKeys[a].Road == Graph.LaneKeys[b].Road) continue;
                    float limit = (Graph.Lanes[a].Width + Graph.Lanes[b].Width) * 0.5f - 0.75f;
                    for (int i = Graph.Lanes[a].PointsBegin; i < Graph.Lanes[a].PointsEnd - 1; i++)
                    {
                        float3 from = Graph.LanePoints[i], to = Graph.LanePoints[i + 1];
                        int steps = math.max(1, (int)math.distance(from, to));
                        for (int k = 0; k <= steps; k++)
                        {
                            float3 point = math.lerp(from, to, (float)k / steps);
                            if (drawnCrossing.HasValue && math.distance(point, drawnCrossing.Value) < 12f) continue;
                            for (int m = Graph.Lanes[b].PointsBegin; m < Graph.Lanes[b].PointsEnd - 1; m++)
                            {
                                float3 c = Graph.LanePoints[m], d = Graph.LanePoints[m + 1];
                                float time = ZoneGraphQuery.ClosestTimeOnSegment(point, c, d);
                                // beside the other lane, not before or behind it
                                if (time <= 0f && m == Graph.Lanes[b].PointsBegin || time >= 1f && m == Graph.Lanes[b].PointsEnd - 2) continue;
                                if (math.distance(point, math.lerp(c, d, time)) < limit) Assert.Fail($"lanes of {Graph.LaneKeys[a]} and {Graph.LaneKeys[b]} overlap at {point}");
                            }
                        }
                    }
                }
            }
        }

        private int CountLanes(ulong road) => Enumerable.Range(0, Graph.Lanes.Length).Count(i => Graph.LaneKeys[i].Road == road);

        private Dictionary<LaneKey, float3> MiddlesOfLanes(ulong road)
        {
            var result = new Dictionary<LaneKey, float3>();
            for (int i = 0; i < Graph.Lanes.Length; i++)
            {
                if (Graph.LaneKeys[i].Road == road) result.Add(Graph.LaneKeys[i], (Graph.LanePoints[Graph.Lanes[i].PointsBegin] + Graph.LanePoints[Graph.Lanes[i].PointsEnd - 1]) * 0.5f);
            }
            return result;
        }

        private void DrawLane(float3 from, float3 to)
        {
            Move(from);
            Assert.IsTrue(_tool.PlaceStartOrBuild());
            Move(to);
            Assert.IsTrue(_tool.AddsLane, $"no lane option: {string.Join(", ", _tool.End.Options.Select(option => option.Type))}");
        }

        #endregion

        [Test]
        public void Lane_IsAddedAlongTheWholeRoad([Values] bool onTheRight, [Values] bool drawnBackwards)
        {
            ulong road = AddRoad(TwoWay, At(-40, 0), At(40, 0));
            _game.Build();
            var before = MiddlesOfLanes(road);
            float z = onTheRight ? -4f : 4f; // the road goes to +x, so its right side is at -z
            DrawLane(At(drawnBackwards ? 38 : -38, z), At(drawnBackwards ? -38 : 38, z));
            BuildRoad();
            Assert.AreEqual(1, Ids().Length, "no new road");
            var after = MiddlesOfLanes(road);
            Assert.AreEqual(3, after.Count);
            foreach (var (key, middle) in before) Assert.That(math.distance(middle, after[key]), Is.LessThan(0.01f), "the other lanes stay");
            var added = after.Single(pair => !before.ContainsKey(pair.Key)).Value;
            Assert.That(added.z, Is.EqualTo(onTheRight ? -4.5f : 4.5f).Within(0.01f));
        }

        [Test]
        public void Lane_IsAddedAlongAPart()
        {
            ulong road = AddRoad(Wide, At(-80, 0), At(80, 0));
            _game.Build();
            DrawLane(At(-30, -7), At(30, -7));
            BuildRoad();
            Assert.AreEqual(5, Ids().Length, "3 parts and 2 tapers");
            Assert.AreEqual(4, CountLanes(road));
            Assert.AreEqual(5, LanesNear(At(0, 0)).Count + LanesNear(At(0, -4.5f)).Count + LanesNear(At(0, -7.5f)).Count + LanesNear(At(0, 4.5f)).Count, "lanes in the middle");
            AssertBothWays(At(-75, 0), At(75, 0));
            Assert.IsTrue(CanDrive(At(-75, -4.5f), At(0, -7.5f)), "onto the new lane");
            Assert.IsTrue(CanDrive(At(0, -7.5f), At(75, -4.5f)), "and back");
            AssertNoOverlaps();
        }

        [Test]
        public void Lane_CanBeAddedAgain()
        {
            ulong road = AddRoad(TwoWay, At(-40, 0), At(40, 0));
            _game.Build();
            for (int lanes = 3; lanes < 6; lanes++)
            {
                DrawLane(At(-38, -4 - (lanes - 3) * 3), At(38, -4 - (lanes - 3) * 3));
                BuildRoad();
                Assert.AreEqual(lanes, CountLanes(road));
            }
        }

        [Test]
        public void Lane_AtARing([Values] bool acrossTheSeam)
        {
            AddRoad(TwoWay, true, At(-40, -40), At(40, -40), At(40, 40), At(-40, 40));
            _game.Build();
            if (acrossTheSeam)
            {
                // round the corner where the ring starts
                Move(At(-44, -5));
                _tool.PlaceStartOrBuild();
                Move(At(-44, -33));
                Assert.IsTrue(_tool.AddBend());
                Move(At(-33, -44));
                Assert.IsTrue(_tool.AddBend());
                Move(At(-5, -44));
            }
            else
            {
                Move(At(-20, -44));
                _tool.PlaceStartOrBuild();
                Move(At(20, -44));
            }
            Assert.IsTrue(_tool.AddsLane);
            BuildRoad();
            Assert.AreEqual(4, Ids().Length, "2 parts and 2 tapers");
            AssertBothWays(At(40, 0), At(-40, 0));
            AssertNoOverlaps();
        }

        [Test]
        public void Lane_AtAJunction_MovesTheSideRoadBack()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(At(0, -1), ZoneConnectionType.RoadMiddle, At(0, -60), ZoneConnectionType.None);
            BuildRoad();
            int count = Ids().Length;
            for (int lane = 0; lane < 3; lane++)
            {
                DrawLane(At(-58, -4 - lane * 3), At(58, -4 - lane * 3)); // through the junction, so the roads on both sides get wider
                BuildRoad();
                Assert.AreEqual(count, Ids().Length);
                AssertNoOverlaps();
                AssertBothWays(At(-55, 0), At(55, 0));
                float outer = -4.5f - lane * 3;
                Assert.IsTrue(CanDrive(At(-55, outer), At(0, -55)), "right turn from the new lane");
                Assert.IsTrue(CanDrive(At(0, -55), At(55, outer)), "right turn onto the new lane");
                Assert.IsTrue(CanDrive(At(0, -55), At(-55, 1.5f)), "left turn out of the side road");
                Assert.IsTrue(CanDrive(At(55, 1.5f), At(0, -55)), "left turn");
            }
            Assert.IsTrue(CanDrive(At(-55, -10.5f), At(55, -10.5f)), "the last lane goes on behind the junction");
        }

        [Test]
        public void Lane_WhereTheRoadGoesOnWithoutAJunction()
        {
            AddRoad(TwoWay, At(-60, 0), At(0, 0));
            AddRoad(TwoWay, At(0, 0), At(60, 0));
            _game.Build();
            AssertBothWays(At(-55, 0), At(55, 0));
            DrawLane(At(-55, -4), At(-2, -4));
            BuildRoad();
            Assert.AreEqual(3, Ids().Length, "a taper between the two");
            AssertBothWays(At(-55, 0), At(55, 0));
            AssertNoOverlaps();
        }

        [Test]
        public void Lane_KeepsAgentsAndClosedLanes()
        {
            ulong road = AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            var agent = _game.AddAgent(At(-40, -1.5f));
            _game.Run(3);
            var key = _game.Key(agent);
            var closed = new LaneKey { Road = road, StartEntry = 1, EndEntry = 0, Ordinal = 2 };
            ZoneGraphRoads.SetLaneClosed(Entities, closed, true);
            DrawLane(At(-58, -4), At(58, -4));
            BuildRoad();
            Assert.AreEqual(key, _game.Key(agent));
            Assert.IsTrue(ZoneGraphRoads.GetClosedLanes(Entities).Contains(closed));
            _game.Run(20);
            Assert.IsFalse(_game.IsLost(agent));
        }

        [Test]
        public void Lane_CanBeRefused_ForASeparateRoad()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            DrawLane(At(-40, -5), At(40, -5));
            Pick(_tool.End, ZoneConnectionType.None);
            _tool.Refresh();
            Assert.IsFalse(_tool.AddsLane);
            Assert.IsFalse(_tool.CanBuild, "it would lie on the other road");
            _tool.Cancel();
            // the edges just touch
            Draw(At(-40, -6), ZoneConnectionType.None, At(40, -6), ZoneConnectionType.None);
            BuildRoad();
            Assert.AreEqual(2, Ids().Length);
            AssertNoOverlaps();
        }

        [Test]
        public void Overlap_OfTheEdges_IsRefused()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(At(0, 40), ZoneConnectionType.None, At(0, 5), ZoneConnectionType.None);
            Assert.IsTrue(_tool.CanBuild, "ends before the road");
            Move(At(0, 1.5f));
            Pick(_tool.End, ZoneConnectionType.None);
            _tool.Refresh();
            Assert.AreEqual(ZoneRoadProblem.Overlap, _tool.Plan.Problem, "ends on the road");
            Assert.AreEqual(ZoneRoadProblem.Overlap, _tool.End.Options.Single(option => option.Type == ZoneConnectionType.None).Problem, "and the list says so");
            _tool.Cancel();
            // the centre lines never meet
            Draw(At(-70, 30), ZoneConnectionType.None, At(56, 4), ZoneConnectionType.None);
            Assert.AreEqual(ZoneRoadProblem.Overlap, _tool.Plan.Problem);
        }

        [Test]
        public void PassingOver_IsAllowedOnlyFromSideToSide()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            _tool.ConnectCrossings = false;
            Draw(At(0, 40), ZoneConnectionType.None, At(0, -40), ZoneConnectionType.None);
            Assert.IsTrue(_tool.CanBuild);
            Move(At(0, -1));
            Pick(_tool.End, ZoneConnectionType.None);
            _tool.Refresh();
            Assert.AreEqual(ZoneRoadProblem.Overlap, _tool.Plan.Problem);
        }

        [Test]
        public void Lane_AroundARing([Values(-5f, 0f, 12f)] float drawnFurther)
        {
            ulong ring = AddRoad(TwoWay, true, At(-40, -40), At(40, -40), At(40, 40), At(-40, 40));
            _game.Build();
            Move(At(0, -42));
            _tool.PlaceStartOrBuild();
            foreach (var corner in new[] { At(31, -42), At(42, -31), At(42, 31), At(31, 42), At(-31, 42), At(-42, 31), At(-42, -31), At(-31, -42) })
            {
                Move(corner);
                Assert.IsTrue(_tool.AddBend());
            }
            Move(At(drawnFurther, -42));
            Assert.IsTrue(_tool.AddsLane, string.Join(", ", _tool.End.Options.Select(option => $"{option.Type}: {option.Problem}")));
            BuildRoad();
            Assert.AreEqual(1, Ids().Length, "no taper anywhere");
            Assert.AreEqual(3, CountLanes(ring));
        }

        [Test]
        public void Lane_AlongACurve_LeavesTheOthersInPlace([Values] bool onTheRight)
        {
            ZoneRoadPoint Point(float x, float z, float3 handle) => new ZoneRoadPoint { Position = At(x, z), HandleIn = -handle, HandleOut = handle, Up = math.up() };
            using (var points = new NativeArray<ZoneRoadPoint>(new[] { Point(0, 0, At(10, 0)), Point(30, 0, At(9, 4.5f)), Point(50, 25, At(9, 4.5f)), Point(80, 25, At(10, 0)) }, Allocator.Temp))
                ZoneGraphRoads.Create(Entities, _game.Profiles.GetProfile(TwoWay), points);
            _game.Build();
            ulong road = Graph.LaneKeys[0].Road;
            float3[] Sample(LaneKey key)
            {
                int lane = Enumerable.Range(0, Graph.Lanes.Length).Single(i => Graph.LaneKeys[i].Equals(key));
                return Enumerable.Range(Graph.Lanes[lane].PointsBegin, Graph.Lanes[lane].PointsEnd - Graph.Lanes[lane].PointsBegin).Select(i => Graph.LanePoints[i]).ToArray();
            }
            var keys = MiddlesOfLanes(road).Keys.ToArray();
            var before = keys.ToDictionary(key => key, Sample);
            for (int lane = 0; lane < 2; lane++)
            {
                float side = (onTheRight ? -1f : 1f) * (4 + lane * 3);
                Move(At(1, side));
                _tool.PlaceStartOrBuild();
                Move(At(30, side));
                _tool.AddBend();
                Move(At(50 - side * 0.7f, 25 + side * 0.7f));
                _tool.AddBend();
                Move(At(79, 25 + side));
                Assert.IsTrue(_tool.AddsLane);
                BuildRoad();
            }
            Assert.AreEqual(4, CountLanes(road));
            foreach (var key in keys)
            {
                var now = Sample(key);
                foreach (var point in before[key])
                {
                    float distance = Enumerable.Range(0, now.Length - 1).Min(i => math.distance(point, math.lerp(now[i], now[i + 1], ZoneGraphQuery.ClosestTimeOnSegment(point, now[i], now[i + 1]))));
                    Assert.That(distance, Is.LessThan(0.12f), $"{key} at {point}"); // 5 cm of it come from the simplified lanes
                }
            }
        }

        /* Where the lanes of a road lead: the road at the end of each lane through the junction. */
        private string[] WaysFrom(float3 place)
        {
            var result = new List<string>();
            foreach (int lane in LanesNear(place))
            {
                for (int k = Graph.Lanes[lane].LinksBegin; k < Graph.Lanes[lane].LinksEnd; k++)
                {
                    var link = Graph.LaneLinks[k];
                    if (link.Type != ZoneLaneLinkType.Outgoing) continue;
                    int through = link.DestinationLaneIndex;
                    for (int m = Graph.Lanes[through].LinksBegin; m < Graph.Lanes[through].LinksEnd; m++)
                    {
                        var next = Graph.LaneLinks[m];
                        if (next.Type == ZoneLaneLinkType.Outgoing) result.Add($"{Graph.LaneKeys[lane]} to {Graph.LaneKeys[next.DestinationLaneIndex]}");
                    }
                }
            }
            return result.Distinct().OrderBy(text => text).ToArray();
        }

        [Test]
        public void Lane_AtOneArm_KeepsTheWaysOfOtherTraffic()
        {
            AddRoad(Wide, At(-80, 0), At(80, 0));
            _game.Build();
            Draw(At(0, -1), ZoneConnectionType.RoadMiddle, At(0, -60), ZoneConnectionType.None);
            BuildRoad();
            string[] first = WaysFrom(At(60, 1.5f)), second = WaysFrom(At(60, 4.5f));
            Assert.IsNotEmpty(first);
            DrawLane(At(-78, -7), At(-12, -7));
            BuildRoad();
            CollectionAssert.AreEqual(first, WaysFrom(At(60, 1.5f)));
            CollectionAssert.AreEqual(second, WaysFrom(At(60, 4.5f)));
            AssertNoOverlaps();
        }

        [Test]
        public void Lane_OfAStreetWithPavements_IsForCars()
        {
            var pavement = new ZoneLaneDesc { _width = 2f, _direction = ZoneLaneDirection.Forward, _id = 1, _tags = new ZoneGraphTagMask(2) };
            var lanes = new[] { pavement, Lane(ZoneLaneDirection.Forward, 2), Lane(ZoneLaneDirection.Backward, 3), pavement };
            lanes[3]._id = 4;
            ulong road = AddRoad(lanes, At(-60, 0), At(60, 0));
            _game.Build();
            _tool.SetProfile(_game.Profiles.GetProfile(lanes));
            DrawLane(At(-58, -8), At(58, -8));
            BuildRoad();
            var made = Enumerable.Range(0, Graph.Lanes.Length).Where(i => Graph.LaneKeys[i].Road == road).ToArray();
            Assert.AreEqual(3, made.Count(i => Graph.Lanes[i].Tags.Mask == 1), "lanes for cars");
            Assert.AreEqual(2, made.Count(i => Graph.Lanes[i].Tags.Mask == 2), "pavements");
            Assert.That(made.Where(i => Graph.Lanes[i].Tags.Mask == 2).Min(i => Graph.LanePoints[Graph.Lanes[i].PointsBegin].z), Is.EqualTo(-7f).Within(0.01f), "the pavement is outside");
        }

        [Test]
        public void Lane_WithoutLaneIds_KeepsClosedLanesOfTheJunction([Values] bool startsAtTheJunction)
        {
            var lanes = new[] { Lane(ZoneLaneDirection.Forward, 0), Lane(ZoneLaneDirection.Forward, 0), Lane(ZoneLaneDirection.Backward, 0) };
            if (startsAtTheJunction) AddRoad(lanes, At(0, 0), At(80, 0)); else AddRoad(lanes, At(80, 0), At(0, 0));
            _game.Build();
            _tool.SetProfile(_game.Profiles.GetProfile(lanes));
            Draw(At(1, 0), ZoneConnectionType.RoadEnd, At(0, 60), ZoneConnectionType.None);
            BuildRoad();
            // close every lane through the junction in turn and look where it is after widening
            var through = Enumerable.Range(0, Graph.Lanes.Length).Where(i => Graph.Zones[Graph.Lanes[i].ZoneIndex].IsJunction).Select(i => (Graph.LaneKeys[i], Way(i))).ToArray();
            Assert.IsNotEmpty(through);
            (float3, float3) Way(int lane) => (Graph.LanePoints[Graph.Lanes[lane].PointsBegin], Graph.LanePoints[Graph.Lanes[lane].PointsEnd - 1]);
            foreach (var (key, _) in through) ZoneGraphRoads.SetLaneClosed(Entities, key, true);
            DrawLane(At(75, -5.5f), At(20, -5.5f));
            BuildRoad();
            var closed = ZoneGraphRoads.GetClosedLanes(Entities);
            Assert.AreEqual(through.Length, closed.Count);
            foreach (var (_, way) in through)
            {
                int lane = Enumerable.Range(0, Graph.Lanes.Length).FirstOrDefault(i => closed.Contains(Graph.LaneKeys[i]) && math.distance(Way(i).Item1, way.Item1) < 0.1f && math.distance(Way(i).Item2, way.Item2) < 0.1f);
                Assert.IsTrue(closed.Contains(Graph.LaneKeys[lane]), $"the lane from {way.Item1} to {way.Item2} is open now");
            }
        }

        [Test]
        public void Lane_WhereAnotherRoadPassesOver()
        {
            ulong road = AddRoad(TwoWay, At(-60, 0), At(60, 0));
            AddRoad(TwoWay, At(0, -40), At(0, 40));
            _game.Build();
            DrawLane(At(-58, -4), At(58, -4));
            BuildRoad();
            Assert.AreEqual(3, CountLanes(road));
            AssertNoOverlaps(At(0, 0));
        }

        [Test]
        public void Lane_WhereItWouldLieOnAnotherRoad_IsRefused([Values] bool atTheTaper)
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            // a dead end just below
            if (atTheTaper) AddRoad(TwoWay, At(20, -30), At(20, -3.5f)); else AddRoad(TwoWay, At(0, -30), At(0, -4));
            _game.Build();
            Move(At(-20, -4));
            _tool.PlaceStartOrBuild();
            Move(At(20, -4));
            Assert.AreEqual(ZoneRoadProblem.Overlap, _tool.End.Options.Single(option => option.Type == ZoneConnectionType.AddLane).Problem);
        }

        [Test]
        public void Lane_BetweenTwoRoads_IsAddedToTheNearerOne()
        {
            ulong near = AddRoad(TwoWay, At(-60, 0), At(60, 0)), far = AddRoad(TwoWay, At(-60, 9.5f), At(60, 9.5f));
            _game.Build();
            DrawLane(At(-58, 4.5f), At(58, 4.5f));
            BuildRoad();
            Assert.AreEqual(3, CountLanes(near));
            Assert.AreEqual(2, CountLanes(far));
            AssertNoOverlaps();
        }

        [Test]
        public void Lane_BesideAHairpin_StaysOnOneSide()
        {
            AddRoad(TwoWay, At(-60, 0), At(20, 0), At(20, 9), At(-60, 9));
            _game.Build();
            DrawLane(At(-50, -5), At(-5, -3));
            Assert.IsTrue(_tool.CanBuild);
            BuildRoad();
            Assert.IsNotEmpty(LanesNear(At(-28, -4.5f)));
            Assert.AreEqual(2, LanesNear(At(-28, 9)).Count, "the other side has no new lane");
        }

        [Test]
        public void Lane_IsStillThereAfterLoading()
        {
            var asset = UnityEditor.AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>("Assets/Scenes/ZoneGraphTest/Street.asset");
            using (var blob = asset.CreateBlob())
            {
                using var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(At(-60, 0), At(60, 0)), Allocator.Temp);
                ZoneGraphRoads.Create(Entities, blob, points);
            }
            _game.Build();
            int before = Graph.Lanes.Length;
            DrawLane(At(-58, -4), At(58, -4));
            BuildRoad();
            Assert.AreEqual(before + 1, Graph.Lanes.Length);
            var stream = new System.IO.MemoryStream();
            using (var writer = new System.IO.BinaryWriter(stream, System.Text.Encoding.UTF8, true)) ZoneGraphSave.Write(Entities, writer);
            stream.Position = 0;
            // twice: the second save is made from the loaded roads
            for (int i = 0; i < 2; i++)
            {
                ZoneGraphSave.Read(_game.World, new System.IO.BinaryReader(stream), new[] { asset });
                _game.Build();
                Assert.AreEqual(before + 1, Graph.Lanes.Length);
                stream = new System.IO.MemoryStream();
                using (var writer = new System.IO.BinaryWriter(stream, System.Text.Encoding.UTF8, true)) ZoneGraphSave.Write(Entities, writer);
                stream.Position = 0;
            }
        }

        [Test]
        public void Overlap_WithItself_IsRefused([Values] bool isLoop)
        {
            _game.Build();
            Move(At(0, 0));
            _tool.PlaceStartOrBuild();
            foreach (var place in isLoop ? new[] { At(40, 0), At(40, 40) } : new[] { At(40, 0), At(42, 4) })
            {
                Move(place);
                Assert.IsTrue(_tool.AddBend());
            }
            Move(isLoop ? At(20, -20) : At(0, 4));
            Assert.AreEqual(ZoneRoadProblem.Overlap, _tool.Plan.Problem);
        }

        [Test]
        public void Overlap_WithItself_IsNoProblemInBends()
        {
            _game.Build();
            Move(At(0, 0));
            _tool.PlaceStartOrBuild();
            foreach (var place in new[] { At(30, 0), At(40, 10), At(30, 20) })
            {
                Move(place);
                Assert.IsTrue(_tool.AddBend());
            }
            Move(At(0, 20));
            Assert.AreEqual(ZoneRoadProblem.None, _tool.Plan.Problem);
        }

        [Test]
        public void Junction_CanBeJoinedAtAnyModerateAngle([Values(30f, 45f, 60f, 90f, 135f)] float angle)
        {
            AddRoad(TwoWay, At(-80, 0), At(80, 0));
            _game.Build();
            Draw(At(0, -1), ZoneConnectionType.RoadMiddle, At(0, -60), ZoneConnectionType.None);
            BuildRoad();
            math.sincos(math.radians(angle), out float sin, out float cos);
            Draw(At(0, 1), ZoneConnectionType.Junction, At(cos * 60, sin * 60), ZoneConnectionType.None);
            BuildRoad();
            AssertNoOverlaps();
            Assert.IsTrue(CanDrive(At(0, -55), At(cos * 55, sin * 55)));
        }

        [Test]
        public void Junction_CannotBeWhereARoadEndsThatPassesOver()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(At(0, -1), ZoneConnectionType.RoadMiddle, At(0, -60), ZoneConnectionType.None);
            BuildRoad();
            _tool.ConnectCrossings = false;
            Draw(At(0, 50), ZoneConnectionType.None, At(0, 0), ZoneConnectionType.None);
            Assert.AreEqual(ZoneRoadProblem.Overlap, _tool.Plan.Problem);
        }

        [Test]
        public void Opening_ForBothEnds_IsRefused()
        {
            var junction = Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint), typeof(ZoneJunctionEntry));
            Entities.SetComponentData(junction, new ZoneRoad { Id = Baked | 1000, Type = ZoneShapeType.Junction });
            var entries = Entities.GetBuffer<ZoneJunctionEntry>(junction);
            foreach (float x in new[] { -6f, 6f }) entries.Add(new ZoneJunctionEntry { Id = (ushort)(x < 0 ? 0 : 1), Position = At(x, 0), Forward = new float3(-math.sign(x), 0, 0), Up = math.up(), Profile = _game.Profiles.GetProfile(TwoWay) });
            _game.Build();
            Move(At(7, 0));
            Pick(_tool.Start, ZoneConnectionType.Opening);
            _tool.PlaceStartOrBuild();
            Move(At(50, 15));
            _tool.AddBend();
            Move(At(50, -15));
            _tool.AddBend();
            Move(At(7, 0));
            Pick(_tool.Start, ZoneConnectionType.Opening);
            Pick(_tool.End, ZoneConnectionType.Opening);
            _tool.Refresh();
            Assert.AreEqual(ZoneRoadProblem.SameConnection, _tool.Plan.Problem);
            Assert.IsFalse(_tool.PlaceStartOrBuild());
        }

        [Test]
        public void Remove_PartAcrossTheStartOfARing([Values] bool backwards)
        {
            AddRoad(TwoWay, true, At(0, 0), At(40, 0), At(40, 40), At(-40, 40), At(-40, 0));
            _game.Build();
            _tool.SetMode(RoadToolMode.Remove);
            Move(At(backwards ? 10 : -10, 0));
            _tool.BeginRemoval();
            Move(At(0, 0));
            Move(At(backwards ? -10 : 10, 0));
            Assert.IsFalse(_tool.RemovesWholeRoad);
            Assert.IsTrue(_tool.EndRemoval());
            _game.Build();
            Assert.IsEmpty(LanesNear(At(0, 0)), "removed");
            foreach (var place in new[] { At(-14, 0), At(14, 0), At(0, 40) }) Assert.IsNotEmpty(LanesNear(place), $"{place} stays");
        }

        [Test]
        public void Remove_AClickAtTheStartOfARing_RemovesAll()
        {
            AddRoad(TwoWay, true, At(0, 0), At(40, 0), At(40, 40), At(-40, 40), At(-40, 0));
            _game.Build();
            _tool.SetMode(RoadToolMode.Remove);
            Move(At(-0.4f, 0));
            _tool.BeginRemoval();
            Move(At(0.4f, 0));
            Assert.IsTrue(_tool.RemovesWholeRoad);
        }

        [Test]
        public void Middle_MakesAJunction_WithTheOtherRoadInTwoParts()
        {
            ulong road = AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(At(5, 1), ZoneConnectionType.RoadMiddle, At(5, 60), ZoneConnectionType.None);
            BuildRoad();
            Assert.AreEqual(4, Ids().Length);
            Assert.Contains(road, Ids(), "the first part stays the same road");
            AssertBothWays(At(-50, 0), At(50, 0));
            AssertBothWays(At(-50, 0), At(5, 50));
            AssertBothWays(At(50, 0), At(5, 50));
        }

        [Test]
        public void End_OffersToContinueOrToMakeAJunction()
        {
            AddRoad(TwoWay, At(-60, 0), At(0, 0));
            _game.Build();
            Move(At(1, 0));
            var types = _tool.Start.Options.Select(option => option.Type).ToArray();
            Assert.AreEqual(new[] { ZoneConnectionType.Continue, ZoneConnectionType.RoadEnd, ZoneConnectionType.RoadMiddle, ZoneConnectionType.None }.Intersect(types), types);
            Assert.AreEqual(ZoneConnectionType.Continue, _tool.Start.Current.Type);
            Draw(At(1, 0), ZoneConnectionType.Continue, At(60, 10), ZoneConnectionType.None);
            BuildRoad();
            Assert.AreEqual(2, Ids().Length, "no junction");
            AssertBothWays(At(-50, 0), At(59, 10));
        }

        [Test]
        public void End_MakesACorner()
        {
            AddRoad(TwoWay, At(-60, 0), At(0, 0));
            _game.Build();
            Draw(At(1, 0), ZoneConnectionType.RoadEnd, At(0, 60), ZoneConnectionType.None);
            Assert.IsTrue(_tool.Start.Options.Any(option => option.Type == ZoneConnectionType.Continue && option.Problem == ZoneRoadProblem.TurnTooSharp), "90 degrees is no continuation");
            BuildRoad();
            Assert.AreEqual(3, Ids().Length);
            AssertBothWays(At(-50, 0), At(0, 55));
        }

        [Test]
        public void Junction_TakesOneMoreRoad()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(At(0, 1), ZoneConnectionType.RoadMiddle, At(0, 60), ZoneConnectionType.None);
            BuildRoad();
            int count = Ids().Length;
            Draw(At(0, -1), ZoneConnectionType.Junction, At(0, -60), ZoneConnectionType.None);
            BuildRoad();
            Assert.AreEqual(count + 1, Ids().Length, "still one junction");
            AssertBothWays(At(0, 55), At(0, -55));
            AssertBothWays(At(-50, 0), At(0, -55));
        }

        [Test]
        public void Opening_IsOfferedOnce()
        {
            // a junction with a road on one side and nothing on the other
            ulong road = AddRoad(TwoWay, At(-60, 0), At(-6, 0));
            _game.Build();
            var junction = Entities.CreateEntity(typeof(ZoneRoad), typeof(ZoneRoadPoint), typeof(ZoneJunctionEntry));
            Entities.SetComponentData(junction, new ZoneRoad { Id = Baked | 1000, Type = ZoneShapeType.Junction });
            var profile = _game.Profiles.GetProfile(TwoWay);
            var entries = Entities.GetBuffer<ZoneJunctionEntry>(junction);
            entries.Add(new ZoneJunctionEntry { Id = 0, Position = At(-6, 0), Forward = new float3(1, 0, 0), Up = math.up(), Profile = profile });
            entries.Add(new ZoneJunctionEntry { Id = 1, Position = At(6, 0), Forward = new float3(-1, 0, 0), Up = math.up(), Profile = profile });
            _game.Build();
            Draw(At(7, 0), ZoneConnectionType.Opening, At(60, 0), ZoneConnectionType.None);
            Assert.AreEqual(1, _tool.Start.Options.Count(option => option.Type == ZoneConnectionType.Opening), "the other one is in use");
            BuildRoad();
            Assert.Contains(road, Ids());
            AssertBothWays(At(-50, 0), At(50, 0));
            Move(At(7, 0));
            Assert.IsFalse(_tool.Start.Options.Any(option => option.Type == ZoneConnectionType.Opening), "in use now");
        }

        [Test]
        public void Ring_IsOpenedByAJunction()
        {
            AddRoad(TwoWay, true, At(-30, -30), At(30, -30), At(30, 30), At(-30, 30));
            _game.Build();
            Draw(At(29, 5), ZoneConnectionType.RoadMiddle, At(90, 5), ZoneConnectionType.None);
            BuildRoad();
            Assert.AreEqual(3, Ids().Length);
            AssertBothWays(At(0, -30), At(85, 5));
            AssertBothWays(At(0, 30), At(85, 5));
        }

        [Test]
        public void Crossings_BecomeJunctions_OrArePassedOver()
        {
            AddRoad(TwoWay, At(-20, -50), At(-20, 50));
            AddRoad(Wide, At(20, -50), At(20, 50));
            _game.Build();
            Draw(At(-60, 0), ZoneConnectionType.None, At(60, 0), ZoneConnectionType.None);
            Assert.AreEqual(2, _tool.Plan.CrossingCount);
            BuildRoad();
            Assert.AreEqual(9, Ids().Length, "3 + 2 + 2 parts and 2 junctions");
            AssertBothWays(At(-55, 0), At(55, 0));
            AssertBothWays(At(-20, 45), At(20, -45));

            _tool.ConnectCrossings = false;
            Draw(At(-60, 25), ZoneConnectionType.None, At(60, 25), ZoneConnectionType.None);
            Assert.AreEqual(0, _tool.Plan.CrossingCount);
            BuildRoad();
            Assert.AreEqual(10, Ids().Length);
        }

        [Test]
        public void ImpossibleRoads_ChangeNothing()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            AddRoad(TwoWay, At(-60, 40), At(-53, 40)); // 0.5 m would be left on each side
            _game.Build();
            var before = Ids();
            Check(At(0, 0), ZoneConnectionType.RoadMiddle, At(60, 8), ZoneRoadProblem.AngleTooSmall);
            Check(At(0, 0), ZoneConnectionType.RoadMiddle, At(0, 3), ZoneRoadProblem.TooShort);
            Check(At(-56.5f, 40), ZoneConnectionType.RoadMiddle, At(-56.5f, 80), ZoneRoadProblem.OtherTooShort);

            void Check(float3 from, ZoneConnectionType start, float3 to, ZoneRoadProblem problem)
            {
                Draw(from, start, to, ZoneConnectionType.None);
                Assert.AreEqual(problem, _tool.Plan.Problem);
                Assert.IsFalse(_tool.PlaceStartOrBuild());
                Assert.IsFalse(_tool.Preview.IsCreated);
                _tool.Cancel();
                CollectionAssert.AreEquivalent(before, Ids());
            }
        }

        [Test]
        public void LanesThatDoNotFit_AreReported()
        {
            AddRoad(Rail, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(At(0, 1), ZoneConnectionType.RoadMiddle, At(0, 60), ZoneConnectionType.None);
            Assert.AreEqual(ZoneRoadProblem.LanesDoNotFit, _tool.Plan.Problem);
            Assert.IsFalse(_tool.PlaceStartOrBuild());
        }

        [Test]
        public void Hairpin_OffersBothPasses()
        {
            AddRoad(TwoWay, At(-60, 0), At(0, 0), At(0, 9), At(-60, 9));
            _game.Build();
            Move(At(-30, 4));
            Assert.AreEqual(2, _tool.Start.Options.Count(option => option.Type == ZoneConnectionType.RoadMiddle));
            var first = _tool.Start.Current;
            _tool.SelectNext();
            Assert.That(math.abs(first.Position.z - _tool.Start.Current.Position.z), Is.EqualTo(9f).Within(0.01f));
        }

        [Test]
        public void Selection_StaysWhileMoving_AndIsLostFarAway()
        {
            AddRoad(TwoWay, At(-60, 0), At(60, 0));
            AddRoad(TwoWay, At(-60, 8), At(60, 8));
            _game.Build();
            Move(At(0, 3));
            Assert.AreEqual(0f, _tool.Start.Current.Position.z, "the nearest one first");
            Move(At(0, 5));
            Assert.AreEqual(8f, _tool.Start.Current.Position.z, "follows the nearest one");
            _tool.SelectNext();
            Assert.AreEqual(0f, _tool.Start.Current.Position.z);
            int index = _tool.Start.Index;
            for (float x = 0; x < 20; x += 0.5f)
            {
                Move(At(x, 5.8f));
                Assert.AreEqual(0f, _tool.Start.Current.Position.z, "the player's choice stays");
                Assert.AreEqual(index, _tool.Start.Index, "the list keeps its order");
            }
            Move(At(20, 6.5f));
            Assert.AreEqual(0f, _tool.Start.Current.Position.z, "a little too far is still kept");
            Move(At(20, 8f));
            Assert.AreEqual(8f, _tool.Start.Current.Position.z);
            Assert.IsFalse(_tool.Start.IsSelectedByPlayer);
        }

        [Test]
        public void RoadsThatDisappear_WhileDrawing()
        {
            ulong road = AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            Draw(At(0, 1), ZoneConnectionType.RoadMiddle, At(0, 60), ZoneConnectionType.None);
            using (var query = Entities.CreateEntityQuery(typeof(ZoneRoad)))
            using (var roads = query.ToEntityArray(Allocator.Temp))
            {
                ZoneGraphRoads.RemoveRoad(Entities, roads.ToArray().Single(entity => Entities.GetComponentData<ZoneRoad>(entity).Id == road));
            }
            _tool.Refresh();
            Assert.AreEqual(ZoneConnectionType.None, _tool.Start.Current.Type);
            BuildRoad();
            Assert.AreEqual(1, Ids().Length);
        }

        [Test]
        public void SharpJunction_BlocksOnlyRoadsThroughIt()
        {
            AddRoad(TwoWay, At(-100, 0), At(100, 0));
            _game.Build();
            Draw(At(0, 0), ZoneConnectionType.RoadMiddle, At(90, 40), ZoneConnectionType.None);
            BuildRoad();
            Draw(At(-15, 10), ZoneConnectionType.None, At(5, 40), ZoneConnectionType.None);
            Assert.IsTrue(_tool.CanBuild, "beside the junction");
            _tool.Cancel();
            Draw(At(2, -40), ZoneConnectionType.None, At(2, 40), ZoneConnectionType.None);
            Assert.AreEqual(ZoneRoadProblem.ThroughJunction, _tool.Plan.Problem);
        }

        [Test]
        public void Remove_WholeRoad_CleansUpItsJunction()
        {
            AddRoad(TwoWay, At(-60, 0), At(0, 0));
            _game.Build();
            Draw(At(0, 0), ZoneConnectionType.RoadEnd, At(0, 60), ZoneConnectionType.None);
            BuildRoad();
            Assert.AreEqual(3, Ids().Length);
            _tool.SetMode(RoadToolMode.Remove);
            Move(At(1, 40));
            Assert.IsTrue(_tool.RemovesWholeRoad);
            _tool.BeginRemoval();
            _tool.Refresh();
            Assert.IsTrue(_tool.EndRemoval());
            _game.Build();
            Assert.AreEqual(1, Ids().Length, "the junction had one road left");
            CheckGraph();
        }

        [Test]
        public void Remove_Part([Values] bool isRing)
        {
            if (isRing) AddRoad(TwoWay, true, At(-30, 0), At(30, 0), At(30, 60), At(-30, 60));
            else AddRoad(TwoWay, At(-60, 0), At(60, 0));
            _game.Build();
            _tool.SetMode(RoadToolMode.Remove);
            Move(At(-10, 1));
            _tool.BeginRemoval();
            Move(At(15, 1));
            Assert.IsFalse(_tool.RemovesWholeRoad);
            Assert.IsTrue(_tool.Preview.IsCreated);
            Assert.IsTrue(_tool.EndRemoval());
            _game.Build();
            CheckGraph();
            Assert.AreEqual(isRing ? 1 : 2, Ids().Length);
            Assert.IsEmpty(LanesNear(At(2, 0)), "removed");
            Assert.IsNotEmpty(LanesNear(At(-13, 0)));
            Assert.IsNotEmpty(LanesNear(At(18, 0)));
        }

        /* Whatever is drawn: the plan either names a problem, or it is built as shown and the new road is connected where that was asked for. */
        [Test]
        public void RandomRoads_AreBuiltAsShown([Values(1u, 2u, 3u, 4u)] uint seed)
        {
            var random = new Random(seed * 7919);
            AddRoad(TwoWay, At(-70, -20), At(70, -20));
            AddRoad(Wide, At(-20, -70), At(-20, 70));
            AddRoad(TwoWay, true, At(20, 20), At(60, 20), At(60, 60), At(20, 60));
            _game.Build();
            int built = 0;
            var refused = new Dictionary<ZoneRoadProblem, int>();
            for (int i = 0; i < 40; i++)
            {
                _tool.SetProfile(_game.Profiles.GetProfile(random.NextBool() ? TwoWay : Wide));
                Move(new float3(random.NextFloat(-70, 70), 0, random.NextFloat(-70, 70)));
                for (int k = random.NextInt(3); k > 0; k--) _tool.SelectNext();
                _tool.PlaceStartOrBuild();
                if (random.NextInt(3) == 0)
                {
                    Move(new float3(random.NextFloat(-70, 70), 0, random.NextFloat(-70, 70)));
                    _tool.AddBend();
                }
                Move(new float3(random.NextFloat(-70, 70), 0, random.NextFloat(-70, 70)));
                for (int k = random.NextInt(3); k > 0; k--) _tool.SelectNext();
                _tool.Refresh();
                if (_tool.CanBuild)
                {
                    BuildRoad();
                    built++;
                }
                else refused[_tool.Plan.Problem] = refused.GetValueOrDefault(_tool.Plan.Problem) + 1;
                _tool.Cancel();
            }
            AssertNoOverlaps(At(-20, -20));
            UnityEngine.Debug.Log($"seed {seed}: {built} of 40 roads built, {Ids().Length} roads and junctions at the end; refused: {string.Join(", ", refused.Select(pair => $"{pair.Key} {pair.Value}"))}");
            Assert.That(built, Is.GreaterThan(3));
        }
    }
}
