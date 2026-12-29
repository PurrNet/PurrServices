using PurrNet.Essentials;
using UnityEngine;
using UnityEngine.Scripting;

namespace PurrNet.Services
{
    public static class PurrServicesSettings
    {
        public const string KeyServerUrl = "PurrServices.serverUrl";
        public const string KeyBackendUrl = "PurrServices.backendUrl";
        /// <summary>
        /// The public key of a standalone PurrNet Backend (one that signs players in itself instead of through your PurrNet
        /// project). Empty: the backend takes the project's key and the player's one sign-in, the normal setup.
        /// </summary>
        public const string KeyBackendApiKey = "PurrServices.backend.apiKey";
        /// <summary>
        /// The scope on a standalone backend (<see cref="KeyBackendApiKey"/>), when it should not be the game's own scope:
        /// a standalone backend is another project, so several games on one keep apart this way. Ignored otherwise.
        /// </summary>
        public const string KeyBackendScope = "PurrServices.backend.scope";

        public const string KeyBuildApiKey = "PurrServices.build.apiKey";
        public const string KeyBuildProjectId = "PurrServices.build.projectId";
        public const string KeyBuildProjectName = "PurrServices.build.projectName";
        public const string KeyBuildScopePrefix = "PurrServices.build.scope.";

        public const string KeyEditorOverride = "PurrServices.editor.override";
        public const string KeyEditorApiKey = "PurrServices.editor.apiKey";
        public const string KeyEditorProjectId = "PurrServices.editor.projectId";
        public const string KeyEditorProjectName = "PurrServices.editor.projectName";
        public const string KeyEditorScopePrefix = "PurrServices.editor.scope.";

        public const string DefaultServerUrl = ServiceDefaults.ServerUrl;
        /// <summary>PurrNet Backend: player data and files. A separate host from the website.</summary>
        public const string DefaultBackendUrl = ServiceDefaults.BackendUrl;
        public const string DefaultBuildScope = ServiceDefaults.Scope;
        public const string DefaultEditorScope = "editor";
        public const string DefaultLobbyCompatibility = ServiceDefaults.LobbyCompatibility;

        public static bool editorOverride =>
            ApplicationConstants.TryGet(KeyEditorOverride, out var value) &&
            bool.TryParse(value, out var enabled) &&
            enabled;

        public static bool isEditorProfile
        {
            get
            {
#if UNITY_EDITOR
                return editorOverride;
#else
                return false;
#endif
            }
        }

        public static string projectId =>
            GetActiveValue(KeyBuildProjectId, KeyEditorProjectId);

        public static string projectName =>
            GetActiveValue(KeyBuildProjectName, KeyEditorProjectName);

        public static string apiKey =>
            GetActiveValue(KeyBuildApiKey, KeyEditorApiKey);

        public static string serverUrl
        {
            get
            {
                if (ApplicationConstants.TryGet(KeyServerUrl, out var value) &&
                    !string.IsNullOrWhiteSpace(value))
                {
                    return value.TrimEnd('/');
                }

                return DefaultServerUrl;
            }
        }

        /// <summary>
        /// Where player data and files live. Override with the <see cref="KeyBackendUrl"/> constant,
        /// e.g. http://127.0.0.1:47613 for a PurrNet Backend running on this machine.
        /// </summary>
        public static string backendUrl
        {
            get
            {
                if (ApplicationConstants.TryGet(KeyBackendUrl, out var value) &&
                    !string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim().TrimEnd('/');
                }

                return DefaultBackendUrl;
            }
        }

        /// <summary>
        /// The public key of a standalone backend (<see cref="KeyBackendApiKey"/>), or null for the normal setup, where the
        /// backend shares the project's key and sign-in.
        /// </summary>
        public static string backendApiKey =>
            ApplicationConstants.TryGet(KeyBackendApiKey, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value.Trim()
                : null;

        /// <summary>
        /// The scope requests to a standalone backend use (<see cref="KeyBackendScope"/>), or null to use the game's
        /// scope. A value that is not a scope name is ignored (and logged once by PurrServices).
        /// </summary>
        public static string backendScope =>
            ApplicationConstants.TryGet(KeyBackendScope, out var value) && !string.IsNullOrWhiteSpace(value) && IsScopeName(value.Trim())
                ? value.Trim()
                : null;

        /// <summary>
        /// Points this run of a build at other services than the ones built in, for example a
        /// PurrNet Backend demo on this machine. Null leaves a setting as it is. Builds only: in the
        /// Editor these values are the project's settings file, which this must not rewrite.
        /// Call it before the first request.
        /// </summary>
        public static void OverrideForThisRun(string serverUrl = null, string backendUrl = null, string apiKey = null,
            string backendApiKey = null)
        {
#if !UNITY_EDITOR
            if (!string.IsNullOrWhiteSpace(serverUrl)) ApplicationConstants.Set(KeyServerUrl, serverUrl.Trim());
            if (!string.IsNullOrWhiteSpace(backendUrl)) ApplicationConstants.Set(KeyBackendUrl, backendUrl.Trim());
            if (!string.IsNullOrWhiteSpace(apiKey)) ApplicationConstants.Set(KeyBuildApiKey, apiKey.Trim());
            if (!string.IsNullOrWhiteSpace(backendApiKey)) ApplicationConstants.Set(KeyBackendApiKey, backendApiKey.Trim());
            PurrServices.ReloadSettingsIfRunning();
#endif
        }

        public static string environmentScope =>
            _scopeForThisRun ?? EnvironmentScope(isEditorProfile, projectId);

        static string _scopeForThisRun;

        /// <summary>
        /// Runs this session in another scope than the configured one, for example the scope a PurrNet Backend demo
        /// switched its test store on in (the test store is never offered in <c>production</c>). Kept in memory only, in
        /// the Editor and in builds alike: nothing is written to the project's settings. Null goes back to the configured
        /// scope. Call it before the first request: data, inventories and orders are kept per scope.
        /// </summary>
        public static void OverrideScopeForThisRun(string scope)
        {
            if (scope != null && !IsScopeName(scope))
                throw new System.ArgumentException("A scope is 1-64 characters: letters, digits, '.', '_' and '-', starting with a letter or digit", nameof(scope));
            _scopeForThisRun = scope;
            PurrServices.ReloadSettingsIfRunning();
        }

        /// <summary>The name given to <see cref="SeparateSavedSession"/>, or null: the session every copy on this device shares.</summary>
        internal static string savedSessionName { get; private set; }

        static bool _savedSessionLocked;

        /// <summary>PurrServices is starting and reads the saved session: which one it is stays the same for the rest of this run.</summary>
        internal static void LockSavedSession() => _savedSessionLocked = true;

        /// <summary>
        /// Gives this run its own saved sign-in. Every copy of a game on one PC shares one, so a second copy that signs in
        /// as another player would replace or delete the first one's; with a name it neither reads nor writes it, and the
        /// same name finds the same session next time. Kept in memory only, so call it on every start, before
        /// PurrServices is first used: from a <c>RuntimeInitializeOnLoadMethod</c> with
        /// <see cref="RuntimeInitializeLoadType.AfterAssembliesLoaded"/>. The device id stays this PC's: sign in with another one to
        /// be another player.
        /// </summary>
        /// <returns>False when PurrServices has already started in this run, even if it was destroyed since: nothing changes.</returns>
        // PurrLobby finds this by name, to keep working with PurrServices versions that don't have it.
        [Preserve]
        public static bool SeparateSavedSession(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw new System.ArgumentException("A name is required.", nameof(name));
            if (_savedSessionLocked)
                return false;
            savedSessionName = name;
            return true;
        }

        // The editor can keep statics from one play session to the next.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void ResetSavedSession()
        {
            savedSessionName = null;
            _savedSessionLocked = false;
        }

        static bool IsScopeName(string scope)
        {
            if (scope.Length < 1 || scope.Length > 64 || scope[0] == '.' || scope[0] == '_' || scope[0] == '-') return false;
            foreach (var c in scope)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-')) return false;
            return true;
        }

        public static string lobbyCompatibility =>
            string.IsNullOrWhiteSpace(Application.version)
                ? DefaultLobbyCompatibility
                : Application.version.Trim();

        public static string EnvironmentScope(bool editorProfile, string appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
                return editorProfile ? DefaultEditorScope : DefaultBuildScope;

            var key = EnvironmentScopeKey(editorProfile, appId);
            if (ApplicationConstants.TryGet(key, out var value) &&
                !string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }

            return editorProfile ? DefaultEditorScope : DefaultBuildScope;
        }

        public static string EnvironmentScopeKey(bool editorProfile, string appId)
        {
            if (string.IsNullOrWhiteSpace(appId))
                throw new System.ArgumentException("A project id is required.", nameof(appId));

            var prefix = editorProfile ? KeyEditorScopePrefix : KeyBuildScopePrefix;
            return prefix + appId.Trim();
        }

        static string GetActiveValue(string buildKey, string editorKey)
        {
            var key = isEditorProfile ? editorKey : buildKey;
            return ApplicationConstants.TryGet(key, out var value) &&
                   !string.IsNullOrWhiteSpace(value)
                ? value.Trim()
                : null;
        }
    }
}
