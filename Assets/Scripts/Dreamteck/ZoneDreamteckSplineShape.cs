using System;
using System.Collections.Generic;
using Data;
using Dreamteck.Splines;
using DreamTeckExtensions;
using Unity.Mathematics;
using UnityEngine;
using Runtime.ZoneGraphData;
using Object = UnityEngine.Object;

namespace Runtime
{
    /* Zone shape driven by a Dreamteck SplineComputer (single sub shape). Lane profile comes from
       DreamTeckSplineLaneProfileProvider (lanes defined per SplineMesh channel). Bounds come from the baked SplineMesh. */
    public class ZoneDreamteckSplineShape : ZoneShape
    {
        [SerializeField] private DreamTeckSplineLaneProfileProvider _laneProfileProvider;
        [SerializeField] private SplineComputer _splineComputer;
        [SerializeField] private GameObject _segmentPrefab;
        //todo make channels configurable, make a middle interface that introduces the lane profile
        //and with that it automatically sets channels, offsets etc.
        //override mesh offset
        //add interface ILaneProfile, the shape will provide the profile, width, spacing etc. the problem is direction
        //todo make a partial class that will provide zone graph setting
        //consider adding additional data from spline mesh, within one channel there can be multiple lanes
        //how many lanes a single channel has etc.
        
        //todo optionally update shape other relative data, have OnShapeUpdated, for example profile width etc.

        public override ZoneShapeType ShapeType => ZoneShapeType.Spline;

        public override Component GetBakerDependency()//todo should be profile provider instead?
        {
            return _splineComputer;//todo or lane profile
        }

        protected override void SubscribeOnShapeChanged()
        {
            _splineComputer.onRebuild += OnShapeChanged;
        }

        protected override void UnsubscribeOnShapeChanged()
        {
            _splineComputer.onRebuild -= OnShapeChanged;
        }

        public override bool IsSubShapeClosed(int index) => _splineComputer.isClosed;

        public override List<ZoneShapePoint>[] GetShapesAsPoints()
        {
            return new List<ZoneShapePoint>[1] { GetShapeAsPoints() };
        }
        
        /* Samples are taken through the SplineComputer indexer, which returns world space samples (Dreamteck transforms
           them only when the computer is in Local space). Previously rawSamples (untransformed) were used: the position was
           transformed manually but forward/up/right were not (wrong lanes on rotated objects), positions got transformed
           twice in World space mode, and sampleCount (optimized collection) was used to index rawSamples (different length). */
        public List<ZoneShapePoint> GetShapeAsPoints()
        {
            var sampleCount = _splineComputer.sampleCount;
            List<ZoneShapePoint> curves = new List<ZoneShapePoint>(sampleCount);

            // closed splines repeat the first sample at the end, which is what the graph builder expects
            for (var index = 0; index < sampleCount; index++)
            {
                SplineSample splineSample = _splineComputer[index];
                curves.Add(new ZoneShapePoint()
                {
                    // lifted 0.2 m so lanes are drawn/placed above the road mesh surface
                    Position = (float3)splineSample.position + new float3(0f, 0.2f, 0f),
                    Tangent = splineSample.forward,
                    Up = splineSample.up,
                    Right = splineSample.right
                });
            }

            return curves;
        }

        public override List<MinMaxAABB> GetShapesBounds()
        {
            return new List<MinMaxAABB>(){GetShapeBounds()};
        }

        public override IZoneLaneProfile GetZoneLaneProfile()//maybe dream teck component
        {
            return _laneProfileProvider;
        }

        public MinMaxAABB GetShapeBounds()
        {
            var splineMesh = _splineComputer.GetComponent<SplineMesh>();
            if (splineMesh == null)
            {
                return default;
            }

#if UNITY_EDITOR // Dreamteck can bake meshes only in the editor
            if (splineMesh.baked == false)
            {
                splineMesh.Bake(true, true);
            }
#endif

            var bounds = splineMesh.GetComponent<MeshFilter>().sharedMesh.bounds;
            
            return new MinMaxAABB()
            {
                Max = bounds.center + bounds.extents,
                Min = bounds.center - bounds.extents
            };
        }
    }
}