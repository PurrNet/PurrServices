using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// A game calling a studio's cloud code function (<c>PurrServices.functions</c>): PurrNet Backend's
    /// <c>POST /api/functions/&lt;name&gt;</c> with <c>{ args }</c>, answering <c>{ result }</c> or 422 <c>function_error</c>
    /// with the studio's own code in <c>functionError</c>.
    /// </summary>
    public class FunctionsClientTests
    {
        sealed class RecordingHttp : ServiceHttp
        {
            public string method;
            public string path;
            public JObject body;
            public int calls;
            public string response = "{\"result\":null}";

            public RecordingHttp() : base(() => "http://localhost", () => "pk_pub_test", () => "test", () => "build", () => "session", () => null) { }

            public override Task<HttpResult<T>> SendAsync<T>(string requestMethod, string requestPath, object requestBody, CancellationToken cancellationToken = default)
            {
                calls++;
                method = requestMethod;
                path = requestPath;
                body = requestBody == null ? null : JObject.Parse(JsonConvert.SerializeObject(requestBody));
                return Task.FromResult(new HttpResult<T> { success = true, statusCode = 200, data = JsonConvert.DeserializeObject<T>(response) });
            }
        }

        sealed class Reward
        {
            public int gems;
            public int streak;
        }

        [Test]
        public async Task A_call_posts_its_arguments_to_the_function_and_reads_the_result()
        {
            var http = new RecordingHttp { response = "{\"result\":{\"gems\":10,\"streak\":1}}" };
            var functions = new FunctionsService(http);

            var answer = await functions.CallAsync<Reward>("claimDailyReward", new { day = 3 });

            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/functions/claimDailyReward", http.path);
            Assert.AreEqual(JObject.Parse("{\"args\":{\"day\":3}}"), http.body);
            Assert.IsTrue(answer.success);
            Assert.AreEqual(10, answer.data.result.gems);
            Assert.AreEqual(1, answer.data.result.streak);
        }

        [Test]
        public async Task A_call_without_arguments_sends_null_and_a_call_without_a_result_type_still_works()
        {
            var http = new RecordingHttp();
            var functions = new FunctionsService(http);

            await functions.CallAsync("ping");

            Assert.AreEqual(JObject.Parse("{\"args\":null}"), http.body);
        }

        [Test]
        public void A_name_no_function_can_have_is_refused_before_anything_is_sent()
        {
            var http = new RecordingHttp();
            var functions = new FunctionsService(http);
            foreach (var name in new[] { null, "", "_ping", "1st", "has-dash", "../admin", new string('a', 65) })
                Assert.Throws<ArgumentException>(() => functions.CallAsync<int>(name), name ?? "null");
            Assert.AreEqual(0, http.calls);
        }

        [Test]
        public async Task A_server_event_posts_its_name_player_and_data_and_reads_the_id()
        {
            var http = new RecordingHttp { response = "{\"id\":\"evt_abc\",\"type\":\"custom.matchEnded\"}" };
            var events = new ServerEventsClient(http);

            var sent = await events.SendAsync("matchEnded", new { placement = 1 }, "steam:76561198000000000");

            Assert.AreEqual("POST", http.method);
            Assert.AreEqual("/api/server/events", http.path);
            Assert.AreEqual(JObject.Parse("{\"name\":\"matchEnded\",\"playerId\":\"steam:76561198000000000\",\"data\":{\"placement\":1}}"), http.body);
            Assert.AreEqual("evt_abc", sent.data.id);
            Assert.AreEqual("custom.matchEnded", sent.data.type);

            // About nobody, no data: both left out.
            await events.SendAsync("seasonClosed");
            Assert.AreEqual(JObject.Parse("{\"name\":\"seasonClosed\"}"), http.body);
        }

        [Test]
        public void An_event_name_no_event_can_have_is_refused_before_anything_is_sent()
        {
            var http = new RecordingHttp();
            var events = new ServerEventsClient(http);
            foreach (var name in new[] { null, "", "custom.matchEnded", "match-ended", "_x", new string('a', 65) })
                Assert.Throws<ArgumentException>(() => events.SendAsync(name), name ?? "null");
            Assert.AreEqual(0, http.calls);
        }

        static HttpResult<object> Parse(int status, string body)
        {
            var method = typeof(ServiceHttp).GetMethod("ParseResponseBody", BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(typeof(object));
            return (HttpResult<object>)method.Invoke(null, new object[] { status, false, body, null });
        }

        [Test]
        public void A_refusal_carries_the_studios_code_apart_from_the_message()
        {
            var refused = Parse(422, "{\"error\":\"The function refused the call: already_claimed\",\"code\":\"function_error\",\"functionError\":\"already_claimed\"}");
            Assert.AreEqual(FunctionErrors.FunctionError, refused.errorCode);
            Assert.AreEqual("already_claimed", refused.errorDetail?.functionError);
            Assert.AreEqual("The function refused the call: already_claimed", refused.error);

            // Only a code's shape passes: nothing else an answer holds reaches the game this way.
            var odd = Parse(422, "{\"error\":\"x\",\"code\":\"function_error\",\"functionError\":\"<script>alert(1)</script>\"}");
            Assert.IsNull(odd.errorDetail?.functionError);
        }
    }
}
