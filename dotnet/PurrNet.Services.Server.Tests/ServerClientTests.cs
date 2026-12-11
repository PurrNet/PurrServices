using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PurrNet.Services;
using Xunit;

// The trusted-server client outside Unity (PurrNet.Services.Server): the same PlayerServerClient a Unity dedicated server
// uses, over HttpClient. Each test runs a real HTTP server on this machine and checks what arrives there and what the
// client makes of the answer.

public sealed class FakeBackend : IAsyncDisposable
{
    readonly WebApplication _app;
    public readonly ConcurrentQueue<Seen> requests = new ConcurrentQueue<Seen>();
    public Func<HttpContext, Task> handler = context => context.Response.WriteAsync("{}");

    public sealed class Seen
    {
        public string method;
        public string path;
        public Dictionary<string, string> headers;
        public string body;
        public int thread;
    }

    FakeBackend(WebApplication app) => _app = app;

    public string url => _app.Urls.First();

    public static async Task<FakeBackend> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var backend = new FakeBackend(app);
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            backend.requests.Enqueue(new Seen
            {
                method = context.Request.Method,
                // As sent, escapes included (Request.Path is decoded).
                path = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>().RawTarget,
                headers = context.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                body = await reader.ReadToEndAsync(),
            });
            context.Response.ContentType = "application/json";
            await backend.handler(context);
        });
        await app.StartAsync();
        return backend;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public class ServerClientTests
{
    const string Secret = "sk_test_secret";
    const string Player = "steam:76561198000000000";

    [Fact]
    public async Task A_write_carries_the_key_and_scope_and_the_value_as_JSON()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = c => c.Response.WriteAsync("{\"key\":\"coins\",\"version\":3}");
        var client = new PlayerServerClient(backend.url, Secret, "editor");

        var result = await client.Data(Player).SetAsync("coins", 50);

        Assert.True(result.success, result.error);
        Assert.Equal(3, result.data.version);
        Assert.True(backend.requests.TryDequeue(out var seen));
        Assert.Equal("PUT", seen.method);
        Assert.Equal("/api/server/players/steam%3A76561198000000000/data/coins", seen.path);
        Assert.Equal("Bearer " + Secret, seen.headers["Authorization"]);
        Assert.Equal("editor", seen.headers["X-Purr-Scope"]);
        Assert.StartsWith("application/json", seen.headers["Content-Type"]);
        Assert.Equal("{\"value\":50}", seen.body);
        Assert.False(seen.headers.ContainsKey("X-Player-Session"), "a server sends no player session");
    }

    [Fact]
    public async Task A_server_calls_a_function_for_a_player_or_for_none_and_reads_its_result_and_refusal()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = c => c.Response.WriteAsync("{\"result\":{\"gems\":30}}");
        var client = new PlayerServerClient(backend.url, Secret, "production");

        var forPlayer = await client.Functions.CallAsync<Dictionary<string, int>>("rewardMatch", new { won = true }, Player);
        Assert.True(forPlayer.success, forPlayer.error);
        Assert.Equal(30, forPlayer.data.result["gems"]);
        Assert.True(backend.requests.TryDequeue(out var seen));
        Assert.Equal(("POST", "/api/server/functions/rewardMatch"), (seen.method, seen.path));
        Assert.Equal("Bearer " + Secret, seen.headers["Authorization"]);
        Assert.Equal("{\"args\":{\"won\":true},\"playerId\":\"steam:76561198000000000\"}", seen.body);

        await client.Functions.CallAsync("tick");
        Assert.True(backend.requests.TryDequeue(out var noPlayer));
        Assert.Equal("{\"args\":null}", noPlayer.body);

        backend.handler = async c =>
        {
            c.Response.StatusCode = 422;
            await c.Response.WriteAsync("{\"error\":\"The function refused the call: match_unknown\",\"code\":\"function_error\",\"functionError\":\"match_unknown\"}");
        };
        var refused = await client.Functions.CallAsync("rewardMatch", null, Player);
        Assert.Equal((FunctionErrors.FunctionError, "match_unknown"), (refused.errorCode, refused.errorDetail?.functionError));
        backend.handler = async c =>
        {
            c.Response.StatusCode = 429;
            c.Response.Headers["Retry-After"] = "86400";
            await c.Response.WriteAsync("{\"error\":\"This project has used its cloud code calls this month\",\"code\":\"function_quota_exceeded\",\"scope\":\"project\",\"used\":1000000,\"limit\":1000000,\"resetsAt\":\"2026-12-01T00:00:00.000Z\",\"retry_after_seconds\":86400}");
        };
        var spent = await client.Functions.CallAsync("rewardMatch", null, Player);
        Assert.Equal(FunctionErrors.QuotaExceeded, spent.errorCode);
        Assert.Equal((1_000_000L, 1_000_000L, "2026-12-01T00:00:00.000Z", 86400), (spent.errorDetail?.used, spent.errorDetail?.limit, spent.errorDetail?.resetsAt, spent.retryAfterSeconds));

        // Refused before any request: thrown, not a task that fails.
        Assert.Throws<ArgumentException>(() => { _ = client.Functions.CallAsync("../admin"); });
    }

    [Fact]
    public async Task A_server_sends_a_custom_event_about_a_player_or_nobody_and_reads_its_id()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = async c =>
        {
            c.Response.StatusCode = 202;
            await c.Response.WriteAsync("{\"id\":\"evt_abc\",\"type\":\"custom.matchEnded\"}");
        };
        var client = new PlayerServerClient(backend.url, Secret, "production");

        var sent = await client.Events.SendAsync("matchEnded", new { placement = 1, mode = "duo" }, Player);
        Assert.True(sent.success, sent.error);
        Assert.Equal((202, "evt_abc", "custom.matchEnded"), (sent.statusCode, sent.data.id, sent.data.type));
        Assert.True(backend.requests.TryDequeue(out var seen));
        Assert.Equal(("POST", "/api/server/events"), (seen.method, seen.path));
        Assert.Equal("Bearer " + Secret, seen.headers["Authorization"]);
        Assert.Equal("production", seen.headers["X-Purr-Scope"]);
        Assert.Equal("{\"name\":\"matchEnded\",\"playerId\":\"steam:76561198000000000\",\"data\":{\"placement\":1,\"mode\":\"duo\"}}", seen.body);

        // Nobody and no data: both left out, not null.
        await client.Events.SendAsync("seasonClosed");
        Assert.True(backend.requests.TryDequeue(out var bare));
        Assert.Equal("{\"name\":\"seasonClosed\"}", bare.body);

        backend.handler = async c =>
        {
            c.Response.StatusCode = 413;
            await c.Response.WriteAsync("{\"error\":\"An event's data may take at most 4096 bytes as JSON\",\"code\":\"event_too_large\",\"maxBytes\":4096}");
        };
        var big = await client.Events.SendAsync("matchEnded", new { log = new string('x', 5000) });
        Assert.Equal((413, EventErrors.TooLarge), (big.statusCode, big.errorCode));
        Assert.True(backend.requests.TryDequeue(out _));

        // A name no event can have is refused before any request.
        foreach (var name in new[] { null, "", "custom.matchEnded", "match-ended", "_x", "1st", new string('a', 65) })
            Assert.Throws<ArgumentException>(() => { _ = client.Events.SendAsync(name); });
        Assert.True(backend.requests.IsEmpty);
    }

    [Fact]
    public async Task An_export_lists_the_events_still_waiting_for_a_rule()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = c => c.Response.WriteAsync("{\"format\":\"purrnet-backend-player-export\",\"version\":1,\"events\":{\"pending\":[{\"rule\":\"slayerBadge\",\"type\":\"stat.changed\",\"at\":\"2026-11-23T12:00:00.000Z\"}]}}");
        var export = await new PlayerServerClient(backend.url, Secret, "production").ExportAsync(Player);
        Assert.True(export.success, export.error);
        var pending = Assert.Single(export.data.events.pending);
        Assert.Equal(("slayerBadge", "stat.changed", "2026-11-23T12:00:00.000Z"), (pending.rule, pending.type, pending.at));
    }

    [Fact]
    public async Task A_refusal_comes_back_with_the_service_code_and_detail_as_in_Unity()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = async c =>
        {
            c.Response.StatusCode = 409;
            c.Response.Headers["Retry-After"] = "7";
            await c.Response.WriteAsync("{\"error\":\"Version conflict\",\"code\":\"version_conflict\",\"version\":4}");
        };
        var client = new PlayerServerClient(backend.url, Secret);

        var result = await client.Data(Player).SetAsync("coins", 50);

        Assert.False(result.success);
        Assert.Equal(409, result.statusCode);
        Assert.Equal("version_conflict", result.errorCode);
        Assert.Equal("Version conflict", result.error);
        Assert.Equal(4, result.errorDetail?.version);
        Assert.Equal(7, result.retryAfterSeconds);
    }

    [Fact]
    public async Task A_service_that_cannot_be_reached_is_a_failure_with_status_0_never_an_exception()
    {
        // A port nothing listens on: start a server, note its address, stop it.
        string url;
        await using (var gone = await FakeBackend.StartAsync()) url = gone.url;
        var client = new PlayerServerClient(url, Secret);

        var result = await client.Data(Player).GetAsync<int>("coins");

        Assert.False(result.success);
        Assert.Equal(0, result.statusCode);
        Assert.Equal("Unable to reach the service.", result.error);
        Assert.DoesNotContain("127.0.0.1", result.error);
    }

    [Fact]
    public async Task A_slow_service_ends_at_the_timeout_as_unreachable()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = async c => await Task.Delay(5000, c.RequestAborted);
        var http = new ServiceHttp(() => backend.url, () => Secret, () => "production", () => "default", () => null, () => null) { timeoutSeconds = 1 };
        var started = DateTime.UtcNow;

        var result = await http.GetAsync<object>("/api/server/players/x/data");

        Assert.False(result.success);
        Assert.Equal(0, result.statusCode);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task A_redirect_is_never_followed_so_the_key_never_goes_elsewhere()
    {
        await using var elsewhere = await FakeBackend.StartAsync();
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = c =>
        {
            c.Response.StatusCode = 307;
            c.Response.Headers["Location"] = elsewhere.url + "/steal";
            return Task.CompletedTask;
        };
        var client = new PlayerServerClient(backend.url, Secret);

        var result = await client.Data(Player).GetAsync<int>("coins");

        Assert.False(result.success, "a redirect is not a success");
        Assert.Equal(307, result.statusCode);
        Assert.Empty(elsewhere.requests);
    }

    [Fact]
    public async Task A_cancel_before_the_answer_throws_and_one_after_it_returns_the_answer()
    {
        await using var backend = await FakeBackend.StartAsync();
        var release = new TaskCompletionSource<bool>();
        backend.handler = async c =>
        {
            await release.Task;
            await c.Response.WriteAsync("{\"key\":\"coins\",\"version\":1}");
        };
        var client = new PlayerServerClient(backend.url, Secret);
        using var early = new CancellationTokenSource();
        var pending = client.Data(Player).SetAsync("coins", 1, cancellationToken: early.Token);
        early.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        release.SetResult(true);

        // A transport that hands back the answer although the caller cancelled once it had arrived.
        backend.handler = c => c.Response.WriteAsync("{\"key\":\"coins\",\"version\":2}");
        using var late = new CancellationTokenSource();
        var transport = new CancelAfterHeaders(late);
        var lateClient = new PlayerServerClient(backend.url, Secret, "production", transport);
        var result = await lateClient.Data(Player).SetAsync("coins", 1, cancellationToken: late.Token);
        Assert.True(result.success, "an applied write is never reported as cancelled");
        Assert.Equal(2, result.data.version);
    }

    /// <summary>Cancels the caller's token as soon as the real transport has the answer.</summary>
    sealed class CancelAfterHeaders : IServiceTransport
    {
        readonly CancellationTokenSource _cancel;
        readonly HttpClientTransport _inner = new HttpClientTransport();
        public CancelAfterHeaders(CancellationTokenSource cancel) => _cancel = cancel;

        public async Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            var response = await _inner.SendAsync(request, cancellationToken);
            _cancel.Cancel();
            return response;
        }
    }

    [Fact]
    public async Task Calls_run_from_any_thread_and_many_at_once()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = c => c.Response.WriteAsync("{\"key\":\"coins\",\"version\":1}");
        var client = new PlayerServerClient(backend.url, Secret);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(() => client.Data($"steam:{76561198000000000 + i}").SetAsync("coins", i))));

        Assert.All(results, r => Assert.True(r.success, r.error));
        Assert.Equal(20, backend.requests.Count);
    }

    [Fact]
    public async Task A_function_acts_with_its_call_grant_in_the_call_scope()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = c => c.Response.WriteAsync("{\"key\":\"reward\",\"version\":1}");
        var client = PlayerServerClient.ForFunctionCall(backend.url, "fg_payload.mac", "editor");

        var result = await client.Data(Player).SetAsync("private.reward", 10);

        Assert.True(result.success, result.error);
        Assert.True(backend.requests.TryDequeue(out var seen));
        Assert.Equal("Bearer fg_payload.mac", seen.headers["Authorization"]);
        Assert.Equal("editor", seen.headers["X-Purr-Scope"]);
    }

    [Fact]
    public void Credentials_and_addresses_that_would_be_unsafe_are_refused_before_anything_is_sent()
    {
        Assert.Throws<ArgumentException>(() => new PlayerServerClient("https://backend.purrnet.dev", "pk_pub_x"));
        Assert.Throws<ArgumentException>(() => new PlayerServerClient("https://backend.purrnet.dev", "fg_x.y"));
        Assert.Throws<ArgumentException>(() => new PlayerServerClient("http://backend.purrnet.dev", Secret));
        Assert.Throws<ArgumentException>(() => PlayerServerClient.ForFunctionCall("https://backend.purrnet.dev", Secret, "production"));
        Assert.Throws<ArgumentException>(() => PlayerServerClient.ForFunctionCall("http://backend.purrnet.dev", "fg_x.y", "production"));
        Assert.Throws<ArgumentException>(() => PlayerServerClient.ForFunctionCall("https://backend.purrnet.dev", "fg_x.y", " "));
    }

    [Fact]
    public async Task Files_go_up_as_bytes_with_their_type_and_come_back_as_bytes()
    {
        await using var backend = await FakeBackend.StartAsync();
        var bytes = new byte[] { 1, 2, 3, 250 };
        backend.handler = async c =>
        {
            if (c.Request.Method == "GET")
            {
                c.Response.ContentType = "application/octet-stream";
                await c.Response.Body.WriteAsync(bytes);
                return;
            }
            await c.Response.WriteAsync("{\"name\":\"save.bin\",\"size\":4,\"contentType\":\"application/octet-stream\"}");
        };
        var client = new PlayerServerClient(backend.url, Secret);

        var put = await client.Files(Player).UploadAsync("save.bin", bytes, "application/octet-stream");
        var get = await client.Files(Player).DownloadAsync("save.bin");

        Assert.True(put.success, put.error);
        Assert.True(get.success, get.error);
        Assert.Equal(bytes, get.data);
        Assert.True(backend.requests.TryDequeue(out var upload));
        Assert.Equal("application/octet-stream", upload.headers["Content-Type"]);
    }

    // PurrNet Backend answers these two only when it did nothing (README, "Requests at once"), so the client sends the
    // request again by itself, a write included. Found by its stress harness on production, 2026-11-27: one player's
    // burst used to fail other requests with 500, and some of those had been applied.
    static Func<HttpContext, Task> Busy(int status, string code) => async c =>
    {
        c.Response.StatusCode = status;
        c.Response.Headers["Retry-After"] = "1";
        await c.Response.WriteAsync("{\"error\":\"busy\",\"code\":\"" + code + "\"}");
    };

    [Theory]
    [InlineData(429, "too_many_concurrent_requests")]
    [InlineData(503, "database_busy")]
    // The backend's release limits of 2026-12-11: each answered before anything was sent, read or done.
    [InlineData(429, "project_requests_busy")]
    [InlineData(429, "too_many_file_transfers")]
    [InlineData(429, "project_file_transfers_busy")]
    [InlineData(503, "file_transfers_busy")]
    [InlineData(429, "too_many_large_answers")]
    [InlineData(429, "project_large_answers_busy")]
    [InlineData(503, "large_answers_busy")]
    public async Task A_request_the_backend_did_nothing_with_because_it_was_busy_is_sent_again_after_the_wait_it_asked_for(int status, string code)
    {
        await using var backend = await FakeBackend.StartAsync();
        var answered = 0;
        var busy = Busy(status, code);
        backend.handler = c => Interlocked.Increment(ref answered) == 1 ? busy(c) : c.Response.WriteAsync("{\"items\":[{\"item\":\"gold\",\"count\":10}]}");
        var client = new PlayerServerClient(backend.url, Secret, "production");

        var started = DateTime.UtcNow;
        var grant = await client.Inventory(Player).UpdateAsync(new[] { InventoryOperation.Grant("gold", 10) });

        Assert.True(grant.success, grant.error);
        Assert.Equal(2, backend.requests.Count);
        var bodies = backend.requests.Select(r => (r.method, r.path, r.body)).Distinct().ToArray();
        Assert.Single(bodies);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(0.9), "it waited the Retry-After the backend asked for");
    }

    [Fact]
    public async Task A_backend_busy_on_every_try_is_handed_to_the_caller_after_three_more()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = Busy(503, "database_busy");
        var client = new PlayerServerClient(backend.url, Secret, "production");

        var result = await client.Data(Player).SetAsync("coins", 50);

        Assert.False(result.success);
        Assert.Equal((503, PlayerDataErrors.DatabaseBusy), (result.statusCode, result.errorCode));
        Assert.Equal(4, backend.requests.Count);
    }

    [Theory]
    [InlineData(429, "rate_limited")]
    [InlineData(503, "unavailable")]
    [InlineData(500, "internal_error")]
    [InlineData(503, "not_recorded")]
    public async Task Any_other_refusal_is_sent_once_since_it_may_not_be_safe_or_worth_sending_again(int status, string code)
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = Busy(status, code);
        var client = new PlayerServerClient(backend.url, Secret, "production");

        var result = await client.Data(Player).SetAsync("coins", 50);

        Assert.Equal((status, code), (result.statusCode, result.errorCode));
        Assert.Single(backend.requests);
    }

    [Fact]
    public async Task With_no_busy_retries_the_first_busy_answer_goes_to_the_caller_and_copies_keep_the_setting()
    {
        await using var backend = await FakeBackend.StartAsync();
        backend.handler = Busy(429, "too_many_concurrent_requests");
        var url = backend.url;
        var http = new ServiceHttp(() => url, () => Secret, () => "production", () => "1", () => null, () => null, new HttpClientTransport()) { busyRetries = 0 };

        var result = await new PlayerServerClient(http).Data(Player).SetAsync("coins", 50);
        Assert.Equal(PlayerDataErrors.TooManyConcurrentRequests, result.errorCode);
        Assert.Single(backend.requests);
        Assert.Equal(0, http.CaptureContext().busyRetries);
        Assert.Throws<ArgumentOutOfRangeException>(() => http.busyRetries = -1);
    }

    /// <summary>Records what would be sent, without the network.</summary>
    sealed class RecordingTransport : IServiceTransport
    {
        public readonly List<ServiceRequest> sent = new List<ServiceRequest>();

        public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            sent.Add(request);
            return Task.FromResult(new ServiceResponse(200, true, System.Text.Encoding.UTF8.GetBytes("{\"key\":\"coins\",\"value\":1,\"version\":1}"), null));
        }
    }

    [Fact]
    public async Task For_the_project_needs_only_the_secret_key_and_goes_to_PurrNets_backend()
    {
        var transport = new RecordingTransport();
        var client = PlayerServerClient.ForProject(Secret, "staging", transport);

        await client.Data(Player).GetAsync<int>("coins");

        var request = Assert.Single(transport.sent);
        Assert.StartsWith(ServiceDefaults.BackendUrl + "/api/server/players/", request.url);
        Assert.Equal("https://backend.purrnet.dev", ServiceDefaults.BackendUrl);
        Assert.Contains(request.headers, h => h.Key == "Authorization" && h.Value == "Bearer " + Secret);
        Assert.Contains(request.headers, h => h.Key == "X-Purr-Scope" && h.Value == "staging");

        transport.sent.Clear();
        await PlayerServerClient.ForProject(Secret, transport: transport).Data(Player).GetAsync<int>("coins");
        Assert.Contains(transport.sent[0].headers, h => h.Key == "X-Purr-Scope" && h.Value == ServiceDefaults.Scope);
        Assert.Throws<ArgumentException>(() => PlayerServerClient.ForProject("pk_pub_test"));
    }
}
