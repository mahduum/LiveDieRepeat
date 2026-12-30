using Runtime.ZoneGraphNavigationData;
using Unity.Entities;
using UnityEngine;

namespace Runtime.ZoneGraphAuthoring
{
    /* Steering agents walk around this object. */
    public class ZoneObstacleAuthoring : MonoBehaviour
    {
        [SerializeField, Min(0f)] private float _radius = 0.5f;

        private class ObstacleBaker : Baker<ZoneObstacleAuthoring>
        {
            public override void Bake(ZoneObstacleAuthoring authoring) =>
                AddComponent(GetEntity(TransformUsageFlags.Renderable), new ZoneObstacle { Radius = authoring._radius });
        }

        private void OnDrawGizmosSelected() => Gizmos.DrawWireSphere(transform.position, _radius);
    }
}
