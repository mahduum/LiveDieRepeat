using System.IO;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEditor.Compilation;

namespace ZoneGraphTests
{
    public class PlayerBuildTests
    {
        /* The player only knows what is in the file. A duplicated asset has the id of the original there. */
        [Test]
        public void LaneProfiles_HaveTheirOwnIdInTheFile()
        {
            const string first = "Assets/ZoneGraphTestProfileA.asset", second = "Assets/ZoneGraphTestProfileB.asset";
            try
            {
                var profile = UnityEngine.ScriptableObject.CreateInstance<Data.ZoneLaneProfile>();
                profile._lanes = new Data.ZoneLaneDesc[1];
                AssetDatabase.CreateAsset(profile, first);
                ZoneGraphEditor.ZoneLaneProfileBuildStep.StoreIds();
                AssetDatabase.CopyAsset(first, second);
                ZoneGraphEditor.ZoneLaneProfileBuildStep.StoreIds();
                var ids = new[] { first, second }.Select(path => File.ReadAllLines(path).Single(line => line.StartsWith("  _id: "))).ToArray();
                Assert.AreNotEqual("  _id: 0", ids[0]);
                Assert.AreNotEqual(ids[0], ids[1]);
            }
            finally
            {
                AssetDatabase.DeleteAsset(first);
                AssetDatabase.DeleteAsset(second);
            }
        }

        /* Compiles all player scripts without building a player (about half a minute). */
        [Test, Category("Slow")]
        public void PlayerScripts_Compile()
        {
            var output = Path.Combine("Temp", "ZoneGraphPlayerCompile");
            if (Directory.Exists(output)) Directory.Delete(output, true); // no leftovers of an earlier run
            Directory.CreateDirectory(output);
            var result = PlayerBuildInterface.CompilePlayerScripts(
                new ScriptCompilationSettings { target = BuildTarget.StandaloneWindows64, group = BuildTargetGroup.Standalone }, output);
            // Unity 7 beta 2 compiles with MSBuild and leaves the public assembly list empty, also when all is well. The
            // internal flag tells success from failure (checked with an error in player-only code).
            var success = typeof(ScriptCompilationResult).GetField("success", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(success, "this Unity version reports the result differently: update the test");
            Assert.IsTrue((bool)success.GetValue(result), "the player scripts do not compile, see the console");

            var assemblies = CompilationPipeline.GetAssemblies(AssembliesType.PlayerWithoutTestAssemblies).Select(assembly => assembly.name).ToArray();
            foreach (var assembly in new[] { "Assembly-CSharp", "DataUtilities", "ZoneGraph.Runtime", "ZoneGraph.Authoring", "ZoneGraph.Dreamteck" })
            {
                CollectionAssert.Contains(assemblies, assembly);
            }
            CollectionAssert.DoesNotContain(assemblies, "ZoneGraph.TestSupport", "test code in the player");
        }
    }
}
