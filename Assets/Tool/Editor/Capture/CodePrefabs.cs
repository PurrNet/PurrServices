using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PurrNet.Services.Capture;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PurrNet.Services.Editor.Capture
{
    internal static class CodePrefabs
    {
        const string GuidKey = "guid: ";
        const string FileKey = "fileID: ";
        const string SourceKey = "m_SourcePrefab: ";

        static readonly byte[] _register = Encoding.UTF8.GetBytes(nameof(IPrefabProvider.AddRuntimePrefab));

        static bool Ours(string assembly) =>
            assembly == "PurrNet" || assembly.StartsWith("PurrNet.", StringComparison.Ordinal);

        internal static bool Registers(string assembly, byte[] data) =>
            !Ours(assembly) && data.AsSpan().IndexOf(_register) >= 0;

        internal static void AddProviders(PartJson lists, Action<string> queue)
        {
            foreach (var type in TypeCache.GetTypesDerivedFrom<IPrefabProvider>())
            {
                if (type.IsAbstract || !typeof(ScriptableObject).IsAssignableFrom(type) || Ours(type.Assembly.GetName().Name))
                    continue;
                foreach (var guid in AssetDatabase.FindAssets("t:" + type.Name))
                {
                    try
                    {
                        string path = AssetDatabase.GUIDToAssetPath(guid);
                        var asset = AssetDatabase.LoadAssetAtPath<ScriptableObject>(path);
                        if (!asset || asset.GetType() != type)
                            continue;
                        foreach (var (field, entries) in Lists(asset))
                        {
                            entries.ForEach(queue);
                            lists.BeginObject().Prop("kind", "provider").Prop("path", path).Prop("guid", guid)
                                .Prop("type", type.FullName).Prop("field", field).Key("entries").BeginArray();
                            foreach (var entry in entries)
                                lists.Value(entry);
                            lists.EndArray().Key("linked").BeginArray().EndArray().EndObject();
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        internal static List<(string field, List<string> entries)> Lists(ScriptableObject asset)
        {
            var found = new List<(string, List<string>)>();
            using var serialized = new SerializedObject(asset);
            var property = serialized.GetIterator();
            for (bool more = property.Next(true); more; more = property.Next(false))
            {
                if (!property.isArray || property.propertyType != SerializedPropertyType.Generic)
                    continue;
                var entries = new List<string>(property.arraySize);
                bool network = false;
                for (int i = 0; i < property.arraySize; i++)
                {
                    var prefab = PrefabOf(property.GetArrayElementAtIndex(i));
                    entries.Add(prefab ? AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(prefab)) : "");
                    network |= prefab && prefab.GetComponentInChildren<NetworkIdentity>(true);
                }
                if (network)
                    found.Add((property.name, entries));
            }
            return found;
        }

        static GameObject PrefabOf(SerializedProperty entry)
        {
            if (entry.propertyType == SerializedPropertyType.ObjectReference)
                return PrefabOf(entry.objectReferenceValue);
            if (entry.propertyType != SerializedPropertyType.Generic || entry.isArray)
                return null;
            var end = entry.GetEndProperty();
            var child = entry.Copy();
            for (bool more = child.Next(true); more && !SerializedProperty.EqualContents(child, end); more = child.Next(false))
            {
                var prefab = PrefabOf(child);
                if (prefab)
                    return prefab;
            }
            return null;
        }

        static GameObject PrefabOf(Object value)
        {
            var prefab = value as GameObject;
            if (!prefab && value is Component component && component)
                prefab = component.gameObject;
            return prefab && EditorUtility.IsPersistent(prefab) ? prefab.transform.root.gameObject : null;
        }

        internal static HashSet<string> IdentityScripts()
        {
            var scripts = new HashSet<string>(StringComparer.Ordinal);
            foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
            {
                if (!script)
                    continue;
                var type = script.GetClass();
                if (type != null && typeof(NetworkIdentity).IsAssignableFrom(type) &&
                    AssetDatabase.TryGetGUIDAndLocalFileIdentifier(script, out string guid, out long file))
                    scripts.Add(file + ":" + guid);
            }
            return scripts;
        }

        internal sealed class Scan
        {
            readonly HashSet<string> _scripts;
            readonly List<string> _found = new List<string>();
            readonly Dictionary<string, List<string>> _madeFrom = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            public Scan(HashSet<string> scripts) => _scripts = scripts;

            public void Add(string prefab, string text)
            {
                bool network = false;
                for (int at = text.IndexOf(GuidKey, StringComparison.Ordinal); at >= 0;
                     at = text.IndexOf(GuidKey, at + GuidKey.Length, StringComparison.Ordinal))
                {
                    int start = at + GuidKey.Length;
                    if (start + 32 > text.Length)
                        break;
                    int line = text.LastIndexOf('\n', at) + 1;
                    int file = text.LastIndexOf(FileKey, at, at - line, StringComparison.Ordinal);
                    if (file < 0)
                        continue;
                    string guid = text.Substring(start, 32);
                    int source = file - 1 - SourceKey.Length;
                    if (source >= line && string.CompareOrdinal(text, source, SourceKey, 0, SourceKey.Length) == 0)
                    {
                        if (!_madeFrom.TryGetValue(guid, out var made))
                            _madeFrom[guid] = made = new List<string>();
                        made.Add(prefab);
                        continue;
                    }
                    file += FileKey.Length;
                    int comma = text.IndexOf(',', file);
                    if (!network && comma > file && comma < at)
                        network = _scripts.Contains(text.Substring(file, comma - file) + ":" + guid);
                }
                if (network)
                    _found.Add(prefab);
            }

            public List<string> Found()
            {
                var known = new HashSet<string>(_found, StringComparer.Ordinal);
                for (int i = 0; i < _found.Count; i++)
                {
                    if (!_madeFrom.TryGetValue(_found[i], out var made))
                        continue;
                    foreach (var prefab in made)
                    {
                        if (known.Add(prefab))
                            _found.Add(prefab);
                    }
                }
                _found.Sort(StringComparer.Ordinal);
                return _found;
            }
        }
    }
}
