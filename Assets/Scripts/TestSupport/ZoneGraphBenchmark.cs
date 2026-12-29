using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Data;
using Runtime.ZoneGraphData;
using Runtime.ZoneGraphNavigationSystems;
using Unity.Collections;
using Unity.Core;
using Unity.Entities;
using Unity.Jobs.LowLevel.Unsafe;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using Random = Unity.Mathematics.Random;

namespace ZoneGraphTestSupport
{
    /* What player-built roads cost while thousands of agents drive: a grid of streets with generated junctions, edited through ZoneGraphRoads as a
       building tool would do it. Numbers only mean something in a player. Build one with the define ZONEGRAPH_BENCHMARK and start it with
       "-zonegraphBenchmark <result file> [size of the grid] [agents] [region size]". */
    public static class ZoneGraphBenchmark
    {
        private const float Block = 60f, Setback = 10f;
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
                result = Run(int.Parse(Argument(2, "60")), int.Parse(Argument(3, "10000")), float.Parse(Argument(4, "128"), culture));
            }
            catch (Exception exception)
            {
                result = exception.ToString();
            }
            File.WriteAllText(Argument(1, "zonegraph.txt"), result);
            Application.Quit();
        }
#endif

        public static string Run(int size, int agentCount, float regionSize)
        {
            var text = new StringBuilder();
            float regionSizeBefore = AgentWorld.RegionSize;
            AgentWorld.RegionSize = regionSize;
            using var game = new AgentWorld();
            AgentWorld.RegionSize = regionSizeBefore;
            var entities = game.Entities;
            var random = new Random(3);

            var watch = Stopwatch.StartNew();
            var roads = AddCity(game, size);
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

            var first = game.AddAgent(float3.zero);
            using (var copies = entities.Instantiate(first, agentCount - 1, Allocator.Temp))
            {
                for (int i = 0; i < copies.Length; i++)
                {
                    entities.SetComponentData(copies[i], LocalTransform.FromPosition(places[random.NextInt(places.Count)]));
                    entities.SetComponentData(copies[i], new Runtime.ZoneGraphNavigationData.ZoneGraphAgentRandom { Value = Random.CreateFromIndex((uint)i) });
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

        private static List<Entity> AddCity(AgentWorld game, int size)
        {
            var entities = game.Entities;
            var street = game.Profiles.GetProfile(new[]
            {
                ZoneGraphTestBuilder.Lane(3.5f, ZoneLaneDirection.Forward, ZoneGraphCityGenerator.Car),
                ZoneGraphTestBuilder.Lane(3.5f, ZoneLaneDirection.Backward, ZoneGraphCityGenerator.Car),
            });
            var roads = new List<Entity>();
            var ends = new Dictionary<int2, List<ZoneRoadEnd>>();
            void AddEnd(int2 junction, ZoneRoadEnd end)
            {
                if (!ends.TryGetValue(junction, out var list)) ends.Add(junction, list = new List<ZoneRoadEnd>());
                list.Add(end);
            }
            for (int x = 0; x < size; x++)
            {
                for (int z = 0; z < size; z++)
                {
                    foreach (var step in new[] { new int2(1, 0), new int2(0, 1) })
                    {
                        var to = new int2(x, z) + step;
                        if (math.any(to >= size)) continue;
                        float3 start = new float3(x, 0, z) * Block, direction = new float3(step.x, 0, step.y);
                        using var points = new NativeArray<ZoneRoadPoint>(
                            ZoneGraphTestBuilder.Polyline(start + direction * Setback, start + direction * (Block - Setback)), Allocator.Temp);
                        var road = ZoneGraphRoads.Create(entities, street, points);
                        roads.Add(road);
                        AddEnd(new int2(x, z), new ZoneRoadEnd { Road = road, AtStart = true });
                        AddEnd(to, new ZoneRoadEnd { Road = road });
                    }
                }
            }
            foreach (var list in ends.Values)
            {
                using var array = new NativeArray<ZoneRoadEnd>(list.ToArray(), Allocator.Temp);
                ZoneGraphRoads.CreateJunction(entities, array);
            }
            return roads;
        }

        private static string Statistics(List<double> values)
        {
            if (values.Count == 0) return "nothing measured";
            var sorted = values.OrderBy(value => value).ToArray();
            return FormattableString.Invariant($"median {sorted[sorted.Length / 2]:F2}, p99 {sorted[(int)(sorted.Length * 0.99)]:F2}, worst {sorted[^1]:F2} ms ({sorted.Length} times)");
        }
    }
}
