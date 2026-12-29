using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Rebuilds the graph when roads were created, destroyed, changed, loaded or unloaded, in the game and in the editor world of open
       subscenes. Works in the background on a copy of the changed roads, over as many frames as it takes, and then hands the graph to
       ZoneGraphPublishSystem. Edits made meanwhile form the next build. Only changed roads are sampled again, and only their regions are put
       together again, see ZoneGraphRegionBuild.
       The editor world builds at once: outside Play Mode it only gets updates when something changes. */
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateAfter(typeof(BeginSimulationEntityCommandBufferSystem))]
    [UpdateBefore(typeof(ZoneGraphPublishSystem))]
    [CreateAfter(typeof(ZoneGraphPublishSystem))]
    public partial struct ZoneGraphBuildSystem : ISystem
    {
        private EntityQuery _roads, _junctions, _settings;
        private ZoneGraphBuildSettings _usedSettings, _builtSettings;
        private int _settingsCount;
        private int _roadOrderVersion;
        private uint _registryVersion, _registryResets;
        private bool _isDirty;
        /* The next build must look at all roads: ids may have become valid without a change of the road itself. */
        private bool _lookAtAll;
        /* Belongs to the jobs while a build runs. */
        private ZoneBuildState _state;
        private ZoneGraphRegionBuild _build;
        private uint _generation;

        public bool IsBuilding { get; private set; }
        public readonly ZoneGraphBuildSettings Settings => _usedSettings;
        /* Number of roads sampled and regions put together by the last build that changed something. */
        public int SampledRoadCount { get; private set; }
        public int BuiltRegionCount { get; private set; }
        /* The next build starts after this job. Lets tests make a build as slow as they like. */
        public JobHandle BuildDependency;

        public void OnCreate(ref SystemState state)
        {
            _roads = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(ref state);
            _junctions = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneJunctionEntry>().Build(ref state);
            _settings = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphBuildSettings>().Build(ref state);
            _usedSettings = _builtSettings = ZoneGraphBuildSettings.Default;
            _state = new ZoneBuildState(Allocator.Persistent);
            // On the system's own entity: Unity copies ordinary entities of the editor world into the game when Play Mode starts.
            state.EntityManager.AddComponentData(state.SystemHandle, new ZoneRoadRegistry(Allocator.Persistent));
        }

        public void OnUpdate(ref SystemState state)
        {
            // Every frame, also during a build: the change filter only sees changes since the last update.
            int orderVersion = state.EntityManager.GetComponentOrderVersion<ZoneRoad>();
            var settings = FindSettings();
            var registry = SystemAPI.GetSingleton<ZoneRoadRegistry>();
            _isDirty |= registry.Version != _registryVersion || orderVersion != _roadOrderVersion || HasEditedRoads() || !settings.Equals(_builtSettings);
            _lookAtAll |= registry.Resets != _registryResets;
            _roadOrderVersion = orderVersion;
            _registryVersion = registry.Version;
            _registryResets = registry.Resets;
            _usedSettings = settings;

            // One result at a time: a build starts from the newest graph, and frees the one before that when it is published.
            if (IsBuilding && _build.Handle.IsCompleted && !GetPublisher(ref state).HasNext) FinishBuild(ref state);
            if (_isDirty && !IsBuilding) StartBuild(ref state, registry);
            if (IsBuilding && (state.WorldUnmanaged.Flags & WorldFlags.Editor) == WorldFlags.Editor && !GetPublisher(ref state).HasNext) FinishBuild(ref state);
        }

        private static ref ZoneGraphPublishSystem GetPublisher(ref SystemState state) =>
            ref state.WorldUnmanaged.GetUnsafeSystemRef<ZoneGraphPublishSystem>(state.WorldUnmanaged.GetExistingUnmanagedSystem<ZoneGraphPublishSystem>());

        /* Builds and publishes all changes at once. For tools and tests, not for the running game. */
        public static void CompleteBuild(World world)
        {
            var systemHandle = world.GetOrCreateSystem<ZoneGraphBuildSystem>();
            var publishHandle = world.GetOrCreateSystem<ZoneGraphPublishSystem>();
            // one more time if a build was running already, and again if that one found double ids
            for (int i = 0; i < 3; i++)
            {
                systemHandle.Update(world.Unmanaged);
                publishHandle.Update(world.Unmanaged);
                ref var system = ref world.Unmanaged.GetUnsafeSystemRef<ZoneGraphBuildSystem>(systemHandle);
                if (system.IsBuilding) system.FinishBuild(ref world.Unmanaged.ResolveSystemStateRef(systemHandle));
                publishHandle.Update(world.Unmanaged);
                if (!system._isDirty) break;
            }
            world.EntityManager.CompleteAllTrackedJobs();
        }

        public void OnDestroy(ref SystemState state)
        {
            if (IsBuilding)
            {
                _build.Handle.Complete();
                if (_build.Update.IsCreated) _build.Update.Abandon();
                _build.Dispose();
            }
            _state.Dispose();
            state.EntityManager.CompleteAllTrackedJobs(); // the copy job reads profiles and replaced ids
            state.EntityManager.GetComponentData<ZoneRoadRegistry>(state.SystemHandle).Dispose();
        }

        /* The main thread only schedules: with many roads, even looking for the changed ones takes too long. */
        private void StartBuild(ref SystemState state, in ZoneRoadRegistry registry)
        {
            _isDirty = false;
            _build = ZoneGraphRegionBuild.Schedule(ref state, _roads, new CollectRoadsJob
            {
                RoadHandle = SystemAPI.GetComponentTypeHandle<ZoneRoad>(true),
                PointHandle = SystemAPI.GetBufferTypeHandle<ZoneRoadPoint>(true),
                EntryHandle = SystemAPI.GetBufferTypeHandle<ZoneJunctionEntry>(true),
                RuntimeHandle = SystemAPI.GetComponentTypeHandle<ZoneRuntimeRoad>(true),
                Replaced = registry.Replaced,
            }, new ZoneGraphRegionBuild.Input
            {
                State = _state, Previous = GetPublisher(ref state).Newest, Settings = _usedSettings, Generation = _generation == uint.MaxValue ? 1 : _generation + 1,
                IsReset = !_usedSettings.Equals(_builtSettings), LookAtAll = _lookAtAll, NewlyReplaced = registry.NewlyReplaced.AsArray(),
            }, BuildDependency);
            GetPublisher(ref state).BuildHandle = _build.Handle;
            registry.NewlyReplaced.Clear();
            _builtSettings = _usedSettings;
            _lookAtAll = false;
            BuildDependency = default;
            IsBuilding = true;
        }

        private void FinishBuild(ref SystemState state)
        {
            _build.Handle.Complete();
            var report = _build.Report;
            if (report.DroppedRoads > 0)
            {
                Debug.LogError($"ZoneGraph: {report.DroppedRoads} roads have the same id as another loaded road and are left out. Is a subscene loaded twice?");
            }
            else if (report.HasNewDoubles && (state.WorldUnmanaged.Flags & WorldFlags.Editor) == WorldFlags.Editor)
            {
                // The game counts them in the next frame. Here, the next update may be a long time away.
                Debug.LogError("ZoneGraph: a road has the same id as another loaded road and is left out. Is a subscene loaded twice?");
            }
            _lookAtAll |= report.DroppedRoads > 0 || report.HasNewDoubles; // until no id is double any more
            _isDirty |= report.HasNewDoubles;
            if (_build.Update.IsCreated)
            {
                _generation = _generation == uint.MaxValue ? 1 : _generation + 1;
                SampledRoadCount = report.SampledRoads;
                BuiltRegionCount = report.BuiltRegions;
                GetPublisher(ref state).SetNext(_build.Update);
                state.WorldUnmanaged.ResolveSystemStateRef(state.WorldUnmanaged.GetExistingUnmanagedSystem<ZoneGraphPublishSystem>()).Enabled = true;
            }
            _build.Dispose();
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
    }
}
