using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;
using PurrNet.Services.Capture;
using UnityEditor;

namespace PurrNet.Services.Editor.Capture
{
    /// <summary>
    /// The managed code a player build runs, kept so its traffic can be read later by the build's own code: every
    /// script assembly as the player got it (after code generation, so PurrNet's generated packers are in it), PurrNet
    /// itself included, and every managed plugin DLL the build ships for its platform. Only what any reader brings
    /// along is left out: Unity's engine modules and .NET's own libraries.
    /// <para>
    /// Unity deletes the player's script assemblies when the build ends, so they are copied while they exist
    /// (<see cref="Stage"/>, right after they are compiled) and described from that copy once the build is done.
    /// Script assemblies are compiled deterministically: one that did not change has the same hash in every build and
    /// is sent once.
    /// </para>
    /// </summary>
    internal static class BuildAssemblies
    {
        /// <summary>The most bytes of assemblies one build keeps. Anything past it is listed with <c>reason: "cap"</c>.</summary>
        public const long MaxKeptBytes = 256L * 1024 * 1024;

        /// <summary>
        /// The copy of the build in progress. One build runs at a time, and the build's id is not known yet when its
        /// scripts are compiled (it reads all zeros then), so the copy is not named after it.
        /// </summary>
        public const string StagingFolder = "Library/PurrServices/SyncStaging";

        /// <summary>Where Unity puts the player's script assemblies during a build: Unity 2021.2 and newer, then older.</summary>
        static readonly string[] ScriptFolders = { "Library/Bee/PlayerScriptAssemblies", "Library/PlayerScriptAssemblies" };

        public static string ScriptFolder()
        {
            foreach (var folder in ScriptFolders)
            {
                if (Directory.Exists(folder) && Directory.GetFiles(folder, "*.dll").Length > 0)
                    return folder;
            }
            return null;
        }

        /// <summary>Copies the player's script assemblies while they exist. False when Unity has not left them where expected.</summary>
        public static bool Stage()
        {
            string source = ScriptFolder();
            if (source == null)
                return false;
            Unstage();
            Directory.CreateDirectory(StagingFolder);
            foreach (var path in Directory.GetFiles(source, "*.dll"))
                File.Copy(path, Path.Combine(StagingFolder, Path.GetFileName(path)));
            return true;
        }

        /// <summary>Removes the copy: when a build ends, and when one starts (a build that crashed left its copy behind).</summary>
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
            public bool purrnet, kept;
        }

        /// <summary>
        /// Lists every assembly of the build in <paramref name="list"/> and hands the ones kept to
        /// <paramref name="keep"/> (hash, bytes). Writes into <paramref name="manifest"/>: where the script assemblies
        /// came from (<c>from</c>: build, library or none), how many bytes were kept (<c>keptBytes</c>), and the references no kept assembly
        /// and no reader provides (<c>missing</c>).
        /// </summary>
        public static void Describe(BuildTarget target, PartJson list, PartJson manifest, Action<string, byte[]> keep)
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
                // A script assembly of the same name is what the player loads.
                if (scriptFiles.Contains(file))
                    continue;
                candidates.Add(new Candidate { file = file, path = Path.GetFullPath(assetPath), source = "precompiled" });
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

            // A plugin DLL compatible with the platform is shipped, but only one the player's code reaches can matter:
            // the rest (an editor tool's Roslyn, a test framework) is listed, not sent. Reached = referenced by a
            // script assembly, or by a plugin so referenced.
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

            // PurrNet first, then whatever uses it, then the rest; smaller first inside each group. A build past the cap
            // loses the assemblies least likely to say anything about its traffic.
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
                    if (!keptNames.Contains(reference) && !ProvidedByRuntime(reference) && !IsEngine(reference))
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
        }

        static int Rank(Read entry)
        {
            if (entry.name.StartsWith("PurrNet.", StringComparison.Ordinal) || entry.name == "PurrNet")
                return 0;
            return entry.purrnet ? 1 : 2;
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

        /// <summary>
        /// The hash of an assembly's code: the file with the fields every compile stamps for its own project blanked
        /// (the COFF timestamp, the PE checksum, the debug directory and what it points to, the MVID heap). Unity
        /// compiles deterministically, but those fields come from a hash that includes the project's path on disk, so
        /// the same code built in two places differs in about 72 bytes and nowhere else. Two assemblies with the same
        /// code hash hold the same code, whoever built them. Null when the file is not a .NET assembly this can read.
        /// </summary>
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

        /// <summary>.NET's own libraries: whatever reads the assemblies runs on a .NET that has them.</summary>
        public static bool ProvidedByRuntime(string name) =>
            name == "mscorlib" || name == "netstandard" || name == "System" || name == "Microsoft.CSharp" ||
            name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Mono.", StringComparison.Ordinal) ||
            name.StartsWith("Microsoft.Win32.", StringComparison.Ordinal);

        /// <summary>Unity's engine (its modules), which a reader stands in for; package code compiled from source is not this.</summary>
        public static bool IsEngine(string name) =>
            name == "UnityEngine" || name.StartsWith("UnityEditor", StringComparison.Ordinal) ||
            (name.StartsWith("UnityEngine.", StringComparison.Ordinal) && name.EndsWith("Module", StringComparison.Ordinal));
    }
}
