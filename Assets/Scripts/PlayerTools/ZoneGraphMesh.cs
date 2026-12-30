using System.Collections.Generic;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace PlayerTools
{
    /* Makes a mesh from lanes: submesh 0 is the surface, submesh 1 the lines between lanes and arrows in travel direction. Works on the graph itself, so all roads
       look the same, whoever made them. */
    public static class ZoneGraphMesh
    {
        private const float LineWidth = 0.12f, LineHeight = 0.02f, ArrowSpacing = 12f, ArrowSize = 0.9f;

        private static readonly List<Vector3> s_points = new List<Vector3>();
        private static readonly List<int> s_surface = new List<int>(), s_lines = new List<int>();

        /* `ids`: only these roads, null = all. */
        public static void Fill(Mesh mesh, ref ZoneGraphStorage graph, HashSet<ulong> ids, float height)
        {
            s_points.Clear();
            s_surface.Clear();
            s_lines.Clear();
            for (int i = 0; i < graph.Lanes.Length; i++)
            {
                if (ids != null && !ids.Contains(graph.LaneKeys[i].Road)) continue;
                var lane = graph.Lanes[i];
                float half = lane.Width * 0.5f;
                AddStrip(ref graph, lane, -half, half, height, s_surface);
                bool isJunction = graph.Zones[lane.ZoneIndex].IsJunction || graph.Zones[lane.ZoneIndex].IsHandDrawn;
                if (!isJunction)
                {
                    AddStrip(ref graph, lane, -half - LineWidth * 0.5f, -half + LineWidth * 0.5f, height + LineHeight, s_lines);
                    AddStrip(ref graph, lane, half - LineWidth * 0.5f, half + LineWidth * 0.5f, height + LineHeight, s_lines);
                    AddArrows(ref graph, lane, height + LineHeight);
                }
            }
            mesh.Clear();
            mesh.indexFormat = s_points.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
            mesh.SetVertices(s_points);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(s_surface, 0);
            mesh.SetTriangles(s_lines, 1);
        }

        private static void AddStrip(ref ZoneGraphStorage graph, in ZoneLaneData lane, float from, float to, float height, List<int> triangles)
        {
            for (int i = lane.PointsBegin; i < lane.PointsEnd; i++)
            {
                float3 up = graph.LaneUpVectors[i], right = math.normalizesafe(math.cross(up, graph.LaneTangentVectors[i])), centre = graph.LanePoints[i] + up * height;
                int index = s_points.Count;
                s_points.Add(centre + right * from);
                s_points.Add(centre + right * to);
                if (i == lane.PointsBegin) continue;
                triangles.Add(index - 2); triangles.Add(index); triangles.Add(index - 1);
                triangles.Add(index - 1); triangles.Add(index); triangles.Add(index + 1);
            }
        }

        private static void AddArrows(ref ZoneGraphStorage graph, in ZoneLaneData lane, float height)
        {
            float next = ArrowSpacing * 0.5f;
            for (int i = lane.PointsBegin; i < lane.PointsEnd - 1; i++)
            {
                float begin = graph.LanePointProgressions[i], end = graph.LanePointProgressions[i + 1];
                for (; next < end; next += ArrowSpacing)
                {
                    float3 up = graph.LaneUpVectors[i], forward = math.normalizesafe(graph.LanePoints[i + 1] - graph.LanePoints[i]), right = math.normalizesafe(math.cross(up, forward));
                    float3 centre = math.lerp(graph.LanePoints[i], graph.LanePoints[i + 1], (next - begin) / (end - begin)) + up * height;
                    float size = math.min(ArrowSize, lane.Width * 0.3f);
                    int index = s_points.Count;
                    s_points.Add(centre - right * size * 0.5f - forward * size);
                    s_points.Add(centre + forward * size);
                    s_points.Add(centre + right * size * 0.5f - forward * size);
                    s_lines.Add(index); s_lines.Add(index + 1); s_lines.Add(index + 2);
                }
            }
        }
    }
}
