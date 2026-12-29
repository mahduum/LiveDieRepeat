using System;
using System.Collections.Generic;
using System.Reflection;
using Runtime.ZoneGraphData;
using Unity.Entities;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace ZoneGraphTests
{
    /* Bakes GameObjects with the real bakers and baking systems inside a preview scene, first completely and then, on
       request, incrementally as an open subscene does. The graph is built from the baked roads by the runtime system. The Entities baking entry points are internal, hence reflection. */
    internal sealed class BakeHarness : IDisposable
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Assembly Hybrid = typeof(Baker<>).Assembly;
        private static readonly Type Utility = Hybrid.GetType("Unity.Entities.BakingUtility", true);
        private static readonly Type TrackerType = Hybrid.GetType("Unity.Entities.IncrementalBakingChangeTracker", true);

        public readonly World World = new World("ZoneGraph bake test");
        public readonly Scene Scene = EditorSceneManager.NewPreviewScene();
        private readonly BlobAssetStore _blobs = new BlobAssetStore(128);
        private readonly object _settings;

        public BakeHarness(IEnumerable<GameObject> roots)
        {
            try
            {
                foreach (var root in roots) SceneManager.MoveGameObjectToScene(root, Scene);
                var flagsType = Utility.GetNestedType("BakingFlags", Any);
                var flags = Enum.Parse(flagsType, "AddEntityGUID, AssignName, SceneViewLiveConversion");
                var settingsType = Hybrid.GetType("Unity.Entities.BakingSettings", true);
                _settings = Activator.CreateInstance(settingsType, Any, null, new[] { flags, _blobs }, null);
                Bake(false, null);
            }
            catch
            {
                Dispose(); // the caller never gets an object to dispose
                throw;
            }
        }

        private readonly ZoneGraphTestSupport.FlatGraph _flat = new ZoneGraphTestSupport.FlatGraph();

        /* All regions in one. */
        public BlobAssetReference<ZoneGraphStorage> Graph
        {
            get
            {
                ZoneGraphBuildSystem.CompleteBuild(World);
                using var query = new EntityQueryBuilder(Unity.Collections.Allocator.Temp).WithAll<ZoneGraphDataSource>().WithOptions(EntityQueryOptions.IncludeSystems).Build(World.EntityManager);
                return _flat.Get(query.GetSingleton<ZoneGraphDataSource>().Graph);
            }
        }

        public T GetSingleton<T>() where T : unmanaged, IComponentData
        {
            using var query = World.EntityManager.CreateEntityQuery(typeof(T));
            return query.GetSingleton<T>();
        }

        public void BakeAfterComponentChange(Component changed)
        {
            using var tracker = (IDisposable)Activator.CreateInstance(TrackerType, true);
            TrackerType.GetMethod("MarkComponentChanged", Any).Invoke(tracker, new object[] { changed });
            Bake(true, tracker);
        }

        private void Bake(bool incremental, object tracker) =>
            Utility.GetMethod("BakeScene", Any).Invoke(null, new[] { World, (object)Scene, _settings, incremental, tracker });

        public void Dispose()
        {
            _flat.Dispose();
            World.Dispose();
            _blobs.Dispose();
            EditorSceneManager.ClosePreviewScene(Scene);
        }
    }
}
