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

    /* Agent component: per agent navigation settings, baked from ZoneGraphAgentAuthoring. */
    public struct ZoneGraphAgentSettings : IComponentData
    {
        /* Movement speed along lanes, m/s. */
        public float Speed;
        /* Radius used when snapping an agent onto the nearest lane. */
        public float QueryRadius;
        /* Distance the cached lane is extended beyond the requested section (Mass: InflateDistance). */
        public float CacheInflateDistance;
        public float AgentRadius;
        /* Which lanes the agent may use. */
        public ZoneGraphTagFilter LaneFilter;
    }

    /* Agent component: per agent random stream used to pick the next lane at intersections.
       Seeded from the entity index on the agent's first update (seed 0 = not initialized yet). */
    public struct ZoneGraphAgentRandom : IComponentData
    {
        public Unity.Mathematics.Random Value;
    }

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

        public readonly bool IsAtLaneEnd => LaneLength - DistanceAlongLane <= 0.01f;

        public void Set(ref ZoneGraphStorage storage, in ZoneGraphLaneLocation location)
        {
            LaneHandle = location.LaneHandle;
            DistanceAlongLane = location.DistanceAlongLane;
            ZoneGraphQuery.GetLaneLength(ref storage, (uint)location.LaneHandle.Index, out LaneLength);
        }
    }

    /* Agent component, enabled when the agent's lane was removed and no lane of the same kind and direction is near. The agent
       stands still and takes the first such lane that appears. Gameplay can react to it, for example move the agent, or
       disable it to let the agent use any lane its filter allows. */
    public struct LaneLost : IComponentData, IEnableableComponent
    {
        /* Own tags of the lost lane, and its direction where the agent was. */
        public ZoneGraphTagMask OwnTags;
        public float3 Direction;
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
        /* Width of the lanes of the same kind to the left / right, see ZoneGraphQuery.GetFreeSpace. Part of the lane's hash, so agents notice changes. */
        public Int16Real LaneLeftSpace;
        public Int16Real LaneRightSpace;
        /* Incremented every time the cache is rebuilt, lets users detect that their indices into the cache are stale. */
        public ushort CacheID;
        public byte NumPoints;

        public ZoneGraphLaneHandle LaneHandle;
        // FixedList (inline storage) instead of NativeArray: Unreal uses TStaticArray here. The NativeArray fields were
        // never allocated (every access would throw) and a per-entity NativeArray would need manual allocation/disposal.
        // FixedList64Bytes<float3> fits exactly MaxPoints (5) points, the 32 byte lists fit 15 tangents or 7 distances.
        public FixedList64Bytes<float3> LanePoints; // Equivalent to TStaticArray<FVector, MaxPoints>
        /* Tangents on the ground plane, packed with Snorm8Vector2D.FromXZ (Unity ground plane is XZ, Unreal's is XY). */
        public FixedList32Bytes<Snorm8Vector2D> LaneTangentVectors; // Equivalent to TStaticArray<Snorm8Vector2D, MaxPoints>
        // Unreal stores 10 cm steps in 16 bits. That moves the points of short lanes and ends at 3.2 km, hence floats.
        public FixedList32Bytes<float> LanePointProgressions;
    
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
            LanePointProgressions.Add(zoneGraphStorage.LanePointProgressions[pointIndex]);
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
                && inflatedStartDistance >= LanePointProgressions[0]
                && inflatedEndDistance <= LanePointProgressions[NumPoints - 1])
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
    
            float2 space = ZoneGraphQuery.GetFreeSpace(ref zoneGraphStorage, currentLaneHandle.Index);
            LaneLeftSpace = new Int16Real(space.x);
            LaneRightSpace = new Int16Real(space.y);
        }
    
        public int FindSegmentIndexAtDistance(float distanceAlongPath)
        {
            int segmentIndex = 0;
            while (segmentIndex < (NumPoints - 2))
            {
                if (distanceAlongPath < LanePointProgressions[segmentIndex + 1])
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
            float startDistance = LanePointProgressions[segmentIndex];
            float endDistance = LanePointProgressions[segmentIndex + 1];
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
    
        /* To the left of the lane on the ground plane. */
        public float3 GetLeft(float distanceAlongPath)
        {
            GetPointAndTangentAtDistance(distanceAlongPath, out _, out var tangent);
            return math.normalizesafe(math.cross(tangent, math.up()));
        }

        /* How far the position lies left of the centre line, negative = right. */
        public float GetOffset(float distanceAlongPath, float3 position) => math.dot(position - GetPointAtDistance(distanceAlongPath), GetLeft(distanceAlongPath));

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
        public float DistanceAlongLane;
        /* Metres to travel from the start of the path to this point. */
        public float Distance;
        public byte bOffLane;
        public byte bIsLaneExtrema;
    }
    
    /* Agent component: the few points (max 3) the agent is currently moving through, built from the cached lane by
       RequestPath / RequestStand. When IsDone() the path must be replenished (see ZoneGraphPathFollowSystem). */
    public struct ZoneGraphShortPath : IComponentData
    {
        public const int MaxPoints = 3;
        /* An agent this close to its lane does not turn towards it. Linked lanes of hand-drawn junctions may lie that far apart. */
        public const float JoinTolerance = ZoneGraphBuildSettings.HandDrawnTolerance;

        public ZoneGraphLaneHandle DebugLaneHandle;
        public ZoneGraphLaneHandle NextLaneHandle;
        public float ProgressDistance;
        /* Distance the agent could not travel in its last frame because this path ended. The next path starts with it. */
        public float LeftoverDistance;
        /* Distance along the lane at the last path point. */
        public float TargetDistanceAlongLane;
        // FixedList instead of a never-allocated NativeArray, 64 bytes are too few for MaxPoints (3) path points.
        public FixedList128Bytes<MassZoneGraphPathPoint> Points;
        public ZoneLaneLinkType NextExitLinkType;
        public byte NumPoints;
        /* What the agent should do when it reaches the end of the path (copied from the request). */
        public MovementAction EndOfPathIntent;
        public byte bMoveReverse;
        /* Ends before the lane does: the agent stays on its lane and plans again. */
        public byte bPartialResult;
        public byte bDone;
    
        public void Reset()
        {
            DebugLaneHandle.Reset();
            NextLaneHandle.Reset();
            ProgressDistance = 0.0f;
            LeftoverDistance = 0.0f;
            TargetDistanceAlongLane = 0.0f;
            Points.Clear();
            NextExitLinkType = ZoneLaneLinkType.None;
            NumPoints = 0;
            bMoveReverse = 0;
            bPartialResult = 0;
            bDone = 0;
        }

        /* Builds a path along the cached lane from currentDistanceAlongLane to request.TargetDistance (port of FMassZoneGraphShortPathFragment::RequestPath).
           Points: request.StartPosition (where the agent really is), the cached lane points strictly between start and target, and the target. With
           request.IsBesideCentre the path keeps its distance from the centre line, as far as the lane and the free space beside it are wide enough for the agent, and may drift
           by at most 1:10. An agent outside of that (or, without it, beside the centre line) gets one more point further along, where it is back.
           When the points do not fit into MaxPoints the path is cut at the last point that fits and marked partial: its end is not the end of
           the lane, so the agent plans again there. The next lane that was chosen stays in NextLaneHandle. */
        public bool RequestPath(in ZoneGraphCachedLaneFragment cachedLane, in ZoneGraphShortPathRequest request, float currentDistanceAlongLane, float agentRadius,
            float connectionTolerance = JoinTolerance)
        {
            Reset();
            if (cachedLane.NumPoints < 2)
            {
                return false;
            }

            const float pointEpsilon = 0.01f;
            const float offLaneTolerance = 0.05f;
            const float maxDriftSlope = 0.1f;
            bool moveReverse = request.ShouldMoveReverse != 0;
            float startDistance = math.clamp(currentDistanceAlongLane, 0.0f, cachedLane.LaneLength);
            float targetDistance = math.clamp(request.TargetDistance, 0.0f, cachedLane.LaneLength);
            // never move against the requested direction
            targetDistance = moveReverse ? math.min(targetDistance, startDistance) : math.max(targetDistance, startDistance);

            float startOffset = 0.0f, endOffset = 0.0f;
            float3 startOnLane = cachedLane.GetPointAtDistance(startDistance);
            if (request.IsBesideCentre)
            {
                float halfWidth = math.max(0.0f, cachedLane.LaneWidth.Get() * 0.5f - agentRadius);
                float left = halfWidth + cachedLane.LaneLeftSpace.Get(), right = halfWidth + cachedLane.LaneRightSpace.Get();
                startOffset = math.clamp(cachedLane.GetOffset(startDistance, request.StartPosition), -right, left);
                startOnLane += cachedLane.GetLeft(startDistance) * startOffset;
                float maxDrift = maxDriftSlope * math.abs(targetDistance - startDistance);
                endOffset = request.IsEndOfPathPositionSet != 0
                    ? math.clamp(cachedLane.GetOffset(targetDistance, request.EndOfPathPosition), -right, left)
                    : math.clamp(startOffset + math.clamp(request.EndOfPathOffset, -maxDrift, maxDrift), -right, left);
            }

            // Collect path distances in travel order. +3 for start, joining point and target.
            var distances = new FixedList64Bytes<float>();
            distances.Add(startDistance);

            float deviation = math.distance(request.StartPosition, startOnLane);
            float joinDistance = startDistance + (moveReverse ? -2.0f : 2.0f) * deviation; // approaches at about 27 degrees
            bool needsJoinPoint = deviation > offLaneTolerance;

            for (int i = 0; i < cachedLane.NumPoints; i++)
            {
                int index = moveReverse ? cachedLane.NumPoints - 1 - i : i;
                float pointDistance = cachedLane.LanePointProgressions[index];
                bool isBetween = moveReverse
                    ? pointDistance < startDistance - pointEpsilon && pointDistance > targetDistance + pointEpsilon
                    : pointDistance > startDistance + pointEpsilon && pointDistance < targetDistance - pointEpsilon;
                if (isBetween)
                {
                    AddJoinPointBefore(pointDistance, ref distances);
                    distances.Add(pointDistance);
                }
            }
            AddJoinPointBefore(targetDistance, ref distances);
            distances.Add(targetDistance);

            // At most once, and never past a corner: the agent then joins the lane at that corner instead.
            void AddJoinPointBefore(float distance, ref FixedList64Bytes<float> list)
            {
                if (needsJoinPoint && math.abs(distance - startDistance) > math.abs(joinDistance - startDistance) + pointEpsilon)
                {
                    list.Add(joinDistance);
                }
                needsJoinPoint = false;
            }

            bool isPartial = distances.Length > MaxPoints;
            int pointCount = math.min(distances.Length, MaxPoints);
            float travelled = 0.0f;
            float3 previousPosition = request.StartPosition;

            for (int i = 0; i < pointCount; i++)
            {
                float distanceAlongLane = distances[i];
                cachedLane.GetPointAndTangentAtDistance(distanceAlongLane, out var position, out var tangent);
                if (moveReverse)
                {
                    tangent = -tangent;
                }

                bool isOffLane = i == 0 && deviation > offLaneTolerance;
                if (i == 0)
                {
                    position = request.StartPosition;
                }
                else if (i == pointCount - 1 && !isPartial && request.IsEndOfPathPositionSet != 0)
                {
                    position = request.EndOfPathPosition;
                    isOffLane = true;
                }
                else if (request.IsBesideCentre)
                {
                    float range = targetDistance - startDistance;
                    position += cachedLane.GetLeft(distanceAlongLane) * math.lerp(startOffset, endOffset, math.abs(range) > 1e-4f ? (distanceAlongLane - startDistance) / range : 1.0f);
                }
                travelled += math.distance(previousPosition, position);
                previousPosition = position;

                Points.Add(new MassZoneGraphPathPoint
                {
                    Position = position,
                    Tangent = Snorm8Vector2D.FromXZ(math.normalizesafe(tangent)),
                    DistanceAlongLane = distanceAlongLane,
                    Distance = travelled,
                    bOffLane = (byte)(isOffLane ? 1 : 0),
                    bIsLaneExtrema = (byte)(cachedLane.IsDistanceAtLaneExtrema(distanceAlongLane) ? 1 : 0),
                });
            }

            if (deviation > connectionTolerance || (pointCount == 2 && request.IsEndOfPathPositionSet != 0))
            {
                // Face the next point instead of sliding sideways towards it. Not for the small gaps that linked lanes may have:
                // the agent would twitch at every such joint.
                var first = Points[0];
                first.Tangent = Snorm8Vector2D.FromXZ(math.normalizesafe(Points[1].Position - first.Position, first.Tangent.ToXZ()));
                Points[0] = first;
            }

            DebugLaneHandle = cachedLane.LaneHandle;
            TargetDistanceAlongLane = distances[pointCount - 1];
            NumPoints = (byte)pointCount;
            bMoveReverse = (byte)(moveReverse ? 1 : 0);
            bPartialResult = (byte)(isPartial ? 1 : 0);
            NextLaneHandle = request.NextLaneHandle;
            NextExitLinkType = request.NextExitLinkType;
            // a partial path must keep moving, the real intent applies only to the final section
            EndOfPathIntent = isPartial ? MovementAction.Move : request.EndOfPathIntent;
            return true;
        }

        /* Single point path at the current location: the agent stands still (ZoneGraphPathFollowSystem marks it done without
           raising FollowPointPathDoneSignal, so standing agents do not re-plan every frame). */
        public bool RequestStand(in ZoneGraphCachedLaneFragment cachedLane, float currentDistanceAlongLane, float3 currentPosition)
        {
            Reset();
            cachedLane.GetPointAndTangentAtDistance(currentDistanceAlongLane, out _, out var tangent);
            Points.Add(new MassZoneGraphPathPoint
            {
                Position = currentPosition,
                Tangent = Snorm8Vector2D.FromXZ(math.normalizesafe(tangent)),
                DistanceAlongLane = currentDistanceAlongLane,
            });
            DebugLaneHandle = cachedLane.LaneHandle;
            TargetDistanceAlongLane = currentDistanceAlongLane;
            NumPoints = 1;
            EndOfPathIntent = MovementAction.Stand;
            return true;
        }
    
        public bool IsDone()
        {
            return NumPoints == 0 || bDone != 0;
        }
    }
}