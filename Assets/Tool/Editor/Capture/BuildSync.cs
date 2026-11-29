using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using PurrNet.Modules;
using PurrNet.Services.Capture;
using PurrNet.Transports;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.Services.Editor.Capture
{
    /// <summary>
    /// Notes what a release build is, so the traffic its players send through the PurrTransport relay can be read
    /// later: which build it is, its script assemblies (what every network message looks like), its network prefab
    /// lists, and the network objects and colliders of its scenes.
    /// <para>
    /// The build itself is not slowed down: no prefab is loaded, nothing is compressed and the network is not
    /// touched. Scenes are described as they are built, for two seconds at most over the whole build. Everything
    /// else (describing prefabs, compressing, sending) is <see cref="BuildSyncWorker"/>'s, after the build.
    /// </para>
    /// <para>
    /// It only does anything for a build that is not a development build, of a project linked to a PurrNet project.
    /// Whether the project wants it is the website's answer when the sync is sent. Nothing here can fail a build:
    /// whatever goes wrong, the build goes on without it.
    /// </para>
    /// <para>
    /// With the environment variable <c>PURRSERVICES_BUILD_SYNC</c> set to <c>dry-run</c>, a build of any project
    /// (linked or not) is described in full and nothing is sent: what would have been sent, and what it cost, is left
    /// in <see cref="DryRunFolder"/>.
    /// </para>
    /// </summary>
    internal sealed class BuildSync : IPreprocessBuildWithReport, IProcessSceneWithReport, IPostBuildPlayerScriptDLLs,
        IPostprocessBuildWithReport
    {
        public const string Folder = "Library/PurrServices/Sync";
        public const string BaseFile = "base.json";
        public const string RequestFile = "request-base.json";
        public const string QueueFile = "prefabs.tsv";
        public const string BlobsFile = "blobs.tsv";
        public const string RawFolder = "blobs-raw";
        public const string ScenesLaterFile = "scenes-later.tsv";
        public const string DryRunFolder = "Library/PurrServices/SyncDryRun";

        /// <summary>
        /// Time the build may spend on colliders and meshes. Past it a scene's network objects are still described
        /// (they are what its traffic names, and cheap), and its colliders are described after the build.
        /// </summary>
        const double SceneBudgetSeconds = 2;

        internal static bool dryRun =>
            string.Equals(Environment.GetEnvironmentVariable("PURRSERVICES_BUILD_SYNC"), "dry-run", StringComparison.OrdinalIgnoreCase);

        static SceneDescriber _describer;
        static PartJson _scenes;
        static PartJson _managers;
        static Stopwatch _sceneTime;
        static int _scenesSkipped;
        static long _stageMs = -1;
        static readonly StringBuilder _scenesLater = new StringBuilder();
        static readonly List<NetworkIdentity> _identities = new List<NetworkIdentity>();

        public int callbackOrder => 32000;

        static void Reset()
        {
            _describer = null;
            _scenes = null;
            _managers = null;
            _sceneTime = null;
            _scenesSkipped = 0;
            _stageMs = -1;
            _scenesLater.Clear();
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            Reset();
            try
            {
                if ((report.summary.options & BuildOptions.Development) != 0)
                    return;
                if (!PurrServicesProjectLink.isBuildLinked && !dryRun)
                    return;
                BuildAssemblies.Unstage();
                _describer = new SceneDescriber();
                _scenes = new PartJson().BeginArray();
                _managers = new PartJson().BeginArray();
                _sceneTime = new Stopwatch();
            }
            catch (Exception)
            {
                Reset();
            }
        }

        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null || _describer == null)
                return;
            bool later = _sceneTime.Elapsed.TotalSeconds >= SceneBudgetSeconds;
            _sceneTime.Start();
            try
            {
                AddScene(scene, later);
                if (later)
                    _scenesLater.Append(scene.buildIndex).Append('\t').Append(scene.path).Append('\n');
            }
            catch (Exception)
            {
                _scenesSkipped++;
            }
            finally
            {
                _sceneTime.Stop();
            }
        }

        /// <summary>The player's script assemblies exist only during the build: they are copied now.</summary>
        public void OnPostBuildPlayerScriptDLLs(BuildReport report)
        {
            if (_describer == null)
                return;
            var watch = Stopwatch.StartNew();
            try
            {
                BuildAssemblies.Stage();
            }
            catch (Exception)
            {
            }
            _stageMs = watch.ElapsedMilliseconds;
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            if (_describer == null)
                return;
            try
            {
                Write(report);
                BuildSyncWorker.Kick(Application.isBatchMode);
            }
            catch (Exception)
            {
            }
            finally
            {
                BuildAssemblies.Unstage();
                Reset();
            }
        }

        static void AddScene(Scene scene, bool identitiesOnly)
        {
            _scenes.RawValue(DescribeScene(_describer, scene, identitiesOnly, _managers));
        }

        /// <summary>
        /// One scene as JSON: its network objects in the order the game numbers them and, unless
        /// <paramref name="identitiesOnly"/>, its colliders. The network managers it holds are added to
        /// <paramref name="managers"/> once the whole scene was described, so a scene that fails leaves nothing half
        /// written.
        /// </summary>
        internal static string DescribeScene(SceneDescriber describer, Scene scene, bool identitiesOnly, PartJson managers)
        {
            var roots = scene.GetRootGameObjects();

            var found = new List<string>();
            foreach (var root in roots)
            {
                foreach (var manager in root.GetComponentsInChildren<NetworkManager>(true))
                    found.Add(ManagerJson(manager, "scene", scene.path));
            }

            // The order the game itself numbers a scene's identities in.
            var order = new Dictionary<NetworkIdentity, int>();
            try
            {
                _identities.Clear();
                SceneObjectsModule.GetSceneIdentities(scene, _identities);
                for (int i = 0; i < _identities.Count; i++)
                {
                    if (_identities[i])
                        order[_identities[i]] = i;
                }
            }
            catch (Exception)
            {
                order.Clear();
            }
            finally
            {
                _identities.Clear();
            }

            var json = new PartJson();
            describer.ResetCount();
            describer.identitiesOnly = identitiesOnly;
            describer.skipEditorOnly = true;
            try
            {
                json.BeginObject().Prop("index", scene.buildIndex).Prop("path", scene.path).Prop("name", scene.name);
                if (identitiesOnly)
                    json.Prop("collidersLater", true);
                json.Key("roots").BeginArray();
                foreach (var root in roots)
                    describer.Describe(json, root, order, false);
                json.EndArray();
                if (describer.truncated)
                    json.Prop("truncated", true);
                json.EndObject();
            }
            finally
            {
                describer.identitiesOnly = false;
                describer.skipEditorOnly = false;
            }

            if (managers != null)
            {
                foreach (var manager in found)
                    managers.RawValue(manager);
            }
            return json.ToString();
        }

        /// <summary>A network manager's settings: what it ticks at, its fields and its transports.</summary>
        internal static string ManagerJson(NetworkManager manager, string where, string path)
        {
            var json = new PartJson().BeginObject().Prop(where, path).Prop("name", manager.name)
                .Prop("tickRate", manager.tickRate)
                .Raw("fields", EditorJsonUtility.ToJson(manager));
            json.Key("transports").BeginArray();
            foreach (var transport in manager.GetComponentsInChildren<GenericTransport>(true))
                json.Value(transport.GetType().FullName);
            return json.EndArray().EndObject().ToString();
        }

        /// <summary>Writes what the build is to the sync folder, for the worker to finish and send.</summary>
        static void Write(BuildReport report)
        {
            var watch = Stopwatch.StartNew();
            string build = report.summary.guid.ToString().ToLowerInvariant();
            var summary = report.summary;
            string folder = Path.Combine(Folder, build);
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.CreateDirectory(Path.Combine(folder, RawFolder));

            var blobs = new StringBuilder();
            var queue = new StringBuilder();
            var lists = PrefabLists(queue);

            var rules = new PartJson().BeginArray();
            foreach (var guid in AssetDatabase.FindAssets("t:NetworkRules"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var asset = AssetDatabase.LoadAssetAtPath<NetworkRules>(path);
                if (asset)
                    rules.BeginObject().Prop("path", path).Raw("fields", EditorJsonUtility.ToJson(asset)).EndObject();
            }
            rules.EndArray();

            var assemblies = new PartJson().BeginArray();
            var assemblyFacts = new PartJson().BeginObject();
            BuildAssemblies.Describe(summary.platform, assemblies, assemblyFacts,
                (hash, data) => KeepRaw(folder, blobs, hash, "assembly", data));
            assemblies.EndArray();
            assemblyFacts.EndObject();

            // Collision meshes and terrain heights of the build's scenes.
            foreach (var blob in _describer.blobs)
                KeepRaw(folder, blobs, blob.Key, blob.Value.kind, blob.Value.data);
            _describer.blobs.Clear();

            // Scenes loaded through Addressables are not part of the player build: none of them went through
            // OnProcessScene. They are described in full after the build, like scenes past the time budget.
            var addressableScenes = new PartJson().BeginArray();
            foreach (var path in AddressableScenes())
            {
                addressableScenes.Value(path);
                _scenesLater.Append(-1).Append('\t').Append(path).Append('\n');
            }
            addressableScenes.EndArray();

            var group = BuildPipeline.GetBuildTargetGroup(summary.platform);
            var named = NamedBuildTarget.FromBuildTargetGroup(group);
            string netcode = PurrNet.Utils.PurrMetadata.version;
            var manifest = new PartJson().BeginObject()
                .Prop("format", "purrbuild").Prop("version", 3)
                .Prop("build", build)
                .Prop("project", PurrServicesProjectLink.buildProjectId)
                .Prop("game", Application.productName).Prop("gameVersion", Application.version)
                .Prop("unity", Application.unityVersion)
                .Prop("netcode", netcode)
                .Prop("platform", summary.platform.ToString())
                .Prop("backend", PlayerSettings.GetScriptingBackend(named).ToString())
                .Prop("defines", PlayerSettings.GetScriptingDefineSymbols(named))
                .Prop("createdUtc", DateTime.UtcNow.ToString("o"))
                .Prop("scenesSkipped", _scenesSkipped)
                .Raw("managers", _managers.EndArray().ToString())
                .Raw("rules", rules.ToString())
                .Raw("prefabLists", lists.ToString())
                .Raw("scenes", _scenes.EndArray().ToString())
                .Raw("addressableScenes", addressableScenes.ToString())
                .Raw("assemblies", assemblies.ToString())
                .Raw("assemblyFacts", assemblyFacts.ToString())
                .Raw("timing", new PartJson().BeginObject()
                    .Prop("scenesMs", (long)_sceneTime.Elapsed.TotalMilliseconds)
                    .Prop("stageMs", _stageMs)
                    .Prop("writeMs", watch.ElapsedMilliseconds)
                    .EndObject().ToString())
                .EndObject();

            var request = new PartJson().BeginObject()
                .Prop("build", build)
                .Prop("netcode", netcode)
                .Prop("unity", Application.unityVersion)
                .Prop("gameVersion", Application.version)
                .Prop("platform", summary.platform.ToString())
                .EndObject();

            File.WriteAllText(Path.Combine(folder, BlobsFile), blobs.ToString());
            File.WriteAllText(Path.Combine(folder, QueueFile), queue.ToString());
            File.WriteAllText(Path.Combine(folder, ScenesLaterFile), _scenesLater.ToString());
            File.WriteAllText(Path.Combine(folder, RequestFile), request.ToString());
            // Written last: a folder without it was not finished and is thrown away.
            File.WriteAllText(Path.Combine(folder, BaseFile), manifest.ToString());
        }

        /// <summary>
        /// The project's network prefab lists, read through their serialized fields so that no prefab is loaded:
        /// each list with its entries in order, by asset GUID, and the lists it links to. That order is what the game
        /// numbers prefabs by. Every prefab also goes into <paramref name="queue"/> with its path and a fingerprint
        /// that changes when the prefab or anything it depends on does; the worker describes them later.
        /// </summary>
        static PartJson PrefabLists(StringBuilder queue)
        {
            var lists = new PartJson().BeginArray();
            var queued = new HashSet<string>();

            void Queue(string guid)
            {
                if (string.IsNullOrEmpty(guid) || !queued.Add(guid))
                    return;
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    return;
                queue.Append(guid).Append('\t').Append(AssetDatabase.GetAssetDependencyHash(path).ToString())
                    .Append('\t').Append(path).Append('\n');
            }

            void AddLists(string filter, string kind, string array, Func<SerializedProperty, string> guidOf, string links)
            {
                foreach (var listGuid in AssetDatabase.FindAssets(filter))
                {
                    string listPath = AssetDatabase.GUIDToAssetPath(listGuid);
                    var asset = AssetDatabase.LoadMainAssetAtPath(listPath);
                    if (!asset)
                        continue;
                    var serialized = new SerializedObject(asset);
                    var entries = serialized.FindProperty(array);
                    if (entries == null || !entries.isArray)
                        continue;

                    lists.BeginObject().Prop("kind", kind).Prop("path", listPath).Key("entries").BeginArray();
                    for (int i = 0; i < entries.arraySize; i++)
                    {
                        string guid = guidOf(entries.GetArrayElementAtIndex(i));
                        lists.Value(guid ?? "");
                        Queue(guid);
                    }
                    lists.EndArray().Key("linked").BeginArray();
                    var linked = serialized.FindProperty(links);
                    if (linked != null && linked.isArray)
                    {
                        for (int i = 0; i < linked.arraySize; i++)
                        {
                            var link = linked.GetArrayElementAtIndex(i).objectReferenceValue;
                            if (link)
                                lists.Value(AssetDatabase.GetAssetPath(link));
                        }
                    }
                    lists.EndArray().EndObject();
                }
            }

            AddLists("t:NetworkPrefabs", "prefabs", "prefabs", entry =>
            {
                string guid = entry.FindPropertyRelative("guid")?.stringValue;
                if (!string.IsNullOrEmpty(guid))
                    return guid;
                // A list written before entries kept their GUID: ask the reference where it points.
                var prefab = entry.FindPropertyRelative("prefab")?.objectReferenceValue;
                return prefab ? AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(prefab)) : null;
            }, "linkedNetworkPrefabs");

            // Lists whose prefabs are loaded through Addressables. The type only exists in projects that have
            // Addressables; without it nothing is found.
            AddLists("t:AddressableNetworkPrefabs", "addressable", "_entries",
                entry => entry.FindPropertyRelative("asset")?.FindPropertyRelative("m_AssetGUID")?.stringValue,
                "linkedAddressablePrefabs");

            return lists.EndArray();
        }

        /// <summary>
        /// The scenes the project's Addressables groups hold, minus those in the build list. Read through reflection:
        /// Addressables is optional, and without it there are none. A group's folder entry counts every scene below it.
        /// </summary>
        static List<string> AddressableScenes()
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                var holder = Type.GetType("UnityEditor.AddressableAssets.AddressableAssetSettingsDefaultObject, Unity.Addressables.Editor");
                var settings = holder?.GetProperty("Settings", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (settings == null || !(settings.GetType().GetProperty("groups")?.GetValue(settings) is IEnumerable groups))
                    return new List<string>();
                foreach (var group in groups)
                {
                    if (group == null || !(group.GetType().GetProperty("entries")?.GetValue(group) is IEnumerable entries))
                        continue;
                    foreach (var entry in entries)
                    {
                        if (!(entry?.GetType().GetProperty("AssetPath")?.GetValue(entry) is string path) || string.IsNullOrEmpty(path))
                            continue;
                        if (path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                            found.Add(path);
                        else if (AssetDatabase.IsValidFolder(path))
                        {
                            foreach (var guid in AssetDatabase.FindAssets("t:Scene", new[] { path }))
                                found.Add(AssetDatabase.GUIDToAssetPath(guid));
                        }
                    }
                }
                foreach (var scene in EditorBuildSettings.scenes)
                    found.Remove(scene.path);
            }
            catch (Exception)
            {
            }
            return new List<string>(found);
        }

        /// <summary>Puts a blob's bytes in the folder as they are; the worker compresses them after the build.</summary>
        static void KeepRaw(string folder, StringBuilder blobs, string hash, string kind, byte[] data)
        {
            File.WriteAllBytes(Path.Combine(folder, RawFolder, hash), data);
            blobs.Append(hash).Append('\t').Append(kind).Append('\t').Append(data.Length).Append('\n');
        }
    }
}
