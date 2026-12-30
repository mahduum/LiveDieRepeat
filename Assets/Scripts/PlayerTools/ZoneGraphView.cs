using System.Collections.Generic;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace PlayerTools
{
    /* Draws the lanes of the running graph as roads. Only regions that changed get a new mesh. */
    public class ZoneGraphView : MonoBehaviour
    {
        [SerializeField] private Material _surface;
        [SerializeField] private Material _lines;
        [Tooltip("Above the lanes (m).")]
        [SerializeField] private float _height = 0.02f;

        private struct RegionMesh
        {
            public Mesh Mesh;
            public uint Generation;
        }

        private readonly Dictionary<int, RegionMesh> _meshes = new Dictionary<int, RegionMesh>();
        private readonly List<int> _gone = new List<int>();
        private World _world;
        private EntityQuery _source;
        private uint _version;

        public int RegionCount => _meshes.Count;

        private void OnDisable() => Clear();

        private void LateUpdate()
        {
            var world = World.DefaultGameObjectInjectionWorld;
            if (world == null || !world.IsCreated) return;
            if (world != _world)
            {
                Clear();
                _world = world;
                _source = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneGraphDataSource>().WithOptions(EntityQueryOptions.IncludeSystems).Build(world.EntityManager);
            }
            if (_source.IsEmptyIgnoreFilter) return;
            _source.CompleteDependency(); // a new graph is put in place by a job; in all other frames there is nothing to wait for
            var graph = _source.GetSingleton<ZoneGraphDataSource>().Graph;
            if (graph.IsCreated && graph.Version != _version) Refresh(graph);

            foreach (var region in _meshes.Values)
            {
                Draw(region.Mesh, 0, _surface);
                Draw(region.Mesh, 1, _lines);
            }
        }

        private static void Draw(Mesh mesh, int subMesh, Material material)
        {
            if (material != null) Graphics.RenderMesh(new RenderParams(material) { worldBounds = mesh.bounds }, mesh, subMesh, Matrix4x4.identity);
        }

        private void Refresh(in ZoneGraph graph)
        {
            _version = graph.Version;
            _gone.Clear();
            foreach (int index in _meshes.Keys)
            {
                if (index >= graph.Regions.Length || !graph.Regions[index].Storage.IsCreated) _gone.Add(index);
            }
            foreach (int index in _gone)
            {
                Destroy(_meshes[index].Mesh);
                _meshes.Remove(index);
            }
            for (int i = 0; i < graph.Regions.Length; i++)
            {
                var region = graph.Regions[i];
                if (!region.Storage.IsCreated) continue;
                bool isKnown = _meshes.TryGetValue(i, out var known);
                if (isKnown && known.Generation == region.Generation) continue;
                var mesh = isKnown ? known.Mesh : new Mesh { name = $"ZoneGraph region {i}", hideFlags = HideFlags.DontSave };
                ZoneGraphMesh.Fill(mesh, ref region.Storage.Value, null, _height);
                _meshes[i] = new RegionMesh { Mesh = mesh, Generation = region.Generation };
            }
        }

        private void Clear()
        {
            foreach (var region in _meshes.Values) Destroy(region.Mesh);
            _meshes.Clear();
            _version = 0;
            _world = null;
        }
    }
}
