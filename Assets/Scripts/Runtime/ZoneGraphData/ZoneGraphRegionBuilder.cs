using System;
using System.Collections.Generic;
using Data;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* What the builder remembers between two builds, so that an edit costs the same on a small and on a large map. Belongs to the jobs
       while a build runs. */
    internal struct ZoneBuildState : IDisposable
    {
        public struct Road
        {
            public ZoneRoadCopy Copy;
            public uint2 Hash;
            /* Chunk that the entity was found in. Cleared while it is not known whether the road still exists. */
            public ulong Chunk;
            public bool HasChunk;
            /* Of the road after snapping, and what was built from it. */
            public bool IsBuilt;
            public uint2 BuiltHash;
            public RoadGeometry Geometry;
            /* -1 without usable geometry. */
            public int Region;

            public readonly ulong Id => Copy.Road.Id;
        }

        public struct Chunk
        {
            /* Order version and change versions. Compared for equality only: they wrap around. */
            public uint4 Versions;
            public UnsafeList<ulong> Roads;
        }

        /* End of a road or entry of a junction, as drawn. */
        public struct Connector
        {
            public float3 Position;
            public int Road;
        }

        /* With gaps, listed in FreeRoads. */
        public NativeList<Road> Roads;
        public NativeList<int> FreeRoads;
        public NativeHashMap<ulong, int> RoadIndex;
        /* Cells are as large as the reach of snapping. */
        public NativeParallelMultiHashMap<int3, Connector> Connectors;
        /* By sequence number, which is never used twice. */
        public NativeHashMap<ulong, Chunk> Chunks;
        public NativeHashMap<int2, int> RegionOfCell;
        /* Also of free regions. */
        public NativeList<int2> CellOfRegion;
        public NativeList<int> FreeRegions;

        public ZoneBuildState(AllocatorManager.AllocatorHandle allocator)
        {
            Roads = new NativeList<Road>(allocator);
            FreeRoads = new NativeList<int>(allocator);
            RoadIndex = new NativeHashMap<ulong, int>(16, allocator);
            Connectors = new NativeParallelMultiHashMap<int3, Connector>(16, allocator);
            Chunks = new NativeHashMap<ulong, Chunk>(16, allocator);
            RegionOfCell = new NativeHashMap<int2, int>(16, allocator);
            CellOfRegion = new NativeList<int2>(allocator);
            FreeRegions = new NativeList<int>(allocator);
        }

        public void Clear()
        {
            foreach (var pair in RoadIndex)
            {
                Roads[pair.Value].Copy.Dispose();
                Roads[pair.Value].Geometry.Dispose();
            }
            foreach (var pair in Chunks) pair.Value.Roads.Dispose();
            Roads.Clear();
            FreeRoads.Clear();
            RoadIndex.Clear();
            Connectors.Clear();
            Chunks.Clear();
            RegionOfCell.Clear();
            CellOfRegion.Clear();
            FreeRegions.Clear();
        }

        public void Dispose()
        {
            Clear();
            Roads.Dispose();
            FreeRoads.Dispose();
            RoadIndex.Dispose();
            Connectors.Dispose();
            Chunks.Dispose();
            RegionOfCell.Dispose();
            CellOfRegion.Dispose();
            FreeRegions.Dispose();
        }
    }

    internal struct ZoneBuildReport
    {
        public int DroppedRoads, SampledRoads, BuiltRegions;
        /* A road appeared whose id another loaded road has. Only looking at all roads can tell which one stays. */
        public bool HasNewDoubles;
    }

    /* One build in the background: copies the roads that changed, builds them and the regions they are or were in, and joins the result with the
       untouched regions of the graph before. The lanes and links are always those of ZoneGraphBuilder for all roads; only
       the order of the links of a lane depends on the regions: links across a border come last. */
    internal struct ZoneGraphRegionBuild
    {
        public struct SeenChunk
        {
            public ulong Number;
            public uint4 Versions;
            public bool IsCopied;
            /* Range in Copied.Roads. */
            public int RoadsBegin, RoadsEnd;
        }

        /* Region that is built again, and the range of its roads in Members. */
        public struct DirtyRegion
        {
            public int Region;
            public int MembersBegin, MembersEnd;
        }

        public struct Link
        {
            public int Region, OtherRegion;
            public ulong OtherRoad;
            public ZoneBorderLink Data;
        }

        private NativeList<ulong> _newlyReplaced;
        private NativeList<SeenChunk> _chunks;
        /* Roads of changed chunks, as they are in the world. */
        private ZoneRoadSet _copied;
        /* Roads that may have changed after snapping, and those that they could snap to. */
        private ZoneRoadSet _roads;
        private NativeList<int> _roadsToBuild;
        private NativeList<uint2> _hashes;
        private NativeList<RoadGeometry> _geometry;
        /* Regions that lost a road. */
        private NativeList<int> _regionsToBuild;
        private NativeReference<ZoneBuildReport> _report;
        private NativeList<DirtyRegion> _dirty;
        private NativeList<int> _members;
        private NativeList<BlobAssetReference<ZoneGraphStorage>> _storages;
        private NativeList<UnsafeList<Link>> _links;
        /* Not created if nothing changed. */
        private NativeReference<ZoneGraphUpdate> _update;

        public JobHandle Handle { get; private set; }

        public ZoneBuildReport Report => _report.Value;
        public ZoneGraphUpdate Update => _update.Value;

        public struct Input
        {
            public ZoneBuildState State;
            /* The newest graph. Must stay alive until the build is done, which holds because it is only freed when the result of this build is published. */
            public ZoneGraph Previous;
            public ZoneGraphBuildSettings Settings;
            public uint Generation;
            /* Forget everything: the settings changed. */
            public bool IsReset;
            /* Look at all roads, not only at those in changed chunks. */
            public bool LookAtAll;
            /* Baked roads whose entity does not count any more. */
            public NativeArray<ulong> NewlyReplaced;
        }

        /* `state.Dependency` gets only the copy job. Everything that writes roads would wait for the other jobs too. */
        public static ZoneGraphRegionBuild Schedule(ref SystemState state, EntityQuery query, CollectRoadsJob collect, in Input input, JobHandle dependency)
        {
            const Allocator allocator = Allocator.Persistent; // a build may take longer than the four frames of TempJob
            var build = new ZoneGraphRegionBuild
            {
                _newlyReplaced = new NativeList<ulong>(allocator), _chunks = new NativeList<SeenChunk>(allocator), _copied = new ZoneRoadSet(allocator),
                _roads = new ZoneRoadSet(allocator), _roadsToBuild = new NativeList<int>(allocator), _hashes = new NativeList<uint2>(allocator),
                _geometry = new NativeList<RoadGeometry>(allocator), _regionsToBuild = new NativeList<int>(allocator),
                _report = new NativeReference<ZoneBuildReport>(allocator), _dirty = new NativeList<DirtyRegion>(allocator), _members = new NativeList<int>(allocator),
                _storages = new NativeList<BlobAssetReference<ZoneGraphStorage>>(allocator), _links = new NativeList<UnsafeList<Link>>(allocator),
                _update = new NativeReference<ZoneGraphUpdate>(allocator),
            };
            build._newlyReplaced.AddRange(input.NewlyReplaced);

            collect.Known = input.State.Chunks;
            collect.CopyAll = input.IsReset || input.LookAtAll;
            collect.Chunks = build._chunks;
            collect.Roads = build._copied;
            state.Dependency = collect.Schedule(query, state.Dependency);

            var handle = new FindChangesJob
            {
                State = input.State, Settings = input.Settings, IsReset = input.IsReset, NewlyReplaced = build._newlyReplaced, Chunks = build._chunks, Copied = build._copied,
                Roads = build._roads, RoadsToBuild = build._roadsToBuild, Hashes = build._hashes, Geometry = build._geometry, RegionsToBuild = build._regionsToBuild,
                Report = build._report, Update = build._update, Generation = input.Generation, Previous = input.Previous,
            }.Schedule(JobHandle.CombineDependencies(state.Dependency, dependency));

            // Even if everything changed, not more batches than half the workers: the game needs the others while a build runs.
            int workers = math.max(1, JobsUtility.JobWorkerCount / 2);
            int roadBatch = math.max(8, query.CalculateEntityCountWithoutFiltering() / workers + 1);
            handle = BuildRoadJob.Schedule(build._roads, input.Settings, build._roadsToBuild, build._geometry, allocator, roadBatch, handle);
            handle = new AssignRegionsJob
            {
                State = input.State, Settings = input.Settings, IsReset = input.IsReset, Previous = input.Previous, Roads = build._roads.Roads, RoadsToBuild = build._roadsToBuild,
                Hashes = build._hashes, Geometry = build._geometry, RegionsToBuild = build._regionsToBuild, Dirty = build._dirty, Members = build._members,
                Storages = build._storages, Links = build._links, Report = build._report, Update = build._update,
            }.Schedule(handle);
            int regionBatch = input.Previous.IsCreated ? math.max(4, input.Previous.Regions.Length / workers + 1) : 16;
            handle = new BuildRegionJob
            {
                Roads = input.State.Roads.AsDeferredJobArray(), Settings = input.Settings, Generation = input.Generation, Dirty = build._dirty.AsDeferredJobArray(),
                Members = build._members.AsDeferredJobArray(), Storages = build._storages.AsDeferredJobArray(),
            }.Schedule(build._dirty, regionBatch, handle);
            handle = new MakeTableJob
            {
                Previous = input.Previous, IsReset = input.IsReset, Generation = input.Generation, CellOfRegion = input.State.CellOfRegion, Dirty = build._dirty, Storages = build._storages,
                Update = build._update,
            }.Schedule(handle);
            handle = new FindBorderLinksJob
            {
                Update = build._update, Settings = input.Settings, Dirty = build._dirty.AsDeferredJobArray(), Links = build._links.AsDeferredJobArray(),
            }.Schedule(build._dirty, regionBatch, handle);
            build.Handle = new MakeBordersJob
            {
                Previous = input.Previous, Generation = input.Generation, Dirty = build._dirty, Links = build._links, Update = build._update,
            }.Schedule(handle);
            JobHandle.ScheduleBatchedJobs();
            return build;
        }

        /* After Handle is completed. The update is not freed. */
        public void Dispose()
        {
            _newlyReplaced.Dispose();
            _chunks.Dispose();
            _copied.Dispose();
            _roads.Dispose();
            _roadsToBuild.Dispose();
            _hashes.Dispose();
            _geometry.Dispose();
            _regionsToBuild.Dispose();
            _report.Dispose();
            _dirty.Dispose();
            _members.Dispose();
            _storages.Dispose();
            _links.Dispose();
            _update.Dispose();
        }
    }

    /* Copies the roads of all chunks that changed since the last build. */
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct CollectRoadsJob : IJobChunk
    {
        [ReadOnly] public ComponentTypeHandle<ZoneRoad> RoadHandle;
        [ReadOnly] public BufferTypeHandle<ZoneRoadPoint> PointHandle;
        [ReadOnly] public BufferTypeHandle<ZoneJunctionEntry> EntryHandle;
        [ReadOnly] public ComponentTypeHandle<ZoneRuntimeRoad> RuntimeHandle;
        [ReadOnly] public NativeHashSet<ulong> Replaced;
        [ReadOnly] public NativeHashMap<ulong, ZoneBuildState.Chunk> Known;
        public bool CopyAll;
        public NativeList<ZoneGraphRegionBuild.SeenChunk> Chunks;
        public ZoneRoadSet Roads;

        public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
        {
            bool hasEntries = chunk.Has(ref EntryHandle), isRuntime = chunk.Has(ref RuntimeHandle);
            var seen = new ZoneGraphRegionBuild.SeenChunk
            {
                Number = chunk.SequenceNumber, RoadsBegin = Roads.Roads.Length,
                Versions = new uint4(chunk.GetOrderVersion(), chunk.GetChangeVersion(ref RoadHandle), chunk.GetChangeVersion(ref PointHandle),
                    hasEntries ? chunk.GetChangeVersion(ref EntryHandle) : 0),
            };
            seen.IsCopied = CopyAll || !Known.TryGetValue(seen.Number, out var known) || math.any(known.Versions != seen.Versions);
            if (seen.IsCopied)
            {
                var roads = chunk.GetNativeArray(ref RoadHandle);
                var points = chunk.GetBufferAccessor(ref PointHandle);
                var entries = hasEntries ? chunk.GetBufferAccessor(ref EntryHandle) : default;
                for (int i = 0; i < chunk.Count; i++)
                {
                    var road = roads[i];
                    if (road.Id == 0 || (!isRuntime && Replaced.Contains(road.Id))) continue;
                    if (road.Type == ZoneShapeType.Junction)
                    {
                        if (hasEntries) Roads.AddJunction(road.Id, road.Tags, entries[i].AsNativeArray());
                        continue;
                    }
                    if (!road.Profile.IsCreated) continue;
                    Roads.Add(road.Id, road.Type, road.IsClosed, road.Tags, points[i].AsNativeArray(), ref road.Profile.Value);
                }
            }
            seen.RoadsEnd = Roads.Roads.Length;
            Chunks.Add(seen);
        }
    }

    /* Updates the copies of the roads, snaps every road that may have moved by that, and finds those that must be built. */
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct FindChangesJob : IJob
    {
        public ZoneBuildState State;
        public ZoneGraphBuildSettings Settings;
        public bool IsReset;
        public uint Generation;
        public ZoneGraph Previous;
        [ReadOnly] public NativeList<ulong> NewlyReplaced;
        [ReadOnly] public NativeList<ZoneGraphRegionBuild.SeenChunk> Chunks;
        [ReadOnly] public ZoneRoadSet Copied;
        public ZoneRoadSet Roads;
        public NativeList<int> RoadsToBuild;
        public NativeList<uint2> Hashes;
        public NativeList<RoadGeometry> Geometry;
        public NativeList<int> RegionsToBuild;
        public NativeReference<ZoneBuildReport> Report;
        public NativeReference<ZoneGraphUpdate> Update;

        public void Execute()
        {
            if (IsReset) State.Clear();
            var report = new ZoneBuildReport();
            var update = ZoneGraphUpdate.Create(Allocator.Persistent);
            update.IsReset = IsReset;
            float reach = Settings.SnapDistance * ZoneRoadSnapping.Reach;
            var changed = new NativeList<int>(Allocator.Temp);
            // where road ends were or are now; roads near them may snap in another way
            var places = new NativeList<float3>(Allocator.Temp);

            var uncertain = ForgetChunks();
            AddCopies(ref report, changed, places, reach);
            bool isRemoved = false;
            foreach (ulong id in uncertain)
            {
                if (!State.RoadIndex.TryGetValue(id, out int index) || State.Roads[index].HasChunk) continue;
                var road = State.Roads[index];
                RemoveConnectors(index, places, reach);
                if (road.Region >= 0)
                {
                    RegionsToBuild.Add(road.Region);
                    update.Moves.Add(new ZoneGraphUpdate.RoadMove { Road = id, Region = -1 });
                }
                road.Copy.Dispose();
                road.Geometry.Dispose();
                State.Roads[index] = default;
                State.RoadIndex.Remove(id);
                State.FreeRoads.Add(index);
                isRemoved = true;
            }

            SnapAndCompare(changed, places, reach);
            report.SampledRoads = RoadsToBuild.Length;
            Report.Value = report;
            // Write access alone marks a road as changed. Every new graph costs all agents a look, so be sure.
            if (RoadsToBuild.Length > 0 || isRemoved || (IsReset && Previous.IsCreated)) Update.Value = update;
            else update.Abandon();
        }

        /* Roads of chunks that changed or are gone may be gone too. Returns their ids. */
        private NativeList<ulong> ForgetChunks()
        {
            var uncertain = new NativeList<ulong>(Allocator.Temp);
            foreach (ulong id in NewlyReplaced) Forget(id, uncertain);
            var untouched = new NativeHashSet<ulong>(math.max(1, Chunks.Length), Allocator.Temp);
            foreach (var chunk in Chunks)
            {
                if (!chunk.IsCopied) untouched.Add(chunk.Number);
            }
            var outdated = new NativeList<ulong>(Allocator.Temp);
            foreach (var pair in State.Chunks)
            {
                if (untouched.Contains(pair.Key)) continue;
                outdated.Add(pair.Key);
                foreach (ulong id in pair.Value.Roads)
                {
                    // the road may be known from another chunk by now
                    if (State.RoadIndex.TryGetValue(id, out int index) && State.Roads[index].Chunk == pair.Key) Forget(id, uncertain);
                }
                pair.Value.Roads.Dispose();
            }
            foreach (ulong number in outdated) State.Chunks.Remove(number);
            return uncertain;
        }

        private void Forget(ulong id, NativeList<ulong> uncertain)
        {
            if (!State.RoadIndex.TryGetValue(id, out int index)) return;
            State.Roads.ElementAt(index).HasChunk = false;
            uncertain.Add(id);
        }

        private void AddCopies(ref ZoneBuildReport report, NativeList<int> changed, NativeList<float3> places, float reach)
        {
            var found = new NativeList<Found>(Copied.Roads.Length, Allocator.Temp);
            foreach (var chunk in Chunks)
            {
                if (!chunk.IsCopied) continue;
                var known = new ZoneBuildState.Chunk { Versions = chunk.Versions, Roads = new UnsafeList<ulong>(math.max(1, chunk.RoadsEnd - chunk.RoadsBegin), Allocator.Persistent) };
                for (int i = chunk.RoadsBegin; i < chunk.RoadsEnd; i++)
                {
                    known.Roads.Add(Copied.Roads[i].Id);
                    found.Add(new Found { Id = Copied.Roads[i].Id, Chunk = chunk.Number, Copy = i });
                }
                State.Chunks.Add(chunk.Number, known);
            }
            found.Sort(new Found());

            var settings = ZoneGraphBuildSettings.Default; // only the roads themselves are compared here
            for (int i = 0; i < found.Length; i++)
            {
                if (i > 0 && found[i].Id == found[i - 1].Id)
                {
                    report.DroppedRoads++;
                    continue;
                }
                uint2 hash = Copied.Hash(found[i].Copy, settings);
                if (State.RoadIndex.TryGetValue(found[i].Id, out int index))
                {
                    ref var road = ref State.Roads.ElementAt(index);
                    if (road.HasChunk)
                    {
                        report.HasNewDoubles = true;
                        continue;
                    }
                    road.HasChunk = true;
                    road.Chunk = found[i].Chunk;
                    if (math.all(road.Hash == hash)) continue;
                    RemoveConnectors(index, places, reach);
                    road.Copy.Dispose();
                    road.Copy = Copied.Copy(found[i].Copy, Allocator.Persistent);
                    road.Hash = hash;
                }
                else
                {
                    var road = new ZoneBuildState.Road { Copy = Copied.Copy(found[i].Copy, Allocator.Persistent), Hash = hash, Chunk = found[i].Chunk, HasChunk = true, Region = -1 };
                    if (State.FreeRoads.Length > 0)
                    {
                        index = State.FreeRoads[State.FreeRoads.Length - 1];
                        State.FreeRoads.RemoveAt(State.FreeRoads.Length - 1);
                        State.Roads[index] = road;
                    }
                    else
                    {
                        index = State.Roads.Length;
                        State.Roads.Add(road);
                    }
                    State.RoadIndex.Add(found[i].Id, index);
                }
                changed.Add(index);
                var connectors = GetConnectors(index);
                foreach (var position in connectors)
                {
                    places.Add(position);
                    if (reach > 0f) State.Connectors.Add(Cell(position, reach), new ZoneBuildState.Connector { Position = position, Road = index });
                }
            }
        }

        private struct Found : IComparer<Found>
        {
            public ulong Id, Chunk;
            public int Copy;
            public int Compare(Found a, Found b) => a.Id != b.Id ? a.Id.CompareTo(b.Id) : a.Copy.CompareTo(b.Copy);
        }

        private void SnapAndCompare(in NativeList<int> changed, in NativeList<float3> places, float reach)
        {
            var affected = new NativeHashSet<int>(math.max(16, changed.Length), Allocator.Temp);
            foreach (int index in changed) affected.Add(index);
            AddNear(places, reach, affected);
            if (affected.IsEmpty) return;

            // their neighbours take part in snapping, but only to have the right effect on them
            var all = new NativeHashSet<int>(affected.Count * 2, Allocator.Temp);
            var ends = new NativeList<float3>(Allocator.Temp);
            foreach (int index in affected)
            {
                all.Add(index);
                ends.AddRange(GetConnectors(index).AsArray());
            }
            AddNear(ends, reach, all);
            foreach (int index in all) Roads.Add(State.Roads[index].Copy);
            Roads.Prepare(Settings); // sorts by id, so the order of the sets does not matter

            Geometry.Resize(Roads.Roads.Length, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < Roads.Roads.Length; i++)
            {
                int index = State.RoadIndex[Roads.Roads[i].Id];
                if (!affected.Contains(index)) continue;
                uint2 hash = Roads.Hash(i, Settings);
                if (State.Roads[index].IsBuilt && math.all(State.Roads[index].BuiltHash == hash)) continue;
                RoadsToBuild.Add(i);
                Hashes.Add(hash);
            }
        }

        private void AddNear(in NativeList<float3> positions, float reach, NativeHashSet<int> roads)
        {
            if (!(reach > 0f)) return;
            foreach (var position in positions)
            {
                var center = Cell(position, reach);
                for (int i = 0; i < 27; i++)
                {
                    foreach (var connector in State.Connectors.GetValuesForKey(center + new int3(i % 3, i / 3 % 3, i / 9) - 1))
                    {
                        if (math.distance(connector.Position, position) < reach) roads.Add(connector.Road);
                    }
                }
            }
        }

        private void RemoveConnectors(int index, NativeList<float3> places, float reach)
        {
            foreach (var position in GetConnectors(index))
            {
                places.Add(position);
                if (!(reach > 0f)) continue;
                var cell = Cell(position, reach);
                if (!State.Connectors.TryGetFirstValue(cell, out var connector, out var iterator)) continue;
                do
                {
                    if (connector.Road != index || math.any(connector.Position != position)) continue;
                    State.Connectors.Remove(iterator);
                    break;
                } while (State.Connectors.TryGetNextValue(out connector, ref iterator));
            }
        }

        private NativeList<float3> GetConnectors(int index)
        {
            var copy = State.Roads[index].Copy;
            var result = new NativeList<float3>(2, Allocator.Temp);
            if (copy.Road.Type == ZoneShapeType.Junction)
            {
                foreach (var entry in copy.Entries) result.Add(entry.Position);
            }
            else if (copy.Road.Type == ZoneShapeType.Spline && !copy.Road.IsClosed && copy.Points.Length > 1)
            {
                result.Add(copy.Points[0].Position);
                result.Add(copy.Points[copy.Points.Length - 1].Position);
            }
            for (int i = result.Length - 1; i >= 0; i--)
            {
                if (!math.all(math.isfinite(result[i]))) result.RemoveAt(i); // broken input, does not snap
            }
            return result;
        }

        private static int3 Cell(float3 position, float size) => (int3)math.floor(position / size);
    }

    /* Takes over the new geometry and lists the regions to build with their roads. */
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct AssignRegionsJob : IJob
    {
        public ZoneBuildState State;
        public ZoneGraphBuildSettings Settings;
        public bool IsReset;
        public ZoneGraph Previous;
        [ReadOnly] public NativeList<ZoneRoadSet.Road> Roads;
        [ReadOnly] public NativeList<int> RoadsToBuild;
        [ReadOnly] public NativeList<uint2> Hashes;
        [ReadOnly] public NativeList<RoadGeometry> Geometry;
        [ReadOnly] public NativeList<int> RegionsToBuild;
        public NativeList<ZoneGraphRegionBuild.DirtyRegion> Dirty;
        public NativeList<int> Members;
        public NativeList<BlobAssetReference<ZoneGraphStorage>> Storages;
        public NativeList<UnsafeList<ZoneGraphRegionBuild.Link>> Links;
        public NativeReference<ZoneBuildReport> Report;
        public NativeReference<ZoneGraphUpdate> Update;

        private struct Member : IComparer<Member>
        {
            public int Region;
            public ulong Id;
            public int Road;
            public int Compare(Member a, Member b) => a.Region != b.Region ? a.Region.CompareTo(b.Region) : a.Id.CompareTo(b.Id);
        }

        public void Execute()
        {
            var update = Update.Value;
            if (!update.Moves.IsCreated) return;
            var dirty = new NativeHashSet<int>(16, Allocator.Temp);
            foreach (int region in RegionsToBuild) dirty.Add(region);
            if (IsReset && Previous.IsCreated)
            {
                for (int i = 0; i < Previous.Regions.Length; i++)
                {
                    if (Previous.Regions[i].Storage.IsCreated) dirty.Add(i);
                }
            }

            var members = new NativeList<Member>(Allocator.Temp);
            for (int i = 0; i < RoadsToBuild.Length; i++)
            {
                var geometry = Geometry[RoadsToBuild[i]];
                int index = State.RoadIndex[Roads[RoadsToBuild[i]].Id];
                ref var road = ref State.Roads.ElementAt(index);
                road.Geometry.Dispose();
                road.Geometry = geometry;
                road.IsBuilt = true;
                road.BuiltHash = Hashes[i];
                int before = road.Region;
                road.Region = geometry.HasZone ? GetRegion(geometry.Zone.Bounds) : -1;
                if (before >= 0) dirty.Add(before);
                if (road.Region >= 0)
                {
                    dirty.Add(road.Region);
                    members.Add(new Member { Region = road.Region, Id = road.Id, Road = index });
                }
                if (before != road.Region) update.Moves.Add(new ZoneGraphUpdate.RoadMove { Road = road.Id, Region = road.Region });
            }

            // the other roads of these regions are listed in their last storage
            foreach (int region in dirty)
            {
                if (!Previous.IsCreated || region >= Previous.Regions.Length || !Previous.Regions[region].Storage.IsCreated) continue;
                ref var zones = ref Previous.Regions[region].Storage.Value.Zones;
                for (int i = 0; i < zones.Length; i++)
                {
                    if (State.RoadIndex.TryGetValue(zones[i].RoadId, out int index) && State.Roads[index].Region == region)
                        members.Add(new Member { Region = region, Id = zones[i].RoadId, Road = index });
                }
            }
            members.Sort(new Member());

            var order = dirty.ToNativeArray(Allocator.Temp);
            order.Sort();
            int next = 0;
            foreach (int region in order)
            {
                int begin = Members.Length;
                for (; next < members.Length && members[next].Region == region; next++)
                {
                    if (Members.Length == begin || Members[Members.Length - 1] != members[next].Road) Members.Add(members[next].Road); // no road twice
                }
                Dirty.Add(new ZoneGraphRegionBuild.DirtyRegion { Region = region, MembersBegin = begin, MembersEnd = Members.Length });
                if (Members.Length > begin || region >= State.CellOfRegion.Length || IsReset) continue;
                State.RegionOfCell.Remove(State.CellOfRegion[region]);
                State.FreeRegions.Add(region);
            }
            Storages.Resize(Dirty.Length, NativeArrayOptions.ClearMemory);
            Links.Resize(Dirty.Length, NativeArrayOptions.ClearMemory);
            var report = Report.Value;
            report.BuiltRegions = Dirty.Length;
            Report.Value = report;
            Update.Value = update;
        }

        private int GetRegion(in MinMaxAABB bounds)
        {
            var cell = Settings.RegionSize > 0f ? (int2)math.floor(((bounds.Min + bounds.Max) * 0.5f).xz / Settings.RegionSize) : int2.zero;
            if (State.RegionOfCell.TryGetValue(cell, out int region)) return region;
            if (State.FreeRegions.Length > 0)
            {
                region = State.FreeRegions[State.FreeRegions.Length - 1];
                State.FreeRegions.RemoveAt(State.FreeRegions.Length - 1);
                State.CellOfRegion[region] = cell;
            }
            else
            {
                region = State.CellOfRegion.Length;
                State.CellOfRegion.Add(cell);
            }
            State.RegionOfCell.Add(cell, region);
            return region;
        }
    }

    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct BuildRegionJob : IJobParallelForDefer
    {
        [ReadOnly] public NativeArray<ZoneBuildState.Road> Roads;
        public ZoneGraphBuildSettings Settings;
        public uint Generation;
        [ReadOnly] public NativeArray<ZoneGraphRegionBuild.DirtyRegion> Dirty;
        [ReadOnly] public NativeArray<int> Members;
        public NativeArray<BlobAssetReference<ZoneGraphStorage>> Storages;

        public void Execute(int i)
        {
            var region = Dirty[i];
            if (region.MembersEnd == region.MembersBegin) return;
            var geometry = new NativeArray<RoadGeometry>(region.MembersEnd - region.MembersBegin, Allocator.Temp);
            for (int k = 0; k < geometry.Length; k++) geometry[k] = Roads[Members[region.MembersBegin + k]].Geometry;
            Storages[i] = ZoneGraphAssembler.Assemble(geometry, Settings, new ZoneGraphDataHandle((uint)region.Region, Generation));
        }
    }

    /* The new table, still without the borders of built regions. */
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct MakeTableJob : IJob
    {
        public ZoneGraph Previous;
        public bool IsReset;
        public uint Generation;
        [ReadOnly] public NativeList<int2> CellOfRegion;
        [ReadOnly] public NativeList<ZoneGraphRegionBuild.DirtyRegion> Dirty;
        [ReadOnly] public NativeList<BlobAssetReference<ZoneGraphStorage>> Storages;
        public NativeReference<ZoneGraphUpdate> Update;

        public void Execute()
        {
            var update = Update.Value;
            if (!update.Moves.IsCreated) return;
            int count = CellOfRegion.Length, previousCount = Previous.IsCreated ? Previous.Regions.Length : 0;
            var regions = new UnsafeList<ZoneRegion>(math.max(1, count), Allocator.Persistent);
            regions.Resize(count, NativeArrayOptions.ClearMemory);
            for (int i = 0; i < math.min(count, previousCount); i++) regions[i] = Previous.Regions[i];

            bool isSameSet = previousCount == count && !IsReset;
            for (int i = 0; i < Dirty.Length; i++)
            {
                int index = Dirty[i].Region;
                bool existed = index < previousCount && Previous.Regions[index].Storage.IsCreated;
                if (existed) update.RetiredStorages.Add(Previous.Regions[index].Storage);
                if (existed && Previous.Regions[index].Border.IsCreated) update.RetiredBorders.Add(Previous.Regions[index].Border);
                if (Storages[i].IsCreated) update.AddCreated(Storages[i]);
                isSameSet &= existed == Storages[i].IsCreated;
                if (index >= count) continue;
                regions[index] = Storages[i].IsCreated
                    ? new ZoneRegion { Cell = CellOfRegion[index], Storage = Storages[i], Generation = Generation, BorderGeneration = Generation }
                    : default;
            }
            update.Graph = new ZoneGraph { Regions = regions, Tree = MakeTree(regions, isSameSet), Version = Previous.Version + 1 };
            Update.Value = update;
        }

        private UnsafeList<ZoneTreeNode> MakeTree(in UnsafeList<ZoneRegion> regions, bool isSameSet)
        {
            UnsafeList<ZoneTreeNode> tree;
            if (isSameSet)
            {
                // Sorting thousands of regions takes longer than building one. The old order stays good, only the bounds are new.
                tree = new UnsafeList<ZoneTreeNode>(math.max(1, Previous.Tree.Length), Allocator.Persistent);
                tree.AddRange(Previous.Tree);
                for (int i = tree.Length - 1; i >= 0; i--)
                {
                    ref var node = ref tree.ElementAt(i);
                    MinMaxAABB bounds;
                    if (node.Zone >= 0) bounds = regions[node.Zone].Storage.Value.Bounds;
                    else
                    {
                        ZoneTreeNode first = tree[i + 1], second = tree[first.Skip];
                        bounds = new MinMaxAABB { Min = math.min(first.Min, second.Min), Max = math.max(first.Max, second.Max) };
                    }
                    node.Min = bounds.Min;
                    node.Max = bounds.Max;
                }
                return tree;
            }

            var used = new NativeList<int>(regions.Length, Allocator.Temp);
            var usedBounds = new NativeList<MinMaxAABB>(regions.Length, Allocator.Temp);
            for (int i = 0; i < regions.Length; i++)
            {
                if (!regions[i].Storage.IsCreated) continue;
                used.Add(i);
                usedBounds.Add(regions[i].Storage.Value.Bounds);
            }
            var nodes = ZoneTreeBuilder.Build(usedBounds.AsArray());
            tree = new UnsafeList<ZoneTreeNode>(math.max(1, nodes.Length), Allocator.Persistent);
            foreach (var source in nodes)
            {
                var node = source;
                if (node.Zone >= 0) node.Zone = used[node.Zone];
                tree.AddNoResize(node);
            }
            return tree;
        }
    }

    /* Links from the lanes of a built region to lanes of other regions, by the rules of ZoneGraphAssembler. */
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct FindBorderLinksJob : IJobParallelForDefer
    {
        [ReadOnly] public NativeReference<ZoneGraphUpdate> Update;
        public ZoneGraphBuildSettings Settings;
        [ReadOnly] public NativeArray<ZoneGraphRegionBuild.DirtyRegion> Dirty;
        public NativeArray<UnsafeList<ZoneGraphRegionBuild.Link>> Links;

        public void Execute(int i)
        {
            var graph = Update.Value.Graph;
            int region = Dirty[i].Region;
            if (region >= graph.Regions.Length || !graph.Regions[region].Storage.IsCreated) return;
            ref var storage = ref graph.Regions[region].Storage.Value;
            float radius = math.max(Settings.ConnectionTolerance, ZoneGraphBuildSettings.HandDrawnTolerance);
            var links = new UnsafeList<ZoneGraphRegionBuild.Link>(8, Allocator.Persistent);
            for (int lane = 0; lane < storage.Lanes.Length; lane++)
            {
                for (int end = 0; end < 2; end++)
                {
                    // our start touches their end, our end touches their start
                    bool isStart = end == 0;
                    float3 position = storage.LanePoints[isStart ? storage.Lanes[lane].PointsBegin : storage.Lanes[lane].PointsEnd - 1];
                    for (int n = 0; n < graph.Tree.Length;)
                    {
                        var node = graph.Tree[n];
                        bool isNear = math.all(node.Min <= position + radius & node.Max >= position - radius);
                        if (isNear && node.Zone >= 0 && node.Zone != region) FindInRegion(ref storage, region, lane, isStart, position, radius, graph, node.Zone, ref links);
                        n = isNear ? n + 1 : node.Skip;
                    }
                }
            }
            Links[i] = links;
        }

        private void FindInRegion(ref ZoneGraphStorage storage, int region, int lane, bool isStart, float3 position, float radius, in ZoneGraph graph, int otherRegion,
            ref UnsafeList<ZoneGraphRegionBuild.Link> links)
        {
            ref var others = ref graph.Regions[otherRegion].Storage.Value;
            bool isHandDrawn = storage.Zones[storage.Lanes[lane].ZoneIndex].IsHandDrawn;
            for (int n = 0; n < others.ZoneTree.Length;)
            {
                var node = others.ZoneTree[n];
                bool isNear = math.all(node.Min <= position + radius & node.Max >= position - radius);
                if (isNear && node.Zone >= 0)
                {
                    var zone = others.Zones[node.Zone];
                    float tolerance = isHandDrawn || zone.IsHandDrawn ? ZoneGraphBuildSettings.HandDrawnTolerance : Settings.ConnectionTolerance;
                    for (int other = zone.LanesBegin; other < zone.LanesEnd; other++)
                    {
                        float3 otherPosition = others.LanePoints[isStart ? others.Lanes[other].PointsEnd - 1 : others.Lanes[other].PointsBegin];
                        if (!(math.distance(position, otherPosition) < tolerance)
                            || !ZoneShapeUtilities.AreLaneTagsCompatible(storage.LaneOwnTags[lane], others.LaneOwnTags[other], Settings.LaneConnectionMask)) continue;
                        links.Add(new ZoneGraphRegionBuild.Link
                        {
                            Region = region, OtherRegion = otherRegion, OtherRoad = zone.RoadId,
                            Data = new ZoneBorderLink
                            {
                                SourceLane = lane, Type = isStart ? ZoneLaneLinkType.Incoming : ZoneLaneLinkType.Outgoing, DestinationRegion = otherRegion, DestinationLane = other,
                            },
                        });
                    }
                }
                n = isNear ? n + 1 : node.Skip;
            }
        }
    }

    /* Writes the borders of the built regions and of all regions that are or were linked to them. Every link exists in both directions, so the
       neighbours need no search: their other links stay, those to built regions are the reverse of what these found. */
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    internal struct MakeBordersJob : IJob
    {
        public ZoneGraph Previous;
        public uint Generation;
        [ReadOnly] public NativeList<ZoneGraphRegionBuild.DirtyRegion> Dirty;
        public NativeList<UnsafeList<ZoneGraphRegionBuild.Link>> Links;
        public NativeReference<ZoneGraphUpdate> Update;

        private struct LinkOrder : IComparer<ZoneGraphRegionBuild.Link>
        {
            public int Compare(ZoneGraphRegionBuild.Link a, ZoneGraphRegionBuild.Link b)
            {
                if (a.Region != b.Region) return a.Region.CompareTo(b.Region);
                if (a.Data.SourceLane != b.Data.SourceLane) return a.Data.SourceLane.CompareTo(b.Data.SourceLane);
                // within a storage links are listed in the same order: Incoming first, then by road and lane
                if (a.Data.Type != b.Data.Type) return a.Data.Type == ZoneLaneLinkType.Incoming ? -1 : 1;
                return a.OtherRoad != b.OtherRoad ? a.OtherRoad.CompareTo(b.OtherRoad) : a.Data.DestinationLane.CompareTo(b.Data.DestinationLane);
            }
        }

        public void Execute()
        {
            var update = Update.Value;
            if (!update.IsCreated) return;
            var graph = update.Graph;
            var dirty = new NativeHashSet<int>(math.max(1, Dirty.Length), Allocator.Temp);
            foreach (var region in Dirty) dirty.Add(region.Region);

            var all = new NativeList<ZoneGraphRegionBuild.Link>(Allocator.Temp);
            var neighbours = new NativeHashSet<int>(16, Allocator.Temp);
            for (int i = 0; i < Links.Length; i++)
            {
                if (!Links[i].IsCreated) continue;
                foreach (var link in Links[i])
                {
                    all.Add(link);
                    if (dirty.Contains(link.OtherRegion)) continue; // finds the reverse itself
                    neighbours.Add(link.OtherRegion);
                    ref var storage = ref graph.Regions[link.Region].Storage.Value;
                    all.Add(new ZoneGraphRegionBuild.Link
                    {
                        Region = link.OtherRegion, OtherRegion = link.Region, OtherRoad = storage.LaneKeys[link.Data.SourceLane].Road,
                        Data = new ZoneBorderLink
                        {
                            SourceLane = link.Data.DestinationLane, DestinationRegion = link.Region, DestinationLane = link.Data.SourceLane,
                            Type = link.Data.Type == ZoneLaneLinkType.Incoming ? ZoneLaneLinkType.Outgoing : ZoneLaneLinkType.Incoming,
                        },
                    });
                }
                Links[i].Dispose();
                Links[i] = default;
            }
            foreach (var region in Dirty)
            {
                if (!Previous.IsCreated || region.Region >= Previous.Regions.Length || !Previous.Regions[region.Region].Border.IsCreated) continue;
                ref var links = ref Previous.Regions[region.Region].Border.Value.Links;
                for (int i = 0; i < links.Length; i++)
                {
                    if (!dirty.Contains(links[i].DestinationRegion)) neighbours.Add(links[i].DestinationRegion);
                }
            }
            foreach (int region in neighbours)
            {
                var old = graph.Regions[region].Border;
                graph.Regions.ElementAt(region).Border = default;
                graph.Regions.ElementAt(region).BorderGeneration = Generation;
                if (!old.IsCreated) continue;
                update.RetiredBorders.Add(old);
                ref var links = ref old.Value.Links;
                for (int i = 0; i < links.Length; i++)
                {
                    var link = links[i];
                    if (dirty.Contains(link.DestinationRegion)) continue;
                    all.Add(new ZoneGraphRegionBuild.Link
                    {
                        Region = region, OtherRegion = link.DestinationRegion, Data = link,
                        OtherRoad = graph.Regions[link.DestinationRegion].Storage.Value.LaneKeys[link.DestinationLane].Road,
                    });
                }
            }

            all.Sort(new LinkOrder());
            for (int begin = 0; begin < all.Length;)
            {
                int region = all[begin].Region, end = begin;
                while (end < all.Length && all[end].Region == region) end++;
                var builder = new BlobBuilder(Allocator.Temp);
                ref var border = ref builder.ConstructRoot<ZoneGraphBorder>();
                var links = builder.Allocate(ref border.Links, end - begin);
                for (int i = begin; i < end; i++) links[i - begin] = all[i].Data;
                var blob = builder.CreateBlobAssetReference<ZoneGraphBorder>(Allocator.Persistent);
                builder.Dispose();
                graph.Regions.ElementAt(region).Border = blob;
                update.AddCreated(blob);
                begin = end;
            }
            Update.Value = update;
        }
    }
}
