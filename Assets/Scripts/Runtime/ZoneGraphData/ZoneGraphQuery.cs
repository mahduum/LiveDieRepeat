using System;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Read-only queries over a ZoneGraphStorage blob (port of UE::ZoneGraph::Query). All lane/segment indices are global
       indices into the storage arrays; a "segment" i is the line from LanePoints[i] to LanePoints[i + 1]. */
    public static class ZoneGraphQuery
    {
        /*Parametric position [0..1] of the point on segment start->end that is closest to point.*/
        public static float ClosestTimeOnSegment(float3 point, float3 startPoint, float3 endPoint)
        {
            float3 segment = endPoint - startPoint;
            float3 vectToPoint = point - startPoint;

            // Check if the closest point is before the start point
            float dot1 = math.dot(vectToPoint, segment);
            if (dot1 <= 0.0f)
            {
                return 0.0f;
            }

            // Check if the closest point is beyond the end point
            float dot2 = math.dot(segment, segment);
            if (dot2 <= dot1)
            {
                return 1.0f;
            }

            // Closest point is within the segment
            return dot1 / dot2;
        }
        
        /*Lane length = progression of its last point.*/
        public static bool GetLaneLength(ref ZoneGraphStorage storage, uint laneIndex, out float outLength)
        {
            // Access the lane data for the specified lane index
            ref var lane = ref storage.Lanes[(int)laneIndex];

            // Get the length of the lane from the last progression point
            outLength = storage.LanePointProgressions[lane.PointsEnd - 1];

            return true;
        }
        
        /*Global index of the segment start point that contains the given distance along the lane (clamped to the lane).*/
        public static bool CalculateLaneSegmentIndexAtDistance(ref ZoneGraphStorage storage, int laneIndex, float distance, out int outSegmentIndex)
        {
            // Access the lane data for the specified lane index
            ref var lane = ref storage.Lanes[laneIndex];
            int numLanePoints = lane.PointsEnd - lane.PointsBegin;
            if (numLanePoints < 2)
                throw new InvalidOperationException("A lane must have at least two points.");
            
            // Handle out of range cases
            if (distance <= storage.LanePointProgressions[lane.PointsBegin])
            {
                // Distance is before the first point
                outSegmentIndex = lane.PointsBegin;
            }
            else if (distance >= storage.LanePointProgressions[lane.PointsEnd - 1])
            {
                // Distance is after the last point
                outSegmentIndex = lane.PointsEnd - 2;
            }
            else
            {
                // Binary search for the correct segment
                int low = 0;
                int high = numLanePoints - 1;
                int result = 0;

                // Perform binary search to find the segment
                while (low <= high)
                {
                    int mid = (low + high) / 2;
                    float midValue = storage.LanePointProgressions[lane.PointsBegin + mid];

                    if (midValue < distance)
                    {
                        result = mid; // Save potential segment start index
                        low = mid + 1;
                    }
                    else
                    {
                        high = mid - 1;
                    }
                }

                // Clamp the result to ensure valid range
                outSegmentIndex = math.clamp(result, 0, numLanePoints - 2) + lane.PointsBegin;
            }

            return true;
        }
        
        /*Collects the links of a lane that match the type mask (and, for Adjacent links, the include/exclude flags).*/
        public static bool GetLinkedLanes(
            ref ZoneGraphStorage storage,
            int laneIndex,
            ZoneLaneLinkType types,
            ZoneLaneLinkFlags includeFlags,
            ZoneLaneLinkFlags excludeFlags,
            NativeList<ZoneGraphLinkedLane> outLinkedLanes)
        {
            // Access the lane data.
            var lane = storage.Lanes[laneIndex];
            outLinkedLanes.Clear();

            // Iterate through the lane links.
            for (int i = lane.LinksBegin; i < lane.LinksEnd; i++)
            {
                var link = storage.LaneLinks[i];

                // Check if the link matches the provided types and flags.
                if (LinkMatches(link, types, includeFlags, excludeFlags))
                {
                    // Create a destination lane handle using the destination lane index and data handle.
                    var destLaneHandle = new ZoneGraphLaneHandle(link.DestinationLaneIndex, storage.DataHandle);

                    // Add the linked lane to the output list.
                    outLinkedLanes.Add(new ZoneGraphLinkedLane()
                    {
                        DestinationLaneHandle = destLaneHandle, 
                        Type = link.Type,
                        Flags = link.Flags
                    });
                }
            }

            return true;
        }
        
        public static bool LinkMatches
        (
            in ZoneLaneLinkData link,
            ZoneLaneLinkType types,
            ZoneLaneLinkFlags includeFlags,
            ZoneLaneLinkFlags excludeFlags)
        {
            // Check if the link type matches the provided types.
            if ((link.Type & types) != ZoneLaneLinkType.None)
            {
                // If the link type is "Adjacent", check flags.
                if (link.Type == ZoneLaneLinkType.Adjacent)
                {
                    return link.HasFlags(includeFlags) && !link.HasFlags(excludeFlags);
                }

                // For other link types, return true.
                return true;
            }

            // Link does not match the specified types.
            return false;
        }
        
        /* Which lanes FindNearestLane may return. */
        public struct LaneSearch
        {
            /* The nearest point of the lane must lie in this box and closer than its corner. */
            public AABB Bounds;
            public ZoneGraphTagFilter Filter;
            /* The lane must be of the same kind as a lane with these own tags, by the rule for links between lanes. 0 = any kind. */
            public ZoneGraphTagMask OwnTags;
            /* The lane must run at most 60 degrees away from this direction. Zero = any direction. */
            public float3 Direction;
            /* Lanes to leave out. Optional. */
            public NativeHashSet<LaneKey>.ReadOnly Closed;
        }

        /* The nearest open lane, or a closed one if there is no other. */
        public static bool FindNearestOpenLane(ref ZoneGraphStorage storage, LaneSearch search, in NativeHashSet<LaneKey>.ReadOnly closed, out ZoneGraphLaneLocation location)
        {
            search.Closed = closed;
            if (FindNearestLane(ref storage, search, out location, out _)) return true;
            search.Closed = default;
            return !closed.IsEmpty && FindNearestLane(ref storage, search, out location, out _);
        }

        /*Point nearest to bounds.Center on any lane that passes the tag filter.*/
        public static bool FindNearestLane(ref ZoneGraphStorage storage, AABB bounds, ZoneGraphTagFilter tagFilter, ref ZoneGraphLaneLocation outLaneLocation, ref float outDistanceSqr) =>
            FindNearestLane(ref storage, new LaneSearch { Bounds = bounds, Filter = tagFilter }, out outLaneLocation, out outDistanceSqr);

        /*Of lanes at exactly the same distance, which is common where lanes meet, the one with the lowest index wins.*/
        public static bool FindNearestLane(ref ZoneGraphStorage storage, in LaneSearch search, out ZoneGraphLaneLocation outLaneLocation, out float outDistanceSqr)
        {
            var nearest = Nearest.None(search);
            float3 min = search.Bounds.Min, max = search.Bounds.Max, center = search.Bounds.Center;
            for (int i = 0; i < storage.ZoneTree.Length;)
            {
                ref var node = ref storage.ZoneTree[i];
                bool overlaps = math.all(node.Min <= max & node.Max >= min)
                                && math.distancesq(center, math.clamp(center, node.Min, node.Max)) <= nearest.DistanceSqr;
                if (overlaps && node.Zone >= 0)
                {
                    ref var zone = ref storage.Zones[node.Zone];
                    for (int lane = zone.LanesBegin; lane < zone.LanesEnd; lane++) SearchLane(ref storage, lane, search, ref nearest);
                }
                i = overlaps ? i + 1 : node.Skip;
            }
            return nearest.ToLocation(ref storage, out outLaneLocation, out outDistanceSqr);
        }

        /*The same for one lane only.*/
        public static bool FindNearestOnLane(ref ZoneGraphStorage storage, int lane, in LaneSearch search, out ZoneGraphLaneLocation outLaneLocation, out float outDistanceSqr)
        {
            var nearest = Nearest.None(search);
            SearchLane(ref storage, lane, search, ref nearest);
            return nearest.ToLocation(ref storage, out outLaneLocation, out outDistanceSqr);
        }

        private static void SearchLane(ref ZoneGraphStorage storage, int laneIndex, in LaneSearch search, ref Nearest nearest)
        {
            var lane = storage.Lanes[laneIndex];
            if (!search.Filter.Pass(lane.Tags)
                || !ZoneShapeUtilities.AreLaneTagsCompatible(search.OwnTags, storage.LaneOwnTags[laneIndex], storage.LaneConnectionMask)
                || (search.Closed.IsCreated && search.Closed.Contains(storage.LaneKeys[laneIndex]))) return;

            bool anyDirection = math.all(search.Direction == 0.0f);
            for (int i = lane.PointsBegin; i < lane.PointsEnd - 1; i++)
            {
                float3 start = storage.LanePoints[i], end = storage.LanePoints[i + 1];
                float t = ClosestTimeOnSegment(search.Bounds.Center, start, end);
                float3 position = math.lerp(start, end, t);
                float distanceSqr = math.distancesq(search.Bounds.Center, position);
                if (distanceSqr > nearest.DistanceSqr || (distanceSqr == nearest.DistanceSqr && (nearest.Lane < 0 || nearest.Lane <= laneIndex))
                    || !search.Bounds.Contains(position)) continue;
                if (!anyDirection && math.dot(math.normalizesafe(end - start), search.Direction) <= 0.5f) continue;
                nearest = new Nearest { DistanceSqr = distanceSqr, Lane = laneIndex, Segment = i, T = t, Position = position };
            }
        }

        private struct Nearest
        {
            public float DistanceSqr;
            public int Lane, Segment;
            public float T;
            public float3 Position;

            public static Nearest None(in LaneSearch search) => new Nearest { DistanceSqr = math.lengthsq(search.Bounds.Extents), Lane = -1 };

            public readonly bool ToLocation(ref ZoneGraphStorage storage, out ZoneGraphLaneLocation location, out float distanceSqr)
            {
                location = default;
                location.Reset();
                distanceSqr = 0f;
                if (Lane < 0) return false;
                distanceSqr = DistanceSqr;
                location = new ZoneGraphLaneLocation
                {
                    LaneHandle = new ZoneGraphLaneHandle(Lane, storage.DataHandle),
                    LaneSegment = Segment,
                    DistanceAlongLane = math.lerp(storage.LanePointProgressions[Segment], storage.LanePointProgressions[Segment + 1], T),
                    Position = Position,
                    Direction = math.normalizesafe(storage.LanePoints[Segment + 1] - storage.LanePoints[Segment]),
                    Tangent = math.normalizesafe(math.lerp(storage.LaneTangentVectors[Segment], storage.LaneTangentVectors[Segment + 1], T)),
                    Up = math.normalizesafe(math.lerp(storage.LaneUpVectors[Segment], storage.LaneUpVectors[Segment + 1], T)),
                };
                return true;
            }
        }

        /*Index of the lane with this key, or -1. Zones are sorted by road id and have few lanes.*/
        public static int FindLane(ref ZoneGraphStorage storage, in LaneKey key)
        {
            int low = 0, high = storage.Zones.Length - 1;
            while (low <= high)
            {
                int middle = (low + high) >> 1;
                ref var zone = ref storage.Zones[middle];
                if (zone.RoadId == key.Road)
                {
                    for (int lane = zone.LanesBegin; lane < zone.LanesEnd; lane++)
                    {
                        if (storage.LaneKeys[lane].Equals(key)) return lane;
                    }
                    return -1;
                }
                if (zone.RoadId < key.Road) low = middle + 1; else high = middle - 1;
            }
            return -1;
        }

        public static bool HasLink(ref ZoneGraphStorage storage, int fromLane, int toLane, ZoneLaneLinkType type)
        {
            var lane = storage.Lanes[fromLane];
            for (int i = lane.LinksBegin; i < lane.LinksEnd; i++)
            {
                if (storage.LaneLinks[i].DestinationLaneIndex == toLane && storage.LaneLinks[i].Type == type) return true;
            }
            return false;
        }
    }
}
