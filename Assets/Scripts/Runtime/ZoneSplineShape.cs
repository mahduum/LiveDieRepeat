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
            return SampleSplines(_splineContainer, _pointsSpacing);//cache the containers
        }

        /* Samples every spline of the container into world space points roughly `spacing` meters apart.
           Uses an integer segment count (t = i / n) instead of accumulating a float t: the accumulated version could miss
           the last point of open splines (t ending at 0.9999 + increment > 1), leaving lanes short of the spline end. */
        public static List<ZoneShapePoint>[] SampleSplines(SplineContainer splineContainer, float spacing)
        {
            var curves = new List<ZoneShapePoint>[splineContainer.Splines.Count];
            float4x4 localToWorld = splineContainer.transform.localToWorldMatrix;

            for (var index = 0; index < splineContainer.Splines.Count; index++)
            {
                var spline = splineContainer.Splines[index];
                var splinePoints = curves[index] = new List<ZoneShapePoint>();
                int segmentCount = math.max(1, (int)math.ceil(spline.GetLength() / math.max(spacing, 1e-3f)));
                // closed splines: the point at t = 1 equals t = 0, skip it
                int pointCount = spline.Closed ? segmentCount : segmentCount + 1;

                for (int i = 0; i < pointCount; i++)
                {
                    float t = (float)i / segmentCount;
                    if (spline.Evaluate(t, out var position, out var tangent, out var upVector))
                    {
                        splinePoints.Add(new ZoneShapePoint()
                        {
                            Position = math.transform(localToWorld, position),
                            Tangent = math.rotate(localToWorld, tangent),
                            Up = math.normalize(math.rotate(localToWorld, upVector)),
                            Right = math.normalize(math.rotate(localToWorld, math.cross(upVector, tangent)))
                        });
                    }
                }
            }

            return curves;
        }

        public override List<MinMaxAABB> GetShapesBounds()
        {
            return GetSplinesWorldBounds(_splineContainer);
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