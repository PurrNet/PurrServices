using System.Collections;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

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
            public Task answer = Task.CompletedTask;

            public SignInHttp() : base(() => "http://localhost", () => "pk_pub_backend", () => "test", () => "build", () => null, () => null) { }

            public override async Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                path = requestPath;
                await answer;
                var json = "{\"sessionToken\":\"" + token + "\",\"playerId\":\"device:abc\",\"displayName\":\"Guest\",\"expiresAt\":null}";
                return new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(json) };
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

        sealed class RenameHttp : ServiceHttp
        {
            /// <summary>The session requests go with: [0], changed by the test.</summary>
            public readonly string[] session;
            public string answer = "{\"playerId\":\"device:abc\",\"displayName\":\"Ash #1f3a\",\"provider\":\"system-uuid\"}";
            public bool succeed = true;

            RenameHttp(string[] session) : base(() => "http://localhost", () => "pk_pub_backend", () => "test", () => "build", () => session[0], () => null) =>
                this.session = session;

            public RenameHttp() : this(new[] { "standalone-session" }) { }

            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default) =>
                Task.FromResult(succeed
                    ? new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(answer) }
                    : new HttpResult<T> { success = false, statusCode = 409, errorCode = PlayerDataErrors.NameTaken });
        }

        [Test]
        public async Task Setting_the_display_name_updates_the_signed_in_name_to_what_the_service_kept()
        {
            var auth = Create(new SignInHttp(), "RenameTest");
            try
            {
                Assert.IsTrue((await auth.LoginAsync("device-abc")).success);
                Assert.AreEqual("Guest", auth.displayName);

                var http = new RenameHttp();
                // Wired as PurrServices wires its own account client to its standalone sign-in.
                var account = new PlayerAccountService(http);
                var renamedIf = typeof(AuthService).GetMethod("RenamedIf", BindingFlags.Instance | BindingFlags.NonPublic);
                typeof(PlayerAccountService).GetField("nameChanged", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(account, System.Delegate.CreateDelegate(typeof(System.Action<string, string>), auth, renamedIf));
                Assert.IsTrue((await account.SetDisplayNameAsync("Ash")).success);
                Assert.AreEqual("Ash #1f3a", auth.displayName, "the name the service answered, not the one asked for");

                http.succeed = false;
                Assert.AreEqual(PlayerDataErrors.NameTaken, (await account.SetDisplayNameAsync("Bea")).errorCode);
                Assert.AreEqual("Ash #1f3a", auth.displayName, "a refused rename changes nothing");

                // A rename sent with a session that is no longer the current one never renames the account signed in since.
                http.succeed = true;
                http.session[0] = "an-older-session";
                await account.SetDisplayNameAsync("Cy");
                Assert.AreEqual("Ash #1f3a", auth.displayName);
            }
            finally
            {
                PlayerPrefs.DeleteKey(PrefsKeyOf(auth));
                PlayerPrefs.Save();
            }
        }

        // Only these tests use this sign-in and these names, so no saved session of the project is touched.
        const string TestSuffix = "NamedCopyTest";
        const string CopyA = "NamedCopyTest A";
        const string CopyB = "NamedCopyTest B";

        /// <summary>What Unity calls when a run starts: no name given yet, and PurrServices not started.</summary>
        static void StartNewRun() =>
            typeof(PurrServicesSettings).GetMethod("ResetSavedSession", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);

        static AuthService CreateInNewRun(ServiceHttp http, string copyName)
        {
            StartNewRun();
            if (copyName != null)
                Assert.IsTrue(PurrServicesSettings.SeparateSavedSession(copyName), "PurrServices has not started in this run");
            return Create(http, TestSuffix);
        }

        static void ForgetTestSessions()
        {
            foreach (var copyName in new[] { null, CopyA, CopyB })
                PlayerPrefs.DeleteKey(PrefsKeyOf(CreateInNewRun(new SignInHttp(), copyName)));
            PlayerPrefs.Save();
            StartNewRun();
        }

        [Test]
        public async Task A_named_copy_never_touches_the_session_the_other_copies_share()
        {
            ForgetTestSessions();
            try
            {
                var shared = CreateInNewRun(new SignInHttp { token = "first-copy" }, null);
                var sharedKey = PrefsKeyOf(shared);
                Assert.IsTrue((await shared.LoginAsync("device-first")).success);

                var named = CreateInNewRun(new SignInHttp { token = "second-copy" }, CopyA);
                Assert.IsFalse(named.isAuthenticated, "it must not start signed in as the first copy");
                var project = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Application.dataPath));
                StringAssert.EndsWith(project.ToLowerInvariant(), PrefsKeyOf(named).ToLowerInvariant(), "clones in folders with the same name stay apart");

                Assert.IsTrue((await named.LoginAsync("device-second")).success);
                Assert.AreEqual("first-copy", PlayerPrefs.GetString(sharedKey, null));
                Assert.AreEqual("second-copy", CreateInNewRun(new SignInHttp(), CopyA).sessionToken, "the same name finds its session again");
                Assert.IsFalse(CreateInNewRun(new SignInHttp(), CopyB).isAuthenticated, "another name is another session");

                named.Logout();
                Assert.AreEqual("first-copy", CreateInNewRun(new SignInHttp(), null).sessionToken);
                Assert.IsFalse(CreateInNewRun(new SignInHttp(), CopyA).isAuthenticated);
            }
            finally
            {
                ForgetTestSessions();
            }
        }

        [Test]
        public async Task A_sign_in_keeps_the_saved_session_it_started_with()
        {
            ForgetTestSessions();
            try
            {
                var answer = new TaskCompletionSource<bool>();
                var old = CreateInNewRun(new SignInHttp { token = "old", answer = answer.Task }, CopyA);
                var signingIn = old.LoginAsync("device-old");

                var current = CreateInNewRun(new SignInHttp { token = "current" }, CopyB);
                Assert.IsTrue((await current.LoginAsync("device-current")).success);

                answer.SetResult(true);
                Assert.IsTrue((await signingIn).success);
                Assert.AreEqual("current", PlayerPrefs.GetString(PrefsKeyOf(current), null), "a late answer is saved where its sign-in started");
                Assert.AreEqual("old", PlayerPrefs.GetString(PrefsKeyOf(old), null));

                old.Logout();
                Assert.AreEqual("current", PlayerPrefs.GetString(PrefsKeyOf(current), null), "signing out deletes only its own session");
            }
            finally
            {
                ForgetTestSessions();
            }
        }

        [Test]
        public void Saved_session_keys_never_meet()
        {
            var method = typeof(AuthService).GetMethod("SessionKey", BindingFlags.Static | BindingFlags.NonPublic);
            string Key(string suffix, string copyName, string project) => (string)method.Invoke(null, new object[] { suffix, copyName, project });

            // Sessions saved by earlier versions are still found.
            Assert.AreEqual("PurrServices_SessionToken", Key("", null, null));
            Assert.AreEqual("PurrServices_SessionToken_Backend", Key("_Backend", null, null));
            Assert.AreEqual("PurrServices_SessionToken_Game", Key("", null, "/one/Game"));
            Assert.AreEqual("PurrServices_SessionToken_Backend_Game", Key("_Backend", null, "/one/Game"));
            var folder = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(Application.dataPath));
            StartNewRun();
            Assert.AreEqual("PurrServices_SessionToken_" + folder, PrefsKeyOf(Create(new SignInHttp(), null)));

            // A named session is never an unnamed one of a project whose folder is called like the rest of its key.
            Assert.AreNotEqual(Key("_Backend", "QA", "/one/Game"), Key("", null, "/one/Backend.2.QA_Game"));
            Assert.AreNotEqual(Key("_Backend", "QA", "/one/Game"), Key("", null, "/one/Backend.2.QA_/one/Game"));
            StringAssert.DoesNotStartWith(Key("", null, null), Key("_Backend", "QA", "/one/Game"));
            StringAssert.DoesNotStartWith(Key("", null, null), Key("", "QA", null));

            // Clones in folders with the same name.
            Assert.AreNotEqual(Key("", "QA", "/one/Game"), Key("", "QA", "/two/Game"));
            Assert.AreNotEqual(Key("_Backend", "QA", "/one/Game"), Key("_Backend", "QA", "/two/Game"));

            Assert.AreNotEqual(Key("", "QA", "Game_Debug"), Key("", "QA_Game", "Debug"));
            Assert.AreNotEqual(Key("", "Backend", null), Key("_Backend", null, null));
            Assert.AreNotEqual(Key("", "QA", null), Key("_Backend", "QA", null));
        }

#if UNITY_EDITOR_WIN
        [Test]
        public void Folders_that_differ_only_by_case_keep_their_own_named_session()
        {
            const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var onDisk = typeof(AuthService).GetMethod("PathOnDisk", Hidden);
            var sessionKey = typeof(AuthService).GetMethod("SessionKey", Hidden);
            string Key(string project) =>
                (string)sessionKey.Invoke(null, new object[] { "_" + TestSuffix, CopyA, onDisk.Invoke(null, new object[] { project }) });

            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PurrServices_" + System.Guid.NewGuid().ToString("N"));
            var upper = System.IO.Path.Combine(root, "Test", "Game");
            var lower = System.IO.Path.Combine(root, "test", "Game");
            System.IO.Directory.CreateDirectory(root);
            string upperKey = null, lowerKey = null;
            try
            {
                // Case is ignored here: one folder, however it is written.
                System.IO.Directory.CreateDirectory(upper);
                Assert.AreEqual(Key(upper), Key(lower));
                Assert.AreEqual(Key(upper), Key(upper.ToUpperInvariant()));
                StringAssert.EndsWith(@"\Test\Game", Key(lower));
                StringAssert.DoesNotContain("?", Key(lower));
                Assert.AreEqual(root + "-missing", onDisk.Invoke(null, new object[] { root + "-missing" }), "no such folder: as given");

                System.IO.Directory.Delete(System.IO.Path.Combine(root, "Test"), true);
                using (var fsutil = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil.exe", "file setCaseSensitiveInfo \"" + root + "\" enable")
                    { UseShellExecute = false, CreateNoWindow = true }))
                {
                    fsutil.WaitForExit();
                    if (fsutil.ExitCode != 0)
                        Assert.Ignore("This PC can't make a case-sensitive folder.");
                }
                System.IO.Directory.CreateDirectory(upper);
                System.IO.Directory.CreateDirectory(lower);
                Assert.AreEqual(2, System.IO.Directory.GetDirectories(root).Length, "two projects");

                upperKey = Key(upper);
                lowerKey = Key(lower);
                Assert.AreNotEqual(upperKey, lowerKey);

                // PlayerPrefs is the registry, which ignores case: the sessions have to stay apart there too.
                PlayerPrefs.SetString(upperKey, "upper");
                PlayerPrefs.SetString(lowerKey, "lower");
                PlayerPrefs.Save();
                Assert.AreEqual("upper", PlayerPrefs.GetString(upperKey, null));
                PlayerPrefs.DeleteKey(lowerKey);
                PlayerPrefs.Save();
                Assert.AreEqual("upper", PlayerPrefs.GetString(upperKey, null));
            }
            finally
            {
                if (upperKey != null) PlayerPrefs.DeleteKey(upperKey);
                if (lowerKey != null) PlayerPrefs.DeleteKey(lowerKey);
                PlayerPrefs.Save();
                System.IO.Directory.Delete(root, true);
            }
        }
#endif

        [UnityTest]
        public IEnumerator A_session_name_is_only_taken_before_PurrServices_starts()
        {
            yield return new EnterPlayMode();
            try
            {
                var sharedKey = PrefsKeyOf(PurrServices.auth);
                Assert.IsFalse(PurrServicesSettings.SeparateSavedSession(CopyA), "PurrServices is running");

                Object.DestroyImmediate(PurrServices.instance.component.gameObject);
                Assert.IsFalse(PurrServicesSettings.SeparateSavedSession(CopyA), "destroying PurrServices does not start a new run");
                Assert.AreEqual(sharedKey, PrefsKeyOf(PurrServices.auth), "made again, it uses the same saved session");

                Object.DestroyImmediate(PurrServices.instance.component.gameObject);
                StartNewRun();
                Assert.IsTrue(PurrServicesSettings.SeparateSavedSession(CopyA));
                Assert.AreNotEqual(sharedKey, PrefsKeyOf(PurrServices.auth));
                Assert.IsFalse(PurrServices.isAuthenticated);
                Assert.IsFalse(PurrServicesSettings.SeparateSavedSession(CopyB), "too late for another name");
            }
            finally
            {
                if (Application.isPlaying)
                    Object.DestroyImmediate(PurrServices.instance.component.gameObject);
                StartNewRun();
            }
            yield return new ExitPlayMode();
        }
    }
}
