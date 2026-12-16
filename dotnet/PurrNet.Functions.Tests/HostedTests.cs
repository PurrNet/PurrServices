using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PurrNet.Functions;
using Xunit;

// PurrNet-hosted functions (PurrNet Backend docs/CLOUD_CODE_PHASE2_SECURITY_REVIEW.md, findings 6, 14, 15, 16, 18): the
// same [PurrFunction] methods, run by PurrHosted inside the hosting platform instead of an ASP.NET endpoint. The backend
// sends one envelope per call, {"purr":1,"signature":"...","body":"<the call's JSON>"}, and reads one JSON answer.
// The rules are PurrNet.Functions' own (signature, time window, call id once, caller): one implementation, two hosts.

public static class HostedFunctions
{
    [PurrFunction("greet", callers = FunctionCallers.Any)]
    public static string Greet(FunctionContext ctx, string name)
    {
        ctx.Log("greeting " + name);
        ctx.Log("done");
        return "hello " + name;
    }

    [PurrFunction("refuse")]
    public static int Refuse(FunctionContext ctx)
    {
        ctx.Log("refusing");
        throw new FunctionError("not_today", "SECRET_REFUSAL_DETAIL");
    }

    [PurrFunction("crash")]
    public static int Crash(FunctionContext ctx)
    {
        ctx.Log("about to crash");
        throw new InvalidOperationException("SECRET_INTERNAL_DETAIL");
    }

    [PurrFunction("chatty")]
    public static int Chatty(FunctionContext ctx)
    {
        for (var i = 0; i < 300; i++) ctx.Log("line " + i);
        return 1;
    }

    [PurrFunction("secretNames")]
    public static string SecretNames(FunctionContext ctx) =>
        string.Join(",", ctx.secrets.OrderBy(s => s.Key).Select(s => s.Key + "=" + s.Value)) + "|" + (Environment.GetEnvironmentVariable("API_TOKEN") ?? "no env");

    [PurrFunction("serverOnly", callers = FunctionCallers.Servers)]
    public static int ServerOnly(FunctionContext ctx) => 1;

    /// <summary>The context of the last call, kept by the test only: to look at it after its call ended.</summary>
    public static FunctionContext kept;
    public static HttpClient keptHttp;

    [PurrFunction("keep")]
    public static int Keep(FunctionContext ctx)
    {
        kept = ctx;
        return 1;
    }

    /// <summary>Waits on the call's token: answers whether it was cancelled before 30 s.</summary>
    [PurrFunction("waitForCancel", timeoutMs = 15000)]
    public static async Task<string> WaitForCancel(FunctionContext ctx)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ctx.cancellationToken);
            return "not cancelled";
        }
        catch (OperationCanceledException)
        {
            return "cancelled";
        }
    }

    /// <summary>Asks an outside service, as a function that starts game servers does: its answer, or why there was none.</summary>
    [PurrFunction("askProvider", callers = FunctionCallers.Servers)]
    public static async Task<string> AskProvider(FunctionContext ctx, string url)
    {
        kept = ctx;
        keptHttp = ctx.http;
        ctx.http.DefaultRequestHeaders.Add("X-Provider-Token", "provider_token");
        try
        {
            return await ctx.http.GetStringAsync(url, ctx.cancellationToken);
        }
        catch (HttpRequestException error)
        {
            return "no answer: " + error;
        }
    }

    [PurrFunction("saveLevel")]
    public static async Task<long> SaveLevel(FunctionContext ctx, int level)
    {
        var written = await ctx.data.SetAsync("private.level", level);
        if (!written.success) throw new FunctionError("save_failed");
        return written.data.version;
    }
}

/// <summary>A PurrHosted over <see cref="HostedFunctions"/>, and envelopes signed as the backend signs them.</summary>
public sealed class Hosted
{
    public const string KeyId = "fk_AAAAAAAAAAAAAAAA";
    public const string Secret = "fks_test_secret";
    public DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    public readonly PurrHosted host;

    public Hosted(int proxyPort = 1)
    {
        host = new PurrHosted(new PurrHostedOptions
        {
            signingKeys = new Dictionary<string, string> { [KeyId] = Secret },
            types = new[] { typeof(HostedFunctions) },
            now = () => now,
            proxyAddress = "127.0.0.1",
            proxyPort = proxyPort,
        });
    }

    public static JObject Call(string function, JToken args = null, string caller = "player", JObject secrets = null, string egress = "et_token", string backendUrl = null)
    {
        var call = new JObject
        {
            ["function"] = function,
            ["callId"] = "call_" + Guid.NewGuid().ToString("N"),
            ["caller"] = caller,
            ["projectId"] = "p1",
            ["scope"] = "production",
            ["playerId"] = "steam:76561198000000000",
            ["args"] = args ?? JValue.CreateNull(),
            ["grant"] = "fg_payload.mac",
            ["backendUrl"] = backendUrl,
            ["egress"] = egress,
        };
        if (secrets != null) call["secrets"] = secrets;
        return call;
    }

    public byte[] Envelope(JObject call, string secret = Secret, long? at = null)
    {
        var body = call.ToString(Newtonsoft.Json.Formatting.None);
        var signature = FunctionSignature.Sign(KeyId, secret, at ?? now.ToUnixTimeSeconds(), Encoding.UTF8.GetBytes(body));
        return Encoding.UTF8.GetBytes(new JObject { ["purr"] = 1, ["signature"] = signature, ["body"] = body }.ToString(Newtonsoft.Json.Formatting.None));
    }

    public async Task<JObject> RunAsync(byte[] envelope) => JObject.Parse(Encoding.UTF8.GetString(await host.HandleAsync(envelope, CancellationToken.None)));

    public Task<JObject> RunAsync(JObject call) => RunAsync(Envelope(call));
}

public class HostedTests
{
    [Fact]
    public async Task A_signed_call_runs_and_answers_its_result_with_what_it_logged()
    {
        var h = new Hosted();
        var answer = await h.RunAsync(Hosted.Call("greet", "ada"));
        Assert.Equal("hello ada", (string)answer["result"]);
        Assert.Equal(new[] { "greeting ada", "done" }, answer["logs"].Select(l => (string)l));
    }

    [Fact]
    public async Task A_refusal_is_its_code_and_its_logs_never_its_message()
    {
        var h = new Hosted();
        var answer = await h.RunAsync(Hosted.Call("refuse"));
        Assert.Equal("not_today", (string)answer["error"]);
        Assert.Equal(new[] { "refusing" }, answer["logs"].Select(l => (string)l));
        Assert.DoesNotContain("SECRET_REFUSAL_DETAIL", answer.ToString());
    }

    [Fact]
    public async Task A_function_that_throws_answers_that_it_failed_with_what_it_logged_and_never_what_it_threw()
    {
        var h = new Hosted();
        var answer = await h.RunAsync(Hosted.Call("crash"));
        // Exactly {failed, logs}: the backend keeps the lines only from that shape (its failedAnswerLines).
        Assert.Equal(new[] { "failed", "logs" }, answer.Properties().Select(p => p.Name).OrderBy(n => n));
        Assert.True((bool)answer["failed"]);
        Assert.Equal(new[] { "about to crash" }, answer["logs"].Select(l => (string)l));
        Assert.DoesNotContain("SECRET_INTERNAL_DETAIL", answer.ToString());
        Assert.DoesNotContain("InvalidOperationException", answer.ToString());
    }

    [Fact]
    public async Task What_a_call_logs_is_cut_at_the_backends_bound_and_says_so()
    {
        var h = new Hosted();
        var logs = (await h.RunAsync(Hosted.Call("chatty")))["logs"].Select(l => (string)l).ToList();
        Assert.Equal(201, logs.Count);
        Assert.Equal("line 199", logs[199]);
        // The same last line PurrNet Backend's src/functions/logs.ts writes.
        Assert.Equal("[the rest of this call's log was cut: 16 KB and 200 lines at most]", logs[200]);
    }

    [Fact]
    public async Task Nothing_runs_without_the_backends_signature_twice_or_for_a_caller_it_is_not_for()
    {
        var h = new Hosted();
        // Each refusal answers {"refused": why}, which the backend reads as a failed call; the function never ran.
        Assert.Equal("signature", (string)(await h.RunAsync(h.Envelope(Hosted.Call("keep"), secret: "fks_wrong")))["refused"]);
        Assert.Equal("signature", (string)(await h.RunAsync(h.Envelope(Hosted.Call("keep"), at: h.now.ToUnixTimeSeconds() - 301)))["refused"]);
        var once = h.Envelope(Hosted.Call("greet", "x"));
        Assert.NotNull((await h.RunAsync(once))["result"]);
        Assert.Equal("replay", (string)(await h.RunAsync(once))["refused"]);
        Assert.Equal("caller", (string)(await h.RunAsync(Hosted.Call("serverOnly", caller: "player")))["refused"]);
        Assert.Equal(1, (int)(await h.RunAsync(Hosted.Call("serverOnly", caller: "server")))["result"]);
        foreach (var bad in new[] { "", "not json", "{\"purr\":2,\"signature\":\"x\",\"body\":\"{}\"}", "{\"purr\":1,\"body\":\"{}\"}", "[1]" })
            Assert.Equal("envelope", (string)(await h.RunAsync(Encoding.UTF8.GetBytes(bad)))["refused"]);
        HostedFunctions.kept = null;
        await h.RunAsync(h.Envelope(Hosted.Call("keep"), secret: "fks_wrong"));
        Assert.Null(HostedFunctions.kept);
    }

    [Fact]
    public async Task A_ping_is_answered_with_its_call_id()
    {
        var h = new Hosted();
        var call = Hosted.Call("_ping");
        Assert.Equal((string)call["callId"], (string)(await h.RunAsync(call))["pong"]);
    }

    [Fact]
    public async Task The_calls_secrets_are_the_functions_for_that_call_only_and_never_in_the_environment()
    {
        var h = new Hosted();
        var first = await h.RunAsync(Hosted.Call("secretNames", secrets: new JObject { ["API_TOKEN"] = "tok-1", ["OTHER"] = "v" }));
        Assert.Equal("API_TOKEN=tok-1,OTHER=v|no env", (string)first["result"]);
        // A secret removed takes effect on the next call: nothing of the last call's is kept.
        var next = await h.RunAsync(Hosted.Call("secretNames"));
        Assert.Equal("|no env", (string)next["result"]);
        // What is not a string is no secret.
        var odd = await h.RunAsync(Hosted.Call("secretNames", secrets: new JObject { ["A"] = 1, ["B"] = "b" }));
        Assert.Equal("B=b|no env", (string)odd["result"]);
    }

    [Fact]
    public async Task When_a_call_ends_its_token_is_cancelled_and_its_backend_client_no_longer_works()
    {
        var h = new Hosted();
        await h.RunAsync(Hosted.Call("keep", backendUrl: "https://backend.example.test"));
        var ctx = HostedFunctions.kept;
        Assert.True(ctx.cancellationToken.IsCancellationRequested);
        Assert.Throws<InvalidOperationException>(() => ctx.backend);
        Assert.Empty(ctx.secrets);
    }

    // PurrNet Backend audit of 2026-12-04, finding 1: the backend gives up on a call at its timeoutMs; the platform only
    // ends it at its own timeout. The call's token ends when the backend stops waiting, so honest code can stop on time.
    [Fact]
    public async Task The_calls_token_ends_when_the_backend_stops_waiting_for_it()
    {
        var h = new Hosted();
        var call = Hosted.Call("waitForCancel");
        call["timeoutMs"] = 200;
        var started = DateTimeOffset.UtcNow;
        var answer = await h.RunAsync(call).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("cancelled", (string)answer["result"]);
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task A_timeoutMs_that_is_not_a_bound_is_not_used()
    {
        var h = new Hosted();
        foreach (var bad in new JToken[] { "200", 0, -5, 200.5 })
        {
            var call = Hosted.Call("waitForCancel");
            call["timeoutMs"] = bad;
            var running = h.RunAsync(call);
            // Not cut at once by a value it cannot take: still waiting a moment later.
            await Task.Delay(300);
            Assert.False(running.IsCompleted, bad.ToString());
        }
    }

    [Fact]
    public async Task The_backend_is_reached_only_through_the_proxy_with_the_calls_egress_token()
    {
        using var proxy = new FakeProxy();
        var h = new Hosted(proxy.port);
        var answer = await h.RunAsync(Hosted.Call("saveLevel", 4, egress: "et_the_calls_token", backendUrl: "http://127.0.0.1:47613"));
        Assert.Equal(7, (long)answer["result"]);
        var connect = Assert.Single(proxy.connects);
        Assert.StartsWith("CONNECT 127.0.0.1:47613 HTTP/1.1", connect);
        Assert.Contains("Proxy-Authorization: Bearer et_the_calls_token", connect);
        // Through the tunnel: the backend's own request, with the call's grant.
        var request = Assert.Single(proxy.requests);
        Assert.StartsWith("PUT /api/server/players/steam%3A76561198000000000/data/private.level", request);
        Assert.Contains("Bearer fg_payload.mac", request);
    }

    [Fact]
    public async Task A_proxy_that_refuses_the_tunnel_leaves_the_function_without_a_backend_never_a_way_around_it()
    {
        using var proxy = new FakeProxy(status: 403);
        var h = new Hosted(proxy.port);
        var answer = await h.RunAsync(Hosted.Call("saveLevel", 4, backendUrl: "http://127.0.0.1:47613"));
        Assert.Equal("save_failed", (string)answer["error"]);
        Assert.Single(proxy.connects);
        Assert.Empty(proxy.requests);
    }

    [Fact]
    public async Task An_outside_service_is_reached_only_through_the_proxy_and_the_client_ends_with_its_call()
    {
        using var proxy = new FakeProxy();
        var h = new Hosted(proxy.port);
        var answer = await h.RunAsync(Hosted.Call("askProvider", "http://api.provider.example:443/servers", caller: "server", egress: "et_the_calls_token"));
        Assert.Contains("private.level", (string)answer["result"]);
        // By name: hosted code has no DNS, the proxy resolves it.
        var connect = Assert.Single(proxy.connects);
        Assert.StartsWith("CONNECT api.provider.example:443 HTTP/1.1", connect);
        Assert.Contains("Proxy-Authorization: Bearer et_the_calls_token", connect);
        // Neither the egress token nor the call's grant reaches the service.
        var request = Assert.Single(proxy.requests);
        Assert.StartsWith("GET /servers", request);
        Assert.Contains("X-Provider-Token: provider_token", request);
        Assert.DoesNotContain("et_the_calls_token", request);
        Assert.DoesNotContain("fg_payload", request);
        Assert.Throws<InvalidOperationException>(() => HostedFunctions.kept.http);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => HostedFunctions.keptHttp.GetAsync("http://api.provider.example:443/"));
        Assert.Single(proxy.connects);
    }

    [Fact]
    public async Task A_host_that_is_not_allowed_says_which_and_what_to_do()
    {
        using var proxy = new FakeProxy(status: 403);
        var answer = await new Hosted(proxy.port).RunAsync(Hosted.Call("askProvider", "https://api.provider.example/servers", caller: "server"));
        var why = (string)answer["result"];
        Assert.Contains("api.provider.example:443", why);
        Assert.Contains("allowed hosts", why);
        Assert.Empty(proxy.requests);
        Assert.DoesNotContain("et_token", why);
    }

    [Fact]
    public void Each_call_has_its_own_outside_client_so_one_calls_headers_never_reach_another()
    {
        var ctx = FunctionContext.ForTest(null, caller: FunctionCaller.Server);
        Assert.Same(ctx.http, ctx.http);
        ctx.http.DefaultRequestHeaders.Add("X-Provider-Token", "provider_token");
        Assert.Empty(FunctionContext.ForTest(null, caller: FunctionCaller.Server).http.DefaultRequestHeaders);
        // A test gives its own.
        using var fake = new HttpClient();
        Assert.Same(fake, FunctionContext.ForTest(null, caller: FunctionCaller.Server, http: fake).http);
    }

    [Fact]
    public async Task Every_call_has_its_own_logs()
    {
        var h = new Hosted();
        await h.RunAsync(Hosted.Call("chatty"));
        var answer = await h.RunAsync(Hosted.Call("greet", "b"));
        Assert.Equal(new[] { "greeting b", "done" }, answer["logs"].Select(l => (string)l));
    }

    [Fact]
    public async Task The_runtime_loop_takes_each_invocation_and_posts_its_answer()
    {
        var h = new Hosted();
        h.now = DateTimeOffset.UtcNow;
        using var api = new FakeRuntimeApi(h.Envelope(Hosted.Call("greet", "ada")), "req-1");
        using var stop = new CancellationTokenSource();
        var loop = PurrLambdaRuntime.RunAsync(h.host, "127.0.0.1:" + api.port, stop.Token);
        var posted = await api.posted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        Assert.Equal("/2018-06-01/runtime/invocation/req-1/response", posted.path);
        Assert.Equal("hello ada", (string)JObject.Parse(posted.body)["result"]);
        await loop.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void The_entry_point_takes_its_keys_from_the_package_and_refuses_to_start_without_them()
    {
        var dir = Directory.CreateTempSubdirectory("purr-hosting-").FullName;
        try
        {
            Assert.Throws<InvalidOperationException>(() => PurrHostedOptions.FromPackage(dir));
            File.WriteAllText(Path.Combine(dir, "purr-hosting.json"), "{\"signingKeys\":{\"fk_AAAAAAAAAAAAAAAA\":\"fks_x\"},\"proxy\":\"10.0.1.5:3128\"}");
            var options = PurrHostedOptions.FromPackage(dir);
            Assert.Equal("fks_x", options.signingKeys["fk_AAAAAAAAAAAAAAAA"]);
            Assert.Equal(("10.0.1.5", 3128), (options.proxyAddress, options.proxyPort));
            // The proxy is reached by address: hosted code has no DNS (review finding 11).
            File.WriteAllText(Path.Combine(dir, "purr-hosting.json"), "{\"signingKeys\":{\"fk_AAAAAAAAAAAAAAAA\":\"fks_x\"},\"proxy\":\"proxy.example:3128\"}");
            Assert.Throws<InvalidOperationException>(() => PurrHostedOptions.FromPackage(dir));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

/// <summary>
/// Lambda's runtime API on 127.0.0.1, for one invocation: the first <c>next</c> hands out <c>payload</c>, later ones wait
/// until the test ends; the answer posted is kept in <see cref="posted"/>.
/// </summary>
public sealed class FakeRuntimeApi : IDisposable
{
    readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
    readonly byte[] _payload;
    readonly string _requestId;
    readonly CancellationTokenSource _done = new CancellationTokenSource();
    int _handedOut;
    public readonly TaskCompletionSource<(string path, string body)> posted = new TaskCompletionSource<(string, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
    public int port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeRuntimeApi(byte[] payload, string requestId)
    {
        _payload = payload;
        _requestId = requestId;
        _listener.Start();
        _ = AcceptAsync();
    }

    async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch { return; }
            _ = ServeAsync(client);
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n"))
            {
                if (await stream.ReadAsync(one, 0, 1) == 0) return;
                head.Append((char)one[0]);
            }
            var lines = head.ToString().Split("\r\n");
            var path = lines[0].Split(' ')[1];
            if (lines[0].StartsWith("GET ") && path == "/2018-06-01/runtime/invocation/next")
            {
                if (Interlocked.Increment(ref _handedOut) > 1)
                {
                    try { await Task.Delay(Timeout.Infinite, _done.Token); } catch (OperationCanceledException) { }
                    return;
                }
                var deadline = DateTimeOffset.UtcNow.AddSeconds(30).ToUnixTimeMilliseconds();
                var answerHead = $"HTTP/1.1 200 OK\r\nLambda-Runtime-Aws-Request-Id: {_requestId}\r\nLambda-Runtime-Deadline-Ms: {deadline}\r\nContent-Type: application/json\r\nContent-Length: {_payload.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answerHead));
                await stream.WriteAsync(_payload);
                return;
            }
            var length = 0;
            foreach (var line in lines)
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15).Trim());
            var body = new byte[length];
            var read = 0;
            while (read < length) read += await stream.ReadAsync(body, read, length - read);
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 202 Accepted\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
            posted.TrySetResult((path, Encoding.UTF8.GetString(body)));
        }
    }

    public void Dispose()
    {
        _done.Cancel();
        _listener.Stop();
    }
}

/// <summary>
/// A CONNECT proxy on 127.0.0.1: records each CONNECT's head, answers <c>status</c>, and on 200 reads one HTTP request
/// through the tunnel and answers it as the backend would answer a data write.
/// </summary>
public sealed class FakeProxy : IDisposable
{
    readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);
    readonly int _status;
    public readonly List<string> connects = new List<string>();
    public readonly List<string> requests = new List<string>();
    public int port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeProxy(int status = 200)
    {
        _status = status;
        _listener.Start();
        _ = AcceptAsync();
    }

    async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch { return; }
            _ = ServeAsync(client);
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var head = await ReadHeadAsync(stream);
            lock (connects) connects.Add(head);
            var reason = _status == 200 ? "Connection Established" : "Forbidden";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {_status} {reason}\r\n\r\n"));
            if (_status != 200) return;
            var request = await ReadHeadAsync(stream);
            lock (requests) requests.Add(request);
            var length = 0;
            foreach (var line in request.Split("\r\n"))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15).Trim());
            var body = new byte[length];
            var read = 0;
            while (read < length) read += await stream.ReadAsync(body, read, length - read);
            var answer = "{\"key\":\"private.level\",\"value\":4,\"version\":7,\"updatedAt\":\"2026-12-03T12:00:00.000Z\"}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {answer.Length}\r\nConnection: close\r\n\r\n{answer}"));
        }
    }

    static async Task<string> ReadHeadAsync(NetworkStream stream)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n"))
        {
            if (await stream.ReadAsync(one, 0, 1) == 0) break;
            head.Append((char)one[0]);
        }
        return head.ToString();
    }

    public void Dispose() => _listener.Stop();
}
