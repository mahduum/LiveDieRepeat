using Authoring;
using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Entities;
using UnityEngine;

namespace Runtime.ZoneGraphAgents
{
    /* Makes a GameObject (prefab) a zone graph agent: it snaps to the nearest lane and wanders along the graph, picking a
       random outgoing lane at every lane end. Pipeline (see ZoneGraphNavigationSystems):
         ZoneGraphLaneNavigationSystem (signal receiver: plans paths)
           -> ZoneGraphPathFollowSystem (advances along the path, raises signals)
           -> ZoneGraphAgentMoveSystem (applies MoveTarget to LocalTransform). */
    public class ZoneGraphAgentAuthoring : MonoBehaviour
    {
        [SerializeField] private float _speed = 3.0f;
        [SerializeField] private float _queryRadius = 5.0f;
        [SerializeField] private float _cacheInflateDistance = 2.0f;
        [SerializeField] private float _agentRadius = 0.5f;
        [Tooltip("Lanes the agent may use, by lane tag bits. Empty masks allow all lanes.")]
        [SerializeField] private ZoneGraphTagFilter _laneFilter;

        private class ZoneAgentAuthoringBaker : Baker<ZoneGraphAgentAuthoring>
        {
            public override void Bake(ZoneGraphAgentAuthoring authoring)
            {
                var entity = GetEntity(TransformUsageFlags.Dynamic);

                AddComponent(entity, new ZoneGraphAgentSettings
                {
                    Speed = authoring._speed,
                    QueryRadius = authoring._queryRadius,
                    CacheInflateDistance = authoring._cacheInflateDistance,
                    AgentRadius = authoring._agentRadius,
                    LaneFilter = authoring._laneFilter,
                });

                // Lane handle default (generation 0) is invalid: the navigation system snaps the agent to a lane first.
                AddComponent(entity, new ZoneGraphLaneLocationFragment { LaneHandle = ZoneGraphLaneHandle.Default });
                AddComponent(entity, new ZoneGraphCachedLaneFragment { LaneHandle = ZoneGraphLaneHandle.Default });
                AddComponent(entity, new ZoneGraphShortPath { NextLaneHandle = ZoneGraphLaneHandle.Default });
                AddComponent<FMassZoneGraphPathRequestFragment>(entity);
                AddComponent<MoveTarget>(entity);
                // Agents placed in a scene choose the same way in every run. Prefabs keep seed 0: whoever spawns them may set a seed,
                // otherwise it comes from the entity index.
                AddComponent(entity, authoring.gameObject.scene.IsValid()
                    ? new ZoneGraphAgentRandom { Value = Unity.Mathematics.Random.CreateFromIndex((uint)PermanentId.Of(authoring)) }
                    : default);

                // Signals this agent can receive, present but disabled until raised.
                AddComponent<CurrentLaneChangedSignal>(entity);
                SetComponentEnabled<CurrentLaneChangedSignal>(entity, false);
                AddComponent<FollowPointPathDoneSignal>(entity);
                SetComponentEnabled<FollowPointPathDoneSignal>(entity, false);
                AddComponent<LaneLost>(entity);
                SetComponentEnabled<LaneLost>(entity, false);
            }
        }
    }
}
