using System;
using System.Collections.Generic;
using Data;
using Runtime.ZoneGraphData;
using Unity.Mathematics;
using UnityEngine;

namespace Runtime
{
    /* Junction whose lanes are generated from its entries (port of the polygon zone shape). Each entry is a transform at the place where a road meets
       the junction, pointing into it; the road end snaps to it. */
    public class ZoneJunctionShape : ZoneShape
    {
        [Serializable]
        public struct Entry
        {
            [Tooltip("Where the road meets the junction. Forward points into the junction.")]
            public Transform _place;
            public ZoneLaneProfile _profile;
            [Tooltip("For a road that starts here instead of ending here.")]
            public bool _reverseProfile;
            public ZoneLaneRestrictions _restrictions;
            /* Assigned once and never given to another entry: part of the identity of the lanes. */
            [HideInInspector] public ushort _id;
        }

        [SerializeField] private Entry[] _entries = Array.Empty<Entry>();
        /* Only grows. */
        [SerializeField, HideInInspector] private int _nextId;

        public IReadOnlyList<Entry> Entries => _entries;

        public override ZoneShapeType ShapeType => ZoneShapeType.Junction;
        public override Component GetBakerDependency() => null;
        public override List<ZoneShapePath> GetPaths() => new List<ZoneShapePath>();
        public override IZoneLaneProfile GetZoneLaneProfile() => null;

        /* The inspector creates new entries as copies of the last one, id included. */
        private void OnValidate()
        {
            var used = new HashSet<ushort>();
            foreach (var entry in _entries) _nextId = math.max(_nextId, entry._id + 1);
            for (int i = 0; i < _entries.Length; i++)
            {
                if (used.Add(_entries[i]._id)) continue;
                _entries[i]._id = (ushort)_nextId++;
                used.Add(_entries[i]._id);
            }
        }

        private void OnDrawGizmos()
        {
            Gizmos.color = Color.cyan;
            foreach (var entry in _entries)
            {
                if (entry._place == null || entry._profile == null) continue;
                Vector3 side = entry._place.right * (entry._profile.GetLanesTotalWidth() * 0.5f);
                Gizmos.DrawLine(entry._place.position - side, entry._place.position + side);
                Gizmos.DrawRay(entry._place.position, entry._place.forward);
            }
        }
    }
}
