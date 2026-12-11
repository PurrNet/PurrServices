using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using PurrNet.Functions;
using Xunit;

// A studio's function endpoint (PurrNet.Functions), called as PurrNet Backend calls it: a real HTTP server on this
// machine, requests signed exactly as the backend signs them (a vector from the backend's own code checks that).

public static class GameFunctions
{
    public sealed class ClaimArgs
    {
        public int day;
    }

    public sealed class ClaimResult
    {
        public int gems;
        public string player;
    }

    [PurrFunction("claimDailyReward", timeoutMs = 3000, callsPerPlayerPerMinute = 5)]
    public static async Task<ClaimResult> Claim(FunctionContext ctx, ClaimArgs args)
    {
        await Task.Yield();
        if (args.day > 7) throw new FunctionError("no_such_day", "day " + args.day + " is past the week");
        return new ClaimResult { gems = 10 * args.day, player = ctx.playerId };
    }

    [PurrFunction("whoAmI")]
    public static string WhoAmI(FunctionContext ctx) => $"{ctx.playerId}|{ctx.projectId}|{ctx.scope}|{ctx.callId}";

    [PurrFunction("rewardMatch", callers = FunctionCallers.Servers)]
    public static string RewardMatch(FunctionContext ctx) => $"{ctx.caller}|{ctx.playerId ?? "nobody"}";

    [PurrFunction("either", callers = FunctionCallers.Any)]
    public static string Either(FunctionContext ctx) => ctx.caller.ToString();

    [PurrFunction("whichSchedule", callers = FunctionCallers.Any)]
    public static string WhichSchedule(FunctionContext ctx) => $"{ctx.caller}|{ctx.schedule ?? "none"}";

    [PurrFunction("whichEvent", callers = FunctionCallers.Any)]
    public static string WhichEvent(FunctionContext ctx)
    {
        var e = ctx.@event;
        if (e == null) return $"{ctx.caller}|{ctx.rule ?? "none"}|none";
        return string.Join("|", ctx.rule, ctx.playerId ?? "nobody", e.id, e.type, e.at.ToString("O"), e.playerId ?? "nobody",
            e.entity == null ? "own" : e.entity.type + "/" + e.entity.id, e.source, (string)e.data["stat"] ?? "-", (string)e.data["period"] ?? "-",
            e.DataAs<KillsChanged>().value);
    }

    public sealed class KillsChanged
    {
        public string stat;
        public double value;
    }

    [PurrFunction("nothing")]
    public static Task Nothing(FunctionContext ctx) => Task.CompletedTask;

    [PurrFunction("boom")]
    public static int Boom(FunctionContext ctx) => throw new InvalidOperationException("SECRET_INTERNAL_DETAIL");

    [PurrFunction("saveLevel")]
    public static async Task<long> SaveLevel(FunctionContext ctx, int level)
    {
        var written = await ctx.data.SetAsync("private.level", level);
        if (!written.success) throw new FunctionError("save_failed");
        return written.data.version;
    }
}

public static class HiddenTypes
{
    internal sealed class Secret { public int x; }

    [PurrFunction("useHidden")]
    internal static int UseHidden(FunctionContext ctx, Secret args) => args.x;
}

public static class CaseTwins
{
    [PurrFunction("spin")] public static int A(FunctionContext ctx) => 1;
    [PurrFunction("Spin")] public static int B(FunctionContext ctx) => 2;
}

public static class NotStatic
{
    public sealed class Holder
    {
        [PurrFunction("instance")]
        public int Instance(FunctionContext ctx) => 1;
    }
}

public static class BadName
{
    [PurrFunction("has-dash")]
    public static int F(FunctionContext ctx) => 1;
}

public static class NoContext
{
    [PurrFunction("noContext")]
    public static int F(int x) => x;
}

public static class Twice
{
    [PurrFunction("same")] public static int A(FunctionContext ctx) => 1;
    [PurrFunction("same")] public static int B(FunctionContext ctx) => 2;
}

public static class BadBound
{
    [PurrFunction("slow", timeoutMs = 60_000)]
    public static int F(FunctionContext ctx) => 1;
}

public sealed class Endpoint : IAsyncDisposable
{
    public const string KeyId = "fk_AAAAAAAAAAAAAAAA";
    public const string Secret = "fks_test_secret";
    readonly WebApplication _app;
    public readonly HttpClient http = new HttpClient();
    public DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    public readonly List<string> logs = new List<string>();

    Endpoint(WebApplication app) => _app = app;
    public string url => _app.Urls.First() + "/purr";

    public static async Task<Endpoint> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        Endpoint endpoint = null;
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(new ListLogger(line => endpoint?.logs.Add(line)));
        var app = builder.Build();
        endpoint = new Endpoint(app);
        app.MapPurrFunctions("/purr", new PurrFunctionsOptions
        {
            signingKeys = new Dictionary<string, string> { [KeyId] = Secret },
            types = new[] { typeof(GameFunctions) },
            now = () => endpoint.now,
        });
        await app.StartAsync();
        return endpoint;
    }

    public async Task<(int status, JObject body)> CallAsync(JObject call, string keyId = KeyId, string secret = Secret, long? at = null, string header = null)
    {
        var bytes = Encoding.UTF8.GetBytes(call.ToString(Newtonsoft.Json.Formatting.None));
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(bytes) };
        request.Headers.TryAddWithoutValidation(FunctionSignature.Header, header ?? FunctionSignature.Sign(keyId, secret, at ?? now.ToUnixTimeSeconds(), bytes));
        var response = await http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, string.IsNullOrEmpty(text) ? null : JObject.Parse(text));
    }

    public static JObject Call(string function, JToken args = null, string callId = null, string backendUrl = null) => new JObject
    {
        ["function"] = function,
        ["callId"] = callId ?? "call_" + Guid.NewGuid().ToString("N"),
        ["projectId"] = "p1",
        ["scope"] = "production",
        ["playerId"] = "steam:76561198000000000",
        ["args"] = args ?? JValue.CreateNull(),
        ["grant"] = "fg_payload.mac",
        ["backendUrl"] = backendUrl,
    };

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    sealed class ListLogger : ILoggerProvider, ILogger
    {
        readonly Action<string> _write;
        public ListLogger(Action<string> write) => _write = write;
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) =>
            _write(formatter(state, exception) + (exception == null ? "" : " " + exception));
    }
}

public class FunctionsTests
{
    [Fact]
    public void The_signature_check_accepts_what_the_backend_signs_and_nothing_changed()
    {
        // From PurrNet Backend's src/functions/signing.ts with these inputs (scratch vector, 2026-11-20).
        var body = Encoding.UTF8.GetBytes("{\"function\":\"claim\",\"callId\":\"call_x\"}");
        var header = "t=1800000000,k=fk_AAAAAAAAAAAAAAAA,v1=a92204c55f88b5c365dbea38345bad4f68201b519e8734235dfdc3721ad2ea80";
        var keys = new Dictionary<string, string> { ["fk_AAAAAAAAAAAAAAAA"] = "fks_test_secret" };
        Assert.Equal("fk_AAAAAAAAAAAAAAAA", FunctionSignature.Verify(header, body, keys, 1_800_000_000));
        Assert.Equal(header, FunctionSignature.Sign("fk_AAAAAAAAAAAAAAAA", "fks_test_secret", 1_800_000_000, body));
        Assert.Null(FunctionSignature.Verify(header, Encoding.UTF8.GetBytes("{\"function\":\"claim\",\"callId\":\"call_y\"}"), keys, 1_800_000_000));
        Assert.Null(FunctionSignature.Verify(header, body, keys, 1_800_000_301));
        Assert.Null(FunctionSignature.Verify(header, body, new Dictionary<string, string> { ["fk_other"] = "fks_test_secret" }, 1_800_000_000));
        Assert.Null(FunctionSignature.Verify(header + ",k=fk_AAAAAAAAAAAAAAAA", body, keys, 1_800_000_000));
    }

    [Fact]
    public async Task A_ping_signed_with_a_key_of_ours_is_answered_with_its_call_id()
    {
        await using var e = await Endpoint.StartAsync();
        var (status, body) = await e.CallAsync(Endpoint.Call("_ping", callId: "call_ping1"));
        Assert.Equal(200, status);
        Assert.Equal("call_ping1", (string)body["pong"]);
    }

    [Fact]
    public async Task A_call_runs_the_function_with_its_arguments_and_the_caller_from_the_request()
    {
        await using var e = await Endpoint.StartAsync();
        var (status, body) = await e.CallAsync(Endpoint.Call("claimDailyReward", new JObject { ["day"] = 3 }));
        Assert.Equal(200, status);
        Assert.Equal(30, (int)body["result"]["gems"]);
        Assert.Equal("steam:76561198000000000", (string)body["result"]["player"]);

        var who = await e.CallAsync(Endpoint.Call("whoAmI", callId: "call_who"));
        Assert.Equal("steam:76561198000000000|p1|production|call_who", (string)who.body["result"]);
        var nothing = await e.CallAsync(Endpoint.Call("nothing"));
        Assert.Equal(JTokenType.Null, nothing.body["result"].Type);
    }

    [Fact]
    public async Task A_refusal_is_its_code_and_a_crash_is_a_500_that_says_nothing()
    {
        await using var e = await Endpoint.StartAsync();
        var refused = await e.CallAsync(Endpoint.Call("claimDailyReward", new JObject { ["day"] = 9 }));
        Assert.Equal(200, refused.status);
        Assert.Equal(new JObject { ["error"] = "no_such_day" }, refused.body);

        var crashed = await e.CallAsync(Endpoint.Call("boom"));
        Assert.Equal(500, crashed.status);
        Assert.Null(crashed.body);
        Assert.Contains(e.logs, line => line.Contains("SECRET_INTERNAL_DETAIL"));

        Assert.Equal("invalid_args", (string)(await e.CallAsync(Endpoint.Call("claimDailyReward", "not an object"))).body["error"]);
        Assert.Equal("function_not_deployed", (string)(await e.CallAsync(Endpoint.Call("notHere"))).body["error"]);
    }

    [Fact]
    public async Task Unsigned_wrongly_signed_or_stale_requests_are_refused_unread_and_nothing_runs()
    {
        await using var e = await Endpoint.StartAsync();
        var call = Endpoint.Call("whoAmI");
        Assert.Equal(401, (await e.CallAsync(call, header: "")).status);
        Assert.Equal(401, (await e.CallAsync(call, secret: "fks_wrong")).status);
        Assert.Equal(401, (await e.CallAsync(call, keyId: "fk_BBBBBBBBBBBBBBBB")).status);
        Assert.Equal(401, (await e.CallAsync(call, at: e.now.ToUnixTimeSeconds() - 301)).status);
        Assert.Equal(401, (await e.CallAsync(call, header: "t=1,k=fk_AAAAAAAAAAAAAAAA,v1=" + new string('0', 64))).status);
    }

    [Fact]
    public async Task A_call_id_is_answered_once_a_replayed_request_is_refused()
    {
        await using var e = await Endpoint.StartAsync();
        var call = Endpoint.Call("whoAmI", callId: "call_once");
        Assert.Equal(200, (await e.CallAsync(call)).status);
        Assert.Equal(409, (await e.CallAsync(call)).status);
    }

    [Fact]
    public async Task The_function_reaches_the_backend_as_the_caller_with_the_call_grant()
    {
        await using var e = await Endpoint.StartAsync();
        var seen = new ConcurrentQueue<(string path, string auth, string scope, string body)>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var backend = builder.Build();
        backend.Run(async c =>
        {
            using var reader = new StreamReader(c.Request.Body);
            seen.Enqueue((c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>().RawTarget, c.Request.Headers.Authorization,
                c.Request.Headers["X-Purr-Scope"], await reader.ReadToEndAsync()));
            c.Response.ContentType = "application/json";
            await c.Response.WriteAsync("{\"key\":\"private.level\",\"version\":4}");
        });
        await backend.StartAsync();

        var (status, body) = await e.CallAsync(Endpoint.Call("saveLevel", 12, backendUrl: backend.Urls.First()));

        Assert.Equal(200, status);
        Assert.Equal(4, (long)body["result"]);
        Assert.True(seen.TryDequeue(out var request));
        Assert.Equal("/api/server/players/steam%3A76561198000000000/data/private.level", request.path);
        Assert.Equal("Bearer fg_payload.mac", request.auth);
        Assert.Equal("production", request.scope);
        Assert.Equal("{\"value\":12}", request.body);
    }

    [Fact]
    public async Task A_body_larger_than_allowed_is_refused_before_it_is_read_whole()
    {
        await using var e = await Endpoint.StartAsync();
        var (status, _) = await e.CallAsync(Endpoint.Call("whoAmI", new string('x', 300_000)));
        Assert.Equal(413, status);
    }

    [Fact]
    public void Discovery_refuses_what_the_backend_or_the_endpoint_could_not_serve()
    {
        Assert.Contains("must be static", Assert.Throws<InvalidOperationException>(() => PurrFunctions.DiscoverTypes(new[] { typeof(NotStatic.Holder) })).Message);
        Assert.Contains("not a function name", Assert.Throws<InvalidOperationException>(() => PurrFunctions.DiscoverTypes(new[] { typeof(BadName) })).Message);
        Assert.Contains("FunctionContext", Assert.Throws<InvalidOperationException>(() => PurrFunctions.DiscoverTypes(new[] { typeof(NoContext) })).Message);
        Assert.Contains("more than one", Assert.Throws<InvalidOperationException>(() => PurrFunctions.DiscoverTypes(new[] { typeof(Twice) })).Message);
        Assert.Contains("timeoutMs", Assert.Throws<InvalidOperationException>(() => PurrFunctions.DiscoverTypes(new[] { typeof(BadBound) })).Message);
    }

    [Fact]
    public void The_manifest_lists_the_functions_as_the_registry_takes_them_defaults_left_out()
    {
        var functions = PurrFunctions.DiscoverTypes(new[] { typeof(GameFunctions) });
        Assert.Equal(new[] { "boom", "claimDailyReward", "either", "nothing", "rewardMatch", "saveLevel", "whichEvent", "whichSchedule", "whoAmI" }, functions.Select(f => f.name));
        var claim = functions.Single(f => f.name == "claimDailyReward");
        Assert.Equal(3000, claim.attribute.timeoutMs);
        Assert.Equal(typeof(GameFunctions.ClaimArgs), claim.argsType);
        Assert.Null(functions.Single(f => f.name == "whoAmI").argsType);
        var manifest = PurrFunctions.ManifestOf(functions);
        JToken Entry(string name) => manifest["functions"]!.Single(f => (string)f["name"] == name);
        Assert.Equal("servers", (string)Entry("rewardMatch")["callers"]);
        Assert.Equal("any", (string)Entry("either")["callers"]);
        Assert.Null(Entry("whoAmI")["callers"]);
        Assert.Equal(3000, (int)Entry("claimDailyReward")["timeoutMs"]);
        Assert.Null(Entry("claimDailyReward")["argsMaxBytes"]);
    }

    [Fact]
    public async Task A_function_runs_only_for_the_callers_it_is_for_even_if_the_backend_sent_another()
    {
        await using var e = await Endpoint.StartAsync();
        JObject As(string function, string caller, string playerId = "steam:76561198000000000")
        {
            var call = Endpoint.Call(function);
            if (caller != null) call["caller"] = caller;
            call["playerId"] = playerId;
            if (playerId == null) call["grant"] = null;
            return call;
        }
        var server = await e.CallAsync(As("rewardMatch", "server", playerId: null));
        Assert.Equal((200, "Server|nobody"), (server.status, (string)server.body["result"]));
        Assert.Equal(403, (await e.CallAsync(As("rewardMatch", "player"))).status);
        // No caller field: a backend from before servers could call, so a player.
        Assert.Equal(403, (await e.CallAsync(As("rewardMatch", null))).status);
        Assert.Equal(403, (await e.CallAsync(As("whoAmI", "server"))).status);
        Assert.Equal("Player", (string)(await e.CallAsync(As("either", "player"))).body["result"]);
        Assert.Equal("Server", (string)(await e.CallAsync(As("either", "server"))).body["result"]);
        Assert.Equal(400, (await e.CallAsync(As("either", "admin"))).status);
    }

    [Fact]
    public async Task A_scheduled_run_says_which_schedule_fired_it_and_a_players_call_never_does()
    {
        await using var e = await Endpoint.StartAsync();
        JObject Call(string caller, string playerId, string schedule)
        {
            var call = Endpoint.Call("whichSchedule");
            call["caller"] = caller;
            call["playerId"] = playerId;
            if (playerId == null) call["grant"] = null;
            if (schedule != null) call["schedule"] = schedule;
            return call;
        }
        Assert.Equal("Server|weeklyRewards", (string)(await e.CallAsync(Call("server", null, "weeklyRewards"))).body["result"]);
        Assert.Equal("Server|none", (string)(await e.CallAsync(Call("server", null, null))).body["result"]);
        Assert.Equal("Player|none", (string)(await e.CallAsync(Call("player", "steam:76561198000000000", "weeklyRewards"))).body["result"]);
        var test = FunctionContext.ForTest("steam:1", schedule: "weeklyRewards");
        Assert.Equal((FunctionCaller.Server, (string)null, "weeklyRewards"), (test.caller, test.playerId, test.schedule));
    }

    [Fact]
    public async Task A_rules_call_hands_over_its_event_as_sent_and_a_players_call_never_does()
    {
        await using var e = await Endpoint.StartAsync();
        JObject Call(string caller, JObject @event, string rule = "slayerBadge")
        {
            var call = Endpoint.Call("whichEvent");
            call["caller"] = caller;
            if (rule != null) call["rule"] = rule;
            if (@event != null) call["event"] = @event;
            return call;
        }
        // Read as sent: JObject.Parse would make the ISO strings dates before they were even sent.
        static JObject Json(string text) =>
            JObject.Load(new Newtonsoft.Json.JsonTextReader(new StringReader(text)) { DateParseHandling = Newtonsoft.Json.DateParseHandling.None });
        var kills = Json(
            "{\"id\":\"evt_1\",\"type\":\"stat.changed\",\"at\":\"2026-11-23T12:00:00.000Z\",\"playerId\":\"steam:76561198000000000\"," +
            "\"entity\":{\"type\":\"characters\",\"id\":\"ent_7\"},\"source\":\"server\"," +
            "\"data\":{\"stat\":\"kills\",\"previous\":99,\"value\":100,\"period\":\"2026-11-23T00:00:00.000Z\"}}");
        // Dates in the data stay the strings they were.
        Assert.Equal("slayerBadge|steam:76561198000000000|evt_1|stat.changed|2026-11-23T12:00:00.0000000+00:00|steam:76561198000000000|characters/ent_7|server|kills|2026-11-23T00:00:00.000Z|100",
            (string)(await e.CallAsync(Call("server", kills))).body["result"]);

        // An event about nobody (player.deleted has no fields and no grant): data is empty, not null.
        var deleted = Json("{\"id\":\"evt_2\",\"type\":\"player.deleted\",\"at\":\"2026-11-23T12:00:00.000Z\",\"playerId\":null,\"entity\":null,\"source\":\"backend\",\"data\":{}}");
        var nobody = Call("server", deleted, "eraseElsewhere");
        nobody["playerId"] = null;
        nobody["grant"] = null;
        Assert.Equal("eraseElsewhere|nobody|evt_2|player.deleted|2026-11-23T12:00:00.0000000+00:00|nobody|own|backend|-|-|0",
            (string)(await e.CallAsync(nobody)).body["result"]);

        // A server's own call has none; a rule's call with an event that is not one is refused unread.
        Assert.Equal("Server|none|none", (string)(await e.CallAsync(Call("server", null, null))).body["result"]);
        Assert.Equal(400, (await e.CallAsync(Call("server", JObject.Parse("{\"type\":\"stat.changed\"}")))).status);
    }

    [Fact]
    public async Task Only_a_server_call_can_be_a_rules()
    {
        await using var e = await Endpoint.StartAsync();
        var call = Endpoint.Call("whichEvent");
        call["caller"] = "player";
        call["rule"] = "slayerBadge";
        call["event"] = JObject.Parse("{\"id\":\"evt_1\",\"type\":\"stat.changed\",\"at\":\"2026-11-23T12:00:00.000Z\",\"playerId\":null,\"entity\":null,\"source\":\"server\",\"data\":{}}");
        Assert.Equal("Player|none|none", (string)(await e.CallAsync(call)).body["result"]);
        var plain = FunctionContext.ForTest("steam:1");
        Assert.Null(plain.@event);
        Assert.Null(plain.rule);

        var test = FunctionContext.ForTest(null, @event: FunctionEvent.ForTest("stat.changed", new { stat = "kills", value = 100 }, "steam:1"), rule: "slayerBadge");
        Assert.Equal((FunctionCaller.Server, "steam:1", "slayerBadge", "test", "kills", 100.0),
            (test.caller, test.playerId, test.rule, test.@event.source, (string)test.@event.data["stat"], (double)test.@event.data["value"]));
        Assert.StartsWith("evt_test_", test.@event.id);
        Assert.Equal("test", FunctionContext.ForTest(null, @event: FunctionEvent.ForTest("custom.matchEnded")).rule);
    }

    [Fact]
    public void A_server_call_for_no_player_has_no_backend_to_act_with()
    {
        var ctx = FunctionContext.ForTest(null, caller: FunctionCaller.Server);
        Assert.Equal(FunctionCaller.Server, ctx.caller);
        var error = Assert.Throws<InvalidOperationException>(() => ctx.backend);
        Assert.Contains("no player", error.Message);
    }

    [Fact]
    public void Stubs_give_each_function_a_typed_call_on_the_clients_its_callers_can_use()
    {
        var stubs = FunctionStubs.Generate(PurrFunctions.DiscoverTypes(new[] { typeof(GameFunctions) }));
        // A player function: on the game's client, with its argument and result types.
        Assert.Contains(
            "public static Task<HttpResult<FunctionResult<global::GameFunctions.ClaimResult>>> ClaimDailyRewardAsync(this IFunctionsClient functions, global::GameFunctions.ClaimArgs args, CancellationToken cancellationToken = default) =>\n" +
            "            functions.CallAsync<global::GameFunctions.ClaimResult>(\"claimDailyReward\", args, cancellationToken);", stubs);
        // A server function: on the server's client only, with the player it is for.
        Assert.Contains(
            "public static Task<HttpResult<FunctionResult<string>>> RewardMatchAsync(this IServerFunctionsClient functions, string playerId = null, CancellationToken cancellationToken = default) =>\n" +
            "            functions.CallAsync<string>(\"rewardMatch\", null, playerId, cancellationToken);", stubs);
        Assert.DoesNotContain("RewardMatchAsync(this IFunctionsClient", stubs);
        Assert.DoesNotContain("ClaimDailyRewardAsync(this IServerFunctionsClient", stubs);
        // Any: both. A Task is object, a Task<long> long, an int argument int.
        Assert.Contains("EitherAsync(this IFunctionsClient", stubs);
        Assert.Contains("EitherAsync(this IServerFunctionsClient", stubs);
        Assert.Contains("Task<HttpResult<FunctionResult<object>>> NothingAsync(this IFunctionsClient functions, CancellationToken", stubs);
        Assert.Contains("Task<HttpResult<FunctionResult<long>>> SaveLevelAsync(this IFunctionsClient functions, int args, CancellationToken", stubs);
        Assert.Contains("namespace PurrNet.Services", stubs);
        Assert.StartsWith("// <auto-generated>", stubs);
        Assert.Equal(stubs, FunctionStubs.Generate(PurrFunctions.DiscoverTypes(new[] { typeof(GameFunctions) })));
    }

    [Fact]
    public void Stubs_refuse_a_type_the_game_cannot_see_naming_the_function()
    {
        var functions = PurrFunctions.DiscoverTypes(new[] { typeof(GameFunctions) });
        var shared = Directory.CreateTempSubdirectory("purr-shared-");
        try
        {
            File.WriteAllText(Path.Combine(shared.FullName, "Claim.cs"), "namespace G { public sealed class ClaimArgs { public int day; } }");
            var error = Assert.Throws<InvalidOperationException>(() => FunctionStubs.Generate(functions, new StubOptions { sharedFolder = shared.FullName }));
            Assert.Contains("claimDailyReward", error.Message);
            Assert.Contains("ClaimResult", error.Message);
            Assert.Contains("shared folder", error.Message);
            File.WriteAllText(Path.Combine(shared.FullName, "Result.cs"), "namespace G { public sealed class ClaimResult { public int gems; } }");
            Assert.Contains("ClaimDailyRewardAsync", FunctionStubs.Generate(functions, new StubOptions { sharedFolder = shared.FullName }));
        }
        finally
        {
            shared.Delete(true);
        }
        var hidden = Assert.Throws<InvalidOperationException>(() => FunctionStubs.Generate(PurrFunctions.DiscoverTypes(new[] { typeof(HiddenTypes) })));
        Assert.Contains("not public", hidden.Message);
        var twins = Assert.Throws<InvalidOperationException>(() => FunctionStubs.Generate(PurrFunctions.DiscoverTypes(new[] { typeof(CaseTwins) })));
        Assert.Contains("SpinAsync", twins.Message);
        Assert.Throws<ArgumentException>(() => FunctionStubs.Generate(functions, new StubOptions { @namespace = "Bad Name; class X" }));
    }

    [Fact]
    public void No_signing_key_means_the_endpoint_does_not_start()
    {
        var builder = WebApplication.CreateSlimBuilder();
        var app = builder.Build();
        var error = Assert.Throws<InvalidOperationException>(() =>
            app.MapPurrFunctions("/purr", new PurrFunctionsOptions { signingKeys = new Dictionary<string, string>(), types = new[] { typeof(GameFunctions) } }));
        Assert.Contains("PURR_FUNCTION_KEYS", error.Message);
    }

    [Fact]
    public void Keys_are_read_from_their_environment_form()
    {
        var keys = PurrFunctions.ReadKeys(" fk_one=fks_a , fk_two=fks_b;junk;sk_x=fks_c;fk_three=notasecret ");
        Assert.Equal(new Dictionary<string, string> { ["fk_one"] = "fks_a", ["fk_two"] = "fks_b" }, keys);
    }
}
