using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using PurrNet.Services.Capture;
using PurrNet.Transports;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.Services.Editor.Capture
{
    /// <summary>Sends build data to PurrServices in the background after a build.</summary>
    public static class BuildSyncWorker
    {
        const string Route = "/api/services/capture/builds";
        const string CacheFile = "Library/PurrServices/prefab-cache.tsv";
        const string DoneFile = "done.tsv";
        const string SyncedFile = "synced";
        const string PackedFolder = "blobs";
        const string ManifestFile = "manifest.json.gz";
        const string ScenesDoneFile = "scenes-done.tsv";
        const string ManagerPrefabsFile = "manager-prefabs.json";
        const string SceneManagersFile = "scene-managers.txt";
        const string ReportFile = "report.json";
        const int DryRunTimeoutMs = 4 * 60 * 60 * 1000;
        const int MaxAgeDays = 14;
        const int AskTimeoutMs = 15000;
        const int RequestTimeoutMs = 120000;
        const int BatchTimeoutMs = 60000;
        const int BatchReportMs = 3000;
        const double BatchDescribeSeconds = 20;
        const double ForegroundSeconds = 3;
        const string Waiting = "network prefabs and scenes (continues while Unity is in the background)";
        const int UnloadEvery = 64;
        const long UnloadAfterBytes = 256L * 1024 * 1024;
        const int DescribeChunk = 150;
        const int MaxBlobsPerRound = 3000;
        const int MaxKnownPerRound = 3000;

        enum Outcome
        {
            Ok,
            Gone,
            Retry,
            Offline
        }

        struct Prefab
        {
            public string guid, fingerprint, path;
        }

        static IEnumerator _running;
        static SyncRequest _request;
        static readonly List<SyncRequest> _uploads = new List<SyncRequest>();
        static int _progress = -1;
        static Outcome _outcome;
        static string _build;
        static bool _knownLeft;
        static Dictionary<string, (string fingerprint, string blob)> _cache;
        static readonly HashSet<string> _held = new HashSet<string>();
        static readonly HashSet<string> _forgotten = new HashSet<string>();
        static readonly HashSet<string> _seen = new HashSet<string>();
        static readonly SceneDescriber _describer = new SceneDescriber();
        static readonly Stopwatch _foreground = new Stopwatch();
        static long _memoryAfterUnload;

        [InitializeOnLoadMethod]
        static void OnLoad()
        {
            if (!Application.isBatchMode)
                EditorApplication.delayCall += Loaded;
        }

        static void Loaded()
        {
            BuildSyncWanted.Refresh();
            Kick(false);
        }

        /// <summary>For build machines, run after the build: <c>-executeMethod PurrNet.Services.Editor.Capture.BuildSyncWorker.SyncPending</c>.</summary>
        public static void SyncPending() => Kick(true);

        internal static void Kick(bool wait)
        {
            try
            {
                Start(wait);
            }
            catch (Exception e)
            {
                BuildSyncReport.Send("worker", _build, e);
                Stop();
            }
        }

        static void Start(bool wait)
        {
            if (_running != null || (!BuildSync.dryRun && Application.internetReachability == NetworkReachability.NotReachable))
                return;
            var pending = Pending();
            if (pending.Count == 0)
                return;

            foreach (var folder in pending)
                _seen.Add(folder);
            _build = null;
            _running = Run(pending);
            if (wait)
            {
                var watch = Stopwatch.StartNew();
                long limit = BuildSync.dryRun ? DryRunTimeoutMs : BatchTimeoutMs;
                bool more = true;
                try
                {
                    while ((more = _running.MoveNext()) && watch.ElapsedMilliseconds < limit)
                        Thread.Sleep(5);
                }
                catch (Exception e)
                {
                    more = false;
                    BuildSyncReport.Send("worker", _build, e);
                }
                if (more && _outcome != Outcome.Offline)
                    BuildSyncReport.Send("batch_timeout", _build, "not finished within " + limit / 1000 + " s");
                Stop();
                BuildSyncReport.Flush(BatchReportMs);
            }
            else
                EditorApplication.update += Step;
        }

        static void Step()
        {
            try
            {
                bool more = false;
                try
                {
                    more = _running != null && _running.MoveNext();
                }
                catch (Exception e)
                {
                    BuildSyncReport.Send("worker", _build, e);
                }
                if (more)
                    return;
                Stop();
                foreach (var folder in Pending())
                {
                    if (!_seen.Contains(folder))
                    {
                        Kick(false);
                        break;
                    }
                }
            }
            catch (Exception)
            {
                Stop();
            }
        }

        static void Stop()
        {
            try
            {
                EditorApplication.update -= Step;
                _running = null;
                _request?.Abort();
                _request = null;
                AbortUploads();
                if (_progress >= 0)
                {
                    int progress = _progress;
                    _progress = -1;
                    if (Progress.Exists(progress))
                        Progress.Remove(progress);
                }
            }
            catch (Exception)
            {
            }
        }

        static List<string> Pending()
        {
            var pending = new List<string>();
            try
            {
                if (!Directory.Exists(BuildSync.Folder))
                    return pending;
                foreach (var folder in Directory.GetDirectories(BuildSync.Folder))
                {
                    string noted = Path.Combine(folder, BuildSync.BaseFile);
                    if (!File.Exists(noted) || File.GetLastWriteTimeUtc(noted) < DateTime.UtcNow.AddDays(-MaxAgeDays))
                        Directory.Delete(folder, true);
                    else
                        pending.Add(folder);
                }
                pending.Sort((a, b) => File.GetLastWriteTimeUtc(Path.Combine(a, BuildSync.BaseFile))
                    .CompareTo(File.GetLastWriteTimeUtc(Path.Combine(b, BuildSync.BaseFile))));
            }
            catch (Exception)
            {
            }
            return pending;
        }

        static IEnumerator Run(List<string> pending)
        {
            string key = PurrServicesProjectLink.buildProjectKey;
            if (string.IsNullOrEmpty(key) && !BuildSync.dryRun)
                yield break;
            string endpoint = PurrServicesSettings.serverUrl + Route;

            if (!Application.isBatchMode)
                _progress = Progress.Start("Syncing with PurrServices", null, Progress.Options.None);
            LoadCache();
            _foreground.Reset();

            for (int i = 0; i < pending.Count; i++)
            {
                var sync = Sync(pending[i], i == pending.Count - 1, endpoint, key);
                while (sync.MoveNext())
                    yield return null;
                if (_outcome == Outcome.Offline)
                    yield break;
            }
        }

        static IEnumerator Sync(string folder, bool newest, string endpoint, string key)
        {
            _outcome = Outcome.Ok;
            _knownLeft = false;
            bool dry = BuildSync.dryRun;
            var stats = new DryRunStats();
            string build = Path.GetFileName(folder);
            _build = build;
            string raw = Path.Combine(folder, BuildSync.RawFolder);
            string packed = Path.Combine(folder, PackedFolder);
            Directory.CreateDirectory(packed);

            var timer = Stopwatch.StartNew();
            if (Directory.Exists(raw))
            {
                var files = Directory.GetFiles(raw);
                for (int i = 0; i < files.Length; i++)
                {
                    Report(i, files.Length, "preparing");
                    Gzip(Path.Combine(packed, Path.GetFileName(files[i]) + ".gz"), File.ReadAllBytes(files[i]));
                    File.Delete(files[i]);
                    yield return null;
                }
            }
            stats.gzipBuildMs = timer.ElapsedMilliseconds;

            var queue = ReadQueue(folder);
            var done = ReadDone(folder);
            var scenesLater = ReadScenesLater(folder);
            var scenesDone = ReadScenesDone(folder);
            bool dirty = false;
            bool budgetLeft = true;
            // Scenes cannot be opened while a build runs (command-line builds sync inside it).
            bool scenesWait = false;
            var budget = Stopwatch.StartNew();
            _memoryAfterUnload = Memory();

            if (newest && !File.Exists(Path.Combine(folder, ManagerPrefabsFile)) && (dry || Application.isBatchMode || MayWork(false)))
            {
                ScanManagers(folder, stats);
                dirty = true;
            }

            // Safety cap: a folder that never empties must not loop forever.
            for (int rounds = 0; rounds < 64;)
            {
                if (!dry && (dirty || _knownLeft || !File.Exists(Path.Combine(folder, SyncedFile)) ||
                             Directory.GetFiles(packed, "*.gz").Length > 0))
                {
                    var round = Round(folder, queue, done, endpoint, key);
                    while (round.MoveNext())
                        yield return null;
                    if (_outcome == Outcome.Gone)
                    {
                        Discard(folder);
                        yield break;
                    }
                    if (_outcome != Outcome.Ok)
                        yield break;
                    File.WriteAllText(Path.Combine(folder, SyncedFile), "");
                    Remember(done);
                    dirty = false;
                    rounds++;
                    continue;
                }

                if (!newest || !budgetLeft)
                    break;
                if (!File.Exists(Path.Combine(folder, ManagerPrefabsFile)))
                {
                    while (!dry && !Application.isBatchMode && !MayWork(false))
                    {
                        Report(0, 1, Waiting);
                        yield return null;
                    }
                    ScanManagers(folder, stats);
                    dirty = true;
                }
                var scenes = new List<(int index, string path)>();
                foreach (var scene in scenesLater)
                {
                    if (!scenesDone.ContainsKey(scene.path))
                        scenes.Add(scene);
                }
                if (scenes.Count > 0 && BuildPipeline.isBuildingPlayer)
                {
                    scenesWait = true;
                    scenes.Clear();
                }
                var remaining = Remaining(queue, done, build);
                if (remaining.Count == 0 && scenes.Count == 0)
                {
                    if (dirty && !dry)
                        continue;
                    break;
                }

                int described = 0, total = remaining.Count + scenes.Count;
                while (described < total && described < DescribeChunk)
                {
                    bool isScene = described >= remaining.Count;
                    bool opens = isScene && !Loaded(scenes[described - remaining.Count].path);
                    if (Application.isBatchMode && !dry)
                    {
                        if (budget.Elapsed.TotalSeconds >= BatchDescribeSeconds)
                        {
                            budgetLeft = false;
                            break;
                        }
                    }
                    else if (!dry)
                    {
                        while (!MayWork(opens))
                        {
                            Report(described, total, Waiting);
                            yield return null;
                        }
                    }

                    timer.Restart();
                    if (Focused())
                        _foreground.Start();
                    if (isScene)
                    {
                        DescribeScene(folder, scenes[described - remaining.Count], scenesDone);
                        stats.scenesMs += timer.ElapsedMilliseconds;
                        stats.scenes++;
                        Unload();
                    }
                    else
                    {
                        Describe(folder, remaining[described], done);
                        stats.prefabsMs += timer.ElapsedMilliseconds;
                        stats.prefabs++;
                    }
                    described++;
                    dirty = true;
                    if (described % UnloadEvery == 0 || Memory() - _memoryAfterUnload >= UnloadAfterBytes)
                        Unload();
                    _foreground.Stop();
                    Report(described, total, "network prefabs and scenes");
                    yield return null;
                }
                Unload();
                if (described == 0)
                    break;
            }

            if (scenesWait)
                yield break;
            if (dry)
            {
                FinishDryRun(folder, queue, done, stats);
                yield break;
            }
            Discard(folder);
        }

        static bool Busy() =>
            EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating ||
            BuildPipeline.isBuildingPlayer;

        static bool Focused() => InternalEditorUtility.isApplicationActive;

        static bool MayWork(bool opensScene) =>
            !Busy() && (!Focused() || (!opensScene && _foreground.Elapsed.TotalSeconds < ForegroundSeconds));

        static bool Loaded(string path)
        {
            var scene = SceneManager.GetSceneByPath(path);
            return scene.IsValid() && scene.isLoaded;
        }

        static void ScanManagers(string folder, DryRunStats stats)
        {
            var timer = Stopwatch.StartNew();
            if (Focused())
                _foreground.Start();
            File.WriteAllText(Path.Combine(folder, ManagerPrefabsFile), FindManagerPrefabs());
            stats.managerScanMs = timer.ElapsedMilliseconds;
            Unload();
            _foreground.Stop();
        }

        static long Memory() => UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();

        static void Unload()
        {
            _describer.Forget();
            GC.Collect();
            EditorUtility.UnloadUnusedAssetsImmediate();
            _memoryAfterUnload = Memory();
        }

        static List<Prefab> ReadQueue(string folder)
        {
            var queue = new List<Prefab>();
            string path = Path.Combine(folder, BuildSync.QueueFile);
            if (!File.Exists(path))
                return queue;
            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 3)
                    queue.Add(new Prefab { guid = parts[0], fingerprint = parts[1], path = parts[2] });
            }
            return queue;
        }

        static Dictionary<string, (string fingerprint, string blob)> ReadDone(string folder) =>
            ReadMap(Path.Combine(folder, DoneFile));

        static Dictionary<string, (string fingerprint, string blob)> ReadMap(string path)
        {
            var map = new Dictionary<string, (string, string)>();
            if (!File.Exists(path))
                return map;
            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 3)
                    map[parts[0]] = (parts[1], parts[2]);
            }
            return map;
        }

        static void LoadCache()
        {
            try
            {
                _cache = ReadMap(CacheFile);
            }
            catch (Exception)
            {
                _cache = new Dictionary<string, (string, string)>();
            }
        }

        static void Remember(Dictionary<string, (string fingerprint, string blob)> done)
        {
            var lines = new StringBuilder();
            foreach (var pair in done)
            {
                if (string.IsNullOrEmpty(pair.Value.blob) || !_held.Contains(pair.Value.blob))
                    continue;
                if (_cache.TryGetValue(pair.Key, out var known) && known.fingerprint == pair.Value.fingerprint)
                    continue;
                _cache[pair.Key] = pair.Value;
                lines.Append(pair.Key).Append('\t').Append(pair.Value.fingerprint).Append('\t').Append(pair.Value.blob).Append('\n');
            }
            if (lines.Length == 0)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CacheFile));
                File.AppendAllText(CacheFile, lines.ToString());
            }
            catch (Exception)
            {
            }
        }

        static void WriteMap(string path, Dictionary<string, (string fingerprint, string blob)> map)
        {
            var lines = new StringBuilder();
            foreach (var pair in map)
                lines.Append(pair.Key).Append('\t').Append(pair.Value.fingerprint).Append('\t').Append(pair.Value.blob).Append('\n');
            File.WriteAllText(path, lines.ToString());
        }

        static void Forget(string folder, Dictionary<string, (string fingerprint, string blob)> done, string[] forgotten)
        {
            var gone = new HashSet<string>();
            foreach (var hash in forgotten)
            {
                if (IsHash(hash) && _forgotten.Add(hash))
                {
                    gone.Add(hash);
                    _held.Remove(hash);
                }
            }
            if (gone.Count == 0)
                return;

            var keys = new List<string>();
            foreach (var pair in _cache)
            {
                if (gone.Contains(pair.Value.blob))
                    keys.Add(pair.Key);
            }
            if (keys.Count > 0)
            {
                foreach (var key in keys)
                    _cache.Remove(key);
                try
                {
                    WriteMap(CacheFile, _cache);
                }
                catch (Exception)
                {
                }
            }

            keys.Clear();
            foreach (var pair in done)
            {
                if (gone.Contains(pair.Value.blob))
                    keys.Add(pair.Key);
            }
            if (keys.Count > 0)
            {
                foreach (var key in keys)
                    done.Remove(key);
                WriteMap(Path.Combine(folder, DoneFile), done);
            }
        }

        static bool Known(Prefab prefab, Dictionary<string, (string fingerprint, string blob)> done, out string blob)
        {
            if (done.TryGetValue(prefab.guid, out var here) && here.fingerprint == prefab.fingerprint)
            {
                blob = here.blob;
                return true;
            }
            if (_cache.TryGetValue(prefab.guid, out var before) && before.fingerprint == prefab.fingerprint)
            {
                blob = before.blob;
                return true;
            }
            blob = null;
            return false;
        }

        static List<Prefab> Remaining(List<Prefab> queue, Dictionary<string, (string fingerprint, string blob)> done, string build)
        {
            var remaining = new List<(string order, Prefab prefab)>();
            foreach (var prefab in queue)
            {
                if (!Known(prefab, done, out _))
                    remaining.Add((SceneDescriber.Hash(Encoding.UTF8.GetBytes(prefab.guid + build)), prefab));
            }
            remaining.Sort((a, b) => string.CompareOrdinal(a.order, b.order));
            var list = new List<Prefab>(remaining.Count);
            foreach (var entry in remaining)
                list.Add(entry.prefab);
            return list;
        }

        static void Describe(string folder, Prefab entry, Dictionary<string, (string fingerprint, string blob)> done)
        {
            string blob = "";
            try
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(entry.path);
                if (prefab)
                {
                    _describer.ResetCount();
                    var json = new PartJson().BeginObject()
                        .Prop("guid", entry.guid).Prop("path", entry.path).Prop("name", prefab.name)
                        .Prop("fingerprint", entry.fingerprint).Key("root");
                    _describer.Describe(json, prefab, _describer.OrderOf(prefab), true);
                    if (_describer.truncated)
                        json.Prop("truncated", true);
                    _describer.WriteControllers(json);
                    json.EndObject();
                    blob = _describer.Keep("prefab", Encoding.UTF8.GetBytes(json.ToString())) ?? "";
                    KeepDescribed(folder);
                }
            }
            catch (Exception e)
            {
                blob = "";
                BuildSyncReport.Send("describe", Path.GetFileName(folder), e);
            }
            finally
            {
                _describer.blobs.Clear();
            }

            done[entry.guid] = (entry.fingerprint, blob);
            try
            {
                File.AppendAllText(Path.Combine(folder, DoneFile), entry.guid + "\t" + entry.fingerprint + "\t" + blob + "\n");
            }
            catch (Exception)
            {
            }
        }

        static List<(int index, string path)> ReadScenesLater(string folder)
        {
            var list = new List<(int, string)>();
            string path = Path.Combine(folder, BuildSync.ScenesLaterFile);
            if (!File.Exists(path))
                return list;
            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 2 && int.TryParse(parts[0], out int index))
                    list.Add((index, parts[1]));
            }
            return list;
        }

        static Dictionary<string, (int index, string blob)> ReadScenesDone(string folder)
        {
            var map = new Dictionary<string, (int, string)>();
            string path = Path.Combine(folder, ScenesDoneFile);
            if (!File.Exists(path))
                return map;
            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 3 && int.TryParse(parts[0], out int index))
                    map[parts[1]] = (index, parts[2]);
            }
            return map;
        }

        static void DescribeScene(string folder, (int index, string path) entry, Dictionary<string, (int index, string blob)> done)
        {
            string blob = "";
            var scene = default(Scene);
            bool opened = false;
            try
            {
                scene = SceneManager.GetSceneByPath(entry.path);
                if (!scene.IsValid() || !scene.isLoaded)
                {
                    scene = EditorSceneManager.OpenScene(entry.path, OpenSceneMode.Additive);
                    opened = true;
                }
                var managers = new List<string>();
                string unplaced = BuildSync.DescribeScene(_describer, scene, -1, false, managers);
                string json = BuildSceneCache.WithIndex(unplaced, entry.index) ?? unplaced;
                if (entry.index >= 0 && !BuildSceneCache.Has(entry.path))
                    BuildSceneCache.Keep(entry.path, unplaced, managers, _describer.blobs, false);
                blob = _describer.Keep("scene", Encoding.UTF8.GetBytes(json)) ?? "";
                KeepDescribed(folder);
                if (blob.Length > 0 && managers.Count > 0)
                    File.AppendAllText(Path.Combine(folder, SceneManagersFile), string.Join("\n", managers) + "\n");
            }
            catch (Exception e)
            {
                blob = "";
                BuildSyncReport.Send("describe_scene", Path.GetFileName(folder), e);
            }
            finally
            {
                _describer.blobs.Clear();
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

            done[entry.path] = (entry.index, blob);
            try
            {
                File.AppendAllText(Path.Combine(folder, ScenesDoneFile), entry.index + "\t" + entry.path + "\t" + blob + "\n");
            }
            catch (Exception)
            {
            }
        }

        static string FindManagerPrefabs()
        {
            var json = new PartJson().BeginArray();
            try
            {
                string script = null;
                foreach (var guid in AssetDatabase.FindAssets("NetworkManager t:MonoScript"))
                {
                    var asset = AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(guid));
                    if (asset && asset.GetClass() == typeof(NetworkManager))
                    {
                        script = guid;
                        break;
                    }
                }
                if (script == null)
                    return json.EndArray().ToString();

                string needle = "guid: " + script;
                foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    try
                    {
                        if (!File.ReadAllText(path).Contains(needle))
                            continue;
                        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                        if (!prefab)
                            continue;
                        foreach (var manager in prefab.GetComponentsInChildren<NetworkManager>(true))
                            json.RawValue(BuildSync.ManagerJson(manager, "prefab", path));
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
            return json.EndArray().ToString();
        }

        static void KeepDescribed(string folder)
        {
            var lines = new StringBuilder();
            foreach (var pair in _describer.blobs)
            {
                if (_held.Contains(pair.Key))
                    continue;
                string file = Path.Combine(folder, PackedFolder, pair.Key + ".gz");
                if (!File.Exists(file))
                    Gzip(file, pair.Value.data);
                lines.Append(pair.Key).Append('\t').Append(pair.Value.kind).Append('\t').Append(pair.Value.data.Length).Append('\n');
            }
            File.AppendAllText(Path.Combine(folder, BuildSync.BlobsFile), lines.ToString());
        }

        static string Additions(string folder, List<Prefab> queue, Dictionary<string, (string fingerprint, string blob)> done)
        {
            var prefabs = new PartJson().BeginArray();
            int failed = 0;
            foreach (var prefab in queue)
            {
                if (!Known(prefab, done, out string blob))
                    continue;
                if (string.IsNullOrEmpty(blob))
                    failed++;
                else
                    prefabs.BeginObject().Prop("guid", prefab.guid).Prop("fingerprint", prefab.fingerprint).Prop("blob", blob).EndObject();
            }
            prefabs.EndArray();

            var scenes = new PartJson().BeginArray();
            foreach (var pair in ReadScenesDone(folder))
            {
                scenes.BeginObject().Prop("index", pair.Value.index).Prop("path", pair.Key);
                if (string.IsNullOrEmpty(pair.Value.blob))
                    scenes.Prop("failed", true);
                else
                    scenes.Prop("blob", pair.Value.blob);
                scenes.EndObject();
            }
            scenes.EndArray();

            string managers = "[]";
            try
            {
                string path = Path.Combine(folder, ManagerPrefabsFile);
                if (File.Exists(path))
                    managers = File.ReadAllText(path);
            }
            catch (Exception)
            {
            }

            var sceneManagers = new PartJson().BeginArray();
            try
            {
                string path = Path.Combine(folder, SceneManagersFile);
                if (File.Exists(path))
                {
                    foreach (var line in File.ReadAllLines(path))
                    {
                        if (line.Length > 0)
                            sceneManagers.RawValue(line);
                    }
                }
            }
            catch (Exception)
            {
            }
            sceneManagers.EndArray();

            return "\"prefabs\":" + prefabs + ",\"prefabsListed\":" + queue.Count + ",\"prefabsFailed\":" + failed +
                   ",\"sceneDescriptions\":" + scenes + ",\"sceneManagers\":" + sceneManagers + ",\"managerPrefabs\":" + managers;
        }

        sealed class DryRunStats
        {
            public long gzipBuildMs, managerScanMs, scenesMs, prefabsMs;
            public int scenes, prefabs;
        }

        static void FinishDryRun(string folder, List<Prefab> queue, Dictionary<string, (string fingerprint, string blob)> done,
            DryRunStats stats)
        {
            try
            {
                byte[] manifest = Encoding.UTF8.GetBytes(Extend(File.ReadAllText(Path.Combine(folder, BuildSync.BaseFile)),
                    Additions(folder, queue, done)));
                long manifestPacked = Gzip(Path.Combine(folder, ManifestFile), manifest);

                var kinds = new Dictionary<string, string>();
                var sizes = new Dictionary<string, long>();
                string blobsFile = Path.Combine(folder, BuildSync.BlobsFile);
                if (File.Exists(blobsFile))
                {
                    foreach (var line in File.ReadAllLines(blobsFile))
                    {
                        var parts = line.Split('\t');
                        if (parts.Length >= 3 && long.TryParse(parts[2], out long size))
                        {
                            kinds[parts[0]] = parts[1];
                            sizes[parts[0]] = size;
                        }
                    }
                }

                var totals = new SortedDictionary<string, (int count, long size, long packed)>(StringComparer.Ordinal);
                foreach (var file in Directory.GetFiles(Path.Combine(folder, PackedFolder), "*.gz"))
                {
                    string hash = Path.GetFileNameWithoutExtension(file);
                    if (!kinds.TryGetValue(hash, out string kind))
                        continue;
                    totals.TryGetValue(kind, out var t);
                    totals[kind] = (t.count + 1, t.size + sizes[hash], t.packed + new FileInfo(file).Length);
                }

                var report = new PartJson().BeginObject().Prop("build", Path.GetFileName(folder))
                    .Prop("manifestBytes", manifest.Length).Prop("manifestPacked", manifestPacked);
                report.Key("blobs").BeginObject();
                long allSize = 0, allPacked = 0;
                foreach (var pair in totals)
                {
                    report.Key(pair.Key).BeginObject().Prop("count", pair.Value.count).Prop("bytes", pair.Value.size)
                        .Prop("packed", pair.Value.packed).EndObject();
                    allSize += pair.Value.size;
                    allPacked += pair.Value.packed;
                }
                report.EndObject().Prop("blobBytes", allSize).Prop("blobPacked", allPacked)
                    .Prop("gzipBuildMs", stats.gzipBuildMs).Prop("managerScanMs", stats.managerScanMs)
                    .Prop("scenesDescribed", stats.scenes).Prop("scenesMs", stats.scenesMs)
                    .Prop("prefabsDescribed", stats.prefabs).Prop("prefabsMs", stats.prefabsMs)
                    .EndObject();
                File.WriteAllText(Path.Combine(folder, ReportFile), report.ToString());

                string target = Path.Combine(BuildSync.DryRunFolder, Path.GetFileName(folder));
                Directory.CreateDirectory(BuildSync.DryRunFolder);
                if (Directory.Exists(target))
                    Directory.Delete(target, true);
                Directory.Move(folder, target);
                UnityEngine.Debug.Log("[PurrServices] Build sync dry run: " + Path.GetFullPath(Path.Combine(target, ReportFile)));
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning("[PurrServices] Build sync dry run could not finish: " + e.Message);
                Discard(folder);
            }
        }

        [Serializable]
        struct Blob
        {
            public string hash;
            public string url;
        }

        [Serializable]
        struct Ticket
        {
            public bool skip;
            public string reason;
            public string manifestUrl;
            public Blob[] blobs;
            public string[] forgotten;
        }

        [Serializable]
        struct Refusal
        {
            public string reason;
            public string error;
        }

        static string Why(long code, string text)
        {
            string why = "";
            try
            {
                var refusal = JsonUtility.FromJson<Refusal>(text);
                why = !string.IsNullOrEmpty(refusal.reason) ? refusal.reason : refusal.error ?? "";
            }
            catch (Exception)
            {
            }
            return code + " " + why;
        }

        static IEnumerator Round(string folder, List<Prefab> queue, Dictionary<string, (string fingerprint, string blob)> done,
            string endpoint, string key)
        {
            _outcome = Outcome.Retry;
            string build = Path.GetFileName(folder);
            string packed = Path.Combine(folder, PackedFolder);

            byte[] manifest = Encoding.UTF8.GetBytes(Extend(File.ReadAllText(Path.Combine(folder, BuildSync.BaseFile)),
                Additions(folder, queue, done)));
            string manifestPath = Path.Combine(folder, ManifestFile);
            long manifestPacked = Gzip(manifestPath, manifest);

            var kinds = new Dictionary<string, (string kind, string size)>();
            string blobsFile = Path.Combine(folder, BuildSync.BlobsFile);
            if (File.Exists(blobsFile))
            {
                foreach (var line in File.ReadAllLines(blobsFile))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 3)
                        kinds[parts[0]] = (parts[1], parts[2]);
                }
            }

            var listed = new List<string>();
            var blobs = new PartJson().BeginArray();
            foreach (var file in Directory.GetFiles(packed, "*.gz"))
            {
                string hash = Path.GetFileNameWithoutExtension(file);
                if (!kinds.TryGetValue(hash, out var kind))
                {
                    File.Delete(file);
                    continue;
                }
                if (listed.Count >= MaxBlobsPerRound)
                    break;
                listed.Add(hash);
                blobs.BeginObject().Prop("hash", hash).Prop("kind", kind.kind).Raw("size", kind.size)
                    .Prop("packed", new FileInfo(file).Length).EndObject();
            }
            blobs.EndArray();

            var known = new List<string>();
            var named = new HashSet<string>(listed);
            _knownLeft = false;
            foreach (var prefab in queue)
            {
                if (!Known(prefab, done, out string blob) || string.IsNullOrEmpty(blob) || _held.Contains(blob) || !named.Add(blob))
                    continue;
                if (known.Count >= MaxKnownPerRound)
                {
                    _knownLeft = true;
                    break;
                }
                known.Add(blob);
            }
            var knownJson = new PartJson().BeginArray();
            foreach (var hash in known)
                knownJson.Value(hash);
            knownJson.EndArray();

            var manifestJson = new PartJson().BeginObject()
                .Prop("hash", SceneDescriber.Hash(manifest)).Prop("size", manifest.Length).Prop("packed", manifestPacked)
                .EndObject();
            string body = Extend(File.ReadAllText(Path.Combine(folder, BuildSync.RequestFile)),
                "\"manifest\":" + manifestJson + ",\"blobs\":" + blobs + ",\"known\":" + knownJson);

            Report(0, 1, "asking what is new");
            var post = Post(endpoint, key, body);
            while (post.MoveNext())
                yield return null;
            long code = _request.code;
            string answer = _request.text;
            bool ok = code == 200;
            Ticket ticket = default;
            if (ok)
            {
                try
                {
                    ticket = JsonUtility.FromJson<Ticket>(answer);
                }
                catch (Exception)
                {
                    ok = false;
                }
            }
            Done();

            if (!ok)
            {
                // 0 = offline; 4xx except 429 = permanent; anything else = retry.
                _outcome = code == 0 ? Outcome.Offline : code >= 400 && code < 500 && code != 429 ? Outcome.Gone : Outcome.Retry;
                if (_outcome == Outcome.Gone)
                    BuildSyncReport.Send("ticket", build, Why(code, answer));
                else
                    _knownLeft = false;
                yield break;
            }
            string project = PurrServicesProjectLink.buildProjectId;
            if (ticket.skip && ticket.reason != "duplicate")
            {
                _knownLeft = false;
                if (ticket.reason == "not_wanted")
                    BuildSyncWanted.Write(project, false);
                else if (ticket.reason == "no_relay_use")
                    BuildSyncWanted.Write(project, true);
                else
                    BuildSyncReport.Send("ticket", build, "skip " + ticket.reason);
                // "no_relay_use" may change once the project uses the relay, so retry.
                _outcome = ticket.reason == "no_relay_use" ? Outcome.Retry : Outcome.Gone;
                yield break;
            }
            BuildSyncWanted.Write(project, true);

            if (ticket.forgotten != null && ticket.forgotten.Length > 0)
                Forget(folder, done, ticket.forgotten);
            var lost = new HashSet<string>(ticket.forgotten ?? new string[0]);
            foreach (var hash in known)
            {
                if (!lost.Contains(hash))
                    _held.Add(hash);
            }

            if (!ticket.skip)
            {
                var wanted = new List<Blob>();
                if (ticket.blobs != null)
                {
                    foreach (var blob in ticket.blobs)
                    {
                        if (IsHash(blob.hash) && File.Exists(Path.Combine(packed, blob.hash + ".gz")))
                            wanted.Add(blob);
                    }
                }

                int total = wanted.Count + 1, next = 0, sent = 0;
                long refused = 0;
                string refusal = null;
                bool failed = false;
                while (!failed && (next < wanted.Count || _uploads.Count > 0))
                {
                    int lanes = EditorApplication.isPlaying ? 1 : SyncRequest.MaxParallel;
                    while (next < wanted.Count && _uploads.Count < lanes)
                    {
                        var blob = wanted[next++];
                        _uploads.Add(SyncRequest.Put(blob.url, Path.Combine(packed, blob.hash + ".gz"), "application/gzip", RequestTimeoutMs));
                    }
                    for (int i = _uploads.Count - 1; i >= 0; i--)
                    {
                        var upload = _uploads[i];
                        if (!upload.isDone)
                            continue;
                        _uploads.RemoveAt(i);
                        sent++;
                        if (upload.code >= 200 && upload.code < 300)
                            continue;
                        failed = true;
                        refused = upload.code;
                        refusal = upload.text;
                    }
                    Report(sent, total, "collision shapes and network schema");
                    yield return null;
                }
                if (failed)
                {
                    AbortUploads();
                    if (refused >= 400 && refused < 500)
                        BuildSyncReport.Send("upload", build, "blob " + refused + " " + Cut(refusal));
                    yield break;
                }

                if (string.IsNullOrEmpty(ticket.manifestUrl))
                    yield break;
                Report(total - 1, total, "build description");
                var description = Put(ticket.manifestUrl, manifestPath);
                while (description.MoveNext())
                    yield return null;
                long sentCode = _request.code;
                string sentText = _request.text;
                Done();
                if (sentCode < 200 || sentCode >= 300)
                {
                    if (sentCode >= 400 && sentCode < 500)
                        BuildSyncReport.Send("upload", build, "manifest " + sentCode + " " + Cut(sentText));
                    yield break;
                }

                var complete = Post($"{endpoint}/{build}/complete", key, "{}");
                while (complete.MoveNext())
                    yield return null;
                long completeCode = _request.code;
                string completeText = _request.text;
                Done();
                if (completeCode != 200)
                {
                    if (completeCode >= 400 && completeCode < 500 && completeCode != 429)
                        BuildSyncReport.Send("complete", build, Why(completeCode, completeText));
                    yield break;
                }
            }

            foreach (var hash in listed)
            {
                _held.Add(hash);
                try
                {
                    File.Delete(Path.Combine(packed, hash + ".gz"));
                }
                catch (Exception)
                {
                }
            }
            _outcome = Outcome.Ok;
        }

        static string Extend(string json, string members)
        {
            json = json.TrimEnd();
            return json.Substring(0, json.Length - 1) + "," + members + "}";
        }

        static void AbortUploads()
        {
            foreach (var upload in _uploads)
                upload.Abort();
            _uploads.Clear();
        }

        static bool IsHash(string hash)
        {
            if (hash == null || hash.Length != 64)
                return false;
            foreach (char c in hash)
            {
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            }
            return true;
        }

        static void Report(int done, int total, string what)
        {
            if (_progress >= 0 && Progress.Exists(_progress))
                Progress.Report(_progress, done, Math.Max(1, total), what);
        }

        static void Done() => _request = null;

        static string Cut(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            text = text.Replace('\r', ' ').Replace('\n', ' ');
            return text.Length > 300 ? text.Substring(0, 300) : text;
        }

        static void Discard(string folder)
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception)
            {
            }
        }

        static long Gzip(string path, byte[] data)
        {
            using (var file = File.Create(path))
            using (var gzip = new GZipStream(file, System.IO.Compression.CompressionLevel.Optimal))
                gzip.Write(data, 0, data.Length);
            return new FileInfo(path).Length;
        }

        static IEnumerator Post(string url, string key, string json)
        {
            _request = SyncRequest.Post(url, key, json, AskTimeoutMs);
            return Wait(_request);
        }

        static IEnumerator Put(string url, string path)
        {
            _request = SyncRequest.Put(url, path, "application/gzip", RequestTimeoutMs);
            return Wait(_request);
        }

        static IEnumerator Wait(SyncRequest request)
        {
            while (!request.isDone)
                yield return null;
        }
    }
}
