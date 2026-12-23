using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using PurrNet.Services.Editor;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// PurrNet-hosted functions from the editor (PurrNet Backend docs/CLOUD_CODE_DESIGN.md, "Step 7"): functions live in a
    /// folder whose assembly definition player builds exclude, the Backend window uploads that folder's source through the
    /// website's editor routes, and a player build refuses to go on if function code could reach it (review finding 25).
    /// </summary>
    public class FunctionsHostingTests
    {
        string _root;

        [SetUp]
        public void SetUp()
        {
            _root = Path.Combine(Path.GetTempPath(), "purr-functions-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        void Write(string relative, string text)
        {
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, text);
        }

        static string Resolve(string guid) => guid == "abc123" ? FunctionsFolders.ApiAssembly : null;

        [Test]
        public void AFunctionsFolderIsAnAssemblyThatReferencesTheFunctionsApi()
        {
            Assert.IsTrue(FunctionsFolders.ReferencesFunctions("{\"name\":\"Game.Functions\",\"references\":[\"PurrNet.Functions\"]}", Resolve));
            Assert.IsTrue(FunctionsFolders.ReferencesFunctions("{\"name\":\"Game.Functions\",\"references\":[\"GUID:abc123\"]}", Resolve));
            Assert.IsFalse(FunctionsFolders.ReferencesFunctions("{\"name\":\"Game\",\"references\":[\"PurrServices.Runtime\"]}", Resolve));
            Assert.IsFalse(FunctionsFolders.ReferencesFunctions("{\"name\":\"Game\"}", Resolve));
            Assert.IsFalse(FunctionsFolders.ReferencesFunctions("not json", Resolve));
        }

        [Test]
        public void OnlyAnAssemblyForTheEditorAloneIsKeptOutOfPlayerBuilds()
        {
            Assert.IsTrue(FunctionsFolders.IsEditorOnly("{\"includePlatforms\":[\"Editor\"]}"));
            Assert.IsFalse(FunctionsFolders.IsEditorOnly("{\"includePlatforms\":[]}"));
            Assert.IsFalse(FunctionsFolders.IsEditorOnly("{}"));
            Assert.IsFalse(FunctionsFolders.IsEditorOnly("{\"includePlatforms\":[\"Editor\",\"WindowsStandalone64\"]}"));
            // Excluding platforms still builds it for every other one, a new platform included.
            Assert.IsFalse(FunctionsFolders.IsEditorOnly("{\"includePlatforms\":[],\"excludePlatforms\":[\"WindowsStandalone64\"]}"));
        }

        [Test]
        public void ANewFunctionsFolderIsEditorOnlyAndReferencesTheApi()
        {
            var folder = Path.Combine(_root, "PurrFunctions");
            var asmdef = FunctionsFolders.CreateFolder(folder, "MyGame.Functions");
            var json = File.ReadAllText(asmdef);
            Assert.IsTrue(FunctionsFolders.IsEditorOnly(json));
            Assert.IsTrue(FunctionsFolders.ReferencesFunctions(json, Resolve));
            Assert.AreEqual("MyGame.Functions", (string)JObject.Parse(json)["name"]);
            // With an example to start from, which deploys as it is.
            var collected = FunctionsFolders.Collect(folder);
            Assert.IsEmpty(collected.problems);
            Assert.AreEqual(1, collected.files.Count);
            StringAssert.Contains("[PurrFunction(", collected.files[0].text);
            // An existing folder is never overwritten.
            Assert.Throws<InvalidOperationException>(() => FunctionsFolders.CreateFolder(folder, "MyGame.Functions"));
        }

        [Test]
        public void ADeployTakesTheFolderSourceAndNothingElse()
        {
            Write("Rewards.cs", "class A {}");
            Write("Shop/Prices.cs", "class B {}");
            Write("Shop/notes.txt", "not code");
            Write("Rewards.cs.meta", "guid: 1");
            // Another assembly inside it is not part of it, nor are folders Unity ignores.
            Write("Other/Other.asmdef", "{\"name\":\"Other\"}");
            Write("Other/C.cs", "class C {}");
            Write("Samples~/D.cs", "class D {}");
            Write(".hidden/E.cs", "class E {}");
            var collected = FunctionsFolders.Collect(_root);
            Assert.IsEmpty(collected.problems);
            CollectionAssert.AreEqual(new[] { "Rewards.cs", "Shop/Prices.cs" }, collected.files.Select(f => f.path).ToArray());
            Assert.AreEqual("class B {}", collected.files[1].text);
        }

        [Test]
        public void SourceTheBuilderWouldRefuseIsNamedBeforeAnythingIsSent()
        {
            Write("My Rewards.cs", "class A {}");
            Write("Ok.cs", "class B {}");
            var named = FunctionsFolders.Collect(_root);
            Assert.AreEqual(1, named.problems.Count);
            StringAssert.Contains("My Rewards.cs", named.problems[0]);

            TearDown();
            SetUp();
            Write("Big.cs", new string('x', FunctionsFolders.MaxSourceBytes + 1));
            StringAssert.Contains("1 MB", FunctionsFolders.Collect(_root).problems.Single());

            TearDown();
            SetUp();
            for (var i = 0; i <= FunctionsFolders.MaxFiles; i++) Write($"F{i}.cs", "class F" + i + " {}");
            StringAssert.Contains(FunctionsFolders.MaxFiles.ToString(), FunctionsFolders.Collect(_root).problems.Single());

            TearDown();
            SetUp();
            Assert.AreEqual(1, FunctionsFolders.Collect(_root).problems.Count, "an empty folder deploys nothing");
        }

        sealed class Recorded
        {
            public string method;
            public string url;
            public Dictionary<string, string> headers;
            public string body;
        }

        static EditorHostingClient Client(List<Recorded> sent, int status, string answer, string session = "pes_" + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef") =>
            new EditorHostingClient("http://127.0.0.1:47614/", () => session, request =>
            {
                sent.Add(new Recorded { method = request.method, url = request.url, headers = request.headers, body = request.body });
                return Task.FromResult(new EditorHostingClient.Response { status = status, text = answer });
            });

        [Test]
        public async Task ADeployGoesToTheWebsiteForTheProjectAndScopeWithTheEditorSession()
        {
            var sent = new List<Recorded>();
            var client = Client(sent, 200, "{\"version\":\"3\",\"sourceSha256\":\"" + new string('a', 64) + "\",\"live\":\"3\",\"versions\":[]}");
            var files = new List<FunctionsFolders.SourceFile> { new FunctionsFolders.SourceFile { path = "Rewards.cs", text = "class A {}" } };
            var result = await client.DeployAsync("11111111-2222-3333-4444-555555555555", "production", files, "2");
            Assert.IsTrue(result.ok, result.error);
            Assert.AreEqual("3", result.data.version);
            var request = sent.Single();
            Assert.AreEqual("POST", request.method);
            Assert.AreEqual("http://127.0.0.1:47614/api/editor/projects/11111111-2222-3333-4444-555555555555/hosting/deploy", request.url);
            Assert.AreEqual("production", request.headers["X-Purr-Scope"]);
            StringAssert.StartsWith("Bearer pes_", request.headers["Authorization"]);
            var body = JObject.Parse(request.body);
            Assert.AreEqual("2", (string)body["replaces"]);
            Assert.AreEqual("Rewards.cs", (string)body["files"][0]["path"]);
            Assert.AreEqual(new[] { "files", "replaces" }, body.Properties().Select(p => p.Name).OrderBy(n => n).ToArray());
        }

        static EditorHostingClient StandaloneClient(List<Recorded> sent, int status, string answer) =>
            EditorHostingClient.Standalone("https://backend.example.test/", () => "akh_" + new string('k', 40), request =>
            {
                sent.Add(new Recorded { method = request.method, url = request.url, headers = request.headers, body = request.body });
                return Task.FromResult(new EditorHostingClient.Response { status = status, text = answer });
            });

        [Test]
        public async Task WithAStandaloneKeyEachOperationGoesStraightToTheBackendsHostingRoute()
        {
            var sent = new List<Recorded>();
            var client = StandaloneClient(sent, 200, "{\"live\":\"1\",\"versions\":[],\"logs\":[]}");
            await client.DeployAsync("ignored", "production", new List<FunctionsFolders.SourceFile>(), null);
            await client.RollbackAsync("ignored", "production", "1", "2");
            await client.VersionsAsync("ignored", "production");
            await client.LogsAsync("ignored", "production", 50);
            Assert.AreEqual(new[]
            {
                "POST https://backend.example.test/api/hosting/deploy",
                "POST https://backend.example.test/api/hosting/rollback",
                "GET https://backend.example.test/api/hosting/versions",
                "GET https://backend.example.test/api/hosting/logs?limit=50",
            }, sent.Select(r => r.method + " " + r.url).ToArray());
            foreach (var request in sent)
            {
                Assert.AreEqual("Bearer akh_" + new string('k', 40), request.headers["Authorization"]);
                Assert.AreEqual("production", request.headers["X-Purr-Scope"]);
            }
        }

        [Test]
        public async Task WithoutAStandaloneKeyNothingIsSent()
        {
            var sent = new List<Recorded>();
            var client = EditorHostingClient.Standalone("https://backend.example.test", () => null, request =>
            {
                sent.Add(new Recorded());
                return Task.FromResult(new EditorHostingClient.Response { status = 200, text = "{}" });
            });
            var result = await client.VersionsAsync("ignored", "production");
            Assert.IsFalse(result.ok);
            Assert.AreEqual(0, sent.Count);
        }

        [Test]
        public async Task TheFirstDeploySaysItReplacesNothing()
        {
            var sent = new List<Recorded>();
            await Client(sent, 200, "{\"version\":\"1\"}").DeployAsync("p1abcdef", "production", new List<FunctionsFolders.SourceFile>(), null);
            Assert.AreEqual(JTokenType.Null, JObject.Parse(sent.Single().body)["replaces"].Type);
        }

        // A scope's first deploy makes its hosted function, whose network takes a few minutes (live 2026-12-04: 3 min 52 s).
        // The backend answers hosting_preparing meanwhile; the editor waits and deploys again by itself.
        [Test]
        public async Task ADeployWhileHostingIsBeingPreparedWaitsAndDeploysAgain()
        {
            var sent = 0;
            var waits = new List<int>();
            var client = new EditorHostingClient("http://127.0.0.1:47614/", () => "akh_key", request =>
            {
                sent++;
                return Task.FromResult(sent < 3
                    ? new EditorHostingClient.Response { status = 503, text = "{\"code\":\"hosting_preparing\",\"error\":\"preparing\"}" }
                    : new EditorHostingClient.Response { status = 200, text = "{\"version\":\"1\",\"live\":\"1\"}" });
            });
            var result = await client.DeployWhenReadyAsync("p1abcdef", "production", new List<FunctionsFolders.SourceFile>(), null, seconds =>
            {
                waits.Add(seconds);
                return Task.CompletedTask;
            });
            Assert.IsTrue(result.ok, result.error);
            Assert.AreEqual(3, sent);
            CollectionAssert.AreEqual(new[] { 60, 60 }, waits);
        }

        static readonly List<FunctionsFolders.SourceFile> HashedSource = new List<FunctionsFolders.SourceFile>
        {
            new FunctionsFolders.SourceFile { path = "b/B.cs", text = "class B {} // é ✓" },
            new FunctionsFolders.SourceFile { path = "A.cs", text = "class A {}\n" },
        };

        // The backend's sourceSha256 of HashedSource (src/hosting/source.ts), worked out by the backend itself.
        const string HashedSourceSha256 = "543ad4700ed34888bfdd5e50367071155ec8bb4661f93b389ed440d455611cfd";

        static EditorHostingClient DeployTimesOutThen(string versionsJson, List<string> sent) =>
            new EditorHostingClient("http://127.0.0.1:47614/", () => "akh_key", request =>
            {
                sent.Add(request.method + " " + request.url);
                return Task.FromResult(request.method == "POST"
                    ? new EditorHostingClient.Response { status = 0, networkError = "Request timeout" }
                    : new EditorHostingClient.Response { status = 200, text = versionsJson });
            });

        // A deploy can outlast the editor's wait and still go live: the versions say whether this source is live now.
        [Test]
        public async Task ADeployThatTimedOutButWentLiveIsReportedLive()
        {
            var sent = new List<string>();
            var versions = "{\"hosting\":{\"deployFrom\":\"editor\"},\"live\":\"4\",\"versions\":[{\"version\":\"4\",\"sourceSha256\":\"" + HashedSourceSha256 + "\"}]}";
            var result = await DeployTimesOutThen(versions, sent).DeployWhenReadyAsync("p1abcdef", "production", HashedSource, "3", _ => Task.CompletedTask);
            Assert.IsTrue(result.ok, result.error);
            Assert.AreEqual("4", result.data.version);
            Assert.AreEqual(2, sent.Count, string.Join("\n", sent));
            StringAssert.EndsWith("/versions", sent[1]);
        }

        [Test]
        public async Task ADeployThatTimedOutAndDidNotGoLiveSaysWhatIsLive()
        {
            var sent = new List<string>();
            var versions = "{\"hosting\":{\"deployFrom\":\"editor\"},\"live\":\"3\",\"versions\":[{\"version\":\"3\",\"sourceSha256\":\"0000\"}]}";
            var result = await DeployTimesOutThen(versions, sent).DeployWhenReadyAsync("p1abcdef", "production", HashedSource, "3", _ => Task.CompletedTask);
            Assert.IsFalse(result.ok);
            Assert.AreEqual("deploy_not_live", result.code);
            StringAssert.Contains("Version 3 is live", result.error);
            StringAssert.Contains("did not go live", result.error);
        }

        [Test]
        public async Task ARefusedDeployIsNotCheckedAgainstTheVersions()
        {
            var sent = new List<string>();
            var client = new EditorHostingClient("http://127.0.0.1:47614/", () => "akh_key", request =>
            {
                sent.Add(request.method);
                return Task.FromResult(new EditorHostingClient.Response { status = 400, text = "{\"code\":\"build_failed\",\"error\":\"did not build\"}" });
            });
            var result = await client.DeployWhenReadyAsync("p1abcdef", "production", HashedSource, "3", _ => Task.CompletedTask);
            Assert.AreEqual("build_failed", result.code);
            Assert.AreEqual(1, sent.Count);
        }

        [Test]
        public void TheEditorHashesSourceAsTheBackendDoes()
        {
            var hash = typeof(FunctionsFolders).GetMethod("SourceSha256");
            Assert.IsNotNull(hash, "FunctionsFolders.SourceSha256");
            Assert.AreEqual(HashedSourceSha256, hash.Invoke(null, new object[] { HashedSource }));
        }

        [Test]
        public async Task ADeployGivesUpWaitingForHostingAfterAFewTries()
        {
            var sent = 0;
            var client = new EditorHostingClient("http://127.0.0.1:47614/", () => "akh_key", request =>
            {
                sent++;
                return Task.FromResult(new EditorHostingClient.Response { status = 503, text = "{\"code\":\"hosting_preparing\",\"error\":\"preparing\"}" });
            });
            var result = await client.DeployWhenReadyAsync("p1abcdef", "production", new List<FunctionsFolders.SourceFile>(), null, _ => Task.CompletedTask);
            Assert.AreEqual("hosting_preparing", result.code);
            // Within the backend's 10 deploys an hour.
            Assert.AreEqual(EditorHostingClient.PreparingRetries + 1, sent);
            Assert.LessOrEqual(sent, 9);
        }

        [Test]
        public async Task ABuildProblemComesBackWithItsFileAndLine()
        {
            var sent = new List<Recorded>();
            var answer = "{\"error\":\"The functions did not build; nothing was changed\",\"code\":\"build_failed\"," +
                         "\"problems\":[{\"file\":\"Rewards.cs\",\"line\":7,\"code\":\"CS0103\",\"message\":\"The name 'x' does not exist\"}]}";
            var result = await Client(sent, 400, answer).DeployAsync("p1abcdef", "production", new List<FunctionsFolders.SourceFile>(), null);
            Assert.IsFalse(result.ok);
            Assert.AreEqual("build_failed", result.code);
            Assert.AreEqual(400, result.status);
            Assert.AreEqual("The functions did not build; nothing was changed", result.error);
            var problem = result.problems.Single();
            Assert.AreEqual("Rewards.cs", problem.file);
            Assert.AreEqual(7, problem.line);
            Assert.AreEqual("CS0103", problem.code);
        }

        [Test]
        public async Task VersionsLogsAndRollbackUseTheirOwnRoutes()
        {
            var sent = new List<Recorded>();
            var versions = await Client(sent, 200,
                "{\"hosting\":{\"deployFrom\":\"both\"},\"live\":\"2\",\"versions\":[{\"version\":\"2\",\"sourceSha256\":\"ab\",\"baseline\":1," +
                "\"deployedAt\":\"2026-12-03T12:00:00.000Z\",\"functions\":[{\"name\":\"claim\",\"callers\":\"players\"}]}]}")
                .VersionsAsync("p1abcdef", "editor");
            Assert.IsTrue(versions.ok);
            Assert.AreEqual("both", versions.data.hosting.deployFrom);
            Assert.AreEqual("claim", versions.data.versions[0].functions[0].name);
            Assert.AreEqual("GET", sent[0].method);
            Assert.AreEqual("http://127.0.0.1:47614/api/editor/projects/p1abcdef/hosting/versions", sent[0].url);
            Assert.IsNull(sent[0].body);

            var logs = await Client(sent, 200,
                "{\"logs\":[{\"playerId\":null,\"callId\":\"call_1\",\"function\":\"claim\",\"at\":\"2026-12-03T12:00:00.000Z\",\"outcome\":\"ok\",\"lines\":[\"hi\"]}]}")
                .LogsAsync("p1abcdef", "editor", 50);
            Assert.AreEqual("hi", logs.data.logs[0].lines[0]);
            Assert.AreEqual("http://127.0.0.1:47614/api/editor/projects/p1abcdef/hosting/logs?limit=50", sent[1].url);

            await Client(sent, 200, "{\"live\":\"1\"}").RollbackAsync("p1abcdef", "editor", "1", "2");
            Assert.AreEqual("http://127.0.0.1:47614/api/editor/projects/p1abcdef/hosting/rollback", sent[2].url);
            Assert.AreEqual("{\"version\":\"1\",\"replaces\":\"2\"}", sent[2].body);
        }

        [Test]
        public async Task WithoutASessionNothingIsSent()
        {
            var sent = new List<Recorded>();
            var result = await Client(sent, 200, "{}", session: null).VersionsAsync("p1abcdef", "editor");
            Assert.IsFalse(result.ok);
            Assert.AreEqual("editor_session_required", result.code);
            Assert.IsEmpty(sent);
        }

        [Test]
        public async Task SigningInStartsWithTheDeviceNameAndPollsWithItsToken()
        {
            var sent = new List<Recorded>();
            var started = await Client(sent, 200,
                "{\"url\":\"http://127.0.0.1:47614/editor/sign-in/abc\",\"userCode\":\"ABCD-EFGH\",\"pollToken\":\"tok\",\"interval\":3,\"expiresIn\":600}", session: null)
                .StartSignInAsync("Studio PC");
            Assert.AreEqual("ABCD-EFGH", started.data.userCode);
            Assert.AreEqual("{\"deviceName\":\"Studio PC\"}", sent[0].body);
            Assert.IsFalse(sent[0].headers.ContainsKey("Authorization"));

            var polled = await Client(sent, 200, "{\"status\":\"signed_in\",\"sessionToken\":\"pes_x\",\"userName\":\"Dev\"}", session: null).PollSignInAsync("tok");
            Assert.AreEqual("signed_in", polled.data.status);
            Assert.AreEqual("http://127.0.0.1:47614/api/editor/sign-in/poll", sent[1].url);
            Assert.AreEqual("{\"pollToken\":\"tok\"}", sent[1].body);
        }

        [Test]
        public void APlayerBuildStopsWhenAFunctionsFolderWouldBeBuiltIntoIt()
        {
            var editorOnly = new FunctionsFolders.Folder { name = "Game.Functions", asmdefPath = "Assets/PurrFunctions/Game.Functions.asmdef", editorOnly = true };
            var shipped = new FunctionsFolders.Folder { name = "Shared.Functions", asmdefPath = "Assets/Shared/Shared.Functions.asmdef", editorOnly = false };
            Assert.IsNull(FunctionsBuildGuard.Refusal(new[] { editorOnly }));
            var refusal = FunctionsBuildGuard.Refusal(new[] { editorOnly, shipped });
            StringAssert.Contains("Assets/Shared/Shared.Functions.asmdef", refusal);
            StringAssert.DoesNotContain("Assets/PurrFunctions", refusal);
        }

        [Test]
        public void APlayerAssemblyThatUsesTheFunctionsApiIsFound()
        {
            Assert.IsTrue(FunctionsBuildGuard.UsesFunctionsApi(Encoding.ASCII.GetBytes("....PurrFunctionAttribute....")));
            Assert.IsTrue(FunctionsBuildGuard.UsesFunctionsApi(Encoding.ASCII.GetBytes("..\0PurrNet.Functions\0..")));
            Assert.IsFalse(FunctionsBuildGuard.UsesFunctionsApi(Encoding.ASCII.GetBytes("..\0PurrNet.Functions.Client\0..")));
            Assert.IsFalse(FunctionsBuildGuard.UsesFunctionsApi(Encoding.ASCII.GetBytes("PurrServices.Runtime")));
            // This test assembly runs in the editor only and does not reference the API: never found in it.
            Assert.IsFalse(FunctionsBuildGuard.UsesFunctionsApi(File.ReadAllBytes(typeof(FunctionsHostingTests).Assembly.Location)));
        }

        // The check after a deploy (PurrNet Backend README, "Deploying hosted functions"): the versions answer marks a
        // version the backend found broken in the minutes after its deploy, with what it did and a message.
        const string RolledBackMessage = "Version 5 failed the backend's signed test call twice in a row within 10 minutes of its deploy " +
                                         "(it no longer loads, or its answer could not be read), so PurrNet made version 4 live again by itself; " +
                                         "players' calls go there now. Fix the code and deploy again.";

        static string VersionJson(string version, string broken) =>
            "{\"version\":\"" + version + "\",\"sourceSha256\":\"" + new string('a', 64) + "\",\"baseline\":3,\"deployedAt\":\"2026-12-04T10:00:00.000Z\"," +
            "\"functions\":[{\"name\":\"Claim\",\"callers\":\"players\"}]" + (broken == null ? "" : ",\"brokenAfterDeploy\":" + broken) + "}";

        static async Task<EditorHostingClient.Versions> ReadVersions(string live, params string[] versions)
        {
            var answer = "{\"hosting\":{\"deployFrom\":\"editor\"},\"live\":" + (live == null ? "null" : "\"" + live + "\"") +
                         ",\"versions\":[" + string.Join(",", versions) + "]}";
            var result = await Client(new List<Recorded>(), 200, answer).VersionsAsync("p1abcdef", "production");
            Assert.IsTrue(result.ok, result.error);
            return result.data;
        }

        [Test]
        public async Task AVersionsAnswerFromABackendWithoutTheCheckAfterADeployShowsNothingBroken()
        {
            var versions = await ReadVersions("2", VersionJson("2", null), VersionJson("1", "null"));
            Assert.IsNull(versions.versions[0].brokenAfterDeploy, "field absent (an older backend)");
            Assert.IsNull(versions.versions[1].brokenAfterDeploy, "field null");
            Assert.IsNull(PurrBackendWindow.BrokenNotice(versions));
            var text = PurrBackendWindow.VersionText(versions.versions[0], versions.live);
            StringAssert.StartsWith("v2  (live)", text);
            StringAssert.Contains("Claim", text);
            StringAssert.DoesNotContain("broken", text.ToLowerInvariant());
        }

        [Test]
        public async Task AVersionPurrNetRolledBackIsMarkedWithItsMessageAndTheWindowSaysWhatIsLiveNow()
        {
            var broken = "{\"at\":\"2026-12-04T10:03:05.000Z\",\"reason\":\"rolled_back\",\"rolledBackTo\":\"4\",\"message\":\"" + RolledBackMessage + "\"}";
            var versions = await ReadVersions("4", VersionJson("5", broken), VersionJson("4", "null"));
            var mark = versions.versions[0].brokenAfterDeploy;
            Assert.IsNotNull(mark);
            Assert.AreEqual("rolled_back", mark.reason);
            Assert.AreEqual("4", mark.rolledBackTo);
            Assert.AreEqual(RolledBackMessage, mark.message);
            Assert.IsTrue(mark.rolledBack);

            var row = PurrBackendWindow.VersionText(versions.versions[0], versions.live);
            StringAssert.Contains("Broken after its deploy", row);
            StringAssert.Contains(RolledBackMessage, row);
            StringAssert.DoesNotContain("(live)", row);
            StringAssert.DoesNotContain("Broken", PurrBackendWindow.VersionText(versions.versions[1], versions.live));

            var notice = PurrBackendWindow.BrokenNotice(versions);
            StringAssert.Contains("PurrNet rolled back version 5 by itself", notice);
            StringAssert.Contains("Version 4 is live now", notice);
            StringAssert.Contains("Fix the code and deploy again", notice);
        }

        [Test]
        public async Task ABrokenVersionNothingCouldReplaceIsSaidToBeStillLive()
        {
            var broken = "{\"at\":\"2026-12-04T10:03:05.000Z\",\"reason\":\"no_previous_version\",\"rolledBackTo\":null,\"message\":\"Version 1 failed.\"}";
            var versions = await ReadVersions("1", VersionJson("1", broken));
            Assert.IsFalse(versions.versions[0].brokenAfterDeploy.rolledBack);
            var notice = PurrBackendWindow.BrokenNotice(versions);
            StringAssert.Contains("Version 1 was found broken after its deploy", notice);
            StringAssert.Contains("PurrNet could not roll it back", notice);
            StringAssert.Contains("still live", notice);
            StringAssert.Contains("Fix the code and deploy again", notice);
            StringAssert.Contains("Version 1 failed.", PurrBackendWindow.VersionText(versions.versions[0], versions.live));
        }

        [Test]
        public async Task OnlyANewestVersionFoundBrokenRaisesTheNoticeButEveryBrokenOneStaysMarked()
        {
            var broken = "{\"at\":\"2026-12-04T10:03:05.000Z\",\"reason\":\"rolled_back\",\"rolledBackTo\":\"1\",\"message\":\"Version 2 failed.\"}";
            // A fix deployed after the rollback: the broken one stays in the list, marked, and the window stops warning.
            var versions = await ReadVersions("3", VersionJson("3", "null"), VersionJson("2", broken), VersionJson("1", "null"));
            Assert.IsNull(PurrBackendWindow.BrokenNotice(versions));
            StringAssert.Contains("Version 2 failed.", PurrBackendWindow.VersionText(versions.versions[1], versions.live));
        }

        [Test]
        public async Task AMarkOfAnUnexpectedShapeIsReadWithoutFailing()
        {
            var versions = await ReadVersions("2",
                VersionJson("3", "\"yes\""),
                VersionJson("2", "{\"reason\":7,\"rolledBackTo\":2}"),
                VersionJson("1", "[]"));
            Assert.IsNull(versions.versions[0].brokenAfterDeploy, "not an object: not a mark");
            Assert.IsNull(versions.versions[2].brokenAfterDeploy, "not an object: not a mark");
            var mark = versions.versions[1].brokenAfterDeploy;
            Assert.IsNotNull(mark, "an object is a mark, whatever it holds");
            Assert.IsNull(mark.reason);
            Assert.AreEqual("2", mark.rolledBackTo);
            Assert.IsNull(mark.message);
            StringAssert.Contains("Fix the code and deploy again", PurrBackendWindow.VersionText(versions.versions[1], versions.live));
        }

        // The rollback floor (PurrNet Backend README, "Deploying hosted functions"): the studio's "never roll back past this",
        // set by the project's owner on the dashboard or with the admin key. The versions answer carries it as
        // `rollbackFloor`; a rollback below it is refused with 409 `below_rollback_floor`, naming it. The editor only reads it.

        static async Task<EditorHostingClient.Versions> ReadVersionsWithFloor(string live, string floorJson, params string[] versions)
        {
            var answer = "{\"hosting\":{\"deployFrom\":\"editor\"},\"live\":\"" + live + "\"" + (floorJson == null ? "" : ",\"rollbackFloor\":" + floorJson) +
                         ",\"versions\":[" + string.Join(",", versions) + "]}";
            var result = await Client(new List<Recorded>(), 200, answer).VersionsAsync("p1abcdef", "production");
            Assert.IsTrue(result.ok, result.error);
            return result.data;
        }

        [Test]
        public async Task TheRollbackFloorIsReadAndItsVersionMarkedAndTheOlderOnesBelowIt()
        {
            var versions = await ReadVersionsWithFloor("5", "\"4\"", VersionJson("5", null), VersionJson("4", null), VersionJson("3", null));
            Assert.AreEqual("4", versions.rollbackFloor);

            var floor = PurrBackendWindow.VersionText(versions.versions[1], versions.live, versions.rollbackFloor);
            StringAssert.Contains("Rollback floor: PurrNet never rolls back past this", floor);
            var below = PurrBackendWindow.VersionText(versions.versions[2], versions.live, versions.rollbackFloor);
            StringAssert.Contains("Below the rollback floor", below);
            StringAssert.DoesNotContain("Rollback floor:", below);
            var newer = PurrBackendWindow.VersionText(versions.versions[0], versions.live, versions.rollbackFloor);
            StringAssert.DoesNotContain("floor", newer.ToLowerInvariant());

            Assert.IsTrue(PurrBackendWindow.BelowFloor("3", versions.rollbackFloor));
            Assert.IsFalse(PurrBackendWindow.BelowFloor("4", versions.rollbackFloor));
            Assert.IsFalse(PurrBackendWindow.BelowFloor("10", versions.rollbackFloor), "numbers, not text");
            Assert.IsFalse(PurrBackendWindow.BelowFloor("3", null));

            var notice = PurrBackendWindow.FloorNotice(versions);
            StringAssert.Contains("version 4", notice);
            StringAssert.Contains("PurrNet never rolls back past this", notice);
            StringAssert.Contains("project's owner", notice);
            StringAssert.Contains("dashboard", notice);
        }

        [Test]
        public async Task AFloorNoLongerKeptStillBoundsTheListAndNoFloorShowsNothing()
        {
            var gone = await ReadVersionsWithFloor("6", "\"2\"", VersionJson("6", null), VersionJson("1", null));
            StringAssert.Contains("version 2", PurrBackendWindow.FloorNotice(gone));
            StringAssert.Contains("Below the rollback floor", PurrBackendWindow.VersionText(gone.versions[1], gone.live, gone.rollbackFloor));

            foreach (var floorJson in new[] { null, "null" })
            {
                var none = await ReadVersionsWithFloor("2", floorJson, VersionJson("2", null), VersionJson("1", null));
                Assert.IsNull(none.rollbackFloor, floorJson ?? "absent (an older backend)");
                Assert.IsNull(PurrBackendWindow.FloorNotice(none));
                StringAssert.DoesNotContain("floor", PurrBackendWindow.VersionText(none.versions[1], none.live, none.rollbackFloor).ToLowerInvariant());
            }
        }

        [Test]
        public async Task ARollbackBelowTheFloorIsRefusedWithAClearLine()
        {
            var sent = new List<Recorded>();
            var refused = await Client(sent, 409,
                    "{\"error\":\"Version 2 is older than the rollback floor (version 4) set for this scope; nothing was changed\"," +
                    "\"code\":\"below_rollback_floor\",\"rollbackFloor\":\"4\"}")
                .RollbackAsync("p1abcdef", "production", "2", "5");
            Assert.IsFalse(refused.ok);
            Assert.AreEqual("below_rollback_floor", refused.code);
            Assert.AreEqual("4", refused.rollbackFloor);

            var line = PurrBackendWindow.RollbackRefusal(refused, "2");
            StringAssert.Contains("Version 2 is older than the rollback floor, version 4", line);
            StringAssert.Contains("PurrNet never rolls back past it", line);
            StringAssert.Contains("Only the project's owner can change it, on the PurrNet dashboard", line);
            StringAssert.Contains("Roll back to version 4 or newer, or deploy a fix", line);
            StringAssert.Contains("[below_rollback_floor]", line);

            // Any other refusal reads as before: its message and its code.
            var other = await Client(sent, 409, "{\"error\":\"Nope.\",\"code\":\"below_baseline\"}").RollbackAsync("p1abcdef", "production", "2", "5");
            Assert.IsNull(other.rollbackFloor);
            Assert.AreEqual("Nope. [below_baseline]", PurrBackendWindow.RollbackRefusal(other, "2"));
        }

        [Test]
        public void TheEditorHasNoWayToSetTheFloor()
        {
            // Read-only by design: the editor's hosting grant never changes configuration, the floor included.
            var methods = typeof(EditorHostingClient).GetMethods().Select(m => m.Name).Where(n => n.IndexOf("Floor", StringComparison.OrdinalIgnoreCase) >= 0);
            CollectionAssert.IsEmpty(methods);
        }

        // What the window shows under "Versions" when it has no rows to list: never nothing.
        static string Placeholder(bool loaded, int count, bool busy, string error, bool standalone)
        {
            var method = typeof(PurrBackendWindow).GetMethod("VersionsPlaceholder");
            Assert.IsNotNull(method, "PurrBackendWindow.VersionsPlaceholder");
            return (string)method.Invoke(null, new object[] { loaded, count, busy, error, standalone, "my-game" });
        }

        [Test]
        public void AnEmptyVersionsListSaysNothingIsDeployedAndHowToDeploy()
        {
            var text = Placeholder(true, 0, false, null, false);
            StringAssert.Contains("Nothing deployed to \"my-game\" yet", text);
            StringAssert.Contains("Deploy", text);
        }

        [Test]
        public void VersionsThatCouldNotBeReadSayWhyInsteadOfShowingNothing()
        {
            StringAssert.Contains("Loading", Placeholder(false, 0, true, null, false));
            var failed = Placeholder(false, 0, false, "This dashboard grant is expired [invalid_dashboard_grant]", false);
            StringAssert.Contains("could not be read", failed);
            StringAssert.Contains("Refresh", failed);
            StringAssert.Contains("Refresh", Placeholder(false, 0, false, null, false));
        }

        [Test]
        public void AStandaloneKeyTheBackendRefusesPointsToSigningInWithTheBrowser()
        {
            var text = Placeholder(false, 0, false, "This dashboard grant is expired [invalid_dashboard_grant]", true);
            StringAssert.Contains("Forget key", text);
            StringAssert.Contains("Sign in with your browser", text);
        }

        [Test]
        public void ListedVersionsNeedNoPlaceholder()
        {
            Assert.IsNull(Placeholder(true, 2, false, null, false));
        }

        static T Window<T>(string name, params object[] arguments)
        {
            var method = typeof(PurrBackendWindow).GetMethod(name);
            Assert.IsNotNull(method, "PurrBackendWindow." + name);
            return (T)method.Invoke(null, arguments);
        }

        [Test]
        public async Task TheNewestVersionIsListedFirstWhateverOrderTheAnswerHas()
        {
            foreach (var order in new[] { new[] { "10", "9", "2" }, new[] { "2", "9", "10" } })
            {
                var versions = await ReadVersions("9", order.Select(v => VersionJson(v, null)).ToArray());
                var listed = Window<EditorHostingClient.HostedVersion[]>("NewestFirst", new object[] { versions.versions });
                CollectionAssert.AreEqual(new[] { "10", "9", "2" }, listed.Select(v => v.version));
            }
        }

        [Test]
        public async Task TheLineAboveTheVersionsNamesTheLiveOne()
        {
            var versions = await ReadVersions("2", VersionJson("3", null), VersionJson("2", null));
            var line = Window<string>("LiveSummary", versions, "my-game");
            StringAssert.Contains("Version 2 is live in \"my-game\"", line);
            StringAssert.DoesNotContain("3 is live", line);
            versions.live = null;
            StringAssert.Contains("No version is live in \"my-game\"", Window<string>("LiveSummary", versions, "my-game"));
        }

        [Test]
        public void EmptyLogsSayWhyAndHowToGetSome()
        {
            StringAssert.Contains("Refresh", Window<string>("LogsPlaceholder", false, 0, false, "my-game"));
            StringAssert.Contains("Loading", Window<string>("LogsPlaceholder", false, 0, true, "my-game"));
            var empty = Window<string>("LogsPlaceholder", true, 0, false, "my-game");
            StringAssert.Contains("No calls in \"my-game\" in the last 7 days", empty);
            StringAssert.Contains("PurrServices.functions", empty);
            Assert.IsNull(Window<string>("LogsPlaceholder", true, 1, false, "my-game"));
        }
    }
}
