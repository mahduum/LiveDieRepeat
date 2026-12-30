using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Data;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Burst;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Jobs;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTestSupport
{
    /* What player-built roads cost while thousands of agents drive: a grid of streets with generated junctions, edited through ZoneGraphRoads as a
       building tool would do it. Numbers only mean something in a player. Build one with the define ZONEGRAPH_BENCHMARK and start it with
       "-zonegraphBenchmark <result file> [size of the grid] [agents] [region size] [steer]". */
    public static class ZoneGraphBenchmark
    {
        private const int Frames = 1200;

#if ZONEGRAPH_BENCHMARK && !UNITY_EDITOR
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void RunInPlayer()
        {
            var arguments = Environment.GetCommandLineArgs();
            int at = Array.IndexOf(arguments, "-zonegraphBenchmark");
            if (at < 0) return;
            string Argument(int index, string other) => at + index < arguments.Length ? arguments[at + index] : other;
            string result;
            try
            {
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                result = Run(int.Parse(Argument(2, "60")), int.Parse(Argument(3, "10000")), float.Parse(Argument(4, "128"), culture), Argument(5, "") == "steer");
            }
            catch (Exception exception)
            {
                result = exception.ToString();
            }
            File.WriteAllText(Argument(1, "zonegraph.txt"), result);
            Application.Quit();
        }
#endif

        public static string Run(int size, int agentCount, float regionSize, bool steers = false)
        {
            var text = new StringBuilder();
            float regionSizeBefore = AgentWorld.RegionSize;
            AgentWorld.RegionSize = regionSize;
            using var game = new AgentWorld();
            AgentWorld.RegionSize = regionSizeBefore;
            var entities = game.Entities;
            var random = new Random(3);

            var watch = Stopwatch.StartNew();
            var roads = ZoneGraphCityGenerator.AddPlayerCity(game, size);
            text.AppendLine($"{size} x {size} junctions, {roads.Count} streets, made in {watch.ElapsedMilliseconds} ms, {JobsUtility.JobWorkerCount} workers");
            watch.Restart();
            game.Build();
            int lanes = 0;
            var places = new List<float3>();
            foreach (var region in game.Regions.Regions)
            {
                if (!region.Storage.IsCreated) continue;
                ref var storage = ref region.Storage.Value;
                lanes += storage.Lanes.Length;
                for (int i = 0; i < storage.Lanes.Length; i++) places.Add(storage.LanePoints[storage.Lanes[i].PointsBegin]);
            }
            text.AppendLine($"{lanes} lanes in {game.Regions.Regions.Length} regions, first build {watch.ElapsedMilliseconds} ms");

            text.AppendLine(MeasurePathSearch(game.Regions, ref random));

            var first = steers ? AgentWorld.AddAgent(entities, float3.zero, speed: 1.4f, radius: 0.3f, steering: ZoneAgentSteering.Default) : game.AddAgent(float3.zero);
            text.AppendLine($"{agentCount} agents{(steers ? " that avoid each other" : "")}");
            using (var copies = entities.Instantiate(first, agentCount - 1, Allocator.Temp))
            {
                for (int i = 0; i < copies.Length; i++)
                {
                    entities.SetComponentData(copies[i], LocalTransform.FromPosition(places[random.NextInt(places.Count)]));
                    entities.SetComponentData(copies[i], new ZoneGraphAgentRandom { Value = Random.CreateFromIndex((uint)i) });
                }
            }

            var simulation = game.World.GetExistingSystemManaged<SimulationSystemGroup>();
            double time = 0;
            // the main thread only starts the jobs, as in a game that does other things until the end of the frame
            double Frame(bool waitForJobs)
            {
                time += 1 / 60.0;
                game.World.SetTime(new TimeData(time, 1 / 60f));
                var frame = Stopwatch.StartNew();
                simulation.Update();
                if (waitForJobs) entities.CompleteAllTrackedJobs();
                double milliseconds = frame.Elapsed.TotalMilliseconds;
                int rest = 16 - (int)frame.ElapsedMilliseconds;
                if (rest > 0) Thread.Sleep(rest);
                return milliseconds;
            }
            for (int i = 0; i < 120; i++) Frame(true);

            foreach (bool waitForJobs in new[] { false, true })
            {
                foreach (bool isEditing in new[] { false, true })
                {
                    var frames = new List<double>();
                    var edits = new List<double>();
                    var delays = new List<double>();
                    Stopwatch sinceEdit = null;
                    entities.CompleteAllTrackedJobs();
                    uint version = game.Published;
                    for (int i = 0; i < Frames; i++)
                    {
                        if (isEditing && sinceEdit == null)
                        {
                            sinceEdit = Stopwatch.StartNew();
                            var road = roads[random.NextInt(roads.Count)];
                            var points = entities.GetBuffer<ZoneRoadPoint>(road, true).ToNativeArray(Allocator.Temp);
                            var point = points[1];
                            point.Position += random.NextFloat3(-0.05f, 0.05f);
                            points[1] = point;
                            ZoneGraphRoads.SetPoints(entities, ref road, points);
                            points.Dispose();
                            edits.Add(sinceEdit.Elapsed.TotalMilliseconds);
                        }
                        frames.Add(Frame(waitForJobs));
                        if (sinceEdit == null || game.Published == version) continue;
                        version = game.Published;
                        delays.Add(sinceEdit.Elapsed.TotalMilliseconds);
                        sinceEdit = null;
                    }
                    text.AppendLine($"{(waitForJobs ? "frame with all jobs" : "main thread")}, {(isEditing ? "constant editing" : "no edits")}: {Statistics(frames)}");
                    if (isEditing) text.AppendLine($"    the edit itself {Statistics(edits)}; visible after {Statistics(delays)}; last build: {game.Builder.SampledRoadCount} roads, {game.Builder.BuiltRegionCount} regions");
                }
            }

            // the work of a build alone, without the frames in between
            var builds = new List<double>();
            for (int i = 0; i < 100; i++)
            {
                var road = roads[random.NextInt(roads.Count)];
                entities.GetBuffer<ZoneRoadPoint>(road).ElementAt(1).Position.y += 0.01f;
                entities.CompleteAllTrackedJobs();
                watch.Restart();
                game.Build();
                builds.Add(watch.Elapsed.TotalMilliseconds);
            }
            text.AppendLine($"a whole build at once: {Statistics(builds)}");
            return text.ToString();
        }

        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct FindPathJob : IJob
        {
            public ZoneGraph Graph;
            public ZoneGraphLaneLocation Start, Goal;
            public NativeList<ZonePathLane> Path;
            public NativeReference<float> Length;

            public void Execute()
            {
                bool isFound = ZoneGraphPathfinder.FindPath(Graph, Start, Goal, new ZoneGraphPathfinder.Options { LaneChangeCost = 5f }, Path, out float length);
                Length.Value = isFound ? length : -1f;
            }
        }

        /* From anywhere to anywhere, on one thread. */
        private static string MeasurePathSearch(ZoneGraph graph, ref Random random)
        {
            using var path = new NativeList<ZonePathLane>(1024, Allocator.TempJob);
            using var length = new NativeReference<float>(Allocator.TempJob);
            var times = new List<double>();
            int found = 0;
            float longest = 0f;
            for (int i = 0; i < 201; i++)
            {
                var job = new FindPathJob { Graph = graph, Start = GetPlace(ref random), Goal = GetPlace(ref random), Path = path, Length = length };
                var watch = Stopwatch.StartNew();
                job.Run();
                if (i == 0) continue; // may include compiling
                times.Add(watch.Elapsed.TotalMilliseconds);
                if (length.Value >= 0f) found++;
                longest = math.max(longest, length.Value);
            }
            return $"path search: {found} of {times.Count} found, up to {longest:F0} m, {Statistics(times)}";

            ZoneGraphLaneLocation GetPlace(ref Random generator)
            {
                int region;
                do region = generator.NextInt(graph.Regions.Length);
                while (!graph.Regions[region].Storage.IsCreated || graph.Regions[region].Storage.Value.Lanes.Length == 0);
                ref var storage = ref graph.Regions[region].Storage.Value;
                return ZoneGraphQuery.GetLocation(ref storage, generator.NextInt(storage.Lanes.Length), 0f);
            }
        }

        private static string Statistics(List<double> values)
        {
            if (values.Count == 0) return "nothing measured";
            var sorted = values.OrderBy(value => value).ToArray();
            return FormattableString.Invariant($"median {sorted[sorted.Length / 2]:F2}, p99 {sorted[(int)(sorted.Length * 0.99)]:F2}, worst {sorted[^1]:F2} ms ({sorted.Length} times)");
        }
    }
}
