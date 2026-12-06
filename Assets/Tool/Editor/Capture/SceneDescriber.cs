using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using PurrNet.Services.Capture;
using UnityEditor;
using UnityEngine;

namespace PurrNet.Services.Editor.Capture
{
    /// <summary>Index of each networked component in the order its system numbers them.</summary>
    internal sealed class IdentityOrder
    {
        public readonly Dictionary<NetworkIdentity, int> net = new Dictionary<NetworkIdentity, int>();
        public readonly Dictionary<Component, int> side = new Dictionary<Component, int>();
        public readonly Dictionary<string, int> sideCount = new Dictionary<string, int>();
    }

    internal sealed class SceneDescriber
    {
        public const int MaxNodes = 250000;

        // Part of every prefab fingerprint: bump when descriptions change so cached ones are made again.
        public const int Version = 4;

        /// <summary>
        /// Networked components from PurrNet's side systems that are not a NetworkIdentity, such as PurrDiction's
        /// PredictedIdentity. Found by name, so PurrServices does not depend on those packages.
        /// </summary>
        static readonly (string kind, string type)[] SideSystems =
        {
            ("predicted", "PurrNet.Prediction.PredictedIdentity, PurrNet.Prediction"),
        };

        static (string kind, Type type)[] _sideTypes;

        internal static (string kind, Type type)[] sideTypes
        {
            get
            {
                if (_sideTypes != null)
                    return _sideTypes;
                var found = new List<(string, Type)>();
                foreach (var (kind, name) in SideSystems)
                {
                    var type = Type.GetType(name, false);
                    if (type != null && typeof(Component).IsAssignableFrom(type))
                        found.Add((kind, type));
                }
                return _sideTypes = found.ToArray();
            }
        }

        internal static string SideKind(Component component)
        {
            var types = sideTypes;
            for (int i = 0; i < types.Length; i++)
            {
                if (types[i].type.IsInstanceOfType(component))
                    return types[i].kind;
            }
            return null;
        }

        static bool HasSide(GameObject go)
        {
            var types = sideTypes;
            for (int i = 0; i < types.Length; i++)
            {
                if (go.GetComponent(types[i].type))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Numbers side-system components the way those systems do: GetComponentsInChildren on each root, roots
        /// in the order this is called.
        /// </summary>
        internal static void AddSideOrder(GameObject root, IdentityOrder order)
        {
            var types = sideTypes;
            for (int t = 0; t < types.Length; t++)
            {
                string kind = types[t].kind;
                order.sideCount.TryGetValue(kind, out int next);
                foreach (var component in root.GetComponentsInChildren(types[t].type, true))
                {
                    if (!order.side.ContainsKey(component))
                        order.side[component] = next++;
                }
                order.sideCount[kind] = next;
            }
        }

        public const int MaxBlobs = 4000;

        const int MaxComponentJson = 16 * 1024;
        const int MaxMeshIndices = 6000000;

        public readonly Dictionary<string, (string kind, byte[] data)> blobs =
            new Dictionary<string, (string kind, byte[] data)>();

        readonly Dictionary<UnityEngine.Object, string> _meshHashes = new Dictionary<UnityEngine.Object, string>();
        readonly List<NetworkIdentity> _identities = new List<NetworkIdentity>();
        readonly List<Component> _components = new List<Component>();

        /// <summary>Animator controller descriptions met while describing, by "guid:localFileId".</summary>
        public readonly SortedDictionary<string, string> controllers = new SortedDictionary<string, string>(StringComparer.Ordinal);

        public int nodes { get; private set; }
        public bool truncated { get; private set; }

        /// <summary>Writes "animatorControllers" (when any were met) into the open object and forgets them.</summary>
        public void WriteControllers(PartJson json)
        {
            if (controllers.Count == 0)
                return;
            json.Key("animatorControllers").BeginObject();
            foreach (var pair in controllers)
                json.Raw(pair.Key, pair.Value);
            json.EndObject();
            controllers.Clear();
        }

        public bool identitiesOnly;

        // Builds strip EditorOnly objects from scenes but not from prefabs.
        public bool skipEditorOnly;

        public void ResetCount()
        {
            nodes = 0;
            truncated = false;
            controllers.Clear();
        }

        // Also forgets seen meshes: their ids may be reused after an unload.
        public void Forget()
        {
            _meshHashes.Clear();
            _identities.Clear();
            _components.Clear();
            controllers.Clear();
        }

        public void Describe(PartJson json, GameObject root, IdentityOrder order, bool always)
        {
            if (Interesting(root.transform))
                Node(json, root.transform, order);
            else if (always)
                json.BeginObject().Prop("n", root.name).EndObject();
        }

        public IdentityOrder OrderOf(GameObject root)
        {
            var order = new IdentityOrder();
            root.GetComponentsInChildren(true, _identities);
            for (int i = 0; i < _identities.Count; i++)
                order.net[_identities[i]] = i;
            _identities.Clear();
            AddSideOrder(root, order);
            return order;
        }

        bool Interesting(Transform transform)
        {
            if (skipEditorOnly && transform.CompareTag("EditorOnly"))
                return false;
            if (transform.GetComponent<NetworkIdentity>() || HasSide(transform.gameObject))
                return true;
#if UNITY_PHYSICS_3D
            if (!identitiesOnly && transform.GetComponent<Collider>())
                return true;
#endif
#if UNITY_PHYSICS_2D
            if (!identitiesOnly && transform.GetComponent<Collider2D>())
                return true;
#endif
            for (int i = 0; i < transform.childCount; i++)
            {
                if (Interesting(transform.GetChild(i)))
                    return true;
            }
            return false;
        }

        void Node(PartJson json, Transform transform, IdentityOrder order)
        {
            if (nodes >= MaxNodes)
            {
                truncated = true;
                json.BeginObject().Prop("n", transform.name).Prop("truncated", true).EndObject();
                return;
            }
            nodes++;

            var go = transform.gameObject;
            json.BeginObject().Prop("n", go.name);
            if (!go.activeSelf)
                json.Prop("off", true);
            if (go.layer != 0)
                json.Prop("layer", go.layer);
            if (!go.CompareTag("Untagged"))
                json.Prop("tag", go.tag);
            if (go.isStatic)
                json.Prop("static", true);

            var p = transform.localPosition;
            var r = transform.localRotation;
            var s = transform.localScale;
            json.Key("t").BeginArray()
                .Value(Round(p.x)).Value(Round(p.y)).Value(Round(p.z))
                .Value(Round(r.x, 100000)).Value(Round(r.y, 100000)).Value(Round(r.z, 100000)).Value(Round(r.w, 100000))
                .Value(Round(s.x)).Value(Round(s.y)).Value(Round(s.z))
                .EndArray();

            go.GetComponents(_components);
            bool any = false;
            for (int i = 0; i < _components.Count; i++)
            {
                var component = _components[i];
                if (!component || !Wanted(component))
                    continue;
                if (!any)
                {
                    any = true;
                    json.Key("c").BeginArray();
                }
                try
                {
                    Describe(json, component, order);
                }
                catch (Exception)
                {
                    json.BeginObject().Prop("k", "failed").Prop("type", component.GetType().FullName).EndObject();
                }
            }
            if (any)
                json.EndArray();

            bool children = false;
            for (int i = 0; i < transform.childCount; i++)
            {
                var child = transform.GetChild(i);
                if (!Interesting(child))
                    continue;
                if (!children)
                {
                    children = true;
                    json.Key("children").BeginArray();
                }
                Node(json, child, order);
            }
            if (children)
                json.EndArray();
            json.EndObject();
        }

        bool Wanted(Component component)
        {
            if (component is NetworkIdentity || SideKind(component) != null)
                return true;
            if (identitiesOnly)
                return false;
#if UNITY_PHYSICS_3D
            if (component is Collider)
                return true;
#endif
#if UNITY_PHYSICS_2D
            if (component is Collider2D)
                return true;
#endif
            return false;
        }

        static double Round(float value, double scale = 10000) => Math.Round(value * scale) / scale;

        static PartJson Vector(PartJson json, string name, Vector3 v) =>
            json.Key(name).BeginArray().Value(Round(v.x)).Value(Round(v.y)).Value(Round(v.z)).EndArray();

        static PartJson Vector(PartJson json, string name, Vector2 v) =>
            json.Key(name).BeginArray().Value(Round(v.x)).Value(Round(v.y)).EndArray();

        void Describe(PartJson json, Component component, IdentityOrder order)
        {
            json.BeginObject();
            string side = component is NetworkIdentity ? null : SideKind(component);
            switch (component)
            {
                case NetworkIdentity identity:
                    json.Prop("k", "net");
                    Networked(json, identity, order != null && order.net.TryGetValue(identity, out int net) ? net : -1);
                    break;
                case Behaviour behaviour when side != null:
                    json.Prop("k", side);
                    Networked(json, behaviour, order != null && order.side.TryGetValue(behaviour, out int index) ? index : -1);
                    break;
#if UNITY_PHYSICS_3D
                case BoxCollider box:
                    Shape(json, "box", box);
                    Vector(json, "center", box.center);
                    Vector(json, "size", box.size);
                    break;
                case SphereCollider sphere:
                    Shape(json, "sphere", sphere);
                    Vector(json, "center", sphere.center);
                    json.Prop("radius", Round(sphere.radius));
                    break;
                case CapsuleCollider capsule:
                    Shape(json, "capsule", capsule);
                    Vector(json, "center", capsule.center);
                    json.Prop("radius", Round(capsule.radius)).Prop("height", Round(capsule.height))
                        .Prop("direction", capsule.direction);
                    break;
                case CharacterController controller:
                    Shape(json, "character", controller);
                    Vector(json, "center", controller.center);
                    json.Prop("radius", Round(controller.radius)).Prop("height", Round(controller.height));
                    break;
                case MeshCollider mesh:
                    Shape(json, "mesh", mesh);
                    json.Prop("convex", mesh.convex);
                    if (mesh.sharedMesh)
                    {
                        json.Prop("name", mesh.sharedMesh.name);
                        string hash = MeshBlob(mesh.sharedMesh);
                        if (hash != null)
                            json.Prop("blob", hash);
                        else
                        {
                            var bounds = mesh.sharedMesh.bounds;
                            Vector(json, "center", bounds.center);
                            Vector(json, "extents", bounds.extents);
                        }
                    }
                    break;
#if PURRNET_TERRAIN
                case TerrainCollider terrain:
                    Shape(json, "terrain", terrain);
                    if (terrain.terrainData)
                    {
                        var data = terrain.terrainData;
                        Vector(json, "size", data.size);
                        json.Prop("resolution", data.heightmapResolution);
                        string hash = TerrainBlob(data);
                        if (hash != null)
                            json.Prop("blob", hash);
                    }
                    break;
#endif
                case Collider other:
                    Shape(json, "collider", other);
                    json.Prop("type", other.GetType().Name);
                    Vector(json, "center", other.bounds.center);
                    Vector(json, "extents", other.bounds.extents);
                    break;
#endif
#if UNITY_PHYSICS_2D
                case BoxCollider2D box2D:
                    Shape2D(json, "box2d", box2D);
                    Vector(json, "size", box2D.size);
                    break;
                case CircleCollider2D circle:
                    Shape2D(json, "circle2d", circle);
                    json.Prop("radius", Round(circle.radius));
                    break;
                case CapsuleCollider2D capsule2D:
                    Shape2D(json, "capsule2d", capsule2D);
                    Vector(json, "size", capsule2D.size);
                    json.Prop("direction", (int)capsule2D.direction);
                    break;
                case PolygonCollider2D polygon:
                {
                    Shape2D(json, "polygon2d", polygon);
                    json.Key("paths").BeginArray();
                    for (int path = 0; path < polygon.pathCount; path++)
                    {
                        json.BeginArray();
                        foreach (var point in polygon.GetPath(path))
                            json.Value(Round(point.x)).Value(Round(point.y));
                        json.EndArray();
                    }
                    json.EndArray();
                    break;
                }
                case CompositeCollider2D composite:
                {
                    Shape2D(json, "composite2d", composite);
                    json.Key("paths").BeginArray();
                    for (int path = 0; path < composite.pathCount; path++)
                    {
                        var points = new Vector2[composite.GetPathPointCount(path)];
                        int count = composite.GetPath(path, points);
                        json.BeginArray();
                        for (int i = 0; i < count; i++)
                            json.Value(Round(points[i].x)).Value(Round(points[i].y));
                        json.EndArray();
                    }
                    json.EndArray();
                    break;
                }
                case EdgeCollider2D edge:
                {
                    Shape2D(json, "edge2d", edge);
                    json.Prop("radius", Round(edge.edgeRadius));
                    json.Key("points").BeginArray();
                    foreach (var point in edge.points)
                        json.Value(Round(point.x)).Value(Round(point.y));
                    json.EndArray();
                    break;
                }
                case Collider2D other2D:
                {
                    string hash = Composited(other2D) ? null : FlatBlob(other2D);
                    Shape2D(json, hash != null ? "mesh2d" : "collider2d", other2D);
                    json.Prop("type", other2D.GetType().Name);
                    if (hash != null)
                    {
                        json.Prop("blob", hash);
                        break;
                    }
                    Vector(json, "center", other2D.bounds.center);
                    Vector(json, "extents", other2D.bounds.extents);
                    break;
                }
#endif
            }
            json.EndObject();
        }

        void Networked(PartJson json, Behaviour component, int index)
        {
            var type = component.GetType();
            json.Prop("type", type.FullName + ", " + type.Assembly.GetName().Name);
            if (index >= 0)
                json.Prop("index", index);
            if (!component.enabled)
                json.Prop("disabled", true);
            Rig(json, component);
            // Only PurrNet components' values are sent; the game's own scripts stay private.
            if (!type.Assembly.GetName().Name.StartsWith("PurrNet", StringComparison.Ordinal))
                return;
            string fields = EditorJsonUtility.ToJson(component);
            if (fields == null || fields.Length > MaxComponentJson)
                return;
            json.Raw("fields", fields);
            AssetRefs(json, component);
        }

        void Rig(PartJson json, Behaviour component)
        {
            try
            {
                switch (component)
                {
                    case NetworkBones bones:
                        json.Raw("bones", RigDescriber.Bones(bones));
                        break;
#if PURRSERVICES_ANIMATION
                    case NetworkAnimator animator:
                        json.Raw("animator", RigDescriber.Animator(animator, controllers));
                        break;
#endif
                }
            }
            catch (Exception)
            {
                json.Prop("rigFailed", true);
            }
        }

        // Field JSON holds object references as editor instance ids, which mean nothing outside this editor, so
        // referenced assets are also named by GUID (for one, the PredictedPrefabs list a PredictionManager spawns from).
        // Unity's own m_ fields and references inside the same prefab are left out.
        static void AssetRefs(PartJson json, Component component)
        {
            bool any = false;
            string own = AssetDatabase.GetAssetPath(component);
            using var serialized = new SerializedObject(component);
            var property = serialized.GetIterator();
            while (property.Next(true))
            {
                if (property.propertyType != SerializedPropertyType.ObjectReference ||
                    property.name.StartsWith("m_", StringComparison.Ordinal))
                    continue;
                var value = property.objectReferenceValue;
                if (!value || !EditorUtility.IsPersistent(value))
                    continue;
                string path = AssetDatabase.GetAssetPath(value);
                if (string.IsNullOrEmpty(path) || path == own)
                    continue;
                string guid = AssetDatabase.AssetPathToGUID(path);
                if (string.IsNullOrEmpty(guid))
                    continue;
                if (!any)
                {
                    any = true;
                    json.Key("refs").BeginObject();
                }
                json.Prop(property.propertyPath, guid);
            }
            if (any)
                json.EndObject();
        }

#if UNITY_PHYSICS_3D
        static void Shape(PartJson json, string kind, Collider collider)
        {
            json.Prop("k", kind);
            if (collider.isTrigger)
                json.Prop("trigger", true);
            if (!collider.enabled)
                json.Prop("disabled", true);
        }

        // PURRMESH, version byte, vertex and index counts (int32), positions (3 floats), indices (16-bit when they fit).
        string MeshBlob(Mesh mesh)
        {
            UnityEngine.Object id = mesh;
            if (_meshHashes.TryGetValue(id, out string known))
                return known;

            string hash = null;
            try
            {
                var vertices = mesh.vertices;
                var triangles = mesh.triangles;
                if (vertices.Length > 0 && triangles.Length > 0 && triangles.Length <= MaxMeshIndices)
                {
                    bool small = vertices.Length <= ushort.MaxValue;
                    using var stream = new MemoryStream(13 + vertices.Length * 12 + triangles.Length * (small ? 2 : 4));
                    using var writer = new BinaryWriter(stream);
                    writer.Write(Encoding.ASCII.GetBytes("PURRMESH"));
                    writer.Write((byte)1);
                    writer.Write(vertices.Length);
                    writer.Write(triangles.Length);
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        writer.Write(vertices[i].x);
                        writer.Write(vertices[i].y);
                        writer.Write(vertices[i].z);
                    }
                    for (int i = 0; i < triangles.Length; i++)
                    {
                        if (small)
                            writer.Write((ushort)triangles[i]);
                        else
                            writer.Write(triangles[i]);
                    }
                    writer.Flush();
                    hash = Keep("mesh", stream.ToArray());
                }
            }
            catch (Exception)
            {
                hash = null;
            }
            _meshHashes[id] = hash;
            return hash;
        }
#endif

#if UNITY_PHYSICS_3D && PURRNET_TERRAIN
        // PURRTERR, version byte, resolution (int32), then one uint16 height per sample, row by row.
        string TerrainBlob(TerrainData data)
        {
            UnityEngine.Object id = data;
            if (_meshHashes.TryGetValue(id, out string known))
                return known;

            string hash = null;
            try
            {
                int resolution = data.heightmapResolution;
                var heights = data.GetHeights(0, 0, resolution, resolution);
                using var stream = new MemoryStream(13 + resolution * resolution * 2);
                using var writer = new BinaryWriter(stream);
                writer.Write(Encoding.ASCII.GetBytes("PURRTERR"));
                writer.Write((byte)1);
                writer.Write(resolution);
                for (int y = 0; y < resolution; y++)
                {
                    for (int x = 0; x < resolution; x++)
                        writer.Write((ushort)Mathf.Clamp(Mathf.RoundToInt(heights[y, x] * 65535f), 0, 65535));
                }
                writer.Flush();
                hash = Keep("terrain", stream.ToArray());
            }
            catch (Exception)
            {
                hash = null;
            }
            _meshHashes[id] = hash;
            return hash;
        }
#endif

#if UNITY_PHYSICS_2D
        static void Shape2D(PartJson json, string kind, Collider2D collider)
        {
            json.Prop("k", kind);
            if (collider.isTrigger)
                json.Prop("trigger", true);
            if (!collider.enabled)
                json.Prop("disabled", true);
            if (Composited(collider))
                json.Prop("composited", true);
            Vector(json, "offset", collider.offset);
        }

        static bool Composited(Collider2D collider)
        {
#if UNITY_2023_1_OR_NEWER
            if (collider.compositeOperation == Collider2D.CompositeOperation.None)
                return false;
#else
            if (!collider.usedByComposite)
                return false;
#endif
            var composite = collider.composite;
            return composite && composite.enabled && composite.pathCount > 0;
        }

        string FlatBlob(Collider2D collider)
        {
            Mesh mesh = null;
            try
            {
                mesh = collider.CreateMesh(true, true);
                if (!mesh)
                    return null;
                var vertices = mesh.vertices;
                var triangles = mesh.triangles;
                if (vertices.Length == 0 || triangles.Length == 0 || triangles.Length > MaxMeshIndices)
                    return null;

                var toLocal = collider.transform.worldToLocalMatrix;
                bool small = vertices.Length <= ushort.MaxValue;
                using var stream = new MemoryStream(17 + vertices.Length * 12 + triangles.Length * (small ? 2 : 4));
                using var writer = new BinaryWriter(stream);
                writer.Write(Encoding.ASCII.GetBytes("PURRMESH"));
                writer.Write((byte)1);
                writer.Write(vertices.Length);
                writer.Write(triangles.Length);
                for (int i = 0; i < vertices.Length; i++)
                {
                    var local = toLocal.MultiplyPoint3x4(vertices[i]);
                    writer.Write(local.x);
                    writer.Write(local.y);
                    writer.Write(0f);
                }
                for (int i = 0; i < triangles.Length; i++)
                {
                    if (small)
                        writer.Write((ushort)triangles[i]);
                    else
                        writer.Write(triangles[i]);
                }
                writer.Flush();
                return Keep("mesh", stream.ToArray());
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (mesh)
                    UnityEngine.Object.DestroyImmediate(mesh);
            }
        }
#endif

        public string Keep(string kind, byte[] data)
        {
            string hash = Hash(data);
            if (blobs.ContainsKey(hash))
                return hash;
            if (blobs.Count >= MaxBlobs)
            {
                truncated = true;
                return null;
            }
            blobs[hash] = (kind, data);
            return hash;
        }

        public static string Hash(byte[] data)
        {
            using var sha = SHA256.Create();
            var bytes = sha.ComputeHash(data);
            var text = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                text.Append(b.ToString("x2"));
            return text.ToString();
        }
    }
}
