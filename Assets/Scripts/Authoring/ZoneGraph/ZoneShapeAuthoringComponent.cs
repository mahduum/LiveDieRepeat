using System.Collections.Generic;
using Data;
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

                if (shape is ZoneJunctionShape junction)
                {
                    BakeJunction(authoring, junction);
                    return;
                }

                var laneProfile = shape.GetZoneLaneProfile();
                var laneDescriptions = laneProfile?.GetLaneDescriptions();
                if (laneProfile?.GetSourceInstance() != null) DependsOn(laneProfile.GetSourceInstance());
                if (laneDescriptions == null || laneDescriptions.Length == 0)
                {
                    Debug.LogWarning($"{authoring.name}: zone shape has no lane profile (or it has no lanes), nothing baked.", authoring);
                    return;
                }

                var profile = LaneProfileBlobAsset.Create(laneDescriptions, (laneProfile as ZoneLaneProfile)?.Id ?? 0);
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

            private void BakeJunction(ZoneShapeAuthoringComponent authoring, ZoneJunctionShape junction)
            {
                var entity = CreateAdditionalEntity(TransformUsageFlags.None);
                AddComponent(entity, new ZoneRoad { Id = PermanentId.Combine(PermanentId.Of(authoring), 0), Type = ZoneShapeType.Junction, Tags = junction.RoadTags });
                AddTimers(entity, junction);
                AddBuffer<ZoneRoadPoint>(entity);
                var entries = AddBuffer<ZoneJunctionEntry>(entity);
                foreach (var entry in junction.Entries)
                {
                    if (entry._place == null || entry._profile == null)
                    {
                        Debug.LogWarning($"{authoring.name}: a junction entry without place or lane profile is left out.", authoring);
                        continue;
                    }
                    DependsOn(entry._place);
                    DependsOn(entry._profile);
                    var profile = entry._profile.CreateBlob();
                    AddBlobAsset(ref profile, out _);
                    entries.Add(new ZoneJunctionEntry
                    {
                        Position = entry._place.position, Forward = entry._place.forward, Up = entry._place.up, Profile = profile,
                        ReverseProfile = entry._reverseProfile, Restrictions = entry._restrictions, Id = entry._id,
                    });
                }
            }

            private void AddTimers(Entity entity, ZoneShape shape)
            {
                if (shape.LaneTimers == null || shape.LaneTimers.Length == 0) return;
                if (shape.LaneTimers.Length > ZoneLaneTimer.MaxPerRoad) Debug.LogWarning($"{shape.name}: only the first {ZoneLaneTimer.MaxPerRoad} timers are used.", shape);
                var timers = AddBuffer<ZoneLaneTimer>(entity);
                foreach (var timer in shape.LaneTimers) timers.Add(timer);
            }

            private void AddRoad(ZoneShape shape, ulong id, bool isClosed, BlobAssetReference<LaneProfileBlobAsset> profile, List<ZoneShapePath> paths)
            {
                if (!paths.Exists(path => path.Points.Count >= 2)) return;
                var entity = CreateAdditionalEntity(TransformUsageFlags.None);
                AddComponent(entity, new ZoneRoad { Id = id, Type = shape.ShapeType, IsClosed = isClosed, Tags = shape.RoadTags, Profile = profile });
                AddTimers(entity, shape);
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
