using System;
using System.Collections.Generic;
using System.IO;
using Authoring;
using Data;
using Runtime;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using UnityEditor;
using UnityEngine;
using UnityEngine.Splines;

namespace ZoneGraphEditor
{
    /* Roads described in a JSON file, so that the Unity test scene and the Unreal reference export are made from the same
       data (Assets/Tests/ZoneGraph/Reference/roads.json). */
    [Serializable]
    public class ZoneGraphRoadSet
    {
        public const string DefaultPath = "Assets/Tests/ZoneGraph/Reference/roads.json";

        [Serializable] public class LaneEntry { public float width; public int direction; public uint tags; }
        [Serializable] public class ProfileEntry { public string name; public LaneEntry[] lanes; }
        [Serializable] public class Knot { public Vector3 position; public Vector3 tangent; }
        [Serializable] public class PathEntry { public Knot[] knots; }
        [Serializable] public class RoadEntry { public string name; public string profile; public bool closed; public bool polygon; public PathEntry[] paths; }

        public ProfileEntry[] profiles;
        public RoadEntry[] roads;

        public static ZoneGraphRoadSet Load(string path = DefaultPath) => JsonUtility.FromJson<ZoneGraphRoadSet>(File.ReadAllText(path));

        public Dictionary<string, ZoneLaneProfile> CreateProfiles()
        {
            var result = new Dictionary<string, ZoneLaneProfile>();
            foreach (var entry in profiles)
            {
                var profile = ScriptableObject.CreateInstance<ZoneLaneProfile>();
                profile.name = profile._name = entry.name;
                profile._lanes = Array.ConvertAll(entry.lanes, lane => new ZoneLaneDesc
                {
                    _width = lane.width, _direction = (ZoneLaneDirection)lane.direction, _tags = new ZoneGraphTagMask(lane.tags),
                });
                result.Add(entry.name, profile);
            }
            return result;
        }

        /* One GameObject per road plus the one that receives the graph. */
        public List<GameObject> CreateRoads(IReadOnlyDictionary<string, ZoneLaneProfile> profileAssets, float pointsSpacing = 0.1f)
        {
            var objects = new List<GameObject> { new GameObject("ZoneGraphData", typeof(ZoneGraphDataAuthoring)) };
            foreach (var road in roads)
            {
                var splines = Array.ConvertAll(road.paths, path =>
                {
                    var spline = new Spline { Closed = road.closed };
                    foreach (var knot in path.knots)
                    {
                        // Knots point along their tangent, like knots drawn in the editor and like Unreal's shape points. With
                        // unrotated knots the spline package rolls sloped roads sideways between the knots.
                        float3 handle = new float3(0, 0, math.length(knot.tangent));
                        spline.Add(new BezierKnot(knot.position, -handle, handle, quaternion.LookRotationSafe(knot.tangent, math.up())), TangentMode.Mirrored);
                    }
                    return spline;
                });
                objects.Add(CreateRoad(road.name, profileAssets[road.profile], road.polygon, pointsSpacing, splines));
            }
            return objects;
        }

        public static GameObject CreateRoad(string name, ZoneLaneProfile profile, bool polygon, float pointsSpacing, params Spline[] splines)
        {
            // inactive until the references are set: ZoneShape subscribes to spline changes in OnEnable
            var road = new GameObject(name);
            road.SetActive(false);
            var container = road.AddComponent<SplineContainer>();
            container.Splines = splines;
            var shape = polygon ? (ZoneShape)road.AddComponent<ZonePolygonShape>() : road.AddComponent<ZoneSplineShape>();
            var shapeProperties = new SerializedObject(shape);
            shapeProperties.FindProperty("_pointsSpacing").floatValue = pointsSpacing;
            shapeProperties.FindProperty("_zoneLaneProfile").objectReferenceValue = profile;
            shapeProperties.FindProperty("_splineContainer").objectReferenceValue = container;
            shapeProperties.ApplyModifiedPropertiesWithoutUndo();
            var authoring = new SerializedObject(road.AddComponent<ZoneShapeAuthoringComponent>());
            authoring.FindProperty("_zoneShape").objectReferenceValue = shape;
            authoring.ApplyModifiedPropertiesWithoutUndo();
            road.SetActive(true);
            return road;
        }
    }
}
