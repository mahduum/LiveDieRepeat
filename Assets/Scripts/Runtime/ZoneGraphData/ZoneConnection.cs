using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    public enum ZoneConnectionType : byte
    {
        /* The end stays loose. */
        None,
        /* Goes on where another road ends, without a junction. */
        Continue,
        /* Uses an opening of a junction that no road uses. */
        Opening,
        /* New junction where one or more roads end. */
        RoadEnd,
        /* New junction somewhere along a road. */
        RoadMiddle,
        /* One more road at a junction. */
        Junction,
        /* No new road: the road beside which it was drawn gets one more lane along the drawn stretch. Only for the end of a drawing, and counts for all of it. */
        AddLane,
    }

    /* Why a road cannot be built like this. */
    public enum ZoneRoadProblem : byte
    {
        None,
        TooShort,
        /* The other road leaves no room for a junction here. */
        OtherTooShort,
        /* Two roads would lie on top of each other. */
        AngleTooSmall,
        /* No lane may turn that sharply. */
        TurnTooSharp,
        CrossingsTooClose,
        ThroughJunction,
        /* The junction would have no lanes to or from the new road. */
        LanesDoNotFit,
        /* What it was to be connected with has changed. */
        Gone,
        /* The road, with its full width, would lie on another one or on itself. */
        Overlap,
        /* Both ends would use the same opening, road end or junction. */
        SameConnection,
    }

    /* One way to connect the end of a new road. Refers to roads by id, never to who placed them. */
    public struct ZoneConnection
    {
        public ZoneConnectionType Type;
        /* The other road, or the junction for Junction and Opening. */
        public ulong Road;
        /* Continue, RoadEnd: which end. */
        public bool AtStart;
        /* Opening: id of the entry. */
        public ushort Entry;
        /* RoadMiddle: distance from the start of the road (m). */
        public float Along;
        /* Where the roads would meet. */
        public float3 Position;
        /* From the place that was asked for (m). */
        public float Distance;
        /* The lower the better. */
        public float Score;
        public ZoneRoadProblem Problem;

        /* The same option in another frame. The place along a road may have moved, but not to another pass of a road that comes by twice. */
        public readonly bool IsSameAs(in ZoneConnection other) => Type == other.Type && Road == other.Road && AtStart == other.AtStart && Entry == other.Entry
            && (Type != ZoneConnectionType.RoadMiddle || math.distance(Position, other.Position) < MaxStep);
        private const float MaxStep = 10f;
    }

    [Serializable]
    public struct ZoneConnectOptions
    {
        [Tooltip("How far from the end of a new road to look for connections (m).")]
        [Min(0f)] public float MaxDistance;
        [Tooltip("Largest bend with which a new road may continue another one (degrees).")]
        [Range(0f, 90f)] public float MaxBend;
        [Tooltip("Radius of the corners of new junctions (m). Made smaller where the roads are too short for it.")]
        [Min(0f)] public float CornerRadius;
        [Tooltip("Roads that pass each other with more height between them do not cross (m).")]
        [Min(0f)] public float ClearHeight;
        [Tooltip("Length over which an added lane begins and ends (m).")]
        [Min(2f)] public float LaneTaper;
        [Tooltip("Tags of new junctions.")]
        public ZoneGraphTagMask JunctionTags;

        public static ZoneConnectOptions Default => new ZoneConnectOptions { MaxDistance = 6f, MaxBend = 45f, CornerRadius = 3f, ClearHeight = 3f, LaneTaper = 10f };
    }

    /* A road as the player draws it: places it goes through, and what to do at its ends. */
    public struct ZoneRoadDrawing
    {
        public List<float3> Positions;
        public Unity.Entities.BlobAssetReference<LaneProfileBlobAsset> Profile;
        public ZoneGraphTagMask Tags;
        public ZoneConnection Start, End;
        /* Make a junction with every road it crosses, else pass over them. */
        public bool ConnectCrossings;
        /* For judging one end alone, while the rest of the road may still change. */
        public bool IgnoreOverlaps;
    }

    /* The options for one end and the one that is selected. Follows the best one until the player selects another; that one then stays, also when the end
       moves, and the list keeps its order. */
    public sealed class ZoneConnectionChoice
    {
        /* A selected option may be this much further away than others before it is lost, so that it does not flicker at the limit. */
        public const float KeepFactor = 1.2f;

        private readonly List<ZoneConnection> _options = new List<ZoneConnection>(), _next = new List<ZoneConnection>();
        private int _index = -1;

        public IReadOnlyList<ZoneConnection> Options => _options;
        public int Index => _index;
        public bool IsSelectedByPlayer { get; private set; }
        public ZoneConnection Current => _index >= 0 ? _options[_index] : default;

        public void Clear()
        {
            _options.Clear();
            _index = -1;
            IsSelectedByPlayer = false;
        }

        /* `found` with the best first, up to KeepFactor * maxDistance away. */
        public void Update(List<ZoneConnection> found, float maxDistance)
        {
            var selected = Current;
            _next.Clear();
            if (IsSelectedByPlayer)
            {
                foreach (var old in _options)
                {
                    int same = FindNearest(found, old);
                    if (same < 0 || (found[same].Distance > maxDistance && !old.IsSameAs(selected))) continue;
                    _next.Add(found[same]);
                    found.RemoveAt(same);
                }
            }
            foreach (var option in found)
            {
                if (option.Distance <= maxDistance) _next.Add(option);
            }
            _options.Clear();
            _options.AddRange(_next);

            _index = IsSelectedByPlayer ? FindNearest(_options, selected) : -1;
            if (_index >= 0) return;
            IsSelectedByPlayer = false;
            _index = _options.FindIndex(option => option.Problem == ZoneRoadProblem.None);
            if (_index < 0 && _options.Count > 0) _index = 0;
        }

        /* Selects the next option that is possible. */
        public void SelectNext()
        {
            for (int i = 1; i < _options.Count; i++)
            {
                int next = (_index + i) % _options.Count;
                if (_options[next].Problem != ZoneRoadProblem.None) continue;
                Select(next);
                return;
            }
        }

        public void Select(int index)
        {
            if (index < 0 || index >= _options.Count) return;
            _index = index;
            IsSelectedByPlayer = true;
        }

        private static int FindNearest(List<ZoneConnection> options, in ZoneConnection option)
        {
            int best = -1;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < options.Count; i++)
            {
                if (!options[i].IsSameAs(option)) continue;
                float distance = math.distance(options[i].Position, option.Position);
                if (distance >= bestDistance) continue;
                bestDistance = distance;
                best = i;
            }
            return best;
        }
    }
}
