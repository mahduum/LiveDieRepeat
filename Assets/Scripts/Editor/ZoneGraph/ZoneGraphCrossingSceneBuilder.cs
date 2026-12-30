using System.IO;
using Authoring;
using Data;
using Runtime;
using Runtime.ZoneGraphAuthoring;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using Unity.Scenes;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Splines;

namespace ZoneGraphEditor
{
    /* Creates the crossing test scene: a street with pavements on both sides, a crossing with lights for people and cars, some lamp posts, and people who avoid
       each other. Running it again replaces the generated scenes and prefabs, but not the lane and agent profiles, so that tuned values stay. */
    public static class ZoneGraphCrossingSceneBuilder
    {
        public const string Folder = "Assets/Scenes/ZoneGraphCrossing";
        public const string MainScene = Folder + "/ZoneGraphCrossing.unity";
        public const string ContentScene = Folder + "/ZoneGraphCrossing_Content.unity";
        public const int PedestrianCount = 60;

        private const uint Car = 1, Pedestrian = 2, Crossing = 4;
        private const float Half = 60f, Pavement = 5.5f;

        [MenuItem("Tools/ZoneGraph/Rebuild Crossing Scene")]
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
            var content = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            var pavement = GetLanes("Pavement", 2f, Pedestrian);
            var street = GetLanes("Street", 3f, Car);
            var people = GetAgentProfile("Pedestrian", settings =>
            {
                settings.FindProperty("_walksBesideCentre").boolValue = true;
                settings.FindProperty("_steers").boolValue = true;
                settings.FindProperty("_crossingTags.Mask").uintValue = Crossing;
                settings.FindProperty("_slotSize").floatValue = 0.7f;
            });

            new GameObject("ZoneGraphData", typeof(ZoneGraphDataAuthoring));
            foreach (float side in new[] { -1f, 1f })
            {
                string name = side < 0 ? "south" : "north";
                float z = side * Pavement;
                AddRoad($"Pavement {name} west", pavement, new float3(-Half, 0, z), new float3(-3, 0, z));
                AddRoad($"Pavement {name} east", pavement, new float3(3, 0, z), new float3(Half, 0, z));
                AddJunction($"Corner {name}", pavement, new float3(0, 0, z), new float3(-3, 0, z), new float3(3, 0, z), new float3(0, 0, side * 3.5f));
                AddPost(new float3(-20, 0, z + 0.9f));
                AddPost(new float3(18, 0, z - 0.6f));
            }
            // People have 8 s of green in 22 s. Cars wait 5 s longer, until the last one is across.
            AddRoad("Crossing", pavement, new float3(0, 0, -3.5f), new float3(0, 0, 3.5f), Crossing, new ZoneLaneTimer { OpenSeconds = 8f, StoppedSeconds = 14f });
            AddRoad("Street west", street, new float3(-Half, 0, 0), new float3(-3, 0, 0));
            AddRoad("Street middle", street, new float3(-3, 0, 0), new float3(3, 0, 0), 0, new ZoneLaneTimer { OpenSeconds = 7f, StoppedSeconds = 15f, Offset = -13f });
            AddRoad("Street east", street, new float3(3, 0, 0), new float3(Half, 0, 0));

            var person = SaveAgent("Person", PrimitiveType.Capsule, new Vector3(0, 0.9f, 0), new Vector3(0.6f, 0.9f, 0.6f), 1.4f, 0.3f, Pedestrian, people);
            var car = SaveAgent("Car", PrimitiveType.Cube, new Vector3(0, 0.7f, 0), new Vector3(1.8f, 1.4f, 4f), 8f, 1f, Car, null);
            var agents = new GameObject("Agents").transform;
            for (int i = 0; i < PedestrianCount; i++)
            {
                float x = -Half + 1.5f + i / 2 * (2f * Half - 3f) / (PedestrianCount / 2 - 1);
                bool isEastbound = i / 2 % 2 == 0;
                Place(person, agents, new float3(math.abs(x) < 4f ? 5f : x, 0, (i % 2 == 0 ? -Pavement : Pavement) + (isEastbound ? -1f : 1f)), isEastbound);
            }
            Place(car, agents, new float3(-40, 0, -1.5f), true);
            Place(car, agents, new float3(40, 0, 1.5f), false);
            EditorSceneManager.SaveScene(content, ContentScene);

            var main = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.localScale = new Vector3(2f * Half / 10f + 1f, 1f, 3f);
            ground.transform.position = new Vector3(0, -0.02f, 0);
            Object.FindAnyObjectByType<Camera>().transform.SetPositionAndRotation(new Vector3(0, 16, -20), Quaternion.Euler(40, 0, 0));
            var subScene = new GameObject("ZoneGraphCrossing_Content").AddComponent<SubScene>();
            subScene.SceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(ContentScene);
            EditorSceneManager.SaveScene(main, MainScene);
            return $"Built {MainScene}: {PedestrianCount} people, 2 cars.";
        }

        private static ZoneLaneProfile GetLanes(string name, float width, uint tags)
        {
            var path = $"{Folder}/{name}.asset";
            var profile = AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>(path);
            if (profile != null) return profile;
            profile = ScriptableObject.CreateInstance<ZoneLaneProfile>();
            profile._name = name;
            profile._lanes = new[]
            {
                new ZoneLaneDesc { _width = width, _direction = ZoneLaneDirection.Forward, _tags = new ZoneGraphTagMask(tags) },
                new ZoneLaneDesc { _width = width, _direction = ZoneLaneDirection.Backward, _tags = new ZoneGraphTagMask(tags) },
            };
            AssetDatabase.CreateAsset(profile, path);
            return profile;
        }

        private static ZoneAgentProfile GetAgentProfile(string name, System.Action<SerializedObject> setUp)
        {
            var path = $"{Folder}/{name}.asset";
            var profile = AssetDatabase.LoadAssetAtPath<ZoneAgentProfile>(path);
            if (profile != null) return profile;
            profile = ScriptableObject.CreateInstance<ZoneAgentProfile>();
            Edit(profile, setUp);
            AssetDatabase.CreateAsset(profile, path);
            return profile;
        }

        private static void Edit(Object target, System.Action<SerializedObject> change)
        {
            var properties = new SerializedObject(target);
            change(properties);
            properties.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void AddRoad(string name, ZoneLaneProfile lanes, float3 from, float3 to, uint tags = 0, ZoneLaneTimer? timer = null)
        {
            var spline = new Spline();
            float3 handle = new float3(0, 0, math.distance(from, to) / 3f);
            foreach (float3 position in new[] { from, to }) spline.Add(new BezierKnot(position, -handle, handle, quaternion.LookRotationSafe(to - from, math.up())), TangentMode.Mirrored);
            var road = ZoneGraphRoadSet.CreateRoad(name, lanes, false, spline);
            Edit(road.GetComponent<ZoneShape>(), shape =>
            {
                shape.FindProperty("_roadTags.Mask").uintValue = tags;
                if (timer == null) return;
                var timers = shape.FindProperty("_laneTimers");
                timers.arraySize = 1;
                var first = timers.GetArrayElementAtIndex(0);
                first.FindPropertyRelative(nameof(ZoneLaneTimer.OpenSeconds)).floatValue = timer.Value.OpenSeconds;
                first.FindPropertyRelative(nameof(ZoneLaneTimer.StoppedSeconds)).floatValue = timer.Value.StoppedSeconds;
                first.FindPropertyRelative(nameof(ZoneLaneTimer.Offset)).floatValue = timer.Value.Offset;
            });
        }

        private static void AddJunction(string name, ZoneLaneProfile lanes, float3 centre, params float3[] places)
        {
            var junction = new GameObject(name);
            junction.transform.position = centre;
            var shape = junction.AddComponent<ZoneJunctionShape>();
            Edit(shape, properties =>
            {
                var entries = properties.FindProperty("_entries");
                entries.arraySize = places.Length;
                for (int i = 0; i < places.Length; i++)
                {
                    var place = new GameObject($"Entry {i}").transform;
                    place.SetParent(junction.transform);
                    place.SetPositionAndRotation(places[i], Quaternion.LookRotation(centre - places[i]));
                    var entry = entries.GetArrayElementAtIndex(i);
                    entry.FindPropertyRelative("_place").objectReferenceValue = place;
                    entry.FindPropertyRelative("_profile").objectReferenceValue = lanes;
                    entry.FindPropertyRelative("_id").uintValue = (uint)i;
                }
                properties.FindProperty("_nextId").intValue = places.Length;
            });
            Edit(junction.AddComponent<ZoneShapeAuthoringComponent>(), properties => properties.FindProperty("_zoneShape").objectReferenceValue = shape);
        }

        private static void AddPost(float3 position)
        {
            var post = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            post.name = "Lamp post";
            Object.DestroyImmediate(post.GetComponent<Collider>());
            post.transform.position = position + new float3(0, 1.5f, 0);
            post.transform.localScale = new Vector3(0.3f, 1.5f, 0.3f);
            // the obstacle is at the height of the lane
            var foot = new GameObject("Obstacle").transform;
            foot.SetParent(post.transform);
            foot.position = position;
            Edit(foot.gameObject.AddComponent<ZoneObstacleAuthoring>(), properties => properties.FindProperty("_radius").floatValue = 0.15f);
        }

        private static GameObject SaveAgent(string name, PrimitiveType type, Vector3 centre, Vector3 size, float speed, float radius, uint tags, ZoneAgentProfile profile)
        {
            var agent = new GameObject(name);
            Edit(agent.AddComponent<ZoneGraphAgentAuthoring>(), properties =>
            {
                properties.FindProperty("_speed").floatValue = speed;
                properties.FindProperty("_agentRadius").floatValue = radius;
                properties.FindProperty("_laneFilter.AnyTags.Mask").uintValue = tags;
                properties.FindProperty("_profile").objectReferenceValue = profile;
            });
            var body = GameObject.CreatePrimitive(type);
            Object.DestroyImmediate(body.GetComponent<Collider>());
            body.transform.SetParent(agent.transform, false);
            body.transform.localPosition = centre;
            body.transform.localScale = size;
            var prefab = PrefabUtility.SaveAsPrefabAsset(agent, $"{Folder}/{name}.prefab");
            Object.DestroyImmediate(agent);
            return prefab;
        }

        private static void Place(GameObject prefab, Transform parent, float3 position, bool isEastbound)
        {
            var agent = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent);
            agent.name = $"{prefab.name} {parent.childCount:00}";
            agent.transform.SetPositionAndRotation(position, Quaternion.LookRotation(isEastbound ? Vector3.right : Vector3.left));
        }
    }
}
