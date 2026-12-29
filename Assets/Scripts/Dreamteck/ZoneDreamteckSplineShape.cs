using System.Collections.Generic;
using Data;
using Dreamteck.Splines;
using DreamTeckExtensions;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime
{
    /* Zone shape driven by a Dreamteck SplineComputer (one road). The lane profile comes from DreamTeckSplineLaneProfileProvider (lanes
       defined per SplineMesh channel). */
    public class ZoneDreamteckSplineShape : ZoneShape
    {
        /* Lanes are placed above the road mesh. */
        private const float HeightAboveSpline = 0.2f;

        [SerializeField] private DreamTeckSplineLaneProfileProvider _laneProfileProvider;
        [SerializeField] private SplineComputer _splineComputer;
        [SerializeField] private GameObject _segmentPrefab;

        public override ZoneShapeType ShapeType => ZoneShapeType.Spline;

        public override Component GetBakerDependency() => _splineComputer;

        public override IZoneLaneProfile GetZoneLaneProfile() => _laneProfileProvider;

        /* Dreamteck has several kinds of curves, so the road follows its samples: every sample that shapes the curve becomes a sharp
           control point. The road ends get a handle, which gives them the exact direction. */
        public override List<ZoneShapePath> GetPaths()
        {
            var path = new ZoneShapePath();
            var paths = new List<ZoneShapePath> { path };
            if (_splineComputer == null || _splineComputer.sampleCount < 2) return paths;
            path.IsClosed = _splineComputer.isClosed;

            // The indexer returns world space samples. A closed spline repeats its first sample at the end.
            var samples = new NativeArray<ZoneShapePoint>(_splineComputer.sampleCount, Allocator.Temp);
            for (int i = 0; i < samples.Length; i++)
            {
                SplineSample sample = _splineComputer[i];
                samples[i] = new ZoneShapePoint { Position = (float3)sample.position + new float3(0f, HeightAboveSpline, 0f), Tangent = sample.forward, Up = sample.up };
            }

            var kept = new NativeList<int>(Allocator.Temp);
            float halfWidth = _laneProfileProvider != null ? _laneProfileProvider.GetLanesTotalWidth() * 0.5f : 0f;
            ZoneShapeUtilities.SimplifyPath(samples, ZoneGraphBuildSettings.Default.TessellationTolerance, kept, halfWidth);
            int count = path.IsClosed ? kept.Length - 1 : kept.Length;
            for (int i = 0; i < count; i++)
            {
                var sample = samples[kept[i]];
                path.Points.Add(new ZoneRoadPoint { Position = sample.Position, Up = sample.Up });
            }
            if (!path.IsClosed && count >= 2)
            {
                var first = path.Points[0];
                var last = path.Points[count - 1];
                first.HandleOut = (float3)samples[0].Tangent * math.distance(first.Position, path.Points[1].Position) / 3f;
                last.HandleIn = -(float3)samples[samples.Length - 1].Tangent * math.distance(last.Position, path.Points[count - 2].Position) / 3f;
                path.Points[0] = first;
                path.Points[count - 1] = last;
            }
            return paths;
        }
    }
}
