using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;
using PurrNet.Services.Capture;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditorInternal;

namespace PurrNet.Services.Editor.Capture
{
    internal static class BuildAssemblies
    {
        public const long MaxKeptBytes = 256L * 1024 * 1024;

        // Not named after the build id: it reads all zeros while scripts compile.
        static string StagingFolder => LongPath.Of("Library/PurrServices/SyncStaging");

        // Unity 2021.2+, then older.
        static readonly string[] ScriptFolders = { "Library/Bee/PlayerScriptAssemblies", "Library/PlayerScriptAssemblies" };

        public static string ScriptFolder()
        {
            foreach (var scripts in ScriptFolders)
            {
                string folder = LongPath.Of(scripts);
                if (Directory.Exists(folder) && Directory.GetFiles(folder, "*.dll").Length > 0)
                    return folder;
            }
            return null;
        }

        public static bool Stage()
        {
            string source = ScriptFolder();
            if (source == null)
                return false;
            Unstage();
            Copy(source, StagingFolder);
            return true;
        }

        internal static void Copy(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var path in Directory.GetFiles(source, "*.dll"))
                File.Copy(path, Path.Combine(target, Path.GetFileName(path)));
        }

        public static void Unstage()
        {
            try
            {
                if (Directory.Exists(StagingFolder))
                    Directory.Delete(StagingFolder, true);
            }
            catch (Exception)
            {
            }
        }

        struct Candidate
        {
            public string file, path, source;
        }

        struct Read
        {
            public string name, version, mvid, hash, codeHash, file, source, reason;
            public byte[] data;
            public long size;
            public List<string> references;
            public bool purrnet, kept, registers;
        }

        /// <returns>Whether the game's own code names the call that registers a network prefab.</returns>
        public static bool Describe(BuildTarget target, PartJson list, PartJson manifest, Action<string, byte[]> keep,
            ISet<string> engineReferences = null)
        {
            var candidates = new List<Candidate>();
            string from = "none";
            string staging = StagingFolder;
            string scripts = Directory.Exists(staging) && Directory.GetFiles(staging, "*.dll").Length > 0 ? staging : ScriptFolder();
            if (scripts != null)
            {
                from = scripts == staging ? "build" : "library";
                foreach (var path in Directory.GetFiles(scripts, "*.dll"))
                    candidates.Add(new Candidate { file = Path.GetFileName(path), path = path, source = "script" });
            }

            var scriptFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates)
                scriptFiles.Add(c.file);
            foreach (var importer in PluginImporter.GetImporters(target))
            {
                if (importer == null || importer.isNativePlugin)
                    continue;
                string assetPath = importer.assetPath;
                if (!assetPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                string file = Path.GetFileName(assetPath);
                if (scriptFiles.Contains(file))
                    continue;
                candidates.Add(new Candidate { file = file, path = LongPath.Of(Path.GetFullPath(assetPath)), source = "precompiled" });
            }

            var read = new List<Read>();
            foreach (var candidate in candidates)
            {
                var entry = new Read { file = candidate.file, source = candidate.source };
                try
                {
                    entry.data = File.ReadAllBytes(candidate.path);
                    entry.size = entry.data.Length;
                    entry.hash = SceneDescriber.Hash(entry.data);
                    entry.codeHash = CodeHash(entry.data);
                    ReadMetadata(ref entry);
                    entry.registers = entry.purrnet && CodePrefabs.Registers(entry.name, entry.data);
                }
                catch (Exception)
                {
                    entry.reason = "unreadable";
                }
                if (entry.name == null)
                    entry.name = Path.GetFileNameWithoutExtension(candidate.file);
                if (entry.reason == null && ProvidedByRuntime(entry.name))
                    entry.reason = "runtime";
                read.Add(entry);
            }

            var reached = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<Read>();
            foreach (var entry in read)
            {
                if (entry.source == "script")
                    queue.Enqueue(entry);
            }
            while (queue.Count > 0)
            {
                var next = queue.Dequeue();
                if (next.references == null)
                    continue;
                foreach (var reference in next.references)
                {
                    if (!reached.Add(reference))
                        continue;
                    foreach (var entry in read)
                    {
                        if (entry.source == "precompiled" && entry.name == reference)
                            queue.Enqueue(entry);
                    }
                }
            }
            for (int i = 0; i < read.Count; i++)
            {
                var entry = read[i];
                if (entry.source == "precompiled" && entry.reason == null && !reached.Contains(entry.name))
                {
                    entry.reason = "unreferenced";
                    read[i] = entry;
                }
            }

            read.Sort((a, b) =>
            {
                int rank = Rank(a).CompareTo(Rank(b));
                return rank != 0 ? rank : a.size.CompareTo(b.size);
            });

            long kept = 0;
            var keptNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < read.Count; i++)
            {
                var entry = read[i];
                if (entry.reason == null)
                {
                    if (kept + entry.data.Length > MaxKeptBytes)
                        entry.reason = "cap";
                    else
                    {
                        kept += entry.data.Length;
                        entry.kept = true;
                        keptNames.Add(entry.name);
                        keep(entry.hash, entry.data);
                    }
                }
                entry.data = null;
                read[i] = entry;
            }

            var missing = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var entry in read)
            {
                if (!entry.kept || entry.references == null)
                    continue;
                foreach (var reference in entry.references)
                {
                    if (IsEngine(reference) || (!keptNames.Contains(reference) && ShipsWithEngine(reference)))
                        engineReferences?.Add(reference);
                    else if (!keptNames.Contains(reference) && !ProvidedByRuntime(reference))
                        missing.Add(reference);
                }
            }

            read.Sort((a, b) => string.CompareOrdinal(a.name, b.name));
            foreach (var entry in read)
            {
                list.BeginObject().Prop("name", entry.name).Prop("file", entry.file).Prop("source", entry.source)
                    .Prop("size", entry.size).Prop("kept", entry.kept);
                if (entry.hash != null)
                    list.Prop("hash", entry.hash);
                if (entry.codeHash != null)
                    list.Prop("codeHash", entry.codeHash);
                if (entry.version != null)
                    list.Prop("version", entry.version);
                if (entry.mvid != null)
                    list.Prop("mvid", entry.mvid);
                if (entry.reason != null)
                    list.Prop("reason", entry.reason);
                if (entry.references != null)
                {
                    list.Key("references").BeginArray();
                    foreach (var reference in entry.references)
                        list.Value(reference);
                    list.EndArray();
                }
                list.EndObject();
            }

            manifest.Prop("from", from).Prop("keptBytes", kept);
            manifest.Key("missing").BeginArray();
            foreach (var name in missing)
                manifest.Value(name);
            manifest.EndArray();
            return read.Exists(entry => entry.kept && entry.registers);
        }

        static int Rank(Read entry)
        {
            if (entry.name.StartsWith("PurrNet.", StringComparison.Ordinal) || entry.name == "PurrNet")
                return 0;
            return entry.purrnet ? 1 : 2;
        }

        public static void DescribeEngine(IEnumerable<string> names, PartJson list, Action<string, byte[]> keep)
        {
            string folder = engineFolder;
            var pending = new Queue<string>(names);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var found = new SortedDictionary<string, Read>(StringComparer.Ordinal);
            while (pending.Count > 0)
            {
                string name = pending.Dequeue();
                if (!seen.Add(name) || !(IsEngine(name) || ShipsWithEngine(name)) || name.StartsWith("UnityEditor", StringComparison.Ordinal))
                    continue;
                string path = Path.Combine(folder, name + ".dll");
                if (!File.Exists(path))
                    continue;
                var entry = new Read { file = name + ".dll", source = "engine" };
                try
                {
                    entry.data = File.ReadAllBytes(path);
                    entry.size = entry.data.Length;
                    entry.hash = SceneDescriber.Hash(entry.data);
                    ReadMetadata(ref entry);
                }
                catch (Exception)
                {
                    continue;
                }
                foreach (var reference in entry.references)
                    pending.Enqueue(reference);
                keep(entry.hash, entry.data);
                entry.data = null;
                found[name] = entry;
            }

            foreach (var entry in found.Values)
                list.BeginObject().Prop("name", entry.name ?? Path.GetFileNameWithoutExtension(entry.file))
                    .Prop("file", entry.file).Prop("size", entry.size).Prop("hash", entry.hash).EndObject();
        }

        static void ReadMetadata(ref Read entry)
        {
            using var stream = new MemoryStream(entry.data, false);
            using var module = ModuleDefinition.ReadModule(stream, new ReaderParameters(ReadingMode.Deferred) { ReadSymbols = false });
            entry.name = module.Assembly?.Name?.Name;
            entry.version = module.Assembly?.Name?.Version?.ToString();
            entry.mvid = module.Mvid.ToString("N");
            entry.references = new List<string>();
            foreach (var reference in module.AssemblyReferences)
            {
                entry.references.Add(reference.Name);
                if (reference.Name == "PurrNet.Runtime")
                    entry.purrnet = true;
            }
            entry.references.Sort(StringComparer.Ordinal);
        }

        /// <summary>Hash with per-compile PE fields blanked, so the same code hashes the same on any machine.</summary>
        public static string CodeHash(byte[] data)
        {
            try
            {
                var b = (byte[])data.Clone();
                int pe = I32(b, 0x3C);
                W32(b, pe + 8, 0);
                int opt = pe + 24;
                int dirs = opt + (U16(b, opt) == 0x10B ? 96 : 112);
                int sectionCount = U16(b, pe + 6);
                int sections = opt + U16(b, pe + 20);
                W32(b, opt + 64, 0);

                int Offset(int rva)
                {
                    for (int i = 0; i < sectionCount; i++)
                    {
                        int s = sections + i * 40;
                        int virtualSize = I32(b, s + 8), va = I32(b, s + 12), rawSize = I32(b, s + 16), raw = I32(b, s + 20);
                        if (rva >= va && rva < va + Math.Max(virtualSize, rawSize))
                            return rva - va + raw;
                    }
                    throw new FormatException("rva outside every section");
                }

                int debugRva = I32(b, dirs + 6 * 8), debugSize = I32(b, dirs + 6 * 8 + 4);
                if (debugRva != 0)
                {
                    int debug = Offset(debugRva);
                    for (int i = 0; i < debugSize / 28; i++)
                    {
                        int e = debug + i * 28;
                        W32(b, e + 4, 0);
                        int size = I32(b, e + 16), pointer = I32(b, e + 24);
                        Array.Clear(b, pointer, size);
                    }
                }

                int clr = Offset(I32(b, dirs + 14 * 8));
                int metadata = Offset(I32(b, clr + 8));
                int p = metadata + 16 + I32(b, metadata + 12) + 2;
                int streams = U16(b, p);
                p += 2;
                for (int i = 0; i < streams; i++)
                {
                    int offset = I32(b, p), size = I32(b, p + 4);
                    int end = Array.IndexOf(b, (byte)0, p + 8);
                    string streamName = System.Text.Encoding.ASCII.GetString(b, p + 8, end - p - 8);
                    p = (end + 4) & ~3;
                    if (streamName == "#GUID")
                        Array.Clear(b, metadata + offset, size);
                }
                return SceneDescriber.Hash(b);
            }
            catch (Exception)
            {
                return null;
            }
        }

        static int I32(byte[] b, int at) => BitConverter.ToInt32(b, at);
        static int U16(byte[] b, int at) => BitConverter.ToUInt16(b, at);
        static void W32(byte[] b, int at, int value) => BitConverter.GetBytes(value).CopyTo(b, at);

        public static bool ProvidedByRuntime(string name) =>
            name == "mscorlib" || name == "netstandard" || name == "System" || name == "Microsoft.CSharp" ||
            name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Mono.", StringComparison.Ordinal) ||
            name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal);

        public static bool IsEngine(string name) =>
            name == "UnityEngine" || name.StartsWith("UnityEditor", StringComparison.Ordinal) ||
            (name.StartsWith("UnityEngine.", StringComparison.Ordinal) && name.EndsWith("Module", StringComparison.Ordinal));

        static string _engineFolder;

        internal static string engineFolder => _engineFolder ??= FindEngine();

        static string FindEngine()
        {
            var folders = new List<string>();
            try
            {
                folders.Add(Path.GetDirectoryName(InternalEditorUtility.GetEngineCoreModuleAssemblyPath()));
            }
            catch (Exception)
            {
            }
            try
            {
                foreach (var path in CompilationPipeline.GetPrecompiledAssemblyPaths(CompilationPipeline.PrecompiledAssemblySources.UnityEngine))
                {
                    if (Path.GetFileName(path) == "UnityEngine.CoreModule.dll")
                        folders.Add(Path.GetDirectoryName(path));
                }
            }
            catch (Exception)
            {
            }
            try
            {
                folders.Add(Path.GetDirectoryName(typeof(UnityEngine.Object).Assembly.Location));
            }
            catch (Exception)
            {
            }
            string contents = EditorApplication.applicationContentsPath;
            folders.Add(Path.Combine(contents, "Managed", "UnityEngine"));
            folders.Add(Path.Combine(contents, "Resources", "Scripting", "Managed", "UnityEngine"));
            return FirstWithEngine(folders) ?? Path.Combine(contents, "Managed", "UnityEngine");
        }

        internal static string FirstWithEngine(IEnumerable<string> folders)
        {
            foreach (var folder in folders)
            {
                if (!string.IsNullOrEmpty(folder) && File.Exists(Path.Combine(folder, "UnityEngine.CoreModule.dll")))
                    return folder;
            }
            return null;
        }

        public static bool ShipsWithEngine(string name)
        {
            if (!name.StartsWith("Unity.", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
            try
            {
                return File.Exists(Path.Combine(engineFolder, name + ".dll"));
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
