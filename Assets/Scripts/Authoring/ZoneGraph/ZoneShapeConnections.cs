using System;
using Data;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /*Represents a location where shapes can be connected together.
     Belongs to array on a single ZoneShape. In Spline type only start and end point
     are connectors, but in Polygon type each point is a connector.*/
    public struct ZoneShapeConnector
    {
        /*Reference to the profile, used for compatibility comparisons (to connect to connectors their profiles must be identical.*/
        public IZoneLaneProfile Profile;
        public Vector3 Position;
        public Vector3 Normal;
        public Vector3 Up;
        /*Point index of ZoneShape Mono, as in list returned by GetShapesAsPoints, is needed only to access shape points
         in editor for blending the connections (lookup Unreal ZoneShapeComponent class)*/
        public int PointIndex;
        public bool IsLaneProfileReversed;
        public ZoneShapeType ShapeType;//polygon or spline

    }

    /*Represents a connection between two shape connectors.
     Is ZoneShapeComponent property, has a reference to other connected shape 
     and index of a connector on that shape.*/
    public struct ZoneShapeConnection
    {
        public WeakReference<ZoneShape> ConnectedShape;
        /*Connector index at the connected shape*/
        public int ConnectorIndex;
    }
}
