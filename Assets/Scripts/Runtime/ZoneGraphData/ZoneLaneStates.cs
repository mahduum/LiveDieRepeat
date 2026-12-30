using Unity.Collections;
using Unity.Entities;

namespace Runtime.ZoneGraphData
{
    /* Singleton with what gameplay changes about lanes (Unreal: annotations and the open or closed state of crowd lanes), on the entity of
       ZoneGraphPublishSystem. By permanent key, so it survives rebuilds and scenes that are unloaded. Only lanes that differ from the graph are in it.
       Change it with ZoneGraphRoads; jobs read it like ZoneGraphDataSource and get AsReadOnly(). */
    public struct ZoneLaneStates : IComponentData
    {
        /* Agents do not enter these lanes and look for another way. */
        internal NativeHashSet<LaneKey> Closed;
        /* Agents wait before these lanes, like at a red light. */
        internal NativeHashSet<LaneKey> Stopped;
        /* Tags added to those of the graph. */
        internal NativeHashMap<LaneKey, ZoneGraphTagMask> Tags;
        /* Counts changes of Closed and Tags. Whoever waits for a stopped lane looks at it itself: lights must not make all other agents think. */
        public uint Version;
        /* Counts how often everything was forgotten, so that timers set their lanes again. */
        internal uint Resets;

        public static ZoneLaneStates Create(Allocator allocator) => new ZoneLaneStates
        {
            Closed = new NativeHashSet<LaneKey>(16, allocator), Stopped = new NativeHashSet<LaneKey>(16, allocator),
            Tags = new NativeHashMap<LaneKey, ZoneGraphTagMask>(16, allocator),
        };

        public void Dispose()
        {
            Closed.Dispose();
            Stopped.Dispose();
            Tags.Dispose();
        }

        public readonly ReadOnly AsReadOnly() => new ReadOnly { _closed = Closed.AsReadOnly(), _stopped = Stopped.AsReadOnly(), _tags = Tags.AsReadOnly() };

        /* The default value stands for a world in which nothing was changed. */
        public struct ReadOnly
        {
            internal NativeHashSet<LaneKey>.ReadOnly _closed, _stopped;
            internal NativeHashMap<LaneKey, ZoneGraphTagMask>.ReadOnly _tags;

            public readonly bool HasClosed => _closed.IsCreated && !_closed.IsEmpty;
            public readonly bool IsClosed(in LaneKey lane) => HasClosed && _closed.Contains(lane);
            public readonly bool HasStopped => _stopped.IsCreated && !_stopped.IsEmpty;
            public readonly bool IsStopped(in LaneKey lane) => HasStopped && _stopped.Contains(lane);
            /* Without those of the graph. */
            public readonly ZoneGraphTagMask GetExtraTags(in LaneKey lane) =>
                _tags.IsCreated && !_tags.IsEmpty && _tags.TryGetValue(lane, out var tags) ? tags : default;

            public readonly ZoneGraphTagMask GetTags(ref ZoneGraphStorage storage, int lane) => storage.Lanes[lane].Tags | GetExtraTags(storage.LaneKeys[lane]);

            /* Whether an agent may choose this lane. It may have to wait before it. */
            public readonly bool MayEnter(in ZoneGraph graph, ZoneGraphLaneHandle lane, in ZoneGraphTagFilter filter)
            {
                ref var storage = ref graph.GetStorage(lane);
                return filter.Pass(GetTags(ref storage, lane.Index)) && !IsClosed(storage.LaneKeys[lane.Index]);
            }
        }
    }

    /* All of it for one lane. */
    internal struct ZoneLaneState
    {
        public bool IsClosed, IsStopped;
        public ZoneGraphTagMask Tags;

        public readonly bool IsDefault => !IsClosed && !IsStopped && Tags.Mask == 0;
    }
}
