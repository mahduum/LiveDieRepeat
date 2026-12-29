using System.Diagnostics;
using System.Threading;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* A square of the map with all roads whose centre lies in it. Roads are never cut, so the lanes of a region may reach far into others. */
    public struct ZoneRegion
    {
        public int2 Cell;
        /* Not created: the place in the table is free. */
        public BlobAssetReference<ZoneGraphStorage> Storage;
        /* Links to lanes of other regions. Not created when there are none. */
        public BlobAssetReference<ZoneGraphBorder> Border;
        /* Number of the build that made the storage, 0 for a free place, and of the one that made the border. */
        public uint Generation, BorderGeneration;
    }

    /* Kept apart from the storage: when a neighbour is rebuilt, only this small table is replaced and lane handles stay valid. */
    public struct ZoneGraphBorder
    {
        /* By source lane, then type, then road and place of the destination lane. Agents choose by position in this list, so the order must not
           depend on where regions happen to be in the table. */
        public BlobArray<ZoneBorderLink> Links;
    }

    public struct ZoneBorderLink
    {
        public int SourceLane;
        public ZoneLaneLinkType Type;
        public int DestinationRegion;
        public int DestinationLane;
    }

    /* The whole graph: a table of regions. It never changes; every build makes a new small table that shares the blobs of all regions it did
       not touch. Like a blob it can be copied into jobs and is not tracked by the safety system: see ZoneGraphDataSource for the rules. */
    public struct ZoneGraph
    {
        /* The index in ZoneGraphDataHandle is the place in this list. */
        public UnsafeList<ZoneRegion> Regions;
        /* Over the bounds of the regions, see ZoneTreeNode. */
        public UnsafeList<ZoneTreeNode> Tree;
        /* Counts builds. */
        public uint Version;

        public readonly bool IsCreated => Regions.IsCreated;

        /* Every handle must pass this test before it is used: in another graph the index means another lane or none. */
        public readonly bool Contains(ZoneGraphLaneHandle lane)
        {
            uint region = lane.DataHandle.Index;
            return lane.IsValid() && region < (uint)Regions.Length && Regions[(int)region].Generation == lane.DataHandle.Generation;
        }

        /* The region of a lane that is in this graph. */
        public readonly ref ZoneGraphStorage GetStorage(ZoneGraphLaneHandle lane) => ref Regions[(int)lane.DataHandle.Index].Storage.Value;

        public readonly LaneKey GetKey(ZoneGraphLaneHandle lane) => GetStorage(lane).LaneKeys[lane.Index];

        /* A graph of one region. Frees only the table when disposed, not the blob. */
        public static ZoneGraph Create(BlobAssetReference<ZoneGraphStorage> storage, AllocatorManager.AllocatorHandle allocator)
        {
            var graph = new ZoneGraph { Regions = new UnsafeList<ZoneRegion>(1, allocator), Tree = new UnsafeList<ZoneTreeNode>(1, allocator), Version = 1 };
            uint generation = storage.Value.DataHandle.Generation;
            graph.Regions.Add(new ZoneRegion { Storage = storage, Generation = generation, BorderGeneration = generation });
            graph.Tree.Add(new ZoneTreeNode { Min = storage.Value.Bounds.Min, Max = storage.Value.Bounds.Max, Skip = 1 });
            return graph;
        }

#if ENABLE_UNITY_COLLECTIONS_CHECKS
        /* Blobs of all graphs made by builds. They are not tracked by the safety system, so tests check for leaks with this. */
        public static int LiveBlobCount => ZoneGraphUpdate.LiveCount;
#endif

        /* Frees the table only. */
        public void Dispose()
        {
            Regions.Dispose();
            Tree.Dispose();
        }
    }

    /* Result of one build: the new table and what it means for the blobs that it shares with the table before. Has exactly one of three ends:
         - published: Retire() once no job reads the table before any more,
         - never published: Abandon(),
       and the last table of a world: DisposeAll(). */
    internal struct ZoneGraphUpdate
    {
        public struct RoadMove
        {
            public ulong Road;
            /* -1: the road is gone or has no lanes. */
            public int Region;
        }

        public ZoneGraph Graph;
        public UnsafeList<BlobAssetReference<ZoneGraphStorage>> CreatedStorages, RetiredStorages;
        public UnsafeList<BlobAssetReference<ZoneGraphBorder>> CreatedBorders, RetiredBorders;
        /* Changes for ZoneGraphDataSource.RoadRegions. */
        public UnsafeList<RoadMove> Moves;
        /* All entries before the moves are outdated. */
        public bool IsReset;

        public readonly bool IsCreated => Graph.IsCreated;

        public static ZoneGraphUpdate Create(AllocatorManager.AllocatorHandle allocator) => new ZoneGraphUpdate
        {
            CreatedStorages = new UnsafeList<BlobAssetReference<ZoneGraphStorage>>(1, allocator),
            RetiredStorages = new UnsafeList<BlobAssetReference<ZoneGraphStorage>>(1, allocator),
            CreatedBorders = new UnsafeList<BlobAssetReference<ZoneGraphBorder>>(1, allocator),
            RetiredBorders = new UnsafeList<BlobAssetReference<ZoneGraphBorder>>(1, allocator),
            Moves = new UnsafeList<RoadMove>(1, allocator),
        };

        public void AddCreated(BlobAssetReference<ZoneGraphStorage> storage)
        {
            CreatedStorages.Add(storage);
            Count(1);
        }

        public void AddCreated(BlobAssetReference<ZoneGraphBorder> border)
        {
            CreatedBorders.Add(border);
            Count(1);
        }

        /* Frees everything that only the table before needed. */
        public void Retire()
        {
            Free(RetiredStorages, RetiredBorders);
            DisposeLists();
        }

        public void Abandon()
        {
            Free(CreatedStorages, CreatedBorders);
            Graph.Dispose();
            DisposeLists();
        }

        public static void DisposeAll(ZoneGraph graph)
        {
            foreach (var region in graph.Regions)
            {
                if (region.Storage.IsCreated) { region.Storage.Dispose(); Count(-1); }
                if (region.Border.IsCreated) { region.Border.Dispose(); Count(-1); }
            }
            graph.Dispose();
        }

        private static void Free(UnsafeList<BlobAssetReference<ZoneGraphStorage>> storages, UnsafeList<BlobAssetReference<ZoneGraphBorder>> borders)
        {
            for (int i = 0; i < storages.Length; i++) storages[i].Dispose();
            for (int i = 0; i < borders.Length; i++) borders[i].Dispose();
            Count(-storages.Length - borders.Length);
        }

        private void DisposeLists()
        {
            CreatedStorages.Dispose();
            RetiredStorages.Dispose();
            CreatedBorders.Dispose();
            RetiredBorders.Dispose();
            Moves.Dispose();
        }

#if ENABLE_UNITY_COLLECTIONS_CHECKS
        private struct LiveCountKey { }
        private static readonly SharedStatic<int> s_liveCount = SharedStatic<int>.GetOrCreate<ZoneGraphUpdate, LiveCountKey>();
        public static int LiveCount => s_liveCount.Data;
#endif
        [Conditional("ENABLE_UNITY_COLLECTIONS_CHECKS")]
        private static void Count(int change)
        {
#if ENABLE_UNITY_COLLECTIONS_CHECKS
            Interlocked.Add(ref s_liveCount.Data, change);
#endif
        }
    }
}
