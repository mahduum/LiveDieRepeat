using System.IO;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build.Player;

namespace ZoneGraphTests
{
    public class PlayerBuildTests
    {
        /* Compiles all player scripts without building a player (about half a minute). */
        [Test, Category("Phase1Bug"), Category("Slow")]
        public void PlayerScripts_Compile()
        {
            var output = Path.Combine("Temp", "ZoneGraphPlayerCompile");
            if (Directory.Exists(output)) Directory.Delete(output, true); // no leftovers of an earlier run
            Directory.CreateDirectory(output);
            var result = PlayerBuildInterface.CompilePlayerScripts(
                new ScriptCompilationSettings { target = BuildTarget.StandaloneWindows64, group = BuildTargetGroup.Standalone }, output);
            CollectionAssert.IsNotEmpty(result.assemblies, "no player assemblies: the player scripts do not compile");
            foreach (var assembly in new[] { "Assembly-CSharp.dll", "DataUtilities.dll", "ZoneGraph.Runtime.dll", "ZoneGraph.Authoring.dll", "ZoneGraph.Dreamteck.dll" })
            {
                CollectionAssert.Contains(result.assemblies, assembly);
            }
            CollectionAssert.DoesNotContain(result.assemblies, "ZoneGraph.TestSupport.dll", "test code in the player");
        }
    }
}
