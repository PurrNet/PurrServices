#if PURRSERVICES_TEST_PHYSICS_2D && PURRSERVICES_TEST_TILEMAP
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PurrNet.Services.Capture;
using PurrNet.Services.Editor.Capture;
using UnityEngine;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

public class Flat2DDescriberTests
{
    readonly List<Object> _made = new List<Object>();

    [TearDown]
    public void TearDown()
    {
        foreach (var o in _made)
        {
            if (o)
                Object.DestroyImmediate(o);
        }
        _made.Clear();
    }

    Tilemap MakeTilemap(Vector3 position, Vector3 scale, out TilemapCollider2D collider)
    {
        var grid = new GameObject("Grid", typeof(Grid));
        _made.Add(grid);
        grid.transform.position = position;
        grid.transform.localScale = scale;
        var go = new GameObject("Level", typeof(Tilemap), typeof(TilemapCollider2D));
        go.transform.SetParent(grid.transform, false);

        var texture = new Texture2D(16, 16);
        _made.Add(texture);
        var sprite = Sprite.Create(texture, new Rect(0, 0, 16, 16), new Vector2(0.5f, 0.5f), 16);
        _made.Add(sprite);
        var tile = ScriptableObject.CreateInstance<Tile>();
        _made.Add(tile);
        tile.sprite = sprite;
        tile.colliderType = Tile.ColliderType.Grid;

        var tilemap = go.GetComponent<Tilemap>();
        foreach (var cell in new[] { new Vector3Int(0, 0, 0), new Vector3Int(1, 0, 0), new Vector3Int(2, 0, 0), new Vector3Int(1, 1, 0) })
            tilemap.SetTile(cell, tile);
        collider = go.GetComponent<TilemapCollider2D>();
        collider.ProcessTilemapChanges();
        Physics2D.SyncTransforms();
        return tilemap;
    }

    static string Describe(GameObject root, out SceneDescriber describer)
    {
        describer = new SceneDescriber();
        var json = new PartJson();
        describer.Describe(json, root, describer.OrderOf(root), true);
        return json.ToString();
    }

    static Rect MeshBounds(byte[] blob, out int triangles)
    {
        Assert.AreEqual("PURRMESH", Encoding.ASCII.GetString(blob, 0, 8));
        int vertices = BitConverter.ToInt32(blob, 9);
        triangles = BitConverter.ToInt32(blob, 13) / 3;
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        for (int i = 0; i < vertices; i++)
        {
            float x = BitConverter.ToSingle(blob, 17 + i * 12), y = BitConverter.ToSingle(blob, 21 + i * 12);
            Assert.AreEqual(0f, BitConverter.ToSingle(blob, 25 + i * 12));
            x0 = Mathf.Min(x0, x);
            y0 = Mathf.Min(y0, y);
            x1 = Mathf.Max(x1, x);
            y1 = Mathf.Max(y1, y);
        }
        return Rect.MinMaxRect(x0, y0, x1, y1);
    }

    [Test]
    public void TilemapIsSentAsItsShapeInItsOwnSpace()
    {
        var tilemap = MakeTilemap(new Vector3(10, 5, 0), new Vector3(2, 2, 1), out _);
        string json = Describe(tilemap.transform.root.gameObject, out var describer);

        StringAssert.Contains("\"k\":\"mesh2d\"", json);
        StringAssert.Contains("\"type\":\"TilemapCollider2D\"", json);
        var match = Regex.Match(json, "\"blob\":\"([0-9a-f]{64})\"");
        Assert.IsTrue(match.Success, json);
        Assert.IsTrue(describer.blobs.TryGetValue(match.Groups[1].Value, out var blob), "the blob is kept");
        Assert.AreEqual("mesh", blob.kind);

        var bounds = MeshBounds(blob.data, out int triangles);
        Assert.Greater(triangles, 0);
        Assert.AreEqual(0f, bounds.xMin, 0.01f);
        Assert.AreEqual(0f, bounds.yMin, 0.01f);
        Assert.AreEqual(3f, bounds.xMax, 0.01f);
        Assert.AreEqual(2f, bounds.yMax, 0.01f);
    }

    [Test]
    public void CompositeIsSentAsPathsAndItsPartsSayTheyAreInIt()
    {
        var tilemap = MakeTilemap(new Vector3(-3, 1, 0), Vector3.one, out var collider);
        var body = tilemap.gameObject.AddComponent<Rigidbody2D>();
        body.bodyType = RigidbodyType2D.Static;
        var composite = tilemap.gameObject.AddComponent<CompositeCollider2D>();
        composite.geometryType = CompositeCollider2D.GeometryType.Polygons;
#if UNITY_2023_1_OR_NEWER
        collider.compositeOperation = Collider2D.CompositeOperation.Merge;
#else
        collider.usedByComposite = true;
#endif
        collider.ProcessTilemapChanges();
        composite.GenerateGeometry();
        Assert.Greater(composite.pathCount, 0, "the composite has paths in edit mode");

        string json = Describe(tilemap.transform.root.gameObject, out var describer);
        StringAssert.Contains("\"k\":\"composite2d\"", json);
        StringAssert.Contains("\"k\":\"collider2d\"", json);
        StringAssert.Contains("\"composited\":true", json);
        StringAssert.DoesNotContain("\"k\":\"mesh2d\"", json);
        Assert.AreEqual(0, describer.blobs.Count);

        var paths = Regex.Match(json, "\"paths\":\\[(.*?)\\]\\]");
        Assert.IsTrue(paths.Success, json);
        float x0 = float.MaxValue, y0 = float.MaxValue, x1 = float.MinValue, y1 = float.MinValue;
        var numbers = Regex.Matches(paths.Groups[1].Value, "-?[0-9.]+(E-?[0-9]+)?");
        Assert.GreaterOrEqual(numbers.Count, 16, "an outline of at least eight corners");
        for (int i = 0; i + 1 < numbers.Count; i += 2)
        {
            float x = float.Parse(numbers[i].Value, CultureInfo.InvariantCulture), y = float.Parse(numbers[i + 1].Value, CultureInfo.InvariantCulture);
            x0 = Mathf.Min(x0, x);
            y0 = Mathf.Min(y0, y);
            x1 = Mathf.Max(x1, x);
            y1 = Mathf.Max(y1, y);
        }
        Assert.AreEqual(0f, x0, 0.01f);
        Assert.AreEqual(0f, y0, 0.01f);
        Assert.AreEqual(3f, x1, 0.01f);
        Assert.AreEqual(2f, y1, 0.01f);
    }

    [Test]
    public void EdgeIsSentAsItsPoints()
    {
        var go = new GameObject("Edge");
        _made.Add(go);
        var edge = go.AddComponent<EdgeCollider2D>();
        edge.points = new[] { new Vector2(0, 0), new Vector2(2, 1), new Vector2(4, 0) };
        string json = Describe(go, out _);
        StringAssert.Contains("\"k\":\"edge2d\"", json);
        StringAssert.Contains("\"points\":[0,0,2,1,4,0]", json);
    }

    [Test]
    public void PlainShapesKeepTheirOwnKinds()
    {
        var go = new GameObject("Shapes");
        _made.Add(go);
        go.AddComponent<BoxCollider2D>().size = new Vector2(2, 3);
        go.AddComponent<CircleCollider2D>().radius = 0.5f;
        string json = Describe(go, out var describer);
        StringAssert.Contains("\"k\":\"box2d\"", json);
        StringAssert.Contains("\"k\":\"circle2d\"", json);
        StringAssert.DoesNotContain("composited", json);
        Assert.AreEqual(0, describer.blobs.Count);
    }
}
#endif
