using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* What the game knows about its roads besides the road entities. On the entity of ZoneGraphBuildSystem, which frees it. Only for
       ZoneGraphRoads and ZoneGraphSave. */
    public struct ZoneRoadRegistry : IComponentData
    {
        /* Last id given to a road created in the game. Ids are never reused. Baked roads have the top bit set and do not count here. */
        public ulong LastId;
        /* Ids of baked roads that the player changed or deleted. The baked ones are ignored, also when their scene is loaded again. */
        public NativeHashSet<ulong> Replaced;
        /* Copies, so that roads do not depend on the blobs of a scene. Kept until the world ends. */
        public NativeList<BlobAssetReference<LaneProfileBlobAsset>> Profiles;
        /* For each of Profiles: the game changed its lanes, so after loading it must not become the current version of the profile with the same id. */
        internal NativeList<bool> HasOwnLanes;
        /* Ids added to Replaced since the last build. */
        internal NativeList<ulong> NewlyReplaced;
        /* Counts changes of Replaced, and those after which it may contain fewer ids. */
        public uint Version, Resets;

        internal ZoneRoadRegistry(Allocator allocator)
        {
            LastId = 0;
            Replaced = new NativeHashSet<ulong>(16, allocator);
            Profiles = new NativeList<BlobAssetReference<LaneProfileBlobAsset>>(allocator);
            HasOwnLanes = new NativeList<bool>(allocator);
            NewlyReplaced = new NativeList<ulong>(allocator);
            Version = Resets = 0;
        }

        internal void Replace(ulong id)
        {
            if (Replaced.Add(id)) NewlyReplaced.Add(id);
            Version++;
        }

        internal void ResetReplaced(ulong[] ids)
        {
            Replaced.Clear();
            foreach (ulong id in ids) Replaced.Add(id);
            Version++;
            Resets++;
        }

        internal void Dispose()
        {
            foreach (var profile in Profiles) profile.Dispose();
            Profiles.Dispose();
            HasOwnLanes.Dispose();
            Replaced.Dispose();
            NewlyReplaced.Dispose();
        }

        /* The registry's own copy of a profile. */
        internal BlobAssetReference<LaneProfileBlobAsset> GetOwnedProfile(BlobAssetReference<LaneProfileBlobAsset> profile, bool hasOwnLanes = false)
        {
            ref var source = ref profile.Value;
            for (int i = 0; i < Profiles.Length; i++)
            {
                var known = Profiles[i];
                if (known != profile && !IsSame(ref known.Value, ref source)) continue;
                HasOwnLanes[i] |= hasOwnLanes;
                return known;
            }
            var copy = LaneProfileBlobAsset.Create(source.LaneDescriptions.ToArray(), source.Id);
            Profiles.Add(copy);
            HasOwnLanes.Add(hasOwnLanes);
            return copy;
        }

        internal static bool IsSame(ref LaneProfileBlobAsset a, ref LaneProfileBlobAsset b)
        {
            if (a.Id != b.Id || a.LaneDescriptions.Length != b.LaneDescriptions.Length) return false;
            for (int i = 0; i < a.LaneDescriptions.Length; i++)
            {
                ref var x = ref a.LaneDescriptions[i];
                ref var y = ref b.LaneDescriptions[i];
                if (x._width != y._width || x._direction != y._direction || x._tags.Mask != y._tags.Mask || x._id != y._id) return false;
            }
            return true;
        }
    }

    /* A road made or taken over by the game, see ZoneGraphRoads. */
    public struct ZoneRuntimeRoad : IComponentData
    {
        /* Only for junctions: ids of entries are never reused, or a new road would inherit closed lanes. */
        public int NextEntryId;
    }
}
