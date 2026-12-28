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
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.Services.Editor.Capture
{
    /// <summary>Uploads metadata for relay capture. Set <c>PURRSERVICES_BUILD_SYNC=dry-run</c> to only write it locally.</summary>
    internal sealed class BuildSync : IPreprocessBuildWithReport,
#if !UNITY_7000_0_OR_NEWER
        IProcessSceneWithReport,
#endif
        IPostBuildPlayerScriptDLLs, IPostprocessBuildWithReport
    {
        public const string Folder = "Library/PurrServices/Sync";
        public const string BaseFile = "base.json";
        public const string RequestFile = "request-base.json";
        public const string QueueFile = "prefabs.tsv";
        public const string BlobsFile = "blobs.tsv";
        public const string RawFolder = "blobs-raw";
        public const string ScenesLaterFile = "scenes-later.tsv";
        public const string CodePrefabsFile = "code-prefabs";
        public const string DryRunFolder = "Library/PurrServices/SyncDryRun";
        internal const string Hidden = "hidden-";

        internal const double SceneBudgetSeconds = 2;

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
        static readonly Dictionary<string, ProcessedScene> _processed = new Dictionary<string, ProcessedScene>(StringComparer.Ordinal);
        static readonly List<string> _processedOrder = new List<string>();
        static readonly HashSet<string> _failed = new HashSet<string>(StringComparer.Ordinal);
        static readonly List<string> _waiting = new List<string>();
        static readonly HashSet<string> _content = new HashSet<string>(StringComparer.Ordinal);
        static string[] _buildScenes;

        sealed class ProcessedScene
        {
            public string scene;
            public List<string> managers;
            public bool partial;
            public int buildIndex;
        }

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
            _processed.Clear();
            _processedOrder.Clear();
            _failed.Clear();
            _waiting.Clear();
            _content.Clear();
        }

        /// <summary>The scenes of the build about to start, in build order (see BuildSceneList).</summary>
        internal static void SetBuildScenes(string[] scenes) => _buildScenes = scenes;

        static List<string> BuildScenes()
        {
            var scenes = new List<string>();
            if (_buildScenes != null && _buildScenes.Length > 0)
            {
                scenes.AddRange(_buildScenes);
                return scenes;
            }
            foreach (var scene in EditorBuildSettings.scenes)
            {
                if (scene.enabled)
                    scenes.Add(scene.path);
            }
            return scenes;
        }

        internal static void DescribeUnseen(string[] buildScenes, bool development)
        {
            if (!Application.isBatchMode || development)
                return;
            if (!dryRun && (!PurrServicesProjectLink.isBuildLinked ||
                            BuildSyncWanted.Read(PurrServicesProjectLink.buildProjectId) == false))
                return;

            var paths = new List<string>();
            if (buildScenes != null)
                paths.AddRange(buildScenes);
            paths.AddRange(AddressableScenes());
            var describer = new SceneDescriber();
            foreach (var path in paths)
            {
                var scene = default(Scene);
                bool opened = false;
                try
                {
                    if (string.IsNullOrEmpty(path) || !File.Exists(path) || BuildSceneCache.HasFull(path))
                        continue;
                    scene = SceneManager.GetSceneByPath(path);
                    if (!scene.IsValid() || !scene.isLoaded)
                    {
                        scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                        opened = true;
                    }
                    else if (scene.isDirty)
                        continue;
                    var managers = new List<string>();
                    string json = DescribeScene(describer, scene, -1, false, managers);
                    BuildSceneCache.Keep(path, json, managers, describer.blobs, false);
                }
                catch (Exception)
                {
                }
                finally
                {
                    describer.blobs.Clear();
                    if (opened && scene.IsValid())
                    {
                        try
                        {
                            EditorSceneManager.CloseScene(scene, true);
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            }
        }

        static bool IsBundle(BuildReport report)
        {
            try
            {
                var type = typeof(BuildSummary).GetProperty("buildType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return type?.GetValue(report.summary)?.ToString() == "AssetBundle";
            }
            catch (Exception)
            {
                return false;
            }
        }

        static string BuildOf(BuildReport report)
        {
            try
            {
                return report.summary.guid.ToString().ToLowerInvariant();
            }
            catch (Exception)
            {
                return "";
            }
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            Reset();
            try
            {
                bool development = (report.summary.options & BuildOptions.Development) != 0;
                bool linked = PurrServicesProjectLink.isBuildLinked || dryRun;
                bool wanted = dryRun || BuildSyncWanted.Read(PurrServicesProjectLink.buildProjectId) != false;
                if (linked && !development)
                    BuildSyncWanted.Ask();
                // Development builds of a linked project still cache scene identities: Unity may not process those
                // scenes again for the next release build.
                BuildSceneCache.Begin(linked && wanted, !development);
                if (development || !linked || !wanted)
                    return;
                BuildAssemblies.Unstage();
                _describer = new SceneDescriber();
                _scenes = new PartJson().BeginArray();
                _managers = new PartJson().BeginArray();
                _sceneTime = new Stopwatch();
            }
            catch (Exception e)
            {
                Reset();
                BuildSyncReport.Send("preprocess", BuildOf(report), e);
            }
        }

#if !UNITY_7000_0_OR_NEWER
        public void OnProcessScene(Scene scene, BuildReport report)
        {
            if (report == null || IsBundle(report))
            {
                BuildSceneCache.DescribeForContent(scene);
                return;
            }
            if (_describer == null || _sceneTime == null)
            {
                BuildSceneCache.Describe(scene);
                return;
            }
            bool later = !Application.isBatchMode && _sceneTime.Elapsed.TotalSeconds >= SceneBudgetSeconds;
            _sceneTime.Start();
            try
            {
                var managers = new List<string>();
                string json = DescribeScene(_describer, scene, -1, later, managers);
                if (!_processed.ContainsKey(scene.path))
                    _processedOrder.Add(scene.path);
                _processed[scene.path] = new ProcessedScene
                {
                    scene = json, managers = managers, partial = later, buildIndex = scene.buildIndex
                };
                _failed.Remove(scene.path);
                BuildSceneCache.Keep(scene.path, json, managers, _describer.blobs, later);
            }
            catch (Exception e)
            {
                _scenesSkipped++;
                _failed.Add(scene.path);
                BuildSyncReport.Send("scene", BuildOf(report), e);
            }
            finally
            {
                _sceneTime.Stop();
            }
        }
#endif

        public void OnPostBuildPlayerScriptDLLs(BuildReport report)
        {
            if (_describer == null)
                return;
            var watch = Stopwatch.StartNew();
            try
            {
                BuildAssemblies.Stage();
            }
            catch (Exception e)
            {
                BuildSyncReport.Send("stage", BuildOf(report), e);
            }
            _stageMs = watch.ElapsedMilliseconds;
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            try
            {
                BuildSyncWanted.Collect(Application.isBatchMode);
                BuildSceneCache.End();
                var buildScenes = BuildScenes();
                _buildScenes = null;
                if (_describer == null)
                    return;
                if (!dryRun && BuildSyncWanted.Read(PurrServicesProjectLink.buildProjectId) == false)
                    return;
                AddScenes(buildScenes);
                Write(report);
                BuildSyncWorker.Kick(Application.isBatchMode);
            }
            catch (Exception e)
            {
                BuildSyncReport.Send("write", BuildOf(report), e);
            }
            finally
            {
                _buildScenes = null;
                BuildAssemblies.Unstage();
                Reset();
            }
        }

        static void AddScenes(IReadOnlyList<string> paths)
        {
            var listed = new HashSet<string>(paths, StringComparer.Ordinal);
            for (int index = 0; index < paths.Count; index++)
                AddScene(paths[index], index);
            foreach (var path in _processedOrder)
            {
                if (!listed.Contains(path))
                    AddScene(path, _processed[path].buildIndex);
            }
            foreach (var content in BuildSceneCache.ContentScenes())
            {
                if (listed.Contains(content.path) || _processed.ContainsKey(content.path))
                    continue;
                _content.Add(content.path);
                _scenesLater.Append(-1).Append('\t').Append(content.path).Append('\t').Append(content.key).Append('\n');
            }
        }

        static void AddScene(string path, int index)
        {
            try
            {
                if (_processed.TryGetValue(path, out var processed))
                {
                    _scenes.RawValue(BuildSceneCache.WithIndex(processed.scene, index) ?? processed.scene);
                    foreach (var manager in processed.managers)
                        _managers.RawValue(manager);
                    if (processed.partial)
                        _scenesLater.Append(index).Append('\t').Append(path).Append('\n');
                    return;
                }
                if (_failed.Contains(path))
                    return;
                if (!BuildSceneCache.TryRead(path, index, out var entry))
                {
                    _scenesLater.Append(index).Append('\t').Append(path).Append('\n');
                    _waiting.Add(path);
                    return;
                }
                _scenes.RawValue(entry.scene);
                foreach (var manager in entry.managers)
                    _managers.RawValue(manager);
                foreach (var blob in entry.blobs)
                    _describer.blobs[blob.hash] = (blob.kind, blob.data);
                if (entry.partial)
                    _scenesLater.Append(index).Append('\t').Append(path).Append('\n');
            }
            catch (Exception)
            {
                _scenesSkipped++;
            }
        }

        /// <param name="index">The scene's build index, or -1 when it is given one later.</param>
        /// <param name="managers">Receives a description of each NetworkManager in the scene; may be null.</param>
        internal static string DescribeScene(SceneDescriber describer, Scene scene, int index, bool identitiesOnly,
            List<string> managers)
        {
            var roots = scene.GetRootGameObjects();

            var found = new List<string>();
            foreach (var root in roots)
            {
                foreach (var manager in root.GetComponentsInChildren<NetworkManager>(true))
                    found.Add(ManagerJson(manager, "scene", scene.path));
            }

            var order = new IdentityOrder();
            try
            {
                _identities.Clear();
                SceneObjectsModule.GetSceneIdentities(scene, _identities);
                for (int i = 0; i < _identities.Count; i++)
                {
                    if (_identities[i])
                        order.net[_identities[i]] = i;
                }
            }
            catch (Exception)
            {
                order.net.Clear();
            }
            finally
            {
                _identities.Clear();
            }

            try
            {
                // PurrDiction numbers scene objects over PurrSceneInfo's root order when there is one.
                List<GameObject> ordered = null;
                foreach (var root in roots)
                {
                    if (root.TryGetComponent<PurrSceneInfo>(out var info) && info.rootGameObjects != null)
                    {
                        ordered = info.rootGameObjects;
                        break;
                    }
                }
                foreach (var root in ordered ?? new List<GameObject>(roots))
                {
                    if (root && root.scene.handle == scene.handle)
                        SceneDescriber.AddSideOrder(root, order);
                }
            }
            catch (Exception)
            {
                order.side.Clear();
            }

            var json = new PartJson();
            describer.ResetCount();
            describer.identitiesOnly = identitiesOnly;
            describer.skipEditorOnly = true;
            try
            {
                json.BeginObject().Prop("index", index).Prop("path", scene.path).Prop("name", scene.name);
                if (identitiesOnly)
                    json.Prop("collidersLater", true);
                json.Key("roots").BeginArray();
                foreach (var root in roots)
                    describer.Describe(json, root, order, false);
                json.EndArray();
                if (describer.truncated)
                    json.Prop("truncated", true);
                describer.WriteControllers(json);
                json.EndObject();
            }
            finally
            {
                describer.identitiesOnly = false;
                describer.skipEditorOnly = false;
            }

            managers?.AddRange(found);
            return json.ToString();
        }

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

        internal static string CreateFolder(string root, string build)
        {
            string folder = Path.Combine(LongPath.Of(root), build);
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.CreateDirectory(Path.Combine(folder, RawFolder));
            return folder;
        }

        static void Write(BuildReport report)
        {
            var watch = Stopwatch.StartNew();
            string build = report.summary.guid.ToString().ToLowerInvariant();
            var summary = report.summary;
            BuildSyncWorker.Restart(build);
            string folder = CreateFolder(Folder, build);

            var blobs = new StringBuilder();
            var queue = new StringBuilder();
            var lists = PrefabLists(queue, build);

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
            var engineNames = new HashSet<string>(StringComparer.Ordinal);
            bool registers = BuildAssemblies.Describe(summary.platform, assemblies, assemblyFacts,
                (hash, data) => KeepRaw(folder, blobs, hash, "assembly", data), engineNames);
            assemblies.EndArray();
            assemblyFacts.EndObject();

            var engine = new PartJson().BeginArray();
            BuildAssemblies.DescribeEngine(engineNames, engine, (hash, data) => KeepRaw(folder, blobs, hash, "engine", data));
            engine.EndArray();

            var networkAssetControllers = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var networkAssets = NetworkAssetLists(networkAssetControllers);

            foreach (var blob in _describer.blobs)
                KeepRaw(folder, blobs, blob.Key, blob.Value.kind, blob.Value.data);
            _describer.blobs.Clear();

            var addressableScenes = new PartJson().BeginArray();
            foreach (var path in AddressableScenes())
            {
                addressableScenes.Value(path);
                if (_content.Remove(path))
                    continue;
                _scenesLater.Append(-1).Append('\t').Append(path).Append('\n');
            }
            addressableScenes.EndArray();

            var scenesLater = new PartJson().BeginArray();
            foreach (var path in _waiting)
                scenesLater.Value(path);
            foreach (var path in _content)
                scenesLater.Value(path);
            scenesLater.EndArray();

            var group = BuildPipeline.GetBuildTargetGroup(summary.platform);
            var named = NamedBuildTarget.FromBuildTargetGroup(group);
            string netcode = global::PurrNet.Utils.PurrMetadata.version;
            var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(BuildSync).Assembly);
            var manifest = new PartJson().BeginObject()
                .Prop("format", "purrbuild").Prop("version", 7)
                .Prop("build", build)
                .Prop("project", PurrServicesProjectLink.buildProjectId)
                .Prop("game", Application.productName).Prop("gameVersion", Application.version)
                .Prop("unity", Application.unityVersion)
                .Prop("netcode", netcode)
                .Prop("purrservices", package != null ? package.version : "")
                .Prop("platform", summary.platform.ToString())
                .Prop("namesBuild", true)
                .Prop("backend", PlayerSettings.GetScriptingBackend(named).ToString())
                .Prop("defines", PlayerSettings.GetScriptingDefineSymbols(named))
                .Prop("createdUtc", DateTime.UtcNow.ToString("o"))
                .Prop("scenesSkipped", _scenesSkipped)
                .Raw("managers", _managers.EndArray().ToString())
                .Raw("rules", rules.ToString())
                .Raw("prefabLists", lists.ToString())
                .Raw("scenes", _scenes.EndArray().ToString())
                .Raw("scenesLater", scenesLater.ToString())
                .Raw("addressableScenes", addressableScenes.ToString())
                .Raw("assemblies", assemblies.ToString())
                .Raw("assemblyFacts", assemblyFacts.ToString())
                .Raw("engine", engine.ToString())
                .Raw("networkAssets", networkAssets.ToString())
                .Raw("animatorControllers", ControllersJson(networkAssetControllers))
                .Raw("timing", new PartJson().BeginObject()
                    .Prop("scenesMs", BuildSceneCache.describeMs + (long)_sceneTime.Elapsed.TotalMilliseconds)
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
            if (registers)
                File.WriteAllText(Path.Combine(folder, CodePrefabsFile), "");
            File.WriteAllText(Path.Combine(folder, RequestFile), request.ToString());
            // Must be written last: folders without it are treated as unfinished.
            File.WriteAllText(Path.Combine(folder, BaseFile), manifest.ToString());
        }

        static PartJson NetworkAssetLists(IDictionary<string, string> controllers)
        {
            var json = new PartJson().BeginArray();
            foreach (var guid in AssetDatabase.FindAssets("t:NetworkAssets"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                var registry = AssetDatabase.LoadAssetAtPath<NetworkAssets>(path);
                if (!registry)
                    continue;
                var types = new List<string>();
                var typeIndex = new Dictionary<Type, int>();
                var entries = new PartJson().BeginArray();
                for (int id = 0; id < registry.count; id++)
                {
                    if (!registry.TryGetAsset(id, out var asset) || !asset)
                        continue;
                    var type = asset.GetType();
                    if (!typeIndex.TryGetValue(type, out int t))
                    {
                        t = types.Count;
                        typeIndex[type] = t;
                        types.Add(type.FullName + ", " + type.Assembly.GetName().Name);
                    }
                    entries.BeginObject().Prop("id", id).Prop("t", t).Prop("n", asset.name);
                    if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string assetGuid, out long localId))
                        entries.Prop("g", assetGuid).Prop("f", localId);
                    NetworkController(entries, asset, controllers);
                    entries.EndObject();
                }
                entries.EndArray();
                var typeList = new PartJson().BeginArray();
                foreach (var type in types)
                    typeList.Value(type);
                typeList.EndArray();
                json.BeginObject().Prop("path", path).Prop("guid", guid).Prop("count", registry.count)
                    .Raw("types", typeList.ToString()).Raw("entries", entries.ToString()).EndObject();
            }
            return json.EndArray();
        }

        // A controller NetworkAnimator can switch to at runtime (SetRuntimeAnimatorController sends its asset id):
        // "c" names the AnimatorController it resolves to, described once in the manifest's "animatorControllers".
        static void NetworkController(PartJson entry, UnityEngine.Object asset, IDictionary<string, string> controllers)
        {
#if PURRSERVICES_ANIMATION
            if (!(asset is RuntimeAnimatorController runtime))
                return;
            try
            {
                var controller = RigDescriber.Resolve(runtime);
                string key = RigDescriber.AssetKey(controller);
                if (key == null)
                    return;
                entry.Prop("c", key);
                if (!controllers.ContainsKey(key))
                    controllers[key] = RigDescriber.Controller(controller);
            }
            catch (Exception)
            {
            }
#endif
        }

        static string ControllersJson(IDictionary<string, string> controllers)
        {
            var json = new PartJson().BeginObject();
            foreach (var pair in controllers)
                json.Raw(pair.Key, pair.Value);
            return json.EndObject().ToString();
        }

        static PartJson PrefabLists(StringBuilder queue, string build)
        {
            var lists = new PartJson().BeginArray();
            var queued = new HashSet<string>();

            void Queue(string guid)
            {
                if (string.IsNullOrEmpty(guid) || !queued.Add(guid))
                    return;
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(path))
                    queue.Append(guid).Append('\t').Append(Fingerprint(path, build)).Append('\t').Append(path).Append('\n');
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

                    lists.BeginObject().Prop("kind", kind).Prop("path", listPath).Prop("guid", listGuid).Key("entries").BeginArray();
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

            string GuidOrPrefab(SerializedProperty entry)
            {
                string guid = entry.FindPropertyRelative("guid")?.stringValue;
                if (!string.IsNullOrEmpty(guid))
                    return guid;
                var prefab = entry.FindPropertyRelative("prefab")?.objectReferenceValue;
                return prefab ? AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(prefab)) : null;
            }

            AddLists("t:NetworkPrefabs", "prefabs", "prefabs", GuidOrPrefab, "linkedNetworkPrefabs");

            // PurrDiction: a predicted spawn's prefab id is its index in the PredictionManager's list.
            AddLists("t:PredictedPrefabs", "predicted", "prefabs", GuidOrPrefab, "linkedPredictedPrefabs");

            AddLists("t:AddressableNetworkPrefabs", "addressable", "_entries",
                entry => entry.FindPropertyRelative("asset")?.FindPropertyRelative("m_AssetGUID")?.stringValue,
                "linkedAddressablePrefabs");

            CodePrefabs.AddProviders(lists, Queue);

            return lists.EndArray();
        }

        internal static string Fingerprint(string path, string build)
        {
            bool there = File.Exists(path) && AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(GameObject);
            return SceneDescriber.Version + ":" + (there ? AssetDatabase.GetAssetDependencyHash(path).ToString() : Hidden + build);
        }

        static List<string> AddressableScenes()
        {
            var found = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                var type = Type.GetType("UnityEditor.AddressableAssets.Settings.AddressableAssetSettings, Unity.Addressables.Editor");
                if (type == null)
                    return new List<string>();
                var groupsOf = type.GetProperty("groups", BindingFlags.Public | BindingFlags.Instance);
                foreach (var settingsGuid in AssetDatabase.FindAssets("t:" + type.Name))
                {
                    var settings = AssetDatabase.LoadAssetAtPath(AssetDatabase.GUIDToAssetPath(settingsGuid), type);
                    if (!settings || !(groupsOf?.GetValue(settings) is IEnumerable groups))
                        continue;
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
                }
                foreach (var scene in EditorBuildSettings.scenes)
                    found.Remove(scene.path);
            }
            catch (Exception)
            {
            }
            return new List<string>(found);
        }

        internal static void KeepRaw(string folder, StringBuilder blobs, string hash, string kind, byte[] data)
        {
            File.WriteAllBytes(Path.Combine(folder, RawFolder, hash), data);
            blobs.Append(hash).Append('\t').Append(kind).Append('\t').Append(data.Length).Append('\n');
        }
    }

    /// <summary>Tells BuildSync the build's scene list: Unity only gives scenes in the build settings an index.</summary>
    internal sealed class BuildSceneList : BuildPlayerProcessor
    {
        public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
        {
            try
            {
                BuildSync.SetBuildScenes(buildPlayerContext.BuildPlayerOptions.scenes);
            }
            catch (Exception)
            {
            }
            try
            {
                var options = buildPlayerContext.BuildPlayerOptions;
                BuildSync.DescribeUnseen(options.scenes, (options.options & BuildOptions.Development) != 0);
            }
            catch (Exception)
            {
            }
        }
    }
}
