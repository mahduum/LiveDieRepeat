using System.Collections.Generic;
using Data;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Splines;

namespace Runtime
{
    /* Zone shape driven by Unity Splines: every spline of the container becomes one road. */
    public class ZoneSplineShape : ZoneShape
    {
        [SerializeField] private ZoneLaneProfile _zoneLaneProfile;
        [SerializeField] private SplineContainer _splineContainer;

        public override ZoneShapeType ShapeType => ZoneShapeType.Spline;

        public override Component GetBakerDependency() => _splineContainer;

        public override List<ZoneShapePath> GetPaths() => GetSplinePaths(_splineContainer);

        public override IZoneLaneProfile GetZoneLaneProfile() => _zoneLaneProfile;

        /* One path per spline, one control point per knot. Splines without a curve (fewer than two knots) give an empty path. */
        public static List<ZoneShapePath> GetSplinePaths(SplineContainer container)
        {
            var paths = new List<ZoneShapePath>();
            if (container == null) return paths;
            float4x4 localToWorld = container.transform.localToWorldMatrix;

            foreach (var spline in container.Splines)
            {
                var path = new ZoneShapePath { IsClosed = spline.Closed };
                paths.Add(path);
                if (spline.Count < 2) continue;

                for (int i = 0; i < spline.Count; i++)
                {
                    var knot = spline[i];
                    path.Points.Add(new ZoneRoadPoint
                    {
                        Position = math.transform(localToWorld, knot.Position),
                        HandleOut = math.rotate(localToWorld, math.rotate(knot.Rotation, knot.TangentOut)),
                        HandleIn = math.rotate(localToWorld, math.rotate(knot.Rotation, knot.TangentIn)),
                        Up = ZoneShapeUtilities.SafeDirection(math.rotate(localToWorld, math.rotate(knot.Rotation, math.up())), math.up()),
                    });
                }
            }
            return paths;
        }
    }
}
