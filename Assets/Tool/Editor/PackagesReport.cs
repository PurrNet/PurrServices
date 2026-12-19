using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PurrNet.Editor;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// Tells purrnet.dev which PurrNet packages (dev.purrnet.*) this game uses and their versions, so an AI client
    /// connected to the project reads the docs for those versions. Sent only while signed in to PurrNet with the
    /// editor's project linked, after the editor loads and whenever packages change, and only when the report differs
    /// from the last one sent. Nothing else of the project is sent. Failures are quiet: it is a convenience.
    /// </summary>
    [InitializeOnLoad]
    public static class PackagesReport
    {
        const string PREFIX = "dev.purrnet.";
        const string LAST_SENT_KEY = "PurrServices.PackagesReport.lastSent";

        static bool _sending;

        static PackagesReport()
        {
            if (Application.isBatchMode) return;
            Events.registeredPackages -= OnPackagesChanged;
            Events.registeredPackages += OnPackagesChanged;
            EditorApplication.delayCall += () => _ = SendIfChanged();
        }

        static void OnPackagesChanged(PackageRegistrationEventArgs args) => _ = SendIfChanged();

        /// <summary>The dev.purrnet.* packages among those installed, by id, with their versions.</summary>
        public static Dictionary<string, string> PurrNetPackages(IEnumerable<KeyValuePair<string, string>> installed)
        {
            var kept = new Dictionary<string, string>();
            foreach (var package in installed)
            {
                var id = package.Key?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(id) || !id.StartsWith(PREFIX, StringComparison.Ordinal)) continue;
                if (string.IsNullOrWhiteSpace(package.Value)) continue;
                kept[id] = package.Value.Trim();
            }
            return kept;
        }

        /// <summary>What a report says, as one string: the same report always gives the same fingerprint.</summary>
        public static string Fingerprint(string projectId, IReadOnlyDictionary<string, string> packages, string engineVersion)
        {
            var text = new StringBuilder(projectId).Append('|').Append(engineVersion);
            foreach (var pair in packages.OrderBy(p => p.Key, StringComparer.Ordinal))
                text.Append('|').Append(pair.Key).Append('=').Append(pair.Value);
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString())));
        }

        static async System.Threading.Tasks.Task SendIfChanged()
        {
            if (_sending) return;
            var projectId = PurrServicesProjectLink.ProjectId(PurrServicesProfile.Editor);
            if (string.IsNullOrEmpty(projectId) || !PurrPackageManagerAuth.HasApiKey()) return;
            var apiKey = PurrPackageManagerAuth.GetApiKey();

            var installed = UnityEditor.PackageManager.PackageInfo.GetAllRegisteredPackages()
                .Select(p => new KeyValuePair<string, string>(p.name, p.version));
            var packages = PurrNetPackages(installed);
            if (packages.Count == 0) return;

            var engine = Application.unityVersion;
            var fingerprint = Fingerprint(projectId, packages, engine);
            if (EditorPrefs.GetString(LAST_SENT_KEY) == fingerprint) return;

            _sending = true;
            try
            {
                var result = await PurrServicesAPI.ReportPackages(apiKey, projectId, packages, engine);
                if (result.Success) EditorPrefs.SetString(LAST_SENT_KEY, fingerprint);
            }
            finally
            {
                _sending = false;
            }
        }
    }
}
