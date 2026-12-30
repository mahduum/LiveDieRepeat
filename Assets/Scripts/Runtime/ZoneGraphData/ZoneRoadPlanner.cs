using System;
using System.Collections.Generic;
using Data;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Finds out how a road that the player draws can be connected, and works out everything that building it would change. Nothing in the game changes
       before ApplyPlan. Designer roads and player roads are treated alike. Main thread only.
       Use: CollectNearbyRoads around the drawing, then FindConnections and MakePlan as often as needed. Collect again in the next frame. */
    public sealed partial class ZoneRoadPlanner : IDisposable
    {
        /* Roads that meet at a smaller angle would lie on top of each other (degrees). */
        private const float MinAngle = 20f;
        /* Shorter pieces are not made (m). */
        private const float MinPiece = 1f;
        /* The limit is met exactly by some roads; stay clear of rounding (degrees). */
        private const float AngleMargin = 0.5f;

        private sealed class Road
        {
            public Entity Entity;
            public ZoneRoad Data;
            public ZoneRoadPoint[] Points;
            public ZoneJunctionEntry[] Entries;
            /* Roads only. */
            public ZoneRoadPath Path;
            public float Width;
            /* Junctions only. */
            public float3 Centre;
            public float Radius;

            public bool IsLine => Path != null;
            public float3 GetEnd(bool atStart) => Points[atStart ? 0 : Points.Length - 1].Position;
        }

        private readonly World _world;
        private readonly List<Road> _roads = new List<Road>();
        private readonly Dictionary<ulong, Road> _roadOfId = new Dictionary<ulong, Road>();
        private float _snapDistance, _turnAngle;

        public ZoneConnectOptions Options = ZoneConnectOptions.Default;

        public ZoneRoadPlanner(World world) => _world = world;

        #region Roads nearby

        /* Copies the roads near these places. Everything else works on the copies. */
        public void CollectNearbyRoads(List<float3> places)
        {
            _roads.Clear();
            _roadOfId.Clear();
            var box = MinMaxAABB.Empty;
            foreach (var place in places) box.Encapsulate(place);
            // curves may leave the box of the places they go through, and junctions reach beyond the roads they cut
            float margin = Options.MaxDistance * ZoneConnectionChoice.KeepFactor + 30f + 0.35f * math.length(box.Max - box.Min);
            box.Min -= margin;
            box.Max += margin;

            var entities = _world.EntityManager;
            var settings = ZoneGraphRoads.GetSettings(_world);
            _snapDistance = math.max(settings.SnapDistance, 0.05f);
            _turnAngle = settings.LaneConnectionAngle - AngleMargin;
            entities.CompleteDependencyBeforeRO<ZoneRoad>();
            entities.CompleteDependencyBeforeRO<ZoneRoadPoint>();
            entities.CompleteDependencyBeforeRO<ZoneJunctionEntry>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(entities);
            using var found = new NativeList<Entity>(Allocator.TempJob);
            new FindRoadsJob
            {
                EntityHandle = entities.GetEntityTypeHandle(), RoadHandle = entities.GetComponentTypeHandle<ZoneRoad>(true), PointHandle = entities.GetBufferTypeHandle<ZoneRoadPoint>(true),
                EntryHandle = entities.GetBufferTypeHandle<ZoneJunctionEntry>(true), RuntimeHandle = entities.GetComponentTypeHandle<ZoneRuntimeRoad>(true),
                Replaced = ZoneGraphRoads.GetRegistry(entities).Replaced, Min = box.Min, Max = box.Max, Result = found,
            }.Run(query);

            foreach (var entity in found)
            {
                var data = entities.GetComponentData<ZoneRoad>(entity);
                var points = entities.GetBuffer<ZoneRoadPoint>(entity, true).AsNativeArray();
                var road = new Road { Entity = entity, Data = data, Points = points.ToArray() };
                if (data.Type == ZoneShapeType.Junction)
                {
                    road.Entries = entities.HasBuffer<ZoneJunctionEntry>(entity) ? entities.GetBuffer<ZoneJunctionEntry>(entity, true).AsNativeArray().ToArray() : Array.Empty<ZoneJunctionEntry>();
                    foreach (var entry in road.Entries) road.Centre += entry.Position / road.Entries.Length;
                    foreach (var entry in road.Entries) road.Radius = math.max(road.Radius, math.distance(entry.Position, road.Centre));
                }
                else if (data.Type == ZoneShapeType.Spline)
                {
                    if (points.Length < 2 || !data.Profile.IsCreated) continue;
                    road.Path = new ZoneRoadPath(points, data.IsClosed);
                    road.Width = GetWidth(data.Profile);
                    if (!(road.Path.Length > 0f)) continue;
                }
                if (_roadOfId.TryAdd(data.Id, road)) _roads.Add(road);
            }
            _roads.Sort((a, b) => a.Data.Id.CompareTo(b.Data.Id)); // the same result whatever the chunk order
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct FindRoadsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle EntityHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRoad> RoadHandle;
            [ReadOnly] public BufferTypeHandle<ZoneRoadPoint> PointHandle;
            [ReadOnly] public BufferTypeHandle<ZoneJunctionEntry> EntryHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRuntimeRoad> RuntimeHandle;
            [ReadOnly] public NativeHashSet<ulong> Replaced;
            public float3 Min, Max;
            public NativeList<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var entities = chunk.GetNativeArray(EntityHandle);
                var roads = chunk.GetNativeArray(ref RoadHandle);
                var points = chunk.GetBufferAccessor(ref PointHandle);
                bool hasEntries = chunk.Has(ref EntryHandle), isRuntime = chunk.Has(ref RuntimeHandle);
                var entries = hasEntries ? chunk.GetBufferAccessor(ref EntryHandle) : default;
                for (int i = 0; i < chunk.Count; i++)
                {
                    if (roads[i].Id == 0 || (!isRuntime && Replaced.Contains(roads[i].Id))) continue;
                    var box = MinMaxAABB.Empty;
                    foreach (var point in points[i].AsNativeArray())
                    {
                        // a curve lies within its control points
                        box.Encapsulate(point.Position);
                        box.Encapsulate(point.Position + point.HandleIn);
                        box.Encapsulate(point.Position + point.HandleOut);
                    }
                    if (hasEntries) foreach (var entry in entries[i].AsNativeArray()) box.Encapsulate(entry.Position);
                    if (math.all(box.Min <= Max) && math.all(box.Max >= Min)) Result.Add(entities[i]);
                }
            }
        }

        private static float GetWidth(BlobAssetReference<LaneProfileBlobAsset> profile)
        {
            ref var lanes = ref profile.Value.LaneDescriptions;
            float width = 0f;
            for (int i = 0; i < lanes.Length; i++) width += lanes[i]._width;
            return width;
        }

        #endregion

        #region Options

        /* All ways to connect an end of a new road at this place, best first and without `None`. Whether they are possible depends on the drawing, see MakePlan.
           `newRoadStarts`: whether it is the start of the new road, which matters for profiles that are not the same from both sides. */
        public void FindConnections(float3 position, bool newRoadStarts, BlobAssetReference<LaneProfileBlobAsset> profile, List<ZoneConnection> result)
        {
            result.Clear();
            float maxDistance = Options.MaxDistance * ZoneConnectionChoice.KeepFactor;
            foreach (var road in _roads)
            {
                if (road.Data.Type == ZoneShapeType.Junction) FindAtJunction(road, position, newRoadStarts, profile, maxDistance, result);
                else if (road.IsLine)
                {
                    if (!road.Data.IsClosed)
                    {
                        FindAtEnd(road, true, position, newRoadStarts, profile, maxDistance, result);
                        FindAtEnd(road, false, position, newRoadStarts, profile, maxDistance, result);
                    }
                    FindPassesAlongRoad(road, position, maxDistance, result);
                }
            }
            result.Sort((a, b) =>
            {
                int order = a.Score.CompareTo(b.Score);
                if (order == 0) order = a.Type.CompareTo(b.Type);
                if (order == 0) order = a.Road.CompareTo(b.Road);
                if (order == 0) order = b.AtStart.CompareTo(a.AtStart);
                return order != 0 ? order : a.Along.CompareTo(b.Along);
            });
        }

        // Ends, openings and junctions count as nearer by the width of their road: the road itself is always at least as near as its end.

        private void FindAtJunction(Road junction, float3 position, bool newRoadStarts, BlobAssetReference<LaneProfileBlobAsset> profile, float maxDistance, List<ZoneConnection> result)
        {
            if (junction.Entries.Length == 0) return;
            float nearest = math.distance(junction.Centre, position), width = 0f;
            foreach (var entry in junction.Entries)
            {
                float distance = math.distance(entry.Position, position), entryWidth = entry.Profile.IsCreated ? GetWidth(entry.Profile) : 0f;
                nearest = math.min(nearest, distance);
                width = math.max(width, entryWidth);
                if (distance > maxDistance || !IsUnusedOpening(entry) || !HaveSameLanes(profile, entry.Profile, newRoadStarts != entry.ReverseProfile)) continue;
                result.Add(new ZoneConnection
                {
                    Type = ZoneConnectionType.Opening, Road = junction.Data.Id, Entry = entry.Id, Position = entry.Position, Distance = distance, Score = distance - entryWidth - 0.5f,
                });
            }
            if (nearest > maxDistance) return;
            result.Add(new ZoneConnection
            {
                Type = ZoneConnectionType.Junction, Road = junction.Data.Id, Position = junction.Centre, Distance = nearest, Score = nearest - width,
            });
        }

        private void FindAtEnd(Road road, bool atStart, float3 position, bool newRoadStarts, BlobAssetReference<LaneProfileBlobAsset> profile, float maxDistance, List<ZoneConnection> result)
        {
            float3 place = road.GetEnd(atStart);
            float distance = math.distance(place, position);
            if (distance > maxDistance || IsAtJunction(road, atStart)) return;
            var ends = GetLooseEnds(place);
            if (ends.Count == 0 || ends[0].road != road || ends[0].atStart != atStart) return; // several ends at one place are one option
            var option = new ZoneConnection { Road = road.Data.Id, AtStart = atStart, Position = place, Distance = distance };
            if (ends.Count == 1 && HaveSameLanes(profile, road.Data.Profile, newRoadStarts == atStart))
            {
                option.Type = ZoneConnectionType.Continue;
                option.Score = distance - road.Width - 0.5f;
                result.Add(option);
            }
            option.Type = ZoneConnectionType.RoadEnd;
            option.Score = distance - road.Width;
            result.Add(option);
        }

        /* One option for each time the road passes by. */
        private static void FindPassesAlongRoad(Road road, float3 position, float maxDistance, List<ZoneConnection> result)
        {
            var path = road.Path;
            if (math.any(position < path.Bounds.Min - maxDistance) || math.any(position > path.Bounds.Max + maxDistance)) return;
            float bestDistance = float.MaxValue, bestAlong = 0f;
            float3 bestPosition = default;
            int first = result.Count;
            for (int i = 0; i < path.Positions.Length; i++)
            {
                float distance = float.MaxValue, along = 0f;
                float3 closest = default;
                if (i < path.Positions.Length - 1)
                {
                    float3 a = path.Positions[i], b = path.Positions[i + 1];
                    float t = ZoneGraphQuery.ClosestTimeOnSegment(position, a, b);
                    closest = math.lerp(a, b, t);
                    distance = math.distance(closest, position);
                    along = math.lerp(path.Distances[i], path.Distances[i + 1], t);
                }
                if (distance <= maxDistance)
                {
                    if (distance >= bestDistance) continue;
                    bestDistance = distance;
                    bestAlong = along;
                    bestPosition = closest;
                    continue;
                }
                if (bestDistance == float.MaxValue) continue;
                Add();
                bestDistance = float.MaxValue;
            }
            // a ring that passes by at its seam was found at both ends
            if (!road.Data.IsClosed || result.Count - first < 2) return;
            var last = result[result.Count - 1];
            var start = result[first];
            if (path.Length - last.Along + start.Along > 2f * maxDistance) return;
            result.RemoveAt(last.Distance < start.Distance ? first : result.Count - 1);

            void Add()
            {
                // so close to a loose end the end itself is the option
                if (!road.Data.IsClosed && (bestAlong < road.Width * 0.5f || path.Length - bestAlong < road.Width * 0.5f)) return;
                result.Add(new ZoneConnection
                {
                    Type = ZoneConnectionType.RoadMiddle, Road = road.Data.Id, Along = bestAlong, Position = bestPosition, Distance = bestDistance, Score = bestDistance,
                });
            }
        }

        /* The nearest road, for removing it. */
        public bool FindNearestRoad(float3 position, float maxDistance, out ulong road, out float along)
        {
            var found = new List<ZoneConnection>();
            foreach (var candidate in _roads)
            {
                if (candidate.IsLine) FindNearestPlaceOnRoad(candidate, position, maxDistance, found);
            }
            found.Sort((a, b) => a.Distance != b.Distance ? a.Distance.CompareTo(b.Distance) : a.Road.CompareTo(b.Road));
            road = found.Count > 0 ? found[0].Road : 0;
            along = found.Count > 0 ? found[0].Along : 0f;
            return found.Count > 0;
        }

        private static void FindNearestPlaceOnRoad(Road road, float3 position, float maxDistance, List<ZoneConnection> result)
        {
            var path = road.Path;
            var best = new ZoneConnection { Distance = float.MaxValue };
            for (int i = 0; i < path.Positions.Length - 1; i++)
            {
                float t = ZoneGraphQuery.ClosestTimeOnSegment(position, path.Positions[i], path.Positions[i + 1]);
                float distance = math.distance(math.lerp(path.Positions[i], path.Positions[i + 1], t), position);
                if (distance >= best.Distance) continue;
                best = new ZoneConnection { Road = road.Data.Id, Distance = distance, Along = math.lerp(path.Distances[i], path.Distances[i + 1], t) };
            }
            if (best.Distance <= maxDistance) result.Add(best);
        }

        public Entity GetEntity(ulong road) => _roadOfId.TryGetValue(road, out var found) ? found.Entity : Entity.Null;

        /* Distance from the start of one certain road that is nearest to the position. */
        public bool TryGetDistanceAlongRoad(ulong road, float3 position, out float along)
        {
            along = 0f;
            if (!_roadOfId.TryGetValue(road, out var found) || !found.IsLine) return false;
            var nearest = new List<ZoneConnection>();
            FindNearestPlaceOnRoad(found, position, float.MaxValue, nearest);
            if (nearest.Count == 0) return false;
            along = nearest[0].Along;
            return true;
        }

        /* An entry that no road uses, and none lies at. */
        private bool IsUnusedOpening(in ZoneJunctionEntry entry)
        {
            if (entry.RoadId != 0 || !entry.Profile.IsCreated) return false;
            foreach (var road in _roads)
            {
                if (!road.IsLine || road.Data.IsClosed) continue;
                if (IsEntryAtRoadEnd(entry, road, true) || IsEntryAtRoadEnd(entry, road, false)) return false;
            }
            return true;
        }

        private bool IsEntryAtRoadEnd(in ZoneJunctionEntry entry, Road road, bool atStart) => math.distance(entry.Position, road.GetEnd(atStart)) < math.max(_snapDistance, 0.25f)
            && math.dot(math.normalizesafe(entry.Forward), GetOutward(road.Points, atStart)) > 0.7f; // as in ZoneGraphRoads.FindEnd

        private bool IsAtJunction(Road road, bool atStart) => FindJunctionAtRoadEnd(road, atStart) != null || IsAtHandDrawnJunction(road, atStart);

        private bool IsEntryOfRoadEnd(in ZoneJunctionEntry entry, Road road, bool atStart) =>
            entry.RoadId != 0 ? entry.RoadId == road.Data.Id && entry.AtRoadStart == atStart : !road.Data.IsClosed && IsEntryAtRoadEnd(entry, road, atStart);

        private Road FindJunctionAtRoadEnd(Road road, bool atStart)
        {
            foreach (var other in _roads)
            {
                if (other.Entries == null) continue;
                foreach (var entry in other.Entries)
                {
                    if (IsEntryOfRoadEnd(entry, road, atStart)) return other;
                }
            }
            return null;
        }

        private bool IsAtHandDrawnJunction(Road road, bool atStart)
        {
            foreach (var other in _roads)
            {
                if (other.Data.Type == ZoneShapeType.Polygon)
                {
                    // hand-drawn junctions are linked where their paths touch the lanes
                    for (int i = 0; i < other.Points.Length; i++)
                    {
                        bool isEnd = i == 0 || i == other.Points.Length - 1 || other.Points[i].Path != other.Points[i - 1].Path || other.Points[i].Path != other.Points[i + 1].Path;
                        if (isEnd && math.distance(other.Points[i].Position, road.GetEnd(atStart)) < road.Width * 0.5f + ZoneGraphBuildSettings.HandDrawnTolerance) return true;
                    }
                }
            }
            return false;
        }

        /* Ends that are at one place and in no junction. All of them have to come into a junction that is made there. */
        private List<(Road road, bool atStart)> GetLooseEnds(float3 place)
        {
            var result = new List<(Road, bool)>();
            foreach (var road in _roads)
            {
                if (!road.IsLine || road.Data.IsClosed) continue;
                foreach (bool atStart in stackalloc[] { true, false })
                {
                    if (math.distance(road.GetEnd(atStart), place) <= _snapDistance && !IsAtJunction(road, atStart)) result.Add((road, atStart));
                }
            }
            return result;
        }

        /* Whether snapping would join the lanes, see ZoneRoadSnapping. Lane ids do not count. */
        private static bool HaveSameLanes(BlobAssetReference<LaneProfileBlobAsset> a, BlobAssetReference<LaneProfileBlobAsset> b, bool isReversed)
        {
            if (!a.IsCreated || !b.IsCreated) return false;
            ref var lanes = ref a.Value.LaneDescriptions;
            ref var others = ref b.Value.LaneDescriptions;
            if (lanes.Length != others.Length) return false;
            for (int i = 0; i < lanes.Length; i++)
            {
                var other = isReversed ? ZoneRoadSet.Mirror(others[others.Length - 1 - i]) : others[i];
                if (math.abs(lanes[i]._width - other._width) > 0.001f || lanes[i]._direction != other._direction || lanes[i]._tags.Mask != other._tags.Mask) return false;
            }
            return true;
        }

        /* Direction in which the road leaves through its end. */
        private static float3 GetOutward(ZoneRoadPoint[] points, bool atStart)
        {
            using var native = new NativeArray<ZoneRoadPoint>(points, Allocator.Temp);
            float3 direction = ZoneShapeUtilities.GetEndDirection(native, atStart);
            return atStart ? -direction : direction;
        }

        #endregion

        #region Plan

        /* A road that gets cut or shortened, or the new one. */
        private sealed class RoadChange
        {
            /* Null for the new road. */
            public Road Road;
            public ZoneRoad Data;
            public ZoneRoadPoint[] Points;
            public ZoneRoadPath Path;
            public float Width;
            public readonly List<(float along, JunctionChange node)> Cuts = new List<(float, JunctionChange)>();
            public JunctionChange StartNode, EndNode;
            /* Room for a wider road at a junction that is there already (m). */
            public float ShortenStart, ShortenEnd;
            public AddedLane Lane;

            /* Results. */
            public readonly List<ZoneRoadPoint[]> Pieces = new List<ZoneRoadPoint[]>();
            /* Calls of ZoneGraphRoads.Split that give the pieces, and the piece each one splits off (-1: only opens a ring). */
            public readonly List<(int curve, float t, float setback, int piece)> Splits = new List<(int, float, float, int)>();
            public ulong[] PreviewIds;

            public BlobAssetReference<LaneProfileBlobAsset> GetProfile(int piece) => Lane != null && Lane.Piece == piece ? Lane.Profile : Data.Profile;
            public float GetWidth(int piece) => Lane != null && Lane.Piece == piece ? Width + Lane.Width : Width;
            /* The end at a new junction, or at one where only the entries move. */
            public float GetSetback(bool atStart)
            {
                var node = atStart ? StartNode : EndNode;
                return node.MovesEntries ? atStart ? ShortenStart : ShortenEnd : node.Setback;
            }
            public bool HasNewPoints(int piece) => StartNode != null && piece == 0 || EndNode != null && piece == Pieces.Count - 1 || Lane != null && Lane.Piece == piece;
        }

        private sealed class JunctionChange
        {
            /* Not null if the junction is there already. */
            public Road Junction;
            public float3 Position;
            /* Directions away from the junction. */
            public readonly List<(float3 direction, float width)> Arms = new List<(float3, float)>();
            public float Setback, MinSetback;
            /* The roads in Ends are at the junction already; only their ends change. */
            public bool MovesEntries;
            public readonly List<(RoadChange part, int piece, bool atStart)> Ends = new List<(RoadChange, int, bool)>();
            public bool IsCrossing;
        }

        /* Everything that building a drawing changes. */
        public sealed class Plan
        {
            public ZoneRoadProblem Problem { get; internal set; }
            /* Where the problem is. */
            public float3 ProblemPosition { get; internal set; }
            public bool IsPossible => Problem == ZoneRoadProblem.None;
            /* Number of roads that are crossed with a junction. */
            public int CrossingCount { get; internal set; }

            internal readonly List<object> Parts = new List<object>(), Nodes = new List<object>();
            internal ZoneConnection Start, End;
            /* Existing roads get wider; there is no new road. */
            public bool AddsLane { get; internal set; }
            /* Ids of the roads and junctions in the preview that are new or changed. */
            public readonly HashSet<ulong> PreviewIds = new HashSet<ulong>();
            /* Of those, the new road and the junctions: what the player should see as the change. */
            public readonly HashSet<ulong> HighlightIds = new HashSet<ulong>();

            internal Plan Fail(ZoneRoadProblem problem, float3 position)
            {
                Problem = problem;
                ProblemPosition = position;
                return this;
            }
        }

        public Plan MakePlan(in ZoneRoadDrawing drawing)
        {
            if (drawing.End.Type == ZoneConnectionType.AddLane) return MakeLanePlan(drawing);
            var plan = new Plan { Start = drawing.Start, End = drawing.End };
            int count = drawing.Positions.Count;
            if (count < 2) return plan.Fail(ZoneRoadProblem.TooShort, count > 0 ? drawing.Positions[0] : default);
            if (IsSameConnection(drawing.Start, drawing.End)) return plan.Fail(ZoneRoadProblem.SameConnection, drawing.End.Position);
            var positions = drawing.Positions.ToArray();
            if (!TryMoveEndToConnection(drawing.Start, ref positions[0]) || !TryMoveEndToConnection(drawing.End, ref positions[count - 1])) return plan.Fail(ZoneRoadProblem.Gone, positions[0]);
            for (int i = 1; i < count; i++)
            {
                if (math.distance(positions[i - 1], positions[i]) < MinPiece) return plan.Fail(ZoneRoadProblem.TooShort, positions[i]);
            }

            var road = new RoadChange { Points = MakeSmoothPoints(positions), Width = GetWidth(drawing.Profile), Data = new ZoneRoad { Profile = drawing.Profile, Tags = drawing.Tags } };
            var parts = new List<RoadChange> { road };
            var nodes = new List<JunctionChange>();

            // Continue and Opening only turn the end of the new road; the others make or change a junction
            var problem = AlignEndWithConnection(road.Points, true, drawing.Start);
            if (problem != ZoneRoadProblem.None) return plan.Fail(problem, positions[0]);
            problem = AlignEndWithConnection(road.Points, false, drawing.End);
            if (problem != ZoneRoadProblem.None) return plan.Fail(problem, positions[count - 1]);
            foreach (bool atStart in stackalloc[] { true, false })
            {
                problem = AddEndJunction(atStart ? drawing.Start : drawing.End, atStart, road, parts, nodes);
                if (problem != ZoneRoadProblem.None) return plan.Fail(problem, positions[atStart ? 0 : count - 1]);
            }
            using (var points = new NativeArray<ZoneRoadPoint>(road.Points, Allocator.Temp)) road.Path = new ZoneRoadPath(points, false);

            if (drawing.ConnectCrossings)
            {
                foreach (var node in nodes)
                {
                    if (TryUpdateSetback(node, 0f)) continue;
                    return plan.Fail(ZoneRoadProblem.AngleTooSmall, node.Position);
                }
                problem = AddCrossings(drawing, road, parts, nodes, out float3 place);
                if (problem != ZoneRoadProblem.None) return plan.Fail(problem, place);
            }

            // First with the corners that were asked for, then with smaller ones
            foreach (float scale in stackalloc[] { 1f, 0.5f, 0f })
            {
                problem = ZoneRoadProblem.None;
                float3 place = default;
                foreach (var node in nodes)
                {
                    if (TryUpdateSetback(node, Options.CornerRadius * scale)) continue;
                    return plan.Fail(ZoneRoadProblem.AngleTooSmall, node.Position);
                }
                foreach (var node in nodes) node.Ends.Clear();
                foreach (var part in parts)
                {
                    problem = CutIntoPieces(part, out place);
                    if (problem != ZoneRoadProblem.None) break;
                }
                if (problem == ZoneRoadProblem.None) break;
                plan.Fail(problem, place);
            }
            if (problem != ZoneRoadProblem.None) return plan;
            plan.Fail(ZoneRoadProblem.None, default);

            foreach (var node in nodes)
            {
                if (!CanTurn(node, road)) return plan.Fail(ZoneRoadProblem.TurnTooSharp, node.Position);
                if (node.IsCrossing) plan.CrossingCount++;
            }
            if (!drawing.IgnoreOverlaps && FindOverlap(parts, !drawing.ConnectCrossings, out var overlap)) return plan.Fail(ZoneRoadProblem.Overlap, overlap);
            plan.Parts.AddRange(parts);
            plan.Nodes.AddRange(nodes);
            return plan;
        }

        /* Two places in the middle of one road are fine. */
        private static bool IsSameConnection(in ZoneConnection a, in ZoneConnection b)
        {
            if (a.Type == ZoneConnectionType.None || a.Type != b.Type || a.Road != b.Road) return false;
            return a.Type switch
            {
                ZoneConnectionType.RoadMiddle => false,
                ZoneConnectionType.Opening => a.Entry == b.Entry,
                ZoneConnectionType.Junction => true,
                _ => a.AtStart == b.AtStart,
            };
        }

        private bool TryMoveEndToConnection(in ZoneConnection connection, ref float3 position)
        {
            if (connection.Type == ZoneConnectionType.None) return true;
            if (!_roadOfId.TryGetValue(connection.Road, out var road)) return false;
            bool isJunction = connection.Type == ZoneConnectionType.Junction || connection.Type == ZoneConnectionType.Opening;
            if (isJunction ? road.Entries == null || road.Entries.Length == 0 : !road.IsLine) return false;
            switch (connection.Type)
            {
                case ZoneConnectionType.Junction:
                    position = road.Centre;
                    return true;
                case ZoneConnectionType.Opening:
                    int entry = Array.FindIndex(road.Entries, HasEntryId(connection.Entry));
                    if (entry < 0 || !IsUnusedOpening(road.Entries[entry])) return false;
                    position = road.Entries[entry].Position;
                    return true;
                case ZoneConnectionType.RoadMiddle:
                    position = road.Path.GetPosition(connection.Along);
                    return true;
                default:
                    if (road.Data.IsClosed || IsAtJunction(road, connection.AtStart)) return false;
                    position = road.GetEnd(connection.AtStart);
                    return true;
            }
        }

        private static Predicate<ZoneJunctionEntry> HasEntryId(ushort id) => entry => entry.Id == id;

        /* A smooth curve through all places. Two places give a straight line. */
        internal static ZoneRoadPoint[] MakeSmoothPoints(float3[] positions)
        {
            var points = new ZoneRoadPoint[positions.Length];
            int last = positions.Length - 1;
            for (int i = 0; i <= last; i++) points[i] = new ZoneRoadPoint { Position = positions[i], Up = math.up() };
            if (last < 2) return points;
            for (int i = 1; i < last; i++)
            {
                float3 direction = ZoneShapeUtilities.SafeDirection(positions[i + 1] - positions[i - 1], float3.zero);
                points[i].HandleIn = -direction * math.distance(positions[i - 1], positions[i]) / 3f;
                points[i].HandleOut = direction * math.distance(positions[i], positions[i + 1]) / 3f;
            }
            points[0].HandleOut = (points[1].Position + points[1].HandleIn - points[0].Position) * 0.5f;
            points[last].HandleIn = (points[last - 1].Position + points[last - 1].HandleOut - points[last].Position) * 0.5f;
            return points;
        }

        private ZoneRoadProblem AlignEndWithConnection(ZoneRoadPoint[] points, bool atStart, in ZoneConnection connection)
        {
            float3 outward, up;
            if (connection.Type == ZoneConnectionType.Continue)
            {
                var other = _roadOfId[connection.Road];
                outward = -GetOutward(other.Points, connection.AtStart); // into the other road
                up = other.Points[connection.AtStart ? 0 : other.Points.Length - 1].Up;
            }
            else if (connection.Type == ZoneConnectionType.Opening)
            {
                var entry = Array.Find(_roadOfId[connection.Road].Entries, HasEntryId(connection.Entry));
                outward = math.normalizesafe(entry.Forward);
                up = entry.Up;
            }
            else return ZoneRoadProblem.None;

            if (GetAngle(GetOutward(points, atStart), outward) > Options.MaxBend) return ZoneRoadProblem.TurnTooSharp;
            int index = atStart ? 0 : points.Length - 1;
            float3 handle = -outward * math.distance(points[index].Position, points[atStart ? 1 : index - 1].Position) / 3f;
            points[index].Up = up;
            if (atStart) points[index].HandleOut = handle; else points[index].HandleIn = handle;
            return ZoneRoadProblem.None;
        }

        private ZoneRoadProblem AddEndJunction(in ZoneConnection connection, bool atStart, RoadChange road, List<RoadChange> parts, List<JunctionChange> nodes)
        {
            if (connection.Type == ZoneConnectionType.None || connection.Type == ZoneConnectionType.Continue || connection.Type == ZoneConnectionType.Opening) return ZoneRoadProblem.None;
            var other = _roadOfId[connection.Road];
            var node = new JunctionChange { Position = road.Points[atStart ? 0 : road.Points.Length - 1].Position };
            float3 away = -GetOutward(road.Points, atStart);
            switch (connection.Type)
            {
                case ZoneConnectionType.Junction:
                    node.Junction = other;
                    if (!TryGetSetbackAtJunction(other, away, road.Width, out node.MinSetback)) return ZoneRoadProblem.AngleTooSmall;
                    break;
                case ZoneConnectionType.RoadEnd:
                    foreach (var (end, isStart) in GetLooseEnds(node.Position))
                    {
                        var part = GetOrAddRoadChange(end, parts);
                        if ((isStart ? part.StartNode : part.EndNode) != null) return ZoneRoadProblem.Gone; // both ends of the new road at one place
                        if (isStart) part.StartNode = node; else part.EndNode = node;
                        node.Arms.Add((-GetOutward(end.Points, isStart), end.Width));
                    }
                    break;
                case ZoneConnectionType.RoadMiddle:
                    AddCut(GetOrAddRoadChange(other, parts), connection.Along, node);
                    break;
            }
            node.Arms.Add((away, road.Width));
            if (atStart) road.StartNode = node; else road.EndNode = node;
            nodes.Add(node);
            return ZoneRoadProblem.None;
        }

        /* How far from its centre one more road must begin to be beside the roads and openings that are there. False: it would run too close to one of them. */
        private static bool TryGetSetbackAtJunction(Road junction, float3 away, float width, out float setback)
        {
            const float step = 0.5f, checkedLength = 20f;
            float2 direction = math.normalizesafe(away.xz), right = new float2(direction.y, -direction.x) * (width * 0.5f);
            setback = math.max(junction.Radius, width * 0.5f);
            foreach (var entry in junction.Entries)
            {
                // openings without a road have lanes as well, and may be used later
                float2 outward = -math.normalizesafe(entry.Forward.xz), offset = entry.Position.xz - junction.Centre.xz;
                if (math.dot(offset, direction) > 0f && GetAngle(-entry.Forward, away) < MinAngle) return false;
                float2 side = new float2(outward.y, -outward.x);
                float halfWidth = entry.Profile.IsCreated ? GetWidth(entry.Profile) * 0.5f : 0f, start = setback;
                // the last place at which an edge of the new road is on the other one
                for (float along = start; along < start + checkedLength; along += step)
                {
                    foreach (float edge in stackalloc[] { -1f, 0f, 1f })
                    {
                        float2 place = direction * along + right * edge - offset;
                        if (math.dot(place, outward) > 0f && math.abs(math.dot(place, side)) < halfWidth - OverlapTolerance * 0.5f) setback = math.max(setback, along + step);
                    }
                    // the corners of the other one may be on the new one
                    foreach (float edge in stackalloc[] { -1f, 1f })
                    {
                        float2 corner = offset + side * (halfWidth * edge) + outward * (along - start);
                        if (math.abs(math.dot(corner, math.normalizesafe(right))) >= width * 0.5f - OverlapTolerance * 0.5f) continue;
                        float at = math.dot(corner, direction);
                        if (at > 0f) setback = math.max(setback, at + OverlapTolerance);
                    }
                }
                if (setback >= start + checkedLength) return false;
            }
            return true;
        }

        private static RoadChange GetOrAddRoadChange(Road road, List<RoadChange> parts)
        {
            foreach (var known in parts)
            {
                if (known.Road == road) return known;
            }
            var part = new RoadChange { Road = road, Data = road.Data, Points = road.Points, Path = road.Path, Width = road.Width };
            parts.Add(part);
            return part;
        }

        private static void AddCut(RoadChange part, float along, JunctionChange node)
        {
            part.Cuts.Add((along, node));
            float3 direction = part.Path.GetDirection(along);
            node.Arms.Add((direction, part.Width));
            node.Arms.Add((-direction, part.Width));
        }

        private ZoneRoadProblem AddCrossings(in ZoneRoadDrawing drawing, RoadChange road, List<RoadChange> parts, List<JunctionChange> nodes, out float3 place)
        {
            var path = road.Path;
            place = default;
            foreach (var other in _roads)
            {
                if (other.Entries != null)
                {
                    if (other.Data.Id == drawing.Start.Road || other.Data.Id == drawing.End.Road || other.Entries.Length < 2) continue;
                    if (!RunsThroughJunction(path, road.Width * 0.5f, other)) continue;
                    place = other.Centre;
                    return ZoneRoadProblem.ThroughJunction;
                }
                if (!other.IsLine || math.any(other.Path.Bounds.Min.xz > path.Bounds.Max.xz) || math.any(other.Path.Bounds.Max.xz < path.Bounds.Min.xz)) continue;

                float lastAlong = float.NegativeInfinity;
                for (int i = 0; i < path.Positions.Length - 1; i++)
                {
                    float2 a = path.Positions[i].xz, d = path.Positions[i + 1].xz - a;
                    for (int k = 0; k < other.Path.Positions.Length - 1; k++)
                    {
                        float2 c = other.Path.Positions[k].xz, e = other.Path.Positions[k + 1].xz - c;
                        float cross = d.x * e.y - d.y * e.x;
                        if (math.abs(cross) < 1e-9f) continue;
                        float t = ((c.x - a.x) * e.y - (c.y - a.y) * e.x) / cross, u = ((c.x - a.x) * d.y - (c.y - a.y) * d.x) / cross;
                        if (t < 0f || t > 1f || u < 0f || u > 1f) continue;
                        float3 position = math.lerp(path.Positions[i], path.Positions[i + 1], t);
                        if (math.abs(position.y - math.lerp(other.Path.Positions[k].y, other.Path.Positions[k + 1].y, u)) >= Options.ClearHeight) continue;
                        float along = math.lerp(path.Distances[i], path.Distances[i + 1], t), otherAlong = math.lerp(other.Path.Distances[k], other.Path.Distances[k + 1], u);
                        if (math.abs(along - lastAlong) < 0.1f) continue; // the point between two chords belongs to both
                        // the space the crossing needs along the new road
                        float room = other.Width * 0.5f / math.max(0.3f, math.abs(cross) / math.max(1e-6f, math.length(d) * math.length(e))) + road.Width * 0.5f + MinPiece;
                        if (IsCoveredByEndConnection(drawing.Start, road.StartNode, other, parts, along, room) || IsCoveredByEndConnection(drawing.End, road.EndNode, other, parts, path.Length - along, room)) continue;
                        lastAlong = along;
                        var node = new JunctionChange { Position = position, IsCrossing = true };
                        AddCut(road, along, node);
                        AddCut(GetOrAddRoadChange(other, parts), otherAlong, node);
                        nodes.Add(node);
                    }
                }
            }
            return ZoneRoadProblem.None;
        }

        /* Whether the path crosses or touches one of the junction's arms, from its centre to each opening. Roads that meet at a sharp angle give long arms with
           free space between them. */
        private bool RunsThroughJunction(ZoneRoadPath path, float pathHalfWidth, Road junction)
        {
            foreach (var entry in junction.Entries)
            {
                float2 a = junction.Centre.xz, b = entry.Position.xz;
                float halfWidth = entry.Profile.IsCreated ? GetWidth(entry.Profile) * 0.5f + pathHalfWidth : pathHalfWidth;
                for (int i = 0; i < path.Positions.Length - 1; i++)
                {
                    if (GetDistanceBetweenSegments(path.Positions[i].xz, path.Positions[i + 1].xz, a, b) < halfWidth
                        && math.abs(path.Positions[i].y - junction.Centre.y) < Options.ClearHeight) return true;
                }
            }
            return false;
        }

        private static float GetDistanceBetweenSegments(float2 a, float2 b, float2 c, float2 d)
        {
            float2 ab = b - a, cd = d - c, ac = c - a;
            float cross = ab.x * cd.y - ab.y * cd.x;
            if (math.abs(cross) > 1e-9f)
            {
                float t = (ac.x * cd.y - ac.y * cd.x) / cross, u = (ac.x * ab.y - ac.y * ab.x) / cross;
                if (t >= 0f && t <= 1f && u >= 0f && u <= 1f) return 0f;
            }
            return math.min(math.min(GetDistanceToSegment(a, c, d), GetDistanceToSegment(b, c, d)), math.min(GetDistanceToSegment(c, a, b), GetDistanceToSegment(d, a, b)));
        }

        private static float GetDistanceToSegment(float2 point, float2 a, float2 b)
        {
            float2 segment = b - a;
            return math.distance(point, a + segment * math.saturate(math.dot(point - a, segment) / math.max(1e-9f, math.lengthsq(segment))));
        }

        /* Whether a place where the new road crosses another one, `distance` from its end, is where that end is connected anyway, or a loose end that lies on a road
           on purpose. */
        private static bool IsCoveredByEndConnection(in ZoneConnection connection, JunctionChange node, Road other, List<RoadChange> parts, float distance, float room)
        {
            if (connection.Type == ZoneConnectionType.None) return distance < room;
            if (node == null) return connection.Road == other.Data.Id && distance < 1f; // Continue: the roads touch
            if (node.Junction != null || distance > math.max(node.Setback, room)) return false;
            foreach (var part in parts)
            {
                if (part.Road != other) continue;
                if (part.StartNode == node || part.EndNode == node) return true;
                foreach (var (_, cut) in part.Cuts) if (cut == node) return true;
            }
            return false;
        }

        /* How far the roads end before the point where they would meet. False if two of them are too close to each other. */
        private bool TryUpdateSetback(JunctionChange node, float cornerRadius)
        {
            if (node.Junction != null)
            {
                node.Setback = node.MinSetback;
                return true;
            }
            node.Setback = 0f;
            for (int a = 0; a < node.Arms.Count; a++)
            {
                node.Setback = math.max(node.Setback, node.Arms[a].width * 0.5f);
                for (int b = 0; b < node.Arms.Count; b++)
                {
                    if (a == b) continue;
                    float angle = GetAngle(node.Arms[a].direction, node.Arms[b].direction);
                    if (angle < MinAngle) return false;
                    node.Setback = math.max(node.Setback, ZoneGraphRoads.GetSetback(node.Arms[a].width, node.Arms[b].width, angle, cornerRadius));
                }
            }
            node.Setback = math.max(node.Setback, node.MinSetback);
            return true;
        }

        /* Does to a copy of the points exactly what ApplyPlan will do to the road. */
        private static ZoneRoadProblem CutIntoPieces(RoadChange part, out float3 place)
        {
            part.Pieces.Clear();
            part.Splits.Clear();
            part.Cuts.Sort((a, b) => a.along.CompareTo(b.along));
            bool isRing = part.Data.IsClosed;
            int cuts = part.Cuts.Count, pieces = isRing ? math.max(1, cuts) : cuts + 1;
            var tooShort = part.Road != null ? ZoneRoadProblem.OtherTooShort : cuts > 0 ? ZoneRoadProblem.CrossingsTooClose : ZoneRoadProblem.TooShort;
            for (int i = 0; i < pieces; i++) part.Pieces.Add(null);

            var rest = part.Points;
            float passed = 0f;
            if (isRing && cuts > 0)
            {
                place = part.Cuts[0].node.Position;
                part.Path.FindCurve(part.Cuts[0].along, out int curve, out float t);
                float setback = part.Cuts[0].node.Setback;
                using var points = new NativeArray<ZoneRoadPoint>(rest, Allocator.Temp);
                if (!ZoneGraphRoads.SplitPoints(points, true, curve, t, setback, out _, out var opened)) return tooShort;
                part.Splits.Add((curve, t, setback, -1));
                rest = opened.AsArray().ToArray();
                passed = part.Cuts[0].along + setback;
            }
            // from the last one on, so that the first piece stays the same road
            for (int i = cuts - 1; i >= (isRing ? 1 : 0); i--)
            {
                place = part.Cuts[i].node.Position;
                float setback = part.Cuts[i].node.Setback;
                using var points = new NativeArray<ZoneRoadPoint>(rest, Allocator.Temp);
                var path = new ZoneRoadPath(points, false);
                float along = part.Cuts[i].along - passed;
                if (along - setback < MinPiece || path.Length - along - setback < MinPiece) return tooShort;
                path.FindCurve(along, out int curve, out float t);
                if (!ZoneGraphRoads.SplitPoints(points, false, curve, t, setback, out var before, out var after)) return tooShort;
                int piece = isRing ? i : i + 1;
                part.Splits.Add((curve, t, setback, piece));
                part.Pieces[piece] = after.AsArray().ToArray();
                rest = before.AsArray().ToArray();
            }
            part.Pieces[0] = rest;

            place = default;
            if (part.StartNode != null && !ShortenPieceAtJunction(part.Pieces, 0, part.GetSetback(true), true) || part.EndNode != null && !ShortenPieceAtJunction(part.Pieces, pieces - 1, part.GetSetback(false), false))
            {
                place = (part.StartNode ?? part.EndNode).Position;
                return tooShort;
            }
            for (int i = 0; i < pieces; i++)
            {
                using var points = new NativeArray<ZoneRoadPoint>(part.Pieces[i], Allocator.Temp);
                if (new ZoneRoadPath(points, isRing && cuts == 0).Length >= MinPiece) continue;
                place = points[0].Position;
                return tooShort;
            }

            for (int i = 0; i < cuts; i++)
            {
                var ends = part.Cuts[i].node.Ends;
                ends.Add((part, isRing ? (i + pieces - 1) % pieces : i, false));
                ends.Add((part, isRing ? i : i + 1, true));
            }
            part.StartNode?.Ends.Add((part, 0, true));
            part.EndNode?.Ends.Add((part, pieces - 1, false));
            return ZoneRoadProblem.None;
        }

        private static bool ShortenPieceAtJunction(List<ZoneRoadPoint[]> pieces, int piece, float setback, bool atStart)
        {
            var points = new NativeList<ZoneRoadPoint>(Allocator.Temp);
            foreach (var point in pieces[piece]) points.Add(point);
            if (!ZoneGraphRoads.ShortenEnd(points, setback, atStart)) return false;
            pieces[piece] = points.AsArray().ToArray();
            return true;
        }

        /* Whether lanes may lead from the new road to at least one other. The directions are those after cutting: curves have turned on by then. */
        private bool CanTurn(JunctionChange node, RoadChange newRoad)
        {
            foreach (var (part, piece, atStart) in node.Ends)
            {
                if (part != newRoad) continue;
                float3 outward = GetOutward(part.Pieces[piece], atStart);
                bool canTurn = false;
                foreach (var (other, otherPiece, otherAtStart) in node.Ends)
                {
                    if (other == part && otherPiece == piece && otherAtStart == atStart) continue;
                    canTurn |= GetAngle(outward, -GetOutward(other.Pieces[otherPiece], otherAtStart)) <= _turnAngle;
                }
                if (node.Junction != null)
                {
                    foreach (var entry in node.Junction.Entries) canTurn |= GetAngle(outward, -entry.Forward) <= _turnAngle;
                }
                if (!canTurn) return false;
            }
            return true;
        }

        private static float GetAngle(float3 a, float3 b) => math.degrees(math.acos(math.clamp(math.dot(math.normalizesafe(a), math.normalizesafe(b)), -1f, 1f)));

        #endregion

        #region Preview

        /* The lanes that the plan would give, together with those of roads that touch it: see Plan.PreviewIds. The caller owns the blob. If the new road got no lanes across one of
           its connections, the plan gets a problem: that depends on lane directions and tags, which only the builder knows. */
        public BlobAssetReference<ZoneGraphStorage> BuildPreview(Plan plan)
        {
            if (!plan.IsPossible) return default;
            ulong nextId = ZoneGraphRoads.GetRegistry(_world.EntityManager).LastId;
            var set = new ZoneRoadSet(Allocator.TempJob);
            plan.PreviewIds.Clear();
            plan.HighlightIds.Clear();
            foreach (RoadChange part in plan.Parts)
            {
                part.PreviewIds = new ulong[part.Pieces.Count];
                for (int i = 0; i < part.Pieces.Count; i++)
                {
                    bool isOld = part.Road != null && i == 0;
                    ulong id = part.PreviewIds[i] = isOld ? part.Data.Id : ++nextId;
                    if (part.Road == null || part.Lane != null && part.Lane.Piece == i) plan.HighlightIds.Add(id);
                    plan.PreviewIds.Add(id);
                    using var points = new NativeArray<ZoneRoadPoint>(part.Pieces[i], Allocator.Temp);
                    bool isRing = part.Data.IsClosed && part.Cuts.Count == 0;
                    if (isOld) ZoneGraphRoads.AssignPointIds(points, part.Points[0].Id, part.Data.IsClosed && !isRing ? (ushort)(part.Points[0].Id + 1) : part.Points[part.Points.Length - 1].Id);
                    else ZoneGraphRoads.AssignPointIds(points, 0, 1);
                    set.Add(id, ZoneShapeType.Spline, isRing, part.Data.Tags, points, ref part.GetProfile(i).Value);
                }
            }
            foreach (JunctionChange node in plan.Nodes)
            {
                var entries = new NativeList<ZoneJunctionEntry>(Allocator.Temp);
                int entryId = 0;
                if (node.Junction != null)
                {
                    foreach (var entry in node.Junction.Entries)
                    {
                        entries.Add(entry);
                        entryId = math.max(entryId, entry.Id + 1);
                    }
                }
                foreach (var (part, piece, atStart) in node.Ends)
                {
                    using var points = new NativeArray<ZoneRoadPoint>(part.Pieces[piece], Allocator.Temp);
                    var data = part.Data;
                    data.Id = part.PreviewIds[piece];
                    data.Profile = part.GetProfile(piece);
                    var entry = ZoneGraphRoads.MakeEntry(data, points, atStart, default);
                    if (node.MovesEntries)
                    {
                        for (int i = 0; i < node.Junction.Entries.Length; i++)
                        {
                            if (!IsEntryOfRoadEnd(node.Junction.Entries[i], part.Road, atStart)) continue;
                            entry.Id = entries[i].Id;
                            entry.Restrictions = entries[i].Restrictions;
                            entries[i] = entry;
                        }
                        continue;
                    }
                    entry.Id = (ushort)entryId++;
                    entries.Add(entry);
                }
                ulong id = node.Junction != null ? node.Junction.Data.Id : ++nextId;
                plan.PreviewIds.Add(id);
                plan.HighlightIds.Add(id);
                set.AddJunction(id, node.Junction != null ? node.Junction.Data.Tags : Options.JunctionTags, entries.AsArray());
            }
            var result = ZoneGraphRoads.BuildPreview(_world, ref set);
            set.Dispose();

            if (!plan.AddsLane) CheckNewRoadIsLinked(plan, ref result.Value, (RoadChange)plan.Parts[0]);
            return result;
        }

        private static void CheckNewRoadIsLinked(Plan plan, ref ZoneGraphStorage graph, RoadChange road)
        {
            for (int i = 0; i < road.Pieces.Count; i++)
            {
                bool atStart = i > 0 || plan.Start.Type != ZoneConnectionType.None, atEnd = i < road.Pieces.Count - 1 || plan.End.Type != ZoneConnectionType.None;
                foreach (bool isStart in stackalloc[] { true, false })
                {
                    if (!(isStart ? atStart : atEnd) || HasLinkAtRoadEnd(ref graph, road.PreviewIds[i], (ushort)(isStart ? 0 : 1))) continue;
                    var points = road.Pieces[i];
                    plan.Fail(ZoneRoadProblem.LanesDoNotFit, points[isStart ? 0 : points.Length - 1].Position);
                    return;
                }
            }
        }

        /* Whether a lane of the road leads to or comes from another road at one of its ends. */
        private static bool HasLinkAtRoadEnd(ref ZoneGraphStorage graph, ulong road, ushort end)
        {
            for (int i = 0; i < graph.Lanes.Length; i++)
            {
                var key = graph.LaneKeys[i];
                if (key.Road != road) continue;
                for (int k = graph.Lanes[i].LinksBegin; k < graph.Lanes[i].LinksEnd; k++)
                {
                    var link = graph.LaneLinks[k];
                    if (graph.LaneKeys[link.DestinationLaneIndex].Road == road) continue;
                    if (link.Type == ZoneLaneLinkType.Outgoing && key.EndEntry == end || link.Type == ZoneLaneLinkType.Incoming && key.StartEntry == end) return true;
                }
            }
            return false;
        }

        /* A part of a road alone, to show what would be removed. In a ring from `from` on. The caller owns the blob, which is null if there is nothing to show. */
        public BlobAssetReference<ZoneGraphStorage> BuildRemovalPreview(ulong id, float from, float to)
        {
            if (!_roadOfId.TryGetValue(id, out var road) || !road.IsLine) return default;
            var points = new List<ZoneRoadPoint>();
            float length = road.Path.Length;
            if (!road.Data.IsClosed && from > to) (from, to) = (to, from);
            float part = to >= from ? to - from : to - from + length;
            if (!(part > 0.05f)) return default;
            int steps = math.max(1, (int)math.ceil(part));
            for (int i = 0; i <= steps; i++)
            {
                float along = from + part * i / steps;
                points.Add(new ZoneRoadPoint { Position = road.Path.GetPosition(along > length ? along - length : along), Up = math.up(), Id = (ushort)(i == 0 ? 0 : i == steps ? 1 : i + 1) });
            }
            using var native = new NativeArray<ZoneRoadPoint>(points.ToArray(), Allocator.Temp);
            var set = new ZoneRoadSet(Allocator.TempJob);
            set.Add(id, ZoneShapeType.Spline, false, road.Data.Tags, native, ref road.Data.Profile.Value);
            var settings = ZoneGraphRoads.GetSettings(_world);
            settings.SnapDistance = 0f;
            set.Prepare(settings);
            var result = ZoneGraphBuilder.Build(set, settings, new ZoneGraphDataHandle(0, 0));
            set.Dispose();
            return result;
        }

        #endregion

        #region Build

        /* Makes everything the plan contains, as one edit: the graph shows all of it in the same frame. The plan must come from this frame's CollectNearbyRoads.
           Returns the pieces of the new road in order, or the roads that changed if a lane was added. */
        public List<Entity> ApplyPlan(Plan plan)
        {
            if (!plan.IsPossible || plan.Parts.Count == 0) throw new InvalidOperationException("The road cannot be built like this.");
            var entities = _world.EntityManager;
            var made = new Dictionary<RoadChange, Entity[]>();
            foreach (RoadChange part in plan.Parts)
            {
                var pieces = made[part] = new Entity[part.Pieces.Count];
                if (part.Road == null)
                {
                    for (int i = 0; i < pieces.Length; i++)
                    {
                        using var points = new NativeArray<ZoneRoadPoint>(part.Pieces[i], Allocator.Temp);
                        pieces[i] = ZoneGraphRoads.Create(entities, part.Data.Profile, points, false, part.Data.Tags);
                    }
                    continue;
                }
                pieces[0] = part.Road.Entity;
                foreach (var (curve, t, setback, piece) in part.Splits)
                {
                    if (!ZoneGraphRoads.Split(entities, ref pieces[0], curve, t, setback, out var second)) throw new InvalidOperationException("The roads changed after the plan was made.");
                    if (piece >= 0) pieces[piece] = second;
                }
                for (int i = 0; i < pieces.Length; i++)
                {
                    if (part.HasNewPoints(i)) SetPoints(entities, ref pieces[i], part.Pieces[i]);
                }
                if (part.Lane != null) ZoneGraphRoads.SetProfile(entities, ref pieces[part.Lane.Piece], part.Lane.Profile, true);
            }
            foreach (JunctionChange node in plan.Nodes)
            {
                if (node.MovesEntries)
                {
                    var moved = ZoneGraphRoads.GetCurrentRoad(entities, node.Junction.Entity);
                    using var movedEnds = new NativeArray<ZoneRoadEnd>(node.Ends.ConvertAll(end => new ZoneRoadEnd { Road = made[end.part][end.piece], AtStart = end.atStart }).ToArray(), Allocator.Temp);
                    ZoneGraphRoads.UpdateJunctionEntries(entities, ref moved, movedEnds);
                    continue;
                }
                if (node.Junction != null)
                {
                    var junction = node.Junction.Entity;
                    foreach (var (part, piece, atStart) in node.Ends) ZoneGraphRoads.JoinJunction(entities, ref junction, new ZoneRoadEnd { Road = made[part][piece], AtStart = atStart });
                    continue;
                }
                using var ends = new NativeArray<ZoneRoadEnd>(node.Ends.Count, Allocator.Temp);
                for (int i = 0; i < ends.Length; i++)
                {
                    var (part, piece, atStart) = node.Ends[i];
                    ends.AsSpan()[i] = new ZoneRoadEnd { Road = made[part][piece], AtStart = atStart };
                }
                ZoneGraphRoads.CreateJunction(entities, ends, default, Options.JunctionTags);
            }
            if (plan.AddsLane) return plan.Parts.ConvertAll(part => made[(RoadChange)part][((RoadChange)part).Lane?.Piece ?? 0]);
            var road = made[(RoadChange)plan.Parts[0]];
            UseOpening(entities, plan.Start, road[0], true);
            UseOpening(entities, plan.End, road[road.Length - 1], false);
            return new List<Entity>(road);
        }

        private static void SetPoints(EntityManager entities, ref Entity road, ZoneRoadPoint[] points)
        {
            using var native = new NativeArray<ZoneRoadPoint>(points, Allocator.Temp);
            ZoneGraphRoads.SetPoints(entities, ref road, native);
        }

        private void UseOpening(EntityManager entities, in ZoneConnection connection, Entity road, bool atStart)
        {
            if (connection.Type != ZoneConnectionType.Opening) return;
            var junction = ZoneGraphRoads.GetCurrentRoad(entities, _roadOfId[connection.Road].Entity);
            ZoneGraphRoads.UseOpening(entities, ref junction, connection.Entry, new ZoneRoadEnd { Road = road, AtStart = atStart });
        }

        #endregion
    }
}
