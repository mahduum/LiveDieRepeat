using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace Authoring
{
    public class SpawnObjectAuthoring : MonoBehaviour
    {
        private class SpawnObjectBaker : Baker<SpawnObjectAuthoring>
        {
            public override void Bake(SpawnObjectAuthoring authoring)
            {
                var entity = GetEntity(TransformUsageFlags.Dynamic);
                AddComponent<RayCastSpawned>(entity);
            }
        }
    }
    
    /* Tag of entities spawned by the raycast spawner prefabs (Cube/Sphere/Capsule).
       The former [WriteGroup(typeof(LocalToWorld))] was removed: write groups are deprecated in Unity 7, and since no system
       writes LocalToWorld for this tag it only made the transform system skip these entities (they would not follow
       their LocalTransform). */
    public struct RayCastSpawned : IComponentData
    {
    
    }
}