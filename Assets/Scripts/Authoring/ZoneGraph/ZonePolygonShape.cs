using System.Collections.Generic;
using Data;
using Runtime.ZoneGraphData;
using UnityEngine;
using UnityEngine.Splines;

namespace Runtime
{
    /* Hand-drawn junction: every spline of _splineContainer is one connection path through the polygon (e.g. one turn of an intersection),
       drawn from an incoming road end to an outgoing road start. All paths together form ONE zone; each path gets the lanes of
       _zoneLaneProfile (usually a single Forward lane). Lanes are linked to the roads and to each other by touching end points, so
       start and end the splines exactly on the road lanes. */
    public class ZonePolygonShape : ZoneShape
    {
        [SerializeField] private ZoneLaneProfile _zoneLaneProfile;
        [SerializeField] private SplineContainer _splineContainer;

        public override ZoneShapeType ShapeType => ZoneShapeType.Polygon;

        public override Component GetBakerDependency() => _splineContainer;

        public override List<ZoneShapePath> GetPaths() => ZoneSplineShape.GetSplinePaths(_splineContainer);

        public override IZoneLaneProfile GetZoneLaneProfile() => _zoneLaneProfile;
    }
}
