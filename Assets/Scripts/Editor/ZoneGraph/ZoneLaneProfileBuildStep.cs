using System.Linq;
using Data;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace ZoneGraphEditor
{
    /* Stores the permanent ids of all lane profiles before a player is built. In the player assets have no GUID, and the id in the file may be
       missing (a new asset) or belong to another profile (a duplicated one). */
    public class ZoneLaneProfileBuildStep : IPreprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report) => StoreIds();

        public static void StoreIds()
        {
            foreach (string guid in AssetDatabase.FindAssets("t:" + nameof(ZoneLaneProfile)))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var profile = AssetDatabase.LoadAssetAtPath<ZoneLaneProfile>(path);
                // the loaded object always has the right id, so only the file can tell
                if (profile == null || System.IO.File.ReadAllLines(path).Any(line => line == $"  _id: {profile.Id}")) continue;
                EditorUtility.SetDirty(profile);
                AssetDatabase.SaveAssetIfDirty(profile);
            }
        }
    }
}
