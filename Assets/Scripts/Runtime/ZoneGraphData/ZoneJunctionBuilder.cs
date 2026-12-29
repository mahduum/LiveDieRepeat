using System.Collections.Generic;
using Data;
using Unity.Collections;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Finds the lanes through a junction from its entries alone (port of TessellatePolygonShape and BuildLanesBetweenPoints with Bezier routing).
       Differences from Unreal: the entries are put in order here, and lanes without a connection tag go with all others. Burst compatible. */
    public static class ZoneJunctionBuilder
    {
        /* One lane of an entry that leads into the junction (source) or out of it (destination). */
        private struct Slot
        {
            public float3 Position, Forward, Up;
            public ZoneGraphTagMask Tags;
            public float Width;
            public uint LaneId;
            public int Index;
            /* Destination entry, as index in the list of destinations. */
            public int Destination;
            public ulong Profile;
            public ZoneLaneRestrictions Restrictions;
            public ushort Entry;
        }

        /* Smaller differences are rounding, as between the left and the right turn of a symmetrical crossing. */
        private const float SameScore = 1e-4f;

        private struct Candidate
        {
            public int Source, Destination;
        }

        public static RoadGeometry Build(in ZoneRoadSet.Road road, in NativeArray<ZoneRoadSet.Entry> unorderedEntries, in NativeArray<ZoneLaneDesc> lanes,
            in ZoneGraphBuildSettings settings, AllocatorManager.AllocatorHandle allocator)
        {
            var entries = Order(unorderedEntries);
            if (entries.Length < 2) return default;

            var work = new RoadWork(Allocator.Temp);
            var boundary = new NativeList<float3>(entries.Length * 2, Allocator.Temp);
            foreach (var entry in entries)
            {
                // clockwise, and the entries look inwards: first the right edge, then the left one
                float3 right = Right(entry) * (Width(entry, lanes) * 0.5f);
                boundary.Add(entry.Position + right);
                boundary.Add(entry.Position - right);
            }

            var outgoing = new NativeArray<int>(entries.Length, Allocator.Temp);
            var incoming = new NativeArray<int>(entries.Length, Allocator.Temp);
            for (int source = 0; source < entries.Length; source++)
            {
                for (int destination = 0; destination < entries.Length; destination++)
                {
                    if (source == destination || !CanConnect(entries[source], entries[destination], lanes, settings.LaneConnectionMask)) continue;
                    outgoing[source]++;
                    incoming[destination]++;
                }
            }
            for (int source = 0; source < entries.Length; source++) AppendLanesFrom(source, road, entries, lanes, outgoing, incoming, settings, ref work);

            if (work.Lanes.Length == 0) return default;
            ZoneShapeUtilities.AppendGeometricLinks(ref work, settings, settings.ConnectionTolerance);
            var zone = new ZoneData { RoadId = road.Id, Tags = road.Tags, Bounds = MinMaxAABB.Empty, LanesEnd = work.Lanes.Length, BoundaryPointsEnd = boundary.Length };
            foreach (var point in boundary) zone.Bounds.Encapsulate(point);
            foreach (var point in work.Points) zone.Bounds.Encapsulate(point);
            return new RoadGeometry(zone, work, boundary, allocator) { Type = road.Type };
        }

        private struct Ordered
        {
            public float Angle;
            public ZoneRoadSet.Entry Entry;
        }

        private struct OrderedComparer : IComparer<Ordered>
        {
            public int Compare(Ordered a, Ordered b) => a.Angle != b.Angle ? a.Angle.CompareTo(b.Angle) : a.Entry.Id.CompareTo(b.Entry.Id);
        }

        /* Clockwise seen from above, whatever order the entries were made in or dragged to: removing crossing lanes relies on it. */
        private static NativeArray<ZoneRoadSet.Entry> Order(in NativeArray<ZoneRoadSet.Entry> entries)
        {
            var ordered = new NativeList<Ordered>(entries.Length, Allocator.Temp);
            float3 center = float3.zero;
            foreach (var entry in entries) center += entry.Position / entries.Length;
            foreach (var entry in entries)
            {
                float3 forward = ZoneShapeUtilities.SafeDirection(entry.Forward, float3.zero);
                if (!math.all(math.isfinite(entry.Position)) || math.all(forward == 0f)) return new NativeArray<ZoneRoadSet.Entry>(0, Allocator.Temp); // broken input
                var valid = entry;
                valid.Forward = forward;
                float3 right = ZoneShapeUtilities.SafeDirection(math.cross(ZoneShapeUtilities.SafeDirection(entry.Up, math.up()), forward), math.right());
                valid.Up = math.cross(forward, right);
                float3 offset = entry.Position - center;
                ordered.Add(new Ordered { Angle = math.atan2(offset.x, offset.z), Entry = valid });
            }
            ordered.Sort(new OrderedComparer());
            var result = new NativeArray<ZoneRoadSet.Entry>(ordered.Length, Allocator.Temp);
            for (int i = 0; i < ordered.Length; i++) result[i] = ordered[i].Entry;
            return result;
        }

        private static float3 Right(in ZoneRoadSet.Entry entry) => math.cross(entry.Up, entry.Forward);

        private static float Width(in ZoneRoadSet.Entry entry, in NativeArray<ZoneLaneDesc> lanes)
        {
            float width = 0f;
            for (int i = entry.LanesBegin; i < entry.LanesEnd; i++) width += lanes[i]._width;
            return width;
        }

        private static bool CanConnect(in ZoneRoadSet.Entry source, in ZoneRoadSet.Entry destination, in NativeArray<ZoneLaneDesc> lanes, ZoneGraphTagMask mask)
        {
            for (int i = source.LanesBegin; i < source.LanesEnd; i++)
            {
                if (lanes[i]._direction != ZoneLaneDirection.Forward) continue;
                for (int k = destination.LanesBegin; k < destination.LanesEnd; k++)
                {
                    if (lanes[k]._direction == ZoneLaneDirection.Backward && ZoneShapeUtilities.AreLaneTagsCompatible(lanes[i]._tags, lanes[k]._tags, mask)) return true;
                }
            }
            return false;
        }

        /* Lanes of one direction, from the right edge to the left one as seen along Forward. */
        private static void AppendSlots(in ZoneRoadSet.Entry entry, in NativeArray<ZoneLaneDesc> lanes, ZoneLaneDirection direction, bool fromLeft, int destination,
            ZoneLaneRestrictions restrictions, NativeList<Slot> slots)
        {
            var own = lanes.GetSubArray(entry.LanesBegin, entry.LanesEnd - entry.LanesBegin);
            bool hasLaneIds = ZoneShapeUtilities.HasUniqueLaneIds(own);
            float halfWidth = Width(entry, lanes) * 0.5f, passed = 0f;
            float3 right = Right(entry);
            for (int i = 0; i < own.Length; i++)
            {
                int index = fromLeft ? own.Length - 1 - i : i;
                var lane = own[index];
                float offset = halfWidth - passed - lane._width * 0.5f;
                passed += lane._width;
                if (lane._direction != direction) continue;
                slots.Add(new Slot
                {
                    Position = entry.Position + right * (fromLeft ? -offset : offset), Forward = entry.Forward, Up = entry.Up, Tags = lane._tags, Width = lane._width,
                    LaneId = hasLaneIds ? lane._id : (uint)index, Index = slots.Length, Destination = destination, Profile = entry.ProfileId,
                    Restrictions = restrictions, Entry = entry.Id,
                });
            }
        }

        private static void AppendLanesFrom(int sourceIndex, in ZoneRoadSet.Road road, in NativeArray<ZoneRoadSet.Entry> entries, in NativeArray<ZoneLaneDesc> lanes,
            in NativeArray<int> outgoing, in NativeArray<int> incoming, in ZoneGraphBuildSettings settings, ref RoadWork work)
        {
            var source = entries[sourceIndex];
            float maxAngleCos = math.cos(math.radians(settings.LaneConnectionAngle)), turnCos = math.cos(math.radians(settings.TurnThresholdAngle));

            var sources = new NativeList<Slot>(Allocator.Temp);
            AppendSlots(source, lanes, ZoneLaneDirection.Forward, false, 0, default, sources);
            if (sources.Length == 0) return;

            // The others clockwise from the source, last one first and each from its left edge: then sources and destinations run in the same direction.
            var destinations = new NativeList<Slot>(Allocator.Temp);
            var ranges = new NativeList<int>(Allocator.Temp);
            int mainDestination = 0;
            float mainScore = 0f;
            for (int d = entries.Length - 2; d >= 0; d--)
            {
                int entryIndex = (sourceIndex + 1 + d) % entries.Length;
                var destination = entries[entryIndex];
                if (math.dot(source.Forward, -destination.Forward) < maxAngleCos) continue; // too sharp

                float3 edge = Right(destination) * (Width(destination, lanes) * 0.5f);
                float3 left = destination.Position - edge, rightEdge = destination.Position + edge;
                float3 closest = math.lerp(left, rightEdge, ZoneGraphQuery.ClosestTimeOnSegment(source.Position, left, rightEdge));
                float3 toDestination = ZoneShapeUtilities.SafeDirection(closest - source.Position, float3.zero);

                var restrictions = source.Restrictions
                    | settings.GetRestrictions(road.Tags, source.ProfileId, outgoing[sourceIndex], destination.ProfileId, incoming[entryIndex]);
                if (math.dot(source.Forward, toDestination) < turnCos)
                {
                    bool isLeft = math.dot(math.cross(source.Forward, source.Up), toDestination) > 0f;
                    if ((restrictions & (isLeft ? ZoneLaneRestrictions.NoLeftTurn : ZoneLaneRestrictions.NoRightTurn)) != 0) continue;
                }

                float score = ProfileScore(source.ProfileId, destination.ProfileId);
                if (math.abs(score - mainScore) < SameScore) score = math.dot(source.Forward, toDestination);
                if (score > mainScore + SameScore)
                {
                    mainScore = score;
                    mainDestination = d;
                }

                ranges.Add(destinations.Length);
                AppendSlots(destination, lanes, ZoneLaneDirection.Backward, true, d, restrictions, destinations);
            }
            ranges.Add(destinations.Length);

            var candidates = new NativeList<Candidate>(Allocator.Temp);
            AppendCandidates(sources, destinations, ranges, mainDestination, settings.LaneConnectionMask, candidates);
            RemoveCrossing(sources, destinations, candidates);
            RemoveSameDestination(sources, destinations, candidates);
            FillEmptyDestinations(sources, destinations, settings.LaneConnectionMask, candidates);
            candidates.Sort(new CandidateComparer());
            foreach (var candidate in candidates) AppendLane(road, sources[candidate.Source], destinations[candidate.Destination], settings, ref work);
        }

        private struct CandidateComparer : IComparer<Candidate>
        {
            public int Compare(Candidate a, Candidate b) => a.Source != b.Source ? a.Source.CompareTo(b.Source) : a.Destination.CompareTo(b.Destination);
        }

        /* Unreal's score by number of lanes always comes out as 0.75. */
        private static float ProfileScore(ulong a, ulong b) => a == b ? 1f : 0.75f;

        /* Tag by tag, so that cars and pedestrians are each spread over the lanes meant for them. */
        private static void AppendCandidates(in NativeList<Slot> sources, in NativeList<Slot> destinations, in NativeList<int> ranges, int mainDestination,
            ZoneGraphTagMask mask, NativeList<Candidate> candidates)
        {
            uint used = 0;
            foreach (var slot in sources) used |= slot.Tags.Mask;
            foreach (var slot in destinations) used |= slot.Tags.Mask;
            used &= mask.Mask;

            var from = new NativeList<Slot>(Allocator.Temp);
            var to = new NativeList<Slot>(Allocator.Temp);
            for (int r = 0; r < ranges.Length - 1; r++)
            {
                var range = destinations.AsArray().GetSubArray(ranges[r], ranges[r + 1] - ranges[r]);
                for (int bit = used == 0 ? 32 : 0; bit <= 32; bit++) // 32: no tags at all
                {
                    uint tag = bit < 32 ? 1u << bit : 0;
                    if (bit < 32 && (used & tag) == 0 || bit == 32 && used != 0) continue;
                    Select(sources.AsArray(), tag, mask, from);
                    Select(range, tag, mask, to);
                    if (from.Length > 0 && to.Length > 0) Distribute(from, to, mainDestination, candidates);
                }
            }
        }

        private static void Select(in NativeArray<Slot> slots, uint tag, ZoneGraphTagMask mask, NativeList<Slot> result)
        {
            result.Clear();
            foreach (var slot in slots)
            {
                uint tags = slot.Tags.Mask & mask.Mask;
                if (tags == 0 || (tags & tag) != 0) result.Add(slot);
            }
        }

        private static bool Has(ZoneLaneRestrictions restrictions, ZoneLaneRestrictions flag) => (restrictions & flag) != 0;

        /* Spreads the lanes of the source over the lanes of one destination. */
        private static void Distribute(in NativeList<Slot> from, in NativeList<Slot> to, int mainDestination, NativeList<Candidate> candidates)
        {
            var restrictions = to[0].Restrictions;
            bool isOneLane = Has(restrictions, ZoneLaneRestrictions.OneLanePerDestination);
            if (isOneLane && to[0].Destination != mainDestination)
            {
                AddOnce(candidates, from[IsOnRightSide(to, from) ? 0 : from.Length - 1], to[IsOnRightSide(from, to) ? to.Length - 1 : 0]);
                return;
            }
            if (Has(restrictions, ZoneLaneRestrictions.MergeLanesToOneDestinationLane))
            {
                var target = to[IsOnRightSide(from, to) ? to.Length - 1 : 0];
                foreach (var slot in from) AddOnce(candidates, slot, target);
                return;
            }
            if (from.Length < to.Length)
            {
                int first = FitRange((IsOnRightSide(from, to) ? to.Length - 1 : 0) - from.Length / 2, from.Length, to.Length);
                for (int i = 0; i < to.Length; i++)
                {
                    int source = i - first;
                    if (isOneLane && (source < 0 || source >= from.Length)) continue;
                    AddOnce(candidates, from[math.clamp(source, 0, from.Length - 1)], to[i]);
                }
            }
            else
            {
                int first = FitRange((IsOnRightSide(from, to) ? 0 : from.Length - 1) - to.Length / 2, to.Length, from.Length);
                for (int i = 0; i < from.Length; i++) AddOnce(candidates, from[i], to[math.clamp(i - first, 0, to.Length - 1)]);
            }
        }

        /* CalcDestinationSide. In a symmetrical crossing the value is 0 and in Unreal rounding decides, so the lanes there depend on which way
           the crossing is turned. Here that always counts as left. */
        private static bool IsOnRightSide(in NativeList<Slot> from, in NativeList<Slot> to)
        {
            float3 offset = to[0].Position + to[to.Length - 1].Position - (from[0].Position + from[from.Length - 1].Position);
            float3 forward = ZoneShapeUtilities.SafeDirection(from[0].Forward - to[0].Forward, float3.zero);
            return math.dot(math.cross(forward, from[0].Up), offset) < -0.01f;
        }

        private static int FitRange(int first, int count, int space) => math.min(math.max(0, first), space - count);

        private static void AddOnce(NativeList<Candidate> candidates, in Slot source, in Slot destination)
        {
            foreach (var candidate in candidates)
            {
                if (candidate.Source == source.Index && candidate.Destination == destination.Index) return;
            }
            candidates.Add(new Candidate { Source = source.Index, Destination = destination.Index });
        }

        /* Whether the first one is to be kept: same profile first, then the straighter one. */
        private static bool IsBetter(in Candidate a, in Candidate b, in NativeList<Slot> sources, in NativeList<Slot> destinations)
        {
            Slot fromA = sources[a.Source], toA = destinations[a.Destination], fromB = sources[b.Source], toB = destinations[b.Destination];
            float scoreA = ProfileScore(fromA.Profile, toA.Profile), scoreB = ProfileScore(fromB.Profile, toB.Profile);
            if (scoreA == scoreB)
            {
                scoreA = math.dot(fromA.Forward, ZoneShapeUtilities.SafeDirection(toA.Position - fromA.Position, float3.zero));
                scoreB = math.dot(fromB.Forward, ZoneShapeUtilities.SafeDirection(toB.Position - fromB.Position, float3.zero));
            }
            return scoreA > scoreB + SameScore; // else the later one, which is further to the left
        }

        /* Lanes to one destination do not see those to the others, for example when four lanes split into two roads. */
        private static void RemoveCrossing(in NativeList<Slot> sources, in NativeList<Slot> destinations, NativeList<Candidate> candidates)
        {
            for (int i = 0; i < candidates.Length - 1; i++)
            {
                for (int k = i + 1; k < candidates.Length; k++)
                {
                    Candidate a = candidates[i], b = candidates[k];
                    if ((a.Source - b.Source) * (a.Destination - b.Destination) >= 0) continue;
                    candidates.RemoveAt(IsBetter(a, b, sources, destinations) ? k : i);
                    i--;
                    break;
                }
            }
        }

        /* Fewer lanes that end in the same one, as long as every lane keeps a connection. */
        private static void RemoveSameDestination(in NativeList<Slot> sources, in NativeList<Slot> destinations, NativeList<Candidate> candidates)
        {
            var fromCount = new NativeArray<int>(sources.Length, Allocator.Temp);
            var toCount = new NativeArray<int>(destinations.Length, Allocator.Temp);
            foreach (var candidate in candidates)
            {
                fromCount[candidate.Source]++;
                toCount[candidate.Destination]++;
            }
            for (int i = 0; i < candidates.Length - 1; i++)
            {
                for (int k = i + 1; k < candidates.Length; k++)
                {
                    Candidate a = candidates[i], b = candidates[k];
                    if (a.Destination != b.Destination || (fromCount[a.Source] == 1 && fromCount[b.Source] == 1) || toCount[a.Destination] == 1) continue;
                    bool keepsFirst = fromCount[a.Source] == 1 || (fromCount[b.Source] != 1 && IsBetter(a, b, sources, destinations));
                    var removed = keepsFirst ? b : a;
                    fromCount[removed.Source]--;
                    toCount[removed.Destination]--;
                    candidates.RemoveAt(keepsFirst ? k : i);
                    i--;
                    break;
                }
            }
        }

        /* Lanes that lost their connection get one from the source of their neighbour. */
        private static void FillEmptyDestinations(in NativeList<Slot> sources, in NativeList<Slot> destinations, ZoneGraphTagMask mask, NativeList<Candidate> candidates)
        {
            var isConnected = new NativeArray<bool>(destinations.Length, Allocator.Temp);
            foreach (var candidate in candidates) isConnected[candidate.Destination] = true;
            for (int i = 0; i < destinations.Length; i++)
            {
                var slot = destinations[i];
                if (isConnected[i] || Has(slot.Restrictions, ZoneLaneRestrictions.MergeLanesToOneDestinationLane | ZoneLaneRestrictions.OneLanePerDestination)) continue;
                int nearest = -1, nearestOffset = int.MaxValue;
                foreach (var candidate in candidates)
                {
                    if (destinations[candidate.Destination].Destination != slot.Destination
                        || !ZoneShapeUtilities.AreLaneTagsCompatible(sources[candidate.Source].Tags, slot.Tags, mask)) continue;
                    int offset = math.abs(candidate.Destination - i);
                    if (offset >= nearestOffset) continue;
                    nearestOffset = offset;
                    nearest = candidate.Source;
                }
                if (nearest >= 0) candidates.Add(new Candidate { Source = nearest, Destination = i });
            }
        }

        private static void AppendLane(in ZoneRoadSet.Road road, in Slot from, in Slot to, in ZoneGraphBuildSettings settings, ref RoadWork work)
        {
            float length = math.distance(from.Position, to.Position);
            if (length < ZoneShapeUtilities.MinPathLength) return;
            var ends = new NativeArray<ZoneRoadPoint>(2, Allocator.Temp);
            ends[0] = new ZoneRoadPoint { Position = from.Position, HandleOut = from.Forward * (length / 3f), Up = from.Up };
            ends[1] = new ZoneRoadPoint { Position = to.Position, HandleIn = to.Forward * (length / 3f), Up = to.Up };
            var path = new NativeList<ZoneShapePoint>(Allocator.Temp);
            if (!ZoneShapeUtilities.SamplePath(ends, false, 0f, settings.TessellationTolerance, path)) return;

            // the tags both lanes have, or those of the one that has any
            uint mask = settings.LaneConnectionMask.Mask, fromTags = from.Tags.Mask & mask, toTags = to.Tags.Mask & mask;
            var tags = new ZoneGraphTagMask((fromTags == 0 ? toTags : toTags == 0 ? fromTags : fromTags & toTags) | (from.Tags.Mask & ~mask));
            var kept = new NativeList<int>(Allocator.Temp);
            ZoneShapeUtilities.AppendLane(path.AsArray(), from.Width, tags, road.Tags, settings.LaneSimplificationTolerance, kept, ref work);
            work.Keys.Add(new LaneKey { Road = road.Id, StartEntry = from.Entry, EndEntry = to.Entry, Ordinal = (from.LaneId << 16) | (to.LaneId & 0xffff) });
        }
    }
}
