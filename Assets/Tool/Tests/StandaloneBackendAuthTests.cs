using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// A standalone PurrNet Backend (<see cref="PurrServicesSettings.KeyBackendApiKey"/> set) signs players in itself:
    /// <see cref="PurrServices.backendAuth"/> is then a sign-in of its own, kept apart from the main one that lobbies use.
    /// </summary>
    public class StandaloneBackendAuthTests
    {
        sealed class SignInHttp : ServiceHttp
        {
            public string path;
            public string token = "standalone-session";

            public SignInHttp() : base(() => "http://localhost", () => "pk_pub_backend", () => "test", () => "build", () => null, () => null) { }

            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                path = requestPath;
                var json = "{\"sessionToken\":\"" + token + "\",\"playerId\":\"device:abc\",\"displayName\":\"Guest\",\"expiresAt\":null}";
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(json) });
            }
        }

        static AuthService Create(ServiceHttp http, string suffix) =>
            (AuthService)typeof(AuthService)
                .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(ServiceHttp), typeof(string) }, null)
                .Invoke(new object[] { http, suffix });

        static string PrefsKeyOf(AuthService auth) =>
            (string)typeof(AuthService).GetProperty("PrefsKey", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(auth);

        [Test]
        public async Task A_standalone_sign_in_keeps_its_session_apart_from_the_main_one()
        {
            var main = Create(new SignInHttp(), null);
            var standalone = Create(new SignInHttp(), "BackendTest");
            var mainKey = PrefsKeyOf(main);
            var standaloneKey = PrefsKeyOf(standalone);
            Assert.AreNotEqual(mainKey, standaloneKey);

            var mainBefore = PlayerPrefs.GetString(mainKey, null);
            try
            {
                var result = await standalone.LoginAsync("device-abc");

                Assert.IsTrue(result.success);
                Assert.AreEqual("standalone-session", standalone.sessionToken);
                Assert.AreEqual("standalone-session", PlayerPrefs.GetString(standaloneKey, null));
                Assert.AreEqual(mainBefore, PlayerPrefs.GetString(mainKey, null), "the main session is untouched");
                Assert.AreEqual(mainBefore, main.sessionToken);

                // A new AuthService for the same standalone backend restores its session from its own key.
                Assert.AreEqual("standalone-session", Create(new SignInHttp(), "BackendTest").sessionToken);
            }
            finally
            {
                PlayerPrefs.DeleteKey(standaloneKey);
                PlayerPrefs.Save();
            }
        }
    }
}
