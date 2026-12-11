using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// Keeps PurrNet-hosted functions out of game builds (PurrNet Backend docs/CLOUD_CODE_PHASE2_SECURITY_REVIEW.md,
    /// finding 25): a decompiled game must never show server logic or what it holds. Functions live in an assembly built
    /// for the editor only (<see cref="FunctionsFolders"/>), which no player build compiles, on Mono or IL2CPP. Two
    /// checks make that hold: before the build, every functions folder must be editor-only; after the player's scripts
    /// are compiled (before IL2CPP converts them), none of them may use the functions' API.
    /// </summary>
    public sealed class FunctionsBuildGuard : IPreprocessBuildWithReport, IPostBuildPlayerScriptDLLs
    {
        public int callbackOrder => -1000;

        public void OnPreprocessBuild(BuildReport report)
        {
            var refusal = Refusal(FunctionsFolders.Find());
            if (refusal != null) throw new BuildFailedException(refusal);
        }

        public void OnPostBuildPlayerScriptDLLs(BuildReport report)
        {
            var found = new List<string>();
            foreach (var file in report.GetFiles())
            {
                if (!file.path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (UsesFunctionsApi(File.ReadAllBytes(file.path))) found.Add(Path.GetFileName(file.path));
                }
                catch (IOException)
                {
                    // Not one of the player's script assemblies.
                }
            }
            if (found.Count == 0) return;
            throw new BuildFailedException(
                "PurrServices: these player assemblies use PurrNet-hosted functions' API (" + FunctionsFolders.ApiAssembly + "): " +
                string.Join(", ", found) + ". Server code must not ship in a game, where anyone can decompile it. Keep " +
                "[PurrFunction] code in a functions folder (its assembly built for the Editor platform only).");
        }

        /// <summary>Why a build must stop: a functions folder that player builds would compile. Null when none would.</summary>
        public static string Refusal(IEnumerable<FunctionsFolders.Folder> folders)
        {
            var shipped = folders.Where(f => !f.editorOnly).Select(f => f.asmdefPath).ToList();
            if (shipped.Count == 0) return null;
            return "PurrServices: these assemblies hold PurrNet-hosted functions but are built for players too:\n  " +
                   string.Join("\n  ", shipped) +
                   "\nServer code must not ship in a game, where anyone can decompile it. In each, set Platforms to the " +
                   "Editor alone (includePlatforms: [\"Editor\"]); the editor still runs them and deploys them.";
        }

        static readonly byte[] AttributeName = Encoding.ASCII.GetBytes("PurrFunctionAttribute");
        // The assembly reference's name in the metadata string heap, ended by its NUL: "PurrNet.Functions.Something" is
        // another assembly or namespace and does not count.
        static readonly byte[] ApiReference = Encoding.ASCII.GetBytes("\0" + FunctionsFolders.ApiAssembly + "\0");

        /// <summary>
        /// Whether an assembly's bytes name the functions' API: its attribute's type or a reference to its assembly, as the
        /// metadata's string heap holds them. A plain scan: it never loads the assembly.
        /// </summary>
        public static bool UsesFunctionsApi(byte[] assembly) => IndexOf(assembly, AttributeName) >= 0 || IndexOf(assembly, ApiReference) >= 0;

        static int IndexOf(byte[] haystack, byte[] needle)
        {
            for (var i = 0; i <= haystack.Length - needle.Length; i++)
            {
                var j = 0;
                while (j < needle.Length && haystack[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }
    }
}
