using Authoring;
using Data;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Entities;
using UnityEngine;

namespace Runtime.ZoneGraphAuthoring
{
    /* Makes a GameObject (prefab) a zone graph agent: it snaps to the nearest lane and wanders along the graph, picking a
       random outgoing lane at every lane end. Pipeline (see ZoneGraphNavigationSystems):
         ZoneGraphLaneNavigationSystem (signal receiver: plans paths)
           -> ZoneGraphPathFollowSystem (advances along the path, raises signals)
           -> ZoneGraphAgentMoveSystem (applies MoveTarget to LocalTransform), or ZoneGraphSteeringSystem when the profile says that agents steer. */
    public class ZoneGraphAgentAuthoring : MonoBehaviour
    {
        [SerializeField] private float _speed = 3.0f;
        [SerializeField] private float _queryRadius = 5.0f;
        [SerializeField] private float _cacheInflateDistance = 2.0f;
        [SerializeField] private float _agentRadius = 0.5f;
        [Tooltip("Lanes the agent may use, by lane tag bits. Empty masks allow all lanes.")]
        [SerializeField] private ZoneGraphTagFilter _laneFilter;
        [Tooltip("How agents of this kind choose lanes, cross streets and avoid each other. None = follow the centre line.")]
        [SerializeField] private ZoneAgentProfile _profile;

        private class ZoneAgentAuthoringBaker : Baker<ZoneGraphAgentAuthoring>
        {
            public override void Bake(ZoneGraphAgentAuthoring authoring)
            {
                var entity = GetEntity(TransformUsageFlags.Dynamic);

                if (authoring._profile != null) DependsOn(authoring._profile);
                var steering = authoring._profile != null ? authoring._profile.Steering : null;
                if (steering.HasValue && !steering.Value.FitsSpeed(authoring._speed))
                    Debug.LogWarning($"{authoring.name}: at {authoring._speed} m/s it sees others too late. Its profile needs an Obstacle Detection Distance of two seconds and of the braking distance.", authoring);
                var target = new BakerTarget { Baker = this, Entity = entity };
                // Agents placed in a scene choose the same way in every run. Prefabs keep seed 0: whoever spawns them may set a seed,
                // otherwise it comes from the entity index.
                ZoneGraphAgents.AddComponents(ref target, new ZoneGraphAgentSettings
                {
                    Speed = authoring._speed,
                    QueryRadius = authoring._queryRadius,
                    CacheInflateDistance = authoring._cacheInflateDistance,
                    AgentRadius = authoring._agentRadius,
                    LaneFilter = authoring._laneFilter,
                }, authoring._profile != null ? authoring._profile.GetBehaviour() : default,
                    authoring.gameObject.scene.IsValid() ? Unity.Mathematics.Random.CreateFromIndex((uint)PermanentId.Of(authoring)).state : 0, steering);
            }
        }

        private struct BakerTarget : IZoneAgentTarget
        {
            public ZoneAgentAuthoringBaker Baker;
            public Entity Entity;

            public void Add<T>(in T value) where T : unmanaged, IComponentData => Baker.AddComponent(Entity, value);

            public void AddDisabled<T>(in T value) where T : unmanaged, IComponentData, IEnableableComponent
            {
                Baker.AddComponent(Entity, value);
                Baker.SetComponentEnabled<T>(Entity, false);
            }

            public void AddShared<T>(in T value) where T : unmanaged, ISharedComponentData => Baker.AddSharedComponent(Entity, value);
        }
    }
}
