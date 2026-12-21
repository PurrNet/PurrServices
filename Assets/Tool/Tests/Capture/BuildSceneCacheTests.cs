using System;
using System.Collections.Generic;
using NUnit.Framework;
using PurrNet.Services.Editor.Capture;
using UnityEditor;
using UnityEngine;

public class BuildSceneCacheTests
{
    const string Folder = "Assets/PurrServicesSceneCacheTest";
    const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    const string OtherHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    string _path;
    Material _asset;

    [SetUp]
    public void SetUp()
    {
        if (!AssetDatabase.IsValidFolder(Folder))
            AssetDatabase.CreateFolder("Assets", "PurrServicesSceneCacheTest");
        _path = Folder + "/" + Guid.NewGuid().ToString("N") + ".mat";
        _asset = new Material(Shader.Find("Hidden/InternalErrorShader")) { name = Guid.NewGuid().ToString("N") };
        AssetDatabase.CreateAsset(_asset, _path);
        AssetDatabase.SaveAssets();
    }

    [TearDown]
    public void TearDown()
    {
        AssetDatabase.DeleteAsset(Folder);
    }

    static string Described(string blob) =>
        "{\"index\":-1,\"path\":\"Assets/Main.unity\",\"name\":\"Main\",\"roots\":[{\"n\":\"Ground\",\"c\":[{\"k\":\"mesh\",\"blob\":\"" + blob + "\"}]}]}";

    static Dictionary<string, (string kind, byte[] data)> Blobs() => new Dictionary<string, (string kind, byte[] data)>
    {
        [Hash] = ("mesh", new byte[] { 1, 2, 3 }),
        [OtherHash] = ("mesh", new byte[] { 4, 5 }),
    };

    [Test]
    public void WhatWasKeptIsReadBackAtItsPlaceInTheBuild()
    {
        var managers = new List<string> { "{\"scene\":\"Assets/Main.unity\",\"tickRate\":20}" };
        BuildSceneCache.Keep(_path, Described(Hash), managers, Blobs(), false);

        Assert.IsTrue(BuildSceneCache.Has(_path));
        Assert.IsTrue(BuildSceneCache.TryRead(_path, 3, out var entry));
        Assert.AreEqual(Described(Hash).Replace("{\"index\":-1,", "{\"index\":3,"), entry.scene);
        Assert.IsFalse(entry.partial);
        CollectionAssert.AreEqual(managers, entry.managers);
        Assert.AreEqual(1, entry.blobs.Count);
        Assert.AreEqual(Hash, entry.blobs[0].hash);
        Assert.AreEqual("mesh", entry.blobs[0].kind);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, entry.blobs[0].data);
    }

    [Test]
    public void AShortDescriptionSaysSo()
    {
        BuildSceneCache.Keep(_path, Described(Hash), new List<string>(), Blobs(), true);

        Assert.IsTrue(BuildSceneCache.TryRead(_path, 0, out var entry));
        Assert.IsTrue(entry.partial);
        Assert.AreEqual(0, entry.managers.Count);
    }

    [Test]
    public void TheNewestDescriptionWins()
    {
        BuildSceneCache.Keep(_path, Described(Hash), new List<string>(), Blobs(), true);
        BuildSceneCache.Keep(_path, Described(OtherHash), new List<string>(), Blobs(), false);

        Assert.IsTrue(BuildSceneCache.TryRead(_path, 0, out var entry));
        Assert.IsFalse(entry.partial);
        Assert.AreEqual(OtherHash, entry.blobs[0].hash);
    }

    [Test]
    public void NothingIsReadBackOnceTheAssetChanged()
    {
        BuildSceneCache.Keep(_path, Described(Hash), new List<string>(), Blobs(), false);
        Assert.IsTrue(BuildSceneCache.Has(_path));

        _asset.color = new Color(0.25f, 0.5f, 0.75f);
        _asset.renderQueue = 2345;
        EditorUtility.SetDirty(_asset);
        AssetDatabase.SaveAssets();
        AssetDatabase.Refresh();

        Assert.IsFalse(BuildSceneCache.Has(_path));
        Assert.IsFalse(BuildSceneCache.TryRead(_path, 0, out _));
    }

    [Test]
    public void NothingIsReadBackOfWhatWasNeverKept()
    {
        Assert.IsFalse(BuildSceneCache.Has(_path));
        Assert.IsFalse(BuildSceneCache.TryRead(_path, 0, out _));
        Assert.IsFalse(BuildSceneCache.Has(""));
        Assert.IsFalse(BuildSceneCache.TryRead(null, 0, out _));
    }

    [Test]
    public void OnlyADescriptionWithoutAPlaceIsKept()
    {
        BuildSceneCache.Keep(_path, Described(Hash).Replace("{\"index\":-1,", "{\"index\":2,"), new List<string>(), Blobs(), false);

        Assert.IsFalse(BuildSceneCache.Has(_path));
        Assert.IsNull(BuildSceneCache.WithIndex("{\"index\":2,\"path\":\"a\"}", 5));
        Assert.IsNull(BuildSceneCache.WithIndex(null, 5));
        Assert.AreEqual("{\"index\":5,\"path\":\"a\"}", BuildSceneCache.WithIndex("{\"index\":-1,\"path\":\"a\"}", 5));
    }

    [Test]
    public void OnlyAWholeDescriptionCountsAsFull()
    {
        Assert.IsFalse(BuildSceneCache.HasFull(_path));
        Assert.IsFalse(BuildSceneCache.HasFull(""));

        BuildSceneCache.Keep(_path, Described(Hash), new List<string>(), Blobs(), true);
        Assert.IsTrue(BuildSceneCache.Has(_path));
        Assert.IsFalse(BuildSceneCache.HasFull(_path));

        BuildSceneCache.Keep(_path, Described(Hash), new List<string>(), Blobs(), false);
        Assert.IsTrue(BuildSceneCache.HasFull(_path));
    }

    [Test]
    public void ADescriptionWithoutAPlaceInTheBuildIsReadBackAsIs()
    {
        BuildSceneCache.Keep(_path, Described(Hash), new List<string>(), Blobs(), false);

        Assert.IsTrue(BuildSceneCache.TryRead(_path, -1, out var entry));
        Assert.AreEqual(Described(Hash), entry.scene);
    }
}
