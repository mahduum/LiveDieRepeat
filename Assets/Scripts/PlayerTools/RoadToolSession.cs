using System;
using System.Collections.Generic;
using Data;
using Runtime.ZoneGraphData;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace PlayerTools
{
    public enum RoadToolMode
    {
        Build,
        Remove
    }

    /* What the player is doing with the road tool, without input and interface: those only call the functions here and show what the properties say.
       Order in a frame: set the cursor, Refresh, then act (Click and so on), which uses what Refresh found and so what the player saw. */
    public sealed class RoadToolSession : IDisposable
    {
        /* Dragging less than this removes the whole road (m). */
        private const float MinDrag = 2f;

        private readonly World _world;
        private readonly ZoneRoadPlanner _planner;
        private readonly List<ZoneConnection> _found = new List<ZoneConnection>();
        /* Places clicked so far, the first one is the start. */
        private readonly List<float3> _places = new List<float3>();
        private readonly List<float3> _collected = new List<float3>();
        private BlobAssetReference<LaneProfileBlobAsset> _profile;
        private BlobAssetReference<ZoneGraphStorage> _preview;
        /* `_lanePlan`: of the option to add a lane, null if there is none. It is judged by the plan that would also be built. */
        private ZoneRoadPlanner.Plan _plan, _lanePlan;
        private ulong _road;
        private float _along, _dragStart;
        /* How far the cursor went along the road since the button was pressed, negative = against its direction. In a ring the places alone do not tell the way. */
        private float _dragged;
        private bool _isDragging;

        public readonly ZoneConnectionChoice Start = new ZoneConnectionChoice(), End = new ZoneConnectionChoice();
        public float3 Cursor;
        public bool ConnectCrossings = true;
        public ZoneGraphTagMask Tags;

        public RoadToolMode Mode { get; private set; }
        public bool HasStart => _places.Count > 0;
        /* Null while there is nothing to build yet. */
        public ZoneRoadPlanner.Plan Plan => _plan;
        /* The drawing widens a road instead of making one. */
        public bool AddsLane => HasStart && End.Current.Type == ZoneConnectionType.AddLane;
        public bool CanBuild => _plan != null && _plan.IsPossible;
        /* What would be built or removed. Valid until the next Refresh; PreviewIds are the roads in it that are new or changed, null = all. */
        public BlobAssetReference<ZoneGraphStorage> Preview => _preview;
        public HashSet<ulong> PreviewIds => Mode == RoadToolMode.Build ? _plan?.PreviewIds : null;
        /* The part of the preview to show in another colour, null = all. */
        public HashSet<ulong> HighlightIds => Mode == RoadToolMode.Build ? _plan?.HighlightIds : null;
        public bool HasRoadToRemove => _road != 0;
        public bool RemovesWholeRoad { get; private set; }

        public RoadToolSession(World world, in ZoneConnectOptions options)
        {
            _world = world;
            _planner = new ZoneRoadPlanner(world) { Options = options };
        }

        public void Dispose()
        {
            if (_preview.IsCreated) _preview.Dispose();
            if (_profile.IsCreated) _profile.Dispose();
            _planner.Dispose();
        }

        public void SetProfile(BlobAssetReference<LaneProfileBlobAsset> ownedByCaller)
        {
            if (_profile.IsCreated) _profile.Dispose();
            _profile = LaneProfileBlobAsset.Create(ownedByCaller.Value.LaneDescriptions.ToArray(), ownedByCaller.Value.Id);
        }

        public void SetMode(RoadToolMode mode)
        {
            Cancel();
            Mode = mode;
        }

        /* Forgets the road that is being drawn, or the part that is being marked. */
        public void Cancel()
        {
            _places.Clear();
            Start.Clear();
            End.Clear();
            _plan = null;
            _isDragging = false;
            _road = 0;
            if (_preview.IsCreated) _preview.Dispose();
            _preview = default;
        }

        /* To be called every frame: the roads may change at any time, also without the player. */
        public void Refresh()
        {
            if (_preview.IsCreated) _preview.Dispose();
            _preview = default;
            _plan = null;
            _collected.Clear();
            _collected.AddRange(_places);
            _collected.Add(Cursor);
            _planner.CollectNearbyRoads(_collected);
            if (Mode == RoadToolMode.Remove) RefreshRemoval();
            else if (_profile.IsCreated) RefreshDrawing();
        }

        #region Build

        private void RefreshDrawing()
        {
            float maxDistance = _planner.Options.MaxDistance;
            if (!HasStart)
            {
                // no direction yet, so nothing can be ruled out
                _planner.FindConnections(Cursor, true, _profile, _found);
                _found.Add(MakeLooseEnd(Cursor));
                Start.Update(_found, maxDistance);
                return;
            }
            // each end is judged alone, with the other one loose: what is wrong there must not rule out options here
            FindOptions(_places[0], true, Start);
            FindOptions(Cursor, false, End);
            _plan = End.Current.Type == ZoneConnectionType.AddLane ? _lanePlan : _planner.MakePlan(GetDrawing(Start.Current, End.Current, ConnectCrossings));
            if (_plan.IsPossible) _preview = _planner.BuildPreview(_plan);
        }

        private void FindOptions(float3 place, bool atStart, ZoneConnectionChoice choice)
        {
            _planner.FindConnections(place, atStart, _profile, _found);
            var unconnected = GetDrawing(MakeLooseEnd(_places[0]), MakeLooseEnd(Cursor), false);
            if (!atStart) _lanePlan = null;
            if (!atStart && _planner.TryFindLaneOption(unconnected, out var lane)) _found.Insert(0, lane);
            for (int i = 0; i < _found.Count; i++)
            {
                var option = _found[i];
                var drawing = GetDrawing(atStart ? option : MakeLooseEnd(_places[0]), atStart ? MakeLooseEnd(Cursor) : option, false);
                drawing.IgnoreOverlaps = true;
                var plan = _planner.MakePlan(drawing);
                if (option.Type == ZoneConnectionType.AddLane) _lanePlan = plan;
                option.Problem = plan.Problem;
                _found[i] = option;
            }
            var loose = MakeLooseEnd(place);
            if (_planner.LiesEndOnRoad(unconnected, atStart)) loose.Problem = ZoneRoadProblem.Overlap;
            _found.Add(loose);
            choice.Update(_found, _planner.Options.MaxDistance);
        }

        private static ZoneConnection MakeLooseEnd(float3 place) => new ZoneConnection { Position = place, Score = float.MaxValue };

        private ZoneRoadDrawing GetDrawing(in ZoneConnection start, in ZoneConnection end, bool connectCrossings) => new ZoneRoadDrawing
        {
            Positions = _collected, Profile = _profile, Tags = Tags, Start = start, End = end, ConnectCrossings = connectCrossings,
        };

        /* The first click sets the start, the next one builds the road. False: that is not possible, see Plan.Problem. */
        public bool PlaceStartOrBuild()
        {
            if (Mode != RoadToolMode.Build || !_profile.IsCreated) return false;
            if (!HasStart)
            {
                _places.Add(Cursor);
                return true;
            }
            if (!CanBuild) return false;
            _planner.ApplyPlan(_plan);
            Cancel();
            return true;
        }

        /* The road goes through the cursor and on from there. */
        public bool AddBend()
        {
            if (Mode != RoadToolMode.Build || !HasStart || math.distance(_places[_places.Count - 1], Cursor) < 1f) return false;
            _places.Add(Cursor);
            return true;
        }

        /* The next option for the end that follows the cursor. */
        public void SelectNext() => (HasStart ? End : Start).SelectNext();

        #endregion

        #region Remove

        private void RefreshRemoval()
        {
            if (_isDragging)
            {
                float before = _along;
                if (!_planner.TryGetDistanceAlongRoad(_road, Cursor, out _along))
                {
                    Cancel(); // somebody else removed the road
                    return;
                }
                float moved = _along - before;
                if (IsRing(out float around)) moved -= around * math.round(moved / around); // the short way
                _dragged += moved;
            }
            else if (!_planner.FindNearestRoad(Cursor, _planner.Options.MaxDistance, out _road, out _along)) return;
            RemovesWholeRoad = !_isDragging || math.abs(_dragged) < MinDrag || IsRing(out float length) && math.abs(_dragged) >= length;
            var (from, to) = RemovesWholeRoad ? (0f, GetPath(_planner.GetEntity(_road)).Length) : RemovedPart;
            _preview = _planner.BuildRemovalPreview(_road, from, to);
        }

        /* In the direction of the road; in a ring it may lead past the start. */
        private (float from, float to) RemovedPart => _dragged >= 0f ? (_dragStart, _along) : (_along, _dragStart);

        private bool IsRing(out float length)
        {
            length = 0f;
            var road = _planner.GetEntity(_road);
            if (road == Entity.Null || !_world.EntityManager.GetComponentData<ZoneRoad>(road).IsClosed) return false;
            length = GetPath(road).Length;
            return true;
        }

        private ZoneRoadPath GetPath(Entity road) =>
            new ZoneRoadPath(_world.EntityManager.GetBuffer<ZoneRoadPoint>(road, true).AsNativeArray(), _world.EntityManager.GetComponentData<ZoneRoad>(road).IsClosed);

        public void BeginRemoval()
        {
            if (Mode != RoadToolMode.Remove || _road == 0) return;
            _isDragging = true;
            _dragStart = _along;
            _dragged = 0f;
        }

        /* Removes the part of the road between where the button was pressed and the cursor, or all of it after a click. */
        public bool EndRemoval()
        {
            if (Mode != RoadToolMode.Remove || !_isDragging || _road == 0) return false;
            var road = _planner.GetEntity(_road);
            if (road == Entity.Null) return false;
            if (RemovesWholeRoad) ZoneGraphRoads.RemoveRoad(_world.EntityManager, road);
            else
            {
                var (from, to) = RemovedPart;
                ZoneGraphRoads.RemoveRoadPart(_world.EntityManager, road, from, to);
            }
            Cancel();
            return true;
        }

        #endregion
    }
}
