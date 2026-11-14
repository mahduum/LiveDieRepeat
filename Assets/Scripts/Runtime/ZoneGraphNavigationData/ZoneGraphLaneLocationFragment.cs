using System;
using Data.Quantization;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphNavigationData
{
    // TODO: translate tags for lanes too
    // Shared Component for FMassZoneGraphNavigationParameters
    // public struct FMassZoneGraphNavigationParameters : ISharedComponentData
    // {
    //     // Replace Unreal's FZoneGraphTagFilter with a Unity equivalent (custom type)
    //     public ZoneGraphTagFilter LaneFilter;  // Assuming you have a corresponding type for this in Unity
    //
    //     // Query radius when trying to find the nearest lane
    //     public float QueryRadius;
    //
    //     // Constructor to initialize values
    //     public FMassZoneGraphNavigationParameters(ZoneGraphTagFilter laneFilter, float queryRadius)
    //     {
    //         LaneFilter = laneFilter;
    //         QueryRadius = queryRadius;
    //     }
    // }

    /* Agent component: the last short path request (what the agent wants to do on its current lane).
       Kept so the request can be re-issued when the cached lane changes. */
    public struct FMassZoneGraphPathRequestFragment : IComponentData
    {
        // Short path request handle to current lane
        public ZoneGraphShortPathRequest PathRequest;

        public FMassZoneGraphPathRequestFragment(ZoneGraphShortPathRequest pathRequest)
        {
            PathRequest = pathRequest;
        }
    }
    
    /* Agent component: where the agent is on the zone graph (lane + distance along it). Written by the path follow
       system as the agent advances; a change of LaneHandle is what triggers CurrentLaneChangedSignal. */
    public struct ZoneGraphLaneLocationFragment : IComponentData
    {
        /** Handle to current lane. */
        public ZoneGraphLaneHandle LaneHandle;
        
        /** Distance along current lane. */
        public float DistanceAlongLane;
	
        /** Cached lane length, used for clamping and testing if at end of lane. */
        public float LaneLength;
    }
    
    //todo cached lane and functions

    /* Agent component: a small local copy (max 5 points) of the part of the current lane around the agent, so that
       steering does not have to read the big storage blob every frame (port of FMassZoneGraphCachedLaneFragment).
       Rebuilt by CacheLaneData only when the requested distance range leaves the cached range. */
    public struct ZoneGraphCachedLaneFragment : IComponentData
    {
        public const int MaxPoints = 5;//6?

        public float LaneLength;
        public Int16Real LaneWidth;
        /* Total width of adjacent lanes to the left / right (free space the agent could use for avoidance). */
        public Int16Real LaneLeftSpace;
        public Int16Real LaneRightSpace;
        /* Incremented every time the cache is rebuilt, lets users detect that their indices into the cache are stale. */
        public ushort CacheID;
        public byte NumPoints;

        public ZoneGraphLaneHandle LaneHandle;
        // FixedList (inline storage) instead of NativeArray: Unreal uses TStaticArray here. The NativeArray fields were
        // never allocated (every access would throw) and a per-entity NativeArray would need manual allocation/disposal.
        // FixedList64Bytes<float3> fits exactly MaxPoints (5) points, the 32 byte lists fit 15 two-byte elements.
        public FixedList64Bytes<float3> LanePoints; // Equivalent to TStaticArray<FVector, MaxPoints>
        /* Tangents on the ground plane, packed with Snorm8Vector2D.FromXZ (Unity ground plane is XZ, Unreal's is XY). */
        public FixedList32Bytes<Snorm8Vector2D> LaneTangentVectors; // Equivalent to TStaticArray<Snorm8Vector2D, MaxPoints>
        public FixedList32Bytes<Int16Real10> LanePointProgressions; // Equivalent to TStaticArray<Int16Real10, MaxPoints>
    
        public void Reset()
        {
            LaneHandle.Reset();
            LaneLength = 0.0f;
            LaneWidth = new Int16Real(0.0f);
            NumPoints = 0;
            LanePoints.Clear();
            LaneTangentVectors.Clear();
            LanePointProgressions.Clear();
        }

        private void AddCachedPoint(ref ZoneGraphStorage zoneGraphStorage, int pointIndex)
        {
            LanePoints.Add(zoneGraphStorage.LanePoints[pointIndex]);
            LaneTangentVectors.Add(Snorm8Vector2D.FromXZ(zoneGraphStorage.LaneTangentVectors[pointIndex]));
            LanePointProgressions.Add(new Int16Real10(zoneGraphStorage.LanePointProgressions[pointIndex]));
        }

        /* Copies the lane section [currentDistance, targetDistance] (+ inflateDistance on both sides) into the cache. */
        public void CacheLaneData(ref ZoneGraphStorage zoneGraphStorage, ZoneGraphLaneHandle currentLaneHandle,
                                   float currentDistanceAlongLane, float targetDistanceAlongLane, float inflateDistance)
        {
            ZoneLaneData lane = zoneGraphStorage.Lanes[currentLaneHandle.Index];
    
            float startDistance = math.min(currentDistanceAlongLane, targetDistanceAlongLane);
            float endDistance = math.max(currentDistanceAlongLane, targetDistanceAlongLane);
            float currentLaneLength = zoneGraphStorage.LanePointProgressions[lane.PointsEnd - 1];
    
            // If cached data contains the request part of the lane, early out.
            float inflatedStartDistance = math.max(0.0f, startDistance - inflateDistance);
            float inflatedEndDistance = math.min(endDistance + inflateDistance, currentLaneLength);
            
            if (LaneHandle.Equals(currentLaneHandle) && NumPoints > 0
                && inflatedStartDistance >= LanePointProgressions[0].Get()
                && inflatedEndDistance <= LanePointProgressions[NumPoints - 1].Get())
            {
                return;
            }
    
            Reset();
            CacheID++;
    
            LaneHandle = currentLaneHandle;
            LaneWidth = new Int16Real(lane.Width);
            LaneLength = currentLaneLength;
    
            int laneNumPoints = lane.PointsEnd - lane.PointsBegin;
            if (laneNumPoints <= MaxPoints)
            {
                // If we can fit all the lane's points, just do a copy.
                NumPoints = (byte)laneNumPoints;
                for (int index = 0; index < NumPoints; index++)
                {
                    AddCachedPoint(ref zoneGraphStorage, lane.PointsBegin + index);
                }
            }
            else
            {
                // Find the segment of the lane that is important and copy that.
                ZoneGraphQuery.CalculateLaneSegmentIndexAtDistance(ref zoneGraphStorage, currentLaneHandle.Index, startDistance, out var startSegmentIndex);
                ZoneGraphQuery.CalculateLaneSegmentIndexAtDistance(ref zoneGraphStorage, currentLaneHandle.Index, endDistance, out var endSegmentIndex);
    
                // Expand if close to start of a segment start.
                if ((startSegmentIndex - 1) >= lane.PointsBegin && (startDistance - inflateDistance) < zoneGraphStorage.LanePointProgressions[startSegmentIndex])
                {
                    startSegmentIndex--;
                }
                // Expand if close to end segment end.
                if ((endSegmentIndex + 1) < (lane.PointsEnd - 2) && (endDistance + inflateDistance) > zoneGraphStorage.LanePointProgressions[endSegmentIndex + 1])
                {
                    endSegmentIndex++;
                }
    
                NumPoints = (byte)math.min((endSegmentIndex - startSegmentIndex) + 2, MaxPoints);
    
                for (int index = 0; index < NumPoints; index++)
                {
                    // condition was inverted (threw for every VALID index)
                    if ((startSegmentIndex + index) < lane.PointsBegin || (startSegmentIndex + index) >= lane.PointsEnd)
                    {
                        throw new IndexOutOfRangeException("Segment index is outside points range.");
                    }

                    AddCachedPoint(ref zoneGraphStorage, startSegmentIndex + index);
                }
            }
    
            // Calculate extra space around the lane on adjacent lanes.
            NativeList<ZoneGraphLinkedLane> linkedLanes = new NativeList<ZoneGraphLinkedLane>(0, Allocator.Temp); // Temporary, replace with actual query.
            ZoneGraphQuery.GetLinkedLanes(ref zoneGraphStorage, currentLaneHandle.Index, ZoneLaneLinkType.Adjacent, ZoneLaneLinkFlags.Left | ZoneLaneLinkFlags.Right, ZoneLaneLinkFlags.None, linkedLanes);
    
            float adjacentLeftWidth = 0.0f;
            float adjacentRightWidth = 0.0f;
            foreach (var linkedLane in linkedLanes)
            {
                if (linkedLane.HasFlags(ZoneLaneLinkFlags.Left))
                {
                    var adjacentLane = zoneGraphStorage.Lanes[linkedLane.DestinationLaneHandle.Index];
                    adjacentLeftWidth += adjacentLane.Width;
                }
                else if (linkedLane.HasFlags(ZoneLaneLinkFlags.Right))
                {
                    var adjacentLane = zoneGraphStorage.Lanes[linkedLane.DestinationLaneHandle.Index];
                    adjacentRightWidth += adjacentLane.Width;
                }
            }
            LaneLeftSpace = new Int16Real(adjacentLeftWidth);
            LaneRightSpace = new Int16Real(adjacentRightWidth);
        }
    
        public int FindSegmentIndexAtDistance(float distanceAlongPath)
        {
            int segmentIndex = 0;
            while (segmentIndex < (NumPoints - 2))
            {
                if (distanceAlongPath < LanePointProgressions[segmentIndex + 1].Get())
                {
                    break;
                }
                segmentIndex++;
            }
    
            return segmentIndex;
        }
    
        public float GetInterpolationTimeOnSegment(int segmentIndex, float distanceAlongPath)
        {
            // Perform interpolation logic similar to Unreal's GetInterpolationTimeOnSegment
            float startDistance = LanePointProgressions[segmentIndex].Get();
            float endDistance = LanePointProgressions[segmentIndex + 1].Get();
            float segLength = endDistance - startDistance;
            float invSegLength = (segLength > math.EPSILON) ? 1.0f / segLength : 0.0f;
            return math.clamp((distanceAlongPath - startDistance) * invSegLength, 0.0f, 1.0f);
        }
    
        public void InterpolatePointAndTangentOnSegment(int segmentIndex, float distanceAlongPath, out float3 outPoint, out float3 outTangent)
        {
            float t = GetInterpolationTimeOnSegment(segmentIndex, distanceAlongPath);
            outPoint = math.lerp(LanePoints[segmentIndex], LanePoints[segmentIndex + 1], t);
            // tangents are stored as XZ (ground plane), not XY
            outTangent = math.lerp(LaneTangentVectors[segmentIndex].ToXZ(), LaneTangentVectors[segmentIndex + 1].ToXZ(), t);
        }
    
        public float3 InterpolatePointOnSegment(int segmentIndex, float distanceAlongPath)
        {
            float t = GetInterpolationTimeOnSegment(segmentIndex, distanceAlongPath);
            return math.lerp(LanePoints[segmentIndex], LanePoints[segmentIndex + 1], t);
        }
    
        public void GetPointAndTangentAtDistance(float distanceAlongPath, out float3 outPoint, out float3 outTangent)
        {
            if (NumPoints == 0)
            {
                outPoint = float3.zero;
                outTangent = new float3(0, 0, 1);
                return;
            }
            if (NumPoints == 1)
            {
                outPoint = LanePoints[0];
                outTangent = LaneTangentVectors[0].ToXZ();
                return;
            }
    
            int segmentIndex = FindSegmentIndexAtDistance(distanceAlongPath);
            InterpolatePointAndTangentOnSegment(segmentIndex, distanceAlongPath, out outPoint, out outTangent);
        }
    
        public float3 GetPointAtDistance(float distanceAlongPath)
        {
            if (NumPoints == 0)
            {
                return float3.zero;
            }
            if (NumPoints == 1)
            {
                return LanePoints[0];
            }
    
            int segmentIndex = FindSegmentIndexAtDistance(distanceAlongPath);
            return InterpolatePointOnSegment(segmentIndex, distanceAlongPath);
        }
    
        public bool IsDistanceAtLaneExtrema(float distance)
        {
            const float epsilon = 0.1f;
            return distance <= epsilon || (distance - LaneLength) >= -epsilon;
        }
    }
    
    /* One point of the short path an agent is currently following. */
    public struct MassZoneGraphPathPoint
    {
        public float3 Position;
        /* Ground plane tangent, use Snorm8Vector2D.FromXZ / ToXZ. */
        public Snorm8Vector2D Tangent;
        public Int16Real10 DistanceAlongLane;
        public Int16Real Distance;
        public byte bOffLane;
        public byte bIsLaneExtrema;
    }
    
    /* Agent component: the few points (max 3) the agent is currently moving through, built from the cached lane by
       RequestPath / RequestStand (both still stubs). When IsDone() the path must be replenished (see ZoneGraphPathFollowSystem). */
    public struct ZoneGraphShortPath : IComponentData
    {
        public const int MaxPoints = 3;

        public ZoneGraphLaneHandle DebugLaneHandle;
        public ZoneGraphLaneHandle NextLaneHandle;
        public float ProgressDistance;
        // FixedList instead of a never-allocated NativeArray, 64 bytes hold exactly MaxPoints (3) path points.
        public FixedList64Bytes<MassZoneGraphPathPoint> Points;
        public ZoneLaneLinkType NextExitLinkType;
        public byte NumPoints;
        //public EMassMovementAction EndOfPathIntent;
        public byte bMoveReverse;
        public byte bPartialResult;
        public byte bDone;
    
        public void Reset()
        {
            // Empty body
        }
    
        public bool RequestPath(ZoneGraphCachedLaneFragment cachedLane, ZoneGraphShortPathRequest request, float currentDistanceAlongLane, float agentRadius)
        {
            return false;
        }
    
        public bool RequestStand(ZoneGraphCachedLaneFragment cachedLane, float currentDistanceAlongLane, float3 currentPosition)
        {
            return false;
        }
    
        public bool IsDone()
        {
            return NumPoints == 0 || bDone != 0;
        }
    }
}