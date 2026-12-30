using Runtime.ZoneGraphData;
using Unity.Mathematics;

namespace Runtime.ZoneGraphNavigationData
{
    public enum MovementAction
    {
        Stand,
        Move,
        Animate
    }
    
    /* Parameters for building a ZoneGraphShortPath on the current cached lane (port of FZoneGraphShortPathRequest):
       move forward/backward to TargetDistance along the lane, optionally continue to NextLaneHandle, optionally end at a
       custom position. */
    public struct ZoneGraphShortPathRequest
    {
        public override string ToString()
        {
            return $"{(ShouldMoveReverse == 0 ? "forward" : "reverse")} to distance {TargetDistance:F1} Next lane: {(NextLaneHandle.IsValid() ? NextLaneHandle.ToString() : "unset")} of type {(NextLaneHandle.IsValid() ? NextExitLinkType.ToString() : "Unset")} End of path intent: {EndOfPathIntent}";
        }

        /* Where the agent is now, on or beside the lane. The path starts here. */
        public float3 StartPosition; // FVector is typically represented as a 3D float vector (float3)
        public float3 EndOfPathPosition;
        public ZoneGraphLaneHandle NextLaneHandle;
        public float TargetDistance;
        /* How far to drift to the left on the way. Only with IsBesideCentre. */
        public float EndOfPathOffset;
        /* Keep the place beside the centre line instead of joining it. */
        public bool IsBesideCentre;
        public MovementAction EndOfPathIntent;
        public ZoneLaneLinkType NextExitLinkType;
        public byte ShouldMoveReverse; // Bitfield representation using byte for flags
        public byte IsEndOfPathPositionSet; // Bitfield representation using byte for flags
    }
}