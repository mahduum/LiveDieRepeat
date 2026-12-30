using System.Collections.Generic;
using System.IO;
using Data;
using Runtime.ZoneGraphAuthoring;
using Unity.Mathematics;
using Unity.Scenes;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Splines;

namespace ZoneGraphEditor
{
    /* Creates the zone graph test scene from roads.json: a main scene with camera and light, and a subscene with the roads
       and 100 agents. Running it again replaces the generated scenes, profiles and agent prefab. */
    public static class ZoneGraphTestSceneBuilder
    {
        public const string Folder = "Assets/Scenes/ZoneGraphTest";
        public const string MainScene = Folder + "/ZoneGraphTest.unity";
        public const string ContentScene = Folder + "/ZoneGraphTest_Content.unity";
        public const int AgentCount = 100;

        [MenuItem("Tools/ZoneGraph/Rebuild Test Scene")]
        private static void RebuildFromMenu()
        {
            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) Rebuild();
        }

        public static string Rebuild()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                if (SceneManager.GetSceneAt(i).isDirty) return "Stopped: an open scene has unsaved changes.";
            }

            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
            var set = ZoneGraphRoadSet.Load();

            // Open the scene first: opening it unloads assets that nothing references yet, which would leave the roads
            // without their lane profiles.
            var content = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var profiles = SaveProfiles(set);
            var agentPrefab = SaveAgentPrefab();
            var roads = set.CreateRoads(profiles);
            PlaceAgents(agentPrefab, roads);
            EditorSceneManager.SaveScene(content, ContentScene);

            var main = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var camera = Object.FindAnyObjectByType<Camera>();
            camera.transform.SetPositionAndRotation(new Vector3(50, 190, 50), Quaternion.Euler(90, 0, 0));
            camera.farClipPlane = 1000;
            var subScene = new GameObject("ZoneGraphTest_Content").AddComponent<SubScene>();
            subScene.SceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(ContentScene);
            EditorSceneManager.SaveScene(main, MainScene);
            return $"Built {MainScene}: {set.roads.Length} roads, {AgentCount} agents.";
        }

        private static Dictionary<string, ZoneLaneProfile> SaveProfiles(ZoneGraphRoadSet set)
        {
            var saved = new Dictionary<string, ZoneLaneProfile>();
            foreach (var (name, profile) in set.CreateProfiles())
            {
                var path = $"{Folder}/{name}.asset";
                var existing = AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>(path);
                if (existing == null)
                {
                    AssetDatabase.CreateAsset(profile, path);
                    existing = profile;
                }
                else
                {
                    existing._name = profile._name;
                    existing._lanes = profile._lanes;
                    EditorUtility.SetDirty(existing);
                    Object.DestroyImmediate(profile);
                }
                AssetDatabase.SaveAssetIfDirty(existing);
                saved.Add(name, existing);
            }
            return saved;
        }

        private static GameObject SaveAgentPrefab()
        {
            var agent = new GameObject("ZoneGraphAgent", typeof(ZoneGraphAgentAuthoring));
            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            Object.DestroyImmediate(body.GetComponent<Collider>());
            body.transform.SetParent(agent.transform, false);
            body.transform.localPosition = Vector3.up;
            var prefab = PrefabUtility.SaveAsPrefabAsset(agent, $"{Folder}/ZoneGraphAgent.prefab");
            Object.DestroyImmediate(agent);
            return prefab;
        }

        /* Spreads the agents evenly over all splines, by spline and then by distance. */
        private static void PlaceAgents(GameObject prefab, List<GameObject> roads)
        {
            var splines = new List<(SplineContainer container, int index)>();
            foreach (var road in roads)
            {
                if (!road.TryGetComponent(out SplineContainer container)) continue;
                for (int i = 0; i < container.Splines.Count; i++) splines.Add((container, i));
            }

            var parent = new GameObject("Agents").transform;
            for (int i = 0; i < AgentCount; i++)
            {
                var (container, index) = splines[i % splines.Count];
                int row = i / splines.Count, rows = (AgentCount + splines.Count - 1) / splines.Count;
                container.Splines[index].Evaluate((row + 0.5f) / rows, out float3 position, out float3 tangent, out _);
                var agent = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent);
                agent.name = $"Agent {i:000}";
                agent.transform.SetPositionAndRotation(position, Quaternion.LookRotation(tangent, Vector3.up));
            }
        }
    }
}
