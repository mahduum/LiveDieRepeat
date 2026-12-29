using System.Collections.Generic;
using Data;
using Runtime.ZoneGraphData;
using UnityEngine;

namespace Runtime
{
    /* Control points of one curve. */
    public class ZoneShapePath
    {
        public bool IsClosed;
        public readonly List<ZoneRoadPoint> Points = new List<ZoneRoadPoint>();
    }

    /* Base for shapes that become roads or junctions (port of UZoneShapeComponent). Derived classes convert their curve into control
       points; ZoneShapeAuthoringComponent bakes them. */
    public abstract class ZoneShape : MonoBehaviour
    {
        [Tooltip("Added to the tags of every lane. Used by agent filters, not for connecting lanes.")]
        [SerializeField] private ZoneGraphTagMask _roadTags;

        public ZoneGraphTagMask RoadTags => _roadTags;

        public abstract ZoneShapeType ShapeType { get; }

        /* The component that holds the curve; the road is baked again when it changes. */
        public abstract Component GetBakerDependency();

        /* World space control points: every path is a road (Spline) or one way through the same junction (Polygon). A path without a
           curve is empty, but keeps its place in the list, because the position in the list is part of the road's id. */
        public abstract List<ZoneShapePath> GetPaths();

        public abstract IZoneLaneProfile GetZoneLaneProfile();
    }
}
