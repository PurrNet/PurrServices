using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// <c>PurrDeviceSignIn</c>: drop it on an object and the player is signed in with this device, no code. A saved
    /// session that still works is kept; one the service forgot is replaced by a device sign-in.
    /// </summary>
    public class DeviceSignInTests
    {
        sealed class RecordingHttp : ServiceHttp
        {
            public readonly List<(string method, string path, object body)> sent = new List<(string, string, object)>();
            public int sessionStatus = 200;

            public RecordingHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => null, () => null) { }

            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                sent.Add((requestMethod, requestPath, requestBody));
                if (requestMethod == "GET")
                {
                    if (sessionStatus != 200)
                        return Task.FromResult(new HttpResult<T> { success = false, statusCode = sessionStatus, error = "Session expired" });
                    return Task.FromResult(new HttpResult<T>
                        { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>("{\"playerId\":\"system-uuid:saved\",\"displayName\":\"Saved\"}") });
                }
                var json = "{\"sessionToken\":\"new-session\",\"playerId\":\"system-uuid:abc\",\"displayName\":\"Bobsi\",\"expiresAt\":null}";
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(json) });
            }
        }

        const string Suffix = "DeviceSignInTest";

        static Type Component => Type.GetType("PurrNet.Services.PurrDeviceSignIn, PurrServices.Runtime");

        static AuthService Create(ServiceHttp http) =>
            (AuthService)typeof(AuthService)
                .GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(ServiceHttp), typeof(string) }, null)
                .Invoke(new object[] { http, Suffix });

        static string PrefsKeyOf(AuthService auth) =>
            (string)typeof(AuthService).GetProperty("PrefsKey", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(auth);

        static async Task<AuthResult> Run(AuthService auth, string deviceId, string displayName)
        {
            Assert.IsNotNull(Component, "PurrDeviceSignIn exists");
            var run = Component.GetMethod("RunAsync", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(run, "PurrDeviceSignIn.RunAsync(AuthService, string, string)");
            return await (Task<AuthResult>)run.Invoke(null, new object[] { auth, deviceId, displayName });
        }

        string _key;

        [SetUp]
        public void ClearSavedSession()
        {
            _key = PrefsKeyOf(Create(new RecordingHttp()));
            PlayerPrefs.DeleteKey(_key);
        }

        [TearDown]
        public void ForgetSavedSession() => PlayerPrefs.DeleteKey(_key);

        [Test]
        public async Task WithNoSavedSessionItSignsInWithTheDevice()
        {
            var http = new RecordingHttp();
            var result = await Run(Create(http), "device-1", "Bobsi");

            Assert.IsTrue(result.success, result.error);
            Assert.AreEqual(1, http.sent.Count, "one request: the sign-in");
            Assert.AreEqual(("POST", "/api/lobby/auth"), (http.sent[0].method, http.sent[0].path));
            var body = JsonConvert.SerializeObject(http.sent[0].body);
            StringAssert.Contains("\"provider\":\"system-uuid\"", body);
            StringAssert.Contains("\"deviceId\":\"device-1\"", body);
            StringAssert.Contains("\"displayName\":\"Bobsi\"", body);
        }

        [Test]
        public async Task ASavedSessionThatStillWorksIsKept()
        {
            PlayerPrefs.SetString(_key, "saved-session");
            var http = new RecordingHttp();
            var auth = Create(http);

            var result = await Run(auth, "device-1", null);

            Assert.IsTrue(result.success, result.error);
            Assert.AreEqual(1, http.sent.Count, "only the session check, no new sign-in");
            Assert.AreEqual("GET", http.sent[0].method);
            Assert.AreEqual("saved-session", auth.sessionToken);
        }

        [Test]
        public async Task ASessionTheServiceForgotIsReplacedByADeviceSignIn()
        {
            PlayerPrefs.SetString(_key, "forgotten-session");
            var http = new RecordingHttp { sessionStatus = 401 };
            var auth = Create(http);

            var result = await Run(auth, "device-1", null);

            Assert.IsTrue(result.success, result.error);
            Assert.AreEqual(new[] { "GET", "POST" }, http.sent.ConvertAll(s => s.method).ToArray());
            Assert.AreEqual("new-session", auth.sessionToken);
        }

        [Test]
        public void TheDeviceIdIsStableAndNeverEmpty()
        {
            Assert.IsNotNull(Component, "PurrDeviceSignIn exists");
            var id = (string)Component.GetMethod("DeviceId", BindingFlags.Static | BindingFlags.Public).Invoke(null, null);
            Assert.IsFalse(string.IsNullOrEmpty(id));
            Assert.AreNotEqual(SystemInfo.unsupportedIdentifier, id);
            Assert.LessOrEqual(id.Length, 128, "the service takes at most 128 characters");
            Assert.AreEqual(id, Component.GetMethod("DeviceId").Invoke(null, null));
        }
    }
}
