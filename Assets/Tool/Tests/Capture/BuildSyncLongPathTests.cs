using System;
using System.IO;
using System.Text;
using NUnit.Framework;
using PurrNet.Services.Editor.Capture;

public class BuildSyncLongPathTests
{
    const string Build = "0123456789abcdef0123456789abcdef";
    const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    string _top;
    string _project;

    [SetUp]
    public void SetUp()
    {
        _top = Path.Combine(Path.GetTempPath(), "purr-" + Guid.NewGuid().ToString("N"));
        _project = _top;
    }

    [TearDown]
    public void TearDown()
    {
        BuildSceneCache.root = BuildSceneCache.DefaultFolder;
        string folder = LongPath.Extended(_top);
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
    }

    string Root(int projectLength)
    {
        if (projectLength > 0)
        {
            Assume.That(_project.Length, Is.LessThan(projectLength - 1), "The temp folder's path is too long for this case.");
            while (_project.Length < projectLength)
            {
                int left = projectLength - _project.Length - 1;
                _project = Path.Combine(_project, new string('p', left == 41 ? 39 : Math.Min(40, left)));
            }
            Assert.AreEqual(projectLength, _project.Length);
        }
        string root = Path.Combine(_project, "Library", "PurrServices", "Sync");
        Directory.CreateDirectory(LongPath.Extended(root));
        return root;
    }

    [TestCase(0)]
    [TestCase(130)]
    [TestCase(160)]
    [TestCase(200)]
    public void ABuildIsKeptPackedAndDiscarded(int projectLength)
    {
        string root = Root(projectLength);
        var data = new byte[] { 1, 2, 3 };
        var blobs = new StringBuilder();

        string folder = BuildSync.CreateFolder(root, Build);
        BuildSync.KeepRaw(folder, blobs, Hash, "assembly", data);
        File.WriteAllText(Path.Combine(folder, BuildSync.BaseFile), "{}");
        Assert.AreEqual(Hash + "\tassembly\t3\n", blobs.ToString());

        var pending = BuildSyncWorker.Pending(root);
        Assert.AreEqual(1, pending.Count);
        Assert.AreEqual(Build, Path.GetFileName(pending[0]));
        var raw = Directory.GetFiles(Path.Combine(pending[0], BuildSync.RawFolder));
        Assert.AreEqual(1, raw.Length);
        Assert.AreEqual(Hash, Path.GetFileName(raw[0]));
        CollectionAssert.AreEqual(data, File.ReadAllBytes(raw[0]));

        string packed = Path.Combine(pending[0], BuildSyncWorker.PackedFolder);
        Directory.CreateDirectory(packed);
        Assert.Greater(BuildSyncWorker.Gzip(Path.Combine(packed, Hash + ".gz"), data), 0);
        Assert.AreEqual(1, Directory.GetFiles(packed, "*.gz").Length);

        BuildSyncWorker.Discard(pending[0]);
        Assert.AreEqual(0, Directory.GetDirectories(root).Length);
    }

    [Test]
    public void AnUnfinishedBuildIsReplacedOrRemoved()
    {
        string root = Root(160);
        BuildSync.KeepRaw(BuildSync.CreateFolder(root, Build), new StringBuilder(), Hash, "assembly", new byte[1]);

        string folder = BuildSync.CreateFolder(root, Build);
        Assert.AreEqual(0, Directory.GetFiles(Path.Combine(folder, BuildSync.RawFolder)).Length);

        BuildSync.KeepRaw(folder, new StringBuilder(), Hash, "assembly", new byte[1]);
        Assert.AreEqual(0, BuildSyncWorker.Pending(root).Count);
        Assert.AreEqual(0, Directory.GetDirectories(root).Length);
    }

    [TestCase(0)]
    [TestCase(107)]
    [TestCase(108)]
    [TestCase(113)]
    [TestCase(114)]
    [TestCase(160)]
    [TestCase(216)]
    public void ADryRunKeepsItsReportAndBlobs(int projectLength)
    {
        string root = Root(projectLength);
        string dryRuns = Path.Combine(_project, "Library", "PurrServices", "SyncDryRun");
        for (int run = 1; run <= 2; run++)
        {
            string folder = BuildSync.CreateFolder(root, Build);
            BuildSync.KeepRaw(folder, new StringBuilder(), Hash, "assembly", new byte[run]);
            File.WriteAllText(Path.Combine(folder, BuildSyncWorker.ReportFile), "run " + run);

            BuildSyncWorker.KeepDryRun(folder, dryRuns);

            string kept = LongPath.Extended(Path.Combine(dryRuns, Build));
            Assert.AreEqual("run " + run, File.ReadAllText(Path.Combine(kept, BuildSyncWorker.ReportFile)));
            Assert.AreEqual(run, File.ReadAllBytes(Path.Combine(kept, BuildSync.RawFolder, Hash)).Length);
            Assert.IsFalse(Directory.Exists(folder));
        }
    }

    [TestCase(0)]
    [TestCase(105)]
    [TestCase(160)]
    [TestCase(216)]
    public void ScriptAssembliesAreStaged(int projectLength)
    {
        Root(projectLength);
        string file = new string('a', 60) + ".dll";
        string source = LongPath.Of(Path.Combine(_project, "Library", "Bee", "PlayerScriptAssemblies"));
        string target = LongPath.Of(Path.Combine(_project, "Library", "PurrServices", "SyncStaging"));
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, file), new byte[3]);

        BuildAssemblies.Copy(source, target);

        Assert.AreEqual(3, File.ReadAllBytes(Path.Combine(target, file)).Length);
    }

    [TestCase(0)]
    [TestCase(160)]
    [TestCase(216)]
    public void ImportWorkersSeeThatABuildIsRunning(int projectLength)
    {
        Root(projectLength);
        BuildSceneCache.root = Path.Combine(_project, "Library", "PurrServices", "SceneCache");

        BuildSceneCache.Begin(true, true);
        try
        {
            Assert.IsTrue(File.Exists(BuildSceneCache.StateFile));
            Assert.IsTrue(BuildSceneCache.ReadState(out bool full));
            Assert.IsTrue(full);
        }
        finally
        {
            BuildSceneCache.End();
        }
        Assert.IsFalse(File.Exists(BuildSceneCache.StateFile));
        Assert.IsFalse(BuildSceneCache.ReadState(out _));
    }

    [Test]
    public void ShortPathsAreLeftAlone()
    {
        string folder = Path.GetPathRoot(Path.GetFullPath(".")) + "Game";
        Assert.AreEqual(folder, LongPath.Of(folder));
    }

    [Test]
    public void ThePrefixIsTakenOffAgain()
    {
        if (Path.DirectorySeparatorChar != '\\')
            Assert.Ignore("Only Windows paths get a prefix.");
        string tail = new string('a', 100) + @"\" + new string('b', 100);
        foreach (string folder in new[] { @"C:\" + tail, @"\\server\share\" + tail })
        {
            string extended = LongPath.Of(folder);
            StringAssert.StartsWith(@"\\?\", extended);
            Assert.AreEqual(extended, LongPath.Of(extended));
            Assert.AreEqual("at " + folder + ".", LongPath.Plain("at " + extended + "."));
        }
    }
}
