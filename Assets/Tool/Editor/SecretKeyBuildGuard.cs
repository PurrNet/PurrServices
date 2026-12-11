using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// Finds project secret keys (<c>sk_...</c>) and admin keys (<c>ak_...</c>) in text. A secret
    /// key lets its holder act on every player of a project, so it belongs on a trusted server; an
    /// admin key changes the project's configuration, so it belongs to the studio's own tooling.
    /// Both are supplied at runtime (an environment variable, a launch argument): never in a
    /// project's files, where they end up in every build and in version control.
    /// </summary>
    public static class SecretKeyScanner
    {
        // Exactly what the service issues: the prefix and 32 random bytes in lower-case hex.
        static readonly Regex SecretKey = new Regex("(?:sk|ak)_[0-9a-f]{64}", RegexOptions.Compiled);

        // Any key with a secret or admin prefix, of any shape: a self-hosted backend's "sk_local" is still a key that
        // must not be a game client's key.
        static readonly Regex AnySecretPrefix = new Regex("(?<![A-Za-z0-9_])(?:sk|ak)_[A-Za-z0-9_]+", RegexOptions.Compiled);

        // Every type that is shipped as text, or that holds serialized strings (scenes, prefabs, assets), whatever its
        // size: a scene with a key in a serialized field is often larger than any limit that would be picked.
        static readonly HashSet<string> TextExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".json", ".txt", ".xml", ".yaml", ".yml", ".asset", ".prefab", ".unity", ".asmdef", ".md", ".csv", ".ini", ".cfg", ".env", ".bytes",
            ".jslib", ".jspre", ".js", ".html", ".htm", ".java", ".kt", ".gradle", ".properties", ".plist", ".m", ".mm", ".h", ".c", ".cpp",
            ".controller", ".overrideController", ".mat", ".playable", ".signal", ".preset", ".uxml", ".uss", ".tss", ".shadergraph",
        };

        public static bool ContainsSecretKey(string text) => !string.IsNullOrEmpty(text) && SecretKey.IsMatch(text);

        /// <summary>Whether <paramref name="key"/> is a secret or admin key of any shape (<c>sk_...</c>, <c>ak_...</c>).</summary>
        public static bool HasSecretPrefix(string key) => !string.IsNullOrEmpty(key) && AnySecretPrefix.IsMatch(key);

        const int ChunkChars = 64 * 1024;
        // A key split by a chunk boundary is still found: each chunk is searched with the end of the one before it.
        const int KeyChars = 3 + 64;

        /// <summary>Searches a file of any size in chunks, never holding more than one chunk.</summary>
        static bool FileContainsSecretKey(string path)
        {
            using var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
            var buffer = new char[ChunkChars];
            var carry = string.Empty;
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                var text = carry + new string(buffer, 0, read);
                if (SecretKey.IsMatch(text)) return true;
                carry = text.Length > KeyChars ? text.Substring(text.Length - KeyChars) : text;
            }
            return false;
        }

        /// <summary>
        /// The files under <paramref name="roots"/> that contain a secret key. Returns paths only:
        /// a key is never copied into a message or a log.
        /// </summary>
        public static List<string> FindFilesWithSecretKeys(IEnumerable<string> roots)
        {
            var found = new List<string>();
            foreach (var root in roots)
            {
                IEnumerable<string> files;
                if (File.Exists(root)) files = new[] { root };
                else if (Directory.Exists(root)) files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories);
                else continue;

                foreach (var file in files)
                {
                    try
                    {
                        if (!TextExtensions.Contains(Path.GetExtension(file))) continue;
                        if (FileContainsSecretKey(file)) found.Add(file.Replace('\\', '/'));
                    }
                    catch (IOException)
                    {
                        // A file that cannot be read now cannot be checked; the build itself will say if it matters.
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
            return found;
        }
    }

    /// <summary>
    /// Stops a build that would ship a project secret key. Runs before every player build and
    /// checks the project's own files: Assets, and the constants that are compiled into the player.
    /// </summary>
    public sealed class SecretKeyBuildGuard : IPreprocessBuildWithReport
    {
        public int callbackOrder => -1000;

        public void OnPreprocessBuild(BuildReport report)
        {
            // The key a player build is made with is the public key: a secret or admin key of any shape there is
            // refused, also one the scan below would not take for an issued key (a self-hosted "sk_local").
            if (SecretKeyScanner.HasSecretPrefix(PurrServicesSettings.apiKey?.Trim()))
                throw new BuildFailedException(
                    "PurrServices: the API key this build is made with is a SECRET (sk_...) or ADMIN (ak_...) key. " +
                    "Game clients use the public key (pk_pub_...) only; set it in the PurrServices setup window.");
            if (SecretKeyScanner.HasSecretPrefix(PurrServicesSettings.backendApiKey))
                throw new BuildFailedException(
                    "PurrServices: the standalone backend key this build is made with (" + PurrServicesSettings.KeyBackendApiKey +
                    ") is a SECRET (sk_...) or ADMIN (ak_...) key. Game clients use the backend's public key (pk_pub_...) only.");

            // Packages/ holds the project's embedded packages, which are compiled into the player like Assets.
            var files = SecretKeyScanner.FindFilesWithSecretKeys(new[] { "Assets", "Packages", "ProjectSettings/ApplicationConstants.json" });
            if (files.Count == 0) return;

            throw new BuildFailedException(
                "PurrServices: a project SECRET key (sk_...) or ADMIN key (ak_...) was found in this project's files:\n  " +
                string.Join("\n  ", files.Take(20)) +
                "\nA secret key can read and change every player's data; an admin key can change what players are " +
                "allowed to do. Anything in these files is copied into builds and into version control. Remove it, " +
                "supply it at runtime (an environment variable or a launch argument), and revoke the key on the " +
                "dashboard: treat it as leaked. " +
                "Game clients use the public key (pk_pub_...) only.");
        }
    }
}
