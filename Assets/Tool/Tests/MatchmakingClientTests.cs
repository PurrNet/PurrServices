using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine.Networking;

namespace PurrNet.Services.Tests
{
    public class MatchmakingClientTests
    {
        sealed class RecordingHttp : ServiceHttp
        {
            public string method;
            public string path;
            public JObject body;
            public CancellationToken token;
            public string response = "{}";
            public RecordingHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => "session", () => null) { }
            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                method = requestMethod; path = requestPath; token = cancellationToken;
                body = requestBody == null ? null : JObject.Parse(JsonConvert.SerializeObject(requestBody));
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(response) });
            }
        }

        [Test]
        public async Task TicketRetryRetainsIdentityAndDoesNotSerializeRatingsOrSessions()
        {
            var http = new RecordingHttp(); var client = new MatchmakingService(http);
            var request = new MatchmakingTicketRequest { queueId = "ranked", requestId = "same-retry-id", partySize = 2, latencies = new Dictionary<string, float> { ["eu"] = 32.5f } };
            await client.CreateTicketAsync(request);
            var first = http.body.ToString();
            await client.CreateTicketAsync(request);
            Assert.AreEqual(first, http.body.ToString());
            Assert.AreEqual("/api/matchmaking/tickets", http.path);
            CollectionAssert.AreEquivalent(new[] { "queueId", "requestId", "partySize", "latencies" }, http.body.Properties().Select(p => p.Name));
            Assert.AreEqual(32.5f, (float)http.body["latencies"]["eu"]);
            Assert.Throws<ArgumentException>(() => client.CreateTicketAsync(new MatchmakingTicketRequest { queueId = "ranked" }));
        }

        [Test]
        public async Task PartyJoinAndCancellationUsePlayerEndpointsAndForwardCancellation()
        {
            var http = new RecordingHttp(); var client = new MatchmakingService(http);
            using var stop = new CancellationTokenSource();
            await client.JoinTicketAsync("ticket", "invitation", new Dictionary<string, float> { ["eu"] = 40 }, stop.Token);
            Assert.AreEqual("/api/matchmaking/tickets/ticket/join", http.path);
            Assert.AreEqual(stop.Token, http.token);
            CollectionAssert.AreEquivalent(new[] { "inviteCode", "latencies" }, http.body.Properties().Select(p => p.Name));
            await client.CancelTicketAsync("ticket", stop.Token);
            Assert.AreEqual("DELETE", http.method); Assert.IsNull(http.body);
            Assert.AreEqual(stop.Token, http.token);
        }

        [Test]
        public async Task ConnectionPublishNeverEchoesAdmissionTokenOrHostId()
        {
            var http = new RecordingHttp();
            var connection = new MatchmakingConnection { serverAddress = "room", serverPort = 0, connectionToken = "private-token", hostId = "host" };
            await new MatchmakingService(http).PublishConnectionAsync("match", connection);
            CollectionAssert.AreEquivalent(new[] { "serverAddress", "serverPort" }, ((JObject)http.body["connection"]).Properties().Select(p => p.Name));
            Assert.IsFalse(http.body.ToString().Contains("private-token"));
            await new MatchmakingServerClient(http).PublishConnectionAsync("match", "claim", connection);
            Assert.AreEqual("/api/matchmaking/server/matches/match/connection", http.path);
            Assert.AreEqual("claim", (string)http.body["claimToken"]);
            Assert.IsFalse(http.body.ToString().Contains("private-token"));
        }

        [Test]
        public async Task DrawAlwaysSerializesExplicitNullAndNeverClientRatings()
        {
            var http = new RecordingHttp(); var client = new MatchmakingService(http);
            var previous = JsonConvert.DefaultSettings;
            try
            {
                JsonConvert.DefaultSettings = () => new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore };
                await client.SubmitResultAsync("match", "stable-result", null);
                Assert.AreEqual(JTokenType.Null, http.body["winningTeam"].Type);
                CollectionAssert.AreEquivalent(new[] { "resultId", "winningTeam" }, http.body.Properties().Select(p => p.Name));
            }
            finally { JsonConvert.DefaultSettings = previous; }
            Assert.Throws<ArgumentOutOfRangeException>(() => client.SubmitResultAsync("match", "result", -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => client.SubmitResultAsync("match", "result", 16));
        }

        [Test]
        public async Task DedicatedClaimsOmitAbsentFiltersAndRenewWithFencingToken()
        {
            var http = new RecordingHttp(); var client = new MatchmakingServerClient(http);
            await client.ClaimAsync("worker");
            Assert.AreEqual("/api/matchmaking/server/claims", http.path);
            CollectionAssert.AreEquivalent(new[] { "workerId" }, http.body.Properties().Select(p => p.Name));
            await client.ClaimAsync("worker", "ranked", "eu");
            Assert.AreEqual("ranked", (string)http.body["queueId"]);
            Assert.AreEqual("eu", (string)http.body["region"]);
            await client.RenewClaimAsync("match", "worker", "fence");
            Assert.AreEqual("match", (string)http.body["matchId"]);
            Assert.AreEqual("fence", (string)http.body["claimToken"]);
        }

        [Test]
        public async Task AdmissionAndResultsUseDifferentPlayerAndServerAuthorities()
        {
            var http = new RecordingHttp(); var player = new MatchmakingService(http); var server = new MatchmakingServerClient(http);
            await player.VerifyAdmissionAsync("match", "steam:1", "proof");
            Assert.AreEqual("/api/matchmaking/matches/match/verify", http.path);
            await server.VerifyAdmissionAsync("match", "steam:1", "proof");
            Assert.AreEqual("/api/matchmaking/server/matches/match/verify", http.path);
            Assert.AreEqual("steam:1", (string)http.body["playerId"]);
            Assert.AreEqual("proof", (string)http.body["connectionToken"]);
            await server.SubmitResultAsync("match", "result", 1);
            Assert.AreEqual("/api/matchmaking/server/matches/match/result", http.path);
            await server.CancelMatchAsync("match", MatchmakingCancellationReason.ServerUnavailable);
            Assert.AreEqual("/api/matchmaking/server/matches/match/cancel", http.path);
            Assert.AreEqual("server_unavailable", (string)http.body["reason"]);
        }

        [Test]
        public async Task IdentifiersCannotInjectAPathOrQuery()
        {
            var http = new RecordingHttp(); var client = new MatchmakingService(http);
            await client.GetTicketAsync("ticket/../../server?x=1");
            Assert.AreEqual("/api/matchmaking/tickets/ticket%2F..%2F..%2Fserver%3Fx%3D1", http.path);
            await client.GetRatingAsync("queue&other=1");
            Assert.AreEqual("/api/matchmaking/ratings?queueId=queue%26other%3D1", http.path);
        }

        [Test]
        public void MatchResponsesPreserveNestedTeamsNullableConnectionAndPrivateAdmission()
        {
            const string json = "{\"id\":\"m\",\"state\":\"allocating\",\"teams\":[[{\"playerId\":\"a\",\"partyId\":\"p\",\"accepted\":true}],[{\"playerId\":\"b\",\"accepted\":false}]],\"connection\":null,\"deadline\":\"2026-11-01T12:00:00Z\"}";
            var match = JsonConvert.DeserializeObject<MatchmakingMatchData>(json);
            Assert.IsNull(match.connection);
            Assert.AreEqual("a", match.teams[0][0].playerId); Assert.IsTrue(match.teams[0][0].accepted);
            Assert.AreEqual("b", match.teams[1][0].playerId); Assert.IsFalse(match.teams[1][0].accepted);
            Assert.AreEqual("2026-11-01T12:00:00Z", match.deadline);
            Assert.IsNull(JsonConvert.DeserializeObject<MatchmakingClaim>("{\"match\":null}").match);
            Assert.IsNull(JsonConvert.DeserializeObject<MatchmakingAdmission>("{\"valid\":false}").team);
            Assert.IsNull(JsonConvert.DeserializeObject<MatchmakingResult>("{\"winningTeam\":null}").winningTeam);
        }

        [Test]
        public void QueueTypesShapesAndRelayRegionsAreReadFromTheService()
        {
            const string queues = "{\"queues\":[{\"id\":\"quick-play\",\"name\":\"Quick play\",\"regionSource\":\"relay\",\"regions\":[\"eu-central\",\"us-east\"],"
                + "\"config\":{\"mode\":\"casual\",\"teams\":1,\"teamSize\":4,\"minTeamSize\":2,\"fillSeconds\":20,\"hosting\":\"player-hosted\",\"regions\":[]}},"
                + "{\"id\":\"ranked\",\"name\":\"Ranked\",\"regionSource\":\"queue\",\"regions\":[\"eu\"],"
                + "\"config\":{\"mode\":\"competitive\",\"teams\":2,\"teamSize\":2,\"minTeamSize\":2,\"hosting\":\"dedicated\",\"regions\":[\"eu\"]}}]}";
            var list = JsonConvert.DeserializeObject<MatchmakingQueueList>(queues).queues;
            Assert.IsTrue(list[0].usesRelayRegions);
            CollectionAssert.AreEqual(new[] { "eu-central", "us-east" }, list[0].regions);
            Assert.AreEqual(MatchmakingModes.Casual, list[0].config.mode);
            Assert.AreEqual(1, list[0].config.teams); Assert.AreEqual(4, list[0].config.teamSize); Assert.AreEqual(2, list[0].config.minTeamSize);
            Assert.IsFalse(list[1].usesRelayRegions);
            Assert.AreEqual(MatchmakingModes.Competitive, list[1].config.mode);

            const string match = "{\"id\":\"m\",\"state\":\"allocating\",\"mode\":\"casual\",\"hosting\":\"player-hosted\",\"region\":\"eu-central\",\"teamSize\":4,"
                + "\"teams\":[[{\"playerId\":\"a\",\"accepted\":true},{\"playerId\":\"b\",\"accepted\":true},{\"playerId\":\"c\",\"accepted\":true}]]}";
            var group = JsonConvert.DeserializeObject<MatchmakingMatchData>(match);
            Assert.IsTrue(group.isCasual); Assert.IsTrue(group.isPlayerHosted);
            Assert.AreEqual(1, group.teams.Length, "a one-group match has no second team");
            Assert.AreEqual(3, group.teams[0].Length); Assert.AreEqual(4, group.teamSize, "it started one short of full");
            Assert.IsFalse(JsonConvert.SerializeObject(group).Contains("isCasual"), "helpers are not wire fields");

            const string freeForAll = "{\"id\":\"f\",\"state\":\"active\",\"mode\":\"casual\",\"teamSize\":1,\"maxTeams\":8,"
                + "\"teams\":[[{\"playerId\":\"a\"}],[{\"playerId\":\"b\"}],[{\"playerId\":\"c\"}]]}";
            var ffa = JsonConvert.DeserializeObject<MatchmakingMatchData>(freeForAll);
            Assert.AreEqual(3, ffa.teams.Length, "three of eight sides started");
            Assert.AreEqual(8, ffa.maxTeams); Assert.AreEqual("c", ffa.teams[2][0].playerId);
        }

        [TestCase("pk_pub_client")]
        [TestCase("pk_user")]
        [TestCase("")]
        [TestCase(null)]
        public void TrustedClientRejectsNonSecretConfiguration(string key)
        {
            Assert.Throws<ArgumentException>(() => new MatchmakingServerClient("https://example.test", key));
        }

        [Test]
        public void CapturedContextRetainsOriginalIdentityAfterLoginAndScopeChange()
        {
            var session = "first-session"; var scope = "first-scope"; var apiKey = "first-key"; var compatibility = "first-build";
            var original = new ServiceHttp(() => "https://example.test", () => apiKey, () => scope, () => compatibility, () => session, () => null);
            original.timeoutSeconds = 9;
            var captured = original.CaptureContext();
            session = "second-session"; scope = "second-scope"; apiKey = "second-key"; compatibility = "second-build";
            var request = new ServiceRequest { method = "GET", url = "https://example.test" };
            typeof(ServiceHttp).GetMethod("SetHeaders", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(captured, new object[] { request });
            string Header(string name) => request.headers.Find(h => h.Key == name).Value;
            Assert.AreEqual("Bearer first-key", Header("Authorization"));
            Assert.AreEqual("first-session", Header("X-Player-Session"));
            Assert.AreEqual("first-scope", Header("X-Purr-Scope"));
            Assert.AreEqual("first-build", Header("X-Purr-Lobby-Compatibility"));
            Assert.AreEqual(9, captured.timeoutSeconds);
        }

        [Test]
        public void CancellationBeforeSendDoesNotBuildUrlOrTouchUnityNetworking()
        {
            var http = new ServiceHttp(() => throw new Exception("Must not build a URL"), () => null, () => null, () => null, () => null, () => null);
            using var stop = new CancellationTokenSource(); stop.Cancel();
            // Not Assert.CatchAsync, which Unity 2022.3's test framework doesn't have. It ends before it sends anything.
            Assert.Catch<OperationCanceledException>(() => http.GetAsync<object>("/test", stop.Token).GetAwaiter().GetResult());
            Assert.Throws<ArgumentOutOfRangeException>(() => http.timeoutSeconds = 0);
            Assert.Throws<ArgumentOutOfRangeException>(() => http.timeoutSeconds = 301);
        }

        static HttpResult<MatchmakingMatchData> ParseResponse(int status, bool succeeded, string body)
        {
            var method = typeof(ServiceHttp).GetMethod("ParseResponseBody", BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(typeof(MatchmakingMatchData));
            return (HttpResult<MatchmakingMatchData>)method.Invoke(null, new object[] { status, succeeded, body, null });
        }

        [Test]
        public void MalformedSuccessDoesNotExposeValuesFromParserExceptions()
        {
            var response = ParseResponse(200, true, "{\"connection\":{\"serverPort\":\"private-admission-token\"}}");
            Assert.IsFalse(response.success);
            Assert.AreEqual(ClientErrors.InvalidResponse, response.errorCode);
            StringAssert.StartsWith("The service answered (HTTP 200) with something this client could not read.", response.error);
            StringAssert.DoesNotContain("private-admission-token", response.error);
            Assert.IsNull(response.data);
        }

        [TestCase("{\"connectionToken\":\"private-admission-token\"}")]
        [TestCase("{\"error\":{\"connectionToken\":\"private-admission-token\"}}")]
        [TestCase("<html>private-admission-token</html>")]
        [TestCase("null")]
        [TestCase(null)]
        public void MalformedErrorsDoNotExposeRawResponseBodies(string body)
        {
            var response = ParseResponse(503, false, body);
            Assert.IsFalse(response.success);
            StringAssert.StartsWith("The service is unavailable right now (HTTP 503, without a reason)", response.error);
            StringAssert.DoesNotContain("private-admission-token", response.error);
            Assert.AreEqual(503, response.statusCode);
        }

        [Test]
        public void StructuredErrorKeepsOnlyTheServiceMessage()
        {
            var response = ParseResponse(409, false, "{\"error\":\"The match is not ready\",\"connectionToken\":\"private-admission-token\"}");
            Assert.AreEqual("The match is not ready", response.error);
            Assert.IsFalse(response.success);
        }

        [TestCase("17", 17)]
        [TestCase("999999", 86400)]
        [TestCase("invalid", 0)]
        [TestCase(null, 0)]
        public void RetryAfterIsBoundedAndMalformedValuesAreIgnored(string header, int expected)
        {
            var parsed = typeof(ServiceHttp).GetMethod("ParseRetryAfter", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { header });
            Assert.AreEqual(expected, parsed);
        }
    }
}
