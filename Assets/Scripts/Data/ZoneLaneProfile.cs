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
            OnLaneProfileUpdated?.Invoke();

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