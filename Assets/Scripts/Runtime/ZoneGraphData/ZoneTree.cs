using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* Node of a bounding volume tree over the zones (port of FZoneGraphBVNode). The nodes are stored parent first: the next node in
       the array is the first child, and `Skip` leads past the whole subtree. */
    public struct ZoneTreeNode
    {
        public float3 Min;
        public float3 Max;
        /* Leaf: index of the zone. Else -1. */
        public int Zone;
        /* Index of the next node that is not inside this one. */
        public int Skip;
    }

    /* Builds the tree by splitting the zones in halves along the longest axis. */
    internal struct ZoneTreeBuilder : IComparer<int>
    {
        private NativeArray<MinMaxAABB> _bounds;
        private int _axis;

        /* A tree over n zones has 2n - 1 nodes. */
        public static int NodeCount(int zoneCount) => math.max(0, zoneCount * 2 - 1);

        public static NativeArray<ZoneTreeNode> Build(NativeArray<MinMaxAABB> zoneBounds)
        {
            var nodes = new NativeArray<ZoneTreeNode>(NodeCount(zoneBounds.Length), Allocator.Temp);
            if (zoneBounds.Length == 0) return nodes;
            var zones = new NativeArray<int>(zoneBounds.Length, Allocator.Temp);
            for (int i = 0; i < zones.Length; i++) zones[i] = i;
            int count = 0;
            new ZoneTreeBuilder { _bounds = zoneBounds }.AddNode(zones, nodes, ref count);
            return nodes;
        }

        private void AddNode(NativeArray<int> zones, NativeArray<ZoneTreeNode> nodes, ref int count)
        {
            int index = count++;
            var bounds = MinMaxAABB.Empty;
            var centers = MinMaxAABB.Empty;
            foreach (int zone in zones)
            {
                bounds.Encapsulate(_bounds[zone]);
                centers.Encapsulate(Center(zone));
            }
            if (zones.Length > 1)
            {
                float3 size = centers.Max - centers.Min;
                _axis = size.x >= size.y && size.x >= size.z ? 0 : size.z >= size.y ? 2 : 1;
                zones.Sort(this);
                int half = zones.Length / 2;
                AddNode(zones.GetSubArray(0, half), nodes, ref count);
                AddNode(zones.GetSubArray(half, zones.Length - half), nodes, ref count);
            }
            nodes[index] = new ZoneTreeNode { Min = bounds.Min, Max = bounds.Max, Zone = zones.Length == 1 ? zones[0] : -1, Skip = count };
        }

        private float3 Center(int zone) => (_bounds[zone].Min + _bounds[zone].Max) * 0.5f;

        public int Compare(int a, int b)
        {
            float centerA = Center(a)[_axis], centerB = Center(b)[_axis];
            return centerA != centerB ? centerA.CompareTo(centerB) : a.CompareTo(b);
        }
    }
}
