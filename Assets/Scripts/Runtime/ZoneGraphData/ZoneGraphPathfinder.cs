using System;
using Unity.Collections;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* One lane of a path. */
    public struct ZonePathLane
    {
        public ZoneGraphLaneHandle Lane;
        /* How it is reached from the lane before: Outgoing at the end of that lane, or Adjacent. None for the first one. */
        public ZoneLaneLinkType Link;
        /* Where the path enters the lane. Not 0 only for the first lane and lanes reached from there by changing lanes at once. */
        public float EntryDistance;
    }

    /* Finds the shortest way along the lanes (A*, Unreal: ZoneGraphAStar). Besides following links, a path may change to a neighbouring lane of the same
       direction, and turn round at a dead end like agents do.
       The way to a place behind the start on the same lane leads round the block. The result does not depend on how the graph is divided into regions. */
    public static class ZoneGraphPathfinder
    {
        public struct Options
        {
            public ZoneGraphTagFilter LaneFilter;
            /* Closed lanes are avoided, stopped ones are not: agents only wait there. Optional. */
            public ZoneLaneStates.ReadOnly States;
            /* What changing lanes costs, in metres of driving. */
            public float LaneChangeCost;
        }

        /* Lanes from the start to the goal, and the length of the way including lane changes. False if there is none. The start lane may be one that
           agents may not enter: they are already there. */
        public static bool FindPath(in ZoneGraph graph, in ZoneGraphLaneLocation start, in ZoneGraphLaneLocation goal, in Options options, NativeList<ZonePathLane> outPath, out float outLength)
        {
            outPath.Clear();
            outLength = 0f;
            if (!graph.Contains(start.LaneHandle) || !graph.Contains(goal.LaneHandle)) return false;
            var search = new Search
            {
                Graph = graph, Options = options, Goal = goal.LaneHandle, GoalDistance = goal.DistanceAlongLane, GoalPosition = goal.Position,
                Nodes = new NativeList<Node>(256, Allocator.Temp), Known = new NativeHashMap<NodeId, int>(256, Allocator.Temp),
                Open = new NativeList<OpenNode>(256, Allocator.Temp), Links = new NativeList<ZoneGraphLinkedLane>(8, Allocator.Temp),
            };
            search.Reach(new NodeId { Lane = start.LaneHandle, IsFirst = true }, start.DistanceAlongLane, 0f, -1, ZoneLaneLinkType.None);
            int last = search.Run(out outLength);
            if (last < 0) return false;
            for (int i = last; i >= 0; i = search.Nodes[i].Previous)
            {
                outPath.Add(new ZonePathLane { Lane = search.Nodes[i].Id.Lane, Link = search.Nodes[i].Link, EntryDistance = search.Nodes[i].Entry });
            }
            for (int i = 0, k = outPath.Length - 1; i < k; i++, k--) (outPath[i], outPath[k]) = (outPath[k], outPath[i]);
            return true;
        }

        /* A lane can be in the search twice: entered part-way at the beginning, and later from its start. */
        private struct NodeId : IEquatable<NodeId>
        {
            public ZoneGraphLaneHandle Lane;
            public bool IsFirst, IsGoal;

            public readonly bool Equals(NodeId other) =>
                Lane.Index == other.Lane.Index && Lane.DataHandle.Index == other.Lane.DataHandle.Index && IsFirst == other.IsFirst && IsGoal == other.IsGoal;

            public override readonly int GetHashCode() => (int)math.hash(new int3(Lane.Index, (int)Lane.DataHandle.Index, (IsFirst ? 1 : 0) | (IsGoal ? 2 : 0)));
        }

        private struct Node
        {
            public NodeId Id;
            public float Entry, Cost;
            public int Previous;
            public ZoneLaneLinkType Link;
            public bool IsDone;
        }

        private struct OpenNode
        {
            public float Estimate;
            public int Node;
            /* Order of nodes with equal estimates. */
            public LaneKey Key;
            public bool IsFirst;

            public readonly bool ComesBefore(in OpenNode other)
            {
                if (Estimate != other.Estimate) return Estimate < other.Estimate;
                int order = Key.CompareTo(other.Key);
                return order != 0 ? order < 0 : IsFirst && !other.IsFirst;
            }
        }

        private struct Search
        {
            public ZoneGraph Graph;
            public Options Options;
            public ZoneGraphLaneHandle Goal;
            public float GoalDistance;
            public float3 GoalPosition;
            public NativeList<Node> Nodes;
            public NativeHashMap<NodeId, int> Known;
            /* Binary heap. A node that got cheaper is in it several times, only the first one counts. */
            public NativeList<OpenNode> Open;
            public NativeList<ZoneGraphLinkedLane> Links;

            /* The last lane, or -1. */
            public int Run(out float length)
            {
                while (Open.Length > 0)
                {
                    int current = Pop();
                    var node = Nodes[current];
                    if (node.IsDone) continue;
                    if (node.Id.IsGoal)
                    {
                        length = node.Cost;
                        return node.Previous;
                    }
                    node.IsDone = true;
                    Nodes[current] = node;
                    Expand(current, node);
                }
                length = 0f;
                return -1;
            }

            /* Every step costs at least the straight distance between its two places, so the estimate never exceeds the real way. */
            private void Expand(int current, in Node node)
            {
                var lane = node.Id.Lane;
                ref var storage = ref Graph.GetStorage(lane);
                var data = storage.Lanes[lane.Index];
                float laneLength = storage.LanePointProgressions[data.PointsEnd - 1];
                if (lane == Goal && GoalDistance >= node.Entry)
                {
                    Reach(new NodeId { Lane = lane, IsGoal = true }, GoalDistance, node.Cost + GoalDistance - node.Entry, current, ZoneLaneLinkType.None);
                }

                float3 end = storage.LanePoints[data.PointsEnd - 1];
                float atEnd = node.Cost + laneLength - node.Entry;
                ZoneGraphQuery.GetLinkedLanes(Graph, lane, ZoneLaneLinkType.Outgoing, ZoneLaneLinkFlags.None, ZoneLaneLinkFlags.None, Links);
                bool isDeadEnd = true;
                foreach (var link in Links)
                {
                    if (!Options.States.MayEnter(Graph, link.DestinationLaneHandle, Options.LaneFilter)) continue;
                    isDeadEnd = false;
                    ReachStart(link, atEnd, end, current);
                }

                ZoneGraphQuery.GetLinkedLanes(Graph, lane, ZoneLaneLinkType.Adjacent, ZoneLaneLinkFlags.Left | ZoneLaneLinkFlags.Right, ZoneLaneLinkFlags.None, Links);
                foreach (var link in Links)
                {
                    bool isOpposite = link.HasFlags(ZoneLaneLinkFlags.OppositeDirection);
                    if ((isOpposite && !isDeadEnd) || !Options.States.MayEnter(Graph, link.DestinationLaneHandle, Options.LaneFilter)) continue;
                    if (isOpposite)
                    {
                        ReachStart(link, atEnd, end, current); // it starts beside our end
                        continue;
                    }
                    int other = link.DestinationLaneHandle.Index;
                    if (!ZoneShapeUtilities.AreLaneTagsCompatible(storage.LaneOwnTags[lane.Index], storage.LaneOwnTags[other], storage.LaneConnectionMask)) continue;
                    ZoneGraphQuery.GetLaneLength(ref storage, (uint)other, out float otherLength);
                    float entry = node.Entry > 0f && laneLength > 0f ? node.Entry / laneLength * otherLength : 0f;
                    float distance = math.distance(ZoneGraphQuery.GetLocation(ref storage, lane.Index, node.Entry).Position, ZoneGraphQuery.GetLocation(ref storage, other, entry).Position);
                    Reach(new NodeId { Lane = link.DestinationLaneHandle, IsFirst = node.Id.IsFirst }, entry, node.Cost + math.max(Options.LaneChangeCost, distance), current, link.Type);
                }
            }

            private void ReachStart(in ZoneGraphLinkedLane link, float cost, float3 from, int previous)
            {
                ref var storage = ref Graph.GetStorage(link.DestinationLaneHandle);
                float3 start = storage.LanePoints[storage.Lanes[link.DestinationLaneHandle.Index].PointsBegin];
                Reach(new NodeId { Lane = link.DestinationLaneHandle }, 0f, cost + math.distance(from, start), previous, link.Type);
            }

            public void Reach(in NodeId id, float entry, float cost, int previous, ZoneLaneLinkType link)
            {
                if (Known.TryGetValue(id, out int index))
                {
                    // Lanes at the beginning may be entered at slightly different places. That is as good as the same place.
                    if (Nodes[index].IsDone || Nodes[index].Cost <= cost) return;
                    Nodes.ElementAt(index).Entry = entry;
                    Nodes.ElementAt(index).Cost = cost;
                    Nodes.ElementAt(index).Previous = previous;
                    Nodes.ElementAt(index).Link = link;
                }
                else
                {
                    index = Nodes.Length;
                    Known.Add(id, index);
                    Nodes.Add(new Node { Id = id, Entry = entry, Cost = cost, Previous = previous, Link = link });
                }
                ref var storage = ref Graph.GetStorage(id.Lane);
                float3 position = entry > 0f ? ZoneGraphQuery.GetLocation(ref storage, id.Lane.Index, entry).Position : storage.LanePoints[storage.Lanes[id.Lane.Index].PointsBegin];
                Push(new OpenNode
                {
                    Estimate = cost + (id.IsGoal ? 0f : math.distance(position, GoalPosition)), Node = index, Key = storage.LaneKeys[id.Lane.Index], IsFirst = id.IsFirst,
                });
            }

            private void Push(in OpenNode node)
            {
                Open.Add(node);
                int i = Open.Length - 1;
                while (i > 0)
                {
                    int parent = (i - 1) >> 1;
                    if (!node.ComesBefore(Open[parent])) break;
                    Open[i] = Open[parent];
                    i = parent;
                }
                Open[i] = node;
            }

            private int Pop()
            {
                int result = Open[0].Node;
                var last = Open[Open.Length - 1];
                Open.RemoveAt(Open.Length - 1);
                int count = Open.Length;
                if (count == 0) return result;
                int i = 0;
                while (true)
                {
                    int child = 2 * i + 1;
                    if (child >= count) break;
                    if (child + 1 < count && Open[child + 1].ComesBefore(Open[child])) child++;
                    if (!Open[child].ComesBefore(last)) break;
                    Open[i] = Open[child];
                    i = child;
                }
                Open[i] = last;
                return result;
            }
        }
    }
}
