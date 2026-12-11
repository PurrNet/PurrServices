using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Events;

namespace PurrNet.Services
{
    /// <summary>
    /// Signs the player in with this device, with no code: add it to any object in the first scene. A session saved
    /// last time is kept while the service still accepts it; otherwise the player signs in with <see cref="SignIn.Device"/>.
    /// The same device is the same player. It is lost with the device, so link another sign-in
    /// (<c>PurrServices.links</c>) if players should be able to come back elsewhere.
    /// </summary>
    [AddComponentMenu("PurrNet/Services/Device Sign-In")]
    [DisallowMultipleComponent]
    public class PurrDeviceSignIn : MonoBehaviour
    {
        const string GeneratedIdKey = "PurrServices_DeviceId";

        [Tooltip("The name other players see. Empty keeps the name this player already has, or makes one up.")]
        public string displayName;

        [Tooltip("Sign in as soon as this component starts. Turn off to call SignInAsync() yourself.")]
        public bool signInOnStart = true;

        [Tooltip("Called once the player is signed in.")]
        public UnityEvent onSignedIn = new UnityEvent();

        [Tooltip("Called with what went wrong when the player could not be signed in.")]
        public UnityEvent<string> onFailed = new UnityEvent<string>();

        Task<AuthResult> _running;

        /// <summary>The last attempt's answer: <c>success</c>, the player, or what went wrong.</summary>
        public AuthResult lastResult { get; private set; }

        /// <summary>True while a sign-in is on its way.</summary>
        public bool isSigningIn => _running != null && !_running.IsCompleted;

        void Start()
        {
            if (signInOnStart)
                _ = SignInAsync();
        }

        /// <summary>Signs the player in (one attempt at a time: a call while one runs gets that one).</summary>
        public Task<AuthResult> SignInAsync()
        {
            if (isSigningIn)
                return _running;
            _running = SignInAndReportAsync();
            return _running;
        }

        async Task<AuthResult> SignInAndReportAsync()
        {
            AuthResult result;
            if (!PurrServices.isConfigured)
            {
                result = new AuthResult
                {
                    success = false,
                    error = "This project is not linked to a PurrNet project yet: open Tools > PurrNet > PurrServices and link one."
                };
            }
            else
            {
                try
                {
                    var name = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
                    result = await RunAsync(PurrServices.auth, DeviceId(), name);
                }
                catch (Exception e)
                {
                    result = new AuthResult { success = false, error = e.Message };
                }
            }

            lastResult = result;
            if (this == null)
                return result; // destroyed while it waited: nobody to tell
            if (result.success)
            {
                onSignedIn.Invoke();
            }
            else
            {
                Debug.LogWarning($"[PurrDeviceSignIn] The player could not be signed in: {result.error}", this);
                onFailed.Invoke(result.error);
            }
            return result;
        }

        // The whole decision, apart from Unity, so it can be tested: keep a session that still works, else sign in.
        static async Task<AuthResult> RunAsync(AuthService auth, string deviceId, string displayName)
        {
            if (auth.isAuthenticated)
            {
                var kept = await auth.ValidateSessionAsync();
                if (kept.success)
                    return kept;
            }
            return await auth.SignInAsync(SignIn.Device(deviceId, displayName));
        }

        /// <summary>
        /// This device's id, the same every time. In the editor each project folder is its own device, so a
        /// Multiplayer Play Mode clone or a copy of the project plays as another player. Where Unity has no
        /// device id (WebGL among them), a random one is made once and kept in PlayerPrefs.
        /// </summary>
        public static string DeviceId()
        {
#if UNITY_EDITOR
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(SystemInfo.deviceUniqueIdentifier + "|" + Application.dataPath));
                return BitConverter.ToString(bytes).Replace("-", "").Substring(0, 32).ToLowerInvariant();
            }
#else
            var id = SystemInfo.deviceUniqueIdentifier;
            if (Application.platform != RuntimePlatform.WebGLPlayer && !string.IsNullOrEmpty(id) &&
                id != SystemInfo.unsupportedIdentifier && id.Length <= 128)
                return id;

            id = PlayerPrefs.GetString(GeneratedIdKey, null);
            if (string.IsNullOrEmpty(id))
            {
                id = Guid.NewGuid().ToString("N");
                PlayerPrefs.SetString(GeneratedIdKey, id);
                PlayerPrefs.Save();
            }
            return id;
#endif
        }
    }
}
