using System;
using Data;
using Runtime;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using Utilities;

namespace Authoring
{
    //make similar to "Changed" component when we edit the curve
    /* Authoring for one ZoneShape. The baker creates additional entities carrying everything ZoneGraphBuildSystem needs:
       points buffer, lane profile blob, shape type, 2D bounds.
         - spline shapes: one entity PER SUB SHAPE (e.g. per spline in a container), each becomes its own zone,
         - polygon shapes: ONE entity with all paths concatenated + a ZoneShapePathRange buffer, becomes one zone.
       The primary entity only gets an (unused yet) ZoneShapeChangesComponent buffer. */
    public class ZoneShapeAuthoringComponent : MonoBehaviour
    {
        [SerializeField] private ZoneShape _zoneShape;
        //todo get indicies of entites to bake, baking system can update changes...
        //add temporary baking type to 
        
        class Baker : Baker<ZoneShapeAuthoringComponent>
        {
            public override void Bake(ZoneShapeAuthoringComponent authoring)
            {
                if (authoring._zoneShape == null)
                {
                    Debug.LogWarning($"{authoring.name}: ZoneShapeAuthoringComponent has no ZoneShape assigned, nothing baked.", authoring);
                    return;
                }

                // Register dependencies first so that assigning a missing profile later triggers a rebake.
                DependsOn(authoring._zoneShape);
                var bakerDependency = authoring._zoneShape.GetBakerDependency();
                if (bakerDependency != null)
                {
                    DependsOn(bakerDependency);
                }

                authoring._zoneShape.UpdateRelatedData();

                var laneProfile = authoring._zoneShape.GetZoneLaneProfile();
                var laneDescriptions = laneProfile?.GetLaneDescriptions();
                if (laneProfile == null || laneDescriptions == null || laneDescriptions.Length == 0)
                {
                    Debug.LogWarning($"{authoring.name}: zone shape has no lane profile (or it has no lanes), nothing baked.", authoring);
                    return;
                }
                DependsOn(laneProfile.GetSourceInstance());//if get instance, underlying object

                var parentEntity = GetEntity(TransformUsageFlags.None);
                AddBuffer<ZoneShapeChangesComponent>(parentEntity);

                var shapes = authoring._zoneShape.GetShapesAsPoints();//todo make native array?
                var shapesBounds = authoring._zoneShape.GetShapesBounds();

                var blobBuilder = new BlobBuilder(Allocator.Temp);
                ref var laneProfileBlobAsset = ref blobBuilder.ConstructRoot<LaneProfileBlobAsset>();
                laneProfileBlobAsset.LanesTotalWidth = laneProfile.GetLanesTotalWidth();
                var laneDescArrayBuilder = blobBuilder.Allocate(ref laneProfileBlobAsset.LaneDescriptions, laneDescriptions.Length);
                for (int i = 0; i < laneDescriptions.Length; i++)
                {
                    laneDescArrayBuilder[i] = laneDescriptions[i];
                }
                var laneProfileBlobAssetRef = blobBuilder.CreateBlobAssetReference<LaneProfileBlobAsset>(Allocator.Persistent);
                blobBuilder.Dispose();
                AddBlobAsset(ref laneProfileBlobAssetRef, out _);//de-duplicates identical profiles and owns the blob

                if (authoring._zoneShape.ShapeType == ZoneShapeType.Polygon)
                {
                    // A polygon is ONE zone made of several paths: bake a single entity with all path points concatenated
                    // and a ZoneShapePathRange buffer describing where each path starts/ends.
                    var polygonEntity = CreateAdditionalEntity(TransformUsageFlags.None);
                    var pointsBuffer = AddBuffer<ZoneShapePoint>(polygonEntity);
                    var pathsBuffer = AddBuffer<ZoneShapePathRange>(polygonEntity);
                    var polygonBounds = MinMaxAABB.Empty;
                    for (var index = 0; index < shapes.Length; index++)
                    {
                        int begin = pointsBuffer.Length;
                        foreach (var point in shapes[index])
                        {
                            pointsBuffer.Add(point);
                        }
                        pathsBuffer.Add(new ZoneShapePathRange { Begin = begin, End = pointsBuffer.Length });
                        polygonBounds.Encapsulate(shapesBounds[index]);
                    }
                    AddShapeComponents(polygonEntity, ZoneShapeType.Polygon, polygonBounds, laneProfileBlobAssetRef);
                    return;
                }

                for (var index = 0; index < shapes.Length; index++)
                {
                    //todo use only when editing is finished and only proceed with the single shape?
                    var additionalEntity = CreateAdditionalEntity(TransformUsageFlags.None);
                    var buffer = AddBuffer<ZoneShapePoint>(additionalEntity);
                    foreach (var point in shapes[index])
                    {
                        buffer.Add(point);
                    }
                    //these bounds are not including lane profile width, but it is enough for hash grid 2d
                    AddShapeComponents(additionalEntity, authoring._zoneShape.ShapeType, shapesBounds[index], laneProfileBlobAssetRef);
                }

                //todo how to attach changes to main entity?
                //get system with RegisteredshapeComponent disabled and use bounds to register to grid, and set cell location
                //reference: void FZoneGraphBuilder::RegisterZoneShapeComponent(UZoneShapeComponent& ShapeComp)
            }

            private void AddShapeComponents(Entity entity, ZoneShapeType shapeType, MinMaxAABB bounds,
                BlobAssetReference<LaneProfileBlobAsset> laneProfile)
            {
                AddComponent(entity, new RegisteredShapeComponent { ShapeType = shapeType });
                SetComponentEnabled<RegisteredShapeComponent>(entity, true);//todo true temp for tests
                AddComponent(entity, new HashGrid2dBoundsComponent { Bounds = bounds });
                AddComponent(entity, new CellLocationComponent());
                AddComponent(entity, new LaneProfileComponent { LaneProfile = laneProfile });
            }
        }
    }

    /* Polygon shapes only: [Begin, End) range of one path inside the entity's ZoneShapePoint buffer. */
    public struct ZoneShapePathRange : IBufferElementData
    {
        public int Begin;
        public int End;
    }
    /* Marks a baked sub shape entity and stores its type. Enableable so it can later mean "registered in the hash grid"
       (the Unreal builder registers shapes in a grid before building); currently always enabled. */
    public struct RegisteredShapeComponent : IComponentData, IEnableableComponent//todo enableable??
    {
        public ZoneShapeType ShapeType;
    }

    /* World bounds of the sub shape curve (without lane width), meant for hash grid registration. */
    public struct HashGrid2dBoundsComponent : IComponentData
    {
        public MinMaxAABB Bounds;
    }

    /* Grid cell the shape was registered to (needed to remove/move it in the grid). Not filled yet. */
    public struct CellLocationComponent : IComponentData
    {
        public HierarchicalHashGrid2D<Entity>.CellLocation CellLocation;
    }

    /* Lane profile of the shape, shared (de-duplicated by the baker blob store) between shapes with identical profiles. */
    public struct LaneProfileComponent : IComponentData
    {
        public BlobAssetReference<LaneProfileBlobAsset> LaneProfile;
    }

    /* Blob version of IZoneLaneProfile: lane descs ordered from the shape's right edge to its left edge. */
    public struct LaneProfileBlobAsset
    {
        public float LanesTotalWidth;
        public BlobArray<ZoneLaneDesc> LaneDescriptions;
    }
    
    /* Placeholder for incremental rebuilds: list of sub shape entities that changed. Not used yet. */
    public struct ZoneShapeChangesComponent : IBufferElementData
    {
        public Entity ChangedEntity;
    }
    //make baking type with points and profile, it could be a dynamic buffer as we may edit the spline
    //and this buffer will be specific for this entity only!
    // [BakingType]
    // public struct ZoneShapePointsComponent : IBufferElementData
    // {
    //     public float3 Position;
    //     public float3 Tangent;
    //     public float3 Up;
    //     public float3 Right;
    // }
}