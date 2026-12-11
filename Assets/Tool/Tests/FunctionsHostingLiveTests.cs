using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet.Services.Editor;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// The Backend window's client against a real website and backend (`npm run demo` in PurrNet Backend, with its dev
    /// hosting): a new functions folder deployed, called back through the versions and logs, rolled back. Skipped unless
    /// PURR_LIVE_EDITOR_SESSION (an editor session signed in through the website), PURR_LIVE_WEBSITE, PURR_LIVE_PROJECT
    /// and PURR_LIVE_SCOPE (a scope with hosting on and nothing deployed) are set.
    /// </summary>
    public class FunctionsHostingLiveTests
    {
        static string Env(string name) => Environment.GetEnvironmentVariable(name);

        [Test]
        public async Task TheExampleFolderDeploysThroughTheWebsiteAndRollsBack()
        {
            var session = Env("PURR_LIVE_EDITOR_SESSION");
            var website = Env("PURR_LIVE_WEBSITE");
            var project = Env("PURR_LIVE_PROJECT");
            var scope = Env("PURR_LIVE_SCOPE");
            if (string.IsNullOrEmpty(session) || string.IsNullOrEmpty(website) || string.IsNullOrEmpty(project) || string.IsNullOrEmpty(scope))
                Assert.Ignore("Set PURR_LIVE_EDITOR_SESSION, PURR_LIVE_WEBSITE, PURR_LIVE_PROJECT and PURR_LIVE_SCOPE to run against a live website");

            var client = new EditorHostingClient(website, () => session);
            var me = await client.SessionAsync();
            Assert.IsTrue(me.ok, me.error);
            Assert.IsTrue(me.data.projects.Any(p => p.id == project && p.backend), "the project is the member's and on the backend");

            var before = await client.VersionsAsync(project, scope);
            Assert.IsTrue(before.ok, before.error);
            Assert.IsNotNull(before.data.hosting, "hosting is on for the scope");

            var folder = Path.Combine(Path.GetTempPath(), "purr-live-functions-" + Guid.NewGuid().ToString("N"));
            try
            {
                FunctionsFolders.CreateFolder(folder, "Live.Functions");
                var collected = FunctionsFolders.Collect(folder);
                Assert.IsEmpty(collected.problems);

                var first = await client.DeployAsync(project, scope, collected.files, before.data.live);
                Assert.IsTrue(first.ok, $"{first.code}: {first.error} {string.Join("; ", first.problems.Select(p => p.message))}");
                Assert.AreEqual(first.data.version, first.data.live);
                Assert.AreEqual("hello", first.data.versions.Single(v => v.version == first.data.version).functions.Single().name);

                // A build problem comes back with its file and line, and nothing changes.
                File.WriteAllText(Path.Combine(folder, "Broken.cs"), "public static class Broken\n{\n    public static int F() => missing;\n}\n");
                var broken = await client.DeployAsync(project, scope, FunctionsFolders.Collect(folder).files, first.data.live);
                Assert.AreEqual("build_failed", broken.code, broken.error);
                Assert.IsTrue(broken.problems.Any(p => p.file == "Broken.cs" && p.line == 3), string.Join("; ", broken.problems.Select(p => $"{p.file}({p.line}) {p.code}")));
                File.Delete(Path.Combine(folder, "Broken.cs"));

                // A second version, then back to the first.
                File.WriteAllText(Path.Combine(folder, "More.cs"), "using PurrNet.Functions;\npublic static class More\n{\n    [PurrFunction(\"more\")]\n    public static int M(FunctionContext ctx) => 1;\n}\n");
                var second = await client.DeployAsync(project, scope, FunctionsFolders.Collect(folder).files, first.data.live);
                Assert.IsTrue(second.ok, second.error);
                var stale = await client.DeployAsync(project, scope, FunctionsFolders.Collect(folder).files, first.data.live);
                Assert.AreEqual("deploy_replaced", stale.code);
                var back = await client.RollbackAsync(project, scope, first.data.version, second.data.version);
                Assert.IsTrue(back.ok, back.error);
                Assert.AreEqual(first.data.version, back.data.live);

                var logs = await client.LogsAsync(project, scope, 10);
                Assert.IsTrue(logs.ok, logs.error);
            }
            finally
            {
                Directory.Delete(folder, true);
            }
        }
    }
}
