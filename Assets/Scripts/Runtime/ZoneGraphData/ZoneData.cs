using System;
using System.Collections.Generic;
using Data;
using DataUtilities;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

/*
 * ZONE GRAPH OVERVIEW (Unity ECS port of Unreal's ZoneGraph plugin)
 * ------------------------------------------------------------------
 * Authoring (edit time):
 *   ZoneShape (MonoBehaviour: ZoneSplineShape / ZoneDreamteckSplineShape / ZonePolygonShape) samples its curve into
 *   ZoneShapePoint lists and owns a lane profile (IZoneLaneProfile = list of ZoneLaneDesc: width + direction + tags).
 *   ZoneShapeAuthoringComponent bakes every sub shape into its own entity with:
 *     DynamicBuffer<ZoneShapePoint>, LaneProfileComponent (blob), RegisteredShapeComponent, HashGrid2dBoundsComponent.
 *   ZoneGraphDataAuthoring bakes one entity with ZoneGraphDataSource (holds the final storage blob).
 *
 * Baking (BakeWorld/*, baking systems):
 *   ZoneGraphBuildSystem iterates all shape entities and appends them to flat lists (ZoneShapeUtilities.AddShapeZoneData):
 *     every shape -> one ZoneData (zone), every non-None lane desc -> one ZoneLaneData (lane) with its own points.
 *   ZoneShapeUtilities.ConnectLanes then creates ZoneLaneLinkData between lanes (adjacent / incoming / outgoing ...)
 *   and everything is packed into a single ZoneGraphStorage blob stored on ZoneGraphDataSource.
 *
 * Runtime:
 *   ZoneGraphQuery reads the storage blob (nearest lane, linked lanes, segment at distance...).
 *   Agents keep ZoneGraphLaneLocationFragment / ZoneGraphCachedLaneFragment / ZoneGraphShortPath (Mass fragments ported
 *   to IComponentData) and ZoneGraphPathFollowSystem moves them and raises signals (see Runtime/CoreSystems).
 *
 * All "Begin/End" pairs below are index ranges into the flat arrays of ZoneGraphStorage, End is exclusive (one past last).
 */
namespace Runtime.ZoneGraphData
{
    /* One zone = one baked shape (a spline road segment or a polygon intersection).
       Owns a contiguous range of boundary points and a contiguous range of lanes in ZoneGraphStorage. */
    public struct ZoneData
    {
        public int BoundaryPointsBegin;//it is only needed to build storage and later for debug
        /*One past index*/
        public int BoundaryPointsEnd;
        /*Indices range to all lanes in, can this be made differently in a buffer? */
        public int LanesBegin;//used for queries the range in which to look for the nearest lanes
        public int LanesEnd;
        public MinMaxAABB Bounds;//for spacial sorting in BVTree or Grid
        //masktags
    }

    /* One lane of a zone. Lane points are already ordered in the lane's travel direction (backward lanes are reversed
       at build time), so index PointsBegin is always the lane start and PointsEnd - 1 the lane end. */
    public struct ZoneLaneData
    {
        public float Width;
        /*Range into ZoneGraphStorage.LanePoints / LaneTangentVectors / LaneUpVectors / LanePointProgressions (all parallel arrays)*/
        public int PointsBegin;
        public int PointsEnd;//blob pointer?
        /*Range into ZoneGraphStorage.LaneLinks, filled by ZoneShapeUtilities.ConnectLanes*/
        public int LinksBegin;
        public int LinksEnd;
        /*Index of the owning ZoneData in ZoneGraphStorage.Zones*/
        public int ZoneIndex;

        //tags
        public ZoneGraphTagMask Tags;
    }
    
    [Flags]
    public enum ZoneLaneLinkType : uint
    {
        None				= 0,
        All					= uint.MaxValue,
        Outgoing			= 1 << 0,	// The lane is connected at the end of the current lane and going out.
        Incoming			= 1 << 1,	// The lane is connected at the beginning of the current lane and coming in.
        Adjacent			= 1 << 2,	// The lane is in same zone, immediately adjacent to the current lane, can be opposite direction or not, see EZoneLaneLinkFlags
    };
    
    [Flags]
    public enum ZoneLaneLinkFlags : uint
    {
        None				= 0,
        All					= uint.MaxValue,
        Left				= 1 << 0,	// Left of the current lane
        Right				= 1 << 1,	// Right of the current lane
        Splitting			= 1 << 2,	// Splitting from current lane at start
        Merging				= 1 << 3,	// Merging into the current lane at end
        OppositeDirection	= 1 << 4,	// Opposition direction than current lane
    };
    
    /* Directed connection from the lane that owns it (via its LinksBegin/End range) to DestinationLaneIndex
       (a global index into ZoneGraphStorage.Lanes). */
    public struct ZoneLaneLinkData
    {
        public int DestinationLaneIndex;
        public ZoneLaneLinkType Type;
        public ZoneLaneLinkFlags Flags;
        
        public readonly bool HasFlags(ZoneLaneLinkFlags flags)
        {
            return (Flags & flags) != 0;
        }
    }

    /* Link for a specified lane, used during building */
    public struct ZoneShapeLaneInternalLink
    {
        /*Lane index within given zone to which the link belongs to*/
        public int LaneIndex;
        /*Link details*/
        public ZoneLaneLinkData LinkData;
    }

    public struct ZoneShapeLaneInternalLinkComparer : IComparer<ZoneShapeLaneInternalLink>
    {
        public int Compare(ZoneShapeLaneInternalLink x, ZoneShapeLaneInternalLink y)
        {
            return x.LaneIndex.CompareTo(y.LaneIndex);
        }
    }

    /* Query result form of ZoneLaneLinkData: same link but with a full lane handle (lane index + storage handle). */
    public struct ZoneGraphLinkedLane
    {
        public ZoneGraphLaneHandle DestinationLaneHandle;
        public ZoneLaneLinkType Type;
        public ZoneLaneLinkFlags Flags;
        
        public readonly bool HasFlags(ZoneLaneLinkFlags flags)
        {
            return (Flags & flags) != 0;
        }
    }
    
    /*Sampled point of a shape curve (world space). Baked as a dynamic buffer on every shape entity and used as the
     source for lane points: lane point = Position + normalize(Right) * laneOffset. Tangent is not required to be normalized.
     Consider using it not only as a baking type*/
    //[BakingType]
    public struct ZoneShapePoint : IBufferElementData
    {
        public float3 Position;
        public float3 Tangent;
        public float3 Up;
        public float3 Right;
    }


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
    
    /*For building lanes between points like:
     BuildLanesBetweenPoints(const FConnectionEntry& Source, TConstArrayView<FConnectionEntry> Destinations,
									const EZoneShapePolygonRoutingType RoutingType, const FZoneGraphTagMask ZoneTags, const FZoneGraphBuildSettings& BuildSettings, const FMatrix& LocalToWorld,
									FZoneGraphStorage& OutZoneStorage, TArray<FZoneShapeLaneInternalLink>& OutInternalLinks)
	*/
    [Flags]
    public enum ZoneShapeLaneConnectionRestrictions
    {
        None = 0,
        NoLeftTurn = 1 << 0,                   // No left turning destinations allowed
        NoRightTurn = 1 << 1,                  // No right turning destinations allowed
        OneLanePerDestination = 1 << 2,        // Connect to only one nearest lane per destination
        MergeLanesToOneDestinationLane = 1 << 3 // Connect all incoming lanes to one destination lane
    }
    
    /*For manipulating shapes, may be not needed*/
    public enum ZoneShapePointType
    {
        Sharp,         // Sharp corner
        Bezier,        // Round corner, defined by manual bezier handles
        AutoBezier,    // Round corner, defined by automatic bezier handles
        LaneProfile    // Lane profile corner, length is defined by lane profile
    }
    
    /*what shape entity needs:
     1. Points.
     2. Bounds.
     3. Lanes.
     */

    /*Used for querying the next location, for example the nearest location on a lane
     from the nearest lane `FindNearestLane(QueryBounds, NavigationParams.LaneFilter, NearestLane, NearestLaneDistSqr)`
     the data is passed on to the LaneLocationFragment*/
    /*todo how is it filled with data?
     - `AdvanceLaneLocationInternal` from lane progressions in storage, that moves lane location along a lane
     from ZoneGraphData actor, there is one structure per lane and it has dist updated.
     we put in the advance distance and interpolate the existing progressions.
     - `CalculateLocationAlongLane` for debug
     - `FindNearestLocationOnLane` for follow path system `UMassZoneGraphPathFollowProcessor`
     with chunk filter `FMassSimulationVariableTickChunkFragment::ShouldTickChunkThisFrame`
     it writes data to it when we are finished with short or cached path.*/
    /* A point on a lane: which lane, which segment (global lane point index of the segment start) and how far along the lane. */
    public struct ZoneGraphLaneLocation
    {
        public float3 Position;
        public float3 Direction;
        public float3 Tangent;
        public float3 Up;
        public ZoneGraphLaneHandle LaneHandle;
        public int LaneSegment;
        public float DistanceAlongLane;

        public void Reset()
        {
            Position = float3.zero;
            Direction = math.forward();
            Tangent = math.forward();
            Up = math.up();
            LaneHandle.Reset();
            LaneSegment = 0;
            DistanceAlongLane = 0.0f;
        }
        
        public bool IsValid()
        {
            return LaneHandle.IsValid();
        }
    }
}