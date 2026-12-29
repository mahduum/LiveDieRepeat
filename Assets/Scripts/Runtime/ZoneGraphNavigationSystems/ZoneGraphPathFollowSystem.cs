using Runtime.CoreSystems;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* Signal SENDER (port of UMassZoneGraphPathFollowProcessor): advances every agent along its ZoneGraphShortPath at
       ZoneGraphAgentSettings.Speed and writes the result to MoveTarget (where steering should go) and
       ZoneGraphLaneLocationFragment (where the agent is on the graph). It does not move the transform itself, that is
       ZoneGraphAgentMoveSystem's job. At the end of a path it:
         - switches to NextLaneHandle when set and raises CurrentLaneChangedSignal,
         - raises FollowPointPathDoneSignal so ZoneGraphLaneNavigationSystem plans the next path (next frame).
       The agent stops at the end of its path for the rest of that frame and catches up in the next one, so its average
       speed is right but these two steps are uneven. Smooth steps would need the next path before this one ends.
       Single point (stand) paths are completed without a signal so standing agents do not re-plan every frame. */
    [UpdateBefore(typeof(TransformSystemGroup))]
    [BurstCompile]
    public partial struct ZoneGraphPathFollowSystem : ISystem
    {
        private ComponentLookup<CurrentLaneChangedSignal> _laneChangedLookup;
        private ComponentLookup<FollowPointPathDoneSignal> _pathDoneLookup;

        [BurstCompile]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneGraphDataSource>();
            state.RequireForUpdate<ZoneGraphShortPath>();
            _laneChangedLookup = state.GetComponentLookup<CurrentLaneChangedSignal>();
            _pathDoneLookup = state.GetComponentLookup<FollowPointPathDoneSignal>();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            var storage = SystemAPI.GetSingleton<ZoneGraphDataSource>().Storage;
            if (!storage.IsCreated)
            {
                return;
            }

            _laneChangedLookup.Update(ref state);
            _pathDoneLookup.Update(ref state);

            state.Dependency = new FollowPathJob
            {
                DeltaTime = SystemAPI.Time.DeltaTime,
                Storage = storage,
                LaneChangedSignal = _laneChangedLookup,
                PathDoneSignal = _pathDoneLookup,
            }.ScheduleParallel(state.Dependency);
        }

        [BurstCompile]
        private partial struct FollowPathJob : IJobEntity
        {
            public float DeltaTime;
            public BlobAssetReference<ZoneGraphStorage> Storage;

            // Only the enabled bit of the iterated entity is written; enabled bits are updated atomically, so writing them
            // from a parallel job is safe as long as every entity is written by one thread.
            [NativeDisableParallelForRestriction] public ComponentLookup<CurrentLaneChangedSignal> LaneChangedSignal;
            [NativeDisableParallelForRestriction] public ComponentLookup<FollowPointPathDoneSignal> PathDoneSignal;

            private void Execute(Entity entity, in ZoneGraphAgentSettings settings, ref ZoneGraphShortPath shortPath,
                ref ZoneGraphLaneLocationFragment laneLocation, ref MoveTarget moveTarget)
            {
                if (shortPath.IsDone())
                {
                    // A finished path is normally replaced before this job runs again. If not, nobody could plan (the graph
                    // was missing for a moment) and the signal is already cleared: ask again, or the agent waits forever.
                    if (shortPath.NumPoints > 1)
                    {
                        PathDoneSignal.SetComponentEnabled(entity, true);
                    }
                    return;
                }

                moveTarget.PreviousAction = moveTarget.CurrentAction;

                if (shortPath.NumPoints == 1)
                {
                    // stand path
                    var standPoint = shortPath.Points[0];
                    moveTarget.Center = standPoint.Position;
                    moveTarget.Forward = math.normalizesafe(standPoint.Tangent.ToXZ(), moveTarget.Forward);
                    moveTarget.DistanceToGoal = 0.0f;
                    moveTarget.DesiredSpeed = 0.0f;
                    moveTarget.CurrentAction = MovementAction.Stand;
                    moveTarget.IntentAtGoal = MovementAction.Stand;
                    shortPath.bDone = 1;
                    return;
                }

                var lastPoint = shortPath.Points[shortPath.NumPoints - 1];
                float pathLength = lastPoint.Distance;
                float step = settings.Speed * DeltaTime;
                float progress = shortPath.ProgressDistance + step;
                shortPath.ProgressDistance = math.min(progress, pathLength);

                // segment containing the current progress
                int segment = 0;
                while (segment < shortPath.NumPoints - 2 && shortPath.ProgressDistance >= shortPath.Points[segment + 1].Distance)
                {
                    segment++;
                }

                var from = shortPath.Points[segment];
                var to = shortPath.Points[segment + 1];
                float segmentLength = to.Distance - from.Distance;
                float t = segmentLength > 1e-4f
                    ? math.saturate((shortPath.ProgressDistance - from.Distance) / segmentLength)
                    : 1.0f;

                moveTarget.Center = math.lerp(from.Position, to.Position, t);
                moveTarget.Forward = math.normalizesafe(math.lerp(from.Tangent.ToXZ(), to.Tangent.ToXZ(), t), moveTarget.Forward);
                moveTarget.DistanceToGoal = pathLength - shortPath.ProgressDistance;
                moveTarget.DesiredSpeed = settings.Speed;
                moveTarget.CurrentAction = MovementAction.Move;
                moveTarget.IntentAtGoal = shortPath.EndOfPathIntent;

                laneLocation.DistanceAlongLane = math.lerp(from.DistanceAlongLane, to.DistanceAlongLane, t);

                if (shortPath.ProgressDistance < pathLength)
                {
                    return;
                }

                // End of path reached.
                shortPath.bDone = 1;
                // at most one step, so that many very short paths in a row slow the agent down instead of adding up to a jump
                shortPath.LeftoverDistance = math.min(progress - pathLength, step);
                laneLocation.DistanceAlongLane = shortPath.TargetDistanceAlongLane;

                // a next lane of an older graph is ignored, the agent then plans again from where it is
                ref var storage = ref Storage.Value;
                if (storage.Contains(shortPath.NextLaneHandle))
                {
                    ZoneGraphQuery.GetLaneLength(ref storage, (uint)shortPath.NextLaneHandle.Index, out var nextLaneLength);
                    laneLocation.LaneHandle = shortPath.NextLaneHandle;
                    // outgoing lanes and opposite adjacent (U-turn) lanes both start next to our end point
                    laneLocation.DistanceAlongLane = 0.0f;
                    laneLocation.LaneLength = nextLaneLength;
                    LaneChangedSignal.SetComponentEnabled(entity, true);
                }

                if (shortPath.EndOfPathIntent == MovementAction.Stand)
                {
                    moveTarget.CurrentAction = MovementAction.Stand;
                    moveTarget.DesiredSpeed = 0.0f;
                }

                PathDoneSignal.SetComponentEnabled(entity, true);
            }
        }
    }

    /* Minimal "steering": puts the agent exactly on its MoveTarget and faces it along MoveTarget.Forward.
       Replace with real steering/avoidance later (Mass: UMassSteerToMoveTargetProcessor + movement). */
    [UpdateAfter(typeof(ZoneGraphPathFollowSystem))]
    [UpdateBefore(typeof(TransformSystemGroup))]
    [BurstCompile]
    public partial struct ZoneGraphAgentMoveSystem : ISystem
    {
        [BurstCompile]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneGraphAgentSettings>();
        }

        [BurstCompile]
        public void OnUpdate(ref SystemState state)
        {
            state.Dependency = new MoveJob().ScheduleParallel(state.Dependency);
        }

        [BurstCompile]
        [WithAll(typeof(ZoneGraphAgentSettings))]
        private partial struct MoveJob : IJobEntity
        {
            private void Execute(in MoveTarget moveTarget, in ZoneGraphLaneLocationFragment laneLocation, ref LocalTransform transform)
            {
                if (!laneLocation.LaneHandle.IsValid())
                {
                    return; // not on the graph yet
                }

                transform.Position = moveTarget.Center;
                if (math.lengthsq(moveTarget.Forward) > 1e-6f)
                {
                    transform.Rotation = quaternion.LookRotationSafe(moveTarget.Forward, math.up());
                }
            }
        }
    }
}
