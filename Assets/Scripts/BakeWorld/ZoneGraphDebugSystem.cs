#if UNITY_EDITOR
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using Random = Unity.Mathematics.Random;

namespace BakeWorld
{
    /* Draws the graph for 10 s after every build, in the editor world and in Play Mode: magenta = control points, arrows in one colour per lane
       = lanes in travel direction, cyan = zone boundaries. Not Burst compiled: Debug.DrawLine is a managed call. */
    [WorldSystemFilter(WorldSystemFilterFlags.Default | WorldSystemFilterFlags.Editor)]
    public partial struct ZoneGraphDebugSystem : ISystem
    {
        /* Drawing more takes longer than building. */
        private const int MaxDrawnLanes = 5000;
        private const float Seconds = 10f;

        private uint _drawn;

        public void OnCreate(ref SystemState state) => state.RequireForUpdate<ZoneGraphDataSource>();

        public void OnUpdate(ref SystemState state)
        {
            var graph = SystemAPI.GetSingleton<ZoneGraphDataSource>().Graph;
            if (!graph.IsCreated || graph.Version == _drawn) return;
            _drawn = graph.Version;

            // through a read-only lookup: buffers in SystemAPI.Query count as written, which marks every road as changed
            var pointLookup = SystemAPI.GetBufferLookup<ZoneRoadPoint>(true);
            foreach (var (_, entity) in SystemAPI.Query<RefRO<ZoneRoad>>().WithAll<ZoneRoadPoint>().WithEntityAccess())
            {
                var points = pointLookup[entity];
                for (int i = 1; i < points.Length; i++)
                {
                    if (points[i].Path == points[i - 1].Path) Debug.DrawLine(points[i - 1].Position, points[i].Position, Color.magenta, Seconds);
                }
            }

            var random = new Random(1);
            int drawnLanes = 0;
            foreach (var region in graph.Regions)
            {
                if (!region.Storage.IsCreated) continue;
                Draw(ref region.Storage.Value, ref random);
                drawnLanes += region.Storage.Value.Lanes.Length;
                if (drawnLanes >= MaxDrawnLanes) break;
            }
        }

        private static void Draw(ref ZoneGraphStorage graph, ref Random random)
        {
            for (int i = 0; i < math.min(graph.Lanes.Length, MaxDrawnLanes); i++)
            {
                var lane = graph.Lanes[i];
                var colour = new Color(random.NextFloat(), random.NextFloat(), random.NextFloat());
                for (int k = lane.PointsBegin + 1; k < lane.PointsEnd; k++)
                {
                    DrawArrow(graph.LanePoints[k - 1], graph.LanePoints[k], graph.LaneUpVectors[k], graph.LaneTangentVectors[k], colour);
                }
            }

            for (int i = 0; i < math.min(graph.Zones.Length, MaxDrawnLanes); i++)
            {
                var zone = graph.Zones[i];
                for (int k = zone.BoundaryPointsBegin; k < zone.BoundaryPointsEnd; k++)
                {
                    int next = k + 1 < zone.BoundaryPointsEnd ? k + 1 : zone.BoundaryPointsBegin;
                    Debug.DrawLine(graph.BoundaryPoints[k], graph.BoundaryPoints[next], Color.cyan, Seconds);
                }
            }
        }

        private static void DrawArrow(float3 from, float3 to, float3 up, float3 forward, Color colour)
        {
            Debug.DrawLine(from, to, colour, Seconds);
            foreach (float angle in stackalloc[] { 135f, 225f })
            {
                Debug.DrawLine(to, to + math.mul(quaternion.AxisAngle(up, math.radians(angle)), forward), colour, Seconds);
            }
        }
    }

    /* Draws in every frame of Play Mode: a red bar at the beginning of stopped lanes, and yellow lines from waiting agents to their places. */
    public partial struct ZoneLaneStateDebugSystem : ISystem
    {
        private const int MaxLanes = 5000;

        public void OnCreate(ref SystemState state)
        {
            state.RequireForUpdate<ZoneGraphDataSource>();
            state.RequireForUpdate<ZoneLaneStates>();
        }

        public void OnUpdate(ref SystemState state)
        {
            var graph = SystemAPI.GetSingleton<ZoneGraphDataSource>().Graph;
            state.EntityManager.CompleteDependencyBeforeRO<ZoneLaneStates>();
            var states = SystemAPI.GetSingleton<ZoneLaneStates>().AsReadOnly();
            if (!graph.IsCreated || !states.HasStopped) return;

            int lanes = 0;
            foreach (var region in graph.Regions)
            {
                if (!region.Storage.IsCreated) continue;
                ref var storage = ref region.Storage.Value;
                for (int i = 0; i < storage.Lanes.Length && lanes < MaxLanes; i++, lanes++)
                {
                    if (!states.IsStopped(storage.LaneKeys[i])) continue;
                    var lane = storage.Lanes[i];
                    float3 start = storage.LanePoints[lane.PointsBegin];
                    float3 side = math.cross(storage.LaneTangentVectors[lane.PointsBegin], storage.LaneUpVectors[lane.PointsBegin]) * (lane.Width * 0.5f);
                    Debug.DrawLine(start - side, start + side, Color.red);
                }
            }

            foreach (var (waiting, path, transform, entity) in SystemAPI.Query<RefRO<ZoneWaiting>, RefRO<ZoneGraphShortPath>, RefRO<LocalTransform>>().WithEntityAccess())
            {
                if (waiting.ValueRO.Slot < 0 || !graph.Contains(path.ValueRO.NextLaneHandle)) continue;
                var behaviour = state.EntityManager.GetSharedComponent<ZoneAgentBehaviour>(entity);
                Debug.DrawLine(transform.ValueRO.Position, ZoneCrossings.GetPlace(graph, behaviour, path.ValueRO.NextLaneHandle, waiting.ValueRO.Slot), Color.yellow);
            }
        }
    }
}
#endif
