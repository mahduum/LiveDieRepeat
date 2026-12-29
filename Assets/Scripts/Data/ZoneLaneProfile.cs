using System;
using Runtime.ZoneGraphData;
using Unity.Entities;
using UnityEngine;
using UnityEngine.Serialization;
using Object = UnityEngine.Object;

namespace Data
{
    /* Source of lane descriptions for a shape. Lanes are listed from the shape's right edge to its left edge
       (relative to the shape's own forward direction). */
    public interface IZoneLaneProfile
    {
        ZoneLaneDesc[] GetLaneDescriptions();
        float GetLanesTotalWidth();
        Object GetSourceInstance();
    }
    
    /* Reusable lane profile asset (port of FZoneLaneProfile). */
    [CreateAssetMenu(fileName = "LaneProfile", menuName = "ZoneGraph/LaneProfile", order = 0)]
    public class ZoneLaneProfile : ScriptableObject, IZoneLaneProfile
    {
        [SerializeField]
        public string _name;

        [SerializeField] public ZoneLaneDesc[] _lanes;

        /* Only grows, so the id of a deleted lane is never given to another one. */
        [SerializeField, HideInInspector] private int _nextLaneId;

        /* From the asset's GUID, kept for the player, where assets have none. */
        [SerializeField, HideInInspector] private ulong _id;

        /* Permanent, also when the lanes are edited. 0 for a profile that is not saved as an asset. */
        public ulong Id
        {
            get
            {
                UpdateId();
                return _id;
            }
        }

        [System.Diagnostics.Conditional("UNITY_EDITOR")]
        private void UpdateId()
        {
#if UNITY_EDITOR
            // always from the GUID: a duplicated asset brings the stored id of the original
            _id = UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier(this, out string guid, out long file)
                ? Convert.ToUInt64(guid.Substring(0, 16), 16) ^ Convert.ToUInt64(guid.Substring(16), 16) ^ (ulong)file
                : 0;
#endif
        }

        /* For roads made in the game. The caller owns the blob. */
        public BlobAssetReference<LaneProfileBlobAsset> CreateBlob() => LaneProfileBlobAsset.Create(_lanes, Id);

        public event Action OnLaneProfileUpdated;

        public ZoneLaneDesc[] GetLaneDescriptions() => _lanes;
        
        public float GetLanesTotalWidth()//todo should I save it as asset?
        {
            float totalWidth = 0.0f;
            foreach (var zoneLaneDesc in _lanes)
            {
                totalWidth += zoneLaneDesc._width;
            }

            return totalWidth;
        }

        public Object GetSourceInstance()
        {
            return this;
        }

        private void OnValidate()
        {
            ulong id = _id;
            int nextLaneId = _nextLaneId;
            AssignLaneIds();
            UpdateId();
#if UNITY_EDITOR
            // the player reads what is stored in the file
            if (_id != id || _nextLaneId != nextLaneId) UnityEditor.EditorUtility.SetDirty(this);
#endif
            OnLaneProfileUpdated?.Invoke();
        }

        /* New lanes, which the inspector creates as copies of another one, get the next free id. */
        private void AssignLaneIds()
        {
            if (_lanes == null) return;
            var used = new System.Collections.Generic.HashSet<ushort>();
            foreach (var lane in _lanes) _nextLaneId = Mathf.Max(_nextLaneId, lane._id + 1);
            for (int i = 0; i < _lanes.Length; i++)
            {
                if (used.Add(_lanes[i]._id)) continue;
                _lanes[i]._id = (ushort)_nextLaneId++;
                used.Add(_lanes[i]._id);
            }
        }
    }

    public enum ZoneLaneDirection
    {
        None, //no movement, spacer or median
        Forward,
        Backward
    }
    
    /* One lane (or spacer when _direction is None) of a profile: width, travel direction relative to the shape, tags.
       note: implementing IComponentData is not needed (it is only stored in blobs/arrays), harmless though. */
    [System.Serializable]
    public struct ZoneLaneDesc : IComponentData
    {
        public float _width;
        public ZoneLaneDirection _direction;
        //todo bitmap tag mask
        //it is created in editor but the tags are taken from settings,
        //there is option edit tags, all, none, and available tags to choose from, use unity layer mask for that - todo how to do it?
        //the tag gets its bit from a number, that is why all the tags are defined in tags settings file because it is index of that tag info
        //tags are initialized to max int number

        public ZoneGraphTagMask _tags;

        /* Permanent id of the lane in its profile, so that lanes keep their identity when others are added or reordered. Assigned
           by ZoneLaneProfile. When the ids of a profile are not unique, the position in the profile counts instead; that is always so for
           Dreamteck roads, whose lanes have no ids yet. */
        [HideInInspector] public ushort _id;

        public static bool operator ==(ZoneLaneDesc laneDescLeft, ZoneLaneDesc laneDescRight)
        {
            return laneDescLeft._direction == laneDescRight._direction &&
                   Mathf.Approximately(laneDescLeft._width, laneDescRight._width) &&
                   laneDescLeft._tags == laneDescRight._tags;
        }

        public static bool operator !=(ZoneLaneDesc laneDescLeft, ZoneLaneDesc laneDescRight)
        {
            return !(laneDescLeft == laneDescRight);
        }

        public override bool Equals(object obj) => obj is ZoneLaneDesc other && this == other;
        public override int GetHashCode() => System.HashCode.Combine((int)_direction, _tags.Mask);
        // width is compared approximately, so it is left out of the hash on purpose
    }
}