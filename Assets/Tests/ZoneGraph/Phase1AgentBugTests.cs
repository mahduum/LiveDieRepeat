using System.Diagnostics;
using System.Threading;
using Data;
using NUnit.Framework;
using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Core;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;
using ZoneGraphTestSupport;

namespace ZoneGraphTests
{
    /* How agents follow lanes, with one test for every agent bug that phase 1 fixed. */
    public class Phase1AgentBugTests
    {
        private const float DeltaTime = 0.1f, Speed = 7f;
        private static readonly ZoneLaneDesc[] OneLane = { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward) };

        private World _world;
        private Entity _graph, _agent;
        private BlobAssetReference<ZoneGraphStorage> _blob;
        private double _time;
        private bool _roadsAreClosed;

        [SetUp]
        public void SetUp()
        {
            _world = new World("ZoneGraph agent test");
            _time = 0;
            _roadsAreClosed = false;
        }

        [TearDown]
        public void TearDown()
        {
            _world.EntityManager.CompleteAllTrackedJobs();
            _world.Dispose();
            if (_blob.IsCreated) _blob.Dispose();
        }

        [Test]
        public void Agent_SnapsToLaneAndDrives()
        {
            Spawn(new float3(0, 0, 0), new float3(0, 0, 0), new float3(0, 0, 50));
            Run(20);
            Assert.AreEqual(Speed * DeltaTime * 20, Position().z, 0.1f);
        }

        [Test]
        public void Agent_StartsItsPathWhereItStands()
        {
            Spawn(new float3(2, 0, 10), new float3(0, 0, 0), new float3(0, 0, 50));
            Run(1);
            float3 facing = math.forward(_world.EntityManager.GetComponentData<LocalTransform>(_agent).Rotation);
            Assert.That(math.dot(facing, math.normalize(Position() - new float3(2, 0, 10))), Is.GreaterThan(0.99f), "the agent slides sideways");
            Assert.That(math.distance(Position(), new float3(2, 0, 10)), Is.LessThanOrEqualTo(Speed * DeltaTime * 1.5f),
                "the agent jumped onto the lane");

            for (int i = 0; i < 20; i++)
            {
                var before = Position();
                Run(1);
                Assert.That(math.distance(Position(), before), Is.LessThanOrEqualTo(Speed * DeltaTime * 1.5f), "the agent jumped later");
            }
            Assert.AreEqual(0f, Position().x, 0.1f, "the agent never reached the lane");
            Assert.That(Position().z, Is.GreaterThan(15f), "the agent does not drive");
        }

        [Test]
        public void Agent_KeepsSpeedAcrossLanes()
        {
            // 40 lanes of 5 m: a lane end every 7.1 frames
            var corners = new float3[41];
            for (int i = 0; i < corners.Length; i++) corners[i] = new float3(0, 0, 5 * i);
            Spawn(new float3(0, 0, 0), corners);
            const int frames = 200;
            Run(frames);
            Assert.AreEqual(Speed * DeltaTime * frames, Position().z, 0.5f, "distance driven");
        }

        [Test]
        public void Agent_DrivesRoundARingWithoutStopping()
        {
            _roadsAreClosed = true;
            Spawn(1, default, float3.zero, (OneLane, Road(new float3(0, 0, 0), new float3(0, 0, 20), new float3(20, 0, 20), new float3(20, 0, 0), new float3(0, 0, 0))));
            float driven = 0f, previous = 0f;
            for (int i = 0; i < 300; i++) // 210 m, more than two rounds of 80 m
            {
                var before = Position();
                Run(1);
                Assert.That(math.distance(Position(), before), Is.LessThanOrEqualTo(Speed * DeltaTime * 2.01f), "the agent jumped");
                float along = _world.EntityManager.GetComponentData<ZoneGraphLaneLocationFragment>(_agent).DistanceAlongLane;
                driven += along >= previous - 1f ? along - previous : along - previous + 80f;
                previous = along;
            }
            Assert.AreEqual(Speed * DeltaTime * 300, driven, 1f);
        }

        /* At a dead end the agent turns onto the opposite lane, 3 m beside it. */
        [Test]
        public void Agent_TurnsRoundWithoutJumping()
        {
            var twoWay = new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward), ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Backward) };
            Spawn(1, default, new float3(1.5f, 0, 5), (twoWay, Road(new float3(0, 0, 0), new float3(0, 0, 20))));
            for (int i = 0; i < 40; i++)
            {
                var before = Position();
                Run(1);
                Assert.That(math.distance(Position(), before), Is.LessThanOrEqualTo(Speed * DeltaTime * 2.01f), "the agent jumped");
            }
            Assert.AreEqual(-1.5f, Position().x, 0.1f, "the agent is not on the opposite lane");
        }

        /* One curved lane: its short paths hold three points each, so there are many paths but no lane change. */
        [Test]
        public void Agent_KeepsSpeedInCurves()
        {
            var points = new ZoneRoadPoint[181];
            for (int i = 0; i < points.Length; i++)
            {
                math.sincos(math.radians(i * 0.5f), out float sin, out float cos);
                points[i] = new ZoneRoadPoint { Position = new float3(60 - 60 * cos, 0, 60 * sin), Up = math.up() };
            }
            Spawn(1, default, float3.zero, (OneLane, points));
            const int frames = 100;
            Run(frames);
            Assert.AreEqual(Speed * DeltaTime * frames, _world.EntityManager.GetComponentData<ZoneGraphLaneLocationFragment>(_agent).DistanceAlongLane, 0.5f);
        }

        [Test]
        public void Agent_SnapsOnlyToLanesOfItsFilter()
        {
            var filter = new ZoneGraphTagFilter { AnyTags = new ZoneGraphTagMask(2u) };
            Spawn(1, filter, float3.zero, (Tagged(1u), Road(new float3(0, 0, 0), new float3(0, 0, 50))), (Tagged(2u), Road(new float3(3, 0, 0), new float3(3, 0, 50))));
            Run(1);
            Assert.AreEqual(1, _world.EntityManager.GetComponentData<ZoneGraphLaneLocationFragment>(_agent).LaneHandle.Index);
        }

        /* A lane for everybody that splits into a car lane and a pedestrian lane. */
        [Test]
        public void Agents_ChooseNextLaneByTheirFilter()
        {
            var filter = new ZoneGraphTagFilter { AnyTags = new ZoneGraphTagMask(1u) };
            Spawn(16, filter, float3.zero, (Tagged(3u), Road(new float3(0, 0, 0), new float3(0, 0, 10))),
                (Tagged(1u), Road(new float3(0, 0, 10), new float3(0, 0, 60))), (Tagged(2u), Road(new float3(0, 0, 10), new float3(40, 0, 40))));
            Run(30);
            using var query = _world.EntityManager.CreateEntityQuery(typeof(ZoneGraphLaneLocationFragment));
            using var locations = query.ToComponentDataArray<ZoneGraphLaneLocationFragment>(Allocator.Temp);
            int onCarLane = 0, onForbiddenLane = 0;
            foreach (var location in locations)
            {
                if (location.LaneHandle.Index == 1) onCarLane++;
                if (location.LaneHandle.Index == 2) onForbiddenLane++;
            }
            Assert.AreEqual(0, onForbiddenLane, "agents on a lane outside their filter");
            Assert.AreEqual(16, onCarLane);
        }

        /* The opposite lane of a dead end is closed to this agent. */
        [Test]
        public void Agent_DoesNotTurnRoundOntoForbiddenLane()
        {
            var filter = new ZoneGraphTagFilter { AnyTags = new ZoneGraphTagMask(1u) };
            var twoWay = new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, 1u), ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Backward, 2u) };
            Spawn(1, filter, new float3(1.5f, 0, 5), (twoWay, Road(new float3(0, 0, 0), new float3(0, 0, 20))));
            Run(60);
            Assert.AreEqual(0, _world.EntityManager.GetComponentData<ZoneGraphLaneLocationFragment>(_agent).LaneHandle.Index);
            GraphBaselineTests.AssertPoint(new float3(1.5f, 0, 20), Position());
        }

        [Test]
        public void ShortPath_CanBeLongerThan327Metres()
        {
            var path = PathOnLane(500f, out _);
            Assert.AreEqual(500f, path.Points[path.NumPoints - 1].Distance, 0.1f);
        }

        [Test]
        public void CachedLane_WorksBeyond327Metres([Values(250f, 450f)] float distance)
        {
            PathOnLane(500f, out var cache);
            GraphBaselineTests.AssertPoint(new float3(0, 0, distance), cache.GetPointAtDistance(distance), 0.05f);
        }

        [Test]
        public void CachedLane_KeepsPointPositions()
        {
            // the corner lies at 10.04 m, which 10 cm steps round to 10.0
            BuildGraph((OneLane, Road(new float3(0, 0, 0), new float3(0, 0, 10.04f), new float3(10, 0, 10.04f))));
            var cache = new ZoneGraphCachedLaneFragment();
            cache.CacheLaneData(ref _blob.Value, new ZoneGraphLaneHandle(0, _blob.Value.DataHandle), 0f, 20.04f, 0f);
            float3 corner = _blob.Value.LanePoints[1];
            GraphBaselineTests.AssertPoint(corner, cache.GetPointAtDistance(_blob.Value.LanePointProgressions[1]), 0.005f);
        }

        [Test]
        public void ClearingSignals_DoesNotWaitForJobs()
        {
            var entity = _world.EntityManager.CreateEntity(typeof(CurrentLaneChangedSignal), typeof(FollowPointPathDoneSignal));
            var slow = _world.GetOrCreateSystem<SlowSignalWriterSystem>();
            var clear = _world.GetOrCreateSystem<SignalClearSystem>();
            slow.Update(_world.Unmanaged);
            var watch = Stopwatch.StartNew();
            clear.Update(_world.Unmanaged);
            Assert.That(watch.ElapsedMilliseconds, Is.LessThan(SlowSignalWriterSystem.JobMilliseconds / 2), "main thread waited for a job");
            _world.EntityManager.CompleteAllTrackedJobs();
            Assert.IsFalse(_world.EntityManager.IsComponentEnabled<CurrentLaneChangedSignal>(entity), "lane signal not cleared");
            Assert.IsFalse(_world.EntityManager.IsComponentEnabled<FollowPointPathDoneSignal>(entity), "path signal not cleared");
        }

        [Test]
        public void Agent_DrivesOnAfterGraphWasMissingForOneFrame([Values] bool singletonDisappears)
        {
            Spawn(new float3(0, 0, 0), new float3(0, 0, 0), new float3(0, 0, 5), new float3(0, 0, 50));
            var entities = _world.EntityManager;
            for (int i = 0; i < 20 && !entities.IsComponentEnabled<FollowPointPathDoneSignal>(_agent); i++) Run(1);
            Assert.IsTrue(entities.IsComponentEnabled<FollowPointPathDoneSignal>(_agent), "test setup: no signal was raised");

            if (singletonDisappears) entities.DestroyEntity(_graph); // as when its subscene unloads
            else entities.SetComponentData(_graph, new ZoneGraphDataSource());
            Run(1);
            if (singletonDisappears) _graph = entities.CreateEntity(typeof(ZoneGraphDataSource));
            entities.SetComponentData(_graph, new ZoneGraphDataSource { Storage = _blob });
            float before = Position().z;
            Run(10);
            Assert.That(Position().z - before, Is.GreaterThan(1f), "the agent is stuck");
        }

        /* Real roads, the real build system and agents: the graph is rebuilt while they drive, without waiting for their jobs. */
        [Test]
        public void Agent_KeepsItsRoadWhenGraphIsRebuilt()
        {
            Spawn(new float3(0, 0, 0), new float3(0, 0, 0), new float3(0, 0, 100)); // only for the agent and its systems
            var entities = _world.EntityManager;
            entities.DestroyEntity(_graph);
            entities.SetComponentData(_agent, new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default });
            var simulation = _world.GetExistingSystemManaged<SimulationSystemGroup>();
            var build = _world.GetOrCreateSystem<ZoneGraphBuildSystem>();
            simulation.AddSystemToUpdateList(build);
            simulation.SortSystems();
            using var profiles = new ZoneGraphTestBuilder();
            var own = RoadBuilderTests.AddRoadEntity(entities, profiles, 1000, new float3(0, 0, 0), new float3(0, 0, 100));
            Run(20);
            ulong Road() => entities.GetComponentData<ZoneGraphDataSource>(build).Storage.Value.LaneKeys[Lane().LaneHandle.Index].Road;
            ZoneGraphLaneLocationFragment Lane() => entities.GetComponentData<ZoneGraphLaneLocationFragment>(_agent);
            uint Generation() => entities.GetComponentData<ZoneGraphDataSource>(build).Storage.Value.DataHandle.Generation;
            Assert.AreEqual(1000ul, Road());
            float3 previous = Position();

            // Roads with lower ids move every lane to another index. Far away, so an old index gives a visible jump.
            for (ulong id = 1; id <= 20; id++)
            {
                uint generation = Generation();
                RoadBuilderTests.AddRoadEntity(entities, profiles, id, new float3(500, 0, 0), new float3(500, 0, 100));
                Step();
                Step();
                _world.EntityManager.CompleteAllTrackedJobs();
                Assert.AreNotEqual(generation, Generation(), "not rebuilt");
                Assert.AreEqual(Generation(), Lane().LaneHandle.DataHandle.Generation, "old handle");
                Assert.AreEqual(1000ul, Road(), "the agent is on another road");
                Assert.That(math.distance(Position(), previous), Is.LessThan(Speed * DeltaTime * 4f), "the agent jumped");
                previous = Position();
            }
            Assert.That(previous.z, Is.GreaterThan(5f), "the agent does not drive");

            using (var all = entities.CreateEntityQuery(typeof(ZoneRoad))) entities.DestroyEntity(all);
            Run(5);
            Assert.IsFalse(Lane().LaneHandle.IsValid(), "the lane is gone");
            Assert.AreEqual(previous, Position());
        }

        private static ZoneLaneDesc[] Tagged(uint tags) => new[] { ZoneGraphTestBuilder.Lane(3f, ZoneLaneDirection.Forward, tags) };
        private static ZoneRoadPoint[] Road(params float3[] corners) => ZoneGraphTestBuilder.Polyline(corners);

        private void BuildGraph(params (ZoneLaneDesc[] profile, ZoneRoadPoint[] points)[] roads)
        {
            using var builder = new ZoneGraphTestBuilder();
            foreach (var (profile, points) in roads) builder.AddRoad(profile, points, _roadsAreClosed);
            _blob = builder.Build();
        }

        private ZoneGraphShortPath PathOnLane(float length, out ZoneGraphCachedLaneFragment cache)
        {
            BuildGraph((OneLane, Road(new float3(0, 0, 0), new float3(0, 0, length))));
            cache = new ZoneGraphCachedLaneFragment();
            cache.CacheLaneData(ref _blob.Value, new ZoneGraphLaneHandle(0, _blob.Value.DataHandle), 0f, length, 0f);
            var path = new ZoneGraphShortPath();
            Assert.IsTrue(path.RequestPath(cache, new ZoneGraphShortPathRequest { TargetDistance = length }, 0f, 0.5f));
            return path;
        }

        /* One road per pair of neighbouring corners and one agent. */
        private void Spawn(float3 position, params float3[] corners)
        {
            var roads = new (ZoneLaneDesc[], ZoneRoadPoint[])[corners.Length - 1];
            for (int i = 0; i < roads.Length; i++) roads[i] = (OneLane, Road(corners[i], corners[i + 1]));
            Spawn(1, default, position, roads);
        }

        /* Agents with the components of ZoneGraphAgentAuthoring and the systems that move them. */
        private void Spawn(int agentCount, ZoneGraphTagFilter filter, float3 position, params (ZoneLaneDesc[], ZoneRoadPoint[])[] roads)
        {
            BuildGraph(roads);
            var entities = _world.EntityManager;
            _graph = entities.CreateEntity(typeof(ZoneGraphDataSource));
            entities.SetComponentData(_graph, new ZoneGraphDataSource { Storage = _blob });
            _agent = entities.CreateEntity(typeof(LocalTransform), typeof(ZoneGraphAgentSettings), typeof(ZoneGraphLaneLocationFragment),
                typeof(ZoneGraphCachedLaneFragment), typeof(ZoneGraphShortPath), typeof(FMassZoneGraphPathRequestFragment), typeof(MoveTarget),
                typeof(ZoneGraphAgentRandom), typeof(CurrentLaneChangedSignal), typeof(FollowPointPathDoneSignal));
            entities.SetComponentData(_agent, LocalTransform.FromPosition(position));
            entities.SetComponentData(_agent, new ZoneGraphAgentSettings { Speed = Speed, QueryRadius = 5f, CacheInflateDistance = 2f, AgentRadius = 0.5f, LaneFilter = filter });
            entities.SetComponentData(_agent, new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default });
            entities.SetComponentData(_agent, new ZoneGraphCachedLaneFragment { LaneHandle = ZoneGraphLaneHandle.Default });
            entities.SetComponentData(_agent, new ZoneGraphShortPath { NextLaneHandle = ZoneGraphLaneHandle.Default });
            entities.SetComponentEnabled<CurrentLaneChangedSignal>(_agent, false);
            entities.SetComponentEnabled<FollowPointPathDoneSignal>(_agent, false);
            for (int i = 1; i < agentCount; i++) entities.Instantiate(_agent);

            var simulation = _world.GetOrCreateSystemManaged<SimulationSystemGroup>();
            var receivers = _world.GetOrCreateSystemManaged<SignalReceiverSystemGroup>();
            receivers.AddSystemToUpdateList(_world.GetOrCreateSystem<ZoneGraphLaneNavigationSystem>());
            simulation.AddSystemToUpdateList(receivers);
            simulation.AddSystemToUpdateList(_world.GetOrCreateSystem<SignalClearSystem>());
            simulation.AddSystemToUpdateList(_world.GetOrCreateSystem<ZoneGraphPathFollowSystem>());
            simulation.AddSystemToUpdateList(_world.GetOrCreateSystem<ZoneGraphAgentMoveSystem>());
            simulation.SortSystems();
        }

        private void Run(int frames)
        {
            for (int i = 0; i < frames; i++) Step();
            _world.EntityManager.CompleteAllTrackedJobs();
        }

        private void Step()
        {
            _time += DeltaTime;
            _world.SetTime(new TimeData(_time, DeltaTime));
            _world.GetExistingSystemManaged<SimulationSystemGroup>().Update();
        }

        private float3 Position() => _world.EntityManager.GetComponentData<LocalTransform>(_agent).Position;
    }

    [DisableAutoCreation]
    internal partial struct SlowSignalWriterSystem : ISystem
    {
        public const int JobMilliseconds = 400;

        private struct SlowJob : IJob
        {
            [NativeDisableContainerSafetyRestriction] public ComponentLookup<CurrentLaneChangedSignal> LaneChanged;
            [NativeDisableContainerSafetyRestriction] public ComponentLookup<FollowPointPathDoneSignal> PathDone;
            public void Execute() => Thread.Sleep(JobMilliseconds);
        }

        private ComponentLookup<CurrentLaneChangedSignal> _laneChanged;
        private ComponentLookup<FollowPointPathDoneSignal> _pathDone;

        public void OnCreate(ref SystemState state)
        {
            _laneChanged = state.GetComponentLookup<CurrentLaneChangedSignal>();
            _pathDone = state.GetComponentLookup<FollowPointPathDoneSignal>();
        }

        public void OnUpdate(ref SystemState state)
        {
            _laneChanged.Update(ref state);
            _pathDone.Update(ref state);
            state.Dependency = new SlowJob { LaneChanged = _laneChanged, PathDone = _pathDone }.Schedule(state.Dependency);
            JobHandle.ScheduleBatchedJobs();
        }
    }
}
