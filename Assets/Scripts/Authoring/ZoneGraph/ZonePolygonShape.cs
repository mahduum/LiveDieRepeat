using System.Collections.Generic;
using Data;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Splines;
using Runtime.ZoneGraphData;

namespace Runtime
{
    [ExecuteAlways]
    public class ZonePolygonShape : ZoneShape
    {
        /*
         * todo: must build lanes between points, may use external static function for that
         * 1. Tesselating polygon shape, create bezier between boundary point pairs
         * 2. The tesselation will produce a curve only if the point type is bezier (with control points) or lane profile
         * 3. Otherwise no tesselation, leave point as they are
         * 4. For each corner point known as source point (non LaneProfile point, todo: why?)
         *      make a connection with each other point src->dst if their profiles match
         * 5. OutgoingConnections and IncomingConnections have counts of connections per given index point of polygon.
         * 6. Use same lane begin logic in storage.Lanes
         * 7. BuildLanesBetweenPoints with DubinsPath, and use FConnectionEntry for that as source argument (end file)
         * NOTE:     Function takes in storage to append to, we should create points here so we can append this as regular shape
         * 8. Build lanes also appends connection candidates (connection src slot to dst slot, and tag mask) based on tags to selected destination points within the polygon
         *  - lerp between lanes based on profile data to find slot connection positions for all lanes and slot data:
         *      position, forward, up, lane desc, index of this slot in the array of slots for polygon, entry index (index within polygon), lane profile ptr,
         *      restrictions (what can be connected, extracted from source zone shape point, but is set only on destination slot),
         *      distance from lane profile edge, distance from far lane profile edge, inner turning radius
         *  - connect lanes source to each destination at a time:
         *      1. Iterate through all possible tags and collect src and dst slots with tags matching lane desc
         *      2. Append them as candidates, based on restrictions (like "one lane per destination" or "merge lanes to one destination")
         * 9. Remove candidates that lead to the same destination (based on flag if we want this, remove duplicate destination candidate that has also other connections, if both can be removed then keep the one that is more straight)
         * 10. Fill empty destinations that might've been produced when overlapping lanes were removed (for example while merging 4 to 2)
         * 11. Sort candidates by index (adjacency).
         * 12. Create lanes from candidates (Bezier or Dubin), each candidate is a lane that is added to storage.
         * 13. Get tangents and progressions and lane points.
         * 14. End Build lanes method. TODO: check if polygon in Unreal has separate profile for each point
         * 15. Add lanes, calculate progressions, boundaries as usual.
         *  

         */
        /*
         * CURRENT IMPLEMENTATION (manual connections, steps above are the Unreal procedural version, still todo):
         * every spline of _splineContainer is one connection path through the polygon (e.g. one turn of an intersection),
         * drawn by hand from an incoming road end to an outgoing road start. All paths together form ONE zone; each path gets
         * the lanes of _zoneLaneProfile (usually a single Forward lane). Lanes are linked to the roads and to each other
         * by ConnectLanes through touching end points (within 0.2 m), so start/end the splines exactly on the road lanes.
         */
        [SerializeField] private ZoneLaneProfile _zoneLaneProfile;//inject with zenject
        [SerializeField] private SplineContainer _splineContainer;//multiple splines, a spline for each connection, todo make them procedural for example dubin's path

        public override ZoneShapeType ShapeType => ZoneShapeType.Polygon;

        public override Component GetBakerDependency()
        {
            return _splineContainer;
        }

        protected override void SubscribeOnShapeChanged()
        {
#if UNITY_EDITOR
            UnityEditor.Splines.EditorSplineUtility.AfterSplineWasModified += OnSplineModified;
#else
            Spline.Changed += OnSplineChanged;
#endif
        }

        protected override void UnsubscribeOnShapeChanged()
        {
#if UNITY_EDITOR
            UnityEditor.Splines.EditorSplineUtility.AfterSplineWasModified -= OnSplineModified;
#else
            Spline.Changed -= OnSplineChanged;
#endif
        }

        private void OnSplineModified(Spline spline) => OnShapeChanged();
        private void OnSplineChanged(Spline spline, int knot, SplineModification modification) => OnShapeChanged();

        /* One point list per connection path. */
        public override List<ZoneShapePoint>[] GetShapesAsPoints()
        {
            return _splineContainer != null
                ? ZoneSplineShape.SampleSplines(_splineContainer, _pointsSpacing)
                : new List<ZoneShapePoint>[0];
        }

        public override List<MinMaxAABB> GetShapesBounds()
        {
            return _splineContainer != null
                ? ZoneSplineShape.GetSplinesWorldBounds(_splineContainer)
                : new List<MinMaxAABB>();
        }

        public override IZoneLaneProfile GetZoneLaneProfile()
        {
            return _zoneLaneProfile;
        }
    }
}
/*struct FConnectionEntry
{
	FConnectionEntry(const FZoneShapePoint& InPoint, const FZoneLaneProfile& InProfile, const uint16 InEntryID, const int32 InOutgoingConnections, const int32 InIncomingConnections)
		: Point(InPoint), Profile(InProfile), EntryID(InEntryID), OutgoingConnections(InOutgoingConnections), IncomingConnections(InIncomingConnections)
	{}
	
	const FZoneShapePoint& Point;
	const FZoneLaneProfile& Profile;
	const uint16 EntryID;//src point index
	const int32 OutgoingConnections;
	const int32 IncomingConnections;
};*/