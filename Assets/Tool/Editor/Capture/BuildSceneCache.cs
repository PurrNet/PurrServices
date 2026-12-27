using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using PurrNet.Transports;
using UnityEditor;
#if UNITY_7000_0_OR_NEWER
using UnityEditor.Build.Content;
#endif
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PurrNet.Services.Editor.Capture
{
    internal static class BuildSceneCache
    {
        internal const int Format = 2;

        internal const string DefaultFolder = "Library/PurrServices/SceneCache";
        internal static string root = DefaultFolder;
        static string Folder => LongPath.Of(root);
        static string BlobFolder => Path.Combine(Folder, "blobs");
        internal static string StateFile => Path.Combine(Folder, "building.txt");
        const string SceneFile = "scene.json";
        const string ManagersFile = "managers.txt";
        const string BlobsFile = "blobs.tsv";
        const string PartialFile = "partial";
        const string IndexPrefix = "{\"index\":-1,";
        const int KeepEntries = 512;
        static string ContentFile => Path.Combine(Folder, "content.tsv");

        internal sealed class Entry
        {
            public string scene;
            public bool partial;
            public readonly List<string> managers = new List<string>();
            public readonly List<(string hash, string kind, byte[] data)> blobs = new List<(string, string, byte[])>();
        }

        static readonly Regex BlobName = new Regex("\"([0-9a-f]{64})\"", RegexOptions.CultureInvariant);

        static bool _listening;
        static bool _full;
        static readonly Stopwatch _time = new Stopwatch();

        internal static long describeMs => _time.ElapsedMilliseconds;

        internal static void Begin(bool listen, bool full)
        {
            _listening = listen;
            _full = full;
            _time.Reset();
            try
            {
                // Scene imports can run in an import worker process, which only sees this file.
                Directory.CreateDirectory(Folder);
                File.WriteAllText(StateFile, (listen ? "1" : "0") + "\t" + (full ? "1" : "0"));
            }
            catch (Exception)
            {
            }
        }

        internal static void End()
        {
            _listening = false;
            try
            {
                File.Delete(StateFile);
            }
            catch (Exception)
            {
            }
            try
            {
                Prune();
            }
            catch (Exception)
            {
            }
        }

        static bool Listening(out bool full)
        {
            full = _full;
            if (_listening)
                return true;
            return AssetDatabase.IsAssetImportWorkerProcess() && ReadState(out full);
        }

        internal static bool ReadState(out bool full)
        {
            full = false;
            try
            {
                var state = File.Exists(StateFile) ? File.ReadAllText(StateFile).Split('\t') : null;
                if (state == null || state.Length < 2 || state[0] != "1")
                    return false;
                full = state[1] == "1";
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static void Describe(Scene scene)
        {
            if (Listening(out bool full))
                Describe(scene, full);
        }

        internal static void DescribeForContent(Scene scene)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                return;
            if (_listening)
            {
                NoteContent(scene.path, Describe(scene, _full));
                return;
            }
            try
            {
                if (!PurrServicesProjectLink.isBuildLinked && !BuildSync.dryRun)
                    return;
                if (!BuildSync.dryRun && BuildSyncWanted.Read(PurrServicesProjectLink.buildProjectId) == false)
                    return;
            }
            catch (Exception)
            {
                return;
            }
            NoteContent(scene.path, Describe(scene, true));
        }

        /// <summary>
        /// The project's scenes that were put in asset bundles, with the entry each was last described under.
        /// </summary>
        internal static List<(string path, string key)> ContentScenes()
        {
            var scenes = new List<(string, string)>();
            foreach (var line in ReadLines(ContentFile))
            {
                var parts = line.Split('\t');
                if (parts.Length == 2 && File.Exists(parts[0]))
                    scenes.Add((parts[0], parts[1]));
            }
            return scenes;
        }

        internal static void NoteContent(string scenePath, string key)
        {
            if (string.IsNullOrEmpty(scenePath))
                return;
            try
            {
                var lines = new StringBuilder();
                foreach (var scene in ContentScenes())
                {
                    if (scene.path != scenePath)
                        lines.Append(scene.path).Append('\t').Append(scene.key).Append('\n');
                }
                lines.Append(scenePath).Append('\t').Append(key).Append('\n');
                Directory.CreateDirectory(Folder);
                File.WriteAllText(ContentFile, lines.ToString());
            }
            catch (Exception)
            {
            }
        }

        static string Describe(Scene scene, bool full)
        {
            if (string.IsNullOrEmpty(scene.path))
                return null;
            string key = null;
            _time.Start();
            try
            {
                key = Key(scene.path);
                string folder = EntryFolder(key);
                bool known = Directory.Exists(folder);
                bool fully = full && (Application.isBatchMode || _time.Elapsed.TotalSeconds < BuildSync.SceneBudgetSeconds);
                if (known && (!fully || !File.Exists(Path.Combine(folder, PartialFile))))
                    return key;

                var describer = new SceneDescriber();
                var managers = new List<string>();
                string json = BuildSync.DescribeScene(describer, scene, -1, !fully, managers);
                Store(folder, json, managers, describer.blobs, !fully);
            }
            catch (Exception)
            {
            }
            finally
            {
                _time.Stop();
            }
            return key;
        }

        internal static void Keep(string scenePath, string json, List<string> managers,
            Dictionary<string, (string kind, byte[] data)> blobs, bool partial)
        {
            try
            {
                if (string.IsNullOrEmpty(scenePath) || !json.StartsWith(IndexPrefix, StringComparison.Ordinal))
                    return;
                var used = new Dictionary<string, (string kind, byte[] data)>();
                foreach (Match match in BlobName.Matches(json))
                {
                    string hash = match.Groups[1].Value;
                    if (blobs.TryGetValue(hash, out var blob))
                        used[hash] = blob;
                }
                Store(EntryFolder(Key(scenePath)), json, managers, used, partial);
            }
            catch (Exception)
            {
            }
        }

        internal static string WithIndex(string json, int index)
        {
            if (json == null || !json.StartsWith(IndexPrefix, StringComparison.Ordinal))
                return null;
            return "{\"index\":" + index.ToString(CultureInfo.InvariantCulture) + "," + json.Substring(IndexPrefix.Length);
        }

        internal static bool TryRead(string scenePath, int index, out Entry entry)
        {
            entry = null;
            return !string.IsNullOrEmpty(scenePath) && TryReadKey(Key(scenePath), index, out entry);
        }

        internal static bool TryReadKey(string key, int index, out Entry entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(key))
                return false;
            string folder = EntryFolder(key);
            string sceneFile = Path.Combine(folder, SceneFile);
            if (!File.Exists(sceneFile))
                return false;

            string json = WithIndex(File.ReadAllText(sceneFile), index);
            if (json == null)
                return false;
            var read = new Entry
            {
                scene = json,
                partial = File.Exists(Path.Combine(folder, PartialFile)),
            };

            foreach (var line in ReadLines(Path.Combine(folder, ManagersFile)))
                read.managers.Add(line);
            foreach (var line in ReadLines(Path.Combine(folder, BlobsFile)))
            {
                var parts = line.Split('\t');
                string blob = parts.Length == 2 ? Path.Combine(BlobFolder, parts[0]) : null;
                if (blob == null || !File.Exists(blob))
                    return false;
                read.blobs.Add((parts[0], parts[1], File.ReadAllBytes(blob)));
            }

            try
            {
                Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow);
            }
            catch (Exception)
            {
                // ignored
            }
            entry = read;
            return true;
        }

        internal static string Key(string scenePath)
        {
            var dependencies = AssetDatabase.GetDependencies(scenePath, true);
            Array.Sort(dependencies, StringComparer.Ordinal);
            var hash = new Hash128();
            hash.Append(SceneDescriber.Version);
            hash.Append(Format);
            foreach (var dependency in dependencies)
            {
                if (IsCode(dependency))
                    continue;
                hash.Append(dependency);
                hash.Append(AssetDatabase.GetAssetDependencyHash(dependency).ToString());
            }
            return hash.ToString();
        }

        static bool IsCode(string path) =>
            path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

        internal static bool Has(string scenePath)
        {
            try
            {
                return !string.IsNullOrEmpty(scenePath) && File.Exists(Path.Combine(EntryFolder(Key(scenePath)), SceneFile));
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool HasFull(string scenePath)
        {
            try
            {
                return !string.IsNullOrEmpty(scenePath) && HasFullKey(Key(scenePath));
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool HasFullKey(string key)
        {
            try
            {
                if (string.IsNullOrEmpty(key))
                    return false;
                string folder = EntryFolder(key);
                if (!File.Exists(Path.Combine(folder, SceneFile)) || File.Exists(Path.Combine(folder, PartialFile)))
                    return false;
                foreach (var line in ReadLines(Path.Combine(folder, BlobsFile)))
                {
                    if (!File.Exists(Path.Combine(BlobFolder, line.Split('\t')[0])))
                        return false;
                }
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        static string EntryFolder(string key) => Path.Combine(Folder, key);

        static IEnumerable<string> ReadLines(string path)
        {
            if (!File.Exists(path))
                yield break;
            foreach (var line in File.ReadAllLines(path))
            {
                if (line.Length > 0)
                    yield return line;
            }
        }

        static void Store(string folder, string scene, List<string> managers,
            Dictionary<string, (string kind, byte[] data)> blobs, bool partial)
        {
            string unique = "." + Process.GetCurrentProcess().Id + ".tmp";
            Directory.CreateDirectory(BlobFolder);
            var list = new StringBuilder();
            foreach (var blob in blobs)
            {
                string file = Path.Combine(BlobFolder, blob.Key);
                if (!File.Exists(file))
                {
                    File.WriteAllBytes(file + unique, blob.Value.data);
                    try
                    {
                        File.Move(file + unique, file);
                    }
                    catch (IOException)
                    {
                        File.Delete(file + unique);
                    }
                }
                list.Append(blob.Key).Append('\t').Append(blob.Value.kind).Append('\n');
            }

            string temp = folder + unique;
            if (Directory.Exists(temp))
                Directory.Delete(temp, true);
            Directory.CreateDirectory(temp);
            File.WriteAllText(Path.Combine(temp, SceneFile), scene);
            File.WriteAllText(Path.Combine(temp, ManagersFile), string.Join("\n", managers));
            File.WriteAllText(Path.Combine(temp, BlobsFile), list.ToString());
            if (partial)
                File.WriteAllText(Path.Combine(temp, PartialFile), "");
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
            Directory.Move(temp, folder);
        }

        static void Prune()
        {
            if (!Directory.Exists(Folder))
                return;
            var entries = new List<DirectoryInfo>();
            foreach (var folder in new DirectoryInfo(Folder).GetDirectories())
            {
                if (folder.Name != "blobs" && !folder.Name.EndsWith(".tmp", StringComparison.Ordinal))
                    entries.Add(folder);
            }
            if (entries.Count <= KeepEntries)
                return;

            entries.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            for (int i = KeepEntries; i < entries.Count; i++)
                entries[i].Delete(true);

            var used = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < KeepEntries; i++)
            {
                foreach (var line in ReadLines(Path.Combine(entries[i].FullName, BlobsFile)))
                    used.Add(line.Split('\t')[0]);
            }
            if (!Directory.Exists(BlobFolder))
                return;
            foreach (var blob in Directory.GetFiles(BlobFolder))
            {
                if (!used.Contains(Path.GetFileName(blob)))
                    File.Delete(blob);
            }
        }
    }

#if UNITY_7000_0_OR_NEWER
    internal sealed class BuildScenePostprocessor : AssetPostprocessor
    {
        public override uint GetVersion() => (uint)(SceneDescriber.Version * 1000 + BuildSceneCache.Format);

        void OnProcessScene(Scene scene, SceneImportContext sceneContext)
        {
            if (sceneContext.loadingReason == ProcessSceneMode.PlayerBuild)
                BuildSceneCache.Describe(scene);
        }
    }
#endif
}
