using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Transforms;

namespace Runtime.ZoneGraphNavigationSystems
{
    /* Moves agents that have ZoneAgentMotion towards their MoveTarget and around each other. Port of MassNavigation: UMassSteerToMoveTargetProcessor, UMassMovingAvoidanceProcessor,
       UMassStandingAvoidanceProcessor, UMassSmoothOrientationProcessor and the movement processors. All agents see the others as they were at the beginning of the frame, so the result
       does not depend on the order in which they are moved. All of it happens on the ground plane.
       Differences to Unreal: the 6 nearest obstacles count, not 6 out of the first 24 that are found; others on a bridge above are ignored; an agent that heads straight for another one passes
       it on the right instead of stopping; the way round an obstacle that does not give way is always known (GetWayRound); an agent that has reached its place brakes instead of drifting through it. */
    [UpdateAfter(typeof(ZoneGraphPathFollowSystem))]
    [UpdateBefore(typeof(ZoneGraphAgentMoveSystem))] // it moves the other agents, which must still be where they were
    [UpdateBefore(typeof(TransformSystemGroup))]
    [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
    public partial struct ZoneGraphSteeringSystem : ISystem
    {
        /* Others are on another level when they are this much higher or lower. */
        private const float MaxHeightDifference = 1.5f;
        private const float CellSize = 4f;
        private const int MaxColliders = 6;

        private EntityQuery _agents, _obstacles;

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneAgentMotion>();
            _agents = SystemAPI.QueryBuilder().WithAll<MoveTarget, ZoneGraphAgentSettings, LocalTransform>().Build();
            _obstacles = SystemAPI.QueryBuilder().WithAll<ZoneObstacle, LocalToWorld>().WithNone<MoveTarget>().Build();
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        public void OnUpdate(ref SystemState state)
        {
            // Every place in these arrays is written only because the queries have no enableable components.
            int agentCount = _agents.CalculateEntityCountWithoutFiltering();
            var neighbours = CollectionHelper.CreateNativeArray<Neighbour>(agentCount + _obstacles.CalculateEntityCountWithoutFiltering(), state.WorldUpdateAllocator, NativeArrayOptions.UninitializedMemory);
            var sorted = CollectionHelper.CreateNativeArray<Neighbour>(neighbours.Length, state.WorldUpdateAllocator, NativeArrayOptions.UninitializedMemory);
            var buckets = CollectionHelper.CreateNativeArray<int>(neighbours.Length, state.WorldUpdateAllocator, NativeArrayOptions.UninitializedMemory);
            var order = CollectionHelper.CreateNativeArray<int>(neighbours.Length, state.WorldUpdateAllocator, NativeArrayOptions.UninitializedMemory);
            var cells = CollectionHelper.CreateNativeArray<int>(math.ceilpow2(math.max(16, neighbours.Length)) + 1, state.WorldUpdateAllocator);

            var collectAgents = new CollectAgentsJob
            {
                Neighbours = neighbours.GetSubArray(0, agentCount), Buckets = buckets.GetSubArray(0, agentCount), CellsLength = cells.Length,
                MotionHandle = SystemAPI.GetComponentTypeHandle<ZoneAgentMotion>(true), StandingHandle = SystemAPI.GetComponentTypeHandle<ZoneAgentStanding>(true),
            }.ScheduleParallel(_agents, state.Dependency);
            var collectObstacles = new CollectObstaclesJob
            {
                Neighbours = neighbours.GetSubArray(agentCount, neighbours.Length - agentCount), Buckets = buckets.GetSubArray(agentCount, neighbours.Length - agentCount), CellsLength = cells.Length,
            }.ScheduleParallel(_obstacles, collectAgents); // not at once: both write parts of the same arrays
            var sort = new SortJob { Buckets = buckets, Order = order, Cells = cells }.Schedule(collectObstacles);
            var copy = new CopyJob { Neighbours = neighbours, Order = order, Sorted = sorted }.ScheduleParallel(neighbours.Length, CopyJob.BatchSize, sort);
            state.Dependency = new SteerJob
            {
                Neighbours = sorted, Cells = cells, Time = SystemAPI.Time.ElapsedTime,
                // Unreal: long frames must not make the forces explode
                DeltaTime = math.min(0.1f, SystemAPI.Time.DeltaTime),
            }.ScheduleParallel(copy);
        }

        /* An agent or obstacle, as the others see it. */
        private struct Neighbour
        {
            public Entity Entity;
            public float3 Position;
            public float2 Velocity, Forward, Ghost;
            public float Radius;
            public float GhostDeviation;
            public bool CanAvoid, IsMoving, HasGhost;
        }

        private static int2 GetCell(float2 position) => (int2)math.floor(position / CellSize);
        private static int GetBucket(int2 cell, int cellsLength) => (cell.x * 73856093 ^ cell.y * 19349663) & (cellsLength - 2);

        /* Not all agents steer. Whether they do is the same for a whole chunk. */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct CollectAgentsJob : IJobEntity, IJobEntityChunkBeginEnd
        {
            [NativeDisableParallelForRestriction] public NativeArray<Neighbour> Neighbours; // every entity has its own index
            [NativeDisableParallelForRestriction, WriteOnly] public NativeArray<int> Buckets;
            public int CellsLength;
            [ReadOnly] public ComponentTypeHandle<ZoneAgentMotion> MotionHandle;
            [ReadOnly] public ComponentTypeHandle<ZoneAgentStanding> StandingHandle;
            // Of the current chunk, empty if it does not have them. Without a value when the job is scheduled, which the safety system would reject.
            [NativeDisableContainerSafetyRestriction] private NativeArray<ZoneAgentMotion> _motions;
            [NativeDisableContainerSafetyRestriction] private NativeArray<ZoneAgentStanding> _standings;

            public bool OnChunkBegin(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask)
            {
                _motions = chunk.GetNativeArray(ref MotionHandle);
                _standings = chunk.GetNativeArray(ref StandingHandle);
                return true;
            }

            public void OnChunkEnd(in ArchetypeChunk chunk, int unfilteredChunkIndex, bool useEnabledMask, in v128 chunkEnabledMask, bool chunkWasExecuted) { }

            private void Execute(Entity entity, [EntityIndexInQuery] int index, [EntityIndexInChunk] int indexInChunk, in MoveTarget target, in ZoneGraphAgentSettings settings, in LocalTransform transform)
            {
                bool isMoving = target.CurrentActionID != 0 && target.CurrentAction == MovementAction.Move;
                var neighbour = new Neighbour
                {
                    Entity = entity, Position = transform.Position, Radius = settings.AgentRadius, IsMoving = isMoving,
                    Forward = math.normalizesafe(math.forward(transform.Rotation).xz),
                };
                if (_motions.Length > 0)
                {
                    neighbour.CanAvoid = true;
                    neighbour.Velocity = _motions[indexInChunk].Velocity.xz;
                    var standing = _standings.Length > 0 ? _standings[indexInChunk] : default;
                    if (!isMoving && standing.ActionID != 0 && standing.ActionID == target.CurrentActionID)
                    {
                        neighbour.HasGhost = true;
                        neighbour.Ghost = standing.Ghost;
                        neighbour.GhostDeviation = math.distance(standing.Ghost, target.Center.xz);
                    }
                }
                else if (isMoving) neighbour.Velocity = target.Forward.xz * target.DesiredSpeed;
                Neighbours[index] = neighbour;
                Buckets[index] = GetBucket(GetCell(neighbour.Position.xz), CellsLength);
            }
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct CollectObstaclesJob : IJobEntity
        {
            [NativeDisableParallelForRestriction] public NativeArray<Neighbour> Neighbours;
            [NativeDisableParallelForRestriction, WriteOnly] public NativeArray<int> Buckets;
            public int CellsLength;

            private void Execute(Entity entity, [EntityIndexInQuery] int index, in ZoneObstacle obstacle, in LocalToWorld transform)
            {
                Neighbours[index] = new Neighbour
                {
                    Entity = entity, Position = transform.Position, Velocity = obstacle.Velocity.xz, Radius = obstacle.Radius, IsMoving = true, // Unreal: assumed, avoided with full strength
                    Forward = math.normalizesafe(transform.Forward.xz),
                };
                Buckets[index] = GetBucket(GetCell(transform.Position.xz), CellsLength);
            }
        }

        /* Hash grid: the neighbours of bucket i are Sorted[Cells[i]..Cells[i + 1]], in the order of the query. Different cells may share a bucket.
           Only the order is found on one thread, the big structs are moved by CopyJob. Counting in parallel as well took longer, probably because
           of the additional jobs and because each bucket must then be sorted to get the same order in every run (median, player, 23 workers, 300 to 30000 agents). */
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct SortJob : IJob
        {
            [ReadOnly] public NativeArray<int> Buckets;
            [WriteOnly] public NativeArray<int> Order;
            public NativeArray<int> Cells;

            public void Execute()
            {
                foreach (int bucket in Buckets) Cells[bucket]++;
                int sum = 0;
                for (int i = 0; i < Cells.Length; i++) Cells[i] = sum += Cells[i];
                for (int i = Buckets.Length - 1; i >= 0; i--) Order[--Cells[Buckets[i]]] = i;
            }
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct CopyJob : IJobFor
        {
            public const int BatchSize = 256;
            [ReadOnly] public NativeArray<Neighbour> Neighbours;
            [ReadOnly] public NativeArray<int> Order;
            [WriteOnly] public NativeArray<Neighbour> Sorted;

            public void Execute(int index) => Sorted[index] = Neighbours[Order[index]];
        }

        /* To the left of a direction on the ground plane, x and z of the world. */
        private static float2 GetLeft(float2 forward) => new float2(-forward.y, forward.x);
        private static float Square(float x) => x * x;
        private static float Smooth(float x) => x * x * (3f - 2f * x);

        private static float2 Clamp(float2 vector, float length)
        {
            float lengthSq = math.lengthsq(vector);
            return lengthSq > length * length ? vector * (length / math.sqrt(lengthSq)) : vector;
        }

        private static float2 GetClosestPoint(float2 point, float2 start, float2 end)
        {
            float2 segment = end - start;
            float lengthSq = math.lengthsq(segment);
            return lengthSq > 1e-8f ? start + segment * math.saturate(math.dot(point - start, segment) / lengthSq) : start;
        }

        /* When two circles touch, or when they are nearest if they do not. */
        private static float GetTimeOfClosestApproach(float2 position, float2 velocity, float radius, float maxTime)
        {
            float a = math.lengthsq(velocity);
            if (a < 1e-8f) return 0f;
            float b = math.min(0f, math.dot(velocity, position));
            float c = math.lengthsq(position) - radius * radius;
            return math.clamp((-b - math.sqrt(math.max(0f, b * b - a * c))) / a, 0f, maxTime);
        }

        /* The same for a circle and a line with round ends (https://iquilezles.org/articles/intersectors). */
        private static float GetTimeOfClosestApproach(float2 position, float2 velocity, float radius, in Edge edge, float maxTime)
        {
            float2 direction = edge.End - edge.Start, relative = position - edge.Start;
            float velocitySq = math.lengthsq(velocity), directionSq = math.lengthsq(direction);
            float directionVelocity = math.dot(direction, velocity), directionRelative = math.dot(direction, relative);
            float a = directionSq * velocitySq - directionVelocity * directionVelocity;
            float b = directionSq * math.dot(velocity, relative) - directionRelative * directionVelocity;
            float c = directionSq * math.lengthsq(relative) - directionRelative * directionRelative - radius * radius * directionSq;
            float t = math.abs(a) > 1e-8f ? (-b - math.sqrt(math.max(0f, b * b - a * c))) / a : 0f;
            float y = directionRelative + t * directionVelocity;
            if (y > 0f && y < directionSq) return math.clamp(t, 0f, maxTime);
            return GetTimeOfClosestApproach(y <= 0f ? relative : position - edge.End, velocity, radius, maxTime);
        }

        private struct Collider
        {
            public Neighbour Other;
            public float DistanceSq;
        }

        /* A part of the edge of the lane. The lane is on its left. */
        private struct Edge
        {
            public float2 Start, End;
            public readonly float2 Left => GetLeft(math.normalizesafe(End - Start));
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private partial struct SteerJob : IJobEntity
        {
            [ReadOnly] public NativeArray<Neighbour> Neighbours;
            [ReadOnly] public NativeArray<int> Cells;
            public double Time;
            public float DeltaTime;

            private void Execute(Entity entity, in ZoneAgentSteering steering, in ZoneGraphAgentSettings settings, in ZoneGraphLaneLocationFragment location, in ZoneGraphCachedLaneFragment cachedLane,
                ref MoveTarget target, ref ZoneAgentMotion motion, ref ZoneAgentStanding standing, ref LocalTransform transform)
            {
                if (target.CurrentActionID == 0) return; // never had a lane

                var velocity = motion.Velocity.xz;
                float maxSpeed = settings.Speed * steering.MaxSpeedScale;
                float2 force = float2.zero;
                if (target.CurrentAction == MovementAction.Move)
                {
                    force = SteerToMovingTarget(steering, settings, transform, velocity, maxSpeed, ref target);
                    force = AvoidWhileMoving(entity, steering, settings, location, cachedLane, target, transform, velocity, maxSpeed, force);
                }
                else if (target.CurrentAction == MovementAction.Stand)
                {
                    force = SteerToStandingTarget(entity, steering, settings, target, transform, ref velocity, ref standing);
                    AvoidWhileStanding(entity, steering, settings, target, transform, ref standing);
                    target.SteeringFallingBehind = false;
                }
                else velocity = float2.zero;

                velocity = Clamp(velocity + force * DeltaTime, maxSpeed);
                motion.Velocity = new float3(velocity.x, 0f, velocity.y);
                transform.Position += motion.Velocity * DeltaTime;
                transform.Position.y = math.lerp(transform.Position.y, target.Center.y, Smoothing(steering.HeightSmoothingTime));
                Turn(steering, settings, target, velocity, ref transform);
            }

            private readonly float Smoothing(float time) => time > 1e-4f ? 1f - math.exp(-DeltaTime / time) : 1f;

            private static float GetLookAhead(in ZoneAgentSteering steering, in ZoneGraphAgentSettings settings) => math.max(0.01f, steering.LookAheadTime * settings.Speed);

            /* ---- UMassSteerToMoveTargetProcessor ---- */

            private static float2 SteerToMovingTarget(in ZoneAgentSteering steering, in ZoneGraphAgentSettings settings, in LocalTransform transform, float2 velocity, float maxSpeed, ref MoveTarget target)
            {
                float lookAhead = GetLookAhead(steering, settings);
                bool isStopping = target.IntentAtGoal == MovementAction.Stand;
                float arrivalFade = isStopping ? math.saturate(target.DistanceToGoal / lookAhead) : 1f;
                float prediction = lookAhead * arrivalFade;

                // Far from the line along the target the agent steers towards the line, near it along the line. Behind the target it steers to the target itself.
                float2 forward = math.normalizesafe(target.Forward.xz);
                float2 delta = transform.Position.xz - target.Center.xz;
                float forwardOffset = math.dot(forward, delta);
                float sidewaysOffset = math.dot(GetLeft(forward), delta);
                float steerForward = math.sqrt(math.max(0f, prediction * prediction - sidewaysOffset * sidewaysOffset));
                float2 toTarget = forward * math.clamp(forwardOffset + steerForward, 0f, prediction) - delta;
                float distance = math.length(toTarget);
                float2 direction = distance > 1e-4f ? toTarget / distance : float2.zero;

                float speed = settings.Speed * GetDirectionalSpeedScale(math.normalizesafe(math.forward(transform.Rotation).xz), direction);
                float t = math.min(math.abs(forwardOffset) / lookAhead, 1f);
                float catchUpSpeed = forwardOffset < 0f ? math.lerp(speed, maxSpeed, t) : speed * (1f - t) * (1f - t);
                speed = math.max(catchUpSpeed, math.min(math.abs(sidewaysOffset) / lookAhead, 1f) * speed);
                if (isStopping) speed *= math.sqrt(math.max(arrivalFade, math.saturate(distance / lookAhead)));

                target.SteeringFallingBehind = forwardOffset < -0.8f * lookAhead;
                return (direction * speed - velocity) / steering.ReactionTime;
            }

            private float2 SteerToStandingTarget(Entity entity, in ZoneAgentSteering steering, in ZoneGraphAgentSettings settings, in MoveTarget target, in LocalTransform transform,
                ref float2 velocity, ref ZoneAgentStanding standing)
            {
                if (standing.ActionID != target.CurrentActionID)
                {
                    standing = new ZoneAgentStanding
                    {
                        ActionID = target.CurrentActionID, Ghost = target.Center.xz, Target = target.Center.xz, EnteredFromMove = target.PreviousAction == MovementAction.Move,
                        TargetSelectionCooldown = GetCooldown(entity, steering, target.CurrentActionID),
                    };
                }
                standing.TargetSelectionCooldown = math.max(0f, standing.TargetSelectionCooldown - DeltaTime);

                if (!standing.IsUpdatingTarget)
                {
                    // Follow the ghost once in a while, when it has moved far enough. Not all agents react alike.
                    float variance = steering.TargetMoveThresholdVariance;
                    float threshold = steering.TargetMoveThreshold * (1f - variance + 2f * variance * Random.CreateFromIndex((uint)entity.Index).NextFloat());
                    if (standing.TargetSelectionCooldown <= 0f && math.distancesq(standing.Target, standing.Ghost) > threshold * threshold)
                    {
                        standing.Target = standing.Ghost;
                        standing.TrackedTargetSpeed = 0f;
                        standing.IsUpdatingTarget = true;
                        standing.EnteredFromMove = false;
                    }
                }
                else
                {
                    standing.Target = standing.Ghost;
                    float ghostSpeed = math.length(standing.GhostVelocity);
                    if (ghostSpeed > standing.TrackedTargetSpeed * steering.TargetSpeedHysteresisScale) standing.TrackedTargetSpeed = math.max(standing.TrackedTargetSpeed, ghostSpeed);
                    else
                    {
                        // it slows down: this step is over
                        standing.TargetSelectionCooldown = GetCooldown(entity, steering, (int)math.hash(standing.Ghost));
                        standing.IsUpdatingTarget = false;
                    }
                }

                float2 delta = standing.Target - transform.Position.xz;
                float distance = math.length(delta);
                if (distance <= steering.DeadZoneRadius)
                {
                    if (math.lengthsq(velocity) < steering.LowSpeedThreshold * steering.LowSpeedThreshold)
                    {
                        velocity = float2.zero;
                        return float2.zero;
                    }
                    return Clamp(-velocity / steering.ReactionTime, steering.MaxAcceleration);
                }
                float2 direction = delta / distance;
                float speed = settings.Speed * math.sqrt(math.saturate((distance - steering.DeadZoneRadius) / math.max(0.01f, GetLookAhead(steering, settings) - steering.DeadZoneRadius)));
                // steps to make room are quick in every direction
                if (standing.EnteredFromMove) speed *= GetDirectionalSpeedScale(math.normalizesafe(math.forward(transform.Rotation).xz), direction);
                return Clamp((direction * speed - velocity) / steering.ReactionTime, steering.MaxAcceleration);
            }

            /* Slower sideways and backwards: the distance to an ellipse. */
            private static float GetDirectionalSpeedScale(float2 forward, float2 direction)
            {
                const float side = 0.5f;
                float x = math.dot(GetLeft(forward), direction), y = math.dot(forward, direction);
                float along = y > 0f ? 1f : 0.25f;
                float disc = side * side * y * y + along * along * x * x;
                return disc > 1e-8f ? side * along / math.sqrt(disc) : 0f;
            }

            private static float GetCooldown(Entity entity, in ZoneAgentSteering steering, int step)
            {
                float variance = steering.TargetSelectionCooldownVariance;
                return steering.TargetSelectionCooldown * Random.CreateFromIndex(math.hash(new int2(entity.Index, step)) >> 1).NextFloat(1f - variance, 1.0001f + variance);
            }

            /* ---- UMassMovingAvoidanceProcessor ---- */

            private float2 AvoidWhileMoving(Entity entity, in ZoneAgentSteering steering, in ZoneGraphAgentSettings settings, in ZoneGraphLaneLocationFragment location,
                in ZoneGraphCachedLaneFragment cachedLane, in MoveTarget target, in LocalTransform transform, float2 velocity, float maxSpeed, float2 steeringForce)
            {
                float2 position = transform.Position.xz;
                float radius = settings.AgentRadius;
                float nearStart = target.PreviousAction != MovementAction.Move ? math.saturate((float)(Time - target.CurrentActionStartTime) / math.max(1e-3f, steering.StartOfPathDuration)) : 1f;
                float nearEnd = target.IntentAtGoal == MovementAction.Stand ? math.saturate(target.DistanceToGoal / math.max(0.01f, steering.EndOfPathDuration * settings.Speed)) : 1f;
                float startScale = math.lerp(steering.StartOfPathAvoidanceScale, 1f, nearStart);
                float endScale = math.lerp(steering.EndOfPathAvoidanceScale, 1f, nearEnd);
                float2 force = steeringForce;

                var edges = new FixedList512Bytes<Edge>();
                if (!target.IsOffBoundaries) GetLaneEdges(location, cachedLane, ref edges);
                float2 wanted = Clamp(velocity + Clamp(force, steering.MaxAcceleration) * DeltaTime, maxSpeed);
                float2 separation = float2.zero;
                foreach (var edge in edges)
                {
                    float2 left = edge.Left;
                    float2 fromStart = position - edge.Start;
                    float away = math.dot(left, fromStart), along = math.dot(math.normalizesafe(edge.End - edge.Start), fromStart);
                    if (away >= 0f)
                    {
                        float time = GetTimeOfClosestApproach(position, wanted, radius, edge, steering.EnvironmentPredictiveAvoidanceTime);
                        float2 hit = position + wanted * time;
                        float2 relative = hit - GetClosestPoint(hit, edge.Start, edge.End);
                        float distance = math.length(relative);
                        float penetration = radius * steering.PredictiveAvoidanceRadiusScale + steering.EnvironmentPredictiveAvoidanceDistance - distance;
                        float soon = 1f - time / steering.EnvironmentPredictiveAvoidanceTime;
                        force += (distance > 1e-4f ? relative / distance : left)
                                 * (Square(math.saturate(penetration / steering.EnvironmentPredictiveAvoidanceDistance)) * (1f + soon * soon) * steering.EnvironmentPredictiveAvoidanceStiffness * endScale);
                    }
                    if (along < 0f || along > math.distance(edge.Start, edge.End) || away <= -steering.EnvironmentSeparationBehindEdgeDistanceScale * radius) continue;
                    // well behind the edge this trumps everything else
                    float strength = away < -0.25f * radius ? 10f : Smooth(math.saturate((radius * steering.SeparationRadiusScale + steering.EnvironmentSeparationDistance - away) / steering.EnvironmentSeparationDistance));
                    separation += left * (steering.EnvironmentSeparationStiffness * strength);
                }
                force += separation;

                wanted = Clamp(velocity + Clamp(force, steering.MaxAcceleration) * DeltaTime, maxSpeed);
                var colliders = FindColliders(entity, transform.Position, steering.ObstacleDetectionDistance);
                float predictiveRadius = radius * steering.PredictiveAvoidanceRadiusScale;
                foreach (var collider in colliders)
                {
                    var other = collider.Other;
                    float2 relative = position - other.Position.xz;
                    float2 relativeVelocity = wanted - other.Velocity;
                    // Also an agent that stands before an obstacle wants to go on. From its velocity alone it would not find the way round one that does not give way.
                    float2 course = math.normalizesafe(other.CanAvoid ? relativeVelocity : relativeVelocity + math.normalizesafe(target.Forward.xz) * (0.25f * settings.Speed));
                    float2 wayRound = other.CanAvoid ? float2.zero : GetWayRound(other, edges, relative, course, 2f * radius * steering.StaticObstacleClearanceScale);
                    float distance = math.length(relative);
                    // exactly in the same place: both have to choose opposite directions
                    float2 normal = distance > 1e-4f ? relative / distance : new float2(entity.Index < other.Entity.Index ? 1f : -1f, 0f);
                    float standingScale = other.IsMoving ? 1f : steering.StandingObstacleAvoidanceScale;

                    float penetration = radius * steering.SeparationRadiusScale + other.Radius + steering.ObstacleSeparationDistance - distance;
                    force += Blend(normal, wayRound, course) * (steering.ObstacleSeparationStiffness * Square(math.saturate(penetration / steering.ObstacleSeparationDistance)) * standingScale);

                    float time = GetTimeOfClosestApproach(relative, relativeVelocity, predictiveRadius + other.Radius, steering.PredictiveAvoidanceTime);
                    float2 hit = relative + relativeVelocity * time;
                    // Straight on: without a side the two would only push each other back. Everybody passes on the right.
                    float sideways = math.dot(GetLeft(course), hit);
                    if (other.CanAvoid && math.abs(sideways) < 0.05f) hit -= GetLeft(course) * (sideways + 0.05f);
                    float hitDistance = math.length(hit);
                    float2 hitNormal = hitDistance > 1e-4f ? hit / hitDistance : normal;
                    penetration = predictiveRadius + other.Radius + steering.PredictiveAvoidanceDistance - hitDistance;
                    force += Blend(hitNormal, wayRound, course)
                             * (Square(math.saturate(penetration / steering.PredictiveAvoidanceDistance)) * (1f - time / steering.PredictiveAvoidanceTime) * steering.ObstaclePredictiveAvoidanceStiffness * standingScale);
                }

                // the fades concern avoiding only, not the way to the target
                return Clamp(steeringForce + (force - steeringForce) * (startScale * endScale), steering.MaxAcceleration);
            }

            /* The more head-on, the more towards the forced direction. */
            private static float2 Blend(float2 normal, float2 forced, float2 course) =>
                math.all(forced == 0f) ? normal : math.normalizesafe(math.lerp(normal, forced, math.max(0f, -math.dot(normal, course))), normal);

            /* The side on which to pass an obstacle that does not give way: where the agent already is, unless the gap to the edge of the lane is too narrow there or it heads
               straight for the obstacle, then where there is more room. Unreal only knows the narrow gaps, and agents can come to rest before an obstacle that they could pass. */
            private static float2 GetWayRound(in Neighbour obstacle, in FixedList512Bytes<Edge> edges, float2 relative, float2 course, float minClearance)
            {
                float2 left = GetLeft(course);
                float leftRoom = float.MaxValue, rightRoom = float.MaxValue;
                foreach (var edge in edges)
                {
                    float2 offset = obstacle.Position.xz - GetClosestPoint(obstacle.Position.xz, edge.Start, edge.End);
                    float room = (math.dot(offset, edge.Left) < 0f ? -math.length(offset) : math.length(offset)) - obstacle.Radius;
                    // edges point to the inside
                    if (math.dot(edge.Left, left) < 0f) leftRoom = math.min(leftRoom, room); else rightRoom = math.min(rightRoom, room);
                }
                float sideways = math.dot(left, relative);
                bool isLeft = math.abs(sideways) < 0.05f ? leftRoom > rightRoom : sideways > 0f;
                if ((isLeft ? leftRoom : rightRoom) < minClearance) isLeft = leftRoom > rightRoom;
                return isLeft ? left : -left;
            }

            /* UMassZoneGraphLaneCacheBoundaryProcessor: both edges of the segment beside the target and of its neighbours. */
            private static void GetLaneEdges(in ZoneGraphLaneLocationFragment location, in ZoneGraphCachedLaneFragment lane, ref FixedList512Bytes<Edge> edges)
            {
                if (lane.NumPoints < 2) return;
                // just after a change of lanes the cached lane is still the one before
                int segment = lane.FindSegmentIndexAtDistance(lane.LaneHandle == location.LaneHandle ? location.DistanceAlongLane : lane.LaneLength);
                int first = math.max(0, segment - 1), last = math.min(segment + 1, lane.NumPoints - 2);
                float halfWidth = lane.LaneWidth.Get() * 0.5f;
                AddEdges(lane, first, last, halfWidth + lane.LaneLeftSpace.Get(), true, ref edges);
                AddEdges(lane, first, last, -halfWidth - lane.LaneRightSpace.Get(), false, ref edges);
            }

            private static void AddEdges(in ZoneGraphCachedLaneFragment lane, int first, int last, float offset, bool isReversed, ref FixedList512Bytes<Edge> edges)
            {
                var points = new FixedList64Bytes<float2>();
                for (int i = first; i <= last + 1; i++)
                {
                    float2 before = GetLeft(GetDirection(lane, math.max(first, i - 1))), after = GetLeft(GetDirection(lane, math.min(last, i)));
                    float2 miter = (before + after) * 0.5f;
                    float lengthSq = math.lengthsq(miter);
                    if (lengthSq > 1e-4f) miter *= math.min(1f / lengthSq, 20f);
                    points.Add(lane.LanePoints[i].xz + miter * offset);
                }
                // on the inside of a narrow bend the outer two cross
                if (points.Length == 4 && Intersects(points[0], points[1], points[2], points[3], out float2 crossing))
                {
                    points[1] = crossing;
                    points[2] = points[3];
                    points.Length = 3;
                }
                for (int i = 0; i + 1 < points.Length; i++) edges.Add(isReversed ? new Edge { Start = points[i + 1], End = points[i] } : new Edge { Start = points[i], End = points[i + 1] });
            }

            private static float2 GetDirection(in ZoneGraphCachedLaneFragment lane, int segment) => math.normalizesafe(lane.LanePoints[segment + 1].xz - lane.LanePoints[segment].xz);

            private static bool Intersects(float2 a, float2 b, float2 c, float2 d, out float2 point)
            {
                float2 ab = b - a, cd = d - c;
                float cross = ab.x * cd.y - ab.y * cd.x;
                point = default;
                if (math.abs(cross) < 1e-6f) return false;
                float2 ac = c - a;
                float t = (ac.x * cd.y - ac.y * cd.x) / cross, u = (ac.x * ab.y - ac.y * ab.x) / cross;
                point = a + ab * t;
                return t >= 0f && t <= 1f && u >= 0f && u <= 1f;
            }

            /* The nearest ones, in a fixed order: by distance, then by entity. */
            private readonly FixedList512Bytes<Collider> FindColliders(Entity self, float3 position, float maxDistance)
            {
                var result = new FixedList512Bytes<Collider>();
                int2 min = GetCell(position.xz - maxDistance), max = GetCell(position.xz + maxDistance);
                int2 cell;
                for (cell.y = min.y; cell.y <= max.y; cell.y++)
                {
                    for (cell.x = min.x; cell.x <= max.x; cell.x++)
                    {
                        int bucket = GetBucket(cell, Cells.Length);
                        for (int i = Cells[bucket]; i < Cells[bucket + 1]; i++)
                        {
                            var other = Neighbours[i];
                            float distanceSq = math.distancesq(other.Position.xz, position.xz);
                            if (!(distanceSq <= maxDistance * maxDistance) || other.Entity == self || math.abs(other.Position.y - position.y) > MaxHeightDifference
                                || !math.all(GetCell(other.Position.xz) == cell)) continue;
                            int place = result.Length;
                            while (place > 0 && (distanceSq < result[place - 1].DistanceSq || (distanceSq == result[place - 1].DistanceSq && other.Entity.Index < result[place - 1].Other.Entity.Index))) place--;
                            if (place == MaxColliders) continue;
                            if (result.Length == MaxColliders) result.Length--;
                            result.InsertRange(place, 1);
                            result[place] = new Collider { Other = other, DistanceSq = distanceSq };
                        }
                    }
                }
                return result;
            }

            /* ---- UMassStandingAvoidanceProcessor: moves the ghost ---- */

            private void AvoidWhileStanding(Entity entity, in ZoneAgentSteering steering, in ZoneGraphAgentSettings settings, in MoveTarget target, in LocalTransform transform, ref ZoneAgentStanding standing)
            {
                float2 toCentre = target.Center.xz - standing.Ghost;
                float distanceToCentre = math.length(toCentre);
                float2 wanted = distanceToCentre > 0.01f ? toCentre / distanceToCentre * (steering.GhostMaxSpeed * math.saturate(distanceToCentre / steering.GhostStandSlowdownRadius)) : float2.zero;
                float2 force = (wanted - standing.GhostVelocity) / steering.GhostSteeringReactionTime;
                float2 forward = target.Forward.xz;
                float movingStiffness = steering.GhostSeparationStiffness * steering.MovingObstacleAvoidanceScale, movingDistance = steering.GhostSeparationDistance * steering.MovingObstacleAvoidanceScale;

                foreach (var collider in FindColliders(entity, transform.Position, steering.GhostObstacleDetectionDistance))
                {
                    var other = collider.Other;
                    float radius = settings.AgentRadius * steering.GhostSeparationRadiusScale + other.Radius;
                    float2 obstacle;
                    float stiffness, separation;
                    if (other.HasGhost)
                    {
                        // more when the other one is far from its place itself
                        obstacle = other.Ghost;
                        stiffness = math.lerp(steering.GhostSeparationStiffness, movingStiffness, math.saturate(other.GhostDeviation / math.max(0.01f, steering.GhostToTargetMaxDeviation)));
                        separation = steering.GhostSeparationDistance;
                    }
                    else
                    {
                        // Somebody who passes needs room ahead, above all in front of the agent.
                        float inFront = Square(math.max(0f, math.dot(forward, math.normalizesafe(other.Position.xz - standing.Ghost))));
                        float room = other.Radius * steering.MovingObstaclePersonalSpaceScale * math.lerp(steering.MovingObstacleDirectionalScale, 1f, inFront);
                        obstacle = GetClosestPoint(standing.Ghost, other.Position.xz, other.Position.xz + other.Forward * room);
                        stiffness = movingStiffness;
                        separation = movingDistance;
                    }
                    float2 relative = standing.Ghost - obstacle;
                    float distance = math.length(relative);
                    float2 normal = distance > 1e-4f ? relative / distance : new float2(entity.Index < other.Entity.Index ? 1f : -1f, 0f);
                    force += normal * (stiffness * Smooth(math.saturate((radius + separation - distance) / separation)));
                }

                standing.GhostVelocity += Clamp(force, steering.GhostMaxAcceleration) * DeltaTime;
                standing.GhostVelocity *= 1f - Smoothing(steering.GhostVelocityDampingTime);
                standing.Ghost += standing.GhostVelocity * DeltaTime;
                standing.Ghost = target.Center.xz + Clamp(standing.Ghost - target.Center.xz, steering.GhostToTargetMaxDeviation);
            }

            /* ---- UMassSmoothOrientationProcessor ---- */

            private readonly void Turn(in ZoneAgentSteering steering, in ZoneGraphAgentSettings settings, in MoveTarget target, float2 velocity, ref LocalTransform transform)
            {
                float weight = steering.StandingTargetWeight;
                if (target.CurrentAction == MovementAction.Move)
                {
                    float anticipation = steering.OrientationEndOfPathDuration * settings.Speed;
                    float fade = target.IntentAtGoal == MovementAction.Stand && target.DistanceToGoal < anticipation ? Square(math.saturate(target.DistanceToGoal / anticipation)) : 1f;
                    weight = math.lerp(steering.StandingTargetWeight, steering.MovingTargetWeight, fade);
                }
                float2 forward = target.Forward.xz;
                float current = GetYaw(math.forward(transform.Rotation).xz);
                float wanted = math.lengthsq(forward) > 1e-6f ? GetYaw(forward) : current;
                // Unreal takes the direction of a standing agent as north, which turns everybody a little
                if (math.lengthsq(velocity) > 1e-4f) wanted = GetYaw(velocity) + GetAngle(GetYaw(velocity), wanted) * weight;
                transform.Rotation = quaternion.RotateY(current + GetAngle(current, wanted) * Smoothing(steering.OrientationSmoothingTime));
            }

            private static float GetYaw(float2 direction) => math.atan2(direction.x, direction.y);

            /* From a to b, the short way. */
            private static float GetAngle(float a, float b)
            {
                float angle = math.fmod(b - a, 2f * math.PI);
                return angle > math.PI ? angle - 2f * math.PI : angle < -math.PI ? angle + 2f * math.PI : angle;
            }
        }
    }
}
