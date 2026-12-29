using Data;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Build settings for designers (Unreal: UZoneGraphSettings / FZoneGraphBuildSettings), used by ZoneGraphDataAuthoring. */
    [CreateAssetMenu(fileName = "ZoneGraphSettings", menuName = "ZoneGraph/Settings", order = 1)]
    public class ZoneGraphSettings : ScriptableObject
    {
        [Tooltip("Lane ends closer than this are linked (m).")]
        [SerializeField, Range(0.001f, 1f)] private float _connectionTolerance = ZoneGraphBuildSettings.DefaultConnectionTolerance;
        [Tooltip("How far a simplified lane may lie from the exact one (m).")]
        [SerializeField, Range(0.001f, 0.5f)] private float _laneSimplificationTolerance = 0.05f;
        [Tooltip("How far the sampled centre line may lie from the curve (m).")]
        [SerializeField, Range(0.0005f, 0.1f)] private float _tessellationTolerance = 0.002f;
        [Tooltip("Lanes are linked when they share one of these tags. Lanes without any of them are linked with every lane.")]
        [SerializeField] private ZoneGraphTagMask _laneConnectionMask = ZoneGraphTagMask.All;

        [Tooltip("An edit rebuilds the regions it touches. Side length of a region (m). 0 = one region for the whole map.")]
        [SerializeField, Min(0f)] private float _regionSize = ZoneGraphBuildSettings.DefaultRegionSize;

        [Header("Snapping of road ends")]
        [Tooltip("Road ends and junction entries closer than this move onto each other (m). 0 turns snapping off.")]
        [SerializeField, Range(0f, 5f)] private float _snapDistance = 0.25f;
        [Tooltip("Largest angle between ends that snap (degrees).")]
        [SerializeField, Range(0f, 89f)] private float _snapAngle = 10f;
        [Header("Generated junctions")]
        [Tooltip("Largest turn a lane may make through a junction (degrees).")]
        [SerializeField, Range(0f, 180f)] private float _laneConnectionAngle = 120f;
        [Tooltip("Smaller turns count as straight on for the no left turn and no right turn rules (degrees).")]
        [SerializeField, Range(0f, 90f)] private float _turnThresholdAngle = 5f;
        [Tooltip("Extra restrictions for certain pairs of lane profiles.")]
        [SerializeField] private RoutingRule[] _routingRules = System.Array.Empty<RoutingRule>();

        [System.Serializable]
        private struct RoutingRule
        {
            public ZoneGraphTagFilter _junctionTags;
            public ZoneLaneProfile _from, _to;
            [Tooltip("How many entries can be reached from the first entry.")] public ZoneRoutingCount _fromConnections;
            [Tooltip("From how many entries the second entry can be reached.")] public ZoneRoutingCount _toConnections;
            public ZoneLaneRestrictions _restrictions;
        }

        /* Assets the component depends on, for baking. */
        public System.Collections.Generic.IEnumerable<ZoneLaneProfile> GetProfiles()
        {
            foreach (var rule in _routingRules)
            {
                if (rule._from != null) yield return rule._from;
                if (rule._to != null) yield return rule._to;
            }
        }

        private FixedList512Bytes<ZoneRoutingRule> GetRules()
        {
            var result = new FixedList512Bytes<ZoneRoutingRule>();
            foreach (var rule in _routingRules)
            {
                if (rule._from == null || rule._to == null) continue;
                if (result.Length == result.Capacity)
                {
                    Debug.LogWarning($"{name}: only the first {result.Capacity} routing rules are used.", this);
                    break;
                }
                result.Add(new ZoneRoutingRule
                {
                    JunctionTags = rule._junctionTags, From = rule._from.Id, To = rule._to.Id,
                    FromConnections = rule._fromConnections, ToConnections = rule._toConnections, Restrictions = rule._restrictions,
                });
            }
            return result;
        }

        public ZoneGraphBuildSettings ToComponent() => new ZoneGraphBuildSettings
        {
            RegionSize = _regionSize,
            SnapDistance = _snapDistance,
            SnapAngle = _snapAngle,
            LaneConnectionAngle = _laneConnectionAngle,
            TurnThresholdAngle = _turnThresholdAngle,
            RoutingRules = GetRules(),
            ConnectionTolerance = _connectionTolerance,
            LaneSimplificationTolerance = _laneSimplificationTolerance,
            TessellationTolerance = _tessellationTolerance,
            LaneConnectionMask = _laneConnectionMask,
        };
    }

    public enum ZoneRoutingCount : byte
    {
        Any,
        One,
        Many
    }

    /* Restrictions for lanes between two profiles (Unreal: FZoneGraphLaneRoutingRule). */
    public struct ZoneRoutingRule
    {
        public ZoneGraphTagFilter JunctionTags;
        /* LaneProfileBlobAsset.Id */
        public ulong From, To;
        public ZoneRoutingCount FromConnections, ToConnections;
        public ZoneLaneRestrictions Restrictions;

        internal readonly void Hash(ref xxHash3.StreamingState hash)
        {
            hash.Update(new uint3(JunctionTags.AnyTags.Mask, JunctionTags.AllTags.Mask, JunctionTags.NotTags.Mask));
            hash.Update(new uint4((uint)From, (uint)(From >> 32), (uint)To, (uint)(To >> 32)));
            hash.Update((uint)FromConnections | (uint)ToConnections << 8 | (uint)Restrictions << 16);
        }
    }

    public struct ZoneGraphBuildSettings : IComponentData
    {
        /* Snapped ends lie exactly on each other. */
        public const float DefaultConnectionTolerance = 0.02f;
        /* Hand-drawn junction paths are not snapped: their lanes are linked over larger gaps. */
        public const float HandDrawnTolerance = 0.2f;

        public const float DefaultRegionSize = 128f;

        /* Only tells several loaded settings apart. */
        public ulong SourceId;
        public float ConnectionTolerance;
        public float LaneSimplificationTolerance;
        public float TessellationTolerance;
        public ZoneGraphTagMask LaneConnectionMask;
        public float RegionSize;
        public float SnapDistance, SnapAngle;
        public float LaneConnectionAngle, TurnThresholdAngle;
        public FixedList512Bytes<ZoneRoutingRule> RoutingRules;

        public readonly ZoneLaneRestrictions GetRestrictions(ZoneGraphTagMask junctionTags, ulong from, int fromConnections, ulong to, int toConnections)
        {
            var result = ZoneLaneRestrictions.None;
            foreach (var rule in RoutingRules)
            {
                if (rule.From == from && rule.To == to && rule.JunctionTags.Pass(junctionTags)
                    && Matches(rule.FromConnections, fromConnections) && Matches(rule.ToConnections, toConnections)) result |= rule.Restrictions;
            }
            return result;
        }

        private static bool Matches(ZoneRoutingCount rule, int count) =>
            rule == ZoneRoutingCount.Any || (rule == ZoneRoutingCount.One ? count == 1 : count > 1);

        public static ZoneGraphBuildSettings Default => new ZoneGraphBuildSettings
        {
            ConnectionTolerance = DefaultConnectionTolerance,
            LaneSimplificationTolerance = 0.05f,
            TessellationTolerance = 0.002f,
            LaneConnectionMask = new ZoneGraphTagMask(uint.MaxValue),
            RegionSize = DefaultRegionSize,
            SnapDistance = 0.25f,
            SnapAngle = 10f,
            LaneConnectionAngle = 120f,
            TurnThresholdAngle = 5f,
        };

        /* Whether both give the same graph. By bits: a value that is not a number would never equal itself, and the graph be rebuilt for ever. */
        public readonly bool Equals(in ZoneGraphBuildSettings other) =>
            LaneConnectionMask.Mask == other.LaneConnectionMask.Mask && math.all(GetDistances() == other.GetDistances())
            && math.all(GetAngles() == other.GetAngles()) && math.all(HashRules() == other.HashRules());

        private readonly uint4 GetDistances() => math.asuint(new float4(RegionSize, ConnectionTolerance, LaneSimplificationTolerance, TessellationTolerance));
        private readonly uint4 GetAngles() => math.asuint(new float4(SnapDistance, SnapAngle, LaneConnectionAngle, TurnThresholdAngle));

        private readonly uint2 HashRules()
        {
            var hash = new xxHash3.StreamingState(isHash64: true);
            hash.Update(RoutingRules.Length);
            foreach (var rule in RoutingRules) rule.Hash(ref hash);
            return hash.DigestHash64();
        }
    }
}
