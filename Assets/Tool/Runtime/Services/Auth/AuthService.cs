using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
#if UNITY_EDITOR_WIN
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
#endif

namespace PurrNet.Services
{
    public partial class AuthService
    {
        const string PREFS_SESSION_TOKEN = "PurrServices_SessionToken";
        // Not a continuation of the one above, so a named session never has the key of an unnamed one, whatever its folder.
        const string PREFS_NAMED_SESSION_TOKEN = "PurrServices_NamedSessionToken";

        // Decided once: a request that finishes late, or a sign-in kept after PurrServices was destroyed, never writes to
        // or deletes another session than the one this sign-in started with.
        string PrefsKey { get; }

        /// <param name="suffix">"" for the main sign-in, "_Backend" for the one of a standalone backend.</param>
        /// <param name="copyName">The name given to <see cref="PurrServicesSettings.SeparateSavedSession"/>, or null.</param>
        /// <param name="editorProject">The full path of the project in the Editor, null in builds.</param>
        static string SessionKey(string suffix, string copyName, string editorProject)
        {
            if (copyName == null)
            {
                // Only the folder's name: changing this would lose the sessions saved by earlier versions.
                var key = PREFS_SESSION_TOKEN + suffix;
                return editorProject != null ? key + "_" + System.IO.Path.GetFileName(editorProject) : key;
            }

            // The dot ends the suffix and the length ends the name, so no two names and projects share a key. The whole
            // path, because two clones of a project can be in folders with the same name.
            var named = PREFS_NAMED_SESSION_TOKEN + suffix + "." + copyName.Length + "." + copyName;
            return editorProject != null ? named + "_" + editorProject : named;
        }

        static string EditorProject()
        {
#if UNITY_EDITOR
            var project = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Application.dataPath));
#if UNITY_EDITOR_WIN
            // Unnamed keys keep the spelling they always had.
            if (PurrServicesSettings.savedSessionName != null)
                project = PathOnDisk(project);
#endif
            return project;
#else
            return null;
#endif
        }

#if UNITY_EDITOR_WIN
        /// <summary>
        /// The folder's path as Windows itself spells it, so one folder opened with another casing is still one project.
        /// Casing isn't just ignored: folders can be case sensitive, where "Test" and "test" are two.
        /// The path as given when Windows can't tell.
        /// </summary>
        static string PathOnDisk(string folder)
        {
            const uint shareAll = 7, openExisting = 3, backupSemantics = 0x02000000; // the last one is needed to open a folder
            using var handle = CreateFileW(folder, 0, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
                return folder;

            var path = new System.Text.StringBuilder(32768);
            var length = GetFinalPathNameByHandleW(handle, path, (uint)path.Capacity, 0);
            if (length == 0 || length >= path.Capacity)
                return folder;

            const string unc = @"\\?\UNC\", local = @"\\?\";
            var found = path.ToString();
            return found.StartsWith(unc, StringComparison.Ordinal) ? @"\\" + found.Substring(unc.Length)
                : found.StartsWith(local, StringComparison.Ordinal) ? found.Substring(local.Length) : found;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, System.Text.StringBuilder path, uint length, uint flags);
#endif

        readonly ServiceHttp _http;
        // The sign-in of a standalone PurrNet Backend (PurrServices.backendAuth) keeps its session under its own key and
        // is not the session lobbies and PurrNet's own services use.
        readonly bool _isMain;

        string _sessionToken;
        string _playerId;
        string _displayName;
        string _expiresAt;
        // Counts every sign-in and sign-out. A request that started before one of them never applies its answer
        // after it: a sign-in that finishes after Logout() would sign the player back in, a validation that
        // finishes after a new sign-in would put the old account's name next to the new session.
        int _sessionChanges;

        const string SessionChangedError = "The player signed in or out while this was running.";

        public bool isAuthenticated => !string.IsNullOrEmpty(_sessionToken);
        public string sessionToken => _sessionToken;
        public string playerId => _playerId;
        public string displayName => _displayName;

        public event Action onLoggedIn;
        public event Action onLoggedOut;

        internal AuthService(ServiceHttp http) : this(http, null) { }

        /// <param name="standaloneSuffix">Null for the main sign-in; else the sign-in of a standalone backend, kept apart.</param>
        internal AuthService(ServiceHttp http, string standaloneSuffix)
        {
            _http = http;
            _isMain = standaloneSuffix == null;
            PrefsKey = SessionKey(_isMain ? "" : "_" + standaloneSuffix, PurrServicesSettings.savedSessionName, EditorProject());
            _sessionToken = PlayerPrefs.GetString(PrefsKey, null);
        }

        /// <summary>
        /// Signs the player in with one of the ways <see cref="SignIn"/> describes: <c>SignIn.Steam(ticket)</c>,
        /// <c>SignIn.GameCenter(identity)</c>, <c>SignIn.OpenId("google", idToken)</c>, ... A sign-in with a
        /// <see cref="SignIn.Problem"/> (a missing field) is refused here and nothing is sent.
        /// </summary>
        public Task<AuthResult> SignInAsync(SignIn signIn)
        {
            if (signIn.Problem != null)
                return Task.FromResult(new AuthResult { success = false, error = signIn.Problem });
            return LoginAsync(signIn.Provider, signIn.Credentials);
        }

        /// <summary>Same as <c>SignInAsync(SignIn.Device(deviceId, displayName))</c>.</summary>
        public Task<AuthResult> LoginAsync(string deviceId, string displayName = null) => SignInAsync(SignIn.Device(deviceId, displayName));

        /// <summary>Same as <c>SignInAsync(SignIn.NewPassword(username, password, displayName))</c>.</summary>
        public Task<AuthResult> RegisterAsync(string username, string password, string displayName = null) =>
            SignInAsync(SignIn.NewPassword(username, password, displayName));

        /// <summary>Same as <c>SignInAsync(SignIn.Password(username, password))</c>.</summary>
        public Task<AuthResult> LoginWithPasswordAsync(string username, string password) => SignInAsync(SignIn.Password(username, password));

        /// <summary>
        /// Mails a code to <paramref name="email"/>: for <see cref="EmailCodePurpose.Register"/>, the code
        /// <see cref="SignIn.NewEmail"/> needs (or, when the address already has an account, a mail saying so and no code);
        /// for <see cref="EmailCodePurpose.Reset"/>, the code <see cref="ResetPasswordAsync"/> needs, only if the address
        /// has an account. The answer is the same in every case. Codes last 15 minutes, 5 tries; asking again replaces
        /// the code. Too many requests answer 429 (<c>too_many_email_codes</c>, <c>rate_limited</c>).
        /// </summary>
        public Task<HttpResult<EmailCodeResponse>> RequestEmailCodeAsync(string email, EmailCodePurpose purpose)
        {
            if (string.IsNullOrWhiteSpace(email))
                return Task.FromResult(new HttpResult<EmailCodeResponse> { success = false, error = "Email is empty" });
            var body = new Dictionary<string, string> { ["email"] = email, ["purpose"] = purpose == EmailCodePurpose.Reset ? "reset" : "register" };
            return _http.PostAsync<EmailCodeResponse>("/api/lobby/auth/email/code", body);
        }

        /// <summary>
        /// Sets a new password with the code from <see cref="RequestEmailCodeAsync"/> (<see cref="EmailCodePurpose.Reset"/>).
        /// Every session of the account is signed out, this one included if it was signed in; sign in again with
        /// <see cref="SignIn.Email"/>. A wrong or expired code and an unknown address are one refusal (<c>email_code_invalid</c>).
        /// </summary>
        public Task<HttpResult<EmailResetResponse>> ResetPasswordAsync(string email, string code, string newPassword)
        {
            string problem = string.IsNullOrWhiteSpace(email) ? "Email is empty"
                : string.IsNullOrWhiteSpace(code) ? "Code from the mail is empty"
                : string.IsNullOrEmpty(newPassword) ? "New password is empty" : null;
            if (problem != null)
                return Task.FromResult(new HttpResult<EmailResetResponse> { success = false, error = problem });
            var body = new Dictionary<string, string> { ["email"] = email, ["code"] = code, ["newPassword"] = newPassword };
            return _http.PostAsync<EmailResetResponse>("/api/lobby/auth/email/reset", body);
        }

        /// <summary>
        /// The identity string for Steam Web API tickets. Pass it to
        /// <c>SteamUser.GetAuthTicketForWebApi</c> (Steamworks.NET) or
        /// <c>SteamUser.GetAuthTicketForWebApiAsync</c> (Facepunch.Steamworks);
        /// the server validates tickets against exactly this value.
        /// </summary>
        public const string SteamTicketIdentity = "purrnet";

        /// <summary>Same as <c>SignInAsync(SignIn.Steam(ticketHex, displayName))</c>.</summary>
        public Task<AuthResult> LoginWithSteamAsync(string ticketHex, string displayName = null) => SignInAsync(SignIn.Steam(ticketHex, displayName));

        /// <summary>
        /// Signs in with a provider by name and its fields as the server documents them. Prefer
        /// <see cref="SignInAsync"/>, which checks the fields first.
        /// </summary>
        public async Task<AuthResult> LoginAsync(string provider, Dictionary<string, string> credentials)
        {
            var request = new AuthRequest
            {
                provider = provider,
                credentials = credentials
            };

            var changes = _sessionChanges;
            var response = await _http.PostAsync<AuthResponse>("/api/lobby/auth", request);

            if (!response.success)
                return AuthResult.Failed(response);
            if (changes != _sessionChanges)
                return new AuthResult { success = false, error = SessionChangedError };

            ApplySession(response.data.sessionToken, response.data.playerId, response.data.displayName, response.data.expiresAt);

            return new AuthResult
            {
                success = true,
                playerId = _playerId,
                displayName = _displayName
            };
        }

        /// <summary>
        /// Validates a previously saved session token against the server.
        /// On success, restores playerId and displayName and fires onLoggedIn.
        /// When the service says the session is gone (401), clears the saved session. Any other failure (no network,
        /// a timeout, a busy service) keeps it, so starting the game offline does not sign the player out.
        /// </summary>
        public async Task<AuthResult> ValidateSessionAsync()
        {
            if (string.IsNullOrEmpty(_sessionToken))
            {
                return new AuthResult
                {
                    success = false,
                    error = "No saved session on this device: sign the player in first."
                };
            }

            var changes = _sessionChanges;
            var response = await _http.GetAsync<SessionValidationResponse>("/api/lobby/auth");
            if (changes != _sessionChanges)
                return new AuthResult { success = false, error = SessionChangedError };

            if (!response.success)
            {
                if (response.statusCode == 401)
                    ClearSession();
                return AuthResult.Failed(response);
            }

            _playerId = response.data.playerId;
            _displayName = response.data.displayName;
            _expiresAt = response.data.expiresAt;
            ShareWithPurrNet();

            onLoggedIn?.Invoke();

            return new AuthResult
            {
                success = true,
                playerId = _playerId,
                displayName = _displayName
            };
        }

        /// <summary>
        /// Adopts a session your game server created for this player (<see cref="ServerSignInClient.SignInPlayerAsync"/>).
        /// The token is checked with PurrNet before it is kept: one that is unknown, expired or of another project or
        /// scope is refused and nothing changes.
        /// </summary>
        public async Task<AuthResult> UseSessionAsync(string sessionToken)
        {
            if (string.IsNullOrEmpty(sessionToken))
                return new AuthResult { success = false, error = "No session token was given: pass the token your game server got from SignInPlayerAsync." };

            // Checked on its own client: the unchecked token is never the session every other request is sent with.
            var changes = _sessionChanges;
            var response = await _http.WithSession(sessionToken).GetAsync<SessionValidationResponse>("/api/lobby/auth");
            if (!response.success)
                return AuthResult.Failed(response);
            if (changes != _sessionChanges)
                return new AuthResult { success = false, error = SessionChangedError };

            ApplySession(sessionToken, response.data.playerId, response.data.displayName, response.data.expiresAt);
            return new AuthResult { success = true, playerId = _playerId, displayName = _displayName };
        }

        public void Logout()
        {
            // Disconnect all lobby connections before clearing the session (they run on the main sign-in only)
            if (_isMain)
            {
                // Null while the game quits: the services are gone, and their connections with them.
                var services = PurrServices.component;
                if (services)
                    services.DisconnectAllConnections();
            }
            ClearSession();
            onLoggedOut?.Invoke();
        }

        /// <summary>Signs out only if <paramref name="sessionToken"/> is still the current session.</summary>
        internal void LogoutIf(string sessionToken)
        {
            if (!string.IsNullOrEmpty(sessionToken) && sessionToken == _sessionToken)
                Logout();
        }

        /// <summary>
        /// Takes the name a rename sent with <paramref name="sessionToken"/> left the account with, only if that is still
        /// the current session: a rename that finishes after another sign-in never renames the account signed in since.
        /// </summary>
        internal void RenamedIf(string sessionToken, string displayName)
        {
            if (string.IsNullOrEmpty(sessionToken) || sessionToken != _sessionToken || string.IsNullOrEmpty(displayName))
                return;
            _displayName = displayName;
        }

        /// <summary>The one place a new session is taken: every sign-in path ends here.</summary>
        void ApplySession(string sessionToken, string playerId, string displayName, string expiresAt)
        {
            _sessionChanges++;
            _sessionToken = sessionToken;
            _playerId = playerId;
            _displayName = displayName;
            _expiresAt = expiresAt;

            SaveSession();
            ShareWithPurrNet();
            onLoggedIn?.Invoke();
        }

        // PurrNet's own services (today the recording uploader) name the signed-in player with this session, which
        // is what lets deleting the player's account delete what those services hold about them. PurrNet versions
        // before PurrServicesPlayerSession existed simply do not have it: found by name, so this package keeps
        // working with them.
        static readonly Type PurrNetPlayerSession = Type.GetType("PurrNet.Transports.PurrServicesPlayerSession, PurrNet.Runtime");
        static readonly System.Reflection.MethodInfo PurrNetSetSession =
            PurrNetPlayerSession?.GetMethod("Set", new[] { typeof(string), typeof(string), typeof(string) });
        static readonly System.Reflection.MethodInfo PurrNetClearSession = PurrNetPlayerSession?.GetMethod("Clear", Type.EmptyTypes);

        void ShareWithPurrNet()
        {
            if (!_isMain || PurrNetSetSession == null ||string.IsNullOrEmpty(_sessionToken) || string.IsNullOrEmpty(_playerId))
                return;
            try
            {
                PurrNetSetSession.Invoke(null, new object[] { _sessionToken, _playerId, _http.environmentScope });
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PurrServices] Could not tell PurrNet who is signed in: {e.GetBaseException().Message}");
            }
        }

        static void UnshareWithPurrNet()
        {
            try
            {
                PurrNetClearSession?.Invoke(null, null);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[PurrServices] Could not tell PurrNet the player signed out: {e.GetBaseException().Message}");
            }
        }

        void SaveSession()
        {
            PlayerPrefs.SetString(PrefsKey, _sessionToken);
            PlayerPrefs.Save();
        }

        void ClearSession()
        {
            _sessionChanges++;
            _sessionToken = null;
            _playerId = null;
            _displayName = null;
            _expiresAt = null;
            if (_isMain)
                UnshareWithPurrNet();

            PlayerPrefs.DeleteKey(PrefsKey);
            PlayerPrefs.Save();
        }
    }
}
