using UnityEngine;

namespace Authoring
{
    /* 64-bit ids for baked objects that stay the same between bakes, sessions and builds. The top bit is always set: ids that the game
       gives out for player-built roads have it clear. */
    public static class PermanentId
    {
        private const ulong BakedBit = 1ul << 63;

        public static ulong Of(Object source)
        {
#if UNITY_EDITOR
            var id = UnityEditor.GlobalObjectId.GetGlobalObjectIdSlow(source);
            if (id.identifierType != 0 && !id.assetGUID.Empty() && id.targetObjectId != 0)
            {
                return Hash(id.assetGUID.ToString(), id.targetObjectId, id.targetPrefabId, (uint)id.identifierType);
            }
#endif
            // not saved yet: unique, but only until the scene is loaded again
            return Mix(BakedBit, (ulong)(uint)source.GetHashCode() + 1) | BakedBit;
        }

        public static ulong Combine(ulong id, int index) => Mix(id, (ulong)index + 1) | BakedBit;

        private static ulong Hash(string guid, ulong objectId, ulong prefabId, uint type)
        {
            ulong hash = type;
            foreach (char c in guid) hash = Mix(hash, c); // string.GetHashCode differs between runtimes
            return Mix(Mix(hash, objectId), prefabId) | BakedBit;
        }

        /* splitmix64 finaliser over both values */
        private static ulong Mix(ulong hash, ulong value)
        {
            ulong x = hash * 0x9E3779B97F4A7C15ul + value + 0x9E3779B97F4A7C15ul;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9ul;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBul;
            return x ^ (x >> 31);
        }
    }
}
