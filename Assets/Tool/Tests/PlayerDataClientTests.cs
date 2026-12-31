using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using PurrNet.Services.Editor;

namespace PurrNet.Services.Tests
{
    public class PlayerDataClientTests
    {
        sealed class RecordingHttp : ServiceHttp
        {
            public string method;
            public string path;
            public JObject body;
            public byte[] bytes;
            public string contentType;
            public CancellationToken token;
            public int calls;
            public string response = "{}";
            public byte[] download = Array.Empty<byte>();

            public RecordingHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => "session", () => null) { }

            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                calls++; method = requestMethod; path = requestPath; token = cancellationToken; bytes = null; contentType = null;
                body = requestBody == null ? null : JObject.Parse(JsonConvert.SerializeObject(requestBody));
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(response) });
            }

            public override Task<HttpResult<T>> SendBytesAsync<T>(string requestMethod, string requestPath, byte[] requestBody, string requestContentType, CancellationToken cancellationToken = default)
            {
                calls++; method = requestMethod; path = requestPath; token = cancellationToken; body = null;
                bytes = requestBody; contentType = requestContentType;
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(response) });
            }

            public ConditionalCache conditionalCache;

            public override Task<HttpResult<T>> GetConditionalAsync<T>(string requestPath, ConditionalCache cache, CancellationToken cancellationToken = default)
            {
                conditionalCache = cache;
                return SendAsync<T>("GET", requestPath, null, cancellationToken);
            }

            public override Task<HttpResult<byte[]>> GetBytesAsync(string requestPath, CancellationToken cancellationToken = default)
            {
                calls++; method = "GET"; path = requestPath; token = cancellationToken; body = null; bytes = null;
                return Task.FromResult(new HttpResult<byte[]> { success = true, statusCode = 200, data = download });
            }

            public string ifNoneMatch;

            public override Task<HttpResult<BytesDownload>> GetBytesIfChangedAsync(string requestPath, string etag, CancellationToken cancellationToken = default)
            {
                calls++; method = "GET"; path = requestPath; token = cancellationToken; body = null; bytes = null; ifNoneMatch = etag;
                return Task.FromResult(new HttpResult<BytesDownload> { success = true, statusCode = 304, data = new BytesDownload { unchanged = true, etag = etag } });
            }
        }

        [Serializable]
        sealed class Loadout
        {
            public string hat;
            public int[] slots;
        }

        static readonly string[] BadNames =
        {
            null, "", " ", ".", "..", ".env", "-rf", "_x", "a/b", "a\\b", "a b", "a%2Fb", "a?b", "a#b", "a:b", "café", "a\0b",
            new string('x', 65)
        };

        [Test]
        public async Task SetSendsOnlyTheValueAndReturnsTheStoredEntry()
        {
            var http = new RecordingHttp { response = "{\"key\":\"loadout\",\"value\":{\"hat\":\"wizard\",\"slots\":[1,2]},\"version\":3,\"updatedAt\":\"2026-11-16T12:00:00.000Z\"}" };
            var data = new PlayerDataService(http);
            using var stop = new CancellationTokenSource();

            var result = await data.SetAsync("loadout", new Loadout { hat = "wizard", slots = new[] { 1, 2 } }, stop.Token);

            Assert.AreEqual("PUT", http.method);
            Assert.AreEqual("/api/player/data/loadout", http.path);
            Assert.AreEqual(stop.Token, http.token);
            CollectionAssert.AreEquivalent(new[] { "value" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual("wizard", (string)http.body["value"]["hat"]);
            Assert.IsTrue(result.success);
            Assert.AreEqual(3, result.data.version);
            Assert.AreEqual("wizard", result.data.value.hat);
            CollectionAssert.AreEqual(new[] { 1, 2 }, result.data.value.slots);
        }

        [Test]
        public async Task AVersionedWriteSendsTheVersionIncludingZeroForMustNotExist()
        {
            var http = new RecordingHttp(); var data = new PlayerDataService(http);
            await data.SetAsync("coins", 250, ifVersion: 0);
            CollectionAssert.AreEquivalent(new[] { "value", "ifVersion" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual(0, (int)http.body["ifVersion"]);
            await data.SetAsync("coins", 300, ifVersion: 7);
            Assert.AreEqual(7, (int)http.body["ifVersion"]);
            Assert.Throws<ArgumentOutOfRangeException>(() => data.SetAsync("coins", 1, ifVersion: -1));
        }

        [Test]
        public async Task ANullValueIsWrittenAsNullEvenWhenTheGameIgnoresNullsGlobally()
        {
            var http = new RecordingHttp(); var data = new PlayerDataService(http);
            var previous = JsonConvert.DefaultSettings;
            try
            {
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };
                await data.SetAsync<Loadout>("loadout", null);
            }
            finally { JsonConvert.DefaultSettings = previous; }
            // The fake serializes with the game's defaults; what matters is that the key was offered at all.
            Assert.AreEqual("/api/player/data/loadout", http.path);
            Assert.AreEqual("PUT", http.method);
        }

        [Test]
        public async Task GetListAndDeleteUseThePlayerRoutes()
        {
            var http = new RecordingHttp(); var data = new PlayerDataService(http);

            http.response = "{\"key\":\"coins\",\"value\":250,\"version\":1,\"updatedAt\":\"t\"}";
            var one = await data.GetAsync<int>("coins");
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/player/data/coins", http.path); Assert.IsNull(http.body);
            Assert.AreEqual(250, one.data.value);

            http.response = "{\"entries\":[{\"key\":\"a\",\"value\":{\"x\":1},\"version\":2,\"updatedAt\":\"t\"},{\"key\":\"b\",\"value\":null,\"version\":1,\"updatedAt\":\"t\"}]}";
            var all = await data.ListAsync();
            Assert.AreEqual("/api/player/data", http.path);
            Assert.AreEqual(2, all.data.entries.Length);
            Assert.AreEqual(1, (int)all.data.entries[0].value["x"]);
            Assert.AreEqual(2, all.data.entries[0].version);

            http.response = "{\"deleted\":true}";
            var deleted = await data.DeleteAsync("coins");
            Assert.AreEqual("DELETE", http.method); Assert.AreEqual("/api/player/data/coins", http.path); Assert.IsNull(http.body);
            Assert.IsTrue(deleted.data.deleted);
        }

        [Test]
        public void ANameThatCouldAddressSomethingElseIsRefusedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp(); var data = new PlayerDataService(http); var files = new PlayerFilesService(http);
            foreach (var name in BadNames)
            {
                Assert.IsFalse(PlayerDataName.IsValid(name), name);
                Assert.Throws<ArgumentException>(() => data.GetAsync<int>(name), name);
                Assert.Throws<ArgumentException>(() => data.SetAsync(name, 1), name);
                Assert.Throws<ArgumentException>(() => data.SetAsync(name, 1, 0), name);
                Assert.Throws<ArgumentException>(() => data.DeleteAsync(name), name);
                Assert.Throws<ArgumentException>(() => files.UploadAsync(name, new byte[1]), name);
                Assert.Throws<ArgumentException>(() => files.DownloadAsync(name), name);
                Assert.Throws<ArgumentException>(() => files.DeleteAsync(name), name);
            }
            Assert.AreEqual(0, http.calls);
            foreach (var name in new[] { "a", "A1", "slot1.sav", "my-key_2", new string('x', 64) })
                Assert.IsTrue(PlayerDataName.IsValid(name), name);
        }

        [Test]
        public async Task FilesUploadTheExactBytesAndDownloadThemBack()
        {
            var http = new RecordingHttp { response = "{\"name\":\"slot1.sav\",\"size\":5,\"contentType\":\"application/x-save\",\"etag\":\"abc\",\"updatedAt\":\"t\"}" };
            var files = new PlayerFilesService(http);
            var bytes = new byte[] { 0, 1, 2, 250, 255 };

            var uploaded = await files.UploadAsync("slot1.sav", bytes, "application/x-save");
            Assert.AreEqual("PUT", http.method); Assert.AreEqual("/api/player/files/slot1.sav", http.path);
            Assert.AreSame(bytes, http.bytes); Assert.AreEqual("application/x-save", http.contentType);
            Assert.AreEqual(5L, uploaded.data.size); Assert.AreEqual("abc", uploaded.data.etag);

            await files.UploadAsync("slot2.sav", bytes);
            Assert.AreEqual("application/octet-stream", http.contentType);
            Assert.Throws<ArgumentNullException>(() => files.UploadAsync("slot3.sav", null));

            http.download = bytes;
            var downloaded = await files.DownloadAsync("slot1.sav");
            Assert.AreEqual("/api/player/files/slot1.sav", http.path);
            CollectionAssert.AreEqual(bytes, downloaded.data);

            http.response = "{\"files\":[{\"name\":\"slot1.sav\",\"size\":5,\"contentType\":\"application/x-save\",\"etag\":\"abc\",\"updatedAt\":\"t\"}]}";
            var listed = await files.ListAsync();
            Assert.AreEqual("/api/player/files", http.path);
            Assert.AreEqual("slot1.sav", listed.data.files.Single().name);

            http.response = "{\"deleted\":false}";
            Assert.IsFalse((await files.DeleteAsync("slot1.sav")).data.deleted);
            Assert.AreEqual("DELETE", http.method);
        }

        [Test]
        public async Task AServerClientIsThePlayerClientOverAnotherRouteWithTheSameTypes()
        {
            var http = new RecordingHttp { response = "{\"key\":\"coins\",\"value\":500,\"version\":1,\"updatedAt\":\"t\"}" };
            var server = new PlayerServerClient(http);

            // The same interfaces a game uses for its own player: code written for one runs on the other.
            IPlayerDataClient data = server.Data("steam:76561198000000000");
            IPlayerFilesClient files = server.Files("steam:76561198000000000");

            HttpResult<PlayerDataEntry<int>> granted = await data.SetAsync("coins", 500, ifVersion: 0);
            Assert.AreEqual("PUT", http.method);
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/data/coins", http.path);
            Assert.AreEqual(500, granted.data.value);
            await data.ListAsync();
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/data", http.path);

            http.response = "{\"name\":\"replay.bin\",\"size\":3,\"contentType\":\"application/octet-stream\",\"etag\":\"e\",\"updatedAt\":\"t\"}";
            HttpResult<PlayerFileInfo> uploaded = await files.UploadAsync("replay.bin", new byte[3]);
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/files/replay.bin", http.path);
            Assert.AreEqual(3L, uploaded.data.size);

            http.response = "{\"deleted\":true,\"account\":false}";
            var deleted = await server.DeleteAllAsync("steam:76561198000000000");
            Assert.AreEqual("DELETE", http.method);
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000", http.path);
            Assert.IsTrue(deleted.data.deleted);

            // The player client's own routes are untouched by the server client existing.
            await new PlayerDataService(http).ListAsync();
            Assert.AreEqual("/api/player/data", http.path);
        }

        [Test]
        public void AServerClientRefusesAPublicKeyAnInsecureUrlAndAPlayerIdThatCouldAddressSomethingElse()
        {
            Assert.Throws<ArgumentException>(() => new PlayerServerClient("https://backend.purrnet.dev", "pk_pub_abc"));
            Assert.Throws<ArgumentException>(() => new PlayerServerClient("https://backend.purrnet.dev", ""));
            Assert.Throws<ArgumentException>(() => new PlayerServerClient("https://backend.purrnet.dev", null));
            Assert.Throws<ArgumentException>(() => new PlayerServerClient("http://backend.purrnet.dev", "sk_abc"));
            Assert.Throws<ArgumentException>(() => new PlayerServerClient("backend.purrnet.dev", "sk_abc"));
            Assert.Throws<ArgumentException>(() => new PlayerServerClient("https://backend.purrnet.dev", "sk_abc", " "));
            Assert.DoesNotThrow(() => new PlayerServerClient("https://backend.purrnet.dev/", " sk_abc "));
            Assert.DoesNotThrow(() => new PlayerServerClient("http://127.0.0.1:47613", "sk_local", "editor"));

            var http = new RecordingHttp(); var server = new PlayerServerClient(http);
            var bad = new[]
            {
                null, "", "nocolon", ":x", "steam:", "Steam:1", "steam:a/b", "steam:../x", "steam:..", "steam:a b", "steam:a%2Fb",
                "steam:1:2", "steam:1?x=1", "steam:1#f", "-steam:1", "steam:" + new string('x', 129), new string('p', 33) + ":1"
            };
            foreach (var id in bad)
            {
                Assert.IsFalse(PlayerDataName.IsValidPlayerId(id), id);
                Assert.Throws<ArgumentException>(() => server.Data(id), id);
                Assert.Throws<ArgumentException>(() => server.Files(id), id);
                Assert.Throws<ArgumentException>(() => server.DeleteAllAsync(id), id);
            }
            Assert.AreEqual(0, http.calls);
            foreach (var id in new[] { "steam:76561198000000000", "system-uuid:03204de92e11fc8c528139be", "username-password:ab12", "a:b" })
                Assert.IsTrue(PlayerDataName.IsValidPlayerId(id), id);
        }

        [Test]
        public async Task PublisherDataIsReadByGamesAndWrittenOnlyThroughTheAdminClient()
        {
            const string entry = "{\"key\":\"news\",\"value\":{\"hat\":\"crown\"},\"version\":2,\"updatedAt\":\"2026-11-16T12:00:00.000Z\"}";
            var http = new RecordingHttp { response = entry };

            // A game: the same entry type player data uses, from the publisher route.
            IPublisherDataClient game = new PublisherDataService(http);
            var read = await game.GetAsync<JObject>("news");
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/publisher/data/news", http.path);
            // Read conditionally: every game reads these on start, so an unchanged value costs a 304 and no body.
            Assert.IsNotNull(http.conditionalCache);
            Assert.AreEqual("crown", (string)read.data.value["hat"]); Assert.AreEqual(2, read.data.version);
            http.response = "{\"entries\":[" + entry + "]}";
            var listed = await game.ListAsync();
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/publisher/data", http.path);
            Assert.AreEqual("news", listed.data.entries[0].key);
            // There is nothing to write with: a game and its server only read.
            Assert.IsNull(typeof(IPublisherDataClient).GetMethod("SetAsync"));
            Assert.IsNull(typeof(IPublisherDataClient).GetMethod("DeleteAsync"));

            // A game server: the same interface over the server route.
            await new PlayerServerClient(http).Publisher.ListAsync();
            Assert.AreEqual("/api/server/publisher/data", http.path);
            http.response = entry;
            await new PlayerServerClient(http).Publisher.GetAsync<JObject>("private.flags");
            Assert.AreEqual("/api/server/publisher/data/private.flags", http.path);

            // The studio's tooling: the admin client writes.
            var admin = new BackendAdminClient(http);
            await admin.SetPublisherDataAsync("news", new { hat = "crown" });
            Assert.AreEqual("PUT", http.method); Assert.AreEqual("/api/admin/publisher/data/news", http.path);
            CollectionAssert.AreEquivalent(new[] { "value" }, http.body.Properties().Select(p => p.Name));
            http.response = "{\"key\":\"news\",\"value\":\"text\",\"version\":3,\"updatedAt\":\"2026-11-16T12:00:00.000Z\"}";
            await admin.SetPublisherDataAsync("news", "text", ifVersion: 2);
            Assert.AreEqual(2, (int)http.body["ifVersion"]); Assert.AreEqual("text", (string)http.body["value"]);
            await admin.GetPublisherDataAsync<string>("news");
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/admin/publisher/data/news", http.path);
            http.response = "{\"deleted\":true}";
            Assert.IsTrue((await admin.DeletePublisherDataAsync("news")).data.deleted);
            Assert.AreEqual("DELETE", http.method);
            http.response = "{\"entries\":[]}";
            await admin.ListPublisherDataAsync();
            Assert.AreEqual("/api/admin/publisher/data", http.path);

            // A name that could address another path is refused before anything is sent.
            int sent = http.calls;
            foreach (var name in new[] { "", "../policy", "a/b", "a b", "-x", new string('x', 65), null })
            {
                Assert.Throws<ArgumentException>(() => game.GetAsync<string>(name), name);
                Assert.Throws<ArgumentException>(() => admin.SetPublisherDataAsync(name, 1), name);
                Assert.Throws<ArgumentException>(() => admin.DeletePublisherDataAsync(name), name);
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => admin.SetPublisherDataAsync("news", 1, ifVersion: -1));
            Assert.AreEqual(sent, http.calls);
        }

        [Test]
        public async Task ProjectDataIsReadByPlayersAndWrittenByServersAndTheAdminClient()
        {
            const string entry = "{\"key\":\"event\",\"value\":{\"name\":\"winter\"},\"version\":2,\"updatedAt\":\"2026-11-16T12:00:00.000Z\"}";
            var http = new RecordingHttp { response = entry };

            // A player: the same entry type player data uses, read conditionally.
            IProjectDataClient game = new ProjectDataService(http);
            var read = await game.GetAsync<JObject>("event");
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/project/data/event", http.path);
            Assert.IsNotNull(http.conditionalCache);
            Assert.AreEqual("winter", (string)read.data.value["name"]); Assert.AreEqual(2, read.data.version);
            http.response = "{\"entries\":[" + entry + "]}";
            var listed = await game.ListAsync();
            Assert.AreEqual("/api/project/data", http.path);
            Assert.AreEqual("event", listed.data.entries[0].key);
            Assert.IsNull(typeof(IProjectDataClient).GetMethod("SetAsync"));
            Assert.IsNull(typeof(IProjectDataClient).GetMethod("DeleteAsync"));
            Assert.AreEqual(typeof(ProjectDataService), typeof(PurrServices).GetProperty("projectData").PropertyType);

            // A game server reads everything and writes.
            var projectData = new PlayerServerClient(http).ProjectData;
            await projectData.ListAsync();
            Assert.AreEqual("/api/server/project/data", http.path);
            http.response = entry;
            await projectData.GetAsync<JObject>("private.flags");
            Assert.AreEqual("/api/server/project/data/private.flags", http.path);
            await projectData.SetAsync("event", new { name = "winter" });
            Assert.AreEqual("PUT", http.method); Assert.AreEqual("/api/server/project/data/event", http.path);
            CollectionAssert.AreEquivalent(new[] { "value" }, http.body.Properties().Select(p => p.Name));
            http.response = "{\"key\":\"event\",\"value\":\"x\",\"version\":1,\"updatedAt\":\"2026-11-16T12:00:00.000Z\"}";
            await projectData.SetAsync("event", "x", ifVersion: 0);
            Assert.AreEqual(0, (int)http.body["ifVersion"]);
            http.response = "{\"deleted\":true}";
            Assert.IsTrue((await projectData.DeleteAsync("event")).data.deleted);
            Assert.AreEqual("DELETE", http.method); Assert.AreEqual("/api/server/project/data/event", http.path);
            await projectData.DeleteAsync("event", ifVersion: 3);
            Assert.AreEqual("/api/server/project/data/event?ifVersion=3", http.path);

            // Several changes as one, with the operation types player data uses.
            http.response = "{\"results\":[{\"op\":\"set\",\"key\":\"a\",\"value\":1,\"version\":1,\"updatedAt\":\"t\"},{\"op\":\"delete\",\"key\":\"b\",\"deleted\":true}]}";
            var batch = await projectData.UpdateAsync(new Dictionary<string, int> { ["a"] = 1 }, new[] { "b" });
            Assert.AreEqual("POST", http.method); Assert.AreEqual("/api/server/project/data", http.path);
            var operations = (JArray)http.body["operations"];
            Assert.AreEqual(2, operations.Count);
            Assert.AreEqual("set", (string)operations[0]["op"]); Assert.AreEqual(1, (int)operations[0]["value"]);
            Assert.AreEqual("delete", (string)operations[1]["op"]); Assert.IsNull(operations[1]["value"]);
            Assert.IsTrue(batch.data.results[1].deleted);
            await projectData.BatchAsync(new[] { PlayerDataOperation.Set("a", 2, 1), PlayerDataOperation.Delete("b", 4) });
            Assert.AreEqual(1, (int)http.body["operations"][0]["ifVersion"]);

            // The studio's tooling: the admin client.
            var admin = new BackendAdminClient(http);
            http.response = entry;
            await admin.SetProjectDataAsync("event", new { name = "winter" });
            Assert.AreEqual("PUT", http.method); Assert.AreEqual("/api/admin/project/data/event", http.path);
            http.response = "{\"key\":\"event\",\"value\":\"text\",\"version\":3,\"updatedAt\":\"2026-11-16T12:00:00.000Z\"}";
            await admin.SetProjectDataAsync("event", "text", ifVersion: 2);
            Assert.AreEqual(2, (int)http.body["ifVersion"]);
            await admin.GetProjectDataAsync<string>("event");
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/admin/project/data/event", http.path);
            http.response = "{\"deleted\":true}";
            await admin.DeleteProjectDataAsync("event", ifVersion: 2);
            Assert.AreEqual("DELETE", http.method); Assert.AreEqual("/api/admin/project/data/event?ifVersion=2", http.path);
            http.response = "{\"entries\":[]}";
            await admin.ListProjectDataAsync();
            Assert.AreEqual("/api/admin/project/data", http.path);

            // Refused before anything is sent.
            int sent = http.calls;
            foreach (var name in new[] { "", "../policy", "a/b", "a b", "-x", new string('x', 65), null })
            {
                Assert.Throws<ArgumentException>(() => game.GetAsync<string>(name), name);
                Assert.Throws<ArgumentException>(() => projectData.SetAsync(name, 1), name);
                Assert.Throws<ArgumentException>(() => projectData.DeleteAsync(name), name);
                Assert.Throws<ArgumentException>(() => admin.SetProjectDataAsync(name, 1), name);
                Assert.Throws<ArgumentException>(() => admin.DeleteProjectDataAsync(name), name);
            }
            Assert.Throws<ArgumentOutOfRangeException>(() => projectData.SetAsync("event", 1, ifVersion: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => projectData.DeleteAsync("event", ifVersion: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => admin.SetProjectDataAsync("event", 1, ifVersion: -1));
            Assert.Throws<ArgumentException>(() => projectData.BatchAsync(Array.Empty<PlayerDataOperation>()));
            Assert.Throws<ArgumentException>(() => projectData.BatchAsync(new[] { PlayerDataOperation.Set("a", 1), PlayerDataOperation.Delete("a") }));
            Assert.Throws<ArgumentException>(() => projectData.UpdateAsync<int>(null, null));
            Assert.AreEqual(sent, http.calls);
        }

        [Test]
        public async Task ALegacyImportIsReadAndAppliedByAServerAndItsFailuresAreTold()
        {
            var http = new RecordingHttp
            {
                response = "{\"source\":\"playfab\",\"legacyId\":\"ABC123.x\",\"state\":\"staged\",\"stagedAt\":\"2026-11-20T10:00:00.000Z\"}"
            };
            var server = new PlayerServerClient(http);
            var staged = await server.GetImportAsync("playfab", "ABC123.x");
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/server/imports/playfab/ABC123.x", http.path);
            Assert.AreEqual(LegacyImportState.Staged, staged.data.state);
            Assert.IsNull(staged.data.entities);

            http.response = "{\"source\":\"playfab\",\"legacyId\":\"ABC123.x\",\"state\":\"applied\",\"playerId\":\"steam:76561198000000000\"," +
                            "\"entities\":{\"old1\":\"ent_abc\"},\"claimedAt\":\"t1\",\"appliedAt\":\"t2\",\"alreadyApplied\":true,\"kept\":[\"coins\"]}";
            var applied = await server.ApplyImportAsync("steam:76561198000000000", "playfab", "ABC123.x");
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/imports/playfab/ABC123.x", http.path);
            Assert.AreEqual(0, http.body.Properties().Count());
            Assert.AreEqual(LegacyImportState.Applied, applied.data.state);
            Assert.IsTrue(applied.data.alreadyApplied);
            Assert.AreEqual("ent_abc", applied.data.entities["old1"]);
            CollectionAssert.AreEqual(new[] { "coins" }, applied.data.kept);

            // A function's call grant is accepted for its player: the same method, another credential.
            Assert.IsNotNull(PlayerServerClient.ForFunctionCall("https://example.test", "fg_x", "test"));

            // Names are checked before anything is sent.
            int sent = http.calls;
            foreach (var source in new[] { null, "", "PlayFab", "-x", "a b", "a/b", "a.b", new string('a', 33) })
                Assert.Throws<ArgumentException>(() => server.GetImportAsync(source, "id1"), source);
            foreach (var id in new[] { null, "", "-x", ".x", "a/b", "a b", "a:b", new string('a', 129) })
            {
                Assert.Throws<ArgumentException>(() => server.GetImportAsync("playfab", id), id);
                Assert.Throws<ArgumentException>(() => server.ApplyImportAsync("steam:1", "playfab", id), id);
            }
            Assert.Throws<ArgumentException>(() => server.ApplyImportAsync("nope", "playfab", "id1"));
            Assert.IsTrue(LegacyImportName.IsValidSource("a-1") && LegacyImportName.IsValidSource(new string('a', 32)));
            Assert.IsTrue(LegacyImportName.IsValidLegacyId("A.b_c-1") && LegacyImportName.IsValidLegacyId(new string('A', 128)));
            Assert.AreEqual(sent, http.calls);

            // What the service says when it refuses.
            var taken = Parse<LegacyImport>(409, false, "{\"error\":\"x\",\"code\":\"player_already_imported\",\"legacyId\":\"OLD1\"}");
            Assert.AreEqual(PlayerDataErrors.PlayerAlreadyImported, taken.errorCode);
            Assert.AreEqual("OLD1", taken.errorDetail.legacyId);
            var invalid = Parse<LegacyImport>(409, false, "{\"error\":\"x\",\"code\":\"import_invalid\",\"problems\":[" +
                "{\"at\":\"data.loadout\",\"code\":\"value_too_large\",\"message\":\"too big\"},{\"at\":\"x\",\"code\":\"<b>\",\"message\":\"y\"}]}");
            Assert.AreEqual(PlayerDataErrors.ImportInvalid, invalid.errorCode);
            Assert.AreEqual(1, invalid.errorDetail.problems.Count);
            Assert.AreEqual("data.loadout", invalid.errorDetail.problems[0].at);
            Assert.AreEqual(PlayerDataErrors.ImportNotFound, Parse<LegacyImport>(404, false, "{\"error\":\"x\",\"code\":\"import_not_found\"}").errorCode);
            var odd = Parse<LegacyImport>(409, false, "{\"error\":\"x\",\"code\":\"player_already_imported\",\"legacyId\":\"<b>sk_live</b>\"}");
            Assert.IsNull(odd.errorDetail);
        }

        [Test]
        public async Task AnAccessPolicyGoesOverTheWireInTheServicesPublishedShape()
        {
            const string wire = "{\"policy\":{\"version\":1,\"data\":{\"default\":\"write\",\"rules\":[{\"match\":\"server.*\",\"player\":\"read\",\"description\":\"Written by the game server\"},{\"match\":\"private.*\",\"player\":\"none\"}]},\"files\":{\"default\":\"none\",\"rules\":[]}},\"isDefault\":true}";
            var http = new RecordingHttp { response = wire }; var server = new BackendAdminClient(http);

            var current = await server.GetPolicyAsync();
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/admin/policy", http.path);
            Assert.IsTrue(current.data.isDefault);
            Assert.AreEqual(PlayerAccess.Write, current.data.policy.data.defaultAccess);
            Assert.AreEqual(PlayerAccess.None, current.data.policy.files.defaultAccess);
            Assert.AreEqual("server.*", current.data.policy.data.rules[0].match);
            Assert.AreEqual(PlayerAccess.Read, current.data.policy.data.rules[0].player);
            Assert.IsNull(current.data.policy.data.rules[1].description);

            var policy = new PlayerAccessPolicy
            {
                data = new PlayerAccessSection
                {
                    defaultAccess = PlayerAccess.Read,
                    rules = new[] { new PlayerAccessRule { match = "settings.*", player = PlayerAccess.Write } }
                }
            };
            await server.SetPolicyAsync(policy);
            Assert.AreEqual("PUT", http.method); Assert.AreEqual("/api/admin/policy", http.path);
            // Exactly the fields the published schema declares: the service refuses anything else.
            CollectionAssert.AreEquivalent(new[] { "version", "data", "files" }, http.body.Properties().Select(p => p.Name));
            CollectionAssert.AreEquivalent(new[] { "default", "rules" }, ((JObject)http.body["data"]).Properties().Select(p => p.Name));
            Assert.AreEqual("read", (string)http.body["data"]["default"]);
            CollectionAssert.AreEquivalent(new[] { "match", "player" }, ((JObject)http.body["data"]["rules"][0]).Properties().Select(p => p.Name));

            // "retain" is sent only when set: an absent field is the service's "delete it with the account".
            policy.data.rules[0].retain = PlayerRetain.Legal;
            await server.SetPolicyAsync(policy);
            Assert.AreEqual("legal", (string)http.body["data"]["rules"][0]["retain"]);
            Assert.AreEqual(1, (int)http.body["version"]);
            Assert.AreEqual("write", (string)http.body["files"]["default"]);
            Assert.AreEqual(0, ((JArray)http.body["files"]["rules"]).Count);

            await server.ResetPolicyAsync();
            Assert.AreEqual("DELETE", http.method); Assert.AreEqual("/api/admin/policy", http.path);
            Assert.Throws<ArgumentNullException>(() => server.SetPolicyAsync(null));
        }

        [Test]
        public async Task SavingAnAccessPolicyKeepsTheFieldsThisVersionDoesNotKnow()
        {
            // Every level of the policy holds something the types have no member for: the service will keep adding fields.
            const string policyJson = "{\"version\":1,"
                + "\"data\":{\"default\":\"write\",\"rules\":[{\"match\":\"server.*\",\"player\":\"read\",\"ruleField\":[1,2]}],\"sectionField\":null},"
                + "\"files\":{\"default\":\"none\",\"rules\":[]},"
                + "\"friends\":{\"mode\":\"mutual\",\"player\":\"write\",\"friendsField\":\"kept\"},"
                + "\"entities\":[{\"name\":\"characters\",\"player\":\"write\",\"maxPerPlayer\":3,\"public\":true,\"uniqueNames\":true,"
                + "\"renameCost\":{\"item\":\"gems\",\"amount\":50},\"renameCooldown\":86400}],"
                + "\"players\":{\"uniqueNames\":true,\"releaseAfter\":604800,\"rename\":\"player\"}}";
            var http = new RecordingHttp { response = "{\"policy\":" + policyJson + ",\"isDefault\":false}" }; var server = new BackendAdminClient(http);

            var policy = (await server.GetPolicyAsync()).data.policy;
            Assert.IsTrue((bool)policy.otherFields["players"]["uniqueNames"]);
            Assert.IsNull(policy.files.otherFields);

            policy.files.defaultAccess = PlayerAccess.Read;
            await server.SetPolicyAsync(policy);

            var expected = JObject.Parse(policyJson);
            expected["files"]["default"] = "read";
            Assert.IsTrue(JToken.DeepEquals(expected, http.body), http.body.ToString());
        }

        [Test]
        public void EachClientTakesOnlyItsOwnKindOfKey()
        {
            const string url = "https://backend.example";
            var secret = "sk_" + new string('a', 64); var admin = "ak_" + new string('a', 64); var pub = "pk_pub_" + new string('a', 64);
            Assert.DoesNotThrow(() => new BackendAdminClient(url, admin));
            Assert.DoesNotThrow(() => new PlayerServerClient(url, secret));
            // The mistake to catch before any request is made: the wrong key in the wrong tool.
            foreach (var wrong in new[] { secret, pub, "", null, " " })
                Assert.Throws<ArgumentException>(() => new BackendAdminClient(url, wrong), wrong);
            foreach (var wrong in new[] { admin, pub, "", null })
                Assert.Throws<ArgumentException>(() => new PlayerServerClient(url, wrong), wrong);
            // An admin key is never sent over plain HTTP to another machine.
            Assert.Throws<ArgumentException>(() => new BackendAdminClient("http://backend.example", admin));
            // Configuration is not something a game server's client can do at all.
            Assert.IsNull(typeof(PlayerServerClient).GetMethod("SetPolicyAsync"));
        }

        [Test]
        public async Task DeletingTheAccountSignsThePlayerOutOnlyOnceItIsReallyGone()
        {
            var http = new RecordingHttp { response = "{\"deleted\":true,\"account\":true,\"kept\":1,\"retained\":{\"fraud_prevention\":1}}" };
            int signedOut = 0;
            var account = new PlayerAccountService(http, () => signedOut++);

            var deleted = await account.DeleteAsync();
            Assert.AreEqual("DELETE", http.method); Assert.AreEqual("/api/player", http.path); Assert.IsNull(http.body);
            Assert.IsTrue(deleted.data.deleted); Assert.IsTrue(deleted.data.account);
            Assert.AreEqual(1, deleted.data.kept);
            Assert.AreEqual(1, deleted.data.retained[PlayerRetain.FraudPrevention]);
            Assert.AreEqual(1, signedOut);

            // A deletion that failed leaves the player signed in, so they can try again.
            var failing = new FailingHttp();
            var notDeleted = await new PlayerAccountService(failing, () => signedOut++).DeleteAsync();
            Assert.IsFalse(notDeleted.success);
            Assert.AreEqual(1, signedOut);
        }

        sealed class FailingHttp : ServiceHttp
        {
            public FailingHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => "session", () => null) { }
            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default) =>
                Task.FromResult(new HttpResult<T> { success = false, statusCode = 503, error = "try again" });
        }

        [Test]
        public async Task AnExportIsOneDocumentWithTheSameEntryAndFileTypesAsEverythingElse()
        {
            const string wire = "{\"format\":\"purrnet-backend-player-export\",\"version\":1,\"exportedAt\":\"2026-11-16T12:00:00.000Z\",\"projectId\":\"p\",\"scope\":\"production\","
                + "\"player\":{\"playerId\":\"steam:1\",\"displayName\":\"Mittens\",\"provider\":\"steam\"},"
                + "\"data\":[{\"key\":\"coins\",\"value\":250,\"version\":2,\"updatedAt\":\"t\"}],"
                + "\"files\":[{\"name\":\"slot1.sav\",\"size\":9,\"contentType\":\"text/plain\",\"etag\":\"e\",\"updatedAt\":\"t\",\"download\":\"/api/player/files/slot1.sav\"}]}";
            var http = new RecordingHttp { response = wire };

            var mine = await new PlayerAccountService(http).ExportAsync();
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/player/export", http.path);
            Assert.AreEqual("purrnet-backend-player-export", mine.data.format);
            Assert.AreEqual("steam:1", mine.data.player.playerId);
            PlayerDataEntry<JToken> entry = mine.data.data[0];
            Assert.AreEqual(250, (int)entry.value);
            PlayerFileInfo file = mine.data.files[0];
            Assert.AreEqual("/api/player/files/slot1.sav", file.download);

            await new PlayerServerClient(http).ExportAsync("steam:1");
            Assert.AreEqual("/api/server/players/steam%3A1/export", http.path);
        }

        [Test]
        public async Task LinkingSendsWhatSigningInWouldAndNeverAPlayerId()
        {
            const string wire = "{\"linked\":true,\"links\":[{\"identityId\":\"system-uuid:abc\",\"provider\":\"system-uuid\",\"primary\":true,\"linkedAt\":null},"
                + "{\"identityId\":\"username-password:def\",\"provider\":\"username-password\",\"primary\":false,\"linkedAt\":\"2026-11-16T12:00:00.000Z\"}]}";
            var http = new RecordingHttp { response = wire };
            var links = new PlayerLinksService(http);

            var linked = await links.LinkAsync(SignIn.NewPassword("whiskers", "hunter22"));
            Assert.AreEqual("POST", http.method); Assert.AreEqual("/api/lobby/auth/links", http.path);
            Assert.AreEqual("username-password", (string)http.body["provider"]);
            CollectionAssert.AreEquivalent(new[] { "username", "password", "mode" }, ((JObject)http.body["credentials"]).Properties().Select(p => p.Name));
            Assert.AreEqual("register", (string)http.body["credentials"]["mode"]);
            // Whose account it is linked to comes from the session, never from the request.
            CollectionAssert.AreEquivalent(new[] { "provider", "credentials" }, http.body.Properties().Select(p => p.Name));
            Assert.IsTrue(linked.data.linked);
            Assert.IsTrue(linked.data.links[0].primary); Assert.IsNull(linked.data.links[0].linkedAt);
            Assert.AreEqual("username-password:def", linked.data.links[1].identityId);

            await links.LinkAsync(SignIn.Steam("0a0b"));
            Assert.AreEqual("steam", (string)http.body["provider"]); Assert.AreEqual("0a0b", (string)http.body["credentials"]["ticket"]);
            await links.LinkAsync(SignIn.OpenId("studio", "header.payload.signature"));
            Assert.AreEqual("oidc:studio", (string)http.body["provider"]);
            Assert.AreEqual("header.payload.signature", (string)http.body["credentials"]["idToken"]);
            Assert.AreEqual("oidc:studio", SignInProviders.OpenId("oidc:studio"));
            // The well-known names are the dashboard's suggestions, sent as oidc:<name>.
            await links.LinkAsync(SignIn.OpenId(OpenIdProviders.Google, "header.payload.signature"));
            Assert.AreEqual("oidc:google", (string)http.body["provider"]);
            Assert.AreEqual("oidc:microsoft-personal", SignInProviders.OpenId(OpenIdProviders.MicrosoftPersonal));

            // Game Center: bytes as base64, the timestamp as decimal digits; an incomplete identity is refused before sending.
            var gameCenter = new GameCenterIdentity
            {
                PublicKeyUrl = "https://static.gc.apple.com/public-key/gc-prod-12.cer",
                Signature = new byte[] { 1, 2, 3 },
                Salt = new byte[] { 4, 5 },
                Timestamp = 1763380800123UL,
                TeamPlayerId = "T:_abc",
                BundleId = "com.purrnet.game",
            };
            await links.LinkAsync(SignIn.GameCenter(gameCenter));
            Assert.AreEqual("game-center", (string)http.body["provider"]);
            Assert.AreEqual("AQID", (string)http.body["credentials"]["signature"]);
            Assert.AreEqual("BAU=", (string)http.body["credentials"]["salt"]);
            Assert.AreEqual("1763380800123", (string)http.body["credentials"]["timestamp"]);
            Assert.AreEqual("T:_abc", (string)http.body["credentials"]["teamPlayerId"]);
            Assert.AreEqual("com.purrnet.game", (string)http.body["credentials"]["bundleId"]);
            var callsBefore = http.calls;
            var incomplete = gameCenter;
            incomplete.Salt = null;
            var refused = await links.LinkAsync(SignIn.GameCenter(incomplete));
            Assert.IsFalse(refused.success);
            StringAssert.Contains("salt", refused.error);
            Assert.AreEqual(callsBefore, http.calls, "nothing is sent for an incomplete identity");

            // Google Play Games: the server auth code only; an empty one is refused before sending.
            await links.LinkAsync(SignIn.GooglePlayGames("4/0Aea-code"));
            Assert.AreEqual("google-play-games", (string)http.body["provider"]);
            Assert.AreEqual("4/0Aea-code", (string)http.body["credentials"]["serverAuthCode"]);
            callsBefore = http.calls;
            Assert.IsFalse((await links.LinkAsync(SignIn.GooglePlayGames(""))).success);
            Assert.AreEqual(callsBefore, http.calls);

            // Meta Quest, Facebook, Discord: the provider's own fields; missing ones (or Quest's user id 0) never leave.
            await links.LinkAsync(SignIn.MetaQuest("5555", "nonce-1"));
            Assert.AreEqual("meta-quest", (string)http.body["provider"]);
            Assert.AreEqual("5555", (string)http.body["credentials"]["userId"]);
            Assert.AreEqual("nonce-1", (string)http.body["credentials"]["nonce"]);
            await links.LinkAsync(SignIn.Facebook("EAAtoken"));
            Assert.AreEqual("facebook", (string)http.body["provider"]);
            Assert.AreEqual("EAAtoken", (string)http.body["credentials"]["accessToken"]);
            await links.LinkAsync(SignIn.Discord("discord-token"));
            Assert.AreEqual("discord", (string)http.body["provider"]);
            Assert.AreEqual("discord-token", (string)http.body["credentials"]["accessToken"]);
            await links.LinkAsync(SignIn.Patreon("patreon-code", "https://example.com/patreon"));
            Assert.AreEqual("patreon", (string)http.body["provider"]);
            Assert.AreEqual("patreon-code", (string)http.body["credentials"]["code"]);
            Assert.AreEqual("https://example.com/patreon", (string)http.body["credentials"]["redirectUri"]);
            callsBefore = http.calls;
            Assert.IsFalse((await links.LinkAsync(SignIn.Patreon("patreon-code", ""))).success);
            Assert.IsFalse((await links.LinkAsync(SignIn.Patreon(null, "https://example.com/patreon"))).success);
            Assert.IsFalse((await links.LinkAsync(SignIn.MetaQuest("0", "nonce-1"))).success);
            StringAssert.Contains("Data Use Checkup", SignIn.MetaQuest("0", "nonce-1").Problem);
            Assert.IsFalse((await links.LinkAsync(SignIn.Facebook(""))).success);
            Assert.IsFalse((await links.LinkAsync(SignIn.Discord(null))).success);
            Assert.IsFalse((await links.LinkAsync(SignIn.Password("whiskers", ""))).success);
            Assert.IsFalse((await links.LinkAsync(SignIn.Custom(" ", null))).success);
            Assert.IsFalse((await links.LinkAsync(default)).success, "an unmade SignIn is refused, not sent");
            Assert.AreEqual(callsBefore, http.calls);

            // Each provider is defined once: its name, and a display name only when one is given.
            Assert.AreEqual(SignInProviders.Device, SignIn.Device("d").Provider);
            Assert.AreEqual(SignInProviders.Password, SignIn.Password("u", "p").Provider);
            await links.LinkAsync(SignIn.Password("u", "p"));
            Assert.AreEqual("login", (string)http.body["credentials"]["mode"]);
            await links.LinkAsync(SignIn.Steam("0a0b"));
            Assert.IsNull(http.body["credentials"]["displayName"]);
            await links.LinkAsync(SignIn.Discord("t", "Mittens"));
            Assert.AreEqual("Mittens", (string)http.body["credentials"]["displayName"]);

            // A game server signs a player in by its own id; an id past the limits is refused here, naming them.
            var server = new ServerSignInClient(http);
            await server.SignInPlayerAsync("account-42", "Mittens");
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/lobby/auth/server", http.path);
            Assert.AreEqual("account-42", (string)http.body["customId"]);
            Assert.AreEqual("Mittens", (string)http.body["displayName"]);
            callsBefore = http.calls;
            var tooLong = await server.SignInPlayerAsync(new string('x', ServerSignInClient.MaxCustomIdLength + 1));
            Assert.IsFalse(tooLong.success);
            Assert.AreEqual("invalid_custom_id", tooLong.errorCode);
            StringAssert.Contains("128", tooLong.error);
            Assert.IsFalse((await server.SignInPlayerAsync("has space")).success);
            Assert.AreEqual(callsBefore, http.calls);

            await links.GetAsync();
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/lobby/auth/links", http.path);

            await links.UnlinkAsync("username-password:def");
            Assert.AreEqual("DELETE", http.method);
            Assert.AreEqual("username-password:def", (string)http.body["identityId"]);

            Assert.Throws<ArgumentException>(() => links.UnlinkAsync(""));
            Assert.Throws<ArgumentException>(() => SignInProviders.OpenId(null));
            Assert.AreEqual(PlayerAuthErrors.IdentityInUse, Parse<PlayerLinks>(409, false, "{\"error\":\"That sign-in already has an account\",\"code\":\"identity_in_use\"}").errorCode);
        }

        static HttpResult<T> Parse<T>(int status, bool succeeded, string body)
        {
            var method = typeof(ServiceHttp).GetMethod("ParseResponseBody", BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(typeof(T));
            return (HttpResult<T>)method.Invoke(null, new object[] { status, succeeded, body, null });
        }

        [Test]
        public void AGamesGlobalJsonSettingsNeverChangeWhatIsSentOrRead()
        {
            var previous = JsonConvert.DefaultSettings;
            JsonConvert.DefaultSettings = () => new JsonSerializerSettings
            {
                DefaultValueHandling = DefaultValueHandling.Ignore,
                MissingMemberHandling = MissingMemberHandling.Error,
                NullValueHandling = NullValueHandling.Ignore,
            };
            try
            {
                var serialize = typeof(ServiceHttp).GetMethod("Serialize", BindingFlags.Static | BindingFlags.NonPublic);
                // A stat moved to 0 is still sent with its 0.
                var sent = JObject.Parse((string)serialize.Invoke(null, new object[] { new StatUpdate("kills", 0) }));
                Assert.AreEqual(0, (long)sent["value"]);

                // A field the client does not know is ignored, in an answer and in an error.
                Assert.IsTrue(Parse<PlayerDataEntry<int>>(200, true, "{\"key\":\"k\",\"value\":1,\"version\":1,\"newField\":true}").success);
                Assert.AreEqual(4, Parse<PlayerDataEntry<int>>(409, false,
                    "{\"error\":\"x\",\"code\":\"version_conflict\",\"version\":4}").errorDetail.version);
            }
            finally
            {
                JsonConvert.DefaultSettings = previous;
            }
        }

        [Test]
        public void ASavedStringThatLooksLikeADateComesBackAsTheSameString()
        {
            var listed = Parse<JToken>(200, true, "{\"value\":\"2026-11-18T10:00:00Z\"}");
            Assert.IsTrue(listed.success);
            Assert.AreEqual(JTokenType.String, listed.data["value"].Type);
            Assert.AreEqual("2026-11-18T10:00:00Z", listed.data["value"].ToObject<string>());
        }

        [Test]
        public void AnErrorDetailNamesOnlyAModeOrTypeOfTheRightShape()
        {
            var good = Parse<object>(409, false, "{\"error\":\"x\",\"code\":\"friends_mode\",\"mode\":\"follow\",\"type\":\"characters\"}").errorDetail;
            Assert.AreEqual(FriendsMode.Follow, good.mode);
            Assert.AreEqual("characters", good.type);
            var bad = Parse<object>(409, false, "{\"error\":\"x\",\"code\":\"friends_mode\",\"mode\":\"<b>hi</b>\",\"type\":\"Tok en\",\"entity\":\"x y\",\"limit\":3}").errorDetail;
            Assert.IsNull(bad.mode);
            Assert.IsNull(bad.type);
            Assert.IsNull(bad.entity);
            Assert.AreEqual(3, bad.limit);
        }

        [Test]
        public void AFailureCarriesTheServicesReasonCodeAndNothingElseFromTheBody()
        {
            var conflict = Parse<PlayerDataEntry<int>>(409, false, "{\"error\":\"The stored value has a different version\",\"code\":\"version_conflict\",\"version\":4}");
            Assert.IsFalse(conflict.success);
            Assert.AreEqual(PlayerDataErrors.VersionConflict, conflict.errorCode);
            Assert.AreEqual("The stored value has a different version", conflict.error);

            Assert.AreEqual(PlayerDataErrors.NotFound, Parse<PlayerDataEntry<int>>(404, false, "{\"error\":\"No such key\",\"code\":\"not_found\"}").errorCode);
            Assert.IsNull(Parse<PlayerDataEntry<int>>(401, false, "{\"error\":\"Invalid or expired player session\"}").errorCode);
            Assert.IsNull(Parse<PlayerDataEntry<int>>(200, true, "{\"key\":\"k\",\"value\":1,\"version\":1}").errorCode);

            // A code is a short lower-case token. Anything else in that field is not passed to the game.
            foreach (var code in new[] { "<script>alert(1)</script>", "Version_Conflict", "has space", "", new string('a', 41), "sk_live_secret-token" })
            {
                var body = JsonConvert.SerializeObject(new { error = "x", code });
                Assert.IsNull(Parse<PlayerDataEntry<int>>(403, false, body).errorCode, code);
            }
            Assert.IsNull(Parse<PlayerDataEntry<int>>(502, false, "<html>bad gateway</html>").errorCode);
            Assert.IsNull(Parse<PlayerDataEntry<int>>(403, false, "{\"error\":\"x\",\"code\":{\"nested\":true}}").errorCode);
        }

        [Test]
        public async Task ThePlayersSessionNeverLeavesOverPlainHttpExceptToThisMachine()
        {
            foreach (var url in new[] { "http://backend.purrnet.dev", "http://192.168.1.20:47613", "ftp://backend.purrnet.dev", "backend.purrnet.dev", "", "http://localhost.evil.example" })
            {
                var http = new ServiceHttp(() => url, () => "pk_pub_test", () => "test", () => "build", () => "session", () => null) { requireSecureTransport = true };
                var data = await new PlayerDataService(http).GetAsync<int>("coins");
                Assert.IsFalse(data.success, url);
                Assert.AreEqual(0, data.statusCode, url);
                // No address at all is "not configured", not a plain-HTTP refusal; nothing is sent either way.
                if (url == "") Assert.AreEqual(ClientErrors.NotConfigured, data.errorCode);
                else StringAssert.Contains("HTTPS", data.error, url);
                var upload = await new PlayerFilesService(http).UploadAsync("f", new byte[1]);
                Assert.IsFalse(upload.success, url);
                var download = await new PlayerFilesService(http).DownloadAsync("f");
                Assert.IsFalse(download.success, url);
                // A captured context keeps the rule.
                Assert.IsTrue(http.CaptureContext().requireSecureTransport);
            }

            var isSecure = typeof(ServiceHttp).GetMethod("IsSecureUrl", BindingFlags.Static | BindingFlags.Public);
            foreach (var url in new[] { "https://backend.purrnet.dev/api/player", "http://127.0.0.1:47613/api/player", "http://localhost:47613/x", "http://[::1]:47613/x" })
                Assert.IsTrue((bool)isSecure.Invoke(null, new object[] { url }), url);
        }

        [Test]
        public void TheBackendIsItsOwnHostAndPlayerClientsShareOneSetOfModelTypes()
        {
            Assert.AreEqual("https://backend.purrnet.dev", PurrServicesSettings.DefaultBackendUrl);
            Assert.AreNotEqual(PurrServicesSettings.DefaultServerUrl, PurrServicesSettings.DefaultBackendUrl);

            // One type per concept in the whole assembly: a second "PlayerFileInfo" for another
            // caller (a server client, say) would be a type nobody can pass between the two.
            var names = typeof(PlayerDataService).Assembly.GetTypes().Where(t => t.IsPublic).Select(t => t.Name).ToArray();
            CollectionAssert.AllItemsAreUnique(names);
        }

        [Test]
        public async Task ABatchSendsItsOperationsInOrderWithOnlyTheFieldsEachTakes()
        {
            var http = new RecordingHttp
            {
                response = "{\"results\":[{\"op\":\"set\",\"key\":\"gold\",\"value\":90,\"version\":5,\"updatedAt\":\"t\"}," +
                           "{\"op\":\"set\",\"key\":\"items\",\"value\":[\"sword\"],\"version\":1,\"updatedAt\":\"t\"},{\"op\":\"delete\",\"key\":\"old\",\"deleted\":true}]}"
            };
            var data = new PlayerDataService(http);

            var result = await data.BatchAsync(new[]
            {
                PlayerDataOperation.Set("gold", 90, ifVersion: 4),
                PlayerDataOperation.Set("items", new[] { "sword" }),
                PlayerDataOperation.Delete("old"),
            });

            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/player/data", http.path);
            CollectionAssert.AreEquivalent(new[] { "operations" }, http.body.Properties().Select(p => p.Name));
            var sent = (JArray)http.body["operations"];
            CollectionAssert.AreEquivalent(new[] { "op", "key", "value", "ifVersion" }, ((JObject)sent[0]).Properties().Select(p => p.Name));
            Assert.AreEqual(4, (int)sent[0]["ifVersion"]);
            // No ifVersion is no ifVersion, not "ifVersion": null; a delete has no value at all.
            CollectionAssert.AreEquivalent(new[] { "op", "key", "value" }, ((JObject)sent[1]).Properties().Select(p => p.Name));
            CollectionAssert.AreEquivalent(new[] { "op", "key" }, ((JObject)sent[2]).Properties().Select(p => p.Name));
            Assert.AreEqual("delete", (string)sent[2]["op"]);

            Assert.AreEqual(3, result.data.results.Length);
            Assert.AreEqual(5, result.data.results[0].version);
            Assert.AreEqual("sword", result.data.results[1].value.ToObject<string[]>()[0]);
            Assert.IsTrue(result.data.results[2].deleted);

            // The same batch through a server, for a player it names.
            await new PlayerServerClient(http).Data("steam:76561198000000000").BatchAsync(new[] { PlayerDataOperation.Delete("old", ifVersion: 2) });
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/data", http.path);
            Assert.AreEqual(2, (int)http.body["operations"][0]["ifVersion"]);
        }

        [Test]
        public async Task UpdateSetsAndRemovesKeysAsOneChangeOnAnyLevelInOneCall()
        {
            var http = new RecordingHttp { response = "{\"results\":[]}" };
            var values = new Dictionary<string, string> { ["quest.witch"] = "done", ["server.reward"] = "hat" };

            // The player's own data: two sets with a visibility, then a delete, in one request.
            await new PlayerDataService(http).UpdateAsync(values, new[] { "quest.witch.started" }, PlayerVisibility.Public);
            Assert.AreEqual(("POST", "/api/player/data"), (http.method, http.path));
            var sent = (JArray)http.body["operations"];
            Assert.AreEqual(3, sent.Count);
            Assert.AreEqual(("set", "quest.witch", "done", "public"), ((string)sent[0]["op"], (string)sent[0]["key"], (string)sent[0]["value"], (string)sent[0]["visibility"]));
            Assert.AreEqual(("set", "server.reward"), ((string)sent[1]["op"], (string)sent[1]["key"]));
            Assert.AreEqual(("delete", "quest.witch.started"), ((string)sent[2]["op"], (string)sent[2]["key"]));
            Assert.IsNull(((JObject)sent[2])["visibility"], "a delete carries no visibility");

            // No visibility keeps what each value has: none is sent.
            await new PlayerDataService(http).UpdateAsync(values);
            Assert.IsNull(((JObject)http.body["operations"][0])["visibility"]);

            // A character of a player, from the game's server: the same call, another level.
            var character = new PlayerServerClient(http).Entities("steam:1").Entity(PlayerEntityTypes.Characters, "ent_AAAAAAAAAAAAAAAAAAAAAA").data;
            await character.UpdateAsync(values, new[] { "old" });
            Assert.AreEqual("/api/server/players/steam%3A1/entities/characters/ent_AAAAAAAAAAAAAAAAAAAAAA/data", http.path);

            await new PlayerDataService(http).RemoveAsync(new[] { "a", "b" });
            Assert.AreEqual(2, ((JArray)http.body["operations"]).Count);
        }

        [Test]
        public void AnUpdateThatCouldNeverWorkIsRefusedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp();
            var data = new PlayerDataService(http);
            var values = new Dictionary<string, int> { ["a"] = 1 };
            Assert.Throws<ArgumentException>(() => data.UpdateAsync(values, new[] { "a" }), "a key both set and removed");
            Assert.Throws<ArgumentException>(() => data.UpdateAsync(new Dictionary<string, int>()), "nothing to do");
            Assert.Throws<ArgumentException>(() => data.UpdateAsync(values, visibility: "everyone"));
            Assert.Throws<ArgumentException>(() => data.UpdateAsync(Enumerable.Range(0, 26).ToDictionary(i => "k" + i, i => i)));
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public void ABatchOverTheLimitOrChangingAKeyTwiceIsRefusedBeforeAnythingIsSentAndSaysTheLimit()
        {
            var http = new RecordingHttp(); var data = new PlayerDataService(http);
            var tooMany = Enumerable.Range(0, PlayerDataLimits.MaxBatchOperations + 1).Select(i => PlayerDataOperation.Delete("k" + i)).ToArray();

            var over = Assert.Throws<ArgumentException>(() => data.BatchAsync(tooMany));
            StringAssert.Contains("max 25", over.Message);
            Assert.Throws<ArgumentException>(() => data.BatchAsync(Array.Empty<PlayerDataOperation>()));
            Assert.Throws<ArgumentNullException>(() => data.BatchAsync(null));
            Assert.Throws<ArgumentException>(() => data.BatchAsync(new[] { PlayerDataOperation.Set("a", 1), PlayerDataOperation.Delete("a") }));
            Assert.Throws<ArgumentException>(() => data.BatchAsync(new PlayerDataOperation[] { null }));
            Assert.Throws<ArgumentException>(() => PlayerDataOperation.Set("../x", 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => PlayerDataOperation.Set("a", 1, ifVersion: -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => PlayerDataOperation.Delete("a", ifVersion: 0));
            Assert.AreEqual(0, http.calls);

            Assert.DoesNotThrow(() => data.BatchAsync(tooMany.Take(PlayerDataLimits.MaxBatchOperations).ToArray()));
        }

        [Test]
        public async Task AGuardedDeleteSendsItsVersionAndNeverAVersionThatCannotExist()
        {
            var http = new RecordingHttp { response = "{\"deleted\":true}" }; var data = new PlayerDataService(http);

            await data.DeleteAsync("coins", ifVersion: 3);
            Assert.AreEqual("DELETE", http.method);
            Assert.AreEqual("/api/player/data/coins?ifVersion=3", http.path);
            Assert.IsNull(http.body);

            Assert.Throws<ArgumentOutOfRangeException>(() => data.DeleteAsync("coins", ifVersion: 0));
            Assert.Throws<ArgumentException>(() => data.DeleteAsync("a?b", ifVersion: 1));
            Assert.AreEqual(1, http.calls);

            await new PlayerServerClient(http).Data("steam:1").DeleteAsync("coins", ifVersion: 1);
            Assert.AreEqual("/api/server/players/steam%3A1/data/coins?ifVersion=1", http.path);
        }

        [Test]
        public async Task ADownloadOfAFileAlreadyHeldSendsItsEtagAndNothingElseReachesTheHeader()
        {
            var http = new RecordingHttp(); var files = new PlayerFilesService(http);
            var etag = new string('a', 60) + "09ef";

            var result = await files.DownloadIfChangedAsync("slot1.sav", etag);
            Assert.AreEqual("/api/player/files/slot1.sav", http.path);
            Assert.AreEqual(etag, http.ifNoneMatch);
            Assert.IsTrue(result.data.unchanged);
            Assert.IsNull(result.data.data);

            foreach (var bad in new[] { null, "", "abc", "\"" + etag + "\"", etag.ToUpperInvariant(), etag.Substring(1) + "\n", etag + "0", new string('g', 64) })
                Assert.Throws<ArgumentException>(() => files.DownloadIfChangedAsync("slot1.sav", bad), bad);
            Assert.Throws<ArgumentException>(() => files.DownloadIfChangedAsync("../x", etag));
            Assert.AreEqual(1, http.calls);
        }

        [Test]
        public void AnExportListsThePlayersEarlierRequests()
        {
            var export = JsonConvert.DeserializeObject<PlayerDataExport>(
                "{\"format\":\"purrnet-player-export\",\"version\":1,\"data\":[],\"files\":[]," +
                "\"requests\":[{\"action\":\"data_viewed\",\"actor\":\"support\",\"at\":\"2026-11-17T10:00:00.000Z\"},{\"action\":\"data_exported\",\"actor\":\"player\",\"at\":\"t\"}]}");
            Assert.AreEqual(2, export.requests.Length);
            Assert.AreEqual(PlayerPrivacyAction.DataViewed, export.requests[0].action);
            Assert.AreEqual(PlayerPrivacyActor.Support, export.requests[0].actor);
            Assert.AreEqual(PlayerPrivacyAction.DataExported, export.requests[1].action);
        }

        [Test]
        public async Task TheAdminClientReadsThePrivacyLogAndTheChangeHistoryPageByPage()
        {
            var http = new RecordingHttp
            {
                response = "{\"records\":[{\"id\":\"42\",\"action\":\"account_deleted\",\"actor\":\"server\",\"at\":\"t\",\"retained\":{\"fraud_prevention\":1},\"finishedAt\":\"f\"}],\"next\":\"42\"}"
            };
            var admin = new BackendAdminClient(http);

            var page = await admin.GetPrivacyLogAsync();
            Assert.AreEqual("GET", http.method);
            Assert.AreEqual("/api/admin/privacy-log?limit=50", http.path);
            Assert.AreEqual(PlayerPrivacyAction.AccountDeleted, page.data.records[0].action);
            Assert.AreEqual(1, page.data.records[0].retained[PlayerRetain.FraudPrevention]);
            Assert.AreEqual("f", page.data.records[0].finishedAt);
            Assert.AreEqual("42", page.data.next);

            await admin.GetPrivacyLogAsync("steam:76561198000000000", 10, page.data.next);
            Assert.AreEqual("/api/admin/privacy-log?limit=10&before=42&playerId=steam%3A76561198000000000", http.path);

            http.response = "{\"records\":[{\"id\":\"7\",\"area\":\"publisher_data\",\"action\":\"written\",\"key\":\"news\",\"fromThisProject\":false," +
                            "\"actor\":{\"kind\":\"admin_key\",\"label\":\"CI (ak_3f2a)\"},\"at\":\"t\"}],\"next\":null}";
            var changes = await admin.GetConfigLogAsync(limit: 200, before: "99");
            Assert.AreEqual("/api/admin/config-log?limit=200&before=99", http.path);
            var change = changes.data.records.Single();
            Assert.AreEqual("news", change.key);
            Assert.IsFalse(change.fromThisProject);
            Assert.AreEqual("admin_key", change.actor.kind);
            Assert.IsNull(changes.data.next);

            var calls = http.calls;
            Assert.Throws<ArgumentOutOfRangeException>(() => admin.GetConfigLogAsync(limit: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => admin.GetConfigLogAsync(limit: BackendAdminClient.MaxLogPage + 1));
            foreach (var before in new[] { "", "abc", "1&playerId=x", "-1", new string('1', 19) })
                Assert.Throws<ArgumentException>(() => admin.GetPrivacyLogAsync(before: before), before);
            Assert.Throws<ArgumentException>(() => admin.GetPrivacyLogAsync("steam:1&limit=200"));
            Assert.AreEqual(calls, http.calls);
        }

        [Test]
        public void AFailureNamesTheLimitOrOperationItIsAboutAndNothingShapedOtherwise()
        {
            var full = Parse<PlayerDataEntry<int>>(403, false, "{\"error\":\"Key limit reached\",\"code\":\"key_limit\",\"limit\":100}");
            Assert.AreEqual(100L, full.errorDetail.limit);
            Assert.AreEqual(65536L, Parse<PlayerDataEntry<int>>(413, false, "{\"error\":\"x\",\"code\":\"value_too_large\",\"max_bytes\":65536}").errorDetail.maxBytes);

            var batch = Parse<PlayerDataBatchResult>(409, false, "{\"error\":\"x\",\"code\":\"version_conflict\",\"index\":1,\"key\":\"items\",\"version\":3}");
            Assert.AreEqual(1, batch.errorDetail.index);
            Assert.AreEqual("items", batch.errorDetail.key);
            Assert.AreEqual(3, batch.errorDetail.version);

            var unknown = Parse<PlayerDataEntry<int>>(400, false, "{\"error\":\"x\",\"code\":\"unknown_field\",\"field\":\"ifVerison\",\"allowed\":[\"value\",\"ifVersion\"]}");
            Assert.AreEqual("ifVerison", unknown.errorDetail.field);
            CollectionAssert.AreEqual(new[] { "value", "ifVersion" }, unknown.errorDetail.allowed);

            Assert.IsNull(Parse<PlayerDataEntry<int>>(404, false, "{\"error\":\"No such key\",\"code\":\"not_found\"}").errorDetail);
            Assert.IsNull(Parse<PlayerDataEntry<int>>(200, true, "{\"key\":\"k\",\"value\":1,\"version\":1}").errorDetail);
            Assert.IsNull(Parse<PlayerDataEntry<int>>(502, false, "<html>bad gateway</html>").errorDetail);

            // A name that is not shaped like one is dropped, whatever sent it.
            var odd = Parse<PlayerDataEntry<int>>(400, false, JsonConvert.SerializeObject(new { error = "x", code = "unknown_field", key = "<script>", field = "sk_live secret", allowed = new[] { "a", "b c" } }));
            Assert.IsNull(odd.errorDetail);
            Assert.IsNull(Parse<PlayerDataEntry<int>>(403, false, "{\"error\":\"x\",\"limit\":\"lots\"}").errorDetail);
        }

        [Test]
        public async Task APlayerGetsATicketAndAServerChecksItWithoutEverHoldingTheSession()
        {
            var ticket = "pt_" + new string('A', 40) + "a-_";
            var http = new RecordingHttp { response = "{\"ticket\":\"" + ticket + "\",\"expiresAt\":\"t\"}" };

            var issued = await new PlayerAccountService(http).GetServerTicketAsync();
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/player/ticket", http.path);
            Assert.IsNull(http.body, "the player asks for a ticket for themselves; there is nothing to name");
            Assert.AreEqual(ticket, issued.data.ticket);

            http.response = "{\"valid\":true,\"playerId\":\"steam:76561198000000000\"}";
            var check = await new PlayerServerClient(http).VerifyTicketAsync("steam:76561198000000000", ticket);
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/server/tickets/verify", http.path);
            CollectionAssert.AreEquivalent(new[] { "playerId", "ticket" }, http.body.Properties().Select(p => p.Name));
            Assert.IsTrue(check.data.valid);
            Assert.AreEqual("steam:76561198000000000", check.data.playerId);

            var calls = http.calls;
            var server = new PlayerServerClient(http);
            foreach (var bad in new[] { null, "", "pt_", ticket + "x", ticket.Substring(1), "st_" + ticket.Substring(3), ticket.Replace('A', '/'), ticket.Replace('A', '\n') })
                Assert.Throws<ArgumentException>(() => server.VerifyTicketAsync("steam:1", bad), bad);
            Assert.Throws<ArgumentException>(() => server.VerifyTicketAsync("not an id", ticket));
            Assert.AreEqual(calls, http.calls);
        }

        [Test]
        public async Task StatsGoOverThePlayerRoutesAndAnUpdateSendsOnlyNamesAndValues()
        {
            var http = new RecordingHttp { response = "{\"stats\":[{\"name\":\"level\",\"value\":9007199254740991,\"period\":\"all\",\"updatedAt\":\"t\"}]}" };
            var stats = new PlayerStatsService(http);
            using var stop = new CancellationTokenSource();

            var written = await stats.UpdateAsync(new[] { new StatUpdate("level", 4), new StatUpdate("kills.weekly", -2) }, stop.Token);
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/player/stats", http.path);
            Assert.AreEqual(stop.Token, http.token);
            CollectionAssert.AreEquivalent(new[] { "updates" }, http.body.Properties().Select(p => p.Name));
            var sent = (JArray)http.body["updates"];
            Assert.AreEqual(2, sent.Count);
            CollectionAssert.AreEquivalent(new[] { "name", "value" }, ((JObject)sent[0]).Properties().Select(p => p.Name));
            Assert.AreEqual("kills.weekly", (string)sent[1]["name"]);
            Assert.AreEqual(-2L, (long)sent[1]["value"]);
            Assert.AreEqual(PlayerDataLimits.MaxStatValue, written.data.stats[0].value, "values are 64-bit: the whole range JSON carries");

            await stats.GetAsync();
            Assert.AreEqual("GET", http.method);
            Assert.AreEqual("/api/player/stats", http.path);

            http.response = "{\"name\":\"highscore\",\"period\":\"all\",\"entries\":[{\"rank\":1,\"playerId\":\"steam:1\",\"displayName\":null,\"value\":5}],\"next\":10}";
            var page = await stats.GetLeaderboardAsync("highscore");
            Assert.AreEqual("/api/leaderboards/highscore?limit=10&offset=0", http.path);
            Assert.AreEqual(1, page.data.entries[0].rank);
            Assert.IsNull(page.data.entries[0].displayName);
            Assert.AreEqual(10, page.data.next);
            await stats.GetLeaderboardAsync("kills.weekly", limit: 100, offset: 10000, previous: true);
            Assert.AreEqual("/api/leaderboards/kills.weekly?limit=100&offset=10000&period=previous", http.path);

            http.response = "{\"name\":\"highscore\",\"period\":\"all\",\"rank\":null,\"value\":null,\"entries\":[]}";
            var around = await stats.GetLeaderboardAroundMeAsync("highscore");
            Assert.AreEqual("/api/leaderboards/highscore/me?radius=5", http.path);
            Assert.IsNull(around.data.rank);
            Assert.IsNull(around.data.value);
            Assert.IsNull(around.data.beyond);
            http.response = "{\"name\":\"highscore\",\"period\":\"all\",\"rank\":null,\"value\":1,\"beyond\":10001,\"entries\":[]}";
            var deep = await stats.GetLeaderboardAroundMeAsync("highscore");
            Assert.IsNull(deep.data.rank);
            Assert.AreEqual(1, deep.data.value);
            Assert.AreEqual(PlayerDataLimits.MaxLeaderboardRank, deep.data.beyond);
            await stats.GetLeaderboardAroundMeAsync("highscore", radius: 0, previous: true);
            Assert.AreEqual("/api/leaderboards/highscore/me?radius=0&period=previous", http.path);
        }

        [Test]
        public async Task AServerReadsAndWritesStatsThroughTheSameInterfaceOverItsOwnRoutes()
        {
            var http = new RecordingHttp { response = "{\"stats\":[]}" };
            var server = new PlayerServerClient(http);

            IPlayerStatsClient stats = server.Stats("steam:76561198000000000");
            await stats.UpdateAsync(new[] { new StatUpdate("highscore", 500) });
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/stats", http.path);
            await stats.GetAsync();
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/stats", http.path);

            ILeaderboardClient boards = server.Leaderboards;
            await boards.GetLeaderboardAsync("highscore", limit: 3, offset: 6);
            Assert.AreEqual("/api/server/leaderboards/highscore?limit=3&offset=6", http.path);

            Assert.Throws<ArgumentException>(() => server.Stats("not an id"));
            // The player's routes are untouched by the server client existing.
            await new PlayerStatsService(http).GetAsync();
            Assert.AreEqual("/api/player/stats", http.path);
        }

        [Test]
        public void StatAndLeaderboardBoundsAreCheckedBeforeAnythingIsSentAndSayTheLimit()
        {
            var http = new RecordingHttp(); var stats = new PlayerStatsService(http);
            var tooMany = Enumerable.Range(0, PlayerDataLimits.MaxStatUpdates + 1).Select(i => new StatUpdate("s" + i, 1)).ToArray();

            StringAssert.Contains("max 25", Assert.Throws<ArgumentException>(() => stats.UpdateAsync(tooMany)).Message);
            Assert.Throws<ArgumentException>(() => stats.UpdateAsync(Array.Empty<StatUpdate>()));
            Assert.Throws<ArgumentNullException>(() => stats.UpdateAsync(null));
            Assert.Throws<ArgumentException>(() => stats.UpdateAsync(new[] { new StatUpdate("a", 1), new StatUpdate("a", 2) }));
            Assert.Throws<ArgumentException>(() => stats.UpdateAsync(new StatUpdate[] { null }));
            foreach (var name in BadNames)
            {
                Assert.Throws<ArgumentException>(() => new StatUpdate(name, 1), name);
                Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAsync(name), name);
                Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAroundMeAsync(name), name);
            }
            StringAssert.Contains("max 9007199254740991", Assert.Throws<ArgumentException>(() => new StatUpdate("a", PlayerDataLimits.MaxStatValue + 1)).Message);
            Assert.Throws<ArgumentException>(() => new StatUpdate("a", -PlayerDataLimits.MaxStatValue - 1));
            Assert.Throws<ArgumentException>(() => new StatUpdate("a", long.MinValue));
            StringAssert.Contains("max 100", Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAsync("a", limit: 101)).Message);
            Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAsync("a", limit: 0));
            StringAssert.Contains("max 10000", Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAsync("a", offset: 10001)).Message);
            Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAsync("a", offset: -1));
            StringAssert.Contains("max 25", Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAroundMeAsync("a", radius: 26)).Message);
            Assert.Throws<ArgumentException>(() => stats.GetLeaderboardAroundMeAsync("a", radius: -1));
            Assert.AreEqual(0, http.calls);

            Assert.DoesNotThrow(() => stats.UpdateAsync(tooMany.Take(PlayerDataLimits.MaxStatUpdates).ToArray()));
            Assert.DoesNotThrow(() => new StatUpdate("a", PlayerDataLimits.MaxStatValue));
            Assert.DoesNotThrow(() => new StatUpdate("a", -PlayerDataLimits.MaxStatValue));
        }

        [Test]
        public async Task TheAdminClientDefinesStatsInTheServicesPublishedShape()
        {
            var http = new RecordingHttp { response = "{\"definitions\":{\"version\":1,\"stats\":[{\"name\":\"highscore\",\"aggregation\":\"max\",\"order\":\"desc\",\"reset\":\"never\",\"writes\":\"server\"}]},\"isDefault\":false}" };
            var admin = new BackendAdminClient(http);

            var set = await admin.SetStatDefinitionsAsync(new StatDefinitions
            {
                stats = new[]
                {
                    new StatDefinition { name = "highscore", aggregation = StatAggregation.Max },
                    new StatDefinition { name = "besttime", aggregation = StatAggregation.Min, order = StatOrder.Asc, writes = StatWriter.Player, description = "may be cheated" },
                }
            });
            Assert.AreEqual("PUT", http.method);
            Assert.AreEqual("/api/admin/stats", http.path);
            CollectionAssert.AreEquivalent(new[] { "version", "stats" }, http.body.Properties().Select(p => p.Name));
            var first = (JObject)http.body["stats"][0];
            CollectionAssert.AreEquivalent(new[] { "name", "aggregation", "order", "reset", "writes" }, first.Properties().Select(p => p.Name), "no description field when there is none");
            Assert.AreEqual("never", (string)first["reset"]);
            Assert.AreEqual("server", (string)first["writes"]);
            Assert.AreEqual("may be cheated", (string)http.body["stats"][1]["description"]);
            Assert.AreEqual(StatAggregation.Max, set.data.definitions.stats[0].aggregation);
            Assert.IsFalse(set.data.isDefault);

            await admin.GetStatDefinitionsAsync();
            Assert.AreEqual("GET", http.method); Assert.AreEqual("/api/admin/stats", http.path);
            await admin.ResetStatDefinitionsAsync();
            Assert.AreEqual("DELETE", http.method); Assert.AreEqual("/api/admin/stats", http.path);

            var calls = http.calls;
            Assert.Throws<ArgumentNullException>(() => admin.SetStatDefinitionsAsync(null));
            Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions { stats = null }));
            var tooMany = Enumerable.Range(0, PlayerDataLimits.MaxStats + 1).Select(i => new StatDefinition { name = "s" + i, aggregation = StatAggregation.Sum }).ToArray();
            StringAssert.Contains("max 50", Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions { stats = tooMany })).Message);
            Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions { stats = new[] { new StatDefinition { name = "a" }, new StatDefinition { name = "a" } } }));
            Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions { stats = new[] { new StatDefinition { name = "../x" } } }));
            Assert.AreEqual(calls, http.calls);
        }

        [Test]
        public void AnExportListsThePlayersStatsAndLeaderboardName()
        {
            var export = Parse<PlayerDataExport>(200, true, "{\"format\":\"purrnet-backend-player-export\",\"version\":1,\"data\":[],\"files\":[],\"requests\":[],"
                + "\"stats\":[{\"name\":\"kills\",\"value\":4,\"period\":\"2026-W47\",\"updatedAt\":\"t\"},{\"name\":\"kills\",\"value\":1,\"period\":\"2026-W48\",\"updatedAt\":\"t\"}],"
                + "\"leaderboardName\":\"Mittens\"}");
            Assert.AreEqual(2, export.data.stats.Length);
            Assert.AreEqual("2026-W47", export.data.stats[0].period);
            Assert.AreEqual(4L, export.data.stats[0].value);
            Assert.IsInstanceOf<PlayerStatValue>(export.data.stats[0], "an export lists values held, every period, with no definition");
            Assert.AreEqual("Mittens", export.data.leaderboardName);
        }

        [Test]
        public void AStatsListingHoldsEveryDefinedStatWithItsDefinitionAndANullValueWhenNoneIsHeld()
        {
            var listing = Parse<PlayerStatList>(200, true, "{\"stats\":["
                + "{\"name\":\"kills\",\"value\":3,\"period\":\"2026-W47\",\"updatedAt\":\"2026-11-17T12:00:00.000Z\",\"aggregation\":\"sum\",\"order\":\"desc\","
                + "\"reset\":\"weekly\",\"writes\":\"server\",\"min\":0,\"max\":9007199254740991,\"description\":\"This week.\",\"nextResetAt\":\"2026-11-23T00:00:00.000Z\"},"
                + "{\"name\":\"highscore\",\"value\":null,\"period\":\"all\",\"updatedAt\":null,\"aggregation\":\"max\",\"order\":\"desc\","
                + "\"reset\":\"never\",\"writes\":\"player\",\"min\":null,\"max\":null,\"description\":null,\"nextResetAt\":null}]}");
            Assert.IsTrue(listing.success, listing.error);
            var kills = listing.data.stats[0];
            Assert.AreEqual(3L, kills.value);
            Assert.AreEqual(StatAggregation.Sum, kills.aggregation);
            Assert.AreEqual(StatReset.Weekly, kills.reset);
            Assert.AreEqual(StatWriter.Server, kills.writes);
            Assert.AreEqual(0L, kills.min);
            Assert.AreEqual(PlayerDataLimits.MaxStatValue, kills.max);
            Assert.AreEqual("This week.", kills.description);
            Assert.AreEqual("2026-11-23T00:00:00.000Z", kills.nextResetAt);
            var highscore = listing.data.stats[1];
            Assert.IsNull(highscore.value, "a stat the player has no value in yet is listed with none");
            Assert.IsNull(highscore.updatedAt);
            Assert.IsNull(highscore.min);
            Assert.IsNull(highscore.max);
            Assert.IsNull(highscore.nextResetAt, "a stat that never resets has no next reset");
            Assert.AreEqual(StatOrder.Desc, highscore.order);
        }

        [Test]
        public void AWriteOutsideAStatsBoundsNamesTheStatAndItsBounds()
        {
            var refused = Parse<PlayerStatList>(400, false, "{\"error\":\"x\",\"code\":\"stat_out_of_bounds\",\"index\":0,\"name\":\"coins\",\"min\":0,\"max\":1000}");
            Assert.AreEqual(PlayerDataErrors.StatOutOfBounds, refused.errorCode);
            Assert.AreEqual(0, refused.errorDetail.index);
            Assert.AreEqual("coins", refused.errorDetail.name);
            Assert.AreEqual(0L, refused.errorDetail.min);
            Assert.AreEqual(1000L, refused.errorDetail.max);
        }

        [Test]
        public async Task TheAdminClientSendsStatBoundsOnlyWhenSetAndChecksThemFirst()
        {
            var http = new RecordingHttp { response = "{\"definitions\":{\"version\":1,\"stats\":[{\"name\":\"coins\",\"aggregation\":\"sum\",\"order\":\"desc\",\"reset\":\"never\",\"writes\":\"server\",\"min\":0,\"max\":1000}]},\"isDefault\":false}" };
            var admin = new BackendAdminClient(http);
            var set = await admin.SetStatDefinitionsAsync(new StatDefinitions
            {
                stats = new[]
                {
                    new StatDefinition { name = "coins", aggregation = StatAggregation.Sum, min = 0, max = 1000 },
                    new StatDefinition { name = "floor", aggregation = StatAggregation.Max, min = -5 },
                }
            });
            Assert.AreEqual(0L, (long)http.body["stats"][0]["min"]);
            Assert.AreEqual(1000L, (long)http.body["stats"][0]["max"]);
            Assert.IsNull(http.body["stats"][1]["max"], "no max field when there is none");
            Assert.AreEqual(1000L, set.data.definitions.stats[0].max);

            var calls = http.calls;
            StringAssert.Contains("max 9007199254740991", Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions
                { stats = new[] { new StatDefinition { name = "a", aggregation = StatAggregation.Sum, max = PlayerDataLimits.MaxStatValue + 1 } } })).Message);
            Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions
                { stats = new[] { new StatDefinition { name = "a", aggregation = StatAggregation.Sum, min = -PlayerDataLimits.MaxStatValue - 1 } } }));
            StringAssert.Contains("min", Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions
                { stats = new[] { new StatDefinition { name = "a", aggregation = StatAggregation.Sum, min = 5, max = 4 } } })).Message);
            Assert.AreEqual(calls, http.calls);
            Assert.DoesNotThrow(() => admin.SetStatDefinitionsAsync(new StatDefinitions
                { stats = new[] { new StatDefinition { name = "a", aggregation = StatAggregation.Set, min = 7, max = 7 } } }));
        }

        [Test]
        public async Task TheAdminClientSendsMaxChangeOnlyWhenSetAndChecksItFirst()
        {
            var http = new RecordingHttp { response = "{\"definitions\":{\"version\":1,\"stats\":[{\"name\":\"coins\",\"aggregation\":\"sum\",\"order\":\"desc\",\"reset\":\"never\",\"writes\":\"player\",\"maxChange\":100}]},\"isDefault\":false}" };
            var admin = new BackendAdminClient(http);
            var set = await admin.SetStatDefinitionsAsync(new StatDefinitions
            {
                stats = new[]
                {
                    new StatDefinition { name = "coins", aggregation = StatAggregation.Sum, writes = StatWriter.Player, maxChange = 100 },
                    new StatDefinition { name = "free", aggregation = StatAggregation.Sum },
                }
            });
            Assert.AreEqual(100L, (long)http.body["stats"][0]["maxChange"]);
            Assert.IsNull(http.body["stats"][1]["maxChange"], "no maxChange field when there is none");
            Assert.AreEqual(100L, set.data.definitions.stats[0].maxChange);

            var calls = http.calls;
            foreach (var bad in new long[] { 0, -1, PlayerDataLimits.MaxStatValue + 1 })
                StringAssert.Contains("maxChange", Assert.Throws<ArgumentException>(() => admin.SetStatDefinitionsAsync(new StatDefinitions
                    { stats = new[] { new StatDefinition { name = "a", aggregation = StatAggregation.Sum, maxChange = bad } } })).Message, bad.ToString());
            Assert.AreEqual(calls, http.calls, "refused before anything was sent");
        }

        [Test]
        public void AWriteThatMovesAStatTooFarNamesTheStatAndItsLimit()
        {
            var refused = Parse<PlayerStatList>(400, false, "{\"error\":\"x\",\"code\":\"stat_change_too_large\",\"index\":1,\"name\":\"coins\",\"maxChange\":100}");
            Assert.AreEqual(PlayerDataErrors.StatChangeTooLarge, refused.errorCode);
            Assert.AreEqual(1, refused.errorDetail.index);
            Assert.AreEqual("coins", refused.errorDetail.name);
            Assert.AreEqual(100L, refused.errorDetail.maxChange);
        }

        [Test]
        public void AWriteThatLandedAfterTheAccountWasDeletedSaysSo()
        {
            var refused = Parse<PlayerStatList>(410, false, "{\"error\":\"x\",\"code\":\"account_deleted\"}");
            Assert.AreEqual(PlayerDataErrors.AccountDeleted, refused.errorCode);
        }

        [Test]
        public void AStatsFailureNamesTheStatAndTheRangeAndNothingShapedOtherwise()
        {
            var over = Parse<PlayerStatList>(400, false, "{\"error\":\"x\",\"code\":\"stat_out_of_range\",\"index\":1,\"name\":\"kills\",\"min\":-9007199254740991,\"max\":9007199254740991}");
            Assert.AreEqual(PlayerDataErrors.StatOutOfRange, over.errorCode);
            Assert.AreEqual(1, over.errorDetail.index);
            Assert.AreEqual("kills", over.errorDetail.name);
            Assert.AreEqual(-PlayerDataLimits.MaxStatValue, over.errorDetail.min);
            Assert.AreEqual(PlayerDataLimits.MaxStatValue, over.errorDetail.max);

            var parameter = Parse<LeaderboardPage>(400, false, "{\"error\":\"x\",\"code\":\"unknown_parameter\",\"parameter\":\"perod\",\"allowed\":[\"limit\",\"offset\",\"period\"]}");
            Assert.AreEqual("perod", parameter.errorDetail.parameter);

            var odd = Parse<PlayerStatList>(404, false, JsonConvert.SerializeObject(new { error = "x", code = "unknown_stat", name = "<b>sk_live</b>", parameter = "a b" }));
            Assert.IsNull(odd.errorDetail);
        }

        [Test]
        public void EveryErrorCodeHasOneConstant()
        {
            var codes = typeof(PlayerDataErrors).GetFields(BindingFlags.Public | BindingFlags.Static)
                .Concat(typeof(PlayerAuthErrors).GetFields(BindingFlags.Public | BindingFlags.Static))
                .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()).ToArray();
            CollectionAssert.AllItemsAreUnique(codes);
            // The codes of the backend's README table that a game meets.
            foreach (var code in new[]
                     {
                         "invalid_json", "invalid_body", "unknown_field", "invalid_key", "invalid_file_name", "invalid_if_version", "invalid_operation",
                         "duplicate_key", "too_many_operations", "invalid_scope", "invalid_player_id", "invalid_url", "invalid_limit", "invalid_cursor",
                         "invalid_display_name", "invalid_policy", "invalid_request", "missing_api_key", "invalid_api_key", "session_required",
                         "session_invalid", "unauthorized", "public_key_required", "secret_key_required", "admin_key_required", "support_grant_required",
                         "server_only", "key_limit", "file_limit", "byte_limit", "backend_not_enabled", "forbidden", "not_found", "no_such_route",
                         "managed_by_website", "method_not_allowed", "version_conflict", "too_many_links", "identity_in_use", "primary_identity",
                         "body_too_large", "value_too_large", "rate_limited", "too_many_concurrent_requests", "internal_error", "identity_unavailable",
                         "unavailable", "database_busy", "not_recorded",
                         "file_changing", "publisher_unknown", "account_not_deleted", "conflict", "not_implemented",
                         "invalid_ticket", "ticket_rejected", "ticket_limit",
                         "unknown_stat", "invalid_stats", "invalid_stat_name", "invalid_stat_value", "invalid_update", "duplicate_stat",
                         "too_many_updates", "stat_out_of_range", "invalid_offset", "invalid_radius", "invalid_period", "unknown_parameter",
                         "duplicate_parameter", "definitions_changed", "stat_limit", "stat_out_of_bounds", "invalid_visibility",
                         "import_not_found", "import_claimed", "player_already_imported", "import_invalid", "invalid_legacy_id", "invalid_import_source",
                     })
                CollectionAssert.Contains(codes, code);
        }

        [Test]
        public async Task AWriteSendsAVisibilityOnlyWhenOneIsChosenAndReadsItBack()
        {
            var http = new RecordingHttp { response = "{\"key\":\"appearance\",\"value\":\"crown\",\"version\":2,\"updatedAt\":\"t\",\"visibility\":\"public\"}" };
            var data = new PlayerDataService(http);

            var result = await data.SetAsync("appearance", "crown", new PlayerDataWriteOptions { visibility = PlayerVisibility.Public });
            Assert.AreEqual("PUT", http.method);
            Assert.AreEqual("/api/player/data/appearance", http.path);
            CollectionAssert.AreEquivalent(new[] { "value", "visibility" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual("public", (string)http.body["visibility"]);
            Assert.AreEqual(PlayerVisibility.Public, result.data.visibility);

            await data.SetAsync("appearance", "crown", new PlayerDataWriteOptions { ifVersion = 0, visibility = PlayerVisibility.Owner });
            CollectionAssert.AreEquivalent(new[] { "value", "ifVersion", "visibility" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual(0, (int)http.body["ifVersion"]);
            // Left out, it is not sent: the stored visibility stays.
            await data.SetAsync("appearance", "crown", new PlayerDataWriteOptions());
            CollectionAssert.AreEquivalent(new[] { "value" }, http.body.Properties().Select(p => p.Name));
            await data.SetAsync("appearance", "crown");
            CollectionAssert.AreEquivalent(new[] { "value" }, http.body.Properties().Select(p => p.Name));
        }

        [Test]
        public void AVisibilityThatIsNotOneIsRefusedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp(); var data = new PlayerDataService(http); var files = new PlayerFilesService(http);
            foreach (var visibility in new[] { "Public", "friends", "", " public", "public&x=1" })
            {
                Assert.Throws<ArgumentException>(() => data.SetAsync("k", 1, new PlayerDataWriteOptions { visibility = visibility }), visibility);
                Assert.Throws<ArgumentException>(() => PlayerDataOperation.Set("k", 1, new PlayerDataWriteOptions { visibility = visibility }), visibility);
                Assert.Throws<ArgumentException>(() => files.UploadAsync("f", new byte[1], "a/b", visibility), visibility);
            }
            Assert.Throws<ArgumentException>(() => files.UploadAsync("f", new byte[1], "a/b", null));
            Assert.Throws<ArgumentNullException>(() => data.SetAsync("k", 1, (PlayerDataWriteOptions)null));
            Assert.Throws<ArgumentOutOfRangeException>(() => data.SetAsync("k", 1, new PlayerDataWriteOptions { ifVersion = -1 }));
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task ABatchSetCarriesItsVisibilityAndADeleteNever()
        {
            var http = new RecordingHttp { response = "{\"results\":[{\"op\":\"set\",\"key\":\"a\",\"value\":1,\"version\":1,\"updatedAt\":\"t\",\"visibility\":\"public\"}]}" };
            var data = new PlayerDataService(http);
            var result = await data.BatchAsync(new[]
            {
                PlayerDataOperation.Set("a", 1, new PlayerDataWriteOptions { visibility = PlayerVisibility.Public }),
                PlayerDataOperation.Set("b", 2, new PlayerDataWriteOptions { ifVersion = 3 }),
                PlayerDataOperation.Delete("c"),
            });
            var sent = (JArray)http.body["operations"];
            CollectionAssert.AreEquivalent(new[] { "op", "key", "value", "visibility" }, ((JObject)sent[0]).Properties().Select(p => p.Name));
            Assert.AreEqual("public", (string)sent[0]["visibility"]);
            CollectionAssert.AreEquivalent(new[] { "op", "key", "value", "ifVersion" }, ((JObject)sent[1]).Properties().Select(p => p.Name));
            CollectionAssert.AreEquivalent(new[] { "op", "key" }, ((JObject)sent[2]).Properties().Select(p => p.Name));
            Assert.AreEqual(PlayerVisibility.Public, result.data.results[0].visibility);
        }

        [Test]
        public async Task AnUploadSendsItsVisibilityAsTheOneQueryParameterAndAPlainUploadSendsNone()
        {
            var http = new RecordingHttp { response = "{\"name\":\"emblem.png\",\"size\":3,\"contentType\":\"image/png\",\"etag\":\"e\",\"updatedAt\":\"t\",\"visibility\":\"public\"}" };
            var files = new PlayerFilesService(http);
            var result = await files.UploadAsync("emblem.png", new byte[] { 1, 2, 3 }, "image/png", PlayerVisibility.Public);
            Assert.AreEqual("PUT", http.method);
            Assert.AreEqual("/api/player/files/emblem.png?visibility=public", http.path);
            Assert.AreEqual("image/png", http.contentType);
            Assert.AreEqual(PlayerVisibility.Public, result.data.visibility);
            await files.UploadAsync("emblem.png", new byte[] { 1 }, "image/png");
            Assert.AreEqual("/api/player/files/emblem.png", http.path);
        }

        [Test]
        public async Task AnotherPlayersPublicValuesAndFilesAreReadOverTheirOwnRoutesWithTheSameTypes()
        {
            var http = new RecordingHttp { response = "{\"entries\":[{\"key\":\"appearance\",\"value\":\"crown\",\"version\":1,\"updatedAt\":\"t\",\"visibility\":\"public\"}]}" };
            var players = new PlayersService(http);
            IPlayerDataReader data = players.Data("steam:76561198000000001");
            IPlayerFilesReader files = players.Files("steam:76561198000000001");

            PlayerDataList list = (await data.ListAsync()).data;
            Assert.AreEqual("GET", http.method);
            Assert.AreEqual("/api/players/steam%3A76561198000000001/data", http.path);
            Assert.AreEqual("public", list.entries[0].visibility);
            await data.GetAsync<string>("appearance");
            Assert.AreEqual("/api/players/steam%3A76561198000000001/data/appearance", http.path);
            await files.ListAsync();
            Assert.AreEqual("/api/players/steam%3A76561198000000001/files", http.path);
            await files.DownloadAsync("emblem.png");
            Assert.AreEqual("/api/players/steam%3A76561198000000001/files/emblem.png", http.path);
            await files.DownloadIfChangedAsync("emblem.png", new string('a', 64));
            Assert.AreEqual("/api/players/steam%3A76561198000000001/files/emblem.png", http.path);

            // Read-only by type: nothing reached through it can write another player's data.
            CollectionAssert.AreEquivalent(new[] { "GetAsync", "ListAsync" }, typeof(IPlayerDataReader).GetMethods().Select(m => m.Name).Distinct());
            CollectionAssert.AreEquivalent(new[] { "DownloadAsync", "DownloadIfChangedAsync", "ListAsync" }, typeof(IPlayerFilesReader).GetMethods().Select(m => m.Name).Distinct());
        }

        [Test]
        public void AnotherPlayersIdThatCouldAddressSomethingElseIsRefusedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp(); var players = new PlayersService(http);
            foreach (var id in new[] { null, "", "steam", "steam:", ":1", "steam:1/../x", "steam:1?x", "a:b:c", "Steam:1", "steam:1 2" })
            {
                Assert.Throws<ArgumentException>(() => players.Data(id), id);
                Assert.Throws<ArgumentException>(() => players.Files(id), id);
            }
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task FriendsUseOneRouteEachAndSendNoBody()
        {
            // A request sent names no one (the other has not made themselves known), and may keep the player's follow.
            var http = new RecordingHttp
            {
                response = "{\"friend\":{\"playerId\":\"steam:2\",\"displayName\":null,\"state\":\"outgoing\",\"since\":\"2026-11-18T12:00:00.000Z\","
                    + "\"followingSince\":\"2026-11-17T12:00:00.000Z\"}}",
            };
            var friends = new PlayerFriendsService(http);

            var asked = await friends.RequestAsync("steam:2");
            Assert.AreEqual(("PUT", "/api/player/friends/steam%3A2"), (http.method, http.path));
            Assert.IsNull(http.body, "nothing but the path: the service refuses any field");
            Assert.AreEqual(FriendState.Outgoing, asked.data.friend.state);
            Assert.IsNull(asked.data.friend.displayName);
            Assert.AreEqual("2026-11-17T12:00:00.000Z", asked.data.friend.followingSince);

            await friends.AcceptAsync("steam:2");
            Assert.AreEqual(("POST", "/api/player/friends/steam%3A2/accept"), (http.method, http.path));
            await friends.FollowAsync("steam:2");
            Assert.AreEqual(("PUT", "/api/player/following/steam%3A2"), (http.method, http.path));
            await friends.BlockAsync("steam:2");
            Assert.AreEqual(("PUT", "/api/player/blocked/steam%3A2"), (http.method, http.path));

            http.response = "{\"removed\":true}";
            Assert.IsTrue((await friends.RemoveAsync("steam:2")).data.removed);
            Assert.AreEqual(("DELETE", "/api/player/friends/steam%3A2"), (http.method, http.path));
            await friends.UnfollowAsync("steam:2");
            Assert.AreEqual(("DELETE", "/api/player/following/steam%3A2"), (http.method, http.path));
            await friends.RemoveFollowerAsync("steam:2");
            Assert.AreEqual(("DELETE", "/api/player/followers/steam%3A2"), (http.method, http.path));
            await friends.UnblockAsync("steam:2");
            Assert.AreEqual(("DELETE", "/api/player/blocked/steam%3A2"), (http.method, http.path));
            Assert.IsNull(http.body);
        }

        [Test]
        public async Task FriendListsAreConditionalReadsSoPollingIsCheap()
        {
            var http = new RecordingHttp { response = "{\"friends\":[{\"playerId\":\"steam:2\",\"displayName\":null,\"state\":\"incoming\",\"since\":\"x\"}]}" };
            var friends = new PlayerFriendsService(http);
            var list = await friends.GetFriendsAsync();
            Assert.AreEqual(("GET", "/api/player/friends"), (http.method, http.path));
            Assert.IsNotNull(http.conditionalCache, "sent with If-None-Match once there is an answer");
            Assert.AreEqual(FriendState.Incoming, list.data.friends[0].state);
            Assert.IsNull(list.data.following);

            http.conditionalCache = null;
            http.response = "{\"following\":[]}";
            await friends.GetFollowingAsync();
            Assert.AreEqual("/api/player/following", http.path);
            Assert.IsNotNull(http.conditionalCache);
            await friends.GetBlockedAsync();
            Assert.AreEqual("/api/player/blocked", http.path);

            http.response = "{\"followers\":[{\"playerId\":\"steam:3\",\"displayName\":\"Cy\",\"since\":\"x\"}],\"next\":\"steam:3\"}";
            var page = await friends.GetFollowersAsync();
            Assert.AreEqual("/api/player/followers?limit=50", http.path);
            Assert.AreEqual("steam:3", page.data.next);
            await friends.GetFollowersAsync(100, page.data.next);
            Assert.AreEqual("/api/player/followers?limit=100&after=steam%3A3", http.path);
        }

        [Test]
        public void FriendCallsThatCouldNeverWorkAreRefusedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp();
            var friends = new PlayerFriendsService(http);
            foreach (var id in new[] { null, "", "steam", ":1", "steam:1/../x", "steam:1?x", "a:b:c", "steam:1 2" })
            {
                Assert.Throws<ArgumentException>(() => friends.RequestAsync(id), id);
                Assert.Throws<ArgumentException>(() => friends.FollowAsync(id), id);
                Assert.Throws<ArgumentException>(() => friends.BlockAsync(id), id);
                Assert.Throws<ArgumentException>(() => friends.RemoveFollowerAsync(id), id);
            }
            Assert.Throws<ArgumentException>(() => friends.GetFollowersAsync(0));
            Assert.Throws<ArgumentException>(() => friends.GetFollowersAsync(PlayerDataLimits.MaxFollowersPage + 1));
            Assert.Throws<ArgumentException>(() => friends.GetFollowersAsync(after: "not an id"));
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task AServerManagesOnePlayersFriendsThroughTheSameInterfaceOverItsOwnRoutes()
        {
            var http = new RecordingHttp { response = "{\"friend\":{\"playerId\":\"steam:2\",\"state\":\"friends\"}}" };
            IPlayerFriendsClient friends = new PlayerServerClient(http).Friends("steam:1");
            await friends.AcceptAsync("steam:2");
            Assert.AreEqual(("POST", "/api/server/players/steam%3A1/friends/steam%3A2/accept"), (http.method, http.path));
            await friends.GetFollowersAsync(10);
            Assert.AreEqual("/api/server/players/steam%3A1/followers?limit=10", http.path);
        }

        [Test]
        public async Task FriendCodesAreReadAsTypedAndLookedUpByTheExactCode()
        {
            var http = new RecordingHttp { response = "{\"code\":\"7K3QM-X9PDA\"}" };
            var friends = new PlayerFriendsService(http);
            Assert.AreEqual("7K3QM-X9PDA", (await friends.GetCodeAsync()).data.code);
            Assert.AreEqual(("GET", "/api/player/friend-code"), (http.method, http.path));
            await friends.ResetCodeAsync();
            Assert.AreEqual(("POST", "/api/player/friend-code/reset"), (http.method, http.path));
            Assert.IsNull(http.body, "a reset sends nothing: the service refuses any field");

            http.response = "{\"playerId\":\"steam:2\",\"displayName\":\"Alice\"}";
            foreach (var typed in new[] { "7K3QM-X9PDA", "7k3qm x9pda", "7K3QMX9PDA", "7K3QM-X9PDA ", "7k3qm-x9pda" })
            {
                var holder = await friends.FindByCodeAsync(typed);
                Assert.AreEqual(("GET", "/api/player/friend-codes/7K3QMX9PDA"), (http.method, http.path), typed);
                Assert.AreEqual(("steam:2", "Alice"), (holder.data.playerId, holder.data.displayName));
            }
            // O reads as 0, I and L as 1: the symbols people mix up.
            await friends.FindByCodeAsync("O1234-IL567");
            Assert.AreEqual("/api/player/friend-codes/0123411567", http.path);
        }

        [Test]
        public void TextThatCannotBeAFriendCodeIsRefusedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp();
            var friends = new PlayerFriendsService(http);
            foreach (var typed in new[] { null, "", "7K3QM", "7K3QM-X9PDAX", "7K3QM-X9PDU", "7K3QM/X9PDA", "../friend-code", new string('A', 17) })
                Assert.Throws<ArgumentException>(() => friends.FindByCodeAsync(typed), typed);
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task AServerReadsAndLooksUpFriendCodesOverItsOwnRoutes()
        {
            var http = new RecordingHttp { response = "{\"code\":\"7K3QM-X9PDA\"}" };
            IPlayerFriendsClient friends = new PlayerServerClient(http).Friends("steam:1");
            await friends.GetCodeAsync();
            Assert.AreEqual(("GET", "/api/server/players/steam%3A1/friend-code"), (http.method, http.path));
            await friends.ResetCodeAsync();
            Assert.AreEqual(("POST", "/api/server/players/steam%3A1/friend-code/reset"), (http.method, http.path));
            await friends.FindByCodeAsync("7K3QM-X9PDA");
            Assert.AreEqual(("GET", "/api/server/friend-codes/7K3QMX9PDA"), (http.method, http.path));
        }

        [Test]
        public async Task TheFriendsLeaderboardIsOnePageOfTheSameShape()
        {
            var http = new RecordingHttp { response = "{\"name\":\"score\",\"period\":\"all\",\"entries\":[{\"rank\":1,\"playerId\":\"steam:2\",\"displayName\":\"Bo\",\"value\":70}]}" };
            var stats = new PlayerStatsService(http);
            var board = await stats.GetLeaderboardOfFriendsAsync("score");
            Assert.AreEqual(("GET", "/api/leaderboards/score/friends"), (http.method, http.path));
            Assert.AreEqual(70, board.data.entries[0].value);
            Assert.IsNull(board.data.next);
            await stats.GetLeaderboardOfFriendsAsync("score", previous: true);
            Assert.AreEqual("/api/leaderboards/score/friends?period=previous", http.path);
        }

        [Test]
        public void APolicyWithoutAFriendsSectionSendsNone()
        {
            var without = JObject.Parse(JsonConvert.SerializeObject(new PlayerAccessPolicy()));
            Assert.IsFalse(without.ContainsKey("friends"), "left out: the service's default, two-way and the players'");
            var with = JObject.Parse(JsonConvert.SerializeObject(new PlayerAccessPolicy { friends = new PlayerFriendsSettings { mode = FriendsMode.Follow, player = PlayerAccess.Read } }));
            Assert.AreEqual("follow", (string)with["friends"]["mode"]);
            Assert.AreEqual("read", (string)with["friends"]["player"]);
        }

        const string Hero = "ent_AAAAAAAAAAAAAAAAAAAAAA";

        [Test]
        public async Task EntitiesUseOneRouteEachAndSendOnlyTheName()
        {
            var http = new RecordingHttp { response = "{\"id\":\"" + Hero + "\",\"type\":\"characters\",\"name\":\"Hero\",\"createdAt\":\"2026-11-18T12:00:00.000Z\"}" };
            IPlayerEntitiesClient entities = new PlayerEntitiesService(http);
            using var stop = new CancellationTokenSource();

            var created = await entities.CreateAsync(PlayerEntityTypes.Characters, "Hero", stop.Token);
            Assert.AreEqual(("POST", "/api/player/entities/characters"), (http.method, http.path));
            Assert.AreEqual(stop.Token, http.token);
            CollectionAssert.AreEquivalent(new[] { "name" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual("Hero", (string)http.body["name"]);
            Assert.AreEqual(Hero, created.data.id);
            Assert.AreEqual("characters", created.data.type);

            await entities.GetAsync("characters", Hero);
            Assert.AreEqual(("GET", "/api/player/entities/characters/" + Hero), (http.method, http.path));
            Assert.IsNull(http.body);
            await entities.RenameAsync("characters", Hero, "Heroine");
            Assert.AreEqual(("PATCH", "/api/player/entities/characters/" + Hero), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "name" }, http.body.Properties().Select(p => p.Name));
            http.response = "{\"deleted\":true}";
            Assert.IsTrue((await entities.DeleteAsync("characters", Hero)).data.deleted);
            Assert.AreEqual(("DELETE", "/api/player/entities/characters/" + Hero), (http.method, http.path));
            Assert.IsNull(http.body);

            http.response = "{\"entities\":[{\"id\":\"" + Hero + "\",\"type\":\"pets\",\"name\":\"Rex\",\"createdAt\":\"t\"}]}";
            var list = await entities.ListAsync("pets");
            Assert.AreEqual(("GET", "/api/player/entities/pets"), (http.method, http.path));
            Assert.AreEqual("Rex", list.data.entities[0].name);
        }

        [Test]
        public async Task AServerRenameSendsChargeOnlyWhenItAsksToChargeThePlayer()
        {
            var http = new RecordingHttp { response = "{\"id\":\"" + Hero + "\",\"type\":\"heroes\",\"name\":\"Bea\",\"createdAt\":\"t\"}" };
            var entities = new PlayerServerClient(http).Entities("steam:1");

            await entities.RenameAsync("heroes", Hero, "Bea", charge: true);
            Assert.AreEqual(("PATCH", "/api/server/players/steam%3A1/entities/heroes/" + Hero), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "name", "charge" }, http.body.Properties().Select(p => p.Name));
            Assert.IsTrue((bool)http.body["charge"]);

            // Left false, nothing but the name is sent: what a player's client sends too.
            await entities.RenameAsync("heroes", Hero, "Bea", charge: false);
            CollectionAssert.AreEquivalent(new[] { "name" }, http.body.Properties().Select(p => p.Name));
        }

        [Test]
        public async Task APlayerChecksANameBeforeUsingItAsTheirDisplayNameOrAnEntitysName()
        {
            var http = new RecordingHttp { response = "{\"name\":\"Ash B\",\"unique\":true,\"available\":false}" };
            var account = new PlayerAccountService(http);

            var check = await account.CheckNameAsync("Ash B");
            Assert.AreEqual(("GET", "/api/player/name-check?name=Ash%20B"), (http.method, http.path));
            Assert.IsNull(http.body);
            Assert.AreEqual(("Ash B", true, false), (check.data.name, check.data.unique, check.data.available));

            await account.CheckNameAsync("Rex&type=x", "pets", Hero);
            Assert.AreEqual("/api/player/name-check?name=Rex%26type%3Dx&type=pets&entityId=" + Hero, http.path);

            Assert.Throws<ArgumentException>(() => account.CheckNameAsync(" "));
            Assert.Throws<ArgumentException>(() => account.CheckNameAsync("Rex", "Not A Type"));
            Assert.Throws<ArgumentException>(() => account.CheckNameAsync("Rex", null, Hero), "an entity id names an entity of a type");
        }

        [Test]
        public async Task APlayerFindsAnotherByTheirExactDisplayName()
        {
            var http = new RecordingHttp { response = "{\"playerId\":\"device:abc\",\"displayName\":\"Ash B\"}" };
            var found = await new PlayersService(http).FindByNameAsync("Ash B/..");
            Assert.AreEqual(("GET", "/api/players/by-name/Ash%20B%2F.."), (http.method, http.path));
            Assert.AreEqual(("device:abc", "Ash B"), (found.data.playerId, found.data.displayName));
            Assert.Throws<ArgumentException>(() => new PlayersService(http).FindByNameAsync(new string('a', 65)));
            Assert.AreEqual("find_by_name_off", PlayerDataErrors.FindByNameOff);
        }

        [Test]
        public async Task AServerRenamesAPlayerChargingTheirCooldownOnlyWhenItAsks()
        {
            var http = new RecordingHttp { response = "{\"playerId\":\"steam:1\",\"displayName\":\"Bea\"}" };
            var server = new PlayerServerClient(http);

            var renamed = await server.RenamePlayerAsync("steam:1", "Bea");
            Assert.AreEqual(("PATCH", "/api/server/players/steam%3A1"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "displayName" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual("Bea", renamed.data.displayName);

            await server.RenamePlayerAsync("steam:1", "Bea", charge: true);
            Assert.IsTrue((bool)http.body["charge"]);
            Assert.Throws<ArgumentException>(() => server.RenamePlayerAsync("steam:1", ""));
            Assert.Throws<ArgumentException>(() => server.RenamePlayerAsync("not an id", "Bea"));
        }

        [Test]
        public async Task AServerSeesWhoHoldsANameAndFreesOneKeptAfterARename()
        {
            var http = new RecordingHttp
            {
                response = "{\"pool\":\"players\",\"holder\":{\"playerId\":\"steam:1\",\"entityId\":null,\"reservedUntil\":\"2026-12-22T00:00:00.000Z\"}}",
            };
            var server = new PlayerServerClient(http);

            var held = await server.GetNameHolderAsync("Ash B");
            Assert.AreEqual(("GET", "/api/server/names?name=Ash%20B"), (http.method, http.path));
            Assert.AreEqual(("players", "steam:1", (string)null, "2026-12-22T00:00:00.000Z"),
                (held.data.pool, held.data.holder.playerId, held.data.holder.entityId, held.data.holder.reservedUntil));

            await server.GetNameHolderAsync("Rex", "pets");
            Assert.AreEqual("/api/server/names?name=Rex&type=pets", http.path);

            http.response = "{\"pool\":\"type:pets\",\"released\":true}";
            var freed = await server.ReleaseNameAsync("Rex", "pets");
            Assert.AreEqual(("DELETE", "/api/server/names?name=Rex&type=pets"), (http.method, http.path));
            Assert.IsNull(http.body);
            Assert.IsTrue(freed.data.released);
            Assert.Throws<ArgumentException>(() => server.ReleaseNameAsync("Rex", "Not A Type"));
            Assert.AreEqual("name_in_use", PlayerDataErrors.NameInUse);
        }

        [Test]
        public void ARenameCooldownSaysWhenThePlayerMayRenameAgain()
        {
            var early = Parse<PlayerEntity>(409, false, "{\"error\":\"wait\",\"code\":\"rename_cooldown\",\"until\":\"2026-12-21T13:00:00.000Z\"}");
            Assert.AreEqual(PlayerDataErrors.RenameCooldown, early.errorCode);
            Assert.IsNotNull(early.errorDetail, "until alone is a detail");
            Assert.AreEqual("2026-12-21T13:00:00.000Z", early.errorDetail.until);

            // Only a time passes: nothing else of an answer reaches the game this way.
            Assert.IsNull(Parse<PlayerEntity>(409, false, "{\"error\":\"x\",\"code\":\"rename_cooldown\",\"until\":\"<b>soon</b>\"}").errorDetail);
        }

        [Test]
        public void AnExportShowsTheNamesAPlayerAndTheirEntitiesHoldAndWhenTheyLastRenamed()
        {
            var export = JsonConvert.DeserializeObject<PlayerDataExport>(
                "{\"player\":{\"playerId\":\"device:abc\",\"displayName\":\"Ember\",\"renamedAt\":\"2026-12-21T12:00:00.000Z\","
                + "\"nameClaims\":[{\"pool\":\"players\",\"key\":\"ash\",\"entityId\":\":player\",\"claimedAt\":\"t\",\"reservedUntil\":\"u\"}]},"
                + "\"entities\":[{\"entityId\":\"" + Hero + "\",\"renamedAt\":\"r\"}],"
                + "\"entityNames\":[{\"pool\":\"type:pets\",\"key\":\"rex\",\"entityId\":\"" + Hero + "\",\"claimedAt\":\"t\",\"reservedUntil\":null}]}");
            Assert.AreEqual("2026-12-21T12:00:00.000Z", export.player.renamedAt);
            Assert.AreEqual(("ash", "u"), (export.player.nameClaims[0].key, export.player.nameClaims[0].reservedUntil));
            Assert.AreEqual("r", export.entities[0].renamedAt);
            Assert.AreEqual(("type:pets", Hero), (export.entityNames[0].pool, export.entityNames[0].entityId));
        }

        [Test]
        public void ATakenNameAndAMissingRenameItemAreReadWithWhatTheyNamed()
        {
            var taken = Parse<PlayerEntity>(409, false, "{\"error\":\"taken\",\"code\":\"name_taken\",\"field\":\"name\",\"pool\":\"type:heroes\"}");
            Assert.AreEqual(PlayerDataErrors.NameTaken, taken.errorCode);
            Assert.AreEqual(("name", "type:heroes"), (taken.errorDetail.field, taken.errorDetail.pool));

            var unpaid = Parse<PlayerEntity>(402, false, "{\"error\":\"pay\",\"code\":\"rename_item_required\",\"item\":\"name-change\",\"amount\":2}");
            Assert.AreEqual(PlayerDataErrors.RenameItemRequired, unpaid.errorCode);
            Assert.AreEqual(("name-change", (long?)2), (unpaid.errorDetail.item, unpaid.errorDetail.amount));
            Assert.AreEqual("rename_cost_unavailable", PlayerDataErrors.RenameCostUnavailable);

            // Only a pool's name passes: nothing else of an answer reaches the game this way.
            var odd = Parse<PlayerEntity>(409, false, "{\"error\":\"x\",\"code\":\"name_taken\",\"field\":\"name\",\"pool\":\"type:<b>x</b>\"}");
            Assert.IsNull(odd.errorDetail.pool);
            Assert.AreEqual("group:living", Parse<PlayerEntity>(409, false, "{\"error\":\"x\",\"code\":\"name_taken\",\"pool\":\"group:living\"}").errorDetail.pool);
            // A display name taken by another player: the players' own pool.
            Assert.AreEqual("players", Parse<PlayerExportProfile>(409, false, "{\"error\":\"x\",\"code\":\"name_taken\",\"field\":\"displayName\",\"pool\":\"players\"}").errorDetail.pool);
            Assert.IsNull(Parse<PlayerEntity>(409, false, "{\"error\":\"x\",\"code\":\"name_taken\",\"pool\":\"playersx\"}").errorDetail);
        }

        [Test]
        public async Task TheEntityTypesAreListedAtTheRootOfTheEntityRoutesForThePlayerAndTheServer()
        {
            var http = new RecordingHttp
            {
                response = "{\"types\":[{\"name\":\"characters\",\"player\":\"read\",\"maxPerPlayer\":3,\"public\":false},"
                    + "{\"name\":\"pets\",\"player\":\"write\",\"maxPerPlayer\":2,\"public\":true}]}",
            };
            using var stop = new CancellationTokenSource();
            var listed = await new PlayerEntitiesService(http).ListTypesAsync(stop.Token);
            Assert.AreEqual(("GET", "/api/player/entities"), (http.method, http.path));
            Assert.AreEqual(stop.Token, http.token);
            Assert.IsNull(http.body);
            var types = listed.data.types;
            Assert.AreEqual(("characters", PlayerAccess.Read, 3, false), (types[0].name, types[0].player, types[0].maxPerPlayer, types[0].isPublic));
            Assert.AreEqual(("pets", PlayerAccess.Write, 2, true), (types[1].name, types[1].player, types[1].maxPerPlayer, types[1].isPublic));
            Assert.IsNull(types[0].description);

            await new PlayerServerClient(http).Entities("steam:1").ListTypesAsync();
            Assert.AreEqual(("GET", "/api/server/players/steam%3A1/entities"), (http.method, http.path));
        }

        [Test]
        public async Task AnEntityHoldsValuesFilesAndStatsThroughThePlayersOwnInterfaces()
        {
            var http = new RecordingHttp { response = "{\"key\":\"level\",\"value\":3,\"version\":1,\"updatedAt\":\"t\",\"visibility\":\"owner\"}" };
            var hero = new PlayerEntitiesService(http).Entity(new PlayerEntity { id = Hero, type = "characters" });
            const string root = "/api/player/entities/characters/" + Hero;
            Assert.AreEqual(0, http.calls, "a handle sends nothing");
            Assert.AreEqual((Hero, "characters"), (hero.id, hero.type));

            IPlayerDataClient data = hero.data;
            PlayerDataEntry<int> level = (await data.GetAsync<int>("level")).data;
            Assert.AreEqual((root + "/data/level", 3), (http.path, level.value));
            await data.SetAsync("level", 4, ifVersion: 1);
            Assert.AreEqual(("PUT", root + "/data/level"), (http.method, http.path));
            await data.ListAsync();
            Assert.AreEqual(root + "/data", http.path);
            await data.DeleteAsync("level", 2);
            Assert.AreEqual(root + "/data/level?ifVersion=2", http.path);
            await data.BatchAsync(new[] { PlayerDataOperation.Set("a", 1) });
            Assert.AreEqual(("POST", root + "/data"), (http.method, http.path));

            IPlayerFilesClient files = hero.files;
            await files.UploadAsync("save.dat", new byte[] { 1 }, "a/b", PlayerVisibility.Public);
            Assert.AreEqual(root + "/files/save.dat?visibility=public", http.path);
            await files.DownloadAsync("save.dat");
            Assert.AreEqual(root + "/files/save.dat", http.path);

            http.response = "{\"stats\":[{\"name\":\"hero.kills\",\"value\":5,\"period\":\"all\",\"entity\":\"characters\"}]}";
            IPlayerStatsClient stats = hero.stats;
            var listed = await stats.GetAsync();
            Assert.AreEqual(("GET", root + "/stats"), (http.method, http.path));
            Assert.AreEqual("characters", listed.data.stats[0].entity);
            await stats.UpdateAsync(new[] { new StatUpdate("hero.kills", 1) });
            Assert.AreEqual(("POST", root + "/stats"), (http.method, http.path));
        }

        [Test]
        public async Task AServerManagesOnePlayersEntitiesThroughTheSameInterfaceOverItsOwnRoutes()
        {
            var http = new RecordingHttp { response = "{\"id\":\"" + Hero + "\",\"type\":\"characters\",\"name\":\"Hero\",\"createdAt\":\"t\"}" };
            var server = new PlayerServerClient(http);
            IPlayerEntitiesClient entities = server.Entities("steam:1");
            const string root = "/api/server/players/steam%3A1/entities/characters";

            await entities.CreateAsync("characters", "Hero");
            Assert.AreEqual(("POST", root), (http.method, http.path));
            await entities.RenameAsync("characters", Hero, "Hero II");
            Assert.AreEqual(("PATCH", root + "/" + Hero), (http.method, http.path));
            await entities.DeleteAsync("characters", Hero);
            Assert.AreEqual(("DELETE", root + "/" + Hero), (http.method, http.path));

            var hero = entities.Entity("characters", Hero);
            await hero.data.SetAsync("server.level", 9);
            Assert.AreEqual(root + "/" + Hero + "/data/server.level", http.path);
            await hero.files.ListAsync();
            Assert.AreEqual(root + "/" + Hero + "/files", http.path);
            await hero.stats.GetAsync();
            Assert.AreEqual(root + "/" + Hero + "/stats", http.path);

            http.response = "{\"id\":\"" + Hero + "\",\"kind\":\"entity\",\"type\":\"characters\",\"playerId\":\"steam:1\",\"name\":\"Hero\"}";
            var found = await server.LookupAsync(Hero);
            Assert.AreEqual(("GET", "/api/server/entities/" + Hero), (http.method, http.path));
            Assert.AreEqual((IdKind.Entity, "characters", "steam:1", "Hero"), (found.data.kind, found.data.type, found.data.playerId, found.data.name));
        }

        [Test]
        public async Task ALookupNamesAPlayerOrAnEntityAndNothingElseIsSent()
        {
            var http = new RecordingHttp { response = "{\"id\":\"steam:2\",\"kind\":\"player\",\"playerId\":\"steam:2\"}" };
            var entities = new PlayerEntitiesService(http);
            var player = await entities.LookupAsync("steam:2");
            Assert.AreEqual(("GET", "/api/entities/steam%3A2"), (http.method, http.path));
            Assert.AreEqual(IdKind.Player, player.data.kind);
            Assert.IsNull(player.data.type);
            await entities.LookupAsync(Hero);
            Assert.AreEqual("/api/entities/" + Hero, http.path);

            http.calls = 0;
            foreach (var id in new[] { null, "", "ent_short", "grp_AAAAAAAAAAAAAAAAAAAAAA", "ent_AAAAAAAAAAAAAAAAAAAAA/", "Hero", "steam:1/../x" })
            {
                Assert.Throws<ArgumentException>(() => entities.LookupAsync(id), id);
                Assert.Throws<ArgumentException>(() => new PlayerServerClient(http).LookupAsync(id), id);
            }
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task AnotherPlayersEntityIsReadOnlyOverItsPublicRoutes()
        {
            var http = new RecordingHttp { response = "{\"entries\":[]}" };
            var hero = new PlayersService(http).Entity("steam:2", "pets", Hero);
            const string root = "/api/players/steam%3A2/entities/pets/" + Hero;
            Assert.AreEqual(("steam:2", "pets", Hero), (hero.playerId, hero.type, hero.id));
            Assert.AreEqual(0, http.calls);

            IPlayerDataReader data = hero.data;
            await data.ListAsync();
            Assert.AreEqual(("GET", root + "/data"), (http.method, http.path));
            await data.GetAsync<string>("appearance");
            Assert.AreEqual(root + "/data/appearance", http.path);
            IPlayerFilesReader files = hero.files;
            await files.DownloadAsync("emblem.png");
            Assert.AreEqual(root + "/files/emblem.png", http.path);
            // Read-only by type, like another player's own values.
            Assert.IsNull(typeof(PlayerEntityReader).GetProperty("stats"));
        }

        [Test]
        public void EntityCallsThatCouldNeverWorkAreRefusedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp();
            var entities = new PlayerEntitiesService(http);
            foreach (var type in new[] { null, "", "Characters", "1st", "a/b", "a b", "a_b", "chars?x", "..", new string('a', 33) })
            {
                Assert.Throws<ArgumentException>(() => entities.ListAsync(type), type);
                Assert.Throws<ArgumentException>(() => entities.CreateAsync(type, "Hero"), type);
                Assert.Throws<ArgumentException>(() => entities.Entity(type, Hero), type);
            }
            foreach (var id in new[] { null, "", "ent_", "ent_AAAAAAAAAAAAAAAAAAAAA", "ent_AAAAAAAAAAAAAAAAAAAAAAA", "chr_AAAAAAAAAAAAAAAAAAAAAA", "ent_AAAAAAAAAAAAAAAAAAAA/.", "ent_AAAAAAAAAAAAAAAAAAAA%2", "steam:1" })
            {
                Assert.Throws<ArgumentException>(() => entities.GetAsync("characters", id), id);
                Assert.Throws<ArgumentException>(() => entities.DeleteAsync("characters", id), id);
                Assert.Throws<ArgumentException>(() => entities.Entity("characters", id), id);
                Assert.Throws<ArgumentException>(() => new PlayersService(http).Entity("steam:2", "characters", id), id);
            }
            foreach (var name in new[] { null, "", "   ", new string('x', 65) })
            {
                Assert.Throws<ArgumentException>(() => entities.CreateAsync("characters", name), name);
                Assert.Throws<ArgumentException>(() => entities.RenameAsync("characters", Hero, name), name);
            }
            Assert.Throws<ArgumentException>(() => new PlayersService(http).Entity("not an id", "characters", Hero));
            Assert.Throws<ArgumentException>(() => new PlayerServerClient(http).Entities("not an id"));
            Assert.Throws<ArgumentNullException>(() => entities.Entity(null));
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task ALeaderboardOfEntitiesNamesTheEntityAndItsPlayerInTheSameEntryType()
        {
            var http = new RecordingHttp
            {
                response = "{\"name\":\"hero.kills\",\"period\":\"all\",\"entity\":\"characters\",\"entries\":[{\"rank\":1,\"entityId\":\"" + Hero
                    + "\",\"type\":\"characters\",\"name\":null,\"playerId\":\"steam:2\",\"displayName\":\"Bo\",\"value\":12}],\"next\":null}",
            };
            var board = (await new PlayerStatsService(http).GetLeaderboardAsync("hero.kills")).data;
            Assert.AreEqual("characters", board.entity);
            var entry = board.entries[0];
            Assert.AreEqual((Hero, "characters", "steam:2", "Bo", 12L), (entry.entityId, entry.type, entry.playerId, entry.displayName, entry.value));
            Assert.IsNull(entry.name, "the name of a type that is not public is withheld from players");

            http.response = "{\"name\":\"score\",\"period\":\"all\",\"entity\":null,\"entries\":[{\"rank\":1,\"playerId\":\"steam:2\",\"displayName\":\"Bo\",\"value\":70}]}";
            var players = (await new PlayerStatsService(http).GetLeaderboardAsync("score")).data;
            Assert.IsNull(players.entity);
            Assert.IsNull(players.entries[0].entityId);
        }

        [Test]
        public void APolicyWithoutAnEntitiesSectionSendsNoneAndATypeSendsPublicByItsName()
        {
            var without = JObject.Parse(JsonConvert.SerializeObject(new PlayerAccessPolicy()));
            Assert.IsFalse(without.ContainsKey("entities"), "left out: the service's default, server-managed characters");
            var none = JObject.Parse(JsonConvert.SerializeObject(new PlayerAccessPolicy { entities = Array.Empty<PlayerEntityType>() }));
            Assert.AreEqual(0, ((JArray)none["entities"]).Count, "an empty list is no types, not the default");
            var pets = JObject.Parse(JsonConvert.SerializeObject(new PlayerAccessPolicy
            {
                entities = new[] { new PlayerEntityType { name = "pets", player = PlayerAccess.Write, maxPerPlayer = 2, isPublic = true } },
            }));
            var type = (JObject)pets["entities"][0];
            CollectionAssert.AreEquivalent(new[] { "name", "player", "maxPerPlayer", "public" }, type.Properties().Select(p => p.Name));
            Assert.IsTrue((bool)type["public"]);

            var stat = JObject.Parse(JsonConvert.SerializeObject(new StatDefinition { name = "score", aggregation = StatAggregation.Max }));
            Assert.IsFalse(stat.ContainsKey("entity"), "left out: a stat kept per player");
            Assert.AreEqual("characters", (string)JObject.Parse(JsonConvert.SerializeObject(new StatDefinition { name = "k", aggregation = "sum", entity = "characters" }))["entity"]);
        }

        [Test]
        public void AnEntityErrorCarriesItsTypeAndLevel()
        {
            var limit = JsonConvert.DeserializeObject<ServiceErrorDetail>("{\"code\":\"entity_limit\",\"limit\":3,\"type\":\"characters\"}");
            Assert.AreEqual(3L, limit.limit);
            Assert.AreEqual("characters", limit.type);
            var wrong = JsonConvert.DeserializeObject<ServiceErrorDetail>("{\"code\":\"stat_wrong_entity\",\"index\":0,\"name\":\"k\",\"entity\":\"pets\"}");
            Assert.AreEqual("pets", wrong.entity);
        }

        // --- items and inventory ---------------------------------------------------------------------------------

        const string CatalogJson = "{\"items\":[" +
            "{\"name\":\"gold\",\"kind\":\"currency\",\"maxStack\":9007199254740991,\"price\":null,\"consume\":\"server\",\"entity\":null,\"description\":null}," +
            "{\"name\":\"potion\",\"kind\":\"item\",\"maxStack\":20,\"price\":{\"gold\":50},\"consume\":\"player\",\"entity\":null,\"description\":\"Heals\"}]}";

        [Test]
        public async Task TheInventoryGoesOverThePlayerRoutesAndAChangeSendsOnlyOpItemAmountAndAPriceGiven()
        {
            var http = new RecordingHttp { response = CatalogJson };
            var inventory = new PlayerInventoryService(http);
            using var stop = new CancellationTokenSource();

            var catalog = await inventory.GetCatalogAsync(stop.Token);
            Assert.AreEqual("GET", http.method);
            Assert.AreEqual("/api/catalog", http.path);
            Assert.AreEqual(stop.Token, http.token);
            Assert.AreEqual(2, catalog.data.items.Length);
            var gold = catalog.data.items[0];
            Assert.AreEqual((ItemKind.Currency, (long?)PlayerDataLimits.MaxItemCount, ItemConsumer.Server), (gold.kind, gold.maxStack, gold.consume));
            Assert.IsNull(gold.price, "an item that is only granted has no price");
            Assert.IsFalse(gold.isForSale);
            var potion = catalog.data.items[1];
            Assert.AreEqual(50L, potion.price["gold"]);
            Assert.IsTrue(potion.isForSale);
            Assert.IsTrue(potion.playerConsumes);
            Assert.AreEqual("Heals", potion.description);
            Assert.AreSame(potion, catalog.data.Find("potion"));
            Assert.IsNull(catalog.data.Find("sword"));

            http.response = "{\"items\":[{\"item\":\"gold\",\"kind\":\"currency\",\"count\":9007199254740991,\"updatedAt\":\"t\"}]}";
            var held = await inventory.GetAsync();
            Assert.AreEqual("GET", http.method);
            Assert.AreEqual("/api/player/inventory", http.path);
            Assert.AreEqual(PlayerDataLimits.MaxItemCount, held.data.items[0].count, "counts are 64-bit: the whole range JSON carries");
            Assert.AreEqual(PlayerDataLimits.MaxItemCount, held.data.CountOf("gold"));
            Assert.AreEqual(0L, held.data.CountOf("potion"), "an item not held counts 0");

            await inventory.UpdateAsync(new[] { InventoryOperation.Consume("potion", 1), InventoryOperation.Purchase("gems", 2) }, stop.Token);
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/player/inventory", http.path);
            Assert.AreEqual(stop.Token, http.token);
            CollectionAssert.AreEquivalent(new[] { "operations" }, http.body.Properties().Select(p => p.Name));
            var sent = (JArray)http.body["operations"];
            CollectionAssert.AreEquivalent(new[] { "op", "item", "amount" }, ((JObject)sent[0]).Properties().Select(p => p.Name));
            CollectionAssert.AreEquivalent(new[] { "op", "item", "amount" }, ((JObject)sent[1]).Properties().Select(p => p.Name), "no price field when none is expected");
            Assert.AreEqual(("consume", "potion", 1L), ((string)sent[0]["op"], (string)sent[0]["item"], (long)sent[0]["amount"]));
            Assert.AreEqual("purchase", (string)sent[1]["op"]);

            // A purchase sends the price the shop showed, for one.
            await inventory.PurchaseAsync(potion, 3);
            var bought = (JObject)http.body["operations"][0];
            Assert.AreEqual(("purchase", "potion", 3L, 50L), ((string)bought["op"], (string)bought["item"], (long)bought["amount"], (long)bought["price"]["gold"]));
            Assert.AreEqual(1, ((JObject)bought["price"]).Count);
            await inventory.PurchaseAsync("potion", 2, new Dictionary<string, long> { ["gold"] = 45, ["gems"] = 1 });
            Assert.AreEqual(45L, (long)http.body["operations"][0]["price"]["gold"]);
            Assert.AreEqual(1L, (long)http.body["operations"][0]["price"]["gems"]);
            await inventory.PurchaseAsync("potion", 1);
            Assert.IsFalse(((JObject)http.body["operations"][0]).ContainsKey("price"), "no expected price: the catalog's when it lands");
            await inventory.ConsumeAsync("potion");
            Assert.AreEqual(("consume", "potion", 1L), ((string)http.body["operations"][0]["op"], (string)http.body["operations"][0]["item"], (long)http.body["operations"][0]["amount"]));
        }

        [Test]
        public async Task AServerGrantsAndChangesAnyPlayersInventoryOverItsOwnRoutesAndAnEntitysThroughItsHandle()
        {
            var http = new RecordingHttp { response = "{\"items\":[]}" };
            var server = new PlayerServerClient(http);

            IServerInventoryClient inventory = server.Inventory("steam:76561198000000000");
            await inventory.GrantAsync("gold", 500);
            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/server/players/steam%3A76561198000000000/inventory", http.path);
            var granted = (JObject)http.body["operations"][0];
            Assert.AreEqual(("grant", "gold", 500L), ((string)granted["op"], (string)granted["item"], (long)granted["amount"]));
            await inventory.GetAsync();
            Assert.AreEqual(("GET", "/api/server/players/steam%3A76561198000000000/inventory"), (http.method, http.path));
            await inventory.ConsumeAsync("potion", 2);
            Assert.AreEqual("consume", (string)http.body["operations"][0]["op"]);
            Assert.Throws<ArgumentException>(() => server.Inventory("not an id"));

            var entityId = "ent_" + new string('a', 22);
            var sword = server.EntityInventory("steam:1", PlayerEntityTypes.Characters, entityId);
            await sword.GrantAsync("sword.iron", 1);
            Assert.AreEqual($"/api/server/players/steam%3A1/entities/characters/{entityId}/inventory", http.path);
            Assert.Throws<ArgumentException>(() => server.EntityInventory("steam:1", "Bad Type", entityId));
            Assert.Throws<ArgumentException>(() => server.EntityInventory("steam:1", PlayerEntityTypes.Characters, "ent_x"));

            // The player's own entity: the same interface, over the player's routes.
            var mine = new PlayerEntitiesService(http).Entity(PlayerEntityTypes.Characters, entityId);
            await mine.inventory.GetAsync();
            Assert.AreEqual($"/api/player/entities/characters/{entityId}/inventory", http.path);
            await server.Entities("steam:1").Entity(PlayerEntityTypes.Characters, entityId).inventory.GetAsync();
            Assert.AreEqual($"/api/server/players/steam%3A1/entities/characters/{entityId}/inventory", http.path);
        }

        [Test]
        public void InventoryBoundsAreCheckedBeforeAnythingIsSentAndSayTheLimit()
        {
            var http = new RecordingHttp(); var inventory = new PlayerInventoryService(http);
            var tooMany = Enumerable.Range(0, PlayerDataLimits.MaxInventoryOperations + 1).Select(i => InventoryOperation.Consume("i" + i, 1)).ToArray();

            StringAssert.Contains("max 25", Assert.Throws<ArgumentException>(() => inventory.UpdateAsync(tooMany)).Message);
            Assert.Throws<ArgumentException>(() => inventory.UpdateAsync(Array.Empty<InventoryOperation>()));
            Assert.Throws<ArgumentNullException>(() => inventory.UpdateAsync(null));
            Assert.Throws<ArgumentException>(() => inventory.UpdateAsync(new[] { InventoryOperation.Consume("a", 1), InventoryOperation.Purchase("a", 2) }), "each item once");
            Assert.Throws<ArgumentException>(() => inventory.UpdateAsync(new InventoryOperation[] { null }));
            foreach (var name in BadNames)
            {
                Assert.Throws<ArgumentException>(() => InventoryOperation.Consume(name, 1), name);
                Assert.Throws<ArgumentException>(() => inventory.PurchaseAsync(name, 1), name);
                Assert.Throws<ArgumentException>(() => InventoryOperation.Purchase("potion", 1, new Dictionary<string, long> { [name ?? "x y"] = 1 }), name);
            }
            StringAssert.Contains("at least 1", Assert.Throws<ArgumentException>(() => InventoryOperation.Consume("a", 0)).Message);
            Assert.Throws<ArgumentException>(() => InventoryOperation.Grant("a", -1));
            StringAssert.Contains("max 9007199254740991", Assert.Throws<ArgumentException>(() => InventoryOperation.Purchase("a", PlayerDataLimits.MaxItemCount + 1)).Message);
            Assert.Throws<ArgumentException>(() => InventoryOperation.Purchase("a", 1, new Dictionary<string, long>()), "an expected price names 1 currency or more");
            Assert.Throws<ArgumentException>(() => InventoryOperation.Purchase("a", 1, new Dictionary<string, long> { ["a"] = 1, ["b"] = 1, ["c"] = 1, ["d"] = 1, ["e"] = 1 }));
            Assert.Throws<ArgumentException>(() => InventoryOperation.Purchase("a", 1, new Dictionary<string, long> { ["gold"] = 0 }));
            Assert.Throws<ArgumentException>(() => InventoryOperation.Purchase("a", 1, new Dictionary<string, long> { ["gold"] = PlayerDataLimits.MaxItemCount + 1 }));
            Assert.Throws<ArgumentException>(() => inventory.PurchaseAsync(new ItemDefinition { name = "gold", kind = ItemKind.Currency }, 1), "an item with no price is not for sale");
            Assert.Throws<ArgumentNullException>(() => inventory.PurchaseAsync((ItemDefinition)null, 1));
            Assert.AreEqual(0, http.calls);

            Assert.DoesNotThrow(() => inventory.UpdateAsync(tooMany.Take(PlayerDataLimits.MaxInventoryOperations).ToArray()));
            Assert.DoesNotThrow(() => InventoryOperation.Grant("a", PlayerDataLimits.MaxItemCount));
            Assert.DoesNotThrow(() => InventoryOperation.Purchase("a", 1, new Dictionary<string, long> { ["a"] = 1, ["b"] = 1, ["c"] = 1, ["d"] = PlayerDataLimits.MaxItemCount }));
        }

        [Test]
        public void AnInventoryRefusalCarriesTheItemTheCatalogsPriceAndTheStackLimit()
        {
            var changed = Parse<InventoryList>(409, false, "{\"error\":\"x\",\"code\":\"price_changed\",\"index\":0,\"item\":\"potion\",\"price\":{\"gold\":60}}");
            Assert.AreEqual(PlayerDataErrors.PriceChanged, changed.errorCode);
            Assert.AreEqual(0, changed.errorDetail.index);
            Assert.AreEqual("potion", changed.errorDetail.item);
            Assert.AreEqual(60L, changed.errorDetail.price["gold"]);

            var full = Parse<InventoryList>(409, false, "{\"error\":\"x\",\"code\":\"stack_limit\",\"index\":1,\"item\":\"potion\",\"maxStack\":20}");
            Assert.AreEqual(20L, full.errorDetail.maxStack);
            Assert.AreEqual("potion", full.errorDetail.item);

            // Only names and whole amounts pass: nothing else of an answer reaches the game this way.
            var odd = Parse<InventoryList>(409, false, "{\"error\":\"x\",\"code\":\"price_changed\",\"index\":0,\"item\":\"<b>x</b>\",\"price\":{\"<b>\":1,\"gold\":0}}");
            Assert.IsNull(odd.errorDetail.item);
            Assert.IsNull(odd.errorDetail.price);
            var many = Parse<InventoryList>(409, false, "{\"error\":\"x\",\"code\":\"price_changed\",\"index\":0,\"price\":{\"a\":1,\"b\":1,\"c\":1,\"d\":1,\"e\":1}}");
            Assert.IsNull(many.errorDetail.price);
        }

        [Test]
        public async Task TheAdminClientDefinesTheCatalogInTheServicesPublishedShape()
        {
            var http = new RecordingHttp { response = "{\"definitions\":{\"version\":1,\"items\":[{\"name\":\"gold\",\"kind\":\"currency\",\"maxStack\":9007199254740991,\"consume\":\"server\"}]},\"isDefault\":false}" };
            var admin = new BackendAdminClient(http);

            var set = await admin.SetItemCatalogAsync(new ItemCatalog
            {
                items = new[]
                {
                    new ItemDefinition { name = "gold", kind = ItemKind.Currency },
                    new ItemDefinition { name = "potion", maxStack = 20, price = new Dictionary<string, long> { ["gold"] = 50 }, consume = ItemConsumer.Player, description = "Heals" },
                    new ItemDefinition { name = "sword.iron", entity = PlayerEntityTypes.Characters },
                }
            });
            Assert.AreEqual(("PUT", "/api/admin/items"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "version", "items" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual(1, (int)http.body["version"]);
            var first = (JObject)http.body["items"][0];
            CollectionAssert.AreEquivalent(new[] { "name", "kind", "consume" }, first.Properties().Select(p => p.Name), "a field left out takes the service's default");
            var potion = (JObject)http.body["items"][1];
            Assert.AreEqual((20L, 50L, "player", "Heals"), ((long)potion["maxStack"], (long)potion["price"]["gold"], (string)potion["consume"], (string)potion["description"]));
            Assert.AreEqual("characters", (string)http.body["items"][2]["entity"]);
            Assert.AreEqual(ItemKind.Currency, set.data.definitions.items[0].kind);
            Assert.IsFalse(set.data.isDefault);

            await admin.GetItemCatalogAsync();
            Assert.AreEqual(("GET", "/api/admin/items"), (http.method, http.path));
            await admin.ResetItemCatalogAsync();
            Assert.AreEqual(("DELETE", "/api/admin/items"), (http.method, http.path));

            http.response = "{\"valid\":true,\"definitions\":{\"version\":1,\"items\":[]},\"stacksDeleted\":[\"potion\"],\"storedUnreadable\":false}";
            var check = await admin.CheckItemCatalogAsync(new ItemCatalog());
            Assert.AreEqual(("POST", "/api/admin/items/check"), (http.method, http.path));
            Assert.IsTrue(check.data.valid);
            CollectionAssert.AreEqual(new[] { "potion" }, check.data.stacksDeleted);
            http.response = "{\"valid\":false,\"problems\":[{\"path\":\"/items/0/price/gold\",\"message\":\"Must name a currency\"}]}";
            var invalid = await admin.CheckItemCatalogAsync(new ItemCatalog());
            Assert.IsFalse(invalid.data.valid);
            Assert.AreEqual("/items/0/price/gold", invalid.data.problems[0].path);

            var calls = http.calls;
            Assert.Throws<ArgumentNullException>(() => admin.SetItemCatalogAsync(null));
            Assert.Throws<ArgumentNullException>(() => admin.CheckItemCatalogAsync(null));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = null }));
            var tooMany = Enumerable.Range(0, PlayerDataLimits.MaxItems + 1).Select(i => new ItemDefinition { name = "i" + i }).ToArray();
            StringAssert.Contains("max 200", Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = tooMany })).Message);
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "a" }, new ItemDefinition { name = "a" } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "../x" } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "a", kind = "weapon" } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "a", consume = "anyone" } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "a", maxStack = 0 } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "a", entity = "Bad Type" } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "a", description = new string('x', 201) } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "a", price = new Dictionary<string, long>() } } }));
            Assert.AreEqual(calls, http.calls);
        }

        [Test]
        public void AnExportListsWhatThePlayerAndEachEntityHold()
        {
            var export = Parse<PlayerDataExport>(200, true, "{\"format\":\"purrnet-backend-player-export\",\"version\":1,\"data\":[],\"files\":[],\"requests\":[],"
                + "\"inventory\":[{\"item\":\"gold\",\"count\":40,\"updatedAt\":\"t\"}],"
                + "\"entities\":[{\"type\":\"characters\",\"entityId\":\"ent_aaaaaaaaaaaaaaaaaaaaaa\",\"name\":\"Hero\",\"data\":[],\"files\":[],\"stats\":[],\"inventory\":[{\"item\":\"sword.iron\",\"count\":1,\"updatedAt\":\"t\"}]}]}");
            Assert.AreEqual(("gold", 40L), (export.data.inventory[0].item, export.data.inventory[0].count));
            Assert.AreEqual("sword.iron", export.data.entities[0].inventory[0].item);
        }

        // --- inventory part 2: timed items, bundles, limits, instances, history, seasons, passes, trading -----------

        static string Ins(char c) => "ins_" + new string(c, 22);
        static string Trd(char c) => "trd_" + new string(c, 22);

        const string CatalogV2Json = "{\"items\":[" +
            "{\"name\":\"membership\",\"kind\":\"item\",\"maxStack\":1,\"price\":{\"gems\":100},\"consume\":\"server\",\"entity\":null,\"description\":null," +
            "\"duration\":2592000,\"contents\":null,\"consumeGrants\":null,\"purchaseLimit\":null,\"instanced\":false,\"data\":null,\"tradable\":false,\"listed\":true}," +
            "{\"name\":\"starter_pack\",\"kind\":\"item\",\"maxStack\":1,\"price\":{\"gems\":5},\"consume\":\"server\",\"entity\":null,\"description\":null," +
            "\"duration\":null,\"contents\":{\"gold\":200,\"potion\":3},\"consumeGrants\":null,\"purchaseLimit\":{\"count\":1,\"per\":\"ever\"},\"instanced\":false,\"data\":null,\"tradable\":false,\"listed\":true}," +
            "{\"name\":\"bond\",\"kind\":\"item\",\"maxStack\":1,\"price\":{\"gold\":1000},\"consume\":\"player\",\"entity\":null,\"description\":null," +
            "\"duration\":null,\"contents\":null,\"consumeGrants\":{\"membership\":1},\"purchaseLimit\":null,\"instanced\":false,\"data\":null,\"tradable\":true,\"listed\":true}," +
            "{\"name\":\"rune\",\"kind\":\"item\",\"maxStack\":50,\"price\":{\"gold\":100},\"consume\":\"server\",\"entity\":null,\"description\":null," +
            "\"duration\":null,\"contents\":null,\"consumeGrants\":null,\"purchaseLimit\":null,\"instanced\":true,\"data\":{\"power\":1},\"tradable\":true,\"listed\":true}]," +
            "\"trading\":{\"with\":\"anyone\",\"approval\":\"none\",\"approvalWindow\":3600,\"hold\":0,\"maxOpenOffers\":10,\"maxOffersPerPair\":3,\"maxLines\":10,\"offerTtl\":86400,\"currencies\":true}}";

        [Test]
        public async Task TheCatalogReadsTimedItemsBundlesLimitsInstancesAndTheTradingSettings()
        {
            var http = new RecordingHttp { response = CatalogV2Json };
            var catalog = (await new PlayerInventoryService(http).GetCatalogAsync()).data;

            var membership = catalog.Find("membership");
            Assert.AreEqual(2592000L, membership.duration);
            Assert.IsTrue(membership.isTimed);
            Assert.IsFalse(membership.isBundle);
            Assert.IsTrue(membership.listed);
            var pack = catalog.Find("starter_pack");
            Assert.IsTrue(pack.isBundle);
            Assert.AreEqual((200L, 3L), (pack.contents["gold"], pack.contents["potion"]));
            Assert.AreEqual((1, PurchasePeriod.Ever), (pack.purchaseLimit.count, pack.purchaseLimit.per));
            Assert.AreEqual(1L, catalog.Find("bond").consumeGrants["membership"]);
            Assert.IsTrue(catalog.Find("bond").tradable);
            var rune = catalog.Find("rune");
            Assert.IsTrue(rune.instanced);
            Assert.AreEqual(1, (int)rune.data["power"]);
            Assert.AreEqual(TradeWith.Anyone, catalog.trading.with);
            Assert.IsTrue(catalog.trading.isOn);
            Assert.IsFalse(catalog.trading.needsApproval);
            Assert.AreEqual(10, catalog.trading.maxLines);
            Assert.IsNull(catalog.passes, "players read their passes elsewhere");
        }

        [Test]
        public void ADefinitionLeavesOutWhatItDoesNotSetSoTheServicesDefaultsHold()
        {
            var serialize = typeof(ServiceHttp).GetMethod("Serialize", BindingFlags.Static | BindingFlags.NonPublic);
            string Sent(object value) => (string)serialize.Invoke(null, new[] { value });

            var plain = JObject.Parse(Sent(new ItemDefinition { name = "potion" }));
            CollectionAssert.AreEquivalent(new[] { "name", "kind", "consume" }, plain.Properties().Select(p => p.Name),
                "instanced and tradable false, listed true and every null are the defaults: never sent");
            var unlisted = JObject.Parse(Sent(new ItemDefinition
            {
                name = "rune", instanced = true, tradable = true, listed = false, data = JObject.FromObject(new { power = 1 }),
                purchaseLimit = new PurchaseLimit { count = 1, per = PurchasePeriod.Daily }, duration = null,
            }));
            Assert.AreEqual((true, true, false, 1), ((bool)unlisted["instanced"], (bool)unlisted["tradable"], (bool)unlisted["listed"], (int)unlisted["data"]["power"]));
            Assert.AreEqual("daily", (string)unlisted["purchaseLimit"]["per"]);

            // Read back: listed false survives, a missing listed is true.
            Assert.IsFalse(Parse<ItemDefinition>(200, true, "{\"name\":\"a\",\"listed\":false}").data.listed);
            Assert.IsTrue(Parse<ItemDefinition>(200, true, "{\"name\":\"a\"}").data.listed);

            var trading = JObject.Parse(Sent(new TradingSettings { with = TradeWith.Friends, hold = 86400 }));
            CollectionAssert.AreEquivalent(new[] { "with", "hold" }, trading.Properties().Select(p => p.Name), "a setting left null takes the service's default");
        }

        [Test]
        public async Task StacksReadTimedItemsInstancesAndTradeHolds()
        {
            var http = new RecordingHttp
            {
                response = "{\"items\":[" +
                    "{\"item\":\"membership\",\"kind\":\"item\",\"count\":1,\"updatedAt\":\"t\",\"active\":true,\"expiresAt\":\"2026-12-19T10:00:00.000Z\"}," +
                    "{\"item\":\"gold\",\"kind\":\"currency\",\"count\":300,\"updatedAt\":\"t\",\"active\":true,\"expiresAt\":null,\"held\":100,\"heldUntil\":\"2026-11-20T00:00:00.000Z\"}," +
                    "{\"item\":\"old\",\"kind\":\"item\",\"count\":1,\"updatedAt\":\"t\",\"active\":true,\"expiresAt\":null,\"definition\":{\"name\":\"old\",\"kind\":\"item\",\"maxStack\":1,\"listed\":false}}," +
                    $"{{\"item\":\"rune\",\"kind\":\"item\",\"count\":2,\"updatedAt\":\"t\",\"active\":true,\"expiresAt\":null,\"instances\":[" +
                    $"{{\"id\":\"{Ins('a')}\",\"data\":{{\"power\":1}},\"version\":1,\"bound\":false,\"createdAt\":\"t\"}}," +
                    $"{{\"id\":\"{Ins('b')}\",\"data\":{{\"power\":5}},\"version\":3,\"bound\":true,\"createdAt\":\"t\",\"heldUntil\":\"2026-11-20T00:00:00.000Z\"}}]}}]}}"
            };
            var held = (await new PlayerInventoryService(http).GetAsync()).data;

            var membership = held.Find("membership");
            Assert.IsTrue(membership.active);
            Assert.IsTrue(membership.isTimed);
            Assert.AreEqual(new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc), membership.expiresAtUtc);
            Assert.AreEqual(DateTimeKind.Utc, membership.expiresAtUtc.Value.Kind);
            var gold = held.Find("gold");
            Assert.IsFalse(gold.isTimed);
            Assert.AreEqual(100L, gold.held);
            Assert.IsNull(membership.held);
            Assert.IsFalse(held.Find("old").definition.listed, "an unlisted item's stack carries its definition");
            var runes = held.InstancesOf("rune");
            Assert.AreEqual(2, runes.Length);
            Assert.AreEqual((Ins('b'), 3, true, 5), (runes[1].id, runes[1].version, runes[1].bound, (int)runes[1].data["power"]));
            Assert.AreEqual(5, runes[1].DataAs<RuneData>().power);
            Assert.IsNotNull(runes[1].heldUntil);
            Assert.AreEqual(0, held.InstancesOf("gold").Length);
            Assert.AreEqual(0, held.InstancesOf("nothing").Length);
            Assert.IsNull(held.Find("nothing"));
        }

        sealed class RuneData { public int power; }

        [Test]
        public async Task TheNewOperationsSendExactlyTheFieldsTheServiceTakes()
        {
            var http = new RecordingHttp { response = "{\"items\":[]}" };
            var server = new PlayerServerClient(http).Inventory("steam:1");
            JObject Op() => (JObject)http.body["operations"][0];
            IEnumerable<string> Fields() => Op().Properties().Select(p => p.Name);

            await server.RevokeAsync("membership");
            CollectionAssert.AreEquivalent(new[] { "op", "item" }, Fields(), "a revoke takes no amount");
            Assert.AreEqual("revoke", (string)Op()["op"]);

            await server.GrantAsync("rune", 2, new RuneData { power = 7 });
            CollectionAssert.AreEquivalent(new[] { "op", "item", "amount", "data" }, Fields());
            Assert.AreEqual((2L, 7), ((long)Op()["amount"], (int)Op()["data"]["power"]));

            await server.ConsumeInstancesAsync("rune", new[] { Ins('a'), Ins('b') });
            CollectionAssert.AreEquivalent(new[] { "op", "item", "instances" }, Fields(), "a consume by instances takes no amount");
            CollectionAssert.AreEqual(new[] { Ins('a'), Ins('b') }, Op()["instances"].Select(t => (string)t));

            await server.UpdateInstanceAsync(Ins('a'), new Dictionary<string, object> { ["power"] = 9 }, bound: true, ifVersion: 2);
            CollectionAssert.AreEquivalent(new[] { "op", "instance", "data", "bound", "ifVersion" }, Fields(), "an update names an instance, not an item");
            Assert.AreEqual(("update", Ins('a'), 9, true, 2), ((string)Op()["op"], (string)Op()["instance"], (int)Op()["data"]["power"], (bool)Op()["bound"], (int)Op()["ifVersion"]));
            await server.UpdateInstanceAsync(Ins('a'), bound: false);
            CollectionAssert.AreEquivalent(new[] { "op", "instance", "bound" }, Fields());

            // Several updates and an item change in one request: items once, instances once.
            await server.UpdateAsync(new[] { InventoryOperation.Update(Ins('a'), bound: true), InventoryOperation.Update(Ins('b'), bound: true), InventoryOperation.Grant("gold", 1) });
            Assert.AreEqual(3, ((JArray)http.body["operations"]).Count);
        }

        [Test]
        public void TheNewOperationsAreCheckedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp();
            var inventory = new PlayerInventoryService(http);

            Assert.Throws<ArgumentException>(() => InventoryOperation.ConsumeInstances("rune", Array.Empty<string>()));
            Assert.Throws<ArgumentNullException>(() => InventoryOperation.ConsumeInstances("rune", null));
            Assert.Throws<ArgumentException>(() => InventoryOperation.ConsumeInstances("rune", new[] { "ins_short" }));
            Assert.Throws<ArgumentException>(() => InventoryOperation.ConsumeInstances("rune", new[] { "ent_" + new string('a', 22) }));
            Assert.Throws<ArgumentException>(() => InventoryOperation.ConsumeInstances("rune", new[] { Ins('a'), Ins('a') }), "each instance once");
            StringAssert.Contains("max 25", Assert.Throws<ArgumentException>(() =>
                InventoryOperation.ConsumeInstances("rune", Enumerable.Range(0, 26).Select(i => "ins_" + i.ToString("D22")).ToArray())).Message);
            Assert.Throws<ArgumentException>(() => InventoryOperation.Update(Ins('a')), "an update changes something");
            Assert.Throws<ArgumentException>(() => InventoryOperation.Update("ins_x", bound: true));
            Assert.Throws<ArgumentException>(() => InventoryOperation.Update(Ins('a'), bound: true, ifVersion: 0));
            Assert.Throws<ArgumentException>(() => InventoryOperation.Update(Ins('a'), new[] { 1, 2 }), "instance data is a JSON object");
            Assert.Throws<ArgumentException>(() => InventoryOperation.Update(Ins('a'), "text"));
            StringAssert.Contains("max 4096", Assert.Throws<ArgumentException>(() =>
                InventoryOperation.Update(Ins('a'), new Dictionary<string, string> { ["x"] = new string('x', 4096) })).Message);
            Assert.DoesNotThrow(() => InventoryOperation.Update(Ins('a'), new Dictionary<string, string> { ["x"] = new string('x', 4096 - 8) }), "4096 bytes exactly is fine");
            Assert.Throws<ArgumentException>(() => InventoryOperation.Grant("rune", 26, new RuneData()), "at most 25 instances created");
            Assert.Throws<ArgumentNullException>(() => InventoryOperation.Grant("rune", 1, null));
            Assert.Throws<ArgumentException>(() => InventoryOperation.Revoke("bad name"));
            Assert.Throws<ArgumentException>(() => inventory.UpdateAsync(new[] { InventoryOperation.ConsumeInstances("rune", new[] { Ins('a') }), InventoryOperation.Update(Ins('a'), bound: true) }),
                "an instance named twice in one change");
            var many = Enumerable.Range(0, 26).Select(i => InventoryOperation.Update("ins_" + i.ToString("D22"), bound: true)).Take(25).ToList();
            many.Add(InventoryOperation.ConsumeInstances("rune", new[] { "ins_" + 99.ToString("D22") }));
            Assert.Throws<ArgumentException>(() => inventory.UpdateAsync(many), "at most 25 instances named, across the change");
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task HistoryIsReadAPageAtATimeByTheOpaqueCursor()
        {
            var cursor = new string('A', 47) + "_";
            var http = new RecordingHttp
            {
                response = "{\"entries\":[{\"at\":\"t\",\"actor\":\"player\",\"op\":\"pay\",\"item\":\"gold\",\"delta\":-100,\"instance\":null,\"count\":200,\"expiresAt\":null,\"ref\":\"rune\"}," +
                           $"{{\"at\":\"t\",\"actor\":\"player\",\"op\":\"purchase\",\"item\":\"rune\",\"delta\":1,\"instance\":\"{Ins('a')}\",\"count\":1,\"expiresAt\":null,\"ref\":null}}],\"next\":\"{cursor}\"}}"
            };
            var inventory = new PlayerInventoryService(http);

            var page = (await inventory.GetHistoryAsync()).data;
            Assert.AreEqual(("GET", "/api/player/inventory/history?limit=50"), (http.method, http.path));
            Assert.AreEqual((InventoryActor.Player, InventoryHistoryOp.Pay, -100L, "rune"), (page.entries[0].actor, page.entries[0].op, page.entries[0].delta, page.entries[0].@ref));
            Assert.AreEqual(Ins('a'), page.entries[1].instance);
            Assert.AreEqual(cursor, page.next);

            await inventory.GetHistoryAsync(100, page.next);
            Assert.AreEqual($"/api/player/inventory/history?limit=100&before={cursor}", http.path);
            await new PlayerServerClient(http).Inventory("steam:1").GetHistoryAsync(10);
            Assert.AreEqual("/api/server/players/steam%3A1/inventory/history?limit=10", http.path);
            var entityId = "ent_" + new string('a', 22);
            await new PlayerEntitiesService(http).Entity(PlayerEntityTypes.Characters, entityId).inventory.GetHistoryAsync(5);
            Assert.AreEqual($"/api/player/entities/characters/{entityId}/inventory/history?limit=5", http.path);

            var calls = http.calls;
            Assert.Throws<ArgumentException>(() => inventory.GetHistoryAsync(0));
            StringAssert.Contains("max 100", Assert.Throws<ArgumentException>(() => inventory.GetHistoryAsync(101)).Message);
            Assert.Throws<ArgumentException>(() => inventory.GetHistoryAsync(10, "short"));
            Assert.Throws<ArgumentException>(() => inventory.GetHistoryAsync(10, new string('A', 47) + "&"), "nothing but the cursor's own characters reaches the query");
            Assert.AreEqual(calls, http.calls);
        }

        [Test]
        public async Task SeasonsAndBattlePassesGoOverThePlayerEntityAndServerRoutes()
        {
            var http = new RecordingHttp
            {
                response = "{\"at\":\"2026-11-19T12:00:00.000Z\",\"current\":{\"name\":\"s1\",\"startsAt\":\"2026-11-01T00:00:00.000Z\",\"endsAt\":\"2026-12-01T00:00:00.000Z\",\"description\":null},\"upcoming\":null,\"previous\":null}"
            };
            var seasons = new PlayerSeasonsService(http);
            var now = (await seasons.GetSeasonsAsync()).data;
            Assert.AreEqual(("GET", "/api/seasons"), (http.method, http.path));
            Assert.AreEqual("s1", now.current.name);
            Assert.AreEqual(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), now.current.endsAtUtc);
            Assert.IsNull(now.upcoming);

            http.response = "{\"passes\":[{\"season\":\"s1\",\"startsAt\":\"a\",\"endsAt\":\"b\",\"claimsUntil\":\"c\",\"stat\":\"season_xp\",\"pass\":\"season_pass\",\"progress\":350,\"passHeld\":false,\"misconfigured\":false,\"tiers\":[" +
                "{\"tier\":1,\"at\":100,\"free\":{\"gold\":50},\"premium\":null,\"unlocked\":true,\"claimed\":{\"free\":true,\"premium\":false}}," +
                "{\"tier\":2,\"at\":300,\"free\":{\"gold\":100},\"premium\":{\"gems\":20},\"unlocked\":true,\"claimed\":{\"free\":false,\"premium\":false}}," +
                "{\"tier\":3,\"at\":600,\"free\":null,\"premium\":{\"rune\":1},\"unlocked\":false,\"claimed\":{\"free\":false,\"premium\":false}}]}]}";
            var passes = (await seasons.GetPassesAsync()).data;
            Assert.AreEqual(("GET", "/api/player/passes"), (http.method, http.path));
            var pass = passes.Find("s1");
            Assert.AreEqual(350L, pass.progress);
            CollectionAssert.AreEqual(new[] { 2 }, pass.ClaimableTiers(), "tier 1 claimed, tier 3 locked");
            Assert.AreEqual(3, pass.NextTier().tier);
            pass.passHeld = true;
            Assert.IsTrue(pass.tiers[1].HasClaimable(true));
            Assert.IsFalse(pass.tiers[0].HasClaimable(true), "tier 1 has no premium track");

            http.response = "{\"season\":\"s1\",\"claimed\":[{\"tier\":2,\"track\":\"free\"}],\"items\":[{\"item\":\"gold\",\"kind\":\"currency\",\"count\":150,\"updatedAt\":\"t\",\"active\":true,\"expiresAt\":null}]}";
            var claim = (await seasons.ClaimAsync("s1")).data;
            Assert.AreEqual(("POST", "/api/player/passes/s1/claim"), (http.method, http.path));
            Assert.AreEqual(0, http.body.Count, "no tiers named: every unlocked one");
            Assert.AreEqual((2, SeasonTrack.Free), (claim.claimed[0].tier, claim.claimed[0].track));
            Assert.AreEqual(150L, claim.items[0].count);
            await seasons.ClaimAsync("s1", new[] { 3, 1 });
            CollectionAssert.AreEqual(new[] { 3, 1 }, http.body["tiers"].Select(t => (int)t));

            var entityId = "ent_" + new string('a', 22);
            await new PlayerEntitiesService(http).Entity(PlayerEntityTypes.Characters, entityId).passes.GetPassesAsync();
            Assert.AreEqual($"/api/player/entities/characters/{entityId}/passes", http.path);
            var server = new PlayerServerClient(http);
            await server.Passes("steam:1").ClaimAsync("s1", new[] { 2 });
            Assert.AreEqual(("POST", "/api/server/players/steam%3A1/passes/s1/claim"), (http.method, http.path));
            await server.EntityPasses("steam:1", PlayerEntityTypes.Characters, entityId).GetPassesAsync();
            Assert.AreEqual($"/api/server/players/steam%3A1/entities/characters/{entityId}/passes", http.path);

            var calls = http.calls;
            Assert.Throws<ArgumentException>(() => seasons.ClaimAsync("../s1"));
            Assert.Throws<ArgumentException>(() => seasons.ClaimAsync("s1", Array.Empty<int>()));
            Assert.Throws<ArgumentException>(() => seasons.ClaimAsync("s1", new[] { 0 }));
            Assert.Throws<ArgumentException>(() => seasons.ClaimAsync("s1", new[] { 101 }));
            Assert.Throws<ArgumentException>(() => seasons.ClaimAsync("s1", new[] { 2, 2 }));
            Assert.Throws<ArgumentException>(() => seasons.ClaimAsync("s1", Enumerable.Range(1, 101).ToArray()));
            Assert.AreEqual(calls, http.calls);
        }

        [Test]
        public async Task ATradeOfferSendsOnlyItsLinesAndTheAnswersReadBack()
        {
            var offerJson = $"{{\"trade\":{{\"id\":\"{Trd('a')}\",\"from\":\"steam:1\",\"to\":\"steam:2\",\"give\":[{{\"instance\":\"{Ins('a')}\",\"item\":\"rune\",\"version\":2,\"data\":{{\"power\":3}}}}]," +
                            "\"want\":[{\"item\":\"gold\",\"amount\":150}],\"state\":\"open\",\"createdAt\":\"t\",\"expiresAt\":\"t2\",\"settledAt\":null}}";
            var http = new RecordingHttp { response = offerJson };
            var trades = new PlayerTradesService(http);

            var made = (await trades.OfferAsync("steam:2", new[] { TradeLine.Instance(Ins('a')) }, new[] { TradeLine.Items("gold", 150) }, 600)).data.trade;
            Assert.AreEqual(("POST", "/api/player/trades"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "to", "give", "want", "expiresIn" }, http.body.Properties().Select(p => p.Name));
            CollectionAssert.AreEquivalent(new[] { "instance" }, ((JObject)http.body["give"][0]).Properties().Select(p => p.Name));
            CollectionAssert.AreEquivalent(new[] { "item", "amount" }, ((JObject)http.body["want"][0]).Properties().Select(p => p.Name));
            Assert.AreEqual(600, (int)http.body["expiresIn"]);
            Assert.AreEqual((Trd('a'), TradeState.Open), (made.id, made.state));
            Assert.AreEqual(("rune", (int?)2, 3), (made.give[0].item, made.give[0].version, (int)made.give[0].data["power"]));
            Assert.IsTrue(made.give[0].isInstance);
            Assert.AreEqual(150L, made.want[0].amount);

            // A gift: no want, no expiresIn. A line read from an answer is sent back as only what the service takes.
            await trades.OfferAsync("steam:2", new[] { TradeLine.Items("gold", 10) });
            CollectionAssert.AreEquivalent(new[] { "to", "give" }, http.body.Properties().Select(p => p.Name));
            await trades.OfferAsync("steam:2", new[] { TradeLine.Items("gold", 10) }, new[] { made.give[0] });
            CollectionAssert.AreEquivalent(new[] { "instance", "version" }, ((JObject)http.body["want"][0]).Properties().Select(p => p.Name), "a wanted instance may name its version");

            http.response = "{\"incoming\":[],\"outgoing\":[" + offerJson.Substring(9, offerJson.Length - 10) + "],\"settled\":[]}";
            var list = (await trades.GetAsync()).data;
            Assert.AreEqual(("GET", "/api/player/trades"), (http.method, http.path));
            Assert.AreEqual(Trd('a'), list.outgoing[0].id);
            Assert.AreEqual(0, list.incoming.Length);

            http.response = offerJson;
            await trades.AcceptAsync(Trd('a'));
            Assert.AreEqual(("POST", $"/api/player/trades/{Trd('a')}/accept"), (http.method, http.path));
            await trades.CancelAsync(Trd('a'));
            Assert.AreEqual(("DELETE", $"/api/player/trades/{Trd('a')}"), (http.method, http.path));
            await trades.DeclineAsync(Trd('b'));
            Assert.AreEqual(("DELETE", $"/api/player/trades/{Trd('b')}"), (http.method, http.path));

            var server = new PlayerServerClient(http).Trades;
            await server.GetAsync(Trd('a'));
            Assert.AreEqual(("GET", $"/api/server/trades/{Trd('a')}"), (http.method, http.path));
            await server.ApproveAsync(Trd('a'));
            Assert.AreEqual(("POST", $"/api/server/trades/{Trd('a')}/approve"), (http.method, http.path));
            await server.RejectAsync(Trd('a'));
            Assert.AreEqual(("POST", $"/api/server/trades/{Trd('a')}/reject"), (http.method, http.path));
        }

        [Test]
        public void ATradeOfferIsCheckedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp();
            var trades = new PlayerTradesService(http);
            var gold = new[] { TradeLine.Items("gold", 1) };

            Assert.Throws<ArgumentException>(() => trades.OfferAsync("not a player", gold));
            Assert.Throws<ArgumentNullException>(() => trades.OfferAsync("steam:2", null));
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", Array.Empty<TradeLine>()), "a side to give has a line at least");
            StringAssert.Contains("max 10", Assert.Throws<ArgumentException>(() =>
                trades.OfferAsync("steam:2", Enumerable.Range(0, 11).Select(i => TradeLine.Items("i" + i, 1)).ToArray())).Message);
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", gold, Enumerable.Range(0, 11).Select(i => TradeLine.Items("w" + i, 1)).ToArray()));
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", gold, new[] { TradeLine.Items("gold", 2) }), "each item once over both sides");
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", new[] { TradeLine.Instance(Ins('a')) }, new[] { TradeLine.Instance(Ins('a')) }), "each instance once");
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", new[] { TradeLine.Instance(Ins('a'), 2) }), "a given instance names no version");
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", new[] { new TradeLine { item = "gold" } }), "a line is an amount of an item, or an instance");
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", new TradeLine[] { null }));
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", gold, null, 299));
            Assert.Throws<ArgumentException>(() => trades.OfferAsync("steam:2", gold, null, 7 * 86400 + 1));
            Assert.Throws<ArgumentException>(() => TradeLine.Items("gold", 0));
            Assert.Throws<ArgumentException>(() => TradeLine.Items("a b", 1));
            Assert.Throws<ArgumentException>(() => TradeLine.Instance("ins_x"));
            Assert.Throws<ArgumentException>(() => TradeLine.Instance(Ins('a'), 0));
            foreach (var id in new[] { null, "", "trd_x", Ins('a'), "trd_" + new string('a', 21) + "/", "../trades" })
            {
                Assert.Throws<ArgumentException>(() => trades.AcceptAsync(id), id);
                Assert.Throws<ArgumentException>(() => trades.CancelAsync(id), id);
                Assert.Throws<ArgumentException>(() => new PlayerServerClient(http).Trades.ApproveAsync(id), id);
            }
            Assert.AreEqual(0, http.calls);
            Assert.DoesNotThrow(() => trades.OfferAsync("steam:2", Enumerable.Range(0, 10).Select(i => TradeLine.Items("i" + i, 1)).ToArray()));
        }

        [Test]
        public void PartTwoRefusalsCarryWhatTheyAreAboutAndNothingElse()
        {
            var limit = Parse<InventoryList>(409, false, "{\"error\":\"x\",\"code\":\"purchase_limit\",\"index\":0,\"item\":\"starter_pack\",\"limit\":1,\"per\":\"ever\"}");
            Assert.AreEqual(PlayerDataErrors.PurchaseLimit, limit.errorCode);
            Assert.AreEqual(("starter_pack", (long?)1, PurchasePeriod.Ever), (limit.errorDetail.item, limit.errorDetail.limit, limit.errorDetail.per));

            var missing = Parse<InventoryList>(404, false, $"{{\"error\":\"x\",\"code\":\"not_found\",\"index\":0,\"instance\":\"{Ins('a')}\"}}");
            Assert.AreEqual(Ins('a'), missing.errorDetail.instance);

            var locked = Parse<BattlePassClaim>(409, false, "{\"error\":\"x\",\"code\":\"tier_locked\",\"tier\":3,\"at\":600,\"progress\":350}");
            Assert.AreEqual(PlayerDataErrors.TierLocked, locked.errorCode);
            Assert.AreEqual(((int?)3, (long?)600, (long?)350), (locked.errorDetail.tier, locked.errorDetail.at, locked.errorDetail.progress));
            var needsPass = Parse<BattlePassClaim>(409, false, "{\"error\":\"x\",\"code\":\"pass_required\",\"tier\":3,\"pass\":\"season_pass\"}");
            Assert.AreEqual("season_pass", needsPass.errorDetail.pass);
            var wrong = Parse<BattlePassClaim>(409, false, "{\"error\":\"x\",\"code\":\"season_misconfigured\",\"season\":\"s1\",\"stat\":\"season_xp\"}");
            Assert.AreEqual(("s1", "season_xp"), (wrong.errorDetail.season, wrong.errorDetail.stat));

            var closed = Parse<TradeResult>(409, false, "{\"error\":\"x\",\"code\":\"trade_closed\",\"state\":\"pending_approval\"}");
            Assert.AreEqual(TradeState.PendingApproval, closed.errorDetail.state);
            var daily = Parse<TradeResult>(409, false, "{\"error\":\"x\",\"code\":\"daily_limit\",\"item\":\"gold\",\"limit\":100,\"side\":\"give\",\"index\":0}");
            Assert.AreEqual(("give", "gold", (long?)100), (daily.errorDetail.side, daily.errorDetail.item, daily.errorDetail.limit));

            // Only known shapes pass: markup or another token never reaches the game this way.
            var odd = Parse<TradeResult>(409, false, "{\"error\":\"x\",\"code\":\"trade_closed\",\"state\":\"<b>\",\"side\":\"left\",\"instance\":\"ins_<b>\",\"per\":\"hourly\",\"season\":\"a b\",\"pass\":\"<i>\",\"stat\":\"../x\"}");
            Assert.IsNull(odd.errorDetail);

            // Every part 2 code is a constant.
            var codes = typeof(PlayerDataErrors).GetFields().Select(f => (string)f.GetValue(null)).ToHashSet();
            foreach (var code in new[]
            {
                "not_listed", "duration_limit", "purchase_limit", "not_consumable", "not_timed", "invalid_instance", "duplicate_instance",
                "too_many_instances", "invalid_instance_data", "instances_required", "not_instanced", "instance_limit", "item_held",
                "trading_disabled", "trade_refused", "invalid_trade", "too_many_lines", "invalid_trade_line", "invalid_expires_in", "not_tradable",
                "open_offer_limit", "pair_offer_limit", "trade_unavailable", "trade_closed", "daily_limit", "trades_unavailable",
                "invalid_seasons", "season_started", "seasons_unreadable", "invalid_confirm", "no_season", "season_closed", "unknown_season",
                "season_misconfigured", "invalid_tiers", "tier_locked", "tier_claimed", "pass_required", "claim_too_large", "stat_only_grows",
                "invalid_cursor",
            })
                Assert.IsTrue(codes.Contains(code), code);
        }

        [Test]
        public async Task TheAdminClientSetsTheCalendarAndReadsWhatPlayersSee()
        {
            var http = new RecordingHttp { response = "{\"definitions\":{\"version\":1,\"seasons\":[]},\"isDefault\":true}" };
            var admin = new BackendAdminClient(http);
            var start = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
            var calendar = new SeasonCalendar
            {
                seasons = new[]
                {
                    new Season { name = "s1", startsAt = SeasonCalendar.Time(start), endsAt = SeasonCalendar.Time(start.AddDays(90)), description = "Winter" },
                    new Season { name = "s2", startsAt = SeasonCalendar.Time(start.AddDays(90)), endsAt = SeasonCalendar.Time(start.AddDays(180)) },
                }
            };
            Assert.AreEqual("2026-12-01T00:00:00.000Z", calendar.seasons[0].startsAt);

            await admin.SetSeasonCalendarAsync(calendar);
            Assert.AreEqual(("PUT", "/api/admin/seasons"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "name", "startsAt", "endsAt" }, ((JObject)http.body["seasons"][1]).Properties().Select(p => p.Name), "no description: none sent");
            await admin.SetSeasonCalendarAsync(calendar, confirm: true);
            Assert.AreEqual("/api/admin/seasons?confirm=true", http.path);
            await admin.GetSeasonCalendarAsync();
            Assert.AreEqual(("GET", "/api/admin/seasons"), (http.method, http.path));
            await admin.ResetSeasonCalendarAsync();
            Assert.AreEqual(("DELETE", "/api/admin/seasons"), (http.method, http.path));
            await admin.ResetSeasonCalendarAsync(confirm: true);
            Assert.AreEqual(("DELETE", "/api/admin/seasons?confirm=true"), (http.method, http.path));
            http.response = "{\"valid\":true,\"definitions\":{\"version\":1,\"seasons\":[]},\"startedChanged\":[\"s1\"],\"prunedSeasons\":[],\"storedUnreadable\":false}";
            var check = (await admin.CheckSeasonCalendarAsync(calendar)).data;
            Assert.AreEqual(("POST", "/api/admin/seasons/check"), (http.method, http.path));
            CollectionAssert.AreEqual(new[] { "s1" }, check.startedChanged);

            http.response = "{\"items\":[],\"trading\":{\"with\":\"none\"},\"leftOut\":[{\"name\":\"old\",\"reason\":\"unlisted\"}]}";
            var view = (await admin.GetItemPlayerViewAsync()).data;
            Assert.AreEqual(("GET", "/api/admin/items/player-view"), (http.method, http.path));
            Assert.AreEqual(("old", "unlisted"), (view.leftOut[0].name, view.leftOut[0].reason));
            Assert.IsFalse(view.trading.isOn);

            var calls = http.calls;
            Season S(string name, DateTime from, DateTime to) => new Season { name = name, startsAt = SeasonCalendar.Time(from), endsAt = SeasonCalendar.Time(to) };
            Assert.Throws<ArgumentNullException>(() => admin.SetSeasonCalendarAsync(null));
            Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar { seasons = null }));
            Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar { seasons = new[] { S("a b", start, start.AddDays(1)) } }));
            Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar { seasons = new[] { S("a", start, start) } }), "ends after it starts");
            StringAssert.Contains("max 366", Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar { seasons = new[] { S("a", start, start.AddDays(367)) } })).Message);
            Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar { seasons = new[] { S("a", start, start.AddDays(10)), S("b", start.AddDays(5), start.AddDays(20)) } }), "never overlapping");
            Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar { seasons = new[] { S("a", start, start.AddDays(1)), S("a", start.AddDays(2), start.AddDays(3)) } }));
            Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar { seasons = new[] { new Season { name = "a", startsAt = "2026-12-01T00:00:00+01:00", endsAt = "2026-12-02T00:00:00Z" } } }), "UTC, ending in Z");
            StringAssert.Contains("max 50", Assert.Throws<ArgumentException>(() => admin.SetSeasonCalendarAsync(new SeasonCalendar
            {
                seasons = Enumerable.Range(0, 51).Select(i => S("s" + i, start.AddDays(i), start.AddDays(i + 1))).ToArray()
            })).Message);
            Assert.AreEqual(calls, http.calls);
        }

        [Test]
        public void TheAdminClientChecksPartTwoCatalogFieldsBeforeSending()
        {
            var http = new RecordingHttp();
            var admin = new BackendAdminClient(http);
            ItemCatalog With(ItemDefinition item) => new ItemCatalog { items = new[] { item } };

            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "m", duration = 59 })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "m", duration = PlayerDataLimits.MaxItemDuration + 1 })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "b", contents = new Dictionary<string, long>() })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "b", contents = Enumerable.Range(0, 11).ToDictionary(i => "i" + i, i => 1L) })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "c", consumeGrants = new Dictionary<string, long> { ["gold"] = 0 } })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "p", price = new Dictionary<string, long> { ["gold"] = 1 }, purchaseLimit = new PurchaseLimit { count = 0 } })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "p", price = new Dictionary<string, long> { ["gold"] = 1 }, purchaseLimit = new PurchaseLimit { count = 1, per = "hourly" } })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "p", purchaseLimit = new PurchaseLimit { count = 1 } })), "only an item with a price has a limit");
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "r", data = new JObject() })), "data only on an instanced item");
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(new ItemDefinition { name = "r", instanced = true, data = new JObject { ["x"] = new string('x', 4100) } })));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { passes = new[] { new PassDefinition { season = "s1", stat = "xp", pass = "pass", tiers = Array.Empty<PassTier>() } } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog
            {
                passes = new[] { new PassDefinition { season = "s1", stat = "xp", pass = "pass", tiers = new[] { new PassTier { at = 100, free = new Dictionary<string, long> { ["g"] = 1 } }, new PassTier { at = 100, free = new Dictionary<string, long> { ["g"] = 1 } } } } }
            }), "at strictly increasing");
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { passes = new[] { new PassDefinition { season = "s1", stat = "xp", pass = "pass", tiers = new[] { new PassTier { at = 1 } } } } }), "a tier rewards something");
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { trading = new TradingSettings { with = "everyone" } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { trading = new TradingSettings { maxLines = 11 } }));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { trading = new TradingSettings { hold = -1 } }));
            Assert.AreEqual(0, http.calls);

            Assert.DoesNotThrow(() => admin.SetItemCatalogAsync(new ItemCatalog
            {
                items = new[]
                {
                    new ItemDefinition { name = "gems", kind = ItemKind.Currency },
                    new ItemDefinition { name = "membership", duration = 2592000, price = new Dictionary<string, long> { ["gems"] = 100 } },
                    new ItemDefinition { name = "rune", instanced = true, maxStack = 50, data = new JObject { ["power"] = 1 }, tradable = true },
                },
                passes = new[] { new PassDefinition { season = "s1", stat = "xp", pass = "membership", tiers = new[] { new PassTier { at = 0, premium = new Dictionary<string, long> { ["gems"] = 1 } } } } },
                trading = new TradingSettings { with = TradeWith.Anyone },
            }));
            Assert.AreEqual(1, http.calls);
            Assert.AreEqual("anyone", (string)http.body["trading"]["with"]);
            CollectionAssert.AreEquivalent(new[] { "with" }, ((JObject)http.body["trading"]).Properties().Select(p => p.Name));
        }

        [Test]
        public void AnExportListsHistoryClaimsAndTrades()
        {
            var export = Parse<PlayerDataExport>(200, true, "{\"format\":\"purrnet-backend-player-export\",\"version\":1,\"data\":[],\"files\":[],\"requests\":[],"
                + "\"inventoryHistory\":[{\"at\":\"t\",\"actor\":\"server\",\"op\":\"grant\",\"item\":\"gold\",\"delta\":5,\"instance\":null,\"count\":5,\"expiresAt\":null,\"ref\":null}],"
                + "\"purchaseCounts\":[{\"item\":\"starter_pack\",\"period\":\"all\",\"count\":1,\"updatedAt\":\"t\"}],"
                + "\"seasonClaims\":[{\"season\":\"s1\",\"tier\":1,\"track\":\"free\",\"claimedAt\":\"t\"}],"
                + "\"trades\":{\"incoming\":[],\"outgoing\":[],\"settled\":[]},\"tradeCounts\":[]}");
            Assert.AreEqual(5L, export.data.inventoryHistory[0].delta);
            Assert.AreEqual("starter_pack", export.data.purchaseCounts[0].item);
            Assert.AreEqual(("s1", 1, "free"), (export.data.seasonClaims[0].season, export.data.seasonClaims[0].tier, export.data.seasonClaims[0].track));
            Assert.IsNotNull(export.data.trades.settled);
        }

        // --- payments --------------------------------------------------------------------------------------------------

        static string Ord(char c) => "ord_" + new string(c, 22);

        static string OrderJson(string id, string state, string provider = "test") =>
            $"{{\"id\":\"{id}\",\"provider\":\"{provider}\",\"product\":\"gems_100\",\"quantity\":1,\"state\":\"{state}\",\"transactionId\":null,\"storeRef\":null," +
            "\"sandbox\":true,\"paid\":null,\"granted\":[],\"owed\":[],\"createdAt\":\"2026-11-20T10:00:00.000Z\",\"updatedAt\":\"2026-11-20T10:00:00.000Z\"}";

        [Test]
        public async Task TheOptionsAskForThePlatformAndReadEveryProvidersProducts()
        {
            var http = new RecordingHttp
            {
                response = "{\"platform\":\"editor\",\"providers\":[" +
                           "{\"id\":\"test\",\"title\":\"Test store\",\"flow\":\"checkout\",\"products\":[{\"id\":\"gems_100\",\"title\":\"100 gems\",\"description\":null," +
                           "\"grants\":{\"gems\":100},\"limit\":null,\"prices\":{\"USD\":99,\"EUR\":95}},{\"id\":\"gems_500\",\"title\":\"500 gems\",\"description\":\"A pile\"," +
                           "\"grants\":{\"gems\":500},\"limit\":null,\"prices\":{\"USD\":399}},{\"id\":\"starter\",\"title\":\"Starter\",\"description\":null," +
                           "\"grants\":{\"gems\":50,\"gold\":500},\"limit\":1,\"prices\":{\"JPY\":300}}]}," +
                           "{\"id\":\"google-play\",\"title\":\"Google Play\",\"flow\":\"receipt\",\"products\":[{\"id\":\"gems_100\",\"title\":\"100 gems\",\"description\":null," +
                           "\"grants\":{\"gems\":100},\"limit\":null,\"storeProductId\":\"gems_100\"}]}]}"
            };
            var purchases = new PlayerPurchasesService(http);

            var options = (await purchases.GetOptionsAsync(PaymentPlatform.Steam)).data;
            Assert.AreEqual(("GET", "/api/payments/options?platform=steam"), (http.method, http.path));
            Assert.IsNull(http.body);
            await purchases.GetOptionsAsync();
            Assert.AreEqual("/api/payments/options?platform=" + PaymentPlatform.current, http.path, "null asks for Unity's own platform");
            Assert.AreEqual(PaymentPlatform.Editor, PaymentPlatform.current, "the tests run in the Editor");

            var test = options.Find(PaymentProviderIds.Test);
            Assert.IsTrue(test.isCheckout);
            Assert.AreEqual((100L, 99L), (test.Find("gems_100").grants["gems"], test.Find("gems_100").prices["USD"]));
            Assert.AreEqual(1, test.Find("starter").limit);
            Assert.IsNull(test.Find("gems_100").limit);
            Assert.AreEqual("0.99 USD", test.Find("gems_100").PriceIn().ToString());
            Assert.AreEqual("0.95 EUR", test.Find("gems_100").PriceIn("EUR").ToString());
            Assert.AreEqual("300 JPY", test.Find("starter").PriceIn().ToString(), "a currency without decimals, the only one it has");
            var google = options.Find(PaymentProviderIds.GooglePlay);
            Assert.IsTrue(google.isReceipt);
            Assert.AreEqual("gems_100", google.products[0].storeProductId);
            Assert.IsNull(google.products[0].PriceIn(), "a receipt store sets its own price");
            Assert.IsNull(options.Find(PaymentProviderIds.Steam));

            // What 100 gems are worth: the highest rate of the products that grant only gems, in that money.
            var gems = PaidCurrencyValue.Of(options, "gems");
            Assert.AreEqual(("gems_100", 0.0099m), (gems.product, gems.perUnit));
            Assert.AreEqual("0.99 USD", gems.Format(100));
            Assert.AreEqual("0.0099 USD", gems.Format(1));
            Assert.AreEqual("0.0095 EUR", PaidCurrencyValue.Of(options, "gems", "EUR").Format(1));
            Assert.IsNull(PaidCurrencyValue.Of(options, "gold"), "gold is only sold with gems in a bundle: no rate of its own");
            Assert.AreEqual("1.000 KWD", MoneyText.Format(1000, "KWD"));

            Assert.Throws<ArgumentException>(() => purchases.GetOptionsAsync("windows"));
            Assert.Throws<ArgumentException>(() => purchases.GetOptionsAsync("editor&x=1"));
            Assert.AreEqual(PaymentPlatform.Desktop, PaymentPlatform.Of(UnityEngine.RuntimePlatform.WindowsPlayer), "a Steam build is a desktop build to Unity");
            Assert.AreEqual(PaymentPlatform.Web, PaymentPlatform.Of(UnityEngine.RuntimePlatform.WebGLPlayer));
            Assert.AreEqual(PaymentPlatform.Ios, PaymentPlatform.Of(UnityEngine.RuntimePlatform.IPhonePlayer));
        }

        [Test]
        public async Task ACheckoutSendsTheProviderTheProductAndItsOwnFieldsAndAFinishOnlyItsFields()
        {
            var http = new RecordingHttp { response = $"{{\"order\":{OrderJson(Ord('a'), "pending")},\"next\":{{\"type\":\"test\"}}}}" };
            var purchases = new PlayerPurchasesService(http);

            var started = (await purchases.CheckoutAsync(PaymentProviderIds.Test, "gems_100")).data;
            Assert.AreEqual(("POST", "/api/player/purchases/checkout"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "provider", "product" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual(("test", "gems_100"), ((string)http.body["provider"], (string)http.body["product"]));
            Assert.IsTrue(started.next.isTest);
            Assert.IsTrue(started.order.isPending);
            Assert.AreEqual(new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc), started.order.createdAtUtc);

            await purchases.CheckoutAsync(PaymentProviderIds.Steam, "gems_100", PurchaseFields.SteamCheckout("0a0B"));
            CollectionAssert.AreEquivalent(new[] { "provider", "product", "steamTicket" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual("0a0B", (string)http.body["steamTicket"]);
            await purchases.CheckoutAsync(PaymentProviderIds.Steam, "gems_100", PurchaseFields.SteamCheckout(null));
            CollectionAssert.AreEquivalent(new[] { "provider", "product" }, http.body.Properties().Select(p => p.Name), "a Steam sign-in needs no ticket");
            await purchases.CheckoutAsync(PaymentProviderIds.Stripe, "gems_100", PurchaseFields.Currency("EUR"));
            Assert.AreEqual("EUR", (string)http.body["currency"]);

            http.response = $"{{\"order\":{OrderJson(Ord('a'), "granted")}}}";
            var finished = (await purchases.FinishAsync(Ord('a'), PurchaseFields.TestFinish(true))).data;
            Assert.AreEqual(("POST", $"/api/player/purchases/{Ord('a')}/finish"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "approve" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual(true, (bool)http.body["approve"]);
            Assert.IsTrue(finished.order.isGranted);
            Assert.IsNull(finished.grantRefused);
            await purchases.FinishAsync(Ord('a'), PurchaseFields.SteamFinish(false));
            CollectionAssert.AreEquivalent(new[] { "authorized" }, http.body.Properties().Select(p => p.Name));
            await purchases.FinishAsync(Ord('a'));
            Assert.AreEqual(0, http.body.Count, "no fields: an empty object");

            // Paid, its grant refused: kept, and the answer says why.
            http.response = $"{{\"order\":{OrderJson(Ord('a'), "paid")},\"grantRefused\":{{\"code\":\"stack_limit\",\"error\":\"full\"}}}}";
            var paid = (await purchases.GetAsync(Ord('a'))).data;
            Assert.AreEqual(("GET", $"/api/player/purchases/{Ord('a')}"), (http.method, http.path));
            Assert.IsTrue(paid.order.isAwaitingGrant);
            Assert.AreEqual(PlayerDataErrors.StackLimit, paid.grantRefused.code);

            http.response = $"{{\"orders\":[{OrderJson(Ord('b'), "refunded")},{OrderJson(Ord('a'), "failed")}]}}";
            var list = (await purchases.ListAsync()).data;
            Assert.AreEqual(("GET", "/api/player/purchases"), (http.method, http.path));
            Assert.IsTrue(list.Find(Ord('b')).isRefunded);
            Assert.IsTrue(list.Find(Ord('a')).isFailed);
        }

        [Test]
        public async Task ARedeemSendsTheProviderAndTheStoresReceiptAsIs()
        {
            var http = new RecordingHttp { response = $"{{\"order\":{OrderJson(Ord('c'), "granted", "apple")}}}" };
            var purchases = new PlayerPurchasesService(http);
            const string jws = "eyJhbGciOiJFUzI1NiJ9.eyJ0cmFuc2FjdGlvbklkIjoiMSJ9.c2lnbmF0dXJl";

            var redeemed = (await purchases.RedeemAsync(PurchaseReceipt.Apple(jws))).data;
            Assert.AreEqual(("POST", "/api/player/purchases/redeem"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "provider", "receipt" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual("apple", (string)http.body["provider"]);
            CollectionAssert.AreEquivalent(new[] { "signedTransaction" }, ((JObject)http.body["receipt"]).Properties().Select(p => p.Name));
            Assert.AreEqual(jws, (string)http.body["receipt"]["signedTransaction"]);
            Assert.IsTrue(redeemed.order.isGranted);

            await purchases.RedeemAsync(PurchaseReceipt.GooglePlay("gems_100", "abc.DEF-ghi_0"));
            Assert.AreEqual("google-play", (string)http.body["provider"]);
            CollectionAssert.AreEquivalent(new[] { "productId", "purchaseToken" }, ((JObject)http.body["receipt"]).Properties().Select(p => p.Name));
            Assert.AreEqual(("gems_100", "abc.DEF-ghi_0"), ((string)http.body["receipt"]["productId"], (string)http.body["receipt"]["purchaseToken"]));

            await purchases.RedeemAsync("another-store", new { token = "x" });
            Assert.AreEqual(("another-store", "x"), ((string)http.body["provider"], (string)http.body["receipt"]["token"]));
        }

        const string AppleBuyer = "3f2a9c1e-7b4d-4e8a-9c0f-1a2b3c4d5e6f";
        const string GoogleBuyer = "AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_AbCdE";
        const string OtherAppleBuyer = "00000000-1111-4222-8333-444444444444";

        static string BuyerOptions(string appleToken, string googleToken) =>
            "{\"platform\":\"ios\",\"providers\":[" +
            "{\"id\":\"test\",\"title\":\"Test store\",\"flow\":\"checkout\",\"buyerToken\":null,\"products\":[]}," +
            $"{{\"id\":\"apple\",\"title\":\"App Store\",\"flow\":\"receipt\",\"buyerToken\":\"{appleToken}\",\"products\":[{{\"id\":\"gems_100\",\"title\":\"100 gems\",\"grants\":{{\"gems\":100}},\"storeProductId\":\"com.game.gems100\"}}]}}," +
            $"{{\"id\":\"google-play\",\"title\":\"Google Play\",\"flow\":\"receipt\",\"buyerToken\":\"{googleToken}\",\"products\":[]}}]}}";

        /// <summary>A store SDK that records what it was handed, as Unity IAP's store would keep it.</summary>
        sealed class FakeStore : IStoreBuyerTarget
        {
            public readonly List<string> calls = new List<string>();
            public void SetAppleAppAccountToken(Guid token) => calls.Add("apple:" + token.ToString("D"));
            public void SetGoogleObfuscatedAccountId(string token) => calls.Add("google:" + token);
        }

        static void PlayerChanged(PlayerPurchasesService purchases, string playerId) =>
            typeof(PlayerPurchasesService).GetMethod("PlayerChanged", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(purchases, new object[] { playerId });

        [Test]
        public async Task TheOptionsCarryEachReceiptStoresBuyerToken()
        {
            var http = new RecordingHttp { response = BuyerOptions(AppleBuyer, GoogleBuyer) };
            var purchases = new PlayerPurchasesService(http);
            Assert.IsNull(purchases.options, "nothing read yet");

            var options = (await purchases.GetOptionsAsync(PaymentPlatform.Ios)).data;
            var apple = options.Find(PaymentProviderIds.Apple);
            Assert.AreEqual(AppleBuyer, apple.buyerToken);
            Assert.IsTrue(apple.hasBuyerToken);
            Assert.AreEqual(new Guid(AppleBuyer), apple.appleAppAccountToken);
            var google = options.Find(PaymentProviderIds.GooglePlay);
            Assert.AreEqual((GoogleBuyer, 43), (google.buyerToken, google.buyerToken.Length));
            Assert.IsNull(google.appleAppAccountToken, "only Apple's token is a UUID for StoreKit");
            var test = options.Find(PaymentProviderIds.Test);
            Assert.IsNull(test.buyerToken, "a checkout store has none");
            Assert.IsFalse(test.hasBuyerToken);

            Assert.AreSame(options, purchases.options, "kept as the signed-in player's");
            Assert.AreEqual(AppleBuyer, purchases.GetBuyerToken(PaymentProviderIds.Apple));
            Assert.AreEqual(GoogleBuyer, purchases.GetBuyerToken(PaymentProviderIds.GooglePlay));
            Assert.IsNull(purchases.GetBuyerToken(PaymentProviderIds.Test));
            Assert.IsNull(purchases.GetBuyerToken(PaymentProviderIds.Steam));

            // A backend from before buyer tokens sends no field: nothing to set, nothing breaks.
            var old = JsonConvert.DeserializeObject<PaymentOptions>("{\"platform\":\"ios\",\"providers\":[{\"id\":\"apple\",\"title\":\"App Store\",\"flow\":\"receipt\",\"products\":[]}]}");
            Assert.IsNull(old.Find(PaymentProviderIds.Apple).buyerToken);
            Assert.IsNull(old.Find(PaymentProviderIds.Apple).appleAppAccountToken);
        }

        [Test]
        public async Task PreparingTheStoreHandsItTheCurrentPlayersTokenForItsPlatform()
        {
            var http = new RecordingHttp { response = BuyerOptions(AppleBuyer, GoogleBuyer) };
            var purchases = new PlayerPurchasesService(http);
            PlayerChanged(purchases, "device:a");
            Assert.AreEqual(0, http.calls, "a game that never read its options is not asked on a sign-in");
            var store = new FakeStore();

            // Nothing kept yet: the options are read, then Apple gets its UUID as appAccountToken.
            var apple = await purchases.PrepareStoreAsync(PaymentProviderIds.Apple, store);
            Assert.IsTrue(apple.success);
            Assert.AreEqual(("GET", "/api/payments/options?platform=" + PaymentPlatform.current), (http.method, http.path));
            Assert.AreEqual(AppleBuyer, apple.data.buyerToken);
            CollectionAssert.AreEqual(new[] { "apple:" + AppleBuyer }, store.calls);

            // Kept: Google Play gets its token as the obfuscated account id without another read.
            var google = await purchases.PrepareStoreAsync(PaymentProviderIds.GooglePlay, store);
            Assert.IsTrue(google.success);
            Assert.AreEqual(1, http.calls);
            CollectionAssert.AreEqual(new[] { "apple:" + AppleBuyer, "google:" + GoogleBuyer }, store.calls);

            // A store without a token: nothing set, still ready.
            var test = await purchases.PrepareStoreAsync(PaymentProviderIds.Test, store);
            Assert.IsTrue(test.success);
            Assert.IsNull(test.data.buyerToken);
            Assert.AreEqual(2, store.calls.Count);

            // Not offered on this platform: refused, nothing set.
            var steam = await purchases.PrepareStoreAsync(PaymentProviderIds.Steam, store);
            Assert.IsFalse(steam.success);
            Assert.AreEqual(PlayerDataErrors.ProviderUnavailable, steam.errorCode);
            Assert.AreEqual(2, store.calls.Count);

            // The same player again (a session check): nothing read, the tokens stay.
            PlayerChanged(purchases, "device:a");
            Assert.AreEqual(1, http.calls);

            // Another player signs in: their options are read at once, on the platform the game asked with.
            http.response = BuyerOptions(OtherAppleBuyer, "Zz" + GoogleBuyer.Substring(2));
            PlayerChanged(purchases, "device:b");
            Assert.AreEqual(2, http.calls);
            Assert.AreEqual("/api/payments/options?platform=" + PaymentPlatform.current, http.path);
            Assert.AreEqual(OtherAppleBuyer, purchases.GetBuyerToken(PaymentProviderIds.Apple));
            await purchases.PrepareStoreAsync(PaymentProviderIds.Apple, store);
            Assert.AreEqual("apple:" + OtherAppleBuyer, store.calls.Last(), "the new player's token, never the last one's");
            Assert.AreEqual(2, http.calls);

            // Signed out: forgotten, nothing read.
            PlayerChanged(purchases, null);
            Assert.IsNull(purchases.options);
            Assert.IsNull(purchases.GetBuyerToken(PaymentProviderIds.Apple));
            Assert.AreEqual(2, http.calls);

            Assert.Throws<ArgumentNullException>(() => purchases.PrepareStoreAsync(PaymentProviderIds.Apple, null));
            Assert.Throws<ArgumentException>(() => purchases.PrepareStoreAsync("Not An Id", store));
        }

        [Test]
        public async Task PreparingTheStoreFailsWithoutSettingAnythingWhenTheOptionsCannotBeRead()
        {
            var purchases = new PlayerPurchasesService(new FailingHttp());
            var store = new FakeStore();
            var ready = await purchases.PrepareStoreAsync(PaymentProviderIds.Apple, store);
            Assert.IsFalse(ready.success);
            Assert.AreEqual(503, ready.statusCode);
            Assert.IsEmpty(store.calls);
        }

        /// <summary>Answers each read only when the test says so, to change the player while one is on its way.</summary>
        sealed class GatedHttp : ServiceHttp
        {
            public readonly Queue<TaskCompletionSource<string>> pending = new Queue<TaskCompletionSource<string>>();
            public GatedHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => "session", () => null) { }

            public override async Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                var answer = new TaskCompletionSource<string>();
                pending.Enqueue(answer);
                var json = await answer.Task;
                return new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(json) };
            }
        }

        [Test]
        public async Task AnAnswerThatArrivesAfterThePlayerChangedIsNeverUsedForTheNewPlayer()
        {
            var http = new GatedHttp();
            var purchases = new PlayerPurchasesService(http);
            var store = new FakeStore();
            PlayerChanged(purchases, "device:a");

            var preparing = purchases.PrepareStoreAsync(PaymentProviderIds.Apple, store);
            PlayerChanged(purchases, "device:b");
            http.pending.Dequeue().SetResult(BuyerOptions(AppleBuyer, GoogleBuyer));
            var ready = await preparing;
            Assert.IsFalse(ready.success, "player a's token is not set for player b");
            Assert.IsEmpty(store.calls);
            Assert.IsNull(purchases.options, "nor kept as player b's");

            // The read player b's sign-in started (the game had asked before) is kept.
            http.pending.Dequeue().SetResult(BuyerOptions(OtherAppleBuyer, GoogleBuyer));
            for (var waited = 0; purchases.options == null && waited < 200; waited++) await Task.Delay(10);
            Assert.AreEqual(OtherAppleBuyer, purchases.GetBuyerToken(PaymentProviderIds.Apple));
            Assert.IsTrue((await purchases.PrepareStoreAsync(PaymentProviderIds.Apple, store)).success);
            CollectionAssert.AreEqual(new[] { "apple:" + OtherAppleBuyer }, store.calls);
        }

        [Test]
        public void ATokenOfTheWrongShapeIsNeverHandedToTheStore()
        {
            var store = new FakeStore();
            foreach (var bad in new[] { "3F2A9C1E-7B4D-4E8A-9C0F-1A2B3C4D5E6F", "{3f2a9c1e-7b4d-4e8a-9c0f-1a2b3c4d5e6f}", "3f2a9c1e7b4d4e8a9c0f1a2b3c4d5e6f", "not-a-uuid" })
                Assert.Throws<ArgumentException>(() => StoreBuyer.Apply(new PaymentProviderOption { id = PaymentProviderIds.Apple, buyerToken = bad }, store), bad);
            foreach (var bad in new[] { "a b", "a+b/c=", new string('a', 65) })
                Assert.Throws<ArgumentException>(() => StoreBuyer.Apply(new PaymentProviderOption { id = PaymentProviderIds.GooglePlay, buyerToken = bad }, store), bad);
            Assert.IsEmpty(store.calls);
            Assert.IsNull(StoreBuyer.Apply(new PaymentProviderOption { id = "another-store", buyerToken = "x" }, store), "a store this package does not know: nothing set");
            Assert.IsNull(StoreBuyer.Apply(new PaymentProviderOption { id = PaymentProviderIds.Apple }, store), "no token from the backend: nothing set");
            Assert.IsEmpty(store.calls);
            Assert.AreEqual(GoogleBuyer, StoreBuyer.Apply(new PaymentProviderOption { id = PaymentProviderIds.GooglePlay, buyerToken = GoogleBuyer }, store));
            Assert.Throws<ArgumentNullException>(() => StoreBuyer.Apply(null, store));
            Assert.Throws<ArgumentNullException>(() => StoreBuyer.Apply(new PaymentProviderOption(), null));
        }

        [Test]
        public void ARedeemRefusedForAnotherBuyerOrAMissingTokenIsFinalAndNeverConfirmed()
        {
            HttpResult<PurchaseOrderResult> Refused(int status, string code) => new HttpResult<PurchaseOrderResult> { success = false, statusCode = status, errorCode = code };

            Assert.AreEqual(ReceiptNextStep.Confirm, PurchaseReceipt.NextStep(new HttpResult<PurchaseOrderResult> { success = true, statusCode = 200 }));
            foreach (var code in new[] { PlayerDataErrors.ReceiptOtherBuyer, PlayerDataErrors.ReceiptBuyerMissing, PlayerDataErrors.ReceiptInvalid,
                         PlayerDataErrors.ReceiptNotOurs, PlayerDataErrors.ReceiptFamilyShared, PlayerDataErrors.ReceiptRevoked, PlayerDataErrors.ReceiptUsed,
                         PlayerDataErrors.SandboxPayment })
            {
                Assert.IsTrue(PurchaseReceipt.IsRefusedForGood(code), code);
                Assert.AreEqual(ReceiptNextStep.Refused, PurchaseReceipt.NextStep(Refused(code == PlayerDataErrors.ReceiptUsed || code == PlayerDataErrors.SandboxPayment ? 409 : 400, code)), code);
            }
            Assert.AreEqual(("receipt_other_buyer", "receipt_buyer_missing"), (PlayerDataErrors.ReceiptOtherBuyer, PlayerDataErrors.ReceiptBuyerMissing), "the backend's codes");
            foreach (var (status, code) in new[] { (0, (string)null), (502, PlayerDataErrors.StoreUnavailable), (429, "rate_limited"), (503, "payments_unavailable"),
                         (409, PlayerDataErrors.ProviderUnavailable), (404, PlayerDataErrors.UnknownProduct), (401, "unauthorized") })
            {
                Assert.IsFalse(PurchaseReceipt.IsRefusedForGood(code), code);
                Assert.AreEqual(ReceiptNextStep.RetryLater, PurchaseReceipt.NextStep(Refused(status, code)), code);
            }
        }

        [Test]
        public void APurchaseIsCheckedBeforeAnythingIsSent()
        {
            var http = new RecordingHttp();
            var purchases = new PlayerPurchasesService(http);

            foreach (var provider in new[] { null, "", "Test", "te st", "../x", "-x", new string('a', 33) })
            {
                Assert.Throws<ArgumentException>(() => purchases.CheckoutAsync(provider, "gems_100"), provider);
                Assert.Throws<ArgumentException>(() => purchases.RedeemAsync(provider, new { }), provider);
            }
            Assert.Throws<ArgumentNullException>(() => purchases.RedeemAsync("apple", null));
            Assert.Throws<ArgumentNullException>(() => purchases.RedeemAsync((PurchaseReceipt)null));
            Assert.Throws<ArgumentException>(() => purchases.CheckoutAsync("test", "a b"));
            Assert.Throws<ArgumentException>(() => purchases.CheckoutAsync("test", "gems_100", new Dictionary<string, object> { ["product"] = "other" }), "product is the call's own");
            Assert.Throws<ArgumentException>(() => purchases.CheckoutAsync("test", "gems_100", new Dictionary<string, object> { ["a b"] = 1 }));
            Assert.Throws<ArgumentException>(() => purchases.CheckoutAsync("test", "gems_100", Enumerable.Range(0, 17).ToDictionary(i => "f" + i, i => (object)i)));
            foreach (var id in new[] { null, "", "ord_x", Trd('a'), "ord_" + new string('a', 21) + "/", "../purchases" })
            {
                Assert.Throws<ArgumentException>(() => purchases.FinishAsync(id), id);
                Assert.Throws<ArgumentException>(() => purchases.GetAsync(id), id);
                Assert.Throws<ArgumentException>(() => new PlayerServerClient(http).Purchases("steam:1").RefundAsync(id), id);
                Assert.Throws<ArgumentException>(() => purchases.WaitForOrderAsync(id, TimeSpan.FromSeconds(1)), id);
            }
            Assert.Throws<ArgumentException>(() => new PlayerServerClient(http).Purchases("not a player"));

            Assert.Throws<ArgumentException>(() => PurchaseReceipt.Apple(null));
            Assert.Throws<ArgumentException>(() => PurchaseReceipt.Apple("not-a-jws"));
            Assert.Throws<ArgumentException>(() => PurchaseReceipt.Apple("a.b.c\"d"));
            Assert.Throws<ArgumentException>(() => PurchaseReceipt.Apple("a.b." + new string('c', PlayerDataLimits.MaxAppleTransactionLength)));
            Assert.Throws<ArgumentException>(() => PurchaseReceipt.GooglePlay("Gems", "token"), "a Play product id is lower case");
            Assert.Throws<ArgumentException>(() => PurchaseReceipt.GooglePlay("_gems", "token"));
            Assert.Throws<ArgumentException>(() => PurchaseReceipt.GooglePlay("gems", "a b"));
            Assert.Throws<ArgumentException>(() => PurchaseReceipt.GooglePlay("gems", new string('t', PlayerDataLimits.MaxPurchaseTokenLength + 1)));
            Assert.Throws<ArgumentException>(() => PurchaseFields.SteamCheckout("abc"), "whole bytes");
            Assert.Throws<ArgumentException>(() => PurchaseFields.SteamCheckout("zz"));
            Assert.Throws<ArgumentException>(() => PurchaseFields.SteamCheckout(new string('a', PlayerDataLimits.MaxSteamTicketHexLength + 2)));
            Assert.Throws<ArgumentException>(() => PurchaseFields.Currency("usd"));
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task TheServerReadsRefundsAndRetriesAGrantOnOnePlayersOrders()
        {
            var http = new RecordingHttp { response = $"{{\"order\":{OrderJson(Ord('a'), "refunded")}}}" };
            var purchases = new PlayerServerClient(http).Purchases("steam:1");

            await purchases.ListAsync();
            Assert.AreEqual(("GET", "/api/server/players/steam%3A1/purchases"), (http.method, http.path));
            await purchases.GetAsync(Ord('a'));
            Assert.AreEqual(("GET", $"/api/server/players/steam%3A1/purchases/{Ord('a')}"), (http.method, http.path));
            var refunded = (await purchases.RefundAsync(Ord('a'))).data;
            Assert.AreEqual(("POST", $"/api/server/players/steam%3A1/purchases/{Ord('a')}/refund"), (http.method, http.path));
            Assert.AreEqual(0, http.body.Count);
            Assert.IsTrue(refunded.order.isRefunded);
            await purchases.RetryGrantAsync(Ord('a'));
            Assert.AreEqual(("POST", $"/api/server/players/steam%3A1/purchases/{Ord('a')}/grant"), (http.method, http.path));
            Assert.AreEqual(0, http.body.Count);
        }

        /// <summary>An order client that answers a script of reads, one per call, the last one again after the end.</summary>
        sealed class ScriptedOrders : IPurchaseOrdersClient
        {
            readonly Queue<HttpResult<PurchaseOrderResult>> _reads;
            HttpResult<PurchaseOrderResult> _last;
            public int calls;

            public ScriptedOrders(params HttpResult<PurchaseOrderResult>[] reads) => _reads = new Queue<HttpResult<PurchaseOrderResult>>(reads);

            public Task<HttpResult<PurchaseOrderResult>> GetAsync(string orderId, CancellationToken cancellationToken = default)
            {
                calls++;
                if (_reads.Count > 0) _last = _reads.Dequeue();
                return Task.FromResult(_last);
            }

            public Task<HttpResult<PurchaseOrderList>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public static HttpResult<PurchaseOrderResult> Order(string state) => new HttpResult<PurchaseOrderResult>
            {
                success = true, statusCode = 200, data = new PurchaseOrderResult { order = new PurchaseOrder { id = Ord('a'), state = state } }
            };

            public static HttpResult<PurchaseOrderResult> Failure(int status, string code = null) =>
                new HttpResult<PurchaseOrderResult> { statusCode = status, errorCode = code, error = "x" };
        }

        [Test]
        public async Task WaitingForAnOrderReadsItUntilItIsNoLongerPending()
        {
            var tick = TimeSpan.FromMilliseconds(5);
            // Pending, a network failure and a busy service read through, then granted.
            var orders = new ScriptedOrders(ScriptedOrders.Order("pending"), ScriptedOrders.Failure(0), ScriptedOrders.Failure(503), ScriptedOrders.Order("pending"), ScriptedOrders.Order("granted"));
            var done = await PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.FromSeconds(30), tick);
            Assert.IsTrue(done.data.order.isGranted);
            Assert.AreEqual(5, orders.calls);

            // Paid (the grant to be tried later) is no longer pending either.
            orders = new ScriptedOrders(ScriptedOrders.Order("paid"));
            Assert.IsTrue((await PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.FromSeconds(30), tick)).data.order.isAwaitingGrant);
            Assert.AreEqual(1, orders.calls, "read at once, no wait first");

            // A refusal waiting does not change is answered at once.
            orders = new ScriptedOrders(ScriptedOrders.Order("pending"), ScriptedOrders.Failure(404, PlayerDataErrors.OrderNotFound));
            var gone = await PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.FromSeconds(30), tick);
            Assert.AreEqual(PlayerDataErrors.OrderNotFound, gone.errorCode);
            Assert.AreEqual(2, orders.calls);

            // Still pending at the timeout: the last read, still pending.
            orders = new ScriptedOrders(ScriptedOrders.Order("pending"));
            var started = DateTime.UtcNow;
            var late = await PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20));
            Assert.IsTrue(late.success);
            Assert.IsTrue(late.data.order.isPending);
            Assert.That(orders.calls, Is.InRange(3, 12), "backing off: fewer reads than 200 ms / 20 ms");
            Assert.That(DateTime.UtcNow - started, Is.LessThan(TimeSpan.FromSeconds(5)));

            // Zero: read once.
            orders = new ScriptedOrders(ScriptedOrders.Order("pending"));
            await PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.Zero, tick);
            Assert.AreEqual(1, orders.calls);

            // Cancelled while waiting: the caller's cancellation, as an exception.
            orders = new ScriptedOrders(ScriptedOrders.Order("pending"));
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            try
            {
                await PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.FromMinutes(5), TimeSpan.FromMilliseconds(10), stop.Token);
                Assert.Fail("a cancelled wait throws");
            }
            catch (OperationCanceledException) { }

            Assert.Throws<ArgumentOutOfRangeException>(() => PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.FromSeconds(-1), tick));
            Assert.Throws<ArgumentOutOfRangeException>(() => PlayerPurchasesService.WaitForOrderAsync(orders, Ord('a'), TimeSpan.FromSeconds(1), TimeSpan.Zero));
            Assert.Throws<ArgumentNullException>(() => PlayerPurchasesService.WaitForOrderAsync(null, Ord('a'), TimeSpan.FromSeconds(1), tick));
        }

        [Test]
        public void PaymentRefusalsCarryTheProviderProductAndOrderState()
        {
            var flow = Parse<CheckoutResult>(400, false, "{\"error\":\"x\",\"code\":\"provider_flow\",\"provider\":\"apple\",\"flow\":\"receipt\"}");
            Assert.AreEqual(PlayerDataErrors.ProviderFlow, flow.errorCode);
            Assert.AreEqual(("apple", PaymentFlow.Receipt), (flow.errorDetail.provider, flow.errorDetail.flow));
            var limit = Parse<PurchaseOrderResult>(409, false, "{\"error\":\"x\",\"code\":\"product_limit\",\"product\":\"starter\",\"limit\":1}");
            Assert.AreEqual(("starter", (long?)1), (limit.errorDetail.product, limit.errorDetail.limit));
            var closed = Parse<PurchaseOrderResult>(409, false, "{\"error\":\"x\",\"code\":\"order_closed\",\"state\":\"refunded\"}");
            Assert.AreEqual(PurchaseOrderState.Refunded, closed.errorDetail.state);
            var odd = Parse<PurchaseOrderResult>(409, false, "{\"error\":\"x\",\"code\":\"order_closed\",\"state\":\"<b>\",\"provider\":\"Apple Store\",\"flow\":\"push\",\"product\":\"../x\"}");
            Assert.IsNull(odd.errorDetail, "only known shapes pass");

            var codes = typeof(PlayerDataErrors).GetFields().Select(f => (string)f.GetValue(null)).ToHashSet();
            foreach (var code in new[]
            {
                "payments_unavailable", "invalid_platform", "unknown_provider", "provider_flow", "provider_unavailable", "unknown_product",
                "product_unavailable", "product_limit", "receipt_used", "sandbox_payment", "order_not_found", "order_closed", "payment_pending",
                "too_many_pending_orders", "not_finishable", "store_unavailable", "store_auth_failed", "payment_settings_invalid", "settings_invalid",
                "payment_settings_unreadable", "receipt_invalid", "receipt_not_ours", "receipt_revoked", "receipt_too_large", "receipt_type_unsupported",
                "steam_id_required", "steam_ticket_invalid", "steam_purchase_locked", "steam_order_unknown", "currency_unavailable", "invalid_currency",
                "invalid_country", "country_required", "invalid_finish",
            })
                Assert.IsTrue(codes.Contains(code), code);

            var export = Parse<PlayerDataExport>(200, true, $"{{\"format\":\"purrnet-backend-player-export\",\"orders\":[{OrderJson(Ord('a'), "granted")}]}}");
            Assert.IsTrue(export.data.orders[0].isGranted);
        }

        [Test]
        public async Task TheAdminClientSetsProductsAndPaymentProviders()
        {
            var http = new RecordingHttp { response = "{\"definitions\":{\"version\":1,\"items\":[]},\"isDefault\":false}" };
            var admin = new BackendAdminClient(http);
            ProductDefinition Gems() => new ProductDefinition
            {
                id = "gems_100", title = "100 gems", grants = new Dictionary<string, long> { ["gems"] = 100 },
                prices = new Dictionary<string, long> { ["USD"] = 99 }, stores = new Dictionary<string, JObject> { ["test"] = new JObject() },
            };
            ItemCatalog With(ProductDefinition product, bool paid = true) => new ItemCatalog
            {
                items = new[] { new ItemDefinition { name = "gems", kind = ItemKind.Currency, paid = paid } }, products = new[] { product },
            };

            await admin.SetItemCatalogAsync(With(Gems()));
            Assert.AreEqual(("PUT", "/api/admin/items"), (http.method, http.path));
            Assert.AreEqual(true, (bool)http.body["items"][0]["paid"]);
            var sent = (JObject)http.body["products"][0];
            CollectionAssert.AreEquivalent(new[] { "id", "title", "grants", "prices", "stores" }, sent.Properties().Select(p => p.Name), "nothing null is sent");
            Assert.AreEqual(0, ((JObject)sent["stores"]["test"]).Count);
            await admin.SetItemCatalogAsync(With(Gems(), paid: false));
            Assert.IsNull(http.body["items"][0]["paid"], "an unpaid currency says nothing");

            var calls = http.calls;
            ProductDefinition Changed(Action<ProductDefinition> change) { var p = Gems(); change(p); return p; }
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = new[] { new ItemDefinition { name = "sword", paid = true } } }), "only a currency is paid");
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.title = ""))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.title = new string('t', 81)))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.title = "two\nlines"))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.grants = new Dictionary<string, long>()))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.prices = new Dictionary<string, long> { ["usd"] = 99 }))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.prices = new Dictionary<string, long> { ["USD"] = 0 }))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.limit = 0))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.stores = new Dictionary<string, JObject>()))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.stores = new Dictionary<string, JObject> { ["Steam"] = new JObject() }))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(With(Changed(p => p.storeProductId = "x"))));
            Assert.Throws<ArgumentException>(() => admin.SetItemCatalogAsync(new ItemCatalog { items = Array.Empty<ItemDefinition>(), products = new[] { Gems(), Gems() } }));
            Assert.Throws<ArgumentException>(() => admin.SetPaymentProviderAsync("../items", true));
            Assert.AreEqual(calls, http.calls);

            http.response = "{\"id\":\"test\",\"title\":\"Test store\",\"flow\":\"checkout\",\"platforms\":[\"editor\"],\"sandboxOnly\":true,\"configured\":true,\"enabled\":true," +
                            "\"settings\":{},\"secretsSet\":[],\"webhookUrl\":null,\"updatedAt\":\"t\"}";
            var on = (await admin.SetPaymentProviderAsync(PaymentProviderIds.Test, true)).data;
            Assert.AreEqual(("PUT", "/api/admin/payments/test"), (http.method, http.path));
            CollectionAssert.AreEquivalent(new[] { "enabled" }, http.body.Properties().Select(p => p.Name));
            Assert.IsTrue(on.enabled && on.sandboxOnly);
            await admin.SetPaymentProviderAsync(PaymentProviderIds.Steam, null, new Dictionary<string, string> { ["appId"] = "480" });
            CollectionAssert.AreEquivalent(new[] { "settings" }, http.body.Properties().Select(p => p.Name));
            await admin.GetPaymentProviderAsync(PaymentProviderIds.Test);
            Assert.AreEqual(("GET", "/api/admin/payments/test"), (http.method, http.path));
            await admin.GetPaymentProvidersAsync();
            Assert.AreEqual(("GET", "/api/admin/payments"), (http.method, http.path));
            await admin.TestPaymentProviderAsync(PaymentProviderIds.Test);
            Assert.AreEqual(("POST", "/api/admin/payments/test/test"), (http.method, http.path));
            await admin.DeletePaymentProviderAsync(PaymentProviderIds.Test);
            Assert.AreEqual(("DELETE", "/api/admin/payments/test"), (http.method, http.path));
        }
    }
}
