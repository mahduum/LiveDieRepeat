using System;
using Data;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* One end of a road. */
    public struct ZoneRoadEnd
    {
        public Entity Road;
        public bool AtStart;
    }

    /* Edits roads while the game runs. A road is an ordinary entity, and ZoneGraphBuildSystem rebuilds the graph in the background after
       every change. Baked roads can be edited too: they are replaced by a copy that belongs to the game, therefore the functions take the road
       by reference. The entity of the scene may still be given, it then stands for the copy. Main thread only. */
    public static class ZoneGraphRoads
    {
        private const float MinLength = 0.1f;

        public static Entity Create(EntityManager entities, BlobAssetReference<LaneProfileBlobAsset> profile, NativeArray<ZoneRoadPoint> points,
            bool isClosed = false, ZoneGraphTagMask tags = default)
        {
            ThrowIfPointsInvalid(points);
            ref var registry = ref GetRegistry(entities);
            var road = new ZoneRoad { Id = ++registry.LastId, IsClosed = isClosed, Tags = tags, Profile = registry.GetOwnedProfile(profile) };
            using var numbered = new NativeArray<ZoneRoadPoint>(points, Allocator.Temp);
            AssignPointIds(numbered, 0, 1);
            return Create(entities, road, numbered);
        }

        internal static Entity Create(EntityManager entities, in ZoneRoad road, NativeArray<ZoneRoadPoint> points)
        {
            var entity = entities.CreateEntity(ComponentType.ReadWrite<ZoneRoad>(), ComponentType.ReadWrite<ZoneRoadPoint>(), ComponentType.ReadWrite<ZoneRuntimeRoad>());
            entities.SetComponentData(entity, road);
            if (points.IsCreated) entities.GetBuffer<ZoneRoadPoint>(entity).AddRange(points);
            return entity;
        }

        /* The entity that is in the graph now: for a baked road that was changed, its copy. Null if the road was destroyed. */
        public static Entity GetCurrentRoad(EntityManager entities, Entity road)
        {
            if (entities.HasComponent<ZoneRuntimeRoad>(road)) return road;
            ulong id = entities.GetComponentData<ZoneRoad>(road).Id;
            if (!GetRegistry(entities).Replaced.Contains(id)) return road;
            entities.CompleteDependencyBeforeRO<ZoneRoad>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRuntimeRoad, ZoneRoad>().Build(entities);
            using var result = new NativeReference<Entity>(Allocator.TempJob);
            new FindRoadJob { EntityHandle = entities.GetEntityTypeHandle(), RoadHandle = entities.GetComponentTypeHandle<ZoneRoad>(true), Id = id, Result = result }.Run(query);
            return result.Value;
        }

        /* With thousands of roads these searches are only fast enough for every edit when compiled by Burst. */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct FindRoadJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle EntityHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRoad> RoadHandle;
            public ulong Id;
            public NativeReference<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                if (Result.Value != Entity.Null) return;
                var roads = chunk.GetNativeArray(ref RoadHandle);
                for (int i = 0; i < roads.Length; i++)
                {
                    if (roads[i].Id == Id) Result.Value = chunk.GetNativeArray(EntityHandle)[i];
                }
            }
        }

        /* Junctions with an entry for the end of a road (RoadId), or with entries that do not know their road and lie at one of the Ends. */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct FindJunctionsJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle EntityHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRoad> RoadHandle;
            [ReadOnly] public BufferTypeHandle<ZoneJunctionEntry> EntryHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRuntimeRoad> RuntimeHandle;
            [ReadOnly] public NativeHashSet<ulong> Replaced;
            [ReadOnly] public NativeList<FreeEnd> Ends;
            public float MaxDistance;
            public ulong RoadId;
            public NativeList<Entity> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var roads = chunk.GetNativeArray(ref RoadHandle);
                var entries = chunk.GetBufferAccessor(ref EntryHandle);
                bool isRuntime = chunk.Has(ref RuntimeHandle);
                for (int i = 0; i < chunk.Count; i++)
                {
                    foreach (var entry in entries[i].AsNativeArray())
                    {
                        if (RoadId != 0 ? entry.RoadId != RoadId : entry.RoadId != 0 || FindEnd(entry, Ends, MaxDistance) < 0) continue;
                        if (isRuntime || !Replaced.Contains(roads[i].Id)) Result.Add(chunk.GetNativeArray(EntityHandle)[i]);
                        break;
                    }
                }
            }
        }

        private static NativeList<Entity> FindJunctions(EntityManager entities, ulong road, NativeList<FreeEnd> ends, float maxDistance)
        {
            entities.CompleteDependencyBeforeRO<ZoneRoad>();
            entities.CompleteDependencyBeforeRO<ZoneJunctionEntry>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneJunctionEntry, ZoneRoad>().Build(entities);
            var result = new NativeList<Entity>(Allocator.TempJob);
            new FindJunctionsJob
            {
                EntityHandle = entities.GetEntityTypeHandle(), RoadHandle = entities.GetComponentTypeHandle<ZoneRoad>(true), EntryHandle = entities.GetBufferTypeHandle<ZoneJunctionEntry>(true),
                RuntimeHandle = entities.GetComponentTypeHandle<ZoneRuntimeRoad>(true), Replaced = GetRegistry(entities).Replaced, Ends = ends, MaxDistance = maxDistance,
                RoadId = road, Result = result,
            }.Run(query);
            return result;
        }

        private static void GetCurrentRoadOrThrow(EntityManager entities, ref Entity road)
        {
            var current = GetCurrentRoad(entities, road);
            if (current == Entity.Null) throw new ArgumentException("The road was destroyed.");
            road = current;
        }

        private static void ThrowIfPointsInvalid(NativeArray<ZoneRoadPoint> points)
        {
            if (points.Length < 2) throw new ArgumentException("A road needs two points.");
            foreach (var point in points)
            {
                if (!math.all(math.isfinite(point.Position) & math.isfinite(point.HandleIn) & math.isfinite(point.HandleOut) & math.isfinite(point.Up)))
                    throw new ArgumentException("A road point is not a finite number.");
            }
        }

        public static void Destroy(EntityManager entities, Entity road)
        {
            road = GetCurrentRoad(entities, road);
            if (road == Entity.Null) return;
            AssignRoadsToJunctionEntries(entities, ref road); // or its place at a junction would be free for another road, closed lanes included
            ulong id = entities.GetComponentData<ZoneRoad>(road).Id;
            if (entities.HasComponent<ZoneRuntimeRoad>(road)) entities.DestroyEntity(road);
            else MarkBakedRoadReplaced(entities, id);

            foreach (var key in GetChangedLanes(entities, id)) SetLaneState(entities, key, default);
        }

        /* Destroys the road and takes it out of its junctions. A junction made in the game goes too when fewer than two roads are left. */
        public static void RemoveRoad(EntityManager entities, Entity road)
        {
            road = GetCurrentRoad(entities, road);
            if (road == Entity.Null) return;
            AssignRoadsToJunctionEntries(entities, ref road);
            ulong id = entities.GetComponentData<ZoneRoad>(road).Id;
            using var none = new NativeList<FreeEnd>(Allocator.TempJob);
            using var junctions = FindJunctions(entities, id, none, 0f);
            Destroy(entities, road);
            foreach (var found in junctions)
            {
                var junction = found;
                GetCurrentRoadOrThrow(entities, ref junction);
                junction = GetOrMakeRuntimeRoad(entities, junction);
                KeepMatchingEntries(entities, junction, entry => entry.RoadId != id);
                bool isBaked = entities.GetComponentData<ZoneRoad>(junction).Id >> 63 != 0;
                if (!isBaked && entities.GetBuffer<ZoneJunctionEntry>(junction, true).Length < 2) Destroy(entities, junction);
            }
        }

        /* Removes the road between two distances from its start (m), in a ring from the first one on. What is left becomes one or two roads with loose ends. */
        public static void RemoveRoadPart(EntityManager entities, Entity road, float from, float to)
        {
            const float minRest = 1f;
            GetCurrentRoadOrThrow(entities, ref road);
            var data = entities.GetComponentData<ZoneRoad>(road);
            if (data.Type != ZoneShapeType.Spline) throw new ArgumentException("Only a part of a road can be removed.");
            var path = new ZoneRoadPath(entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), data.IsClosed);
            if (data.IsClosed)
            {
                float length = path.Length, part = to >= from ? to - from : to - from + length;
                if (part > length - minRest) { RemoveRoad(entities, road); return; }
                path.FindCurve(from, out int curve, out float t);
                if (!Split(entities, ref road, curve, t, 0f, out _)) { RemoveRoad(entities, road); return; }
                path = new ZoneRoadPath(entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), false);
                (from, to) = (0f, part);
            }
            if (from > to) (from, to) = (to, from);
            if (to < path.Length - minRest)
            {
                path.FindCurve(to, out int curve, out float t);
                Split(entities, ref road, curve, t, 0f, out _);
            }
            if (from > minRest)
            {
                path = new ZoneRoadPath(entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), false); // the curve that was cut has other times now
                path.FindCurve(from, out int curve, out float t);
                if (Split(entities, ref road, curve, t, 0f, out var middle)) road = middle;
            }
            RemoveRoad(entities, road);
        }

        /* Drops the entries of a junction that belongs to the game which the filter refuses, and forgets the states of their lanes. */
        private static void KeepMatchingEntries(EntityManager entities, Entity junction, Func<ZoneJunctionEntry, bool> filter)
        {
            var old = new NativeList<ZoneJunctionEntry>(Allocator.Temp);
            old.AddRange(entities.GetBuffer<ZoneJunctionEntry>(junction, true).AsNativeArray());
            var kept = new NativeList<ZoneJunctionEntry>(Allocator.Temp);
            foreach (var entry in old) if (filter(entry)) kept.Add(entry);
            if (kept.Length == old.Length) return;
            var buffer = entities.GetBuffer<ZoneJunctionEntry>(junction);
            buffer.Clear();
            buffer.AddRange(kept.AsArray());
            UpdateLaneStates(entities, entities.GetComponentData<ZoneRoad>(junction).Id, old, kept);
        }

        /* Moves the road. Its ends keep their identity, and with them the lanes. */
        public static void SetPoints(EntityManager entities, ref Entity road, NativeArray<ZoneRoadPoint> points)
        {
            ThrowIfPointsInvalid(points);
            using var numbered = new NativeArray<ZoneRoadPoint>(points, Allocator.Temp); // may come from a buffer that moves now
            AssignRoadsToJunctionEntries(entities, ref road);
            road = GetOrMakeRuntimeRoad(entities, road);
            var buffer = entities.GetBuffer<ZoneRoadPoint>(road);
            AssignPointIds(numbered, buffer[0].Id, buffer[buffer.Length - 1].Id);
            buffer.Clear();
            buffer.AddRange(numbered);
        }

        /* `hasOwnLanes`: the profile was changed for this road, so loading a save keeps its lanes instead of taking those of the game's profile with the same id. */
        public static void SetProfile(EntityManager entities, ref Entity road, BlobAssetReference<LaneProfileBlobAsset> profile, bool hasOwnLanes = false)
        {
            GetCurrentRoadOrThrow(entities, ref road);
            road = GetOrMakeRuntimeRoad(entities, road);
            var data = entities.GetComponentData<ZoneRoad>(road);
            data.Profile = GetRegistry(entities).GetOwnedProfile(profile, hasOwnLanes);
            entities.SetComponentData(road, data);
        }

        /* Cuts a road in two at t (0..1) of the curve that starts at point `curve`, and shortens both new ends by `setback` to make room for a junction.
           The first part stays the same road. A ring is only opened, `second` is then Null. False: a part would be too short. */
        public static bool Split(EntityManager entities, ref Entity road, int curve, float t, float setback, out Entity second)
        {
            second = Entity.Null;
            AssignRoadsToJunctionEntries(entities, ref road);
            var data = entities.GetComponentData<ZoneRoad>(road);
            var points = entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray();
            if (data.Type != ZoneShapeType.Spline || points.Length < 2) return false;
            ushort first = points[0].Id, last = points[points.Length - 1].Id;
            if (!SplitPoints(points, data.IsClosed, curve, t, setback, out var before, out var after)) return false;

            if (data.IsClosed)
            {
                var states = GetLaneStates(entities, data, first, last);
                ForgetLaneStatesOfRoad(entities, data, first, last);
                road = GetOrMakeRuntimeRoad(entities, road);
                data.IsClosed = false;
                data.Profile = entities.GetComponentData<ZoneRoad>(road).Profile;
                last = (ushort)(first + 1);
                AssignPointIds(after.AsArray(), first, last);
                entities.SetComponentData(road, data);
                WritePoints(entities, road, after);
                SetLaneStates(entities, data, first, last, states);
                return true;
            }

            var laneStates = GetLaneStates(entities, data, first, last);
            road = GetOrMakeRuntimeRoad(entities, road);
            AssignPointIds(before.AsArray(), first, last); // the same lanes as before, only shorter
            WritePoints(entities, road, before);
            second = Create(entities, data.Profile, after.AsArray(), false, data.Tags);
            CopyTimers(entities, road, second);
            SetLaneStates(entities, entities.GetComponentData<ZoneRoad>(second), 0, 1, laneStates);
            ReassignJunctionEntry(entities, new ZoneRoadEnd { Road = road }, new ZoneRoadEnd { Road = second });
            return true;
        }

        /* What Split makes of the points. A ring only gets `after`: from the cut all round back to it. False: a part would be too short. */
        internal static bool SplitPoints(NativeArray<ZoneRoadPoint> source, bool isClosed, int curve, float t, float setback,
            out NativeList<ZoneRoadPoint> before, out NativeList<ZoneRoadPoint> after)
        {
            before = after = default;
            if (source.Length < 2 || curve < 0 || curve >= (isClosed ? source.Length : source.Length - 1)) return false;
            var points = new NativeList<ZoneRoadPoint>(Allocator.Temp);
            points.AddRange(source);
            if (isClosed) points.Add(points[0]);
            CutCurve(points, curve, math.saturate(t), out before, out after);
            if (!isClosed) return ShortenEnd(before, setback, false) && ShortenEnd(after, setback, true);
            for (int i = 1; i < before.Length; i++)
            {
                if (i == 1) after[after.Length - 1] = JoinPoints(after[after.Length - 1], before[0]);
                after.Add(before[i]);
            }
            return ShortenEnd(after, setback, true) && ShortenEnd(after, setback, false);
        }

        /* Joins two roads whose ends meet; `road` stays and `other` is destroyed. If the ends meet on both sides, or a road is joined with itself, the
           result is a ring. Its timers are those of `road`, or those of `other` if `road` has none. False when they do not meet or differ in lanes, tags or closed lanes. */
        public static bool Merge(EntityManager entities, ref Entity road, Entity other)
        {
            AssignRoadsToJunctionEntries(entities, ref road);
            AssignRoadsToJunctionEntries(entities, ref other);
            var a = entities.GetComponentData<ZoneRoad>(road);
            var b = entities.GetComponentData<ZoneRoad>(other);
            if (a.Type != ZoneShapeType.Spline || b.Type != ZoneShapeType.Spline || a.IsClosed || b.IsClosed || a.Tags != b.Tags) return false;
            var points = new NativeList<ZoneRoadPoint>(Allocator.Temp);
            points.AddRange(entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray());
            var added = new NativeList<ZoneRoadPoint>(Allocator.Temp);
            added.AddRange(entities.GetBuffer<ZoneRoadPoint>(other, true).AsNativeArray());
            if (points.Length < 2 || added.Length < 2) return false;
            ushort first = points[0].Id, last = points[points.Length - 1].Id;
            var laneStates = GetLaneStates(entities, a, first, last);

            bool isAppended = true, isReversed = false;
            if (road != other)
            {
                if (AreAtSamePlace(points[points.Length - 1], added[0])) { }
                else if (AreAtSamePlace(points[points.Length - 1], added[added.Length - 1])) isReversed = true;
                else if (AreAtSamePlace(added[added.Length - 1], points[0])) isAppended = false;
                else if (AreAtSamePlace(added[0], points[0])) (isAppended, isReversed) = (false, true);
                else return false;
                if (!HaveSameLanes(ref a.Profile.Value, ref b.Profile.Value, isReversed)) return false;

                var otherStates = GetLaneStates(entities, b, added[0].Id, added[added.Length - 1].Id);
                for (int i = 0; i < laneStates.Length; i++)
                {
                    // where agents have to stop is not compared: that changes all the time
                    var otherState = otherStates[isReversed ? laneStates.Length - 1 - i : i];
                    if (laneStates[i].IsClosed != otherState.IsClosed || laneStates[i].Tags != otherState.Tags) return false;
                }

                if (isReversed) ReversePoints(added.AsArray());
                var from = isAppended ? points : added;
                var to = isAppended ? added : points;
                from[from.Length - 1] = JoinPoints(from[from.Length - 1], to[0]);
                for (int i = 1; i < to.Length; i++) from.Add(to[i]);
                points = from;
            }

            bool isRing = points.Length > 2 && AreAtSamePlace(points[points.Length - 1], points[0]);
            if (road == other && !isRing) return false;
            if (isRing)
            {
                points[0] = JoinPoints(points[points.Length - 1], points[0]);
                points.RemoveAt(points.Length - 1);
                ForgetLaneStatesOfRoad(entities, a, first, last);
            }
            road = GetOrMakeRuntimeRoad(entities, road);
            AssignPointIds(points.AsArray(), first, last);
            a = entities.GetComponentData<ZoneRoad>(road);
            a.IsClosed = isRing;
            entities.SetComponentData(road, a);
            WritePoints(entities, road, points);
            if (isRing) SetLaneStates(entities, a, first, last, laneStates);
            if (road == other || b.Id == a.Id) return true;
            if (!entities.HasBuffer<ZoneLaneTimer>(road) || entities.GetBuffer<ZoneLaneTimer>(road, true).Length == 0) CopyTimers(entities, other, road);
            // the far end of the other road is now ours
            ReassignJunctionEntry(entities, new ZoneRoadEnd { Road = other, AtStart = isAppended == isReversed }, new ZoneRoadEnd { Road = road, AtStart = !isAppended });
            Destroy(entities, other);
            return true;
        }

        /* Lanes through the junction are found from the road ends alone. */
        public static Entity CreateJunction(EntityManager entities, NativeArray<ZoneRoadEnd> ends, ZoneLaneRestrictions restrictions = default, ZoneGraphTagMask tags = default)
        {
            ThrowIfEndsInvalid(entities, ends);
            var road = new ZoneRoad { Id = ++GetRegistry(entities).LastId, Type = ZoneShapeType.Junction, Tags = tags };
            var junction = Create(entities, road, default(NativeArray<ZoneJunctionEntry>));
            UpdateJunction(entities, ref junction, ends, restrictions);
            return junction;
        }

        internal static Entity Create(EntityManager entities, in ZoneRoad junction, NativeArray<ZoneJunctionEntry> entries)
        {
            var entity = Create(entities, junction, default(NativeArray<ZoneRoadPoint>));
            var buffer = entities.AddBuffer<ZoneJunctionEntry>(entity);
            if (entries.IsCreated) buffer.AddRange(entries);
            return entity;
        }

        /* To be called after roads at a junction were moved, added or removed. Roads that were there before keep their lanes and restrictions;
           `restrictions` is for new ones. */
        public static void UpdateJunction(EntityManager entities, ref Entity junction, NativeArray<ZoneRoadEnd> ends, ZoneLaneRestrictions restrictions = default)
        {
            GetCurrentRoadOrThrow(entities, ref junction);
            ThrowIfEndsInvalid(entities, ends);
            var current = new NativeArray<ZoneRoadEnd>(ends, Allocator.Temp);
            for (int i = 0; i < current.Length; i++)
            {
                var end = current[i];
                AssignRoadsToJunctionEntries(entities, ref end.Road);
                current[i] = end;
            }
            GetCurrentRoadOrThrow(entities, ref junction); // binding may have replaced it
            junction = GetOrMakeRuntimeRoad(entities, junction);
            var old = new NativeList<ZoneJunctionEntry>(Allocator.Temp);
            old.AddRange(entities.GetBuffer<ZoneJunctionEntry>(junction, true).AsNativeArray());
            int nextId = entities.GetComponentData<ZoneRuntimeRoad>(junction).NextEntryId;
            var entries = new NativeList<ZoneJunctionEntry>(Allocator.Temp);
            foreach (var end in current)
            {
                var road = entities.GetComponentData<ZoneRoad>(end.Road);
                var entry = MakeEntry(road, entities.GetBuffer<ZoneRoadPoint>(end.Road, true).AsNativeArray(), end.AtStart, restrictions);
                int known = -1;
                for (int i = 0; i < old.Length; i++)
                {
                    if (old[i].RoadId == road.Id && old[i].AtRoadStart == end.AtStart) known = i;
                }
                if (known < 0 && nextId > ushort.MaxValue) throw new InvalidOperationException("The junction has used up its entry ids.");
                entry.Id = known >= 0 ? old[known].Id : (ushort)nextId++;
                if (known >= 0) entry.Restrictions = old[known].Restrictions;
                entries.Add(entry);
            }
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                entry.Profile = GetRegistry(entities).GetOwnedProfile(entry.Profile);
                entries[i] = entry;
            }
            var buffer = entities.GetBuffer<ZoneJunctionEntry>(junction);
            buffer.Clear();
            buffer.AddRange(entries.AsArray());
            entities.SetComponentData(junction, new ZoneRuntimeRoad { NextEntryId = nextId });
            UpdateLaneStates(entities, entities.GetComponentData<ZoneRoad>(junction).Id, old, entries);
        }

        /* `points` and `road` belong together. The id is left to the caller. */
        internal static ZoneJunctionEntry MakeEntry(in ZoneRoad road, NativeArray<ZoneRoadPoint> points, bool atStart, ZoneLaneRestrictions restrictions)
        {
            var point = points[atStart ? 0 : points.Length - 1];
            float3 direction = ZoneShapeUtilities.GetEndDirection(points, atStart);
            return new ZoneJunctionEntry
            {
                Position = point.Position, Forward = atStart ? -direction : direction, Up = point.Up, Profile = road.Profile, ReverseProfile = atStart,
                Restrictions = restrictions, RoadId = road.Id, AtRoadStart = atStart,
            };
        }

        /* Adds a road end to a junction and leaves all others as they are, also openings that no road uses yet (unlike UpdateJunction). */
        public static void JoinJunction(EntityManager entities, ref Entity junction, ZoneRoadEnd end, ZoneLaneRestrictions restrictions = default)
        {
            GetCurrentRoadOrThrow(entities, ref junction);
            GetCurrentRoadOrThrow(entities, ref end.Road);
            junction = GetOrMakeRuntimeRoad(entities, junction);
            var road = entities.GetComponentData<ZoneRoad>(end.Road);
            foreach (var known in entities.GetBuffer<ZoneJunctionEntry>(junction, true))
            {
                if (known.RoadId == road.Id && known.AtRoadStart == end.AtStart) return;
            }
            int nextId = entities.GetComponentData<ZoneRuntimeRoad>(junction).NextEntryId;
            if (nextId > ushort.MaxValue) throw new InvalidOperationException("The junction has used up its entry ids.");
            var entry = MakeEntry(road, entities.GetBuffer<ZoneRoadPoint>(end.Road, true).AsNativeArray(), end.AtStart, restrictions);
            entry.Id = (ushort)nextId;
            entry.Profile = GetRegistry(entities).GetOwnedProfile(entry.Profile);
            entities.GetBuffer<ZoneJunctionEntry>(junction).Add(entry);
            entities.SetComponentData(junction, new ZoneRuntimeRoad { NextEntryId = nextId + 1 });
        }

        /* To be called after the ends of roads at a junction were moved or got other lanes: takes both over into their entries. All other entries stay. */
        public static void UpdateJunctionEntries(EntityManager entities, ref Entity junction, NativeArray<ZoneRoadEnd> movedEnds)
        {
            GetCurrentRoadOrThrow(entities, ref junction);
            junction = GetOrMakeRuntimeRoad(entities, junction);
            var old = new NativeList<ZoneJunctionEntry>(Allocator.Temp);
            old.AddRange(entities.GetBuffer<ZoneJunctionEntry>(junction, true).AsNativeArray());
            var entries = new NativeList<ZoneJunctionEntry>(Allocator.Temp);
            entries.AddRange(old.AsArray());
            foreach (var end in movedEnds)
            {
                var data = entities.GetComponentData<ZoneRoad>(end.Road);
                for (int i = 0; i < entries.Length; i++)
                {
                    if (entries[i].RoadId != data.Id || entries[i].AtRoadStart != end.AtStart) continue;
                    var entry = MakeEntry(data, entities.GetBuffer<ZoneRoadPoint>(end.Road, true).AsNativeArray(), end.AtStart, entries[i].Restrictions);
                    entry.Id = entries[i].Id;
                    entry.Profile = GetRegistry(entities).GetOwnedProfile(entry.Profile);
                    entries[i] = entry;
                }
            }
            var buffer = entities.GetBuffer<ZoneJunctionEntry>(junction);
            buffer.Clear();
            buffer.AddRange(entries.AsArray());
            UpdateLaneStates(entities, entities.GetComponentData<ZoneRoad>(junction).Id, old, entries);
        }

        /* Gives an opening that no road uses to a road end that lies there. */
        public static void UseOpening(EntityManager entities, ref Entity junction, ushort entryId, ZoneRoadEnd end)
        {
            GetCurrentRoadOrThrow(entities, ref junction);
            GetCurrentRoadOrThrow(entities, ref end.Road);
            junction = GetOrMakeRuntimeRoad(entities, junction);
            ulong road = entities.GetComponentData<ZoneRoad>(end.Road).Id;
            var entries = entities.GetBuffer<ZoneJunctionEntry>(junction);
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Id != entryId) continue;
                if (entry.RoadId == road && entry.AtRoadStart == end.AtStart) return; // found by AssignRoadsToJunctionEntries
                if (entry.RoadId != 0) throw new ArgumentException("The opening is in use.");
                entry.RoadId = road;
                entry.AtRoadStart = end.AtStart;
                entries[i] = entry;
                return;
            }
            throw new ArgumentException("The junction has no such opening.");
        }

        private static void ThrowIfEndsInvalid(EntityManager entities, NativeArray<ZoneRoadEnd> ends)
        {
            using var known = new NativeHashSet<(ulong, bool)>(math.max(1, ends.Length), Allocator.Temp);
            foreach (var end in ends)
            {
                var road = end.Road;
                GetCurrentRoadOrThrow(entities, ref road);
                if (!known.Add((entities.GetComponentData<ZoneRoad>(road).Id, end.AtStart))) throw new ArgumentException("A road end is given twice.");
            }
        }

        /* States of the lanes through a junction, after its entries changed: those of removed roads are forgotten, and when a road end now belongs to a road
           with other lane ids, as after a merge, its lanes are found by their place. */
        private static void UpdateLaneStates(EntityManager entities, ulong junction, in NativeList<ZoneJunctionEntry> old, in NativeList<ZoneJunctionEntry> entries)
        {
            var updated = new System.Collections.Generic.List<(LaneKey key, ZoneLaneState state)>();
            foreach (var key in GetChangedLanes(entities, junction))
            {
                var state = GetLaneState(entities, key);
                SetLaneState(entities, key, default);
                int oldStart = FindEntryIndex(old, key.StartEntry), oldEnd = FindEntryIndex(old, key.EndEntry), start = FindEntryIndex(entries, key.StartEntry), end = FindEntryIndex(entries, key.EndEntry);
                if (oldStart < 0 || oldEnd < 0 || start < 0 || end < 0) continue;
                var newKey = key;
                newKey.Ordinal = TranslateLaneId(old[oldStart], entries[start], key.Ordinal >> 16) << 16 | TranslateLaneId(old[oldEnd], entries[end], key.Ordinal & 0xffff);
                updated.Add((newKey, state));
            }
            foreach (var (key, state) in updated) SetLaneState(entities, key, state);
        }

        private static int FindEntryIndex(in NativeList<ZoneJunctionEntry> entries, ushort id)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                if (entries[i].Id == id) return i;
            }
            return -1;
        }

        /* Lane id in the profile of the new entry. Only if both have the same lanes or lanes were added; otherwise the id is all there is. */
        private static uint TranslateLaneId(in ZoneJunctionEntry from, in ZoneJunctionEntry to, uint laneId)
        {
            using var before = GetLanes(from);
            using var after = GetLanes(to);
            if (after.Length > before.Length && laneId < before.Length && !ZoneShapeUtilities.HasUniqueLaneIds(before) && ZoneShapeUtilities.HasUniqueLaneIds(after))
            {
                // when a lane was added, the others got their place in the profile as id, see ZoneRoadPlanner. The entry may count from the other side.
                int id = from.ReverseProfile ? before.Length - 1 - (int)laneId : (int)laneId;
                var old = before[(int)laneId];
                foreach (var lane in after) if (lane._id == id && lane._direction == old._direction && lane._tags.Mask == old._tags.Mask) return (uint)id;
            }
            if (before.Length != after.Length) return laneId;
            int place = ZoneShapeUtilities.HasUniqueLaneIds(before) ? -1 : (int)laneId;
            for (int i = 0; i < before.Length; i++)
            {
                if (before[i] != after[i]) return laneId;
                if (place < 0 && before[i]._id == laneId) place = i;
            }
            if (place < 0 || place >= after.Length) return laneId;
            return ZoneShapeUtilities.HasUniqueLaneIds(after) ? after[place]._id : (uint)place;
        }

        /* As seen from the entry. */
        private static NativeArray<ZoneLaneDesc> GetLanes(in ZoneJunctionEntry entry)
        {
            var profile = entry.Profile;
            ref var lanes = ref profile.Value.LaneDescriptions;
            var result = new NativeArray<ZoneLaneDesc>(lanes.Length, Allocator.Temp);
            for (int i = 0; i < lanes.Length; i++) result[i] = entry.ReverseProfile ? ZoneRoadSet.Mirror(lanes[lanes.Length - 1 - i]) : lanes[i];
            return result;
        }

        /* How far a road must end before the crossing point so that its corner with the next road, `angle` degrees away, has the given radius. */
        public static float GetSetback(float width, float nextWidth, float angle, float radius)
        {
            float a = math.radians(math.clamp(angle, 20f, 180f));
            // Nearly parallel edges meet far away or never. Such roads run into each other and have no corner between them.
            float corner = a < math.radians(160f) ? (nextWidth + width * math.cos(a)) * 0.5f / math.sin(a) : 0f;
            return math.max(0f, corner + radius / math.tan(a * 0.5f));
        }

        /* Closed lanes get no new agents; those already on them drive on. Saved with the roads. */
        public static void SetLaneClosed(EntityManager entities, in LaneKey lane, bool isClosed)
        {
            ref var states = ref GetLaneStates(entities);
            if (isClosed ? states.Closed.Add(lane) : states.Closed.Remove(lane)) states.Version++;
        }

        /* Agents that want to enter the lane wait before it, like at a red light. Not saved, and not kept when the road is
           merged into another one. For lights use SetTimers. */
        public static void SetLaneStopped(EntityManager entities, in LaneKey lane, bool isStopped)
        {
            ref var states = ref GetLaneStates(entities);
            if (isStopped) states.Stopped.Add(lane); else states.Stopped.Remove(lane);
        }

        /* Lights that stop and open the lanes of a road or junction. Replaces those it had, none = no lights. Saved with the roads. */
        public static void SetTimers(EntityManager entities, ref Entity road, NativeArray<ZoneLaneTimer> timers)
        {
            if (timers.Length > ZoneLaneTimer.MaxPerRoad) throw new ArgumentException($"At most {ZoneLaneTimer.MaxPerRoad} timers.");
            foreach (var timer in timers)
            {
                if (!(timer.OpenSeconds >= 0f && timer.StoppedSeconds >= 0f) || !math.all(math.isfinite(new float3(timer.OpenSeconds, timer.StoppedSeconds, timer.Offset))))
                    throw new ArgumentException("The time of a timer is not valid.");
            }
            using var copy = new NativeArray<ZoneLaneTimer>(timers, Allocator.Temp); // may come from a buffer that moves now
            GetCurrentRoadOrThrow(entities, ref road);
            road = GetOrMakeRuntimeRoad(entities, road);
            var buffer = entities.HasBuffer<ZoneLaneTimer>(road) ? entities.GetBuffer<ZoneLaneTimer>(road) : entities.AddBuffer<ZoneLaneTimer>(road);
            buffer.Clear();
            buffer.AddRange(copy);
        }

        private static void CopyTimers(EntityManager entities, Entity from, Entity to)
        {
            if (!entities.HasBuffer<ZoneLaneTimer>(from)) return;
            using var timers = entities.GetBuffer<ZoneLaneTimer>(from, true).ToNativeArray(Allocator.Temp);
            var buffer = entities.HasBuffer<ZoneLaneTimer>(to) ? entities.GetBuffer<ZoneLaneTimer>(to) : entities.AddBuffer<ZoneLaneTimer>(to);
            buffer.Clear();
            buffer.AddRange(timers);
        }

        /* Tags that count for the lane filters of agents besides those of the lane itself. Replaces those given before; none = as in the graph.
           Agents already on the lane drive on. Not saved. */
        public static void SetLaneTags(EntityManager entities, in LaneKey lane, ZoneGraphTagMask extraTags)
        {
            ref var states = ref GetLaneStates(entities);
            states.Tags.TryGetValue(lane, out var before);
            if (before == extraTags) return;
            if (extraTags.Mask == 0) states.Tags.Remove(lane); else states.Tags[lane] = extraTags;
            states.Version++;
        }

        /* Valid until the next change. */
        public static NativeHashSet<LaneKey>.ReadOnly GetClosedLanes(EntityManager entities) => GetLaneStates(entities).Closed.AsReadOnly();
        public static bool IsLaneStopped(EntityManager entities, in LaneKey lane) => GetLaneStates(entities).Stopped.Contains(lane);
        public static ZoneGraphTagMask GetLaneTags(EntityManager entities, in LaneKey lane) => GetLaneStates(entities).Tags.TryGetValue(lane, out var tags) ? tags : default;

        private static ref ZoneLaneStates GetLaneStates(EntityManager entities)
        {
            entities.CompleteDependencyBeforeRW<ZoneLaneStates>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAllRW<ZoneLaneStates>().WithOptions(EntityQueryOptions.IncludeSystems).Build(entities);
            return ref query.GetSingletonRW<ZoneLaneStates>().ValueRW;
        }

        private static ZoneLaneState GetLaneState(EntityManager entities, in LaneKey lane)
        {
            ref var states = ref GetLaneStates(entities);
            states.Tags.TryGetValue(lane, out var tags);
            return new ZoneLaneState { IsClosed = states.Closed.Contains(lane), IsStopped = states.Stopped.Contains(lane), Tags = tags };
        }

        private static void SetLaneState(EntityManager entities, in LaneKey lane, in ZoneLaneState state)
        {
            SetLaneClosed(entities, lane, state.IsClosed);
            SetLaneStopped(entities, lane, state.IsStopped);
            SetLaneTags(entities, lane, state.Tags);
        }

        /* Lanes of the road that have a state. */
        private static LaneKey[] GetChangedLanes(EntityManager entities, ulong road)
        {
            ref var states = ref GetLaneStates(entities);
            var result = new System.Collections.Generic.HashSet<LaneKey>();
            foreach (var key in states.Closed) if (key.Road == road) result.Add(key);
            foreach (var key in states.Stopped) if (key.Road == road) result.Add(key);
            foreach (var pair in states.Tags) if (pair.Key.Road == road) result.Add(pair.Key);
            var keys = new LaneKey[result.Count];
            result.CopyTo(keys);
            return keys;
        }

        internal static void ForgetLaneStates(EntityManager entities)
        {
            ref var states = ref GetLaneStates(entities);
            states.Closed.Clear();
            states.Stopped.Clear();
            states.Tags.Clear();
            states.Resets++;
            states.Version++;
        }

        /* The lanes that `drawn` would have, snapped to the roads around it. For the preview while the player drags; nothing is published, and a road
           being moved stays in the game until the change is made. `drawn` may use the ids of existing roads, which it then stands for. Roads that it could
           snap to are added to it and are in the result as well. The caller owns the blob. */
        public static BlobAssetReference<ZoneGraphStorage> BuildPreview(World world, ref ZoneRoadSet drawn)
        {
            var entities = world.EntityManager;
            var settings = GetSettings(world);
            entities.CompleteDependencyBeforeRO<ZoneRoad>();
            entities.CompleteDependencyBeforeRO<ZoneRoadPoint>();
            entities.CompleteDependencyBeforeRO<ZoneJunctionEntry>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(entities);
            // Two steps away: a neighbour may prefer another road.
            new AddNeighboursJob
            {
                RoadHandle = entities.GetComponentTypeHandle<ZoneRoad>(true), PointHandle = entities.GetBufferTypeHandle<ZoneRoadPoint>(true),
                EntryHandle = entities.GetBufferTypeHandle<ZoneJunctionEntry>(true), RuntimeHandle = entities.GetComponentTypeHandle<ZoneRuntimeRoad>(true),
                Replaced = GetRegistry(entities).Replaced, Roads = drawn, DrawnCount = drawn.Roads.Length, Radius = settings.SnapDistance * ZoneRoadSnapping.Reach,
            }.Run(query);
            drawn.Prepare(settings);
            return ZoneGraphBuilder.Build(drawn, settings, new ZoneGraphDataHandle(0, 0));
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct AddNeighboursJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<ZoneRoad> RoadHandle;
            [ReadOnly] public BufferTypeHandle<ZoneRoadPoint> PointHandle;
            [ReadOnly] public BufferTypeHandle<ZoneJunctionEntry> EntryHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRuntimeRoad> RuntimeHandle;
            [ReadOnly] public NativeHashSet<ulong> Replaced;
            public ZoneRoadSet Roads;
            public int DrawnCount;
            public float Radius;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var roads = chunk.GetNativeArray(ref RoadHandle);
                var points = chunk.GetBufferAccessor(ref PointHandle);
                bool hasEntries = chunk.Has(ref EntryHandle), isRuntime = chunk.Has(ref RuntimeHandle);
                var entries = hasEntries ? chunk.GetBufferAccessor(ref EntryHandle) : default;
                for (int i = 0; i < chunk.Count; i++)
                {
                    var road = roads[i];
                    if (road.Id == 0 || (!isRuntime && Replaced.Contains(road.Id)) || IsDrawn(road.Id)) continue;
                    if (road.Type == ZoneShapeType.Junction && hasEntries)
                    {
                        var own = entries[i].AsNativeArray();
                        bool isNear = false;
                        foreach (var entry in own) isNear |= IsNear(entry.Position);
                        if (isNear) Roads.AddJunction(road.Id, road.Tags, own);
                    }
                    else if (road.Type == ZoneShapeType.Spline && road.Profile.IsCreated && points[i].Length > 1
                             && (IsNear(points[i][0].Position) || IsNear(points[i][points[i].Length - 1].Position)))
                    {
                        Roads.Add(road.Id, road.Type, road.IsClosed, road.Tags, points[i].AsNativeArray(), ref road.Profile.Value);
                    }
                }
            }

            private bool IsDrawn(ulong id)
            {
                for (int i = 0; i < DrawnCount; i++)
                {
                    if (Roads.Roads[i].Id == id) return true;
                }
                return false;
            }

            private bool IsNear(float3 position)
            {
                for (int i = 0; i < DrawnCount; i++)
                {
                    var road = Roads.Roads[i];
                    if (road.PointsEnd > road.PointsBegin && (math.distance(Roads.Points[road.PointsBegin].Position, position) < Radius
                                                              || math.distance(Roads.Points[road.PointsEnd - 1].Position, position) < Radius)) return true;
                    for (int k = road.EntriesBegin; k < road.EntriesEnd; k++)
                    {
                        if (math.distance(Roads.Entries[k].Position, position) < Radius) return true;
                    }
                }
                return false;
            }
        }

        /* The road itself, or for a baked road a copy with the same id that replaces it. */
        private static Entity GetOrMakeRuntimeRoad(EntityManager entities, Entity road)
        {
            if (entities.HasComponent<ZoneRuntimeRoad>(road)) return road;
            var data = entities.GetComponentData<ZoneRoad>(road);
            if (data.Profile.IsCreated) data.Profile = GetRegistry(entities).GetOwnedProfile(data.Profile);
            using var points = entities.GetBuffer<ZoneRoadPoint>(road, true).ToNativeArray(Allocator.Temp);
            Entity copy;
            if (entities.HasBuffer<ZoneJunctionEntry>(road))
            {
                using var entries = entities.GetBuffer<ZoneJunctionEntry>(road, true).ToNativeArray(Allocator.Temp);
                int nextId = 0;
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    if (entry.Profile.IsCreated) entry.Profile = GetRegistry(entities).GetOwnedProfile(entry.Profile);
                    entries.AsSpan()[i] = entry;
                    nextId = math.max(nextId, entry.Id + 1);
                }
                copy = Create(entities, data, entries);
                entities.SetComponentData(copy, new ZoneRuntimeRoad { NextEntryId = nextId });
                entities.GetBuffer<ZoneRoadPoint>(copy).AddRange(points);
            }
            else copy = Create(entities, data, points);
            CopyTimers(entities, road, copy);
            MarkBakedRoadReplaced(entities, data.Id);
            return copy;
        }

        internal static ZoneGraphBuildSettings GetSettings(World world) =>
            world.Unmanaged.GetUnsafeSystemRef<ZoneGraphBuildSystem>(world.GetExistingSystem<ZoneGraphBuildSystem>()).Settings;

        internal static ref ZoneRoadRegistry GetRegistry(EntityManager entities)
        {
            entities.CompleteDependencyBeforeRW<ZoneRoadRegistry>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAllRW<ZoneRoadRegistry>().WithOptions(EntityQueryOptions.IncludeSystems).Build(entities);
            return ref query.GetSingletonRW<ZoneRoadRegistry>().ValueRW;
        }

        private static void MarkBakedRoadReplaced(EntityManager entities, ulong id) => GetRegistry(entities).Replace(id);

        private static void WritePoints(EntityManager entities, Entity road, NativeList<ZoneRoadPoint> points)
        {
            var buffer = entities.GetBuffer<ZoneRoadPoint>(road);
            buffer.Clear();
            buffer.AddRange(points.AsArray());
        }

        /* Only the ids of the ends matter, those between must just be different. */
        internal static void AssignPointIds(NativeArray<ZoneRoadPoint> points, ushort first, ushort last)
        {
            int next = 0;
            for (int i = 0; i < points.Length; i++)
            {
                while (next == first || next == last) next++;
                var point = points[i];
                point.Path = 0;
                point.Id = i == 0 ? first : i == points.Length - 1 ? last : (ushort)next++;
                points[i] = point;
            }
        }

        private static bool AreAtSamePlace(in ZoneRoadPoint a, in ZoneRoadPoint b) => math.distance(a.Position, b.Position) < 0.25f;

        /* One point from the end of a road and the start of the next one. */
        private static ZoneRoadPoint JoinPoints(in ZoneRoadPoint end, in ZoneRoadPoint start) => new ZoneRoadPoint
        {
            Position = (end.Position + start.Position) * 0.5f, HandleIn = end.HandleIn, HandleOut = start.HandleOut,
            Up = ZoneShapeUtilities.SafeDirection(end.Up + start.Up, end.Up), Id = end.Id,
        };

        private static void ReversePoints(NativeArray<ZoneRoadPoint> points)
        {
            for (int i = 0, k = points.Length - 1; i <= k; i++, k--)
            {
                ZoneRoadPoint a = points[i], b = points[k];
                (a.HandleIn, a.HandleOut) = (a.HandleOut, a.HandleIn);
                (b.HandleIn, b.HandleOut) = (b.HandleOut, b.HandleIn);
                points[i] = b;
                points[k] = a;
            }
        }

        internal static bool HaveSameLanes(ref LaneProfileBlobAsset a, ref LaneProfileBlobAsset b, bool isReversed)
        {
            int count = a.LaneDescriptions.Length;
            if (count != b.LaneDescriptions.Length) return false;
            for (int i = 0; i < count; i++)
            {
                if (a.LaneDescriptions[i] != (isReversed ? ZoneRoadSet.Mirror(b.LaneDescriptions[count - 1 - i]) : b.LaneDescriptions[i])) return false;
            }
            return true;
        }

        private struct FreeEnd
        {
            public ulong Road;
            public float3 Position, Inwards;
            public bool AtStart, IsBaked;
        }

        /* Entries of baked junctions do not know their road. Before the ends of a road change, the junctions that it may belong to get all their entries
           assigned, each to the road end that is there. Happens once per junction. */
        private static void AssignRoadsToJunctionEntries(EntityManager entities, ref Entity road)
        {
            GetCurrentRoadOrThrow(entities, ref road);
            using var ends = new NativeList<FreeEnd>(Allocator.TempJob);
            AddEnds(entities.GetComponentData<ZoneRoad>(road), entities.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), ends);
            if (ends.Length == 0) return;
            float maxDistance = math.max(GetSettings(entities.World).SnapDistance, 0.25f); // also when snapping is off
            using var toBind = FindJunctions(entities, 0, ends, maxDistance);
            if (toBind.Length == 0) return;

            using var openEntries = new NativeList<float3>(Allocator.TempJob);
            foreach (var junction in toBind)
            {
                foreach (var entry in entities.GetBuffer<ZoneJunctionEntry>(junction, true))
                {
                    if (entry.RoadId == 0) openEntries.Add(entry.Position);
                }
            }
            ends.Clear();
            entities.CompleteDependencyBeforeRO<ZoneRoadPoint>();
            using var query = new EntityQueryBuilder(Allocator.Temp).WithAll<ZoneRoad, ZoneRoadPoint>().Build(entities);
            new FindEndsJob
            {
                RoadHandle = entities.GetComponentTypeHandle<ZoneRoad>(true), PointHandle = entities.GetBufferTypeHandle<ZoneRoadPoint>(true),
                RuntimeHandle = entities.GetComponentTypeHandle<ZoneRuntimeRoad>(true), Replaced = GetRegistry(entities).Replaced,
                Near = openEntries, MaxDistance = maxDistance, Result = ends,
            }.Run(query);
            foreach (var junction in toBind)
            {
                var entries = entities.GetBuffer<ZoneJunctionEntry>(GetOrMakeRuntimeRoad(entities, junction)).AsNativeArray();
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    int end = entry.RoadId == 0 ? FindEnd(entry, ends, maxDistance) : -1;
                    if (end < 0) continue;
                    entry.RoadId = ends[end].Road;
                    entry.AtRoadStart = ends[end].AtStart;
                    entries[i] = entry;
                }
            }
        }

        /* The ends of all roads near the given places. A map may have a hundred thousand roads. */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct FindEndsJob : IJobChunk
        {
            [ReadOnly] public ComponentTypeHandle<ZoneRoad> RoadHandle;
            [ReadOnly] public BufferTypeHandle<ZoneRoadPoint> PointHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneRuntimeRoad> RuntimeHandle;
            [ReadOnly] public NativeHashSet<ulong> Replaced;
            [ReadOnly] public NativeList<float3> Near;
            public float MaxDistance;
            public NativeList<FreeEnd> Result;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                var roads = chunk.GetNativeArray(ref RoadHandle);
                var points = chunk.GetBufferAccessor(ref PointHandle);
                bool isRuntime = chunk.Has(ref RuntimeHandle);
                for (int i = 0; i < chunk.Count; i++)
                {
                    var own = points[i].AsNativeArray();
                    if (own.Length < 2 || (!IsNear(own[0].Position) && !IsNear(own[own.Length - 1].Position))) continue;
                    if (isRuntime || !Replaced.Contains(roads[i].Id)) AddEnds(roads[i], own, Result);
                }
            }

            private bool IsNear(float3 position)
            {
                foreach (var place in Near)
                {
                    if (math.distance(place, position) < MaxDistance) return true;
                }
                return false;
            }
        }

        private static void AddEnds(in ZoneRoad data, NativeArray<ZoneRoadPoint> points, NativeList<FreeEnd> ends)
        {
            if (data.Type != ZoneShapeType.Spline || data.IsClosed || points.Length < 2) return;
            for (int end = 0; end < 2; end++)
            {
                bool atStart = end == 0;
                float3 direction = ZoneShapeUtilities.GetEndDirection(points, atStart);
                ends.Add(new FreeEnd
                {
                    Road = data.Id, Position = points[atStart ? 0 : points.Length - 1].Position, Inwards = atStart ? -direction : direction, AtStart = atStart,
                    IsBaked = data.Id >> 63 != 0,
                });
            }
        }

        /* The nearest end that points into the junction. Roads of the scene come first: the junction was made for them. */
        private static int FindEnd(in ZoneJunctionEntry entry, in NativeList<FreeEnd> ends, float maxDistance)
        {
            int best = -1;
            float bestDistance = maxDistance;
            bool isBaked = false;
            float3 forward = math.normalizesafe(entry.Forward);
            for (int i = 0; i < ends.Length; i++)
            {
                float distance = math.distance(entry.Position, ends[i].Position);
                if (!(distance < maxDistance) || (isBaked && !ends[i].IsBaked) || (isBaked == ends[i].IsBaked && distance >= bestDistance)
                    || math.dot(forward, ends[i].Inwards) < 0.7f) continue;
                best = i;
                bestDistance = distance;
                isBaked = ends[i].IsBaked;
            }
            return best;
        }

        /* De Casteljau: both parts together have exactly the shape of the whole. */
        private static void CutCurve(in NativeList<ZoneRoadPoint> points, int curve, float t, out NativeList<ZoneRoadPoint> before, out NativeList<ZoneRoadPoint> after)
        {
            before = new NativeList<ZoneRoadPoint>(Allocator.Temp);
            after = new NativeList<ZoneRoadPoint>(Allocator.Temp);
            ZoneRoadPoint from = points[curve], to = points[curve + 1];
            float3 fromUp = ZoneShapeUtilities.SafeDirection(from.Up, math.up()), toUp = ZoneShapeUtilities.SafeDirection(to.Up, fromUp);
            var cut = new ZoneRoadPoint { Up = ZoneShapeUtilities.TurnUp(fromUp, toUp, t) };
            ZoneRoadPoint first = from, last = to;
            if (math.lengthsq(from.HandleOut) < ZoneShapeUtilities.SamePlaceSq && math.lengthsq(to.HandleIn) < ZoneShapeUtilities.SamePlaceSq)
            {
                cut.Position = math.lerp(from.Position, to.Position, t);
            }
            else
            {
                float3 p0 = from.Position, p1 = p0 + from.HandleOut, p3 = to.Position, p2 = p3 + to.HandleIn;
                float3 a = math.lerp(p0, p1, t), b = math.lerp(p1, p2, t), c = math.lerp(p2, p3, t), d = math.lerp(a, b, t), e = math.lerp(b, c, t);
                cut.Position = math.lerp(d, e, t);
                cut.HandleIn = d - cut.Position;
                cut.HandleOut = e - cut.Position;
                first.HandleOut = a - p0;
                last.HandleIn = c - p3;
            }

            // A cut on a control point: a curve without length would have no direction.
            bool isAtFrom = IsZeroLengthCurve(first, cut), isAtTo = !isAtFrom && IsZeroLengthCurve(cut, last);
            for (int i = 0; i < curve; i++) before.Add(points[i]);
            before.Add(isAtFrom || isAtTo ? from : first);
            if (!isAtFrom) before.Add(isAtTo ? to : cut);
            if (!isAtTo) after.Add(isAtFrom ? from : cut);
            after.Add(isAtFrom || isAtTo ? to : last);
            for (int i = curve + 2; i < points.Length; i++) after.Add(points[i]);
        }

        private static bool IsZeroLengthCurve(in ZoneRoadPoint from, in ZoneRoadPoint to)
        {
            const float tolerance = 1e-3f;
            return math.distance(from.Position, to.Position) < tolerance && math.length(from.HandleOut) < tolerance && math.length(to.HandleIn) < tolerance;
        }

        /* Shortens one end by the given length along the road. False if hardly anything would be left. */
        internal static bool ShortenEnd(NativeList<ZoneRoadPoint> points, float length, bool atStart)
        {
            const int steps = 32;
            float total = 0f;
            for (int pass = 0; pass < 2; pass++)
            {
                // first the whole length, then the place of the cut, both measured along the same chords
                float target = atStart ? length : total - length, passed = 0f;
                if (pass == 1 && total - length < MinLength) return false;
                if (pass == 1 && length <= 0f) return true;
                for (int i = 0; i < points.Length - 1; i++)
                {
                    float3 previous = points[i].Position;
                    for (int k = 1; k <= steps; k++)
                    {
                        float3 position = EvaluateCurve(points[i], points[i + 1], (float)k / steps);
                        float step = math.distance(previous, position);
                        if (pass == 1 && passed + step >= target)
                        {
                            CutCurve(points, i, (k - 1 + (step > 0f ? (target - passed) / step : 0f)) / steps, out var before, out var after);
                            points.Clear();
                            points.AddRange((atStart ? after : before).AsArray());
                            return true;
                        }
                        passed += step;
                        previous = position;
                    }
                }
                total = passed;
            }
            return false;
        }

        internal static float3 EvaluateCurve(in ZoneRoadPoint from, in ZoneRoadPoint to, float t)
        {
            if (math.lengthsq(from.HandleOut) < ZoneShapeUtilities.SamePlaceSq && math.lengthsq(to.HandleIn) < ZoneShapeUtilities.SamePlaceSq)
            {
                return math.lerp(from.Position, to.Position, t); // as in SamplePath
            }
            float s = 1f - t;
            return s * s * s * from.Position + 3f * s * s * t * (from.Position + from.HandleOut) + 3f * s * t * t * (to.Position + to.HandleIn) + t * t * t * to.Position;
        }

        /* Key of the lane with the given place in the profile, None for spacers. */
        internal static LaneKey GetLaneKey(in ZoneRoad road, ushort first, ushort last, int lane)
        {
            ref var lanes = ref road.Profile.Value.LaneDescriptions;
            if (lanes[lane]._direction == ZoneLaneDirection.None) return default;
            bool hasIds = true;
            for (int i = 0; i < lanes.Length; i++)
            {
                for (int k = i + 1; k < lanes.Length; k++) hasIds &= lanes[i]._id != lanes[k]._id;
            }
            if (road.IsClosed) last = first;
            bool isForward = lanes[lane]._direction == ZoneLaneDirection.Forward;
            return new LaneKey { Road = road.Id, StartEntry = isForward ? first : last, EndEntry = isForward ? last : first, Ordinal = hasIds ? lanes[lane]._id : (uint)lane };
        }

        /* By place in the profile. */
        private static ZoneLaneState[] GetLaneStates(EntityManager entities, in ZoneRoad road, ushort first, ushort last)
        {
            var result = new ZoneLaneState[road.Profile.Value.LaneDescriptions.Length];
            for (int i = 0; i < result.Length; i++) result[i] = GetLaneState(entities, GetLaneKey(road, first, last, i));
            return result;
        }

        private static void SetLaneStates(EntityManager entities, in ZoneRoad road, ushort first, ushort last, ZoneLaneState[] states)
        {
            for (int i = 0; i < states.Length; i++)
            {
                if (!states[i].IsDefault) SetLaneState(entities, GetLaneKey(road, first, last, i), states[i]);
            }
        }

        private static void ForgetLaneStatesOfRoad(EntityManager entities, in ZoneRoad road, ushort first, ushort last)
        {
            for (int i = 0; i < road.Profile.Value.LaneDescriptions.Length; i++) SetLaneState(entities, GetLaneKey(road, first, last, i), default);
        }

        /* Junction entries follow the end of a road that now belongs to another one. */
        private static void ReassignJunctionEntry(EntityManager entities, ZoneRoadEnd from, ZoneRoadEnd to)
        {
            ulong fromId = entities.GetComponentData<ZoneRoad>(from.Road).Id, toId = entities.GetComponentData<ZoneRoad>(to.Road).Id;
            using var none = new NativeList<FreeEnd>(Allocator.TempJob);
            using var junctions = FindJunctions(entities, fromId, none, 0f);
            foreach (var junction in junctions)
            {
                var entries = entities.GetBuffer<ZoneJunctionEntry>(junction, true).AsNativeArray();
                for (int i = 0; i < entries.Length; i++)
                {
                    var entry = entries[i];
                    if (entry.RoadId != fromId || entry.AtRoadStart != from.AtStart) continue;
                    entry.RoadId = toId;
                    entry.AtRoadStart = to.AtStart;
                    var buffer = entities.GetBuffer<ZoneJunctionEntry>(junction);
                    buffer[i] = entry;
                    entries = buffer.AsNativeArray();
                }
            }
        }
    }
}
