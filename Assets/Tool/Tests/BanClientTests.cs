using System;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace PurrNet.Services.Tests
{
    /// <summary>A game server bans a player id with the secret key; a ban outlives the account and binds the id.</summary>
    public class BanClientTests
    {
        sealed class RecordingHttp : ServiceHttp
        {
            public string method;
            public string path;
            public JObject body;
            public int calls;
            public string response = "{}";

            public RecordingHttp() : base(() => "http://localhost", () => "sk_test", () => "test", () => "build", () => null, () => null) { }

            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                calls++; method = requestMethod; path = requestPath;
                // Dates stay the text that is sent (JObject.Parse would turn them into DateTime).
                body = requestBody == null ? null
                    : JObject.Load(new JsonTextReader(new System.IO.StringReader(JsonConvert.SerializeObject(requestBody))) { DateParseHandling = DateParseHandling.None });
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(response) });
            }
        }

        [Test]
        public async Task A_server_bans_for_a_time_or_for_good_reads_the_ban_and_lifts_it()
        {
            var http = new RecordingHttp { response = "{\"banned\":true,\"expiresAt\":\"2030-01-02T03:04:05.000Z\"}" };
            var server = new PlayerServerClient(http);

            var timed = await server.BanAsync("steam:76561198000000001", new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Utc));
            Assert.IsTrue(timed.data.banned);
            Assert.AreEqual("PUT", http.method);
            Assert.AreEqual("/api/server/players/steam%3A76561198000000001/ban", http.path);
            Assert.AreEqual("2030-01-02T03:04:05.000Z", (string)http.body["expiresAt"]);

            http.response = "{\"banned\":true,\"expiresAt\":null}";
            await server.BanAsync("steam:76561198000000001", null);
            Assert.AreEqual(JTokenType.Null, http.body["expiresAt"].Type, "null is for good, and is sent");

            var read = await server.GetBanAsync("steam:76561198000000001");
            Assert.AreEqual("GET", http.method);
            Assert.IsTrue(read.data.banned); Assert.IsNull(read.data.expiresAt);

            http.response = "{\"lifted\":true}";
            Assert.IsTrue((await server.LiftBanAsync("steam:76561198000000001")).data.lifted);
            Assert.AreEqual("DELETE", http.method);

            Assert.AreEqual("player_banned", PlayerDataErrors.PlayerBanned);
            var sent = http.calls;
            Assert.Throws<ArgumentException>(() => server.BanAsync("not an id", null));
            Assert.Throws<ArgumentException>(() => server.BanAsync("steam:1", new DateTime(2030, 1, 1)), "a time must say it is UTC");
            Assert.AreEqual(sent, http.calls);
        }
    }
}
