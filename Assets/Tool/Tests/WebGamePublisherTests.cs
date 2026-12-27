using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using PurrNet.Services.Editor;
using UnityEditor;

namespace PurrNet.Services.Tests
{
    /// <summary>What Publish Web Game sends to the website, and what it makes of the answers.</summary>
    public class WebGamePublisherTests
    {
        const int Chunk = 8;

        readonly List<WebGamePublisher.Request> _sent = new List<WebGamePublisher.Request>();
        readonly List<int> _waits = new List<int>();
        readonly Dictionary<string, byte[]> _uploaded = new Dictionary<string, byte[]>();
        Func<WebGamePublisher.Request, WebGamePublisher.Response> _before;
        Func<WebGamePublisher.Request, Task<WebGamePublisher.Response>> _send;
        Func<int, Task> _wait;
        string _folder, _notes, _session;
        int _games;
        // The games the website still has in no project.
        readonly HashSet<string> _temporary = new HashSet<string>();

        static WebGamePublisher.Response Json(int status, object body) =>
            new WebGamePublisher.Response { status = status, text = JToken.FromObject(body).ToString() };

        [SetUp]
        public void SetUp()
        {
            _sent.Clear();
            _waits.Clear();
            _uploaded.Clear();
            _temporary.Clear();
            _before = null;
            _games = 0;
            _send = WebGamePublisher.send;
            _wait = WebGamePublisher.wait;
            _notes = File.Exists(WebGamePublisher.NotePath) ? File.ReadAllText(WebGamePublisher.NotePath) : null;
            File.Delete(WebGamePublisher.NotePath);
            _session = EditorPrefs.HasKey(PurrBackendEditor.sessionPref) ? EditorPrefs.GetString(PurrBackendEditor.sessionPref) : null;
            EditorPrefs.SetString(PurrBackendEditor.sessionPref, "pes_test");
            WebGamePublisher.send = request =>
            {
                _sent.Add(request);
                return Task.FromResult(_before?.Invoke(request) ?? Website(request));
            };
            WebGamePublisher.wait = seconds =>
            {
                _waits.Add(seconds);
                return Task.CompletedTask;
            };
            _folder = Path.Combine(Path.GetTempPath(), "purr-web-game-" + Guid.NewGuid().ToString("N"));
            Write("index.html", "page");
            Write("Build/game.data", "twenty bytes of data");
        }

        [TearDown]
        public void TearDown()
        {
            WebGamePublisher.send = _send;
            WebGamePublisher.wait = _wait;
            if (_notes == null) File.Delete(WebGamePublisher.NotePath); else File.WriteAllText(WebGamePublisher.NotePath, _notes);
            if (_session == null) EditorPrefs.DeleteKey(PurrBackendEditor.sessionPref); else EditorPrefs.SetString(PurrBackendEditor.sessionPref, _session);
            Directory.Delete(_folder, true);
        }

        [TestCase("DiskSizeLTO", "DiskSize")]
        [TestCase("RuntimeSpeedLTO", "RuntimeSpeed")]
        [TestCase("BuildTimes", "BuildTimes")]
        public void ABuildToShareLeavesOutTheSlowLinkOptimizationAndPutsTheSettingBack(string chosen, string built)
        {
            const string platform = "WebGL", name = "CodeOptimization";
            var before = EditorUserBuildSettings.GetPlatformSettings(platform, name);
            try
            {
                EditorUserBuildSettings.SetPlatformSettings(platform, name, chosen);
                string during = null;
                Assert.Throws<InvalidOperationException>(() => WebGamePublisher.WithoutLinkTimeOptimization<string>(() =>
                {
                    during = EditorUserBuildSettings.GetPlatformSettings(platform, name);
                    throw new InvalidOperationException("the build broke");
                }));
                Assert.AreEqual(built, during);
                Assert.AreEqual(chosen, EditorUserBuildSettings.GetPlatformSettings(platform, name));
            }
            finally
            {
                EditorUserBuildSettings.SetPlatformSettings(platform, name, before);
            }
        }

        void Write(string path, string text)
        {
            var full = Path.Combine(_folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full));
            File.WriteAllText(full, text);
        }

        static JObject Body(WebGamePublisher.Request request) => JObject.Parse(Encoding.UTF8.GetString(request.body));

        IEnumerable<WebGamePublisher.Request> Begins => _sent.Where(r => r.url.EndsWith("/api/web-games"));

        // The website's side of a publish, with 8-byte chunks.
        WebGamePublisher.Response Website(WebGamePublisher.Request request)
        {
            if (request.url.EndsWith("/api/web-games"))
            {
                var body = Body(request);
                if ((string)body["action"] == "show")
                    return Json(200, new { games = body["games"].Where(g => _temporary.Contains((string)g["gameId"])).Select(g => new { gameId = (string)g["gameId"], title = "Title of " + g["gameId"], url = $"https://{g["gameId"]}.games.test/" }) });
                if ((string)body["action"] == "claim")
                    return _temporary.Remove((string)body["gameId"]) ? Json(200, new { url = $"https://{body["gameId"]}.games.test/" }) : Json(404, new { error = "no such game", code = "game_not_found" });
                var updating =body["gameId"].Type != JTokenType.Null;
                var temporary = body["projectId"].Type == JTokenType.Null;
                var files = body["files"].Select((f, i) => new { idx = i, path = (string)f["path"], size = (long)f["size"], chunks = (int)Math.Max(1, ((long)f["size"] + Chunk - 1) / Chunk) });
                return Json(200, new { gameId = updating ? (string)body["gameId"] : "game" + ++_games, buildId = "b1", uploadToken = "wgu_1", manageToken = temporary && !updating ? "wgm_1" : null, chunkBytes = Chunk, files });
            }
            if (request.url.EndsWith("/finish"))
                return Json(200, new { url = "https://abc.games.test/", temporary = Body(Begins.Last())["projectId"].Type == JTokenType.Null, daysWithoutPlay = 7 });
            _uploaded[request.url.Substring(request.url.IndexOf("/uploads/", StringComparison.Ordinal))] = request.body;
            return Json(200, new { ok = true });
        }

        [Test]
        public async Task ATemporaryGameIsUploadedWholeAndGivesItsLink()
        {
            var done = await WebGamePublisher.PublishAsync(_folder, " My game ");

            Assert.IsTrue(done.ok, done.error);
            Assert.AreEqual("https://abc.games.test/", done.url);
            Assert.IsTrue(done.temporary);
            Assert.AreEqual(7, done.daysWithoutPlay);
            StringAssert.EndsWith("/keep-game#game=game1&token=wgm_1", done.keepUrl);
            Assert.IsNull(done.listUrl, "only a project's game can be listed");
            var begin = Begins.Single();
            Assert.AreEqual("My game", (string)Body(begin)["title"]);
            Assert.IsNull(begin.token, "the editor's sign-in is not sent for a game of no project");
            Assert.IsTrue(_sent.Where(r => r != begin).All(r => r.token == "wgu_1"));
            var data = string.Concat(Enumerable.Range(0, 3).Select(i => Encoding.UTF8.GetString(_uploaded[$"/uploads/b1/0/{i}"])));
            Assert.AreEqual("twenty bytes of data", data);
            Assert.AreEqual("page", Encoding.UTF8.GetString(_uploaded["/uploads/b1/1/0"]));
        }

        [Test]
        public async Task AProjectsGameIsPublishedWithTheEditorsSignIn()
        {
            var done = await WebGamePublisher.PublishAsync(_folder, "Game", "p1");

            Assert.IsTrue(done.ok, done.error);
            Assert.IsNull(done.keepUrl);
            StringAssert.EndsWith("/dashboard/p1/web-games?list=game1", done.listUrl);
            Assert.AreEqual("pes_test", Begins.Single().token);
            Assert.AreEqual("p1", (string)Body(Begins.Single())["projectId"]);
        }

        [Test]
        public async Task AProjectWithoutASignInSendsNothing()
        {
            EditorPrefs.DeleteKey(PurrBackendEditor.sessionPref);
            var done = await WebGamePublisher.PublishAsync(_folder, "Game", "p1");
            Assert.AreEqual("sign_in_required", done.code);
            Assert.IsEmpty(_sent);
        }

        [Test]
        public async Task PublishingAgainUpdatesTheSameLinkUnlessANewOneIsAskedFor()
        {
            await WebGamePublisher.PublishAsync(_folder, "Game");
            var again = await WebGamePublisher.PublishAsync(_folder, "Game");
            Assert.AreEqual("game1", (string)Body(Begins.Last())["gameId"]);
            Assert.AreEqual("wgm_1", (string)Body(Begins.Last())["manageToken"]);
            StringAssert.Contains("token=wgm_1", again.keepUrl);

            await WebGamePublisher.PublishAsync(_folder, "Game", "p1");
            Assert.AreEqual(JTokenType.Null, Body(Begins.Last())["gameId"].Type, "a project's game is not the temporary one");

            await WebGamePublisher.PublishAsync(_folder, "Game", newLink: true);
            Assert.AreEqual(JTokenType.Null, Body(Begins.Last())["gameId"].Type);
        }

        [Test]
        public async Task TemporaryGamesPublishedHereAreFoundAndKeptAtTheSameLink()
        {
            Assert.IsEmpty(await WebGamePublisher.FindTemporaryAsync());
            Assert.IsEmpty(_sent, "nothing to ask about");
            var other = Path.Combine(_folder, "other");
            Write("other/index.html", "page");
            await WebGamePublisher.PublishAsync(_folder, "Game");
            await WebGamePublisher.PublishAsync(other, "Prototype");
            await WebGamePublisher.PublishAsync(_folder, "Game", "p2");
            _temporary.Add("game1");
            _sent.Clear();

            var found = (await WebGamePublisher.FindTemporaryAsync()).Single();
            Assert.AreEqual(("game1", "Title of game1", "https://game1.games.test/"), (found.gameId, found.title, found.url));
            var asked = _sent.Single();
            CollectionAssert.AreEquivalent(new[] { "game1", "game2" }, Body(asked)["games"].Select(g => (string)g["gameId"]), "one question, and none about a project's game");
            Assert.IsNull(asked.token);

            var kept = await WebGamePublisher.KeepAsync("game1", "p1");
            Assert.IsTrue(kept.ok, kept.error);
            Assert.AreEqual("https://game1.games.test/", kept.url);
            StringAssert.EndsWith("/dashboard/p1/web-games?list=game1", kept.listUrl);
            Assert.AreEqual("pes_test", _sent.Last().token);
            Assert.AreEqual(("p1", "wgm_1"), ((string)Body(_sent.Last())["projectId"], (string)Body(_sent.Last())["manageToken"]));

            // It is that project's game now: publishing the same folder there updates it.
            await WebGamePublisher.PublishAsync(_folder, "Game", "p1");
            Assert.AreEqual("game1", (string)Body(Begins.Last())["gameId"]);
            await WebGamePublisher.PublishAsync(_folder, "Game");
            Assert.AreEqual(JTokenType.Null, Body(Begins.Last())["gameId"].Type, "and no temporary one");
        }

        [Test]
        public async Task KeepingAGameLeavesTheLinkTheProjectAlreadyHas()
        {
            await WebGamePublisher.PublishAsync(_folder, "Game");
            await WebGamePublisher.PublishAsync(_folder, "Game", "p1");
            _temporary.Add("game1");
            Assert.IsTrue((await WebGamePublisher.KeepAsync("game1", "p1")).ok);
            await WebGamePublisher.PublishAsync(_folder, "Game", "p1");
            Assert.AreEqual("game2", (string)Body(Begins.Last())["gameId"]);
        }

        [Test]
        public async Task AGameThatCannotBeKeptSaysWhyAndIsNotForgotten()
        {
            await WebGamePublisher.PublishAsync(_folder, "Game");
            Assert.AreEqual("game_not_found", (await WebGamePublisher.KeepAsync("game9", "p1")).code, "not published here");
            _before = _ => Json(403, new { error = "the project is full", code = "too_many_games" });
            Assert.IsEmpty(await WebGamePublisher.FindTemporaryAsync(), "a website that cannot say offers nothing");
            var refused = await WebGamePublisher.KeepAsync("game1", "p1");
            Assert.AreEqual(("too_many_games", "the project is full"), (refused.code, refused.error));
            EditorPrefs.DeleteKey(PurrBackendEditor.sessionPref);
            _sent.Clear();
            Assert.AreEqual("sign_in_required", (await WebGamePublisher.KeepAsync("game1", "p1")).code);
            Assert.IsEmpty(_sent);
            _before = null;
            _temporary.Add("game1");
            Assert.AreEqual(1, (await WebGamePublisher.FindTemporaryAsync()).Length);
        }

        [Test]
        public async Task EveryBuildFolderKeepsALinkOfItsOwn()
        {
            await WebGamePublisher.PublishAsync(_folder, "Game");
            var other = Path.Combine(_folder, "other");
            Write("other/index.html", "page");
            await WebGamePublisher.PublishAsync(other, "Prototype");
            Assert.AreEqual(JTokenType.Null, Body(Begins.Last())["gameId"].Type, "another build does not replace the first one's game");

            await WebGamePublisher.PublishAsync(_folder + Path.DirectorySeparatorChar, "Game");
            Assert.AreEqual("game1", (string)Body(Begins.Last())["gameId"]);
            await WebGamePublisher.PublishAsync(other, "Prototype");
            Assert.AreEqual("game2", (string)Body(Begins.Last())["gameId"]);
        }

        [Test]
        public async Task AnAnswerCutOffHalfWayIsAskedForAgain()
        {
            var cut = 0;
            _before = r => r.url.EndsWith("/api/web-games") && cut++ == 0 ? new WebGamePublisher.Response { status = 200, text = "{\"gameId\":\"ga" } : null;
            var done = await WebGamePublisher.PublishAsync(_folder, "Game");
            Assert.IsTrue(done.ok, done.error);
            var ids = Begins.Select(r => (string)Body(r)["requestId"]).ToArray();
            Assert.AreEqual(2, ids.Length);
            Assert.AreEqual(ids[0], ids[1]);
        }

        [Test]
        public async Task AGameThatIsGoneIsPublishedUnderANewLink()
        {
            await WebGamePublisher.PublishAsync(_folder, "Game");
            _before = r => r.url.EndsWith("/api/web-games") && Body(r)["gameId"].Type != JTokenType.Null ? Json(404, new { error = "gone", code = "game_not_found" }) : null;
            var done = await WebGamePublisher.PublishAsync(_folder, "Game");
            Assert.IsTrue(done.ok, done.error);
            StringAssert.Contains("game=game2", done.keepUrl);
        }

        [Test]
        public async Task ARefusalIsTheWebsitesOwnWordsAndIsNotRepeated()
        {
            _before = _ => Json(400, new { error = "game.data is 300 MB: at most 200 MB a file", code = "file_too_large" });
            var done = await WebGamePublisher.PublishAsync(_folder, "Game");
            Assert.IsFalse(done.ok);
            Assert.AreEqual("file_too_large", done.code);
            Assert.AreEqual("game.data is 300 MB: at most 200 MB a file", done.error);
            Assert.AreEqual(1, _sent.Count);
        }

        [Test]
        public async Task ALostConnectionIsTriedAgainAndThenSaysSo()
        {
            var lost = 0;
            _before = r => r.method == "PUT" && lost++ < 2 ? new WebGamePublisher.Response() : null;
            Assert.IsTrue((await WebGamePublisher.PublishAsync(_folder, "Game")).ok);
            Assert.AreEqual(2, _waits.Count);

            _before = _ => new WebGamePublisher.Response();
            Assert.AreEqual("unreachable", (await WebGamePublisher.PublishAsync(_folder, "Game")).code);
        }

        [Test]
        public async Task AFolderWithoutABuildIsRefusedBeforeAnythingIsSent()
        {
            File.Delete(Path.Combine(_folder, "index.html"));
            Assert.AreEqual("no_build", (await WebGamePublisher.PublishAsync(_folder, "Game")).code);
            Assert.IsEmpty(_sent);
        }

        [Test]
        public void WhatIsNotPartOfTheGameStaysHere()
        {
            Write("Game_BurstDebugInformation_DoNotShip/a.txt", "x");
            Write("Game_BackUpThisFolder_ButDontShipItWithYourGame/a.txt", "x");
            Write(".git/config", "x");
            Write("Thumbs.db", "x");
            CollectionAssert.AreEqual(new[] { "Build/game.data", "index.html" }, WebGamePublisher.Files(_folder).Select(f => f.path));
        }

        [Test]
        public async Task EveryPublishHasItsOwnIdSoALostAnswerMakesNoSecondGame()
        {
            var lost = 0;
            _before = r => r.url.EndsWith("/api/web-games") && lost++ == 0 ? new WebGamePublisher.Response() : null;
            Assert.IsTrue((await WebGamePublisher.PublishAsync(_folder, "Game", newLink: true)).ok);
            Assert.IsTrue((await WebGamePublisher.PublishAsync(_folder, "Game", newLink: true)).ok);
            var ids = Begins.Select(r => (string)Body(r)["requestId"]).ToArray();
            StringAssert.IsMatch("^[0-9a-f]{64}$", ids[0]);
            Assert.AreEqual(ids[0], ids[1], "the same request, sent again");
            Assert.AreNotEqual(ids[1], ids[2]);
        }

        [Test]
        public async Task OnlyFilesOfTheBuildAreEverSent()
        {
            _before = r => r.url.EndsWith("/api/web-games")
                ? Json(200, new { gameId = "g", buildId = "b1", uploadToken = "wgu_1", manageToken = "wgm_1", chunkBytes = Chunk, files = new[] { new { idx = 0, path = "../secret.txt", size = 4, chunks = 1 } } })
                : null;
            Assert.AreEqual("wrong_plan", (await WebGamePublisher.PublishAsync(_folder, "Game")).code);
            Assert.AreEqual(1, _sent.Count);
        }

        [Test]
        public void ABuildReplacesOnlyWhatPurrNetBuiltThere()
        {
            // Someone's own web build, or a website with a Build folder: it looks the same as ours, and may hold more.
            StringAssert.Contains("was not built by PurrNet", WebGamePublisher.FolderProblem(_folder));
            StringAssert.Contains("contains this Unity project", WebGamePublisher.FolderProblem("."));
            Assert.Throws<InvalidOperationException>(() => WebGamePublisher.EmptyFolder(_folder));
            Assert.IsTrue(File.Exists(Path.Combine(_folder, "Build/game.data")));

            Write(WebGamePublisher.BuildMark, "");
            Assert.IsNull(WebGamePublisher.FolderProblem(_folder));
            WebGamePublisher.EmptyFolder(_folder);
            CollectionAssert.AreEqual(new[] { WebGamePublisher.BuildMark }, Directory.EnumerateFileSystemEntries(_folder).Select(Path.GetFileName), "a build that fails can be repeated");
            Assert.IsEmpty(WebGamePublisher.Files(_folder), "the mark is not part of the game");

            // Set up again as a build, for the deletion of nested folders.
            Write("Build/deep/er/game.data", "x");
            WebGamePublisher.EmptyFolder(_folder);
            Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "Build")));

            var missing = Path.Combine(_folder, "new");
            Assert.IsNull(WebGamePublisher.FolderProblem(missing));
            WebGamePublisher.EmptyFolder(missing);
            Assert.IsTrue(File.Exists(Path.Combine(missing, WebGamePublisher.BuildMark)));
        }
    }
}
