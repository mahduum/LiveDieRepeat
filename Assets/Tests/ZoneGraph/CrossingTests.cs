using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Data;
using NUnit.Framework;
using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using ZoneGraphTestSupport;

namespace ZoneGraphTests
{
    /* Choosing lanes by weight, waiting before stopped lanes, and timers. */
    [TestFixture(128f)]
    [TestFixture(20f)]
    public class CrossingTests
    {
        private readonly float _regionSize;
        public CrossingTests(float regionSize) => _regionSize = regionSize;

        private const uint Walk = 1, Crossing = 2, Quiet = 4;
        private const float WalkSpeed = 1.5f;
        private static ZoneLaneDesc[] Pavement(uint tags) => new[] { Lane(ZoneLaneDirection.Forward, 1, tags), Lane(ZoneLaneDirection.Backward, 2, tags) };
        private static ZoneLaneDesc[] OneWay(uint tags) => new[] { Lane(ZoneLaneDirection.Forward, 1, tags) };

        private static ZoneLaneDesc Lane(ZoneLaneDirection direction, ushort id, uint tags)
        {
            var lane = ZoneGraphTestBuilder.Lane(2f, direction, tags);
            lane._id = id;
            return lane;
        }

        private static readonly ZoneAgentBehaviour Pedestrian = new ZoneAgentBehaviour { CrossingTags = new ZoneGraphTagMask(Crossing), SlotSize = 0.5f, SlotOffset = 0.75f };

        private AgentWorld _game;
        private EntityManager Entities => _game.Entities;

        [SetUp]
        public void SetUp()
        {
            AgentWorld.RegionSize = _regionSize;
            _game = new AgentWorld();
        }

        [TearDown]
        public void TearDown()
        {
            _game.Dispose();
            AgentWorld.RegionSize = ZoneGraphBuildSettings.DefaultRegionSize;
        }

        private Entity AddPedestrian(float3 position, uint seed = 0)
        {
            var agent = AgentWorld.AddAgent(Entities, position, behaviour: Pedestrian, speed: WalkSpeed, radius: 0.25f);
            if (seed != 0) Entities.SetComponentData(agent, new ZoneGraphAgentRandom { Value = Unity.Mathematics.Random.CreateFromIndex(seed) });
            return agent;
        }

        private Entity AddRoad(ZoneLaneDesc[] lanes, float3 from, float3 to)
        {
            using var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(from, to), Allocator.Temp);
            return ZoneGraphRoads.Create(Entities, _game.Profiles.GetProfile(lanes), points);
        }

        private ulong Id(Entity road) => Entities.GetComponentData<ZoneRoad>(road).Id;
        private LaneKey Key(Entity road, bool isForward = true) =>
            new LaneKey { Road = Id(road), StartEntry = (ushort)(isForward ? 0 : 1), EndEntry = (ushort)(isForward ? 1 : 0), Ordinal = isForward ? 1u : 2u };
        private ZoneWaiting Waiting(Entity agent) => Entities.GetComponentData<ZoneWaiting>(agent);
        private bool IsWaiting(Entity agent) => Entities.IsComponentEnabled<ZoneWaiting>(agent);

        private Entity _before, _crossing, _after;

        /* Pavement, 8 m of crossing, pavement. */
        private void BuildCrossing()
        {
            _before = AddRoad(Pavement(Walk), new float3(0, 0, 0), new float3(0, 0, 30));
            _crossing = AddRoad(Pavement(Walk | Crossing), new float3(0, 0, 30), new float3(0, 0, 38));
            _after = AddRoad(Pavement(Walk), new float3(0, 0, 38), new float3(0, 0, 70));
            _game.Build();
        }

        private void SetStopped(Entity road, bool isStopped)
        {
            ZoneGraphRoads.SetLaneStopped(Entities, Key(road), isStopped);
            ZoneGraphRoads.SetLaneStopped(Entities, Key(road, false), isStopped);
        }

        [Test]
        public void StoppedCrossing_AgentsWaitAtTheirOwnPlaces_AndAllGoWhenItOpens()
        {
            BuildCrossing();
            SetStopped(_crossing, true);
            var up = Enumerable.Range(0, 6).Select(i => AddPedestrian(new float3(1, 0, 12 + 2 * i))).ToArray();
            var down = Enumerable.Range(0, 6).Select(i => AddPedestrian(new float3(-1, 0, 46 + 2 * i))).ToArray();
            for (int i = 0; i < 250; i++)
            {
                _game.Run(1);
                foreach (var agent in up.Concat(down)) Assert.AreNotEqual(Id(_crossing), _game.Key(agent).Road);
            }
            foreach (var group in new[] { up, down })
            {
                Assert.IsTrue(group.All(agent => IsWaiting(agent) && Waiting(agent).State == ZoneWaiting.Step.Standing));
                CollectionAssert.AllItemsAreUnique(group.Select(agent => Waiting(agent).Slot));
                foreach (var a in group)
                {
                    foreach (var b in group)
                    {
                        if (a != b) Assert.That(math.distance(_game.Position(a), _game.Position(b)), Is.GreaterThan(0.3f));
                    }
                    Assert.AreEqual(0f, Entities.GetComponentData<MoveTarget>(a).DesiredSpeed);
                }
            }
            Assert.IsTrue(up.All(agent => _game.Position(agent).z > 28.9f && _game.Position(agent).z < 29.3f));
            Assert.IsTrue(down.All(agent => _game.Position(agent).z > 38.7f && _game.Position(agent).z < 39.1f));
            var places = up.Select(_game.Position).ToArray();
            _game.Run(20);
            CollectionAssert.AreEqual(places, up.Select(_game.Position));

            SetStopped(_crossing, false);
            _game.Run(80);
            Assert.IsTrue(up.All(agent => !IsWaiting(agent) && _game.Position(agent).z > 38f), "one did not cross");
            Assert.IsTrue(down.All(agent => !IsWaiting(agent) && _game.Position(agent).z < 30f), "one did not cross");
        }

        /* An agent never moves faster than it walks, whatever happens to the light. */
        [Test]
        public void ChangingLights_NeverMakeAgentsJump_OrForgetThem()
        {
            BuildCrossing();
            var random = new Unity.Mathematics.Random(8);
            var agents = Enumerable.Range(0, 12).Select(i => AddPedestrian(new float3(1, 0, 2 + 2 * i))).ToArray();
            _game.Run(2);
            bool isStopped = false;
            var crossed = new HashSet<Entity>();
            for (int i = 0; i < 1500; i++)
            {
                if (random.NextInt(12) == 0) SetStopped(_crossing, isStopped = !isStopped);
                if (i == 1300) SetStopped(_crossing, isStopped = false);
                var before = agents.Select(agent => (_game.Position(agent), _game.Key(agent).Road)).ToArray();
                _game.Run(1);
                for (int k = 0; k < agents.Length; k++)
                {
                    Assert.That(math.distance(before[k].Item1, _game.Position(agents[k])), Is.LessThan(2.01f * WalkSpeed * AgentWorld.DeltaTime));
                    ulong road = _game.Key(agents[k]).Road;
                    if (road == Id(_crossing) && before[k].Road != road)
                    {
                        Assert.IsFalse(isStopped, "went on while the light was red");
                        crossed.Add(agents[k]);
                    }
                }
            }
            Assert.AreEqual(agents.Length, crossed.Count);
        }

        [Test]
        public void LightTurnsRed_WhenTheAgentIsOnItsLastSteps()
        {
            BuildCrossing();
            var agent = AddPedestrian(new float3(1, 0, 20));
            while (_game.Position(agent).z < 29.5f) _game.Run(1);
            SetStopped(_crossing, true);
            _game.Run(60);
            Assert.AreEqual(Id(_before), _game.Key(agent).Road);
            Assert.AreEqual(ZoneWaiting.Step.Standing, Waiting(agent).State);
            Assert.That(_game.Position(agent).z, Is.InRange(28.9f, 29.3f));
            Assert.That(Waiting(agent).Slot, Is.GreaterThanOrEqualTo(0));
        }

        [Test]
        public void MoreAgentsThanPlaces_TheOthersStandWhereTheyAre_AndAskAgain()
        {
            BuildCrossing();
            SetStopped(_crossing, true);
            var agents = Enumerable.Range(0, 14).Select(i => AddPedestrian(new float3(1, 0, 4 + 1.5f * i))).ToArray();
            _game.Run(250);
            var holders = agents.Where(agent => Waiting(agent).Slot >= 0).ToArray();
            Assert.AreEqual(8, holders.Length, "4 m wide, 0.5 m each");
            CollectionAssert.AllItemsAreUnique(holders.Select(agent => Waiting(agent).Slot));
            Assert.IsTrue(agents.All(IsWaiting));

            // one place becomes free
            Entities.DestroyEntity(holders[3]);
            _game.Run(60);
            agents = agents.Where(agent => agent != holders[3]).ToArray();
            holders = agents.Where(agent => Waiting(agent).Slot >= 0).ToArray();
            Assert.AreEqual(8, holders.Length);
            CollectionAssert.AllItemsAreUnique(holders.Select(agent => Waiting(agent).Slot));
            SetStopped(_crossing, false);
            _game.Run(100);
            Assert.IsTrue(agents.All(agent => !IsWaiting(agent) && _game.Position(agent).z > 38f));
        }

        [Test]
        public void DisabledWaitingAgent_LosesItsPlace_AndGetsAnotherOne()
        {
            BuildCrossing();
            SetStopped(_crossing, true);
            var sleeper = AddPedestrian(new float3(1, 0, 25));
            _game.Run(80);
            int slot = Waiting(sleeper).Slot;
            Entities.SetEnabled(sleeper, false);
            var others = Enumerable.Range(0, 7).Select(i => AddPedestrian(new float3(1, 0, 12 + 1.5f * i))).ToArray();
            _game.Run(150);
            Assert.IsTrue(others.Any(agent => Waiting(agent).Slot == slot), "nobody took the free place");
            Entities.SetEnabled(sleeper, true);
            _game.Run(80);
            var all = others.Append(sleeper).ToArray();
            CollectionAssert.AllItemsAreUnique(all.Select(agent => Waiting(agent).Slot));
            Assert.IsTrue(all.All(agent => Waiting(agent).Slot >= 0 && Waiting(agent).State == ZoneWaiting.Step.Standing));

            // the light changes while it sleeps
            Entities.SetEnabled(sleeper, false);
            _game.Run(5);
            SetStopped(_crossing, false);
            _game.Run(20);
            Entities.SetEnabled(sleeper, true);
            _game.Run(100);
            Assert.That(_game.Position(sleeper).z, Is.GreaterThan(38f));
        }

        [Test]
        public void GraphChangesWhileAgentsWait()
        {
            BuildCrossing();
            SetStopped(_crossing, true);
            var agents = Enumerable.Range(0, 4).Select(i => AddPedestrian(new float3(1, 0, 20 + i))).ToArray();
            _game.Run(100);
            var places = agents.Select(_game.Position).ToArray();

            // elsewhere: nobody moves
            AddRoad(OneWay(Walk), new float3(9, 0, 5), new float3(9, 0, 25));
            _game.Build();
            _game.Run(10);
            CollectionAssert.AreEqual(places, agents.Select(_game.Position));
            Assert.IsTrue(agents.All(IsWaiting));

            // the lane they stand on gets longer at its far end: they take new places
            using (var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(new float3(0, 0, -20), new float3(0, 0, 30)), Allocator.Temp)) ZoneGraphRoads.SetPoints(Entities, ref _before, points);
            _game.Build();
            _game.Run(40);
            Assert.IsTrue(agents.All(agent => IsWaiting(agent) && Waiting(agent).State == ZoneWaiting.Step.Standing));
            CollectionAssert.AllItemsAreUnique(agents.Select(agent => Waiting(agent).Slot));

            // the crossing is removed: a dead end, they turn round
            ZoneGraphRoads.Destroy(Entities, _crossing);
            _game.Build();
            _game.Run(40);
            Assert.IsTrue(agents.All(agent => !IsWaiting(agent) && _game.Key(agent).Ordinal == 2));
        }

        [Test]
        public void CrossingInAnUnloadedScene_AgentsStopWaiting()
        {
            BuildCrossing();
            SetStopped(_crossing, true);
            var agent = AddPedestrian(new float3(1, 0, 25));
            _game.Run(60);
            Assert.IsTrue(IsWaiting(agent));
            Entities.DestroyEntity(_crossing); // as unloading does it, without ZoneGraphRoads
            _game.Build();
            _game.Run(40);
            Assert.IsFalse(IsWaiting(agent));
            Assert.AreEqual(2u, _game.Key(agent).Ordinal);
        }

        [Test]
        public void StoppedLaneThatIsNoCrossing_AgentsWaitAtTheEndOfTheirLane()
        {
            AddRoad(OneWay(Walk), new float3(0, 0, 0), new float3(0, 0, 20));
            var second = AddRoad(OneWay(Walk), new float3(0, 0, 20), new float3(0, 0, 60));
            _game.Build();
            ZoneGraphRoads.SetLaneStopped(Entities, Key(second), true);
            var agents = new[] { AddPedestrian(new float3(0, 0, 10)), _game.AddAgent(new float3(0, 0, 12)) };
            _game.Run(120);
            foreach (var agent in agents)
            {
                Assert.AreEqual(20f, _game.Position(agent).z, 0.01f);
                Assert.AreEqual(-1, Waiting(agent).Slot);
                Assert.IsTrue(IsWaiting(agent));
            }
            ZoneGraphRoads.SetLaneClosed(Entities, Key(second), true); // no turning here, so they stand
            _game.Run(20);
            Assert.IsTrue(agents.All(agent => !IsWaiting(agent)));
            ZoneGraphRoads.SetLaneStopped(Entities, Key(second), false);
            ZoneGraphRoads.SetLaneClosed(Entities, Key(second), false);
            _game.Run(20);
            Assert.IsTrue(agents.All(agent => _game.Position(agent).z > 21f));
        }

        [Test]
        public void MovedAgents_StopWaiting()
        {
            BuildCrossing();
            SetStopped(_crossing, true);
            var agent = AddPedestrian(new float3(1, 0, 25));
            _game.Run(60);
            var start = new ZoneAgentPlace { Lane = Key(_after), DistanceAlongLane = 3f };
            Assert.IsTrue(ZoneGraphAgents.Place(Entities, agent, start));
            Assert.IsFalse(IsWaiting(agent));
            _game.Run(20);
            Assert.That(_game.Position(agent).z, Is.GreaterThan(42f));
        }

        /* ---- choice ---- */

        /* Lights must not decide where agents go: the choice is made once and kept. */
        [Test]
        public void Choice_IsNotChangedByWaiting()
        {
            _before = AddRoad(OneWay(Walk), new float3(0, 0, 0), new float3(0, 0, 20));
            _crossing = AddRoad(OneWay(Walk | Crossing), new float3(0, 0, 20), new float3(0, 0, 28));
            AddRoad(OneWay(Walk), new float3(0, 0, 28), new float3(0, 0, 400));
            var other = AddRoad(OneWay(Walk), new float3(0, 0, 20), new float3(300, 0, 20));
            _game.Build();
            ZoneGraphRoads.SetLaneStopped(Entities, Key(_crossing), true);
            var agents = Enumerable.Range(1, 600).Select(i => AddPedestrian(new float3(0, 0, 2), (uint)i)).ToArray();
            _game.Run(200);
            int waiting = agents.Count(IsWaiting), gone = agents.Count(agent => _game.Key(agent).Road == Id(other));
            Assert.AreEqual(agents.Length, waiting + gone);
            Assert.That(waiting, Is.InRange(300 - 37, 300 + 37)); // 3 sigma
            ZoneGraphRoads.SetLaneStopped(Entities, Key(_crossing), false);
            _game.Run(100);
            Assert.AreEqual(gone, agents.Count(agent => _game.Key(agent).Road == Id(other)));
        }

        [Test]
        public void Weights_DecideHowOftenLanesAreChosen()
        {
            var behaviour = new ZoneAgentBehaviour();
            behaviour.LaneWeights.Add(new ZoneLaneWeight { Tags = new ZoneGraphTagMask(Quiet), Weight = 0.25f });
            behaviour.LaneWeights.Add(new ZoneLaneWeight { Tags = new ZoneGraphTagMask(8), Weight = 0f });
            AddRoad(OneWay(Walk), new float3(0, 0, 0), new float3(0, 0, 5));
            var busy = AddRoad(OneWay(Walk), new float3(0, 0, 5), new float3(0, 0, 100));
            var quiet = AddRoad(OneWay(Walk | Quiet), new float3(0, 0, 5), new float3(100, 0, 5));
            AddRoad(OneWay(Walk | 8), new float3(0, 0, 5), new float3(-100, 0, 5));
            _game.Build();
            var agents = Enumerable.Range(1, 2000).Select(i => AgentWorld.AddAgent(Entities, float3.zero, behaviour: behaviour)).ToArray();
            for (int i = 0; i < agents.Length; i++) Entities.SetComponentData(agents[i], new ZoneGraphAgentRandom { Value = Unity.Mathematics.Random.CreateFromIndex((uint)i) });
            _game.Run(15);
            int onBusy = agents.Count(agent => _game.Key(agent).Road == Id(busy)), onQuiet = agents.Count(agent => _game.Key(agent).Road == Id(quiet));
            Assert.AreEqual(agents.Length, onBusy + onQuiet, "a lane of weight 0 was used");
            Assert.That(onQuiet, Is.InRange(400 - 54, 400 + 54)); // 1 : 0.25, 3 sigma
        }

        /* A lane through a junction has the tags of the road it comes from, but what counts is where it leads. */
        [Test]
        public void Weights_ThroughJunctions_CountTheLaneBehind()
        {
            var behaviour = new ZoneAgentBehaviour();
            behaviour.LaneWeights.Add(new ZoneLaneWeight { Tags = new ZoneGraphTagMask(Quiet), Weight = 0f });
            var south = AddRoad(Pavement(Walk), new float3(0, 0, -40), new float3(0, 0, -10));
            var north = AddRoad(Pavement(Walk | Quiet), new float3(0, 0, 10), new float3(0, 0, 60));
            var east = AddRoad(Pavement(Walk), new float3(10, 0, 0), new float3(60, 0, 0));
            using (var ends = new NativeArray<ZoneRoadEnd>(new[] { new ZoneRoadEnd { Road = south }, new ZoneRoadEnd { Road = north, AtStart = true }, new ZoneRoadEnd { Road = east, AtStart = true } }, Allocator.Temp))
                ZoneGraphRoads.CreateJunction(Entities, ends);
            _game.Build();
            var agents = Enumerable.Range(1, 60).Select(i => AgentWorld.AddAgent(Entities, new float3(1, 0, -39), behaviour: behaviour)).ToArray();
            for (int i = 0; i < agents.Length; i++) Entities.SetComponentData(agents[i], new ZoneGraphAgentRandom { Value = Unity.Mathematics.Random.CreateFromIndex((uint)i) });
            _game.Run(80);
            Assert.IsTrue(agents.All(agent => _game.Key(agent).Road == Id(east)));
        }

        /* ---- timers ---- */

        private static ZoneLaneTimer Timer(float open, float stopped, float offset = 0f, uint tags = 0) =>
            new ZoneLaneTimer { OpenSeconds = open, StoppedSeconds = stopped, Offset = offset, LaneFilter = new ZoneGraphTagFilter { AnyTags = new ZoneGraphTagMask(tags) } };

        private void SetTimers(ref Entity road, params ZoneLaneTimer[] timers)
        {
            using var native = new NativeArray<ZoneLaneTimer>(timers, Allocator.Temp);
            ZoneGraphRoads.SetTimers(Entities, ref road, native);
        }

        [Test]
        public void Timer_IsOpen()
        {
            var timer = Timer(3f, 2f, 1f);
            var open = Enumerable.Range(0, 12).Select(i => timer.IsOpen(i + 0.5)).ToArray();
            CollectionAssert.AreEqual(new[] { true, true, false, false, true, true, true, false, false, true, true, true }, open);
            Assert.IsTrue(Timer(3f, 2f, -4f).IsOpen(0.5)); // phase 1.5
            Assert.IsFalse(Timer(3f, 2f, -1f).IsOpen(0.5)); // phase 4.5
            Assert.IsTrue(Timer(0f, 0f).IsOpen(1));
            Assert.IsFalse(Timer(0f, 5f).IsOpen(1));
            Assert.IsTrue(Timer(3f, 2f).IsOpen(1e9 + 1));
        }

        [Test]
        public void Timers_StopAndOpenTheirLanes()
        {
            BuildCrossing();
            SetTimers(ref _crossing, Timer(3f, 2f, 0f, Crossing), Timer(1f, 1f, 0f, 16)); // no lane has the second tag
            for (int i = 1; i < 160; i++)
            {
                _game.Run(1);
                double time = _game.World.Time.ElapsedTime;
                Assert.AreEqual(time % 5 >= 3, ZoneGraphRoads.IsLaneStopped(Entities, Key(_crossing)), $"at {time}");
                Assert.AreEqual(time % 5 >= 3, ZoneGraphRoads.IsLaneStopped(Entities, Key(_crossing, false)));
                Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, Key(_before)));
            }
        }

        [Test]
        public void Timers_FollowTheirRoad()
        {
            BuildCrossing();
            SetTimers(ref _crossing, Timer(0f, 5f));
            _game.Run(2);
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(_crossing)));
            // split: both parts
            Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref _crossing, 0, 0.5f, 0f, out var second));
            _game.Build();
            _game.Run(2);
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(_crossing)));
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(second)));
            // other lanes: the old ones are forgotten
            var gone = Key(second, false);
            var profile = _game.Profiles.GetProfile(new[] { Lane(ZoneLaneDirection.Forward, 1, Walk), Lane(ZoneLaneDirection.Forward, 7, Walk) });
            ZoneGraphRoads.SetProfile(Entities, ref second, profile);
            _game.Build();
            _game.Run(2);
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, gone));
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, new LaneKey { Road = Id(second), StartEntry = 0, EndEntry = 1, Ordinal = 7 }));
            // timers removed: open
            SetTimers(ref _crossing);
            _game.Run(2);
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, Key(_crossing)));
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(second)));
            // road destroyed
            var last = Key(second);
            ZoneGraphRoads.Destroy(Entities, second);
            _game.Build();
            _game.Run(2);
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, last));
        }

        [Test]
        public void Timers_LanesThatTheyNoLongerApplyTo_AreOpen()
        {
            var road = AddRoad(new[] { Lane(ZoneLaneDirection.Forward, 1, Walk), Lane(ZoneLaneDirection.Backward, 2, Quiet) }, new float3(0, 0, 0), new float3(0, 0, 20));
            _game.Build();
            SetTimers(ref road, Timer(0f, 5f, tags: Walk));
            _game.Run(2);
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(road)));
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, Key(road, false)));
            // only the filter changes
            SetTimers(ref road, Timer(0f, 5f, tags: Quiet));
            _game.Run(2);
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, Key(road)));
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(road, false)));
            // the lane loses the tag; one that was stopped by hand stays so
            ZoneGraphRoads.SetLaneStopped(Entities, Key(road), true);
            ZoneGraphRoads.SetProfile(Entities, ref road, _game.Profiles.GetProfile(Pavement(Walk)));
            _game.Build();
            _game.Run(2);
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, Key(road, false)));
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(road)));
            SetTimers(ref road);
            _game.Run(2);
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(road)));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Merge_KeepsTheTimers(bool isOnFirst)
        {
            var first = AddRoad(OneWay(Walk), new float3(0, 0, 0), new float3(0, 0, 20));
            var second = AddRoad(OneWay(Walk), new float3(0, 0, 20), new float3(0, 0, 40));
            _game.Build();
            if (isOnFirst) SetTimers(ref first, Timer(0f, 5f)); else SetTimers(ref second, Timer(0f, 5f));
            _game.Run(2);
            Assert.IsTrue(ZoneGraphRoads.Merge(Entities, ref first, second));
            _game.Build();
            _game.Run(2);
            Assert.AreEqual(1, Entities.GetBuffer<ZoneLaneTimer>(first).Length);
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, Key(first)));
        }

        [Test]
        public void SplitCrossing_NobodyWaitsInTheMiddle()
        {
            BuildCrossing();
            Assert.IsTrue(ZoneGraphRoads.Split(Entities, ref _crossing, 0, 0.5f, 0f, out var second));
            _game.Build();
            var agent = AddPedestrian(new float3(1, 0, 27));
            _game.Run(1);
            for (int i = 0; i < 100 && _game.Key(agent).Road != Id(_crossing); i++) _game.Run(1);
            Assert.AreEqual(Id(_crossing), _game.Key(agent).Road);
            SetStopped(_crossing, true);
            SetStopped(second, true);
            for (int i = 0; i < 70; i++)
            {
                _game.Run(1);
                Assert.IsFalse(IsWaiting(agent));
            }
            Assert.That(_game.Position(agent).z, Is.GreaterThan(38f));
        }

        [Test]
        public void AgentsWithDifferentPlaces_DoNotStandInEachOther()
        {
            BuildCrossing();
            SetStopped(_crossing, true);
            var wide = Pedestrian;
            wide.SlotSize = 0.8f;
            var agents = Enumerable.Range(0, 5).Select(i => AgentWorld.AddAgent(Entities, new float3(1, 0, 10 + 3 * i), behaviour: i % 2 == 0 ? Pedestrian : wide, speed: WalkSpeed, radius: 0.25f)).ToArray();
            _game.Run(250);
            var standing = agents.Where(agent => Waiting(agent).State == ZoneWaiting.Step.Standing).ToArray();
            Assert.That(standing.Length, Is.GreaterThanOrEqualTo(3));
            foreach (var a in standing)
                foreach (var b in standing)
                    if (a != b) Assert.That(math.distance(_game.Position(a), _game.Position(b)), Is.GreaterThan(0.24f));
        }

        /* The copy that replaces a baked road has its lights, and those of the baked road do not count any more. */
        [Test]
        public void Timers_OfABakedRoad_AreTakenOver()
        {
            var baked = _game.AddRoad(1ul << 63 | 5, OneWay(Walk), new float3(0, 0, 0), new float3(0, 0, 20));
            Entities.AddBuffer<ZoneLaneTimer>(baked).Add(Timer(0f, 5f));
            _game.Build();
            _game.Run(2);
            var key = _game.Regions.GetKey(new ZoneGraphLaneHandle(0, _game.Regions.Regions[0].Storage.Value.DataHandle));
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, key));
            var road = baked;
            using (var points = new NativeArray<ZoneRoadPoint>(ZoneGraphTestBuilder.Polyline(new float3(0, 0, 0), new float3(0, 0, 25)), Allocator.Temp)) ZoneGraphRoads.SetPoints(Entities, ref road, points);
            _game.Build();
            _game.Run(2);
            Assert.AreNotEqual(baked, road);
            Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(Entities, key));
            SetTimers(ref road);
            _game.Run(3);
            Assert.IsFalse(ZoneGraphRoads.IsLaneStopped(Entities, key), "the baked timer still works");
        }

        [Test]
        public void Timers_AreSaved_AndWorkAfterLoading()
        {
            BuildCrossing();
            SetTimers(ref _crossing, Timer(0f, 5f), Timer(4f, 1f, 2f, Quiet));
            ZoneGraphRoads.SetLaneTags(Entities, Key(_before), new ZoneGraphTagMask(Quiet));
            _game.Run(2);
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) ZoneGraphSave.Write(Entities, writer);
            LaneKey key = Key(_crossing), tagged = Key(_before);
            for (int i = 0; i < 2; i++) // also into the same game, where nothing seems to change
            {
                using var other = i == 0 ? new AgentWorld() : null;
                var game = other ?? _game;
                stream.Position = 0;
                ZoneGraphSave.Read(game.World, new BinaryReader(stream));
                game.Run(2);
                Assert.IsTrue(ZoneGraphRoads.IsLaneStopped(game.Entities, key));
                Assert.AreEqual(0, ZoneGraphRoads.GetLaneTags(game.Entities, tagged).Mask, "extra tags are temporary");
                using var query = game.Entities.CreateEntityQuery(typeof(ZoneLaneTimer));
                var timers = game.Entities.GetBuffer<ZoneLaneTimer>(query.GetSingletonEntity());
                Assert.AreEqual(2, timers.Length);
                Assert.AreEqual((4f, 1f, 2f, Quiet), (timers[1].OpenSeconds, timers[1].StoppedSeconds, timers[1].Offset, timers[1].LaneFilter.AnyTags.Mask));
            }
        }

        /* Version 1 has no count of timers, 1 and 2 do not say whether the game changed a profile. */
        [Test]
        public void SaveFileOfAnOldVersion_StillLoads([Values(1, 2)] int version)
        {
            var road = AddRoad(OneWay(Walk), new float3(0, 0, 0), new float3(0, 0, 20));
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) ZoneGraphSave.Write(Entities, writer);
            var file = stream.ToArray();
            var body = file.Skip(20).ToList();
            int atCount = 8 + 4 + 4 + (8 + 1 + 4 + 11) + 4 + (8 + 1 + 1 + 4); // id counter, replaced, one profile of one lane, roads, begin of the road
            Assert.AreEqual(0, BitConverter.ToInt32(body.ToArray(), atCount));
            if (version == 1) body.RemoveRange(atCount, 4);
            body.RemoveAt(8 + 4 + 4 + 8);
            var bytes = body.ToArray();
            ulong checksum;
            unsafe
            {
                fixed (byte* data = bytes)
                {
                    uint2 hash = xxHash3.Hash64(data, bytes.Length);
                    checksum = hash.x | (ulong)hash.y << 32;
                }
            }
            var old = file.Take(4).Concat(BitConverter.GetBytes(version)).Concat(BitConverter.GetBytes(bytes.Length)).Concat(BitConverter.GetBytes(checksum)).Concat(bytes).ToArray();
            using var other = new AgentWorld();
            ZoneGraphSave.Read(other.World, new BinaryReader(new MemoryStream(old)));
            Assert.AreEqual(1, other.Graph.Value.Lanes.Length);
            Assert.AreEqual(Key(road), other.Graph.Value.LaneKeys[0]);
        }

        /* Lights that nobody waits for change nothing for others. */
        [Test]
        public void LightsElsewhere_DoNotDisturbAgents()
        {
            using var quiet = new AgentWorld();
            var worlds = new[] { _game, quiet };
            var agents = new List<Entity>[2];
            for (int w = 0; w < 2; w++)
            {
                worlds[w].AddRoad(1, Pavement(Walk), new float3(0, 0, 0), new float3(0, 0, 40));
                worlds[w].AddRoad(2, Pavement(Walk), new float3(0, 0, 40), new float3(20, 0, 60));
                worlds[w].AddRoad(3, Pavement(Walk), new float3(0, 0, 40), new float3(-20, 0, 60));
                var far = worlds[w].AddRoad(4, Pavement(Walk), new float3(100, 0, 0), new float3(100, 0, 40));
                if (w == 0) worlds[w].Entities.AddBuffer<ZoneLaneTimer>(far).Add(Timer(0.3f, 0.2f));
                worlds[w].Build();
                agents[w] = Enumerable.Range(0, 10).Select(i => worlds[w].AddAgent(new float3(1, 0, 3 * i))).ToList();
                for (int i = 0; i < 10; i++) worlds[w].Entities.SetComponentData(agents[w][i], new ZoneGraphAgentRandom { Value = Unity.Mathematics.Random.CreateFromIndex((uint)i) });
            }
            for (int i = 0; i < 300; i++)
            {
                foreach (var world in worlds) world.Run(1);
                CollectionAssert.AreEqual(agents[1].Select(quiet.Position), agents[0].Select(_game.Position));
            }
        }

        /* ---- beside the centre line ---- */

        [Test]
        public void WalkingBesideTheCentre_KeepsTheDistance_AndStaysOnTheLane()
        {
            AddRoad(new[] { Lane(ZoneLaneDirection.Forward, 1, Walk), Lane(ZoneLaneDirection.Forward, 2, Walk), Lane(ZoneLaneDirection.Forward, 3, 32) }, new float3(0, 0, 0), new float3(0, 0, 30));
            AddRoad(new[] { Lane(ZoneLaneDirection.Forward, 1, Walk), Lane(ZoneLaneDirection.Forward, 2, Walk), Lane(ZoneLaneDirection.Forward, 3, 32) }, new float3(0, 0, 30), new float3(0, 0, 60));
            _game.Build();
            var walk = new ZoneGraphTagFilter { AnyTags = new ZoneGraphTagMask(Walk) };
            var agents = Enumerable.Range(0, 40).Select(i => AgentWorld.AddAgent(Entities, new float3(2.7f - 0.085f * i, 0, 1), walk, new ZoneAgentBehaviour { WalksBesideCentre = true }, WalkSpeed, 0.25f)).ToArray();
            var last = agents.Select(agent => _game.Position(agent).x).ToArray();
            for (int i = 0; i < 380; i++)
            {
                _game.Run(1);
                for (int k = 0; k < agents.Length; k++)
                {
                    float x = _game.Position(agents[k]).x;
                    Assert.That(x, Is.InRange(-1f + 0.25f - 0.01f, 3f - 0.25f + 0.01f), "x = 3..-1 are the two pavements"); // the third lane is for others
                    Assert.That(math.abs(x - last[k]), Is.LessThan(0.02f), "more than 1:10");
                    last[k] = x;
                }
            }
            Assert.That(last.Max() - last.Min(), Is.GreaterThan(2f), "all walk in the same line");
        }
    }
}
