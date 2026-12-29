using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEditor.Compilation;

namespace PurrServices.CI.Tests
{
    public class PlayerScriptCompileTests
    {
        static readonly BuildTarget[] Targets =
            { BuildTarget.StandaloneLinux64, BuildTarget.StandaloneWindows64, BuildTarget.WebGL };

        [Test]
        public void SomePlayerTargetIsInstalled()
        {
            Assert.That(Targets.Any(t => BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(t), t)),
                "no player build support installed for " + string.Join(", ", Targets));
        }

        [TestCase(BuildTarget.StandaloneLinux64)]
        [TestCase(BuildTarget.StandaloneWindows64)]
        [TestCase(BuildTarget.WebGL)]
        public void PlayerScriptsCompile(BuildTarget target)
        {
            var group = BuildPipeline.GetBuildTargetGroup(target);
            if (!BuildPipeline.IsBuildTargetSupported(group, target))
                Assert.Ignore(target + " build support is not installed in this editor.");

            string output = "Temp/CIPlayerCompile/" + target;
            Directory.CreateDirectory(output);
            var settings = new ScriptCompilationSettings { target = target, group = group };
            var result = PlayerBuildInterface.CompilePlayerScripts(settings, output);

            Assert.That(result.assemblies, Is.Not.Null.And.Not.Empty, "player scripts failed to compile");
            Assert.That(result.assemblies.Any(a => a.StartsWith("PurrServices.Runtime")), "PurrServices.Runtime missing");
            // Capture records PurrNet's traffic: it is there with PurrNet and left out without it.
            Assert.That(result.assemblies.Any(a => a.StartsWith("PurrServices.Capture")), Is.EqualTo(HasPurrNet),
                HasPurrNet ? "PurrServices.Capture missing" : "PurrServices.Capture is built without PurrNet");
        }

        static bool HasPurrNet => CompilationPipeline.GetAssemblies().Any(a => a.name == "PurrNet.Runtime");
    }
}
