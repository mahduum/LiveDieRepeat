using Runtime.ZoneGraphNavigationSystems;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Rebuilds the graph when roads were created, destroyed, changed, loaded or unloaded, in the game and in the editor world of open
       subscenes. Works in the background on a copy of the roads, over as many frames as it takes, and then hands the graph to
       ZoneGraphPublishSystem. Edits made meanwhile form the next build. Only changed roads are sampled again, the rest is kept in a cache.
       The editor world builds at once: outside Play Mode it only gets updates when something changes. */
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(BeginSimulationEntityCommandBufferSystem))]
    [UpdateBefore(typeof(ZoneGraphPublishSystem))]
    [CreateAfter(typeof(ZoneGraphPublishSystem))]
    public partial struct ZoneGraphBuildSystem : ISystem
    {
        /* A road of the last build. */
        private struct CachedRoad
        {
            public ulong Id;
            public uint2 Hash;
            /* Also cached when the road is broken and has no zone. */
            public RoadGeometry Geometry;
        }

        private struct BuildReport
        {
            public int DroppedRoads, SampledRoads;
        }

        /* Everything the running jobs use. Persistent, because a build may take longer than the four frames of TempJob. */
        private struct Build
        {
            public ZoneRoadSet Roads;
            public NativeList<uint2> Hashes;
            public NativeList<RoadGeometry> Geometry;
            public NativeList<int> RoadsToBuild;
            public NativeReference<bool> IsNeeded;
            public NativeReference<BuildReport> Report;
            public NativeReference<BlobAssetReference<ZoneGraphStorage>> Output;
            public JobHandle Handle;
        }

        private EntityQuery _roads, _junctions, _settings;
        private ZoneGraphBuildSettings _usedSettings;
        private int _settingsCount;
        private int _roadOrderVersion;
        private uint _registryVersion;
        private bool _isDirty;
        /* All roads of the last build, by id. Belongs to the jobs while a build runs. */
        private NativeList<CachedRoad> _cache;
        private Build _build;
        private uint _generation;

        public bool IsBuilding { get; private set; }
        public readonly ZoneGraphBuildSettings Settings => _usedSettings;
        /* Number of roads sampled by the last build. */
        public int SampledRoadCount { get; private set; }
        /* The next build starts after this job. Lets tests make a build as slow as they like. */
        public JobHandle BuildDependency;

        public void OnCreate(ref SystemState state)
        {
            _roads = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(ref state);
            _junctions = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneJunctionEntry>().Build(ref state);
            _settings = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphBuildSettings>().Build(ref state);
            _usedSettings = ZoneGraphBuildSettings.Default;
            _cache = new NativeList<CachedRoad>(Allocator.Persistent);
            // On the system's own entity: Unity copies ordinary entities of the editor world into the game when Play Mode starts.
            state.EntityManager.AddComponentData(state.SystemHandle, new ZoneRoadRegistry(Allocator.Persistent));
        }

        public void OnUpdate(ref SystemState state)
        {
            // Every frame, also during a build: the change filter only sees changes since the last update.
            int orderVersion = state.EntityManager.GetComponentOrderVersion<ZoneRoad>();
            var settings = FindSettings();
            uint registryVersion = SystemAPI.GetSingleton<ZoneRoadRegistry>().Version;
            _isDirty |= registryVersion != _registryVersion || orderVersion != _roadOrderVersion || HasEditedRoads() || !settings.Equals(_usedSettings);
            _roadOrderVersion = orderVersion;
            _registryVersion = registryVersion;
            _usedSettings = settings;

            if (IsBuilding && _build.Handle.IsCompleted) FinishBuild(ref state);
            if (_isDirty && !IsBuilding) StartBuild(ref state);
            if (IsBuilding && (state.WorldUnmanaged.Flags & WorldFlags.Editor) == WorldFlags.Editor) FinishBuild(ref state);
        }

        /* Builds and publishes all changes at once. For tools and tests, not for the running game. */
        public static void CompleteBuild(World world)
        {
            var systemHandle = world.GetOrCreateSystem<ZoneGraphBuildSystem>();
            var publishHandle = world.GetOrCreateSystem<ZoneGraphPublishSystem>();
            for (int i = 0; i < 2; i++) // twice, if a build was running already
            {
                systemHandle.Update(world.Unmanaged);
                ref var system = ref world.Unmanaged.GetUnsafeSystemRef<ZoneGraphBuildSystem>(systemHandle);
                if (system.IsBuilding) system.FinishBuild(ref world.Unmanaged.ResolveSystemStateRef(systemHandle));
                publishHandle.Update(world.Unmanaged);
            }
            world.EntityManager.CompleteAllTrackedJobs();
        }

        public void OnDestroy(ref SystemState state)
        {
            if (IsBuilding)
            {
                _build.Handle.Complete();
                if (_build.Output.Value.IsCreated) _build.Output.Value.Dispose();
                DisposeBuild();
            }
            foreach (var road in _cache) road.Geometry.Dispose();
            _cache.Dispose();
            state.EntityManager.CompleteAllTrackedJobs(); // the copy job reads profiles and replaced ids
            state.EntityManager.GetComponentData<ZoneRoadRegistry>(state.SystemHandle).Dispose();
        }

        /* The main thread only schedules: with many roads, even copying and comparing them takes several milliseconds. */
        private void StartBuild(ref SystemState state)
        {
            _isDirty = false;
            _build = new Build
            {
                Roads = new ZoneRoadSet(Allocator.Persistent),
                Hashes = new NativeList<uint2>(Allocator.Persistent),
                Geometry = new NativeList<RoadGeometry>(Allocator.Persistent),
                RoadsToBuild = new NativeList<int>(Allocator.Persistent),
                IsNeeded = new NativeReference<bool>(Allocator.Persistent),
                Report = new NativeReference<BuildReport>(Allocator.Persistent),
                Output = new NativeReference<BlobAssetReference<ZoneGraphStorage>>(Allocator.Persistent),
            };

            // Only the copy is part of state.Dependency. Everything that writes roads would wait for the other jobs too.
            state.Dependency = new CollectRoadsJob
            {
                RoadHandle = SystemAPI.GetComponentTypeHandle<ZoneRoad>(true),
                PointHandle = SystemAPI.GetBufferTypeHandle<ZoneRoadPoint>(true),
                EntryHandle = SystemAPI.GetBufferTypeHandle<ZoneJunctionEntry>(true),
                RuntimeHandle = SystemAPI.GetComponentTypeHandle<ZoneRuntimeRoad>(true),
                Replaced = SystemAPI.GetSingleton<ZoneRoadRegistry>().Replaced,
                Roads = _build.Roads,
            }.Schedule(_roads, state.Dependency);
            var compare = new CompareRoadsJob
            {
                Roads = _build.Roads, Settings = _usedSettings, Cache = _cache, Hashes = _build.Hashes, Geometry = _build.Geometry,
                RoadsToBuild = _build.RoadsToBuild, IsNeeded = _build.IsNeeded, Report = _build.Report,
            }.Schedule(JobHandle.CombineDependencies(state.Dependency, BuildDependency));
            BuildDependency = default;

            // Even if all roads changed, not more batches than half the workers: the game needs the others while a build runs.
            int batchSize = math.max(8, _roads.CalculateEntityCountWithoutFiltering() / math.max(1, JobsUtility.JobWorkerCount / 2) + 1);
            var handle = new ZoneGraphDataHandle(0, NextGeneration);
            var assemble = ZoneGraphBuilder.Schedule(_build.Roads, _usedSettings, handle, _build.RoadsToBuild, _build.Geometry, _build.IsNeeded,
                _build.Output, Allocator.Persistent, batchSize, compare);
            _build.Handle = new CacheRoadsJob
            {
                Roads = _build.Roads.Roads, Hashes = _build.Hashes, Geometry = _build.Geometry, IsNeeded = _build.IsNeeded, Cache = _cache,
            }.Schedule(assemble);
            JobHandle.ScheduleBatchedJobs();
            IsBuilding = true;
        }

        private uint NextGeneration => _generation == uint.MaxValue ? 1 : _generation + 1;

        private void FinishBuild(ref SystemState state)
        {
            _build.Handle.Complete();
            var report = _build.Report.Value;
            if (report.DroppedRoads > 0)
            {
                Debug.LogError($"ZoneGraph: {report.DroppedRoads} roads have the same id as another loaded road and are left out. Is a subscene loaded twice?");
            }
            if (_build.IsNeeded.Value)
            {
                _generation = NextGeneration;
                SampledRoadCount = report.SampledRoads;
                var publisher = state.WorldUnmanaged.GetExistingUnmanagedSystem<ZoneGraphPublishSystem>();
                state.WorldUnmanaged.GetUnsafeSystemRef<ZoneGraphPublishSystem>(publisher).SetNext(_build.Output.Value);
                state.WorldUnmanaged.ResolveSystemStateRef(publisher).Enabled = true;
            }
            DisposeBuild();
        }

        private void DisposeBuild()
        {
            _build.Roads.Dispose();
            _build.Hashes.Dispose();
            _build.Geometry.Dispose();
            _build.RoadsToBuild.Dispose();
            _build.IsNeeded.Dispose();
            _build.Report.Dispose();
            _build.Output.Dispose();
            _build = default;
            IsBuilding = false;
        }

        /* The filter is only set for this check. A second query with the same types would not help: Entities returns the same one for both,
           filter included. */
        private bool HasEditedRoads()
        {
            _roads.SetChangedVersionFilter(ComponentType.ReadOnly<ZoneRoad>());
            _roads.AddChangedVersionFilter(ComponentType.ReadOnly<ZoneRoadPoint>());
            bool result = !_roads.IsEmpty;
            _roads.ResetFilter();
            _junctions.SetChangedVersionFilter(ComponentType.ReadOnly<ZoneJunctionEntry>());
            result |= !_junctions.IsEmpty;
            _junctions.ResetFilter();
            return result;
        }

        /* Several subscenes may bring settings: the one with the lowest id wins, whatever the load order. */
        private ZoneGraphBuildSettings FindSettings()
        {
            var all = _settings.ToComponentDataArray<ZoneGraphBuildSettings>(Allocator.Temp);
            if (all.Length > 1 && all.Length != _settingsCount)
            {
                Debug.LogWarning($"ZoneGraph: {all.Length} build settings are loaded, only one is used. Keep one ZoneGraphDataAuthoring.");
            }
            _settingsCount = all.Length;
            if (all.Length == 0) return ZoneGraphBuildSettings.Default;
            var best = all[0];
            foreach (var settings in all)
            {
                if (settings.SourceId < best.SourceId) best = settings;
            }
            return best;
        }

        [BurstCompile]
        private struct CollectRoadsJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<ZoneRoad> RoadHandle;
            [ReadOnly] public BufferTypeHandle<ZoneRoadPoint> PointHandle;
            [ReadOnly] public BufferTypeHandle<ZoneJunctionEntry> EntryHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRuntimeRoad> RuntimeHandle;
            [ReadOnly] public NativeHashSet<ulong> Replaced;
            public ZoneRoadSet Roads;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var roads = chunk.GetNativeArray(ref RoadHandle);
                var points = chunk.GetBufferAccessor(ref PointHandle);
                bool hasEntries = chunk.Has(ref EntryHandle), isRuntime = chunk.Has(ref RuntimeHandle);
                var entries = hasEntries ? chunk.GetBufferAccessor(ref EntryHandle) : default;
                for (int i = 0; i < chunk.Count; i++)
                {
                    var road = roads[i];
                    if (road.Id == 0 || (!isRuntime && Replaced.Contains(road.Id))) continue;
                    if (road.Type == ZoneShapeType.Junction)
                    {
                        if (hasEntries) Roads.AddJunction(road.Id, road.Tags, entries[i].AsNativeArray());
                        continue;
                    }
                    if (!road.Profile.IsCreated) continue;
                    Roads.Add(road.Id, road.Type, road.IsClosed, road.Tags, points[i].AsNativeArray(), ref road.Profile.Value);
                }
            }
        }

        /* Snaps road ends and finds the roads that must be built. The geometry of the others moves from the cache into the build. */
        [BurstCompile]
        private struct CompareRoadsJob : IJob
        {
            public ZoneRoadSet Roads;
            public ZoneGraphBuildSettings Settings;
            public NativeList<CachedRoad> Cache;
            public NativeList<uint2> Hashes;
            public NativeList<RoadGeometry> Geometry;
            public NativeList<int> RoadsToBuild;
            public NativeReference<bool> IsNeeded;
            public NativeReference<BuildReport> Report;

            public void Execute()
            {
                int dropped = Roads.Prepare(Settings), count = Roads.Roads.Length;

                // Write access alone marks a road as changed. Every new graph costs all agents a repair, so be sure.
                bool isSame = count == Cache.Length;
                for (int i = 0; i < count; i++)
                {
                    Hashes.Add(Roads.Hash(i, Settings));
                    isSame = isSame && Cache[i].Id == Roads.Roads[i].Id && math.all(Cache[i].Hash == Hashes[i]);
                }
                IsNeeded.Value = !isSame;
                if (!isSame)
                {
                    int old = 0;
                    for (int i = 0; i < count; i++)
                    {
                        ulong id = Roads.Roads[i].Id;
                        while (old < Cache.Length && Cache[old].Id < id) Cache[old++].Geometry.Dispose(); // gone
                        bool isCached = old < Cache.Length && Cache[old].Id == id;
                        if (isCached && math.all(Cache[old].Hash == Hashes[i]))
                        {
                            Geometry.Add(Cache[old++].Geometry);
                            continue;
                        }
                        if (isCached) Cache[old++].Geometry.Dispose(); // changed
                        Geometry.Add(default);
                        RoadsToBuild.Add(i);
                    }
                    while (old < Cache.Length) Cache[old++].Geometry.Dispose();
                    Cache.Clear();
                }
                Report.Value = new BuildReport { DroppedRoads = dropped, SampledRoads = RoadsToBuild.Length };
            }
        }

        [BurstCompile]
        private struct CacheRoadsJob : IJob
        {
            [ReadOnly] public NativeList<ZoneRoadSet.Road> Roads;
            [ReadOnly] public NativeList<uint2> Hashes;
            [ReadOnly] public NativeList<RoadGeometry> Geometry;
            [ReadOnly] public NativeReference<bool> IsNeeded;
            public NativeList<CachedRoad> Cache;

            public void Execute()
            {
                if (!IsNeeded.Value) return;
                for (int i = 0; i < Roads.Length; i++) Cache.Add(new CachedRoad { Id = Roads[i].Id, Hash = Hashes[i], Geometry = Geometry[i] });
            }
        }
    }
}
