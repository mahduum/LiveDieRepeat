using DataUtilities;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace Tests
{
    /* Regression tests for NativeHierarchicalHashGrid2D (ground plane = world XZ). */
    [TestFixture]
    public class HierarchicalHashGridTests
    {
        private static AABB PointBounds(float x, float z) => new AABB { Center = new float3(x, 0f, z), Extents = float3.zero };

        [Test]
        public void Query_FindsItemInFirstHalfOfCell()
        {
            // cell size 10: an item at x = 4 lies in the first half of cell 0. The query rect used to shrink by half a cell
            // on its max side and missed it.
            var grid = new NativeHierarchicalHashGrid2D<int>(1, 1, 10.0f);
            var results = new NativeList<int>(Allocator.Temp);
            try
            {
                grid.Add(7, PointBounds(4f, 4f));
                grid.Query(new AABB { Center = new float3(4f, 0f, 4f), Extents = new float3(0.2f) }, results);
                CollectionAssert.Contains(results.AsArray().ToArray(), 7);
            }
            finally
            {
                results.Dispose();
                grid.Dispose();
            }
        }

        [Test]
        public void Query_UsesXZPlane()
        {
            // two items with the same X but far apart in Z must not both be returned for a small query around one of them
            var grid = new NativeHierarchicalHashGrid2D<int>(1, 1, 10.0f);
            var results = new NativeList<int>(Allocator.Temp);
            try
            {
                grid.Add(1, PointBounds(5f, 5f));
                grid.Add(2, PointBounds(5f, 500f));
                grid.Query(new AABB { Center = new float3(5f, 0f, 5f), Extents = new float3(0.5f) }, results);
                CollectionAssert.Contains(results.AsArray().ToArray(), 1);
                CollectionAssert.DoesNotContain(results.AsArray().ToArray(), 2);
            }
            finally
            {
                results.Dispose();
                grid.Dispose();
            }
        }

        [Test]
        public void Query_ReturnsItemsFromFinerLevels()
        {
            // 3 levels (cell sizes 10, 40, 160): a small item lives on level 0, a big one on level 2
            var grid = new NativeHierarchicalHashGrid2D<int>(3, 4, 10.0f);
            var results = new NativeList<int>(Allocator.Temp);
            try
            {
                grid.Add(1, PointBounds(12f, 12f));
                grid.Add(2, new AABB { Center = new float3(20f, 0f, 20f), Extents = new float3(50f, 0f, 50f) });
                grid.Query(new AABB { Center = new float3(12f, 0f, 12f), Extents = new float3(1f) }, results);
                CollectionAssert.IsSubsetOf(new[] { 1, 2 }, results.AsArray().ToArray());
            }
            finally
            {
                results.Dispose();
                grid.Dispose();
            }
        }

        [Test]
        public void Query_ReturnsSpilledItems()
        {
            // an item larger than the coarsest cell goes to the spill list and must still be returned
            var grid = new NativeHierarchicalHashGrid2D<int>(1, 1, 10.0f);
            var results = new NativeList<int>(Allocator.Temp);
            try
            {
                grid.Add(9, new AABB { Center = float3.zero, Extents = new float3(100f, 0f, 100f) });
                grid.Query(PointBounds(0f, 0f), results);
                CollectionAssert.Contains(results.AsArray().ToArray(), 9);
            }
            finally
            {
                results.Dispose();
                grid.Dispose();
            }
        }

        [Test]
        public void Reset_RemovesAllItems()
        {
            var grid = new NativeHierarchicalHashGrid2D<int>(2, 4, 10.0f);
            var results = new NativeList<int>(Allocator.Temp);
            try
            {
                grid.Add(1, PointBounds(3f, 3f));
                grid.Add(2, new AABB { Center = float3.zero, Extents = new float3(1000f) });
                grid.Reset();
                grid.Query(new AABB { Center = new float3(3f, 0f, 3f), Extents = new float3(5f) }, results);
                Assert.AreEqual(0, results.Length);
                Assert.AreEqual(0, grid.AllItemsCount());
            }
            finally
            {
                results.Dispose();
                grid.Dispose();
            }
        }
    }
}
