using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet.Services.Editor;
using UnityEditor.Compilation;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// PurrServices works in a game without PurrNet, on Essentials alone, and still answers PurrNet and PurrLobby the
    /// way their released versions expect when they are there.
    /// </summary>
    public class WithoutPurrNetTests
    {
        static readonly string[] NotReferenced = { "PurrNet.Runtime", "PurrNet.Editor", "ToolbarExtender.Editor" };

        /// <summary>
        /// Reads the declared references, not the built assembly's: PurrNet's code generation adds PurrNet.Runtime to every
        /// assembly of a game that has PurrNet.
        /// </summary>
        [TestCase("PurrServices.Runtime")]
        [TestCase("PurrServices.Editor")]
        public void DoesNotReferencePurrNet(string name)
        {
            var assembly = CompilationPipeline.GetAssemblies().Single(a => a.name == name);
            var found = assembly.assemblyReferences.Select(a => a.name).Intersect(NotReferenced).ToArray();
            Assert.That(found, Is.Empty, $"{name} needs PurrNet again");
        }

        /// <summary>
        /// PurrNet's PurrTransport inspector and PurrLobby's orchestrator inspector find this method by name and take only a
        /// Task of PurrNet's own result. Given anything else they say it failed after the project was made and linked.
        /// </summary>
        [Test]
        public void CreateAndLinkAnswersWithPurrNetsResultWhenPurrNetIsThere()
        {
            var method = typeof(PurrServicesSetupWindow).GetMethod("CreateAndLinkProject", new[] { typeof(string), typeof(bool) });
            Assert.That(method, Is.Not.Null);

            // Without a name it answers before it asks the website for anything.
            var task = (Task)method.Invoke(null, new object[] { " ", false });
            Assert.That(task.IsCompleted, Is.True);

            var purrNets = Type.GetType("PurrNet.Editor.Result`1, PurrNet.Editor");
            var expected = purrNets ?? Type.GetType("PurrNet.Essentials.Result`1, PurrNet.Essentials.Editor", true);
            var result = task.GetType().GetProperty("Result").GetValue(task);
            Assert.That(result.GetType(), Is.EqualTo(expected.MakeGenericType(typeof(bool))));

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
            Assert.That(result.GetType().GetProperty("Success", flags).GetValue(result), Is.False);
            Assert.That(result.GetType().GetProperty("Error", flags).GetValue(result), Is.EqualTo("A project name is required."));
        }
    }
}
