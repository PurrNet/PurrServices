using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using PurrNet.Services.Editor;

namespace PurrNet.Services.Tests
{
    /// <summary>
    /// Every failure a game or the editor sees says what went wrong and what to do, with a code apart from the message:
    /// the backend's own message and details pass through untouched, and a failure on this side of the network (no
    /// connection, a timeout, nothing configured, an answer this client cannot read) has its own code too.
    /// </summary>
    public class ErrorClarityTests
    {
        sealed class FixedTransport : IServiceTransport
        {
            readonly Func<ServiceResponse> _answer;
            public int sent;

            public FixedTransport(Func<ServiceResponse> answer) => _answer = answer;

            public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
            {
                sent++;
                return Task.FromResult(_answer());
            }
        }

        static ServiceHttp Http(FixedTransport transport, string baseUrl = "https://backend.example.test", bool secure = true) =>
            new ServiceHttp(() => baseUrl, () => "pk_pub_test", () => "production", () => "build", () => "pes_session", () => null, transport)
            {
                requireSecureTransport = secure
            };

        static ServiceResponse Json(int status, string body, string retryAfter = null) =>
            new ServiceResponse(status, status >= 200 && status < 300, Encoding.UTF8.GetBytes(body),
                retryAfter == null ? null : new Dictionary<string, string> { ["Retry-After"] = retryAfter });

        [Test]
        public async Task No_connection_has_its_own_code_and_names_the_host_it_tried()
        {
            var transport = new FixedTransport(ServiceResponse.Unreachable);
            var result = await Http(transport).GetAsync<object>("/api/data");

            Assert.IsFalse(result.success);
            Assert.AreEqual(0, result.statusCode);
            Assert.AreEqual("unreachable", result.errorCode);
            StringAssert.Contains("backend.example.test", result.error);
            StringAssert.Contains("internet connection", result.error);
            // Never the path, a key or the session.
            StringAssert.DoesNotContain("/api/data", result.error);
            StringAssert.DoesNotContain("pk_pub_test", result.error);
            StringAssert.DoesNotContain("pes_session", result.error);
        }

        [Test]
        public async Task A_timeout_is_told_apart_from_no_connection_and_warns_a_write_may_have_landed()
        {
            var timedOut = typeof(ServiceResponse).GetMethod("TimedOut", BindingFlags.Public | BindingFlags.Static);
            Assert.IsNotNull(timedOut, "A transport has no way to say the request timed out");
            var transport = new FixedTransport(() => (ServiceResponse)timedOut.Invoke(null, null));
            var http = Http(transport);
            http.timeoutSeconds = 7;
            var result = await http.PostAsync<object>("/api/data", new { a = 1 });

            Assert.AreEqual("request_timeout", result.errorCode);
            StringAssert.Contains("7 seconds", result.error);
            StringAssert.Contains("may still have", result.error);
        }

        [Test]
        public async Task No_backend_address_says_nothing_is_configured_not_that_https_is_required()
        {
            var transport = new FixedTransport(() => Json(200, "{}"));
            var result = await Http(transport, baseUrl: "").GetAsync<object>("/api/data");

            Assert.AreEqual(0, transport.sent);
            Assert.AreEqual("not_configured", result.errorCode);
            StringAssert.DoesNotContain("HTTPS", result.error);
            StringAssert.Contains("PurrServices", result.error);
        }

        [Test]
        public async Task Plain_http_to_another_machine_is_refused_with_its_own_code()
        {
            var transport = new FixedTransport(() => Json(200, "{}"));
            var result = await Http(transport, baseUrl: "http://backend.example.test").GetAsync<object>("/api/data");

            Assert.AreEqual(0, transport.sent);
            Assert.AreEqual("insecure_transport", result.errorCode);
            StringAssert.Contains("HTTPS", result.error);
        }

        [Test]
        public async Task An_answer_this_client_cannot_read_has_its_own_code()
        {
            var transport = new FixedTransport(() => Json(200, "<html>proxy login</html>"));
            var result = await Http(transport).GetAsync<Dictionary<string, int>>("/api/data");

            Assert.IsFalse(result.success);
            Assert.AreEqual("invalid_response", result.errorCode);
            StringAssert.DoesNotContain("proxy login", result.error);
        }

        [Test]
        public async Task A_failure_without_a_json_body_still_says_what_to_do()
        {
            var transport = new FixedTransport(() => Json(502, "<html>Bad gateway</html>"));
            var result = await Http(transport).GetAsync<object>("/api/data");

            Assert.AreEqual(502, result.statusCode);
            Assert.IsNull(result.errorCode);
            StringAssert.Contains("HTTP 502", result.error);
            StringAssert.Contains("again in a moment", result.error);
            StringAssert.DoesNotContain("Bad gateway", result.error);
        }

        [Test]
        public async Task The_backends_message_code_details_and_retry_after_all_reach_the_game()
        {
            var transport = new FixedTransport(() => Json(503,
                "{\"error\":\"PurrNet's hosted functions are at capacity; the function did not run. Try again in 30 seconds.\",\"code\":\"hosting_busy\"}", "30"));
            var result = await new FunctionsService(Http(transport)).CallAsync<int>("claimDailyReward");

            Assert.AreEqual(503, result.statusCode);
            Assert.AreEqual("hosting_busy", result.errorCode);
            Assert.AreEqual(30, result.retryAfterSeconds);
            Assert.AreEqual("PurrNet's hosted functions are at capacity; the function did not run. Try again in 30 seconds.", result.error);
        }

        [Test]
        public void The_new_function_codes_are_named_for_game_code()
        {
            var expected = new Dictionary<string, string>
            {
                ["Paused"] = "functions_paused",
                ["HostingBusy"] = "hosting_busy",
                ["Waking"] = "function_waking",
                ["HostingUnavailable"] = "hosting_unavailable",
            };
            foreach (var pair in expected)
            {
                var field = typeof(FunctionErrors).GetField(pair.Key, BindingFlags.Public | BindingFlags.Static);
                Assert.IsNotNull(field, "FunctionErrors." + pair.Key);
                Assert.AreEqual(pair.Value, field.GetValue(null));
            }
        }

        [Test]
        public void The_client_side_codes_are_named_for_game_code()
        {
            var type = typeof(ServiceHttp).Assembly.GetType("PurrNet.Services.ClientErrors");
            Assert.IsNotNull(type, "ClientErrors");
            var expected = new Dictionary<string, string>
            {
                ["Unreachable"] = "unreachable",
                ["Timeout"] = "request_timeout",
                ["NotConfigured"] = "not_configured",
                ["InsecureTransport"] = "insecure_transport",
                ["InvalidResponse"] = "invalid_response",
            };
            foreach (var pair in expected)
                Assert.AreEqual(pair.Value, type.GetField(pair.Key, BindingFlags.Public | BindingFlags.Static)?.GetValue(null), "ClientErrors." + pair.Key);
        }

        [Test]
        public void A_quota_answer_says_whether_the_project_or_the_account_ran_out()
        {
            var method = typeof(ServiceHttp).GetMethod("ParseResponseBody", BindingFlags.Static | BindingFlags.NonPublic).MakeGenericMethod(typeof(object));
            var result = (HttpResult<object>)method.Invoke(null, new object[]
            {
                429, false, "{\"error\":\"quota\",\"code\":\"function_quota_exceeded\",\"scope\":\"account\",\"used\":5,\"limit\":5}", "3600"
            });
            var scope = typeof(ServiceErrorDetail).GetField("scope");
            Assert.IsNotNull(scope, "ServiceErrorDetail.scope");
            Assert.AreEqual("account", scope.GetValue(result.errorDetail));

            var odd = (HttpResult<object>)method.Invoke(null, new object[]
            {
                429, false, "{\"error\":\"quota\",\"code\":\"function_quota_exceeded\",\"scope\":\"<b>x</b>\",\"used\":5}", null
            });
            Assert.IsNull(scope.GetValue(odd.errorDetail));
        }

        [Test]
        public async Task A_refused_sign_in_keeps_the_code_status_and_wait()
        {
            var transport = new FixedTransport(() => Json(429, "{\"error\":\"Too many sign-ins from this device; try again in a minute\",\"code\":\"rate_limited\"}", "60"));
            var auth = (AuthService)Activator.CreateInstance(typeof(AuthService), BindingFlags.NonPublic | BindingFlags.Instance, null,
                new object[] { Http(transport, secure: false) }, null);

            object result = await auth.LoginAsync("system-uuid", new Dictionary<string, string> { ["deviceId"] = "abc" });

            Assert.AreEqual("Too many sign-ins from this device; try again in a minute", ((AuthResult)result).error);
            Assert.AreEqual("rate_limited", typeof(AuthResult).GetField("errorCode")?.GetValue(result), "AuthResult.errorCode");
            Assert.AreEqual(429, typeof(AuthResult).GetField("statusCode")?.GetValue(result), "AuthResult.statusCode");
            Assert.AreEqual(60, typeof(AuthResult).GetField("retryAfterSeconds")?.GetValue(result), "AuthResult.retryAfterSeconds");
        }

        // The editor's deploy UI (PurrBackend window).

        static EditorHostingClient Editor(Func<EditorHostingClient.Request, EditorHostingClient.Response> answer) =>
            new EditorHostingClient("https://purrnet.example.test/", () => "pes_" + new string('a', 64), request => Task.FromResult(answer(request)));

        [Test]
        public async Task The_editor_names_the_site_it_could_not_reach_and_why()
        {
            var client = new EditorHostingClient("https://purrnet.example.test/", () => "pes_" + new string('a', 64),
                request => throw new InvalidOperationException("Cannot resolve destination host"));
            var result = await client.VersionsAsync("p1abcdef", "production");

            Assert.AreEqual("unreachable", result.code);
            StringAssert.Contains("purrnet.example.test", result.error);
            StringAssert.Contains("Cannot resolve destination host", result.error);

            var noAnswer = await Editor(_ => new EditorHostingClient.Response { status = 0 }).VersionsAsync("p1abcdef", "production");
            Assert.AreEqual("unreachable", noAnswer.code);
            StringAssert.Contains("purrnet.example.test", noAnswer.error);
        }

        [Test]
        public async Task The_editor_reads_an_answer_it_cannot_use_as_its_own_failure_not_as_an_http_code()
        {
            var result = await Editor(_ => new EditorHostingClient.Response { status = 200, text = "[1,2]" }).VersionsAsync("p1abcdef", "production");

            Assert.IsFalse(result.ok);
            Assert.AreEqual("invalid_response", result.code);
            StringAssert.Contains("update PurrServices", result.error);
        }

        [Test]
        public async Task The_editor_says_what_to_do_about_a_failure_without_a_json_body()
        {
            var result = await Editor(_ => new EditorHostingClient.Response { status = 502, text = "<html>Bad gateway</html>" }).VersionsAsync("p1abcdef", "production");

            Assert.AreEqual("http_502", result.code);
            StringAssert.Contains("HTTP 502", result.error);
            StringAssert.Contains("again in a moment", result.error);
        }

        [Test]
        public async Task A_deploy_waits_as_long_as_the_backend_asks_while_hosting_is_prepared()
        {
            var retryAfter = typeof(EditorHostingClient.Response).GetField("retryAfterSeconds");
            Assert.IsNotNull(retryAfter, "EditorHostingClient.Response.retryAfterSeconds");
            var sent = 0;
            var waits = new List<int>();
            var client = new EditorHostingClient("http://127.0.0.1:47614/", () => "pes_key", request =>
            {
                sent++;
                var response = sent < 2
                    ? new EditorHostingClient.Response { status = 503, text = "{\"code\":\"hosting_preparing\",\"error\":\"preparing\"}" }
                    : new EditorHostingClient.Response { status = 200, text = "{\"version\":\"1\",\"live\":\"1\"}" };
                if (sent < 2) retryAfter.SetValue(response, 45);
                return Task.FromResult(response);
            });
            var result = await client.DeployWhenReadyAsync("p1abcdef", "production", new List<FunctionsFolders.SourceFile>(), null, seconds =>
            {
                waits.Add(seconds);
                return Task.CompletedTask;
            });

            Assert.IsTrue(result.ok, result.error);
            CollectionAssert.AreEqual(new[] { 45 }, waits);
        }
    }
}
