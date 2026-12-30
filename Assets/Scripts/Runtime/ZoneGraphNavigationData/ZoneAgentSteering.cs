using System;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphNavigationData
{
    /* How agents of one kind move and avoid each other (Unreal: the steering, avoidance, orientation and movement fragments of MassNavigation). The names and the default values are
       Unreal's, in metres. Stiffness is an acceleration in m/s^2. The values fit pedestrians. */
    [Serializable]
    public struct ZoneAgentSteering : ISharedComponentData
    {
        [Header("Movement")]
        [Tooltip("The highest speed when catching up, times the speed of the agent.")] [Min(1f)] public float MaxSpeedScale;
        [Min(0.1f)] public float MaxAcceleration;
        [Tooltip("Seconds in which the agent takes on the height of its path.")] [Min(0f)] public float HeightSmoothingTime;

        [Header("Steering")]
        [Tooltip("Seconds in which the agent takes on the speed and direction it wants.")] [Min(0.01f)] public float ReactionTime;
        [Tooltip("How far ahead on its path the agent aims, seconds.")] [Min(0.01f)] public float LookAheadTime;

        [Header("Standing")]
        [Tooltip("A standing agent only moves when it is pushed further than this.")] [Min(0f)] public float TargetMoveThreshold;
        [Range(0f, 1f)] public float TargetMoveThresholdVariance;
        [Tooltip("Slower than this counts as standing, m/s.")] [Min(0f)] public float LowSpeedThreshold;
        [Range(0f, 1f)] public float TargetSpeedHysteresisScale;
        [Tooltip("Seconds between two moves of a standing agent.")] [Min(0f)] public float TargetSelectionCooldown;
        [Range(0f, 1f)] public float TargetSelectionCooldownVariance;
        [Tooltip("Near enough to its place.")] [Min(0f)] public float DeadZoneRadius;

        [Header("Avoiding while walking")]
        [Tooltip("Others further away are ignored. At least the way of two seconds.")] [Min(0.1f)] public float ObstacleDetectionDistance;
        [Tooltip("Avoidance grows to its full strength in the first seconds of walking.")] [Min(0f)] public float StartOfPathDuration;
        [Min(0f)] public float EndOfPathDuration;
        [Range(0f, 1f)] public float StartOfPathAvoidanceScale;
        [Range(0f, 1f)] public float EndOfPathAvoidanceScale;
        [Tooltip("Standing agents are avoided less, so that nobody gets stuck in a crowd.")] [Range(0f, 1f)] public float StandingObstacleAvoidanceScale;
        [Tooltip("Gaps between an obstacle and the edge of the lane that are narrower than this many agents are avoided.")] [Min(0f)] public float StaticObstacleClearanceScale;
        [Min(0f)] public float SeparationRadiusScale;
        [Min(0f)] public float ObstacleSeparationStiffness;
        [Min(0.01f)] public float ObstacleSeparationDistance;
        [Min(0f)] public float EnvironmentSeparationStiffness;
        [Min(0.01f)] public float EnvironmentSeparationDistance;
        [Tooltip("An agent this many radii outside of its lane is not pushed back.")] [Min(0f)] public float EnvironmentSeparationBehindEdgeDistanceScale;
        [Tooltip("Collisions are avoided this many seconds ahead.")] [Min(0.01f)] public float PredictiveAvoidanceTime;
        [Min(0.01f)] public float EnvironmentPredictiveAvoidanceTime;
        [Min(0f)] public float PredictiveAvoidanceRadiusScale;
        [Min(0.01f)] public float PredictiveAvoidanceDistance;
        [Min(0.01f)] public float EnvironmentPredictiveAvoidanceDistance;
        [Min(0f)] public float ObstaclePredictiveAvoidanceStiffness;
        [Min(0f)] public float EnvironmentPredictiveAvoidanceStiffness;

        [Header("Avoiding while standing")]
        [Min(0.1f)] public float GhostObstacleDetectionDistance;
        [Tooltip("A standing agent never steps further from its place than this.")] [Min(0f)] public float GhostToTargetMaxDeviation;
        [Min(0.01f)] public float GhostSteeringReactionTime;
        [Min(0.01f)] public float GhostStandSlowdownRadius;
        [Min(0f)] public float GhostMaxSpeed;
        [Min(0f)] public float GhostMaxAcceleration;
        [Min(0.01f)] public float GhostVelocityDampingTime;
        [Min(0f)] public float GhostSeparationRadiusScale;
        [Min(0.01f)] public float GhostSeparationDistance;
        [Min(0f)] public float GhostSeparationStiffness;
        [Min(0.01f)] public float MovingObstacleAvoidanceScale;
        [Range(0f, 1f)] public float MovingObstacleDirectionalScale;
        [Min(0f)] public float MovingObstaclePersonalSpaceScale;

        [Header("Turning")]
        [Min(0.01f)] public float OrientationSmoothingTime;
        [Min(0f)] public float OrientationEndOfPathDuration;
        [Tooltip("How much a walking agent faces along its path, the rest along its movement.")] [Range(0f, 1f)] public float MovingTargetWeight;
        [Range(0f, 1f)] public float StandingTargetWeight;

        public static ZoneAgentSteering Default => new ZoneAgentSteering
        {
            MaxSpeedScale = 1.43f, MaxAcceleration = 2.5f, HeightSmoothingTime = 0.2f,
            ReactionTime = 0.3f, LookAheadTime = 1f,
            TargetMoveThreshold = 0.15f, TargetMoveThresholdVariance = 0.1f, LowSpeedThreshold = 0.03f, TargetSpeedHysteresisScale = 0.85f,
            TargetSelectionCooldown = 1.5f, TargetSelectionCooldownVariance = 0.5f, DeadZoneRadius = 0.15f,
            ObstacleDetectionDistance = 4f, StartOfPathDuration = 1f, EndOfPathDuration = 0.5f, StartOfPathAvoidanceScale = 0f, EndOfPathAvoidanceScale = 0.1f,
            StandingObstacleAvoidanceScale = 0.65f, StaticObstacleClearanceScale = 0.7f, SeparationRadiusScale = 0.9f, ObstacleSeparationStiffness = 2.5f, ObstacleSeparationDistance = 0.75f,
            EnvironmentSeparationStiffness = 5f, EnvironmentSeparationDistance = 0.5f, EnvironmentSeparationBehindEdgeDistanceScale = 1f,
            PredictiveAvoidanceTime = 2.5f, EnvironmentPredictiveAvoidanceTime = 1f, PredictiveAvoidanceRadiusScale = 0.65f, PredictiveAvoidanceDistance = 0.75f,
            EnvironmentPredictiveAvoidanceDistance = 0.3f, ObstaclePredictiveAvoidanceStiffness = 7f, EnvironmentPredictiveAvoidanceStiffness = 2f,
            GhostObstacleDetectionDistance = 3f, GhostToTargetMaxDeviation = 0.8f, GhostSteeringReactionTime = 2f, GhostStandSlowdownRadius = 0.15f, GhostMaxSpeed = 2.5f, GhostMaxAcceleration = 3f,
            GhostVelocityDampingTime = 0.4f, GhostSeparationRadiusScale = 0.8f, GhostSeparationDistance = 0.2f, GhostSeparationStiffness = 2f,
            MovingObstacleAvoidanceScale = 3f, MovingObstacleDirectionalScale = 0.1f, MovingObstaclePersonalSpaceScale = 3f,
            OrientationSmoothingTime = 0.3f, OrientationEndOfPathDuration = 1f, MovingTargetWeight = 0.4f, StandingTargetWeight = 0.95f,
        };

        /* False when an agent of this speed sees others too late: it needs two seconds, and its braking distance. */
        public readonly bool FitsSpeed(float speed) => ObstacleDetectionDistance >= 2f * speed && ObstacleDetectionDistance >= speed * speed / (2f * MaxAcceleration);
    }

    /* Agents with this component steer to their MoveTarget (ZoneGraphSteeringSystem). Others are put exactly on it. */
    public struct ZoneAgentMotion : IComponentData
    {
        public float3 Velocity;
    }

    /* How a steering agent behaves while it stands (Unreal: FMassGhostLocationFragment and FMassStandingSteeringFragment). The ghost gives way to others all the time, the agent
       follows it in single steps. */
    public struct ZoneAgentStanding : IComponentData
    {
        public float2 Ghost, GhostVelocity;
        public float2 Target;
        public float TrackedTargetSpeed;
        public float TargetSelectionCooldown;
        /* The MoveTarget.CurrentActionID that the ghost belongs to, 0 = none. */
        public ushort ActionID;
        public bool IsUpdatingTarget;
        public bool EnteredFromMove;
    }

    /* Something that steering agents walk around and that does not avoid them: the player, a vehicle, a lamp post. Works on any entity with a LocalToWorld. */
    public struct ZoneObstacle : IComponentData
    {
        public float Radius;
        /* For obstacles that move. Written by whoever moves them. */
        public float3 Velocity;
    }
}
