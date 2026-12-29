using System;
using System.Collections.Generic;
using System.Linq;
using Data;
using Unity.Mathematics;
#if UNITY_EDITOR
using UnityEditor.Splines; // editor-only namespace, an unguarded using breaks player builds
#endif
using UnityEngine;
using UnityEngine.Splines;
using Runtime.ZoneGraphData;

namespace Runtime
{
    /* Zone shape driven by Unity Splines: every spline of the container becomes one sub shape (zone), sampled every
       _pointsSpacing meters into world space ZoneShapePoints. Right = up x tangent (Unity left-handed, points to the right). */
    [ExecuteAlways]
    public class ZoneSplineShape : ZoneShape
    {
        [SerializeField] private ZoneLaneProfile _zoneLaneProfile;//inject with zenject
        [SerializeField] private SplineContainer _splineContainer;

        public override ZoneShapeType ShapeType => ZoneShapeType.Spline;

        public override Component GetBakerDependency()
        {
            return _splineContainer;
        }

        protected override void SubscribeOnShapeChanged()
        {
#if UNITY_EDITOR
            EditorSplineUtility.AfterSplineWasModified += OnShapeChanged;
            Debug.Log("Subscribed to on entity changed editor.");
#else
            Debug.Log("Subscribed to on entity changed PLAY.");
            Spline.Changed += OnShapeChanged; // was OnSplineChanged, which does not exist (player builds did not compile)
#endif
        }

        protected override void UnsubscribeOnShapeChanged()
        {
#if UNITY_EDITOR
            EditorSplineUtility.AfterSplineWasModified -= OnShapeChanged;
            Debug.Log("Unsubscribed to on entity changed editor.");

#else
            Debug.Log("Unsubscribed to on entity changed PLAY.");
            Spline.Changed -= OnShapeChanged;
#endif
        }

        private void OnShapeChanged(Spline spline, int knot, SplineModification modification)
        {
            //will have entity it belongs to 
            //spline.data
            OnShapeChanged();
        }
        
        private void OnShapeChanged(Spline spline)
        {
            Debug.Log($"Spline changed! Id: {spline.GetHashCode()}");//use int data to find entity
            OnShapeChanged();
        }

        //what I need from spline: to be able to set data
        public override List<ZoneShapePoint>[] GetShapesAsPoints()//return Ireadonly
        {
            //get spline lenght, divide by spacing, the number is how many approx divisions we need to have, divide 1 by it
            //for each spline
            return _splineContainer != null
                ? SampleSplines(_splineContainer, _pointsSpacing)//cache the containers
                : new List<ZoneShapePoint>[0];
        }

        public override bool IsSubShapeClosed(int index) => _splineContainer.Splines[index].Closed;

        /* Samples every spline of the container into world space points at most `spacing` meters apart (container space).
           Every knot is a sample, otherwise sharp corners would be cut off. Closed splines end with a copy of their first
           point. Splines without a curve (fewer than two knots) give no points. */
        public static List<ZoneShapePoint>[] SampleSplines(SplineContainer splineContainer, float spacing)
        {
            var curves = new List<ZoneShapePoint>[splineContainer.Splines.Count];
            float4x4 localToWorld = splineContainer.transform.localToWorldMatrix;

            for (var index = 0; index < splineContainer.Splines.Count; index++)
            {
                var spline = splineContainer.Splines[index];
                var splinePoints = curves[index] = new List<ZoneShapePoint>();
                if (spline.Count < 2) continue;

                int curveCount = spline.GetCurveCount();
                for (int curveIndex = 0; curveIndex < curveCount; curveIndex++)
                {
                    var curve = spline.GetCurve(curveIndex);
                    float length = spline.GetCurveLength(curveIndex);
                    int segmentCount = math.max(1, (int)math.ceil(length / math.max(spacing, 1e-3f)));
                    // the first point of every later curve is the last one of the curve before
                    for (int i = curveIndex == 0 ? 0 : 1; i <= segmentCount; i++)
                    {
                        float t = i == 0 ? 0f : i == segmentCount ? 1f : spline.GetCurveInterpolation(curveIndex, length * i / segmentCount);
                        splinePoints.Add(new ZoneShapePoint
                        {
                            Position = math.transform(localToWorld, CurveUtility.EvaluatePosition(curve, t)),
                            Tangent = math.rotate(localToWorld, CurveUtility.EvaluateTangent(curve, t)),
                            Up = math.rotate(localToWorld, spline.GetCurveUpVector(curveIndex, t)),
                        });
                    }
                }

                for (int i = 0; i < splinePoints.Count; i++)
                {
                    // knots without handles have no tangent: use the direction between the nearest other points
                    var point = splinePoints[i];
                    point.Tangent = ZoneShapeUtilities.SafeDirection(point.Tangent, DirectionBetweenNeighbours(splinePoints, i));
                    point.Up = ZoneShapeUtilities.SafeDirection(point.Up, math.up());
                    point.Right = ZoneShapeUtilities.SafeDirection(math.cross(point.Up, point.Tangent), float3.zero);
                    splinePoints[i] = point;
                }
            }

            return curves;
        }

        /* Skips points in the same place (several knots drawn on top of each other). Zero when all points are in one place. */
        private static float3 DirectionBetweenNeighbours(List<ZoneShapePoint> points, int index)
        {
            const float samePlaceSq = 1e-8f;
            float3 position = points[index].Position;
            int previous = index, next = index;
            while (previous > 0 && math.distancesq(points[previous].Position, position) < samePlaceSq) previous--;
            while (next < points.Count - 1 && math.distancesq(points[next].Position, position) < samePlaceSq) next++;
            return math.normalizesafe(points[next].Position - points[previous].Position);
        }

        public override List<MinMaxAABB> GetShapesBounds()
        {
            return _splineContainer != null ? GetSplinesWorldBounds(_splineContainer) : new List<MinMaxAABB>();
        }

        /* World space bounds per spline. Spline.GetBounds() is in the container's local space (it was used directly
           before), so the 8 corners are transformed and re-encapsulated. */
        public static List<MinMaxAABB> GetSplinesWorldBounds(SplineContainer splineContainer)
        {
            float4x4 localToWorld = splineContainer.transform.localToWorldMatrix;
            return splineContainer.Splines.Select(s =>
            {
                var localBounds = s.GetBounds();
                var worldBounds = MinMaxAABB.Empty;
                for (int corner = 0; corner < 8; corner++)
                {
                    var localCorner = new float3(
                        (corner & 1) == 0 ? localBounds.min.x : localBounds.max.x,
                        (corner & 2) == 0 ? localBounds.min.y : localBounds.max.y,
                        (corner & 4) == 0 ? localBounds.min.z : localBounds.max.z);
                    worldBounds.Encapsulate(math.transform(localToWorld, localCorner));
                }
                return worldBounds;
            }).ToList();
        }

        public override IZoneLaneProfile GetZoneLaneProfile()
        {
            return _zoneLaneProfile;
        }
    }
}