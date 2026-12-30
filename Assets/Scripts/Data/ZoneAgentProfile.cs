using System;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using UnityEngine;

namespace Data
{
    /* How one kind of agent behaves (Unreal: MassCrowd settings and the navigation traits). Used by all agents that refer to it. */
    [CreateAssetMenu(fileName = "AgentProfile", menuName = "ZoneGraph/AgentProfile", order = 1)]
    public class ZoneAgentProfile : ScriptableObject
    {
        [Header("Choosing lanes")]
        [Tooltip("How often lanes with a tag are chosen, compared with others (1). The first entry that fits counts. Lanes through a junction count like the lane they lead to. At most 8.")]
        [SerializeField] private ZoneLaneWeight[] _laneWeights = Array.Empty<ZoneLaneWeight>();
        [Tooltip("Use the width of the lane, and of neighbouring lanes of the same kind, instead of the centre line only.")]
        [SerializeField] private bool _walksBesideCentre;

        [Header("Crossings")]
        [Tooltip("Before lanes with one of these tags agents wait side by side. None = agents wait at the end of their lane.")]
        [SerializeField] private ZoneGraphTagMask _crossingTags;
        [Tooltip("Width of the place of one agent, metres.")]
        [SerializeField, Min(0.1f)] private float _slotSize = 0.5f;
        [Tooltip("Distance of the places from the crossing, metres.")]
        [SerializeField, Min(0f)] private float _slotOffset = 0.75f;

        [Header("Steering")]
        [Tooltip("Agents avoid each other, obstacles and the edges of their lane. Off = they follow their path exactly, through each other.")]
        [SerializeField] private bool _steers;
        [SerializeField] private ZoneAgentSteering _steering = ZoneAgentSteering.Default;

        /* Null for agents that do not steer. */
        public ZoneAgentSteering? Steering => _steers ? _steering : null;

        public ZoneAgentBehaviour GetBehaviour()
        {
            var result = new ZoneAgentBehaviour { CrossingTags = _crossingTags, SlotSize = _slotSize, SlotOffset = _slotOffset, WalksBesideCentre = _walksBesideCentre };
            for (int i = 0; i < _laneWeights.Length && i < ZoneAgentBehaviour.MaxWeights; i++) result.LaneWeights.Add(_laneWeights[i]);
            return result;
        }

        private void OnValidate()
        {
            if (_laneWeights.Length > ZoneAgentBehaviour.MaxWeights) Debug.LogWarning($"{name}: only the first {ZoneAgentBehaviour.MaxWeights} lane weights are used.", this);
        }
    }
}
