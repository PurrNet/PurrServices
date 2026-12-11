using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// Where a project's PurrNet-hosted functions live: a folder with an assembly definition that references
    /// <see cref="ApiAssembly"/> and is built for the editor only (PurrNet Backend docs/CLOUD_CODE_DESIGN.md, "(c) and
    /// (d)"). The editor compiles and runs them; player builds leave them out, so server code never ships in a game, on
    /// Mono or IL2CPP alike. A deploy uploads the folder's <c>.cs</c> files, which the hosting compiles against the same API.
    /// </summary>
    public static class FunctionsFolders
    {
        /// <summary>The functions' API in the editor: the same source the hosting compiles studio code against.</summary>
        public const string ApiAssembly = "PurrNet.Functions";
        public const string DefaultFolder = "Assets/PurrFunctions";

        /// <summary>The hosting builder's bounds (PurrBuilder): checked here so a deploy that would be refused is never sent.</summary>
        public const int MaxFiles = 200;
        public const int MaxSourceBytes = 1024 * 1024;
        static readonly Regex FileNameRe = new Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]*(/[A-Za-z0-9_][A-Za-z0-9_.\-]*)*\.cs$", RegexOptions.CultureInvariant);

        public sealed class Folder
        {
            /// <summary>The assembly's name, from its asmdef.</summary>
            public string name;
            public string asmdefPath;
            /// <summary>Where its source is (the asmdef's folder).</summary>
            public string directory;
            /// <summary>Built for the editor only: what keeps it out of player builds.</summary>
            public bool editorOnly;
        }

        public sealed class SourceFile
        {
            [JsonProperty("path")] public string path;
            [JsonProperty("text")] public string text;
        }

        public sealed class Collected
        {
            public readonly List<SourceFile> files = new List<SourceFile>();
            /// <summary>Why the folder cannot be deployed as it is; empty when it can.</summary>
            public readonly List<string> problems = new List<string>();
            public int bytes;
        }

        /// <summary>Whether an asmdef (its JSON) references the functions' API, by name or by the GUID <paramref name="guidToName"/> resolves.</summary>
        public static bool ReferencesFunctions(string asmdefJson, Func<string, string> guidToName)
        {
            var asmdef = Parse(asmdefJson);
            if (!(asmdef?["references"] is JArray references)) return false;
            foreach (var reference in references)
            {
                if (reference.Type != JTokenType.String) continue;
                var value = (string)reference;
                var name = value.StartsWith("GUID:", StringComparison.Ordinal) ? guidToName?.Invoke(value.Substring(5)) : value;
                if (name == ApiAssembly) return true;
            }
            return false;
        }

        /// <summary>Built for the editor alone: <c>includePlatforms</c> is exactly <c>["Editor"]</c>. Excluding platforms is not enough: a new one would build it.</summary>
        public static bool IsEditorOnly(string asmdefJson)
        {
            var asmdef = Parse(asmdefJson);
            return asmdef?["includePlatforms"] is JArray platforms && platforms.Count == 1 && (string)platforms[0] == "Editor";
        }

        /// <summary>Every functions folder of the project (Assets and embedded packages).</summary>
        public static List<Folder> Find()
        {
            var found = new List<Folder>();
            foreach (var guid in AssetDatabase.FindAssets("t:AssemblyDefinitionAsset", new[] { "Assets", "Packages" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || !path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase)) continue;
                string json;
                try
                {
                    json = File.ReadAllText(path);
                }
                catch (IOException)
                {
                    continue;
                }
                var name = (string)Parse(json)?["name"];
                // The API itself references nothing of the kind; a package's own is never a studio's folder.
                if (name == null || name == ApiAssembly || !ReferencesFunctions(json, AsmdefNameOfGuid)) continue;
                found.Add(new Folder { name = name, asmdefPath = path, directory = Path.GetDirectoryName(path)?.Replace('\\', '/'), editorOnly = IsEditorOnly(json) });
            }
            return found.OrderBy(f => f.asmdefPath, StringComparer.Ordinal).ToList();
        }

        static string AsmdefNameOfGuid(string guid)
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                return (string)Parse(File.ReadAllText(path))?["name"];
            }
            catch (IOException)
            {
                return null;
            }
        }

        /// <summary>
        /// The <c>.cs</c> files of the folder, by path relative to it with <c>/</c>, in order: not those under another
        /// asmdef inside it, nor under folders Unity ignores (<c>.name</c>, <c>name~</c>). With what the hosting would refuse.
        /// </summary>
        public static Collected Collect(string directory)
        {
            var collected = new Collected();
            var root = Path.GetFullPath(directory);
            var paths = new List<string>();
            Walk(root, root, paths, true);
            paths.Sort(StringComparer.Ordinal);
            foreach (var relative in paths)
            {
                if (!FileNameRe.IsMatch(relative))
                {
                    collected.problems.Add($"{relative}: the hosting takes letters, digits, '_', '.' and '-' in file and folder names (no spaces).");
                    continue;
                }
                var text = File.ReadAllText(Path.Combine(root, relative));
                collected.bytes += Encoding.UTF8.GetByteCount(text);
                collected.files.Add(new SourceFile { path = relative, text = text });
            }
            if (paths.Count == 0) collected.problems.Add("The folder has no .cs files: there is nothing to deploy.");
            if (paths.Count > MaxFiles) collected.problems.Add($"{paths.Count} files: the hosting takes at most {MaxFiles} in a deploy.");
            if (collected.bytes > MaxSourceBytes) collected.problems.Add($"{collected.bytes / 1024} KB of source: the hosting takes at most 1 MB in a deploy.");
            return collected;
        }

        /// <summary>
        /// The source's hash as the backend works it out (<c>sourceSha256</c> in PurrNet Backend's src/hosting/source.ts):
        /// paths sorted by code unit, each path and text prefixed with its UTF-8 byte length. A version whose
        /// <c>sourceSha256</c> equals it was built from exactly these files.
        /// </summary>
        public static string SourceSha256(IEnumerable<SourceFile> files)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            var buffer = new List<byte>(Encoding.UTF8.GetBytes("purr-hosted-source-v1\n"));
            foreach (var file in files.OrderBy(f => f.path, StringComparer.Ordinal))
            {
                var path = Encoding.UTF8.GetBytes(file.path ?? "");
                var text = Encoding.UTF8.GetBytes(file.text ?? "");
                buffer.AddRange(Encoding.ASCII.GetBytes(path.Length + ":"));
                buffer.AddRange(path);
                buffer.AddRange(Encoding.ASCII.GetBytes(text.Length + ":"));
                buffer.AddRange(text);
            }
            var hash = sha.ComputeHash(buffer.ToArray());
            var hex = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) hex.Append(b.ToString("x2"));
            return hex.ToString();
        }

        static void Walk(string root, string directory, List<string> paths, bool top)
        {
            // Another assembly inside the folder is not part of it.
            if (!top && Directory.EnumerateFiles(directory, "*.asmdef").Any()) return;
            foreach (var file in Directory.EnumerateFiles(directory, "*.cs"))
                paths.Add(file.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/'));
            foreach (var sub in Directory.EnumerateDirectories(directory))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith("~", StringComparison.Ordinal)) continue;
                Walk(root, sub, paths, false);
            }
        }

        /// <summary>
        /// Makes a functions folder: an asmdef for the editor alone that references the API and the PurrServices
        /// client (no UnityEngine: the hosting has none), and an example function. Never over an existing folder.
        /// Returns the asmdef's path.
        /// </summary>
        public static string CreateFolder(string directory, string assemblyName)
        {
            if (Directory.Exists(directory) && Directory.EnumerateFileSystemEntries(directory).Any())
                throw new InvalidOperationException($"{directory} already exists: pick another folder");
            Directory.CreateDirectory(directory);
            var asmdef = new JObject
            {
                ["name"] = assemblyName,
                ["rootNamespace"] = "",
                ["references"] = new JArray(ApiAssembly, "PurrServices.Runtime"),
                ["includePlatforms"] = new JArray("Editor"),
                ["excludePlatforms"] = new JArray(),
                ["allowUnsafeCode"] = false,
                ["overrideReferences"] = true,
                ["precompiledReferences"] = new JArray("Newtonsoft.Json.dll"),
                ["autoReferenced"] = false,
                ["defineConstraints"] = new JArray(),
                ["versionDefines"] = new JArray(),
                ["noEngineReferences"] = true,
            };
            var asmdefPath = Path.Combine(directory, assemblyName + ".asmdef");
            File.WriteAllText(asmdefPath, asmdef.ToString(Formatting.Indented));
            File.WriteAllText(Path.Combine(directory, "ExampleFunctions.cs"), Example);
            return asmdefPath.Replace('\\', '/');
        }

        const string Example = @"using PurrNet.Functions;

// PurrNet-hosted functions. This folder is built for the editor only: none of it is in your game's builds.
// Deploy it from Tools > PurrNet > PurrBackend. Games call a function with PurrServices.functions.
public static class ExampleFunctions
{
    public class HelloArgs
    {
        public string name;
    }

    [PurrFunction(""hello"")]
    public static string Hello(FunctionContext ctx, HelloArgs args)
    {
        ctx.Log(""hello from "" + ctx.playerId);
        return ""Hello, "" + (string.IsNullOrEmpty(args?.name) ? ""player"" : args.name) + ""!"";
    }
}
";

        static JObject Parse(string json)
        {
            try
            {
                return JToken.Parse(json) as JObject;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
