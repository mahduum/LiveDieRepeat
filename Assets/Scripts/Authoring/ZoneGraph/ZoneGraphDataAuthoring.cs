using Authoring;
using Unity.Entities;
using UnityEngine;

namespace Runtime.ZoneGraphData
{
    /* Brings the build settings of the zone graph into the game. Optional: without it the defaults apply. The graph itself is not baked,
       ZoneGraphBuildSystem builds it from the loaded roads. */
    public class ZoneGraphDataAuthoring : MonoBehaviour
    {
        [SerializeField] private ZoneGraphSettings _settings;

        private class ZoneGraphDataBaker : Baker<ZoneGraphDataAuthoring>
        {
            public override void Bake(ZoneGraphDataAuthoring authoring)
            {
                DependsOn(authoring._settings);
                if (authoring._settings != null)
                {
                    foreach (var profile in authoring._settings.GetProfiles()) DependsOn(profile);
                }
                var settings = authoring._settings != null ? authoring._settings.ToComponent() : ZoneGraphBuildSettings.Default;
                settings.SourceId = PermanentId.Of(authoring);
                AddComponent(GetEntity(TransformUsageFlags.None), settings);
            }
        }
    }
}
