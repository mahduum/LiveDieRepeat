using DataUtilities;
using Runtime.ZoneGraphData;
using Unity.Entities;
using UnityEngine;

namespace BakeWorld
{
    [WorldSystemFilter(WorldSystemFilterFlags.BakingSystem)]
    public partial class ZoneGraphHashGridSystem : SystemBase
    {
        //register to this system, all shapee components are entitiees
        //since system works across the scenes it is the more important to distinguish components do actorstrorage connection by scenes
        //entity has some component - it is a scene entity, because we may have multiple scenes be opened
        //[BakingType] can be used to get data from baker to baking system
        //we may have a baker actor, that calls build on Builder, and authors this data?
        //or we may have a baker on each zone shape component that way each zone shape will be an entity available for baking system?
        //bounding box cleanup tracks entities parent and destroys the entity if it is destroyed and recalculates parent bounds
        //each entity with bounding box authoring gets bounds calculated to a bounding box component
        // Unity 7 Entities no longer supports managed (class) components, so the grid
        // (a managed class wrapping native containers) is owned by the system itself
        // instead of being stored in a LookUpHashGrid2d component on an entity.
        private NativeHierarchicalHashGrid2D<Entity> _grid;

        protected override void OnCreate()
        {
            RequireForUpdate<HashGrid2dTag>();
            var hashGridEntity = EntityManager.CreateEntity();
            EntityManager.AddComponent<HashGrid2dTag>(hashGridEntity);
            _grid = new NativeHierarchicalHashGrid2D<Entity>(4, 4, 100);
        }

        protected override void OnUpdate()
        {
            _grid.Reset();
            //do work on grid, register etc.

            //todo change the storage based only on the entities of points that have changed added to them
            //todo go through all entities and add them to grid
        }

        protected override void OnDestroy()
        {
            _grid?.Dispose();
            _grid = null;
        }
    }

    public struct HashGrid2dTag : IComponentData
    {
        
    }
}