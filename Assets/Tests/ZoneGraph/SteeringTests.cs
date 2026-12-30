using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Data;
using NUnit.Framework;
using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Transforms;
using ZoneGraphTestSupport;

namespace ZoneGraphTests
{
    /* Agents that steer to their target and avoid each other. */
    public class SteeringTests
    {
        private const uint Walk = 1, Crossing = 2;
        private const float Speed = 1.4f, Radius = 0.3f;
        private AgentWorld _game;
        private EntityManager Entities => _game.Entities;

        private static ZoneLaneDesc Lane(float width, ZoneLaneDirection direction, ushort id, uint tags = Walk)
        {
            var lane = ZoneGraphTestBuilder.Lane(width, direction, tags);
            lane._id = id;
            return lane;
        }

        private static ZoneLaneDesc[] OneWay(float width = 2f, uint tags = Walk) => new[] { Lane(width, ZoneLaneDirection.Forward, 1, tags) };
        private static ZoneLaneDesc[] BothWays(float width = 2f, uint tags = Walk) => new[] { Lane(width, ZoneLaneDirection.Forward, 1, tags), Lane(width, ZoneLaneDirection.Backward, 2, tags) };

        [SetUp]
        public void SetUp() => _game = new AgentWorld();

        [TearDown]
        public void TearDown() => _game.Dispose();

        private Entity AddAgent(float3 position, ZoneAgentSteering? steering = null, ZoneAgentBehaviour behaviour = default, float speed = Speed) =>
            AgentWorld.AddAgent(Entities, position, behaviour: behaviour, speed: speed, radius: Radius, steering: steering ?? ZoneAgentSteering.Default);

        private Entity AddObstacle(float3 position, float radius)
        {
            var obstacle = Entities.CreateEntity(typeof(LocalToWorld), typeof(ZoneObstacle));
            Entities.SetComponentData(obstacle, new LocalToWorld { Value = float4x4.Translate(position) });
            Entities.SetComponentData(obstacle, new ZoneObstacle { Radius = radius });
            return obstacle;
        }

        private float Distance(Entity a, Entity b) => math.distance(_game.Position(a), _game.Position(b));
        private float3 Velocity(Entity agent) => Entities.GetComponentData<ZoneAgentMotion>(agent).Velocity;

        [Test]
        public void AgentAlone_FollowsABend_AndStopsAtTheEnd()
        {
            _game.AddRoad(1, OneWay(), new float3(0, 0, 0), new float3(0, 1, 15), new float3(10, 2, 25), new float3(30, 2, 25));
            _game.Build();
            var agent = AddAgent(new float3(0, 0, 1));
            float worst = 0f, fastest = 0f;
            for (int i = 0; i < 500; i++)
            {
                _game.Run(1);
                var position = _game.Position(agent);
                worst = math.max(worst, Corners(position));
                fastest = math.max(fastest, math.length(Velocity(agent)));
            }
            Assert.That(worst, Is.LessThan(0.45f), "off the line");
            Assert.That(fastest, Is.LessThan(Speed * 1.43f + 0.001f));
            Assert.That(math.distance(_game.Position(agent), new float3(30, 2, 25)), Is.LessThan(0.2f));
            Assert.AreEqual(float3.zero, Velocity(agent));

            float Corners(float3 p)
            {
                float2 q = p.xz;
                return new[] { (new float2(0, 0), new float2(0, 15)), (new float2(0, 15), new float2(10, 25)), (new float2(10, 25), new float2(30, 25)) }
                    .Min(s => math.distance(q, s.Item1 + (s.Item2 - s.Item1) * math.saturate(math.dot(q - s.Item1, s.Item2 - s.Item1) / math.lengthsq(s.Item2 - s.Item1))));
            }
        }

        /* On the same line, so that only avoiding can help. */
        [TestCase(4f)]
        [TestCase(2f)]
        public void HeadOn_TheyPassEachOther(float detection)
        {
            var steering = ZoneAgentSteering.Default;
            steering.ObstacleDetectionDistance = detection;
            _game.AddRoad(1, OneWay(3f), new float3(0, 0, 0), new float3(0, 0, 40));
            _game.AddRoad(2, OneWay(3f), new float3(0, 0, 40), new float3(0, 0, 0));
            _game.Build();
            var up = AddAgent(new float3(0, 0, 5), steering);
            _game.Run(1);
            var down = AddAgent(new float3(0, 0, 35), steering);
            Assert.IsTrue(ZoneGraphAgents.Place(Entities, down, new ZoneAgentPlace { Lane = new LaneKey { Road = 2, StartEntry = 0, EndEntry = 1, Ordinal = 1 }, DistanceAlongLane = 5f }));
            Assert.IsTrue(ZoneGraphAgents.Place(Entities, up, new ZoneAgentPlace { Lane = new LaneKey { Road = 1, StartEntry = 0, EndEntry = 1, Ordinal = 1 }, DistanceAlongLane = 5f }));
            float nearest = float.MaxValue;
            for (int i = 0; i < 230; i++)
            {
                _game.Run(1);
                nearest = math.min(nearest, Distance(up, down));
            }
            Assert.That(nearest, Is.GreaterThan(0.7f * 2f * Radius));
            Assert.That(_game.Position(up).z, Is.GreaterThan(30f));
            Assert.That(_game.Position(down).z, Is.LessThan(10f));
        }

        /* Something else still writes everything the agents consist of: a frame must be scheduled behind it without waiting on the main thread. */
        [Test]
        public void AFrame_NeverWaitsForJobs()
        {
            _game.AddRoad(1, OneWay(), new float3(0, 0, 0), new float3(0, 0, 10));
            var stopped = _game.AddRoad(2, OneWay(2f, Walk | Crossing), new float3(0, 0, 10), new float3(0, 0, 20));
            using (var timers = new NativeArray<ZoneLaneTimer>(1, Allocator.Temp) { [0] = new ZoneLaneTimer { StoppedSeconds = 5f } }) ZoneGraphRoads.SetTimers(Entities, ref stopped, timers);
            _game.Build();
            var waiting = AddAgent(new float3(0, 0, 8));
            var walker = AddAgent(new float3(0, 0, 1));
            AgentWorld.AddAgent(Entities, new float3(0, 0, 2), speed: Speed, radius: Radius);
            AddObstacle(new float3(1, 0, 5), 0.3f);
            _game.Run(60);
            Assert.IsTrue(Entities.IsComponentEnabled<ZoneWaiting>(waiting), "the waiting is not covered");
            var added = AddAgent(new float3(0, 0, 3)); // has just been created, so it also looks for its lane

            using var gate = new ManualResetEventSlim(false);
            SlowWriterSystem.Gate = gate;
            SlowWriterSystem.IsDone = SlowWriterSystem.TimedOut = false;
            ZoneGraphRoads.SetLaneClosed(Entities, _game.Key(walker), true); // so that ZoneLaneStateSystem has something to do
            ZoneGraphRoads.SetLaneClosed(Entities, _game.Key(walker), false);
            bool hasWaited;
            try
            {
                _game.World.GetOrCreateSystem<SlowWriterSystem>().Update(_game.World.Unmanaged);
                _game.Step();
                hasWaited = SlowWriterSystem.IsDone;
            }
            finally
            {
                gate.Set();
                Entities.CompleteAllTrackedJobs();
            }
            Assert.IsFalse(hasWaited, "the main thread waited");
            Assert.IsTrue(SlowWriterSystem.IsDone);
            Assert.IsFalse(SlowWriterSystem.TimedOut);
            _game.Run(30);
            Assert.That(_game.Position(added).z, Is.GreaterThan(3.1f));
        }

        /* Agents without steering keep to their line, so the other one must do all of the avoiding. Several chunks of both kinds,
           all visited by the same thread: what the job knows about one chunk must not be used for the next one. */
        [Test]
        public void HeadOn_WithAgentsThatDoNotSteer([Values] bool steeringAgentsAreFirst)
        {
            int workers = JobsUtility.JobWorkerCount;
            JobsUtility.JobWorkerCount = 0;
            try
            {
                HeadOnWithAgentsThatDoNotSteer(steeringAgentsAreFirst);
            }
            finally
            {
                JobsUtility.JobWorkerCount = workers;
            }
        }

        private void HeadOnWithAgentsThatDoNotSteer(bool steeringAgentsAreFirst)
        {
            _game.AddRoad(1, OneWay(4f), new float3(0, 0, 0), new float3(0, 0, 60));
            _game.AddRoad(2, OneWay(4f), new float3(0, 0, 60), new float3(0, 0, 0));
            _game.AddRoad(3, OneWay(), new float3(500, 0, 0), new float3(500, 0, 600));
            _game.Build();
            Entity Steering(float3 position) => AddAgent(position);
            Entity Simple(float3 position) => AgentWorld.AddAgent(Entities, position, speed: Speed, radius: Radius);
            void Place(Entity agent, ulong road) =>
                Assert.IsTrue(ZoneGraphAgents.Place(Entities, agent, new ZoneAgentPlace { Lane = new LaneKey { Road = road, StartEntry = 0, EndEntry = 1, Ordinal = 1 }, DistanceAlongLane = 5f }));
            // the first one decides which kind comes first in the query
            var up = steeringAgentsAreFirst ? Steering(new float3(0, 0, 5)) : default;
            var down = Simple(new float3(0, 0, 55));
            if (!steeringAgentsAreFirst) up = Steering(new float3(0, 0, 5));
            for (int i = 0; i < 300; i++)
            {
                Steering(new float3(500, 0, 2 * i));
                Simple(new float3(500, 0, 2 * i + 1));
            }
            _game.Run(1);
            Place(up, 1);
            Place(down, 2);
            float nearest = float.MaxValue;
            for (int i = 0; i < 250; i++)
            {
                _game.Run(1);
                nearest = math.min(nearest, Distance(up, down));
                Assert.That(math.abs(_game.Position(down).x), Is.LessThan(0.01f));
            }
            Assert.That(nearest, Is.GreaterThan(0.7f * 2f * Radius));
            Assert.That(_game.Position(up).z, Is.GreaterThan(30f));
            Assert.That(_game.Position(down).z, Is.LessThan(30f));
        }

        [TestCase(0f)]
        [TestCase(0.9f)]
        [TestCase(-0.9f)]
        public void Obstacle_IsPassed(float x)
        {
            _game.AddRoad(1, BothWays(), new float3(0, 0, 0), new float3(0, 0, 40)); // from -2 to 2, the agent walks at 1
            _game.Build();
            var agent = AddAgent(new float3(1, 0, 2));
            var post = AddObstacle(new float3(1 + x, 0, 15), 0.4f);
            float nearest = float.MaxValue;
            for (int i = 0; i < 230 && _game.Position(agent).z < 25f; i++)
            {
                _game.Run(1);
                nearest = math.min(nearest, math.distance(_game.Position(agent), new float3(1 + x, 0, 15)));
                Assert.That(math.abs(_game.Position(agent).x), Is.LessThan(2f + 0.01f));
            }
            Assert.That(_game.Position(agent).z, Is.GreaterThan(24f), "stuck");
            Assert.That(nearest, Is.GreaterThan(0.4f + 0.6f * Radius));
            Entities.DestroyEntity(post);
            _game.Run(3);
        }

        /* Every position of an agent beside every position of a post that leaves room to pass, also in short frames and far from the origin. */
        [TestCase(0f, 0.1f)]
        [TestCase(0f, 1f / 30f)]
        [TestCase(300f, 1f / 60f)]
        [TestCase(1000f, 1f / 144f)]
        public void Obstacles_NobodyIsStuck(float origin, float deltaTime)
        {
            var cases = new List<(float Post, float Size, float Start)>();
            foreach (float size in new[] { 0.15f, 0.3f, 0.45f })
                for (int i = -10; i <= 17; i++)
                    foreach (float start in new[] { 0.5f, 1f, 1.1f, 1.5f, 1.6f })
                        if (2f + math.abs(0.1f * i) - size >= 1f) cases.Add((0.1f * i, size, start));
            // one road above the other
            for (int i = 0; i < cases.Count; i++) _game.AddRoad((ulong)i + 1, BothWays(), new float3(origin, 4 * i, 0), new float3(origin, 4 * i, 40));
            _game.Build();
            var agents = cases.Select((item, i) =>
            {
                AddObstacle(new float3(origin + item.Post, 4 * i, 15), item.Size);
                var agent = AddAgent(new float3(origin + item.Start, 4 * i, 2), behaviour: new ZoneAgentBehaviour { WalksBesideCentre = true });
                Entities.SetComponentData(agent, new ZoneGraphAgentRandom { Value = Unity.Mathematics.Random.CreateFromIndex((uint)i) }); // the same in every run
                return agent;
            }).ToArray();
            var isPast = new bool[cases.Count];
            _game.DeltaTimeOfSteps = deltaTime;
            for (float time = 0f; time < 40f; time += deltaTime)
            {
                _game.Run(1);
                for (int i = 0; i < agents.Length; i++) isPast[i] |= _game.Position(agents[i]).z > 20f;
            }
            var stuck = Enumerable.Range(0, cases.Count).Where(i => !isPast[i]).Select(i => $"{cases[i]} at {_game.Position(agents[i])}").ToArray();
            Assert.IsEmpty(stuck, string.Join("\n", stuck));
        }

        [Test]
        public void PlaceOnAMissingLane_AgentStands()
        {
            _game.AddRoad(1, OneWay(), new float3(0, 0, 0), new float3(0, 0, 40));
            _game.Build();
            var agent = AddAgent(new float3(0, 0, 2));
            _game.Run(30);
            var transform = LocalTransform.FromPosition(new float3(50, 0, 50)); // no lane near
            Entities.SetComponentData(agent, transform);
            Assert.IsFalse(ZoneGraphAgents.Place(Entities, agent, new ZoneAgentPlace { Lane = new LaneKey { Road = 99 } }));
            _game.Run(50);
            Assert.That(math.distance(_game.Position(agent), transform.Position), Is.LessThan(0.05f));
            Assert.AreEqual(MovementAction.Stand, Entities.GetComponentData<MoveTarget>(agent).CurrentAction);
        }

        [Test]
        public void FiftyBothWays_NobodyIsStuck_AndNobodyLeavesTheLanes()
        {
            _game.AddRoad(1, BothWays(), new float3(0, 0, 0), new float3(0, 0, 100));
            _game.Build();
            var random = new Unity.Mathematics.Random(5);
            var agents = Enumerable.Range(0, 50).Select(i => AddAgent(new float3(i % 2 == 0 ? 1 : -1, 0, 2 + 1.9f * i), behaviour: new ZoneAgentBehaviour { WalksBesideCentre = true })).ToArray();
            var travelled = new float[agents.Length];
            float nearest = float.MaxValue, outside = 0f;
            for (int i = 0; i < 1500; i++)
            {
                var before = agents.Select(_game.Position).ToArray();
                _game.Run(1);
                var after = agents.Select(_game.Position).ToArray();
                for (int k = 0; k < agents.Length; k++)
                {
                    Assert.IsTrue(math.all(math.isfinite(after[k])));
                    travelled[k] += math.distance(before[k], after[k]);
                    outside = math.max(outside, math.abs(after[k].x) - 2f);
                    for (int m = 0; m < k; m++) nearest = math.min(nearest, math.distance(after[k], after[m]));
                }
            }
            TestContext.WriteLine($"slowest {travelled.Min()} of {150 * Speed} m, nearest {nearest} m, outside {outside} m");
            Assert.That(travelled.Min(), Is.GreaterThan(0.6f * 150f * Speed), "stuck");
            Assert.That(outside, Is.LessThan(Radius));
            Assert.That(nearest, Is.GreaterThan(0.5f * Radius));
        }

        /* The first path starts where the agent is, also for one that was moved. */
        [Test]
        public void NewAndMovedAgents_StartFromWhereTheyAre()
        {
            _game.AddRoad(1, OneWay(), new float3(0, 0, 0), new float3(0, 0, 60));
            _game.Build();
            var agent = AddAgent(new float3(1.5f, 0, 20));
            for (int round = 0; round < 2; round++)
            {
                for (int i = 0; i < 40; i++)
                {
                    var before = _game.Position(agent);
                    _game.Run(1);
                    Assert.That(math.distance(before, _game.Position(agent)), Is.LessThan(Speed * 1.43f * AgentWorld.DeltaTime + 1e-3f));
                    Assert.That(math.distance(_game.Position(agent), Entities.GetComponentData<MoveTarget>(agent).Center), Is.LessThan(1.5f * Speed));
                }
                Assert.That(_game.Position(agent).z, Is.GreaterThan(round == 0 ? 23f : 43f));
                Assert.IsTrue(ZoneGraphAgents.Place(Entities, agent, new ZoneAgentPlace { Lane = _game.Key(agent), DistanceAlongLane = 40f }));
                Assert.AreEqual(new float3(0, 0, 40), _game.Position(agent));
            }
        }

        [Test]
        public void AgentsOnABridge_IgnoreThoseBelow()
        {
            _game.AddRoad(1, OneWay(), new float3(-20, 0, 0), new float3(20, 0, 0));
            _game.AddRoad(2, OneWay(), new float3(0, 4, -20), new float3(0, 4, 20));
            _game.Build();
            var below = AddAgent(new float3(-15, 0, 0));
            var above = AddAgent(new float3(0, 4, -15));
            for (int i = 0; i < 180; i++)
            {
                _game.Run(1);
                Assert.That(math.abs(_game.Position(below).z), Is.LessThan(0.01f));
                Assert.That(math.abs(_game.Position(above).x), Is.LessThan(0.01f));
            }
        }

        [Test]
        public void AgentsInOnePlace_SeparateWithoutNaN()
        {
            _game.AddRoad(1, OneWay(4f), new float3(0, 0, 0), new float3(0, 0, 60));
            _game.Build();
            var agents = Enumerable.Range(0, 5).Select(_ => AddAgent(new float3(0, 0, 5))).ToArray();
            _game.Run(100);
            foreach (var a in agents)
            {
                Assert.IsTrue(math.all(math.isfinite(_game.Position(a))) && math.all(math.isfinite(Entities.GetComponentData<LocalTransform>(a).Rotation.value)));
                foreach (var b in agents) if (a != b) Assert.That(Distance(a, b), Is.GreaterThan(Radius));
            }
        }

        [Test]
        public void SameWorldTwice_SameMovement_AlsoWhenOtherRegionsAreRebuilt()
        {
            float3[] Play(bool isBuilding)
            {
                using var game = new AgentWorld();
                game.AddRoad(1, BothWays(), new float3(0, 0, 0), new float3(0, 0, 60));
                game.Build();
                var agents = Enumerable.Range(0, 40).Select(i =>
                    AgentWorld.AddAgent(game.Entities, new float3(i % 2 == 0 ? 1 : -1, 0, 1 + i), speed: Speed, radius: Radius, steering: ZoneAgentSteering.Default)).ToArray();
                for (int i = 0; i < 30; i++)
                {
                    if (isBuilding) game.AddRoad((ulong)(100 + i), OneWay(), new float3(400 + 5 * i, 0, 0), new float3(400 + 5 * i, 0, 60));
                    game.Build();
                    game.Run(10);
                }
                return agents.Select(game.Position).ToArray();
            }
            var first = Play(false);
            CollectionAssert.AreEqual(first, Play(false));
            CollectionAssert.AreEqual(first, Play(true));
        }

        [Test]
        public void Crossing_SteeringAgentsWaitBesideEachOther_AndGoOn()
        {
            _game.AddRoad(1, BothWays(), new float3(0, 0, 0), new float3(0, 0, 30));
            _game.AddRoad(2, BothWays(tags: Walk | Crossing), new float3(0, 0, 30), new float3(0, 0, 38));
            _game.AddRoad(3, BothWays(), new float3(0, 0, 38), new float3(0, 0, 70));
            _game.Build();
            var behaviour = new ZoneAgentBehaviour { CrossingTags = new ZoneGraphTagMask(Crossing), SlotSize = 0.7f, SlotOffset = 0.75f, WalksBesideCentre = true };
            var keys = new[] { new LaneKey { Road = 2, StartEntry = 0, EndEntry = 1, Ordinal = 1 }, new LaneKey { Road = 2, StartEntry = 1, EndEntry = 0, Ordinal = 2 } };
            foreach (var key in keys) ZoneGraphRoads.SetLaneStopped(Entities, key, true);
            var agents = Enumerable.Range(0, 5).Select(i => AddAgent(new float3(1, 0, 12 + 2 * i), behaviour: behaviour)).ToArray();
            _game.Run(300);
            foreach (var a in agents)
            {
                Assert.AreEqual(ZoneWaiting.Step.Standing, Entities.GetComponentData<ZoneWaiting>(a).State);
                Assert.That(_game.Position(a).z, Is.InRange(27.8f, 30.2f));
                foreach (var b in agents) if (a != b) Assert.That(Distance(a, b), Is.GreaterThan(Radius));
            }
            var still = agents.Select(_game.Position).ToArray();
            _game.Run(100);
            Assert.That(agents.Select((a, i) => math.distance(_game.Position(a), still[i])).Max(), Is.LessThan(0.5f), "they do not come to rest");
            foreach (var key in keys) ZoneGraphRoads.SetLaneStopped(Entities, key, false);
            _game.Run(150);
            Assert.IsTrue(agents.All(a => _game.Position(a).z > 38f));
        }

        [Test]
        public void StandingAgent_MakesRoom_AndComesBack()
        {
            _game.AddRoad(1, OneWay(4f), new float3(0, 0, 0), new float3(0, 0, 20));
            _game.Build();
            var agent = AddAgent(new float3(0, 0, 15));
            _game.Run(100);
            var place = _game.Position(agent);
            var visitor = AddObstacle(place + new float3(0.3f, 0, 0), 0.4f);
            float farthest = 0f;
            for (int i = 0; i < 100; i++)
            {
                _game.Run(1);
                farthest = math.max(farthest, math.distance(place, _game.Position(agent)));
            }
            Assert.That(farthest, Is.InRange(0.15f, 1f));
            Entities.DestroyEntity(visitor);
            _game.Run(150);
            Assert.That(math.distance(place, _game.Position(agent)), Is.LessThan(0.35f));
        }

        [Test]
        public void RoadRemoved_SteeringAgentStops_AndGoesOnWhenItIsBack()
        {
            var road = _game.AddRoad(1, OneWay(), new float3(0, 0, 0), new float3(0, 0, 60));
            _game.Build();
            var agent = AddAgent(new float3(0, 0, 5));
            _game.Run(50);
            Entities.DestroyEntity(road);
            _game.Build();
            _game.Run(80);
            Assert.IsTrue(_game.IsLost(agent));
            Assert.AreEqual(float3.zero, Velocity(agent));
            var place = _game.Position(agent);
            _game.AddRoad(1, OneWay(), new float3(0, 0, 0), new float3(0, 0, 60));
            _game.Build();
            _game.Run(30);
            Assert.That(_game.Position(agent).z, Is.InRange(place.z + 2f, place.z + 5f));
        }

        [Test]
        public void SteeringFitsSpeed()
        {
            Assert.IsTrue(ZoneAgentSteering.Default.FitsSpeed(1.4f));
            Assert.IsFalse(ZoneAgentSteering.Default.FitsSpeed(7f));
            var fast = ZoneAgentSteering.Default;
            fast.ObstacleDetectionDistance = 15f;
            Assert.IsTrue(fast.FitsSpeed(7f));
            fast.MaxAcceleration = 1f;
            Assert.IsFalse(fast.FitsSpeed(7f));
        }
    }

    /* Claims to write all data of agents and lanes, in a job that lasts until the test opens the gate. Not the roads: they are only written on the main thread. */
    [DisableAutoCreation]
    internal partial struct SlowWriterSystem : ISystem
    {
        public static ManualResetEventSlim Gate;
        public static volatile bool IsDone, TimedOut;

        private struct WaitJob : IJob
        {
            public void Execute()
            {
                TimedOut = !Gate.Wait(5000);
                IsDone = true;
            }
        }

        public void OnUpdate(ref SystemState state)
        {
            // asking for write access is what makes the jobs of other systems wait
            SystemAPI.GetSingletonRW<ZoneGraphDataSource>();
            SystemAPI.GetSingletonRW<ZoneLaneStates>();
            SystemAPI.GetComponentLookup<LocalTransform>();
            SystemAPI.GetComponentLookup<LocalToWorld>();
            SystemAPI.GetComponentLookup<MoveTarget>();
            SystemAPI.GetComponentLookup<ZoneAgentMotion>();
            SystemAPI.GetComponentLookup<ZoneAgentStanding>();
            SystemAPI.GetComponentLookup<ZoneObstacle>();
            SystemAPI.GetComponentLookup<ZoneWaiting>();
            SystemAPI.GetComponentLookup<LaneLost>();
            SystemAPI.GetComponentLookup<CurrentLaneChangedSignal>();
            SystemAPI.GetComponentLookup<FollowPointPathDoneSignal>();
            SystemAPI.GetComponentLookup<ZoneGraphAgentSettings>();
            SystemAPI.GetComponentLookup<ZoneGraphAgentRandom>();
            SystemAPI.GetComponentLookup<ZoneGraphLaneLocationFragment>();
            SystemAPI.GetComponentLookup<ZoneGraphCachedLaneFragment>();
            SystemAPI.GetComponentLookup<ZoneGraphShortPath>();
            state.Dependency = new WaitJob().Schedule(state.Dependency);
            JobHandle.ScheduleBatchedJobs();
        }
    }
}
