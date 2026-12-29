using Runtime.CoreSystems;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Rebuilds the graph when roads were loaded, unloaded or changed, in the game and in the editor world of open subscenes, and publishes
       it in ZoneGraphDataSource under a new generation. Runs before everything that uses lanes. */
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(SignalReceiverSystemGroup))]
    public partial struct ZoneGraphBuildSystem : ISystem
    {
        private EntityQuery _roads, _settings;
        private ZoneGraphBuildSettings _usedSettings;
        private BlobAssetReference<ZoneGraphStorage> _graph;
        private int _roadOrderVersion;
        private uint _generation;
        private int _settingsCount;
        private uint2 _contentHash;

        public void OnCreate(ref SystemState state)
        {
            _roads = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(ref state);
            _settings = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphBuildSettings>().Build(ref state);
            _usedSettings = ZoneGraphBuildSettings.Default;
            // On the system's own entity: Unity copies ordinary entities of the editor world into the game when Play Mode starts,
            // which would give the game a second singleton.
            state.EntityManager.AddComponent<ZoneGraphDataSource>(state.SystemHandle);
        }

        public void OnUpdate(ref SystemState state)
        {
            // Roads that were removed or got other components change the order version, edited roads pass the change filter.
            int orderVersion = state.EntityManager.GetComponentOrderVersion<ZoneRoad>();
            bool hasChanged = orderVersion != _roadOrderVersion || HasEditedRoads();
            _roadOrderVersion = orderVersion;

            var settings = FindSettings();
            bool newSettings = !settings.Equals(_usedSettings);
            _usedSettings = settings;
            if ((!hasChanged && !newSettings) || (!_graph.IsCreated && _roads.IsEmptyIgnoreFilter)) return;

            _roads.CompleteDependency(); // jobs that write roads
            var roads = new ZoneRoadSet(Allocator.TempJob);
            CollectRoads(ref state, ref roads);
            int duplicates = roads.SortAndRemoveDuplicates();
            if (duplicates > 0)
            {
                Debug.LogError($"ZoneGraph: {duplicates} roads have the same id as another loaded road and are left out. Is a subscene loaded twice?");
            }

            // Write access alone marks a road as changed. A rebuild makes all agents look for their lane again, so be sure.
            var contentHash = roads.ContentHash();
            if (_graph.IsCreated && !newSettings && math.all(contentHash == _contentHash))
            {
                roads.Dispose();
                return;
            }
            _contentHash = contentHash;

            _generation = _generation == uint.MaxValue ? 1 : _generation + 1;
            var graph = ZoneGraphBuilder.Build(roads, settings, new ZoneGraphDataHandle(0, _generation));
            roads.Dispose();

            // Jobs of the last frame may still read the old graph.
            state.EntityManager.CompleteDependencyBeforeRW<ZoneGraphDataSource>();
            state.EntityManager.SetComponentData(state.SystemHandle, new ZoneGraphDataSource { Storage = graph });
            if (_graph.IsCreated) _graph.Dispose();
            _graph = graph;
        }

        public void OnDestroy(ref SystemState state)
        {
            state.EntityManager.CompleteAllTrackedJobs();
            if (_graph.IsCreated) _graph.Dispose();
        }

        /* The filter is only set for this check. A second query with the same types would not help: Entities returns the same one for both,
           filter included. */
        private bool HasEditedRoads()
        {
            _roads.SetChangedVersionFilter(ComponentType.ReadOnly<ZoneRoad>());
            _roads.AddChangedVersionFilter(ComponentType.ReadOnly<ZoneRoadPoint>());
            bool result = !_roads.IsEmpty;
            _roads.ResetFilter();
            return result;
        }

        private void CollectRoads(ref SystemState state, ref ZoneRoadSet target)
        {
            var roadHandle = SystemAPI.GetComponentTypeHandle<ZoneRoad>(true);
            var pointHandle = SystemAPI.GetBufferTypeHandle<ZoneRoadPoint>(true);
            foreach (var chunk in _roads.ToArchetypeChunkArray(Allocator.Temp))
            {
                var roads = chunk.GetNativeArray(ref roadHandle);
                var points = chunk.GetBufferAccessor(ref pointHandle);
                for (int i = 0; i < chunk.Count; i++)
                {
                    var road = roads[i];
                    if (road.Id == 0 || !road.Profile.IsCreated) continue;
                    target.Add(road.Id, road.Type, road.IsClosed, road.Tags, points[i].AsNativeArray(), ref road.Profile.Value);
                }
            }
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
