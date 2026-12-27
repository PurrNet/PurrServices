using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PurrNet.Services.Capture;
using PurrNet.Services.Editor.Capture;
using UnityEditor;

public class BuildAssembliesTests
{
    [Test]
    public void UnitysOwnModulesAreSentWithWhatTheyReference()
    {
        var sent = new Dictionary<string, byte[]>();
        var list = new PartJson().BeginArray();
        BuildAssemblies.DescribeEngine(new[] { "UnityEngine.PhysicsModule", "NotAModule" }, list, (hash, data) => sent[hash] = data);
        string json = list.EndArray().ToString();

        StringAssert.Contains("\"UnityEngine.PhysicsModule.dll\"", json);
        StringAssert.Contains("\"UnityEngine.CoreModule.dll\"", json);
        StringAssert.DoesNotContain("NotAModule", json);
        Assert.GreaterOrEqual(sent.Count, 2);
    }

    [Test]
    public void TheEngineIsLookedForWhereItIsAndNotWhereItOnceWas()
    {
        string top = FileUtil.GetUniqueTempPathInProject();
        string empty = Path.Combine(top, "before"), moved = Path.Combine(top, "now");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(moved);
        File.WriteAllText(Path.Combine(moved, "UnityEngine.CoreModule.dll"), "");
        try
        {
            Assert.AreEqual(moved, BuildAssemblies.FirstWithEngine(new[] { null, "", Path.Combine(top, "nowhere"), empty, moved }));
            Assert.IsNull(BuildAssemblies.FirstWithEngine(new[] { empty }));
        }
        finally
        {
            FileUtil.DeleteFileOrDirectory(top);
        }
    }
}
