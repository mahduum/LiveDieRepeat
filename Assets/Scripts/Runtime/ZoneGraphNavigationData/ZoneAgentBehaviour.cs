using System;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace Runtime.ZoneGraphNavigationData
{
    /* How often agents choose lanes with this tag, compared with others. */
    [Serializable]
    public struct ZoneLaneWeight
    {
        public ZoneGraphTagMask Tags;
        [Min(0f)] public float Weight;
    }

    /* What agents of one kind have in common, baked from ZoneAgentProfile. The default value: agents that choose every lane equally often, walk on the centre
       line, and wait at the end of their lane. */
    public struct ZoneAgentBehaviour : ISharedComponentData
    {
        public const int MaxWeights = 8;

        /* The first entry with a tag of the lane counts, 1 if there is none. Empty = no weights. */
        public FixedList128Bytes<ZoneLaneWeight> LaneWeights;
        /* Lanes with one of these tags are crossings: agents wait for them at places beside each other. */
        public ZoneGraphTagMask CrossingTags;
        /* Size of a waiting place and its distance from the crossing. */
        public float SlotSize, SlotOffset;
        /* Agents use the width of the lane and of its neighbours of the same kind, instead of the centre line only. */
        public bool WalksBesideCentre;
        /* Set by ZoneGraphAgents.AddComponents: the agent has ZoneAgentSteering and follows its MoveTarget at some distance. */
        public bool Steers;
    }

    public static class ZoneAgentBehaviourExtensions
    {
        /* Where the next path begins. The body of a steering agent lags behind its target, paths join at the target. */
        public static float3 GetPathStart(this in ZoneAgentBehaviour behaviour, in LocalTransform transform, in MoveTarget target) => behaviour.Steers ? target.Center : transform.Position;
    }

    /* Enabled while an agent waits for the lane in ZoneGraphShortPath.NextLaneHandle, which is stopped. ZoneWaitSystem alone plans for it then. An agent whose next lane
       is not there any more, or not stopped any more, stops waiting by itself, so nobody has to tell it. */
    public struct ZoneWaiting : IComponentData, IEnableableComponent
    {
        public enum Step : byte
        {
            /* Needs a place. */
            Claiming,
            Walking,
            Standing,
            /* All places are taken, asks again at RetryTime. */
            Retry,
        }

        public Step State;
        /* Its place before the crossing, -1 without one. */
        public int Slot;
        public double RetryTime;

        public static ZoneWaiting Start => new ZoneWaiting { Slot = -1 };
    }
}
