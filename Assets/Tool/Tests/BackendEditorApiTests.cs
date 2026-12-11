using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using PurrNet.Services.Editor;
using UnityEditor;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// <c>PurrBackendEditor</c>: what the PurrBackend window does, as one public call each, so a script, CI or an AI agent
    /// can sign in, deploy, roll back and read versions and logs without the window (and without its dialogs).
    /// </summary>
    public class BackendEditorApiTests
    {
        const string Project = "11111111-2222-4333-8444-555555555555";

        static Type Api => Type.GetType("PurrNet.Services.Editor.PurrBackendEditor, PurrServices.Editor");

        readonly List<EditorHostingClient.Request> _sent = new List<EditorHostingClient.Request>();
        Func<EditorHostingClient.Request, EditorHostingClient.Response> _answer;
        string _sessionKey, _savedSession, _hostingKey, _savedHostingKey, _folder;

        static object Call(string name, params object[] args)
        {
            Assert.IsNotNull(Api, "PurrBackendEditor exists");
            var method = Api.GetMethod(name, BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(method, $"PurrBackendEditor.{name}");
            // Reflection takes every parameter: the optional ones left out get their defaults.
            var all = new object[method.GetParameters().Length];
            for (var i = 0; i < all.Length; i++) all[i] = i < args.Length ? args[i] : Type.Missing;
            return method.Invoke(null, BindingFlags.OptionalParamBinding, null, all, null);
        }

        static async Task<EditorHostingClient.Result<T>> Await<T>(object task) => await (Task<EditorHostingClient.Result<T>>)task;

        static EditorHostingClient.Response Json(int status, object body) =>
            new EditorHostingClient.Response { status = status, text = JToken.FromObject(body).ToString() };

        [SetUp]
        public void SetUp()
        {
            Assert.IsNotNull(Api, "PurrBackendEditor exists");
            _sent.Clear(); // NUnit runs every test on one instance of the fixture
            _sessionKey = (string)Api.GetProperty("sessionPref", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            _hostingKey = (string)Api.GetProperty("hostingKeyPref", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
            _savedSession = EditorPrefs.GetString(_sessionKey, null);
            _savedHostingKey = EditorPrefs.GetString(_hostingKey, null);
            EditorPrefs.DeleteKey(_hostingKey);
            EditorPrefs.SetString(_sessionKey, "pes_test");
            Func<EditorHostingClient.Request, Task<EditorHostingClient.Response>> send = request =>
            {
                _sent.Add(request);
                return Task.FromResult(_answer(request));
            };
            Api.GetField("_send", BindingFlags.NonPublic | BindingFlags.Static).SetValue(null, send);

            _folder = Path.Combine(Path.GetTempPath(), "purr-backend-api-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_folder);
            File.WriteAllText(Path.Combine(_folder, "Hello.cs"), "public static class Hello { }");
        }

        [TearDown]
        public void TearDown()
        {
            if (Api == null) return; // SetUp already failed: nothing was changed
            Api.GetField("_send", BindingFlags.NonPublic | BindingFlags.Static)?.SetValue(null, null);
            if (_savedSession == null) EditorPrefs.DeleteKey(_sessionKey); else EditorPrefs.SetString(_sessionKey, _savedSession);
            if (_savedHostingKey != null) EditorPrefs.SetString(_hostingKey, _savedHostingKey);
            Directory.Delete(_folder, true);
        }

        static object VersionsBody(string live) => new
        {
            hosting = new { who = "editor" },
            live,
            versions = live == null ? Array.Empty<object>() : new object[] { new { version = live } },
        };

        [Test]
        public async Task DeployReadsTheLiveVersionThenSendsTheFolderToTheProjectAndScope()
        {
            _answer = r => r.method == "GET" ? Json(200, VersionsBody("1")) : Json(200, new { version = "2", live = "2", versions = Array.Empty<object>() });

            var result = await Await<EditorHostingClient.Versions>(Call("DeployAsync", _folder, Project, "production"));

            Assert.IsTrue(result.ok, result.error);
            Assert.AreEqual("2", result.data.version);
            Assert.AreEqual(2, _sent.Count);
            Assert.AreEqual("GET", _sent[0].method);
            var deploy = _sent[1];
            StringAssert.EndsWith($"/api/editor/projects/{Project}/hosting/deploy", deploy.url);
            Assert.AreEqual("production", deploy.headers["X-Purr-Scope"]);
            Assert.AreEqual("Bearer pes_test", deploy.headers["Authorization"]);
            var body = JObject.Parse(deploy.body);
            Assert.AreEqual("1", (string)body["replaces"], "replaces the version live now");
            Assert.AreEqual("Hello.cs", (string)body["files"][0]["path"]);
        }

        [Test]
        public async Task ADeployWithHostingOffIsRefusedBeforeAnythingIsSent()
        {
            _answer = r => Json(200, new { hosting = (object)null, live = (string)null, versions = Array.Empty<object>() });

            var result = await Await<EditorHostingClient.Versions>(Call("DeployAsync", _folder, Project, "production"));

            Assert.IsFalse(result.ok);
            Assert.AreEqual("hosting_off", result.code);
            StringAssert.Contains("production", result.error);
            Assert.AreEqual(1, _sent.Count, "only the versions were read");
        }

        [Test]
        public async Task NotSignedInSaysSoAndSendsNothing()
        {
            EditorPrefs.DeleteKey(_sessionKey);
            _answer = r => throw new AssertionException("nothing may be sent");

            var result = await Await<EditorHostingClient.Versions>(Call("DeployAsync", _folder, Project, "production"));

            Assert.IsFalse(result.ok);
            Assert.AreEqual("editor_session_required", result.code);
            Assert.IsEmpty(_sent);
        }

        [Test]
        public async Task RollbackReplacesTheLiveVersion()
        {
            _answer = r => r.method == "GET" ? Json(200, VersionsBody("3")) : Json(200, VersionsBody("2"));

            var result = await Await<EditorHostingClient.Versions>(Call("RollbackAsync", "2", Project, "production"));

            Assert.IsTrue(result.ok, result.error);
            var rollback = _sent[1];
            StringAssert.EndsWith("/hosting/rollback", rollback.url);
            var body = JObject.Parse(rollback.body);
            Assert.AreEqual("2", (string)body["version"]);
            Assert.AreEqual("3", (string)body["replaces"]);
        }

        [Test]
        public async Task SignInGivesTheLinkAndCodeAndKeepsTheSessionOnceTheCodeIsTyped()
        {
            EditorPrefs.DeleteKey(_sessionKey);
            _answer = r => r.url.EndsWith("/api/editor/sign-in")
                ? Json(200, new { url = "https://purrnet.test/editor/sign-in/abc", userCode = "ABCD-EFGH", pollToken = "poll", interval = 0, expiresIn = 60 })
                : Json(200, new { status = "signed_in", sessionToken = "pes_new", userName = "bobsi" });

            var started = await Await<EditorHostingClient.SignInStart>(Call("StartSignInAsync"));
            Assert.IsTrue(started.ok, started.error);
            Assert.AreEqual("ABCD-EFGH", started.data.userCode);
            Assert.AreEqual("https://purrnet.test/editor/sign-in/abc", started.data.url);

            var finished = await Await<EditorHostingClient.SignInPoll>(Call("WaitForSignInAsync", started.data, default(System.Threading.CancellationToken)));
            Assert.IsTrue(finished.ok, finished.error);
            Assert.AreEqual("pes_new", EditorPrefs.GetString(_sessionKey, null), "the session is kept for the window and later calls");
        }
    }
}
