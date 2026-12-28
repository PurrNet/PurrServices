using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using PurrNet;
using PurrNet.Services.Capture;
using PurrNet.Services.Editor.Capture;
using UnityEditor;
using UnityEngine;

public class CodePrefabsTests
{
    const string Folder = "Assets/CodePrefabsTests";

    [SetUp]
    public void MakeFolder() => AssetDatabase.CreateFolder("Assets", "CodePrefabsTests");

    [TearDown]
    public void RemoveFolder() => AssetDatabase.DeleteAsset(Folder);

    static GameObject Save(string name, bool network, GameObject child = null)
    {
        var made = new GameObject(name);
        try
        {
            if (network)
                made.AddComponent<NetworkTransform>();
            if (child)
                PrefabUtility.InstantiatePrefab(child, made.transform);
            return PrefabUtility.SaveAsPrefabAsset(made, Folder + "/" + name + ".prefab");
        }
        finally
        {
            Object.DestroyImmediate(made);
        }
    }

    static GameObject Variant(string name, GameObject of)
    {
        var made = (GameObject)PrefabUtility.InstantiatePrefab(of);
        try
        {
            return PrefabUtility.SaveAsPrefabAsset(made, Folder + "/" + name + ".prefab");
        }
        finally
        {
            Object.DestroyImmediate(made);
        }
    }

    static string Guid(Object asset) => AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(asset));

    [Test]
    public void NetworkPrefabsAreFoundWithoutLoadingThem()
    {
        var plain = Save("Plain", false);
        var network = Save("Network", true);
        var variant = Variant("Variant", network);
        var second = Variant("VariantOfVariant", variant);
        var holder = Save("Holder", false, second);
        var plainVariant = Variant("PlainVariant", plain);

        var scan = new CodePrefabs.Scan(CodePrefabs.IdentityScripts());
        foreach (var prefab in new[] { holder, plain, second, variant, plainVariant, network })
            scan.Add(Guid(prefab), File.ReadAllText(AssetDatabase.GetAssetPath(prefab)));

        CollectionAssert.AreEquivalent(new[] { Guid(network), Guid(variant), Guid(second), Guid(holder) }, scan.Found());
    }

    [Test]
    public void APrefabThatOnlyNamesANetworkPrefabIsNotOne()
    {
        string script = new string('a', 32), network = new string('b', 32), gun = new string('c', 32);
        var scan = new CodePrefabs.Scan(new HashSet<string> { "11500000:" + script });
        scan.Add(network, "MonoBehaviour:\n  m_Script: {fileID: 11500000, guid: " + script + ", type: 3}\n");
        scan.Add(gun, "MonoBehaviour:\n  bullet: {fileID: 42, guid: " + network + ", type: 3}\n  other: {fileID: 7, guid: " + script + ", type: 3}\n");
        scan.Add("cut", "  m_Script: {fileID: 11500000, guid: aaaa");
        CollectionAssert.AreEqual(new[] { network }, scan.Found());
    }

    [Test]
    public void AGamesOwnListIsDescribedInItsOrder()
    {
        var plain = Save("Plain", false);
        var network = Save("Network", true);
        var asset = ScriptableObject.CreateInstance<OwnPrefabProvider>();
        asset.icons.Add(null);
        asset.members.Add(null);
        asset.members.Add(network.transform);
        asset.members.Add(plain.transform);
        asset.entries = new[]
        {
            new OwnPrefabProvider.Entry { label = "one", prefab = network }, new OwnPrefabProvider.Entry { label = "none" }
        };
        AssetDatabase.CreateAsset(asset, Folder + "/Own.asset");

        var queued = new List<string>();
        var lists = new PartJson().BeginArray();
        CodePrefabs.AddProviders(lists, queued.Add);
        string json = lists.EndArray().ToString();

        StringAssert.Contains("\"kind\":\"provider\",\"path\":\"" + Folder + "/Own.asset\"", json);
        StringAssert.Contains("\"field\":\"members\",\"entries\":[\"\",\"" + Guid(network) + "\",\"" + Guid(plain) + "\"]", json);
        StringAssert.Contains("\"field\":\"entries\",\"entries\":[\"" + Guid(network) + "\",\"\"]", json);
        StringAssert.DoesNotContain("icons", json);
        CollectionAssert.Contains(queued, Guid(network));
    }

    [Test]
    public void OnlyAGamesOwnCodeCounts()
    {
        var code = Encoding.UTF8.GetBytes("..AddRuntimePrefab..");
        Assert.IsTrue(CodePrefabs.Registers("Assembly-CSharp", code));
        Assert.IsTrue(CodePrefabs.Registers("PurrNetGame", code));
        Assert.IsFalse(CodePrefabs.Registers("PurrNet.Runtime", code));
        Assert.IsFalse(CodePrefabs.Registers("Assembly-CSharp", Encoding.UTF8.GetBytes("AddRuntimeOther")));
    }
}
