using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace PurrNet.Services.Installer
{
    /// <summary>
    /// Adds PurrServices, and PurrNet Essentials when the project has neither it nor PurrNet, then removes itself. Unity
    /// can't do this by itself: a package can't depend on one that is installed from git.
    /// </summary>
    [InitializeOnLoad]
    static class PurrServicesInstaller
    {
        const string Essentials = "https://github.com/PurrNet/PurrNet.git?path=/Assets/PurrNet/Essentials#release";

        static AddAndRemoveRequest _request;

        static PurrServicesInstaller() => EditorApplication.delayCall += Install;

        static void Install()
        {
            var self = PackageInfo.FindForAssembly(typeof(PurrServicesInstaller).Assembly);
            if (self == null) return;

            var loaded = new HashSet<string>(AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name));
            if (loaded.Contains("PurrServices.Runtime"))
            {
                Debug.Log("[PurrServices] PurrServices is already installed.");
                Apply(null, self.name);
                return;
            }

            bool hasEssentials = loaded.Contains("PurrNet.Essentials.Runtime");
            if (!hasEssentials && loaded.Contains("PurrNet.Runtime"))
            {
                Debug.LogError("[PurrServices] Not installed: this project's PurrNet is older than 1.26.0. Update PurrNet, then install PurrServices again.");
                Apply(null, self.name);
                return;
            }

            var services = ServicesAddress(self.packageId);
            if (services == null)
            {
                Debug.LogError($"[PurrServices] Not installed: the installer has to come from its git URL, not from '{self.packageId}'. See https://github.com/PurrNet/PurrServices#install.");
                return;
            }

            Debug.Log("[PurrServices] Installing PurrServices. When it's done, open Tools > PurrNet > PurrServices to link your project.");
            Apply(hasEssentials ? new[] { services } : new[] { Essentials, services }, self.name);
        }

        /// <summary>PurrServices in the installer's own repository and branch: only the folder differs.</summary>
        static string ServicesAddress(string packageId)
        {
            var address = packageId.Substring(packageId.IndexOf('@') + 1);
            var folder = new Regex(@"(?<=[?&]path=)/?Installer/?(?=[&#]|$)");
            return folder.IsMatch(address) ? folder.Replace(address, "Assets/Tool", 1) : null;
        }

        static void Apply(string[] add, string remove)
        {
            // One request, so the project never compiles with half of it.
            _request = Client.AddAndRemove(add, new[] { remove });
            EditorApplication.update += Watch;
        }

        static void Watch()
        {
            if (!_request.IsCompleted) return;
            EditorApplication.update -= Watch;
            if (_request.Status == StatusCode.Failure)
                Debug.LogError($"[PurrServices] Installing failed: {_request.Error?.message}\nTo try again, restart Unity. To install by hand, see https://github.com/PurrNet/PurrServices#install.");
        }
    }
}
