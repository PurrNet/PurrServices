using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// What Tools > PurrNet > PurrBackend does, as one call each: for your own editor scripts, CI and AI agents (the
    /// Unity CLI's <c>script run</c> calls any public static method). Nothing here opens a window or a dialog. It
    /// shares the window's sign-in, so signing in once in either is enough.
    /// Left out, the project is the one this Unity project is linked to and the scope is the one the game calls.
    /// <code>
    /// var started = await PurrBackendEditor.StartSignInAsync();  // a person opens started.data.url and types the code
    /// await PurrBackendEditor.WaitForSignInAsync(started.data);
    /// var deployed = await PurrBackendEditor.DeployAsync("Assets/MyGame/Functions");
    /// Debug.Log(deployed.ok ? $"Version {deployed.data.version} is live" : deployed.error);
    /// </code>
    /// </summary>
    public static class PurrBackendEditor
    {
        internal static string sessionPref => "PurrServices.editorSession:" + PurrServicesSettings.serverUrl;

        // A backend without the website (local identity) has no sign-in: its operator's standalone hosting key (akh_...).
        internal static string hostingKeyPref => "PurrServices.hostingKey:" + PurrServicesSettings.backendUrl;

        // How requests go out; UnityWebRequest when null. Tests set it.
        static Func<EditorHostingClient.Request, Task<EditorHostingClient.Response>> _send;

        /// <summary>Whether this editor is signed in to PurrNet (or has a standalone hosting key).</summary>
        public static bool isSignedIn => !string.IsNullOrEmpty(EditorPrefs.GetString(sessionPref, null)) || usesHostingKey;

        /// <summary>A standalone hosting key is entered: a backend without the website, where the key names the project.</summary>
        public static bool usesHostingKey => !string.IsNullOrEmpty(EditorPrefs.GetString(hostingKeyPref, null));

        /// <summary>The project this Unity project is linked to (Tools > PurrNet > PurrServices), or null.</summary>
        public static string linkedProjectId => PurrServicesProjectLink.ProjectId(PurrServicesProfile.Build);

        /// <summary>The scope the game calls: the linked one, else <c>production</c>.</summary>
        public static string defaultScope => PurrServicesProjectLink.Scope(PurrServicesProfile.Build) ?? PurrServicesSettings.DefaultBuildScope;

        /// <summary>The client the window and these calls use, signed in as this editor.</summary>
        public static EditorHostingClient CreateClient() =>
            usesHostingKey
                ? EditorHostingClient.Standalone(PurrServicesSettings.backendUrl, () => EditorPrefs.GetString(hostingKeyPref, null), _send)
                : new EditorHostingClient(PurrServicesSettings.serverUrl, () => EditorPrefs.GetString(sessionPref, null), _send);

        /// <summary>
        /// Starts signing this editor in. A person opens <c>data.url</c> in their browser, signed in to PurrNet, and types
        /// <c>data.userCode</c>: never type it for them or pass it on. Then call <see cref="WaitForSignInAsync"/>.
        /// </summary>
        public static Task<EditorHostingClient.Result<EditorHostingClient.SignInStart>> StartSignInAsync() =>
            CreateClient().StartSignInAsync(SystemInfo.deviceName);

        /// <summary>
        /// Waits until the code is typed (or the sign-in expires) and keeps the session for the window and later calls.
        /// <c>data.status</c> is <c>signed_in</c> when it worked.
        /// </summary>
        public static async Task<EditorHostingClient.Result<EditorHostingClient.SignInPoll>> WaitForSignInAsync(
            EditorHostingClient.SignInStart started, CancellationToken cancellationToken = default)
        {
            var client = CreateClient();
            var until = DateTime.UtcNow.AddSeconds(Math.Max(60, started.expiresIn));
            EditorHostingClient.Result<EditorHostingClient.SignInPoll> last = null;
            while (DateTime.UtcNow < until && !cancellationToken.IsCancellationRequested)
            {
                last = await client.PollSignInAsync(started.pollToken);
                if (last.ok && last.data.status == "signed_in" && !string.IsNullOrEmpty(last.data.sessionToken))
                {
                    EditorPrefs.SetString(sessionPref, last.data.sessionToken);
                    return last;
                }
                if (last.ok && last.data.status != "pending")
                    return Failed<EditorHostingClient.SignInPoll>("sign_in_expired", "The sign-in expired before the code was typed on the website. Start again.");
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, started.interval)), cancellationToken).ContinueWith(_ => { });
            }
            return cancellationToken.IsCancellationRequested
                ? Failed<EditorHostingClient.SignInPoll>("cancelled", "Waiting for the sign-in was cancelled.")
                : Failed<EditorHostingClient.SignInPoll>("sign_in_expired", "The sign-in expired before the code was typed on the website. Start again.");
        }

        /// <summary>Signs this editor out, on the website too.</summary>
        public static async Task SignOutAsync()
        {
            if (!string.IsNullOrEmpty(EditorPrefs.GetString(sessionPref, null)))
                await CreateClient().SignOutAsync();
            EditorPrefs.DeleteKey(sessionPref);
        }

        /// <summary>Who is signed in and which projects they may deploy to.</summary>
        public static Task<EditorHostingClient.Result<EditorHostingClient.Session>> SessionAsync() => CreateClient().SessionAsync();

        /// <summary>The scope's versions, which one is live, and whether PurrNet hosting is on (<c>data.hosting</c> null = off).</summary>
        public static Task<EditorHostingClient.Result<EditorHostingClient.Versions>> VersionsAsync(string projectId = null, string scope = null) =>
            NeedsProject<EditorHostingClient.Versions>(projectId) ?? CreateClient().VersionsAsync(Project(projectId), scope ?? defaultScope);

        /// <summary>The scope's recent call logs, newest first (at most 200).</summary>
        public static Task<EditorHostingClient.Result<EditorHostingClient.Logs>> LogsAsync(int limit = 50, string projectId = null, string scope = null) =>
            NeedsProject<EditorHostingClient.Logs>(projectId) ?? CreateClient().LogsAsync(Project(projectId), scope ?? defaultScope, limit);

        /// <summary>
        /// Builds and deploys a functions folder (the assembly with your functions; left out, the only one in the project).
        /// The new version goes live at once; for 10 minutes PurrNet rolls it back by itself if it stops answering. A
        /// scope's first deploy waits while PurrNet prepares its hosting (a few minutes). <c>data.unchanged</c> = that
        /// source is already live. Build problems come back in <c>problems</c> with their file and line.
        /// </summary>
        public static async Task<EditorHostingClient.Result<EditorHostingClient.Versions>> DeployAsync(string folder = null, string projectId = null,
            string scope = null, Action<int> waitingForHosting = null)
        {
            var refused = NeedsProject<EditorHostingClient.Versions>(projectId);
            if (refused != null) return await refused;
            if (string.IsNullOrEmpty(folder))
            {
                var folders = FunctionsFolders.Find();
                if (folders.Count != 1)
                    return Failed<EditorHostingClient.Versions>("folder_required", folders.Count == 0
                        ? "This project has no functions folder: make one in Tools > PurrNet > PurrBackend, or name the folder."
                        : "This project has more than one functions folder: name the one to deploy (" + string.Join(", ", folders.Select(f => f.directory)) + ").");
                folder = folders[0].directory;
            }
            var collected = FunctionsFolders.Collect(folder);
            if (collected.problems.Count > 0)
                return Failed<EditorHostingClient.Versions>("folder_problem", string.Join(" ", collected.problems));

            scope ??= defaultScope;
            var client = CreateClient();
            var versions = await client.VersionsAsync(Project(projectId), scope);
            if (!versions.ok) return versions;
            if (versions.data.hosting == null)
                return Failed<EditorHostingClient.Versions>("hosting_off", usesHostingKey
                    ? $"PurrNet hosting is off for \"{scope}\". Turn it on with the project's admin key: PUT /api/admin/functions/hosting."
                    : $"PurrNet hosting is off for \"{scope}\". Turn it on from the project's Backend page on the dashboard (Cloud code), then deploy again.");
            return await client.DeployWhenReadyAsync(Project(projectId), scope, collected.files, versions.data.live, async seconds =>
            {
                waitingForHosting?.Invoke(seconds);
                await Task.Delay(TimeSpan.FromSeconds(seconds));
            });
        }

        /// <summary>Makes an earlier version live again (it must be at or above the scope's rollback floor).</summary>
        public static async Task<EditorHostingClient.Result<EditorHostingClient.Versions>> RollbackAsync(string version, string projectId = null, string scope = null)
        {
            var refused = NeedsProject<EditorHostingClient.Versions>(projectId);
            if (refused != null) return await refused;
            scope ??= defaultScope;
            var client = CreateClient();
            var versions = await client.VersionsAsync(Project(projectId), scope);
            if (!versions.ok) return versions;
            return await client.RollbackAsync(Project(projectId), scope, version, versions.data.live);
        }

        // With a standalone key the key names the project; otherwise the one given, else the linked one.
        static string Project(string projectId) => usesHostingKey ? "standalone" : projectId ?? linkedProjectId;

        static Task<EditorHostingClient.Result<T>> NeedsProject<T>(string projectId) =>
            string.IsNullOrEmpty(Project(projectId))
                ? Task.FromResult(Failed<T>("project_required", "No project: link this Unity project in Tools > PurrNet > PurrServices, or name the project id."))
                : null;

        static EditorHostingClient.Result<T> Failed<T>(string code, string error) => new EditorHostingClient.Result<T> { code = code, error = error };
    }
}
