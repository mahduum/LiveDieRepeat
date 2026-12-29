using Unity.Entities;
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

        public ZoneGraphBuildSettings ToComponent() => new ZoneGraphBuildSettings
        {
            ConnectionTolerance = _connectionTolerance,
            LaneSimplificationTolerance = _laneSimplificationTolerance,
            TessellationTolerance = _tessellationTolerance,
            LaneConnectionMask = _laneConnectionMask,
        };
    }

    public struct ZoneGraphBuildSettings : IComponentData
    {
        public const float DefaultConnectionTolerance = 0.2f;

        /* Only tells several loaded settings apart. */
        public ulong SourceId;
        public float ConnectionTolerance;
        public float LaneSimplificationTolerance;
        public float TessellationTolerance;
        public ZoneGraphTagMask LaneConnectionMask;

        public static ZoneGraphBuildSettings Default => new ZoneGraphBuildSettings
        {
            ConnectionTolerance = DefaultConnectionTolerance,
            LaneSimplificationTolerance = 0.05f,
            TessellationTolerance = 0.002f,
            LaneConnectionMask = new ZoneGraphTagMask(uint.MaxValue),
        };

        public bool Equals(in ZoneGraphBuildSettings other) =>
            SourceId == other.SourceId && ConnectionTolerance == other.ConnectionTolerance
            && LaneSimplificationTolerance == other.LaneSimplificationTolerance && TessellationTolerance == other.TessellationTolerance
            && LaneConnectionMask.Mask == other.LaneConnectionMask.Mask;
    }
}
