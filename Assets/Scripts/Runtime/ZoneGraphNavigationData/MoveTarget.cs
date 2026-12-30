using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace Runtime.ZoneGraphNavigationData
{
    /* Agent component (port of FMassMoveTargetFragment): where steering should take the agent next and what it should
       do there. Filled from the short path by the path follow system, consumed by steering/movement. */
    public struct MoveTarget : IComponentData
    {
        // Center of the move target.
        public float3 Center;
    
        // Forward direction of the movement target.
        public float3 Forward;
    
        // Distance remaining to the movement goal.
        public float DistanceToGoal;
    
        // Allowed deviation around the movement target.
        public float SlackRadius;
    
        // Requested movement speed.
        public float DesiredSpeed;
    
        // Intended movement action at the target.
        public MovementAction IntentAtGoal;
    
        // Current movement action.
        public MovementAction CurrentAction;
    
        // Previous movement action.
        public MovementAction PreviousAction;
    
        // True if the movement target is assumed to be outside navigation boundaries.
        public bool IsOffBoundaries;
    
        // True if the movement target is assumed to be falling behind in steering.
        public bool SteeringFallingBehind;
    
        // Time of the game when the action started.
        public double CurrentActionStartTime;
    
        // Number incremented each time a new action (e.g., move, stand, animation) is started.
        public ushort CurrentActionID;

        // Does nothing when the action is already going on.
        public void Start(MovementAction action, double time)
        {
            if (CurrentAction == action && CurrentActionID != 0) return;
            PreviousAction = CurrentAction;
            CurrentAction = action;
            CurrentActionStartTime = time;
            CurrentActionID++;
            if (CurrentActionID == 0) CurrentActionID = 1; // 0 = none was started yet
        }
    
        // Where the agent is. For agents that were moved, or whose path ends suddenly: the next path of a steering agent begins at Center.
        public void SetPosition(in LocalTransform transform)
        {
            Center = transform.Position;
            Forward = math.normalizesafe(new float3(1f, 0f, 1f) * transform.Forward(), Forward);
            SteeringFallingBehind = false;
        }

        // For agents that have lost their path: without it a steering agent would walk on.
        public void StandStill(in LocalTransform transform, double time)
        {
            SetPosition(transform);
            Start(MovementAction.Stand, time);
            IntentAtGoal = MovementAction.Stand;
            DesiredSpeed = DistanceToGoal = 0f;
        }

        // Convert to string for debugging or display purposes.
        public override string ToString()
        {
            return $"Move Target: {Center}, Forward: {Forward}, DistanceToGoal: {DistanceToGoal}, SlackRadius: {SlackRadius}";
        }
    }
}