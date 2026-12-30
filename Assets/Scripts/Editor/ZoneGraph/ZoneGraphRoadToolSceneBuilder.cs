using System.IO;
using Data;
using PlayerTools;
using Runtime.ZoneGraphAuthoring;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using Unity.Scenes;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Splines;
using UnityEngine.UIElements;

namespace ZoneGraphEditor
{
    /* Creates the scene for the player's road tool: roads placed by a designer, some cars, and the tool with its interface. Running it again replaces the
       scenes, but not the lane profiles, materials and panel settings, so that tuned values stay. */
    public static class ZoneGraphRoadToolSceneBuilder
    {
        public const string Folder = "Assets/Scenes/ZoneGraphRoadTool";
        public const string MainScene = Folder + "/ZoneGraphRoadTool.unity";
        public const string ContentScene = Folder + "/ZoneGraphRoadTool_Content.unity";
        private const string CarPrefab = ZoneGraphCrossingSceneBuilder.Folder + "/Car.prefab";
        private const uint Car = 1;

        [MenuItem("Tools/ZoneGraph/Rebuild Road Tool Scene")]
        private static void RebuildFromMenu()
        {
            if (EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo()) Debug.Log(Rebuild());
        }

        public static string Rebuild()
        {
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                if (SceneManager.GetSceneAt(i).isDirty) return "Stopped: an open scene has unsaved changes.";
            }
            if (!File.Exists(CarPrefab)) return $"Stopped: {CarPrefab} is missing. Rebuild the crossing scene first.";

            Directory.CreateDirectory(Folder);
            AssetDatabase.Refresh();
            var content = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            // assets are unloaded with the scene before, so they are fetched again in each one
            ZoneLaneProfile street = GetStreet(), avenue = GetAvenue();
            new GameObject("ZoneGraphData", typeof(ZoneGraphDataAuthoring));
            AddRoad("Avenue west to east", avenue, false, new float3(-90, 0, 0), new float3(90, 0, 0));
            AddRoad("Street with a loose end", street, false, new float3(-60, 0, 60), new float3(-10, 0, 60));
            AddRoad("Ring", street, true, new float3(30, 0, 30), new float3(70, 0, 30), new float3(70, 0, 70), new float3(30, 0, 70));
            AddRoad("Hairpin", street, false, new float3(-70, 0, -30), new float3(-20, 0, -30), new float3(-20, 0, -40), new float3(-70, 0, -40));
            var car = AssetDatabase.LoadAssetAtPath<GameObject>(CarPrefab);
            var cars = new GameObject("Cars").transform;
            for (int i = 0; i < 8; i++) Place(car, cars, new float3(-80 + i * 20, 0, i % 2 == 0 ? -1.5f : 1.5f), i % 2 == 0);
            Place(car, cars, new float3(50, 0, 30), true);
            Place(car, cars, new float3(-50, 0, 58.5f), true);
            EditorSceneManager.SaveScene(content, ContentScene);

            var main = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            var ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.localScale = new Vector3(30f, 1f, 30f);
            ground.transform.position = new Vector3(0, -0.05f, 0);
            ground.GetComponent<MeshRenderer>().sharedMaterial = GetMaterial("Ground", new Color(0.36f, 0.45f, 0.33f));
            Object.FindAnyObjectByType<Camera>().transform.SetPositionAndRotation(new Vector3(-10, 105, -80), Quaternion.Euler(53, 0, 0));

            var lines = GetMaterial("Road lines", new Color(0.85f, 0.85f, 0.82f));
            var view = new GameObject("Roads").AddComponent<ZoneGraphView>();
            SetReferences(view, ("_surface", GetMaterial("Road surface", new Color(0.2f, 0.21f, 0.23f))), ("_lines", lines));

            var tool = new GameObject("Road tool");
            var panel = tool.AddComponent<PanelRenderer>();
            panel.panelSettings = GetPanelSettings();
            panel.visualTreeAsset = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>("Assets/UI/RoadTool/RoadTool.uxml");
            var controller = tool.AddComponent<RoadToolController>();
            SetReferences(controller, ("_possible", GetMaterial("Road preview", new Color(0.15f, 0.5f, 0.85f))), ("_previewLines", lines),
                ("_removal", GetMaterial("Road removal", new Color(0.8f, 0.25f, 0.18f))));
            var properties = new SerializedObject(controller);
            var profiles = properties.FindProperty("_profiles");
            profiles.arraySize = 2;
            profiles.GetArrayElementAtIndex(0).objectReferenceValue = GetStreet();
            profiles.GetArrayElementAtIndex(1).objectReferenceValue = GetAvenue();
            properties.ApplyModifiedPropertiesWithoutUndo();

            var subScene = new GameObject("ZoneGraphRoadTool_Content").AddComponent<SubScene>();
            subScene.SceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(ContentScene);
            EditorSceneManager.SaveScene(main, MainScene);
            AssetDatabase.SaveAssets();
            return $"Built {MainScene}.";
        }

        private static ZoneLaneProfile GetStreet() => GetLanes("Street", ZoneLaneDirection.Forward, ZoneLaneDirection.Backward);
        private static ZoneLaneProfile GetAvenue() => GetLanes("Avenue", ZoneLaneDirection.Forward, ZoneLaneDirection.Forward, ZoneLaneDirection.Backward, ZoneLaneDirection.Backward);

        private static ZoneLaneProfile GetLanes(string name, params ZoneLaneDirection[] directions)
        {
            var path = $"{Folder}/{name}.asset";
            var profile = AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>(path);
            if (profile != null) return profile;
            profile = ScriptableObject.CreateInstance<ZoneLaneProfile>();
            profile._name = name;
            profile._lanes = System.Array.ConvertAll(directions, direction => new ZoneLaneDesc { _width = 3f, _direction = direction, _tags = new ZoneGraphTagMask(Car) });
            AssetDatabase.CreateAsset(profile, path);
            return profile;
        }

        private static Material GetMaterial(string name, Color color)
        {
            var path = $"{Folder}/{name}.mat";
            var material = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (material != null) return material;
            material = new Material(Shader.Find("Universal Render Pipeline/Unlit")) { color = color };
            AssetDatabase.CreateAsset(material, path);
            return material;
        }

        private static PanelSettings GetPanelSettings()
        {
            const string path = Folder + "/Road tool panel.asset";
            var settings = AssetDatabase.LoadAssetAtPath<PanelSettings>(path);
            if (settings != null) return settings;
            settings = ScriptableObject.CreateInstance<PanelSettings>();
            settings.themeStyleSheet = AssetDatabase.LoadAssetAtPath<ThemeStyleSheet>("Assets/UI/UnityDefaultRuntimeTheme.tss");
            settings.scaleMode = PanelScaleMode.ScaleWithScreenSize;
            settings.referenceResolution = new Vector2Int(1920, 1080);
            settings.match = 1f;
            AssetDatabase.CreateAsset(settings, path);
            return settings;
        }

        private static void SetReferences(Object target, params (string property, Object value)[] references)
        {
            var properties = new SerializedObject(target);
            foreach (var (property, value) in references) properties.FindProperty(property).objectReferenceValue = value;
            properties.ApplyModifiedPropertiesWithoutUndo();
        }

        private static void AddRoad(string name, ZoneLaneProfile lanes, bool isClosed, params float3[] corners)
        {
            var spline = new Spline();
            foreach (var corner in corners) spline.Add(new BezierKnot(corner), TangentMode.AutoSmooth);
            spline.Closed = isClosed;
            ZoneGraphRoadSet.CreateRoad(name, lanes, false, spline);
        }

        private static void Place(GameObject prefab, Transform parent, float3 position, bool isEastbound)
        {
            var agent = (GameObject)PrefabUtility.InstantiatePrefab(prefab, parent);
            agent.name = $"{prefab.name} {parent.childCount:00}";
            agent.transform.SetPositionAndRotation(position, Quaternion.LookRotation(isEastbound ? Vector3.right : Vector3.left));
        }
    }
}
