using System.Collections.Generic;
using Runtime;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace Authoring
{
    /* Bakes a ZoneShape into road entities (ZoneRoad + ZoneRoadPoint): one per spline, or a single one for all paths of a junction. */
    public class ZoneShapeAuthoringComponent : MonoBehaviour
    {
        [SerializeField] private ZoneShape _zoneShape;

        private class Baker : Baker<ZoneShapeAuthoringComponent>
        {
            public override void Bake(ZoneShapeAuthoringComponent authoring)
            {
                var shape = authoring._zoneShape;
                if (shape == null)
                {
                    Debug.LogWarning($"{authoring.name}: ZoneShapeAuthoringComponent has no ZoneShape assigned, nothing baked.", authoring);
                    return;
                }

                // Register dependencies first so that assigning a missing profile later triggers a rebake.
                DependsOn(shape);
                var bakerDependency = shape.GetBakerDependency();
                if (bakerDependency != null)
                {
                    DependsOn(bakerDependency);
                    DependsOn(bakerDependency.transform); // points are in world space; also covers parents
                }

                var laneProfile = shape.GetZoneLaneProfile();
                var laneDescriptions = laneProfile?.GetLaneDescriptions();
                if (laneProfile?.GetSourceInstance() != null) DependsOn(laneProfile.GetSourceInstance());
                if (laneDescriptions == null || laneDescriptions.Length == 0)
                {
                    Debug.LogWarning($"{authoring.name}: zone shape has no lane profile (or it has no lanes), nothing baked.", authoring);
                    return;
                }

                var blobBuilder = new BlobBuilder(Allocator.Temp);
                ref var root = ref blobBuilder.ConstructRoot<LaneProfileBlobAsset>();
                var lanes = blobBuilder.Allocate(ref root.LaneDescriptions, laneDescriptions.Length);
                for (int i = 0; i < laneDescriptions.Length; i++) lanes[i] = laneDescriptions[i];
                var profile = blobBuilder.CreateBlobAssetReference<LaneProfileBlobAsset>(Allocator.Persistent);
                blobBuilder.Dispose();
                AddBlobAsset(ref profile, out _); // de-duplicates identical profiles and owns the blob

                ulong shapeId = PermanentId.Of(authoring);
                var paths = shape.GetPaths();
                if (shape.ShapeType == ZoneShapeType.Polygon)
                {
                    if (paths.Exists(path => path.IsClosed))
                    {
                        Debug.LogWarning($"{authoring.name}: a path through a junction cannot be closed, its last curve is left out.", authoring);
                    }
                    AddRoad(shape, PermanentId.Combine(shapeId, 0), false, profile, paths);
                    return;
                }
                for (int i = 0; i < paths.Count; i++)
                {
                    AddRoad(shape, PermanentId.Combine(shapeId, i), paths[i].IsClosed, profile, paths.GetRange(i, 1));
                }
            }

            private void AddRoad(ZoneShape shape, ulong id, bool isClosed, BlobAssetReference<LaneProfileBlobAsset> profile, List<ZoneShapePath> paths)
            {
                if (!paths.Exists(path => path.Points.Count >= 2)) return;
                var entity = CreateAdditionalEntity(TransformUsageFlags.None);
                AddComponent(entity, new ZoneRoad { Id = id, Type = shape.ShapeType, IsClosed = isClosed, Tags = shape.RoadTags, Profile = profile });
                var buffer = AddBuffer<ZoneRoadPoint>(entity);
                for (int p = 0; p < paths.Count; p++)
                {
                    var points = paths[p].Points;
                    for (int i = 0; i < points.Count; i++)
                    {
                        var point = points[i];
                        point.Path = (ushort)p;
                        // The ends keep their id when points are added between them. Lane keys are made of the end ids.
                        point.Id = (ushort)(i == 0 ? 0 : i == points.Count - 1 ? 1 : i + 1);
                        buffer.Add(point);
                    }
                }
            }
        }
    }
}
