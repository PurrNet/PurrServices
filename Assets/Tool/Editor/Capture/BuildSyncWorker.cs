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
        static string CacheFile => LongPath.Of("Library/PurrServices/prefab-cache.tsv");
        const string DoneFile = "done.tsv";
        const string SyncedFile = "synced";
        internal const string PackedFolder = "blobs";
        const string ManifestFile = "manifest.json.gz";
        const string ScenesDoneFile = "scenes-done.tsv";
        const string ManagerPrefabsFile = "manager-prefabs.json";
        const string UnlistedFile = "unlisted-prefabs.tsv";
        const string SceneManagersFile = "scene-managers.txt";
        internal const string ReportFile = "report.json";
        const int MaxAgeDays = 14;
        const int QuietMs = 60000;
        const int AnswerMs = 5 * QuietMs;
        const int BatchQuietMs = AnswerMs + QuietMs;
        const int BatchReportMs = 10000;
        const int UploadTries = 3;
        const int CompleteAsks = 30;
        const int CompletePauseMs = 5000;
        const double LinkMinutes = 45;
        const double RetryFirstSeconds = 300;
        const double RetryMaxSeconds = 3600;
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
            Offline,
            Again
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
        static long _steps;
        static string _doing = "starting";
        static string _why;
        static bool _halted;
        static int _wantedBefore = int.MaxValue;
        static bool _retrying;
        static double _retryAt;
        static double _retryAfter = RetryFirstSeconds;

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

        internal static void Restart(string build)
        {
            if (_running != null && _build == build)
                Stop();
        }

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
            if (!wait && _running == null)
                Later();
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
                var quiet = Stopwatch.StartNew();
                long seen = Activity();
                bool more = true;
                try
                {
                    while ((more = _running.MoveNext()))
                    {
                        long now = Activity();
                        if (now != seen)
                        {
                            seen = now;
                            quiet.Restart();
                        }
                        else if (quiet.ElapsedMilliseconds >= BatchQuietMs)
                            break;
                        Thread.Sleep(5);
                    }
                }
                catch (Exception e)
                {
                    more = false;
                    BuildSyncReport.Send("worker", _build, e);
                }
                if (more && _outcome != Outcome.Offline)
                    BuildSyncReport.Send("stalled", _build, "nothing moved for " + BatchQuietMs / 1000 + " s while " + _doing);
                Stop();
                BuildSyncReport.Flush(BatchReportMs);
            }
            else
                EditorApplication.update += Step;
        }

        static long Activity() => SyncRequest.moved + _steps;

        static void Later()
        {
            try
            {
                if (_retrying || Application.isBatchMode || BuildSync.dryRun)
                    return;
                if (Pending().Count == 0)
                {
                    _retryAfter = RetryFirstSeconds;
                    return;
                }
                _retrying = true;
                _retryAt = EditorApplication.timeSinceStartup + _retryAfter;
                _retryAfter = Math.Min(_retryAfter * 2, RetryMaxSeconds);
                EditorApplication.update += Retry;
            }
            catch (Exception)
            {
            }
        }

        static void Retry()
        {
            if (EditorApplication.timeSinceStartup < _retryAt)
                return;
            EditorApplication.update -= Retry;
            _retrying = false;
            if (_running == null)
                Kick(false);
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
                if (_running == null)
                    Later();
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

        static List<string> Pending() => Pending(BuildSync.Folder);

        internal static List<string> Pending(string root)
        {
            var pending = new List<string>();
            try
            {
                root = LongPath.Of(root);
                if (!Directory.Exists(root))
                    return pending;
                foreach (var folder in Directory.GetDirectories(root))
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
            _halted = false;

            for (int i = 0; i < pending.Count; i++)
            {
                var sync = Sync(pending[i], i == pending.Count - 1, endpoint, key);
                while (sync.MoveNext())
                    yield return null;
                if (_outcome == Outcome.Offline || _halted)
                    yield break;
            }
        }

        static IEnumerator Sync(string folder, bool newest, string endpoint, string key)
        {
            _outcome = Outcome.Ok;
            _knownLeft = false;
            _why = null;
            _wantedBefore = int.MaxValue;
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
                    _steps++;
                    yield return null;
                }
            }
            stats.gzipBuildMs = timer.ElapsedMilliseconds;

            var queue = ReadQueue(folder);
            var done = ReadDone(folder);
            var scenesLater = ReadScenesLater(folder);
            var scenesDone = ReadScenesDone(folder);
            bool dirty = false;
            // Scenes cannot be opened while a build runs (command-line builds sync inside it).
            bool scenesWait = false;
            bool prefabsWait = false;
            _memoryAfterUnload = Memory();

            if (newest && !File.Exists(Path.Combine(folder, ManagerPrefabsFile)) && (dry || Application.isBatchMode || MayWork(false)))
            {
                ScanManagers(folder, queue, stats);
                dirty = true;
            }

            int again = 0;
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
                    if (_outcome == Outcome.Again)
                        continue;
                    if (_outcome == Outcome.Retry && _why != null && !_halted && Application.isBatchMode && again++ < CompleteAsks)
                    {
                        var pause = Stopwatch.StartNew();
                        while (pause.ElapsedMilliseconds < CompletePauseMs)
                            yield return null;
                        continue;
                    }
                    if (_outcome != Outcome.Ok)
                    {
                        if (_outcome == Outcome.Retry && _why != null)
                            BuildSyncReport.Send("unfinished", build, _why);
                        yield break;
                    }
                    _wantedBefore = int.MaxValue;
                    File.WriteAllText(Path.Combine(folder, SyncedFile), "");
                    Remember(done);
                    dirty = false;
                    rounds++;
                    continue;
                }

                if (!newest)
                    break;
                if (!File.Exists(Path.Combine(folder, ManagerPrefabsFile)))
                {
                    while (!dry && !Application.isBatchMode && !MayWork(false))
                    {
                        Report(0, 1, Waiting);
                        yield return null;
                    }
                    ScanManagers(folder, queue, stats);
                    dirty = true;
                }
                var scenes = new List<(int index, string path, string key)>();
                foreach (var scene in scenesLater)
                {
                    if (!scenesDone.ContainsKey(scene.path))
                        scenes.Add(scene);
                }
                if (scenes.Count > 0 && BuildPipeline.isBuildingPlayer)
                {
                    int before = scenes.Count;
                    scenes.RemoveAll(scene => !Loaded(scene.path) && !Described(scene));
                    scenesWait = scenes.Count < before;
                }
                var remaining = Remaining(queue, done, build);
                prefabsWait = BuildPipeline.isBuildingPlayer && remaining.RemoveAll(Missing) > 0;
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
                    bool opens = isScene && !Loaded(scenes[described - remaining.Count].path) &&
                                 !Described(scenes[described - remaining.Count]);
                    while (!dry && !Application.isBatchMode && !MayWork(opens))
                    {
                        Report(described, total, Waiting);
                        yield return null;
                    }

                    timer.Restart();
                    if (Focused())
                        _foreground.Start();
                    if (isScene)
                    {
                        if (!DescribeScene(folder, scenes[described - remaining.Count], scenesDone))
                        {
                            _foreground.Stop();
                            Report(described, total, Waiting);
                            yield return null;
                            continue;
                        }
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
                    _steps++;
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

            if (scenesWait || prefabsWait)
                yield break;
            if (dry)
            {
                FinishDryRun(folder, queue, done, stats);
                yield break;
            }
            Discard(folder);
        }

        // While play mode exits, isPlayingOrWillChangePlaymode is already false but isPlaying is still true.
        static bool Busy() =>
            EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating ||
            BuildPipeline.isBuildingPlayer;

        static bool Focused() => InternalEditorUtility.isApplicationActive;

        static bool MayWork(bool opensScene) =>
            !Busy() && (!Focused() || (!opensScene && _foreground.Elapsed.TotalSeconds < ForegroundSeconds));

        static bool Described((int index, string path, string key) scene) =>
            BuildSceneCache.HasFullKey(scene.key) || BuildSceneCache.HasFull(scene.path);

        static bool Loaded(string path)
        {
            var scene = SceneManager.GetSceneByPath(path);
            return scene.IsValid() && scene.isLoaded;
        }

        static void ScanManagers(string folder, List<Prefab> queue, DryRunStats stats)
        {
            var timer = Stopwatch.StartNew();
            if (Focused())
                _foreground.Start();
            CodePrefabs.Scan unlisted = null;
            try
            {
                if (File.Exists(Path.Combine(folder, BuildSync.CodePrefabsFile)))
                    unlisted = new CodePrefabs.Scan(CodePrefabs.IdentityScripts());
            }
            catch (Exception)
            {
            }
            string managers = FindManagerPrefabs(unlisted);
            if (unlisted != null)
                AddUnlisted(folder, queue, unlisted.Found());
            File.WriteAllText(Path.Combine(folder, ManagerPrefabsFile), managers);
            _steps++;
            stats.managerScanMs = timer.ElapsedMilliseconds;
            Unload();
            _foreground.Stop();
        }

        static void AddUnlisted(string folder, List<Prefab> queue, List<string> found)
        {
            try
            {
                var listed = new HashSet<string>();
                foreach (var prefab in queue)
                    listed.Add(prefab.guid);
                var lines = new StringBuilder();
                foreach (var guid in found)
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (string.IsNullOrEmpty(path) || !listed.Add(guid))
                        continue;
                    lines.Append(guid).Append('\t').Append(BuildSync.Fingerprint(path, Path.GetFileName(folder))).Append('\t')
                        .Append(path).Append('\n');
                }
                string file = Path.Combine(folder, UnlistedFile);
                File.WriteAllText(file, lines.ToString());
                queue.AddRange(ReadPrefabs(file));
            }
            catch (Exception)
            {
            }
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
            var queue = ReadPrefabs(Path.Combine(folder, BuildSync.QueueFile));
            if (File.Exists(Path.Combine(folder, ManagerPrefabsFile)))
                queue.AddRange(ReadPrefabs(Path.Combine(folder, UnlistedFile)));
            return queue;
        }

        static List<Prefab> ReadPrefabs(string path)
        {
            var queue = new List<Prefab>();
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
                if (_cache.TryGetValue(pair.Key, out var known) &&
                    (known.fingerprint == pair.Value.fingerprint || known.blob == pair.Value.blob && Hidden(pair.Value.fingerprint)))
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

        static bool Hidden(string fingerprint) => fingerprint.IndexOf(BuildSync.Hidden, StringComparison.Ordinal) >= 0;

        static bool Missing(Prefab prefab) =>
            Hidden(prefab.fingerprint) && !_cache.ContainsKey(prefab.guid) && !Load(prefab.guid, prefab.path, out _);

        internal static GameObject Load(string guid, string builtPath, out string path)
        {
            path = builtPath;
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab)
                return prefab;
            path = AssetDatabase.GUIDToAssetPath(guid);
            return string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
        }

        static void Describe(string folder, Prefab entry, Dictionary<string, (string fingerprint, string blob)> done)
        {
            string blob = "";
            try
            {
                var prefab = Load(entry.guid, entry.path, out string path);
                if (prefab)
                {
                    _describer.ResetCount();
                    var json = new PartJson().BeginObject()
                        .Prop("guid", entry.guid).Prop("path", path).Prop("name", prefab.name)
                        .Prop("fingerprint", entry.fingerprint).Key("root");
                    _describer.Describe(json, prefab, _describer.OrderOf(prefab), true);
                    if (_describer.truncated)
                        json.Prop("truncated", true);
                    _describer.WriteControllers(json);
                    json.EndObject();
                    blob = _describer.Keep("prefab", Encoding.UTF8.GetBytes(json.ToString())) ?? "";
                    KeepDescribed(folder);
                }
                else if (Hidden(entry.fingerprint) && _cache.TryGetValue(entry.guid, out var before))
                    blob = before.blob;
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

        static List<(int index, string path, string key)> ReadScenesLater(string folder)
        {
            var list = new List<(int, string, string)>();
            string path = Path.Combine(folder, BuildSync.ScenesLaterFile);
            if (!File.Exists(path))
                return list;
            foreach (var line in File.ReadAllLines(path))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 2 && int.TryParse(parts[0], out int index))
                    list.Add((index, parts[1], parts.Length >= 3 ? parts[2] : null));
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

        /// <summary>False when play mode kept the scene from opening: it stays pending.</summary>
        static bool DescribeScene(string folder, (int index, string path, string key) entry, Dictionary<string, (int index, string blob)> done)
        {
            string blob = "";
            var scene = default(Scene);
            bool opening = false, opened = false;
            try
            {
                scene = SceneManager.GetSceneByPath(entry.path);
                bool loaded = scene.IsValid() && scene.isLoaded;
                var managers = new List<string>();
                string json;
                if (BuildSceneCache.TryReadKey(entry.key, entry.index, out var cached) && !cached.partial ||
                    !loaded && BuildSceneCache.TryRead(entry.path, entry.index, out cached) && !cached.partial)
                {
                    json = cached.scene;
                    managers.AddRange(cached.managers);
                    foreach (var kept in cached.blobs)
                        _describer.blobs[kept.hash] = (kept.kind, kept.data);
                }
                else
                {
                    if (!loaded)
                    {
                        opening = true;
                        scene = EditorSceneManager.OpenScene(entry.path, OpenSceneMode.Additive);
                        opening = false;
                        opened = true;
                    }
                    string unplaced = BuildSync.DescribeScene(_describer, scene, -1, false, managers);
                    json = BuildSceneCache.WithIndex(unplaced, entry.index) ?? unplaced;
                    if (!BuildSceneCache.HasFull(entry.path))
                        BuildSceneCache.Keep(entry.path, unplaced, managers, _describer.blobs, false);
                }
                blob = _describer.Keep("scene", Encoding.UTF8.GetBytes(json)) ?? "";
                KeepDescribed(folder);
                if (blob.Length > 0 && managers.Count > 0)
                    File.AppendAllText(Path.Combine(folder, SceneManagersFile), string.Join("\n", managers) + "\n");
            }
            catch (InvalidOperationException) when (opening && EditorApplication.isPlaying)
            {
                return false;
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
            return true;
        }

        static string FindManagerPrefabs(CodePrefabs.Scan unlisted)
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
                if (script == null && unlisted == null)
                    return json.EndArray().ToString();

                string needle = "guid: " + script;
                foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    try
                    {
                        string text = File.ReadAllText(LongPath.Of(path));
                        unlisted?.Add(guid, text);
                        if (script == null || !text.Contains(needle))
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

            var unlisted = new PartJson().BeginArray();
            foreach (var prefab in ReadPrefabs(Path.Combine(folder, UnlistedFile)))
                unlisted.Value(prefab.guid);
            unlisted.EndArray();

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

            return "\"prefabs\":" + prefabs + (File.Exists(Path.Combine(folder, BuildSync.CodePrefabsFile)) ? ",\"unlistedPrefabs\":" + unlisted : "") +
                   ",\"prefabsListed\":" + queue.Count + ",\"prefabsFailed\":" + failed +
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

                string target = KeepDryRun(folder, BuildSync.DryRunFolder);
                UnityEngine.Debug.Log("[PurrServices] Build sync dry run: " + LongPath.Plain(Path.GetFullPath(Path.Combine(target, ReportFile))));
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning("[PurrServices] Build sync dry run could not finish: " + e.Message);
                Discard(folder);
            }
        }

        internal static string KeepDryRun(string folder, string root)
        {
            root = LongPath.Of(root);
            string target = Path.Combine(root, Path.GetFileName(folder));
            Directory.CreateDirectory(root);
            if (Directory.Exists(target))
                Directory.Delete(target, true);
            LongPath.Move(folder, target);
            return target;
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
            _why = null;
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
            string unanswered = _request.stalled ? _request.error : null;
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
                _outcome = code == 0 && unanswered == null ? Outcome.Offline
                    : code >= 400 && code < 500 && code != 429 ? Outcome.Gone : Outcome.Retry;
                if (_outcome == Outcome.Gone)
                    BuildSyncReport.Send("ticket", build, Why(code, answer));
                else
                    _knownLeft = false;
                if (_outcome == Outcome.Retry)
                    _why = "asking what is new: " + (unanswered ?? Why(code, answer));
                _halted = unanswered != null;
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

                if (wanted.Count >= _wantedBefore)
                {
                    _why = "sent files were asked for again (" + wanted.Count + " of " + _wantedBefore + ")";
                    yield break;
                }

                int total = wanted.Count + 1, sent = 0;
                long refused = 0;
                string refusal = null;
                bool failed = false, expired = false, quiet = false;
                var linksFrom = DateTime.UtcNow;
                var waiting = new Queue<Blob>(wanted);
                var flying = new List<Blob>();
                var tried = new Dictionary<string, int>();
                while ((!failed && !expired && waiting.Count > 0) || _uploads.Count > 0)
                {
                    expired = Math.Abs((DateTime.UtcNow - linksFrom).TotalMinutes) >= LinkMinutes;
                    int lanes = EditorApplication.isPlaying ? 1 : SyncRequest.MaxParallel;
                    while (!failed && !expired && waiting.Count > 0 && _uploads.Count < lanes)
                    {
                        var blob = waiting.Dequeue();
                        flying.Add(blob);
                        _uploads.Add(SyncRequest.Put(blob.url, Path.Combine(packed, blob.hash + ".gz"), "application/gzip", QuietMs, AnswerMs));
                    }
                    for (int i = _uploads.Count - 1; i >= 0; i--)
                    {
                        var upload = _uploads[i];
                        if (!upload.isDone)
                            continue;
                        var blob = flying[i];
                        _uploads.RemoveAt(i);
                        flying.RemoveAt(i);
                        if (upload.code >= 200 && upload.code < 300)
                        {
                            sent++;
                            continue;
                        }
                        tried.TryGetValue(blob.hash, out int times);
                        bool refusedForGood = upload.code >= 400 && upload.code < 500 && upload.code != 408 && upload.code != 429;
                        if (failed || expired || (!refusedForGood && !upload.stalled && times + 1 < UploadTries))
                        {
                            tried[blob.hash] = times + 1;
                            waiting.Enqueue(blob);
                            continue;
                        }
                        failed = true;
                        quiet = upload.stalled;
                        refused = upload.code;
                        refusal = upload.code == 0 ? upload.error : upload.text;
                    }
                    Report(sent, total, "collision shapes and network schema");
                    yield return null;
                }
                AbortUploads();
                if (failed || waiting.Count > 0)
                {
                    if (failed && refused >= 400 && refused < 500 && refused != 408 && refused != 429)
                    {
                        BuildSyncReport.Send("upload", build, "blob " + refused + " " + Cut(refusal));
                        yield break;
                    }
                    if (sent > 0 && !quiet)
                    {
                        _wantedBefore = wanted.Count;
                        _outcome = Outcome.Again;
                        yield break;
                    }
                    _halted = quiet;
                    _why = sent + " of " + wanted.Count + " files sent, then: " +
                           (refused != 0 ? refused.ToString() : Cut(refusal ?? (failed ? "no answer" : "the upload links ran out")));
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
                string sentError = _request.error;
                _halted = _request.stalled;
                Done();
                if (sentCode < 200 || sentCode >= 300)
                {
                    if (sentCode >= 400 && sentCode < 500)
                        BuildSyncReport.Send("upload", build, "manifest " + sentCode + " " + Cut(sentText));
                    else
                        _why = "the build description could not be sent: " + (sentCode == 0 ? Cut(sentError) : sentCode.ToString());
                    yield break;
                }

                long completeCode = 0;
                string completeText = null, completeError = null;
                for (int asked = 0; asked < CompleteAsks; asked++)
                {
                    var complete = Post($"{endpoint}/{build}/complete", key, "{}");
                    while (complete.MoveNext())
                        yield return null;
                    completeCode = _request.code;
                    completeText = _request.text;
                    completeError = _request.error;
                    _halted = _request.stalled;
                    Done();
                    if (completeCode != 503 && completeCode != 429)
                        break;
                    var pause = Stopwatch.StartNew();
                    while (pause.ElapsedMilliseconds < CompletePauseMs)
                        yield return null;
                }
                if (completeCode != 200)
                {
                    if (completeCode >= 400 && completeCode < 500 && completeCode != 429)
                        BuildSyncReport.Send("complete", build, Why(completeCode, completeText));
                    else
                        _why = "closing the sync: " + (completeCode == 0 ? Cut(completeError) : Why(completeCode, completeText));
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
            _doing = what + " (" + done + " of " + total + ")";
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

        internal static void Discard(string folder)
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception)
            {
            }
        }

        internal static long Gzip(string path, byte[] data)
        {
            using (var file = File.Create(path))
            using (var gzip = new GZipStream(file, System.IO.Compression.CompressionLevel.Optimal))
                gzip.Write(data, 0, data.Length);
            return new FileInfo(path).Length;
        }

        static IEnumerator Post(string url, string key, string json)
        {
            _request = SyncRequest.Post(url, key, json, QuietMs);
            return Wait(_request);
        }

        static IEnumerator Put(string url, string path)
        {
            _request = SyncRequest.Put(url, path, "application/gzip", QuietMs, AnswerMs);
            return Wait(_request);
        }

        static IEnumerator Wait(SyncRequest request)
        {
            while (!request.isDone)
                yield return null;
        }
    }
}
