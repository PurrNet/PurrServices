using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json.Linq;
using PurrNet.Services;

namespace PurrNet.Functions
{
    /// <summary>
    /// One call of a function: who called it (from the backend's sign-in, never from the game) and a client that acts
    /// for that player on PurrNet Backend for the length of the call. PurrNet's style, as in PurrServices: camelCase
    /// properties, PascalCase methods.
    /// </summary>
    public sealed class FunctionContext
    {
        PlayerServerClient _backend;
        readonly string _grant;
        readonly CancellationTokenSource _cancel;
        readonly Dictionary<string, string> _secrets;
        readonly Func<IServiceTransport> _transport;
        IServiceTransport _madeTransport;
        readonly Func<HttpClient> _makeHttp;
        HttpClient _http;
        readonly Action<FunctionContext, string> _onLog;
        readonly FunctionLog _log = new FunctionLog();
        volatile bool _ended;

        internal FunctionContext(string functionName, string callId, FunctionCaller caller, string projectId, string scope, string playerId, string backendUrl,
            string grant, CancellationToken cancellationToken, Dictionary<string, string> secrets = null, Func<IServiceTransport> transport = null,
            Action<FunctionContext, string> onLog = null, Func<HttpClient> http = null)
        {
            _makeHttp = http;
            this.functionName = functionName;
            this.callId = callId;
            this.caller = caller;
            this.projectId = projectId;
            this.scope = scope;
            this.playerId = playerId;
            this.backendUrl = backendUrl;
            _grant = grant;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            this.cancellationToken = _cancel.Token;
            _secrets = secrets ?? new Dictionary<string, string>(StringComparer.Ordinal);
            _transport = transport;
            _onLog = onLog;
        }

        /// <summary>
        /// Ends the call: its token is cancelled, its backend client closed and refused from now on, its secrets cleared.
        /// Nothing of one call is left for the next.
        /// </summary>
        internal void End()
        {
            _ended = true;
            try { _cancel.Cancel(); } catch (AggregateException) { }
            (_madeTransport as IDisposable)?.Dispose();
            _madeTransport = null;
            _http?.Dispose();
            _http = null;
            _backend = null;
            _secrets.Clear();
        }

        /// <summary>
        /// Writes a line to this call's log. Hosted by PurrNet, the log is kept with the call for the studio to read (200
        /// lines and 16 KB a call, then the rest is cut); on a studio's own host it goes to that host's logger. Not for
        /// secrets or other players' details: whoever reads the project's logs reads it.
        /// </summary>
        public void Log(string line)
        {
            if (_ended) return;
            if (_log.Add(line)) _onLog?.Invoke(this, line ?? "");
        }

        /// <summary>What this call logged, as it is kept (and the cut line, when it was cut).</summary>
        public IReadOnlyList<string> logs => _log.Lines();

        /// <summary>
        /// The scope's secrets (set in the dashboard), for this call only: names to values. Hosted by PurrNet they come with
        /// each call and are gone when it ends; on a studio's own host there are none (keep them on that host).
        /// </summary>
        public IReadOnlyDictionary<string, string> secrets => _secrets;

        /// <summary>
        /// A context for calling a function directly in a test, as <paramref name="playerId"/>. <paramref name="backend"/>
        /// is what <see cref="backend"/> answers (a client against a local backend, or one over a fake transport); left
        /// out, using <see cref="backend"/> throws.
        /// </summary>
        /// <remarks>
        /// <paramref name="schedule"/>: as a scheduled run (the caller is then a server, for no player).
        /// <paramref name="event"/>: as a rule's call about that event (<see cref="FunctionEvent.ForTest"/>; the caller is
        /// then a server, for the event's player), from the rule <paramref name="rule"/> ("test" when left out).
        /// <paramref name="http"/>: what <see cref="http"/> answers, such as a client over a fake handler.
        /// </remarks>
        public static FunctionContext ForTest(string playerId, PlayerServerClient backend = null, string scope = "editor", string functionName = "test",
            FunctionCaller caller = FunctionCaller.Player, string schedule = null, FunctionEvent @event = null, string rule = null,
            IDictionary<string, string> secrets = null, HttpClient http = null)
        {
            // A scheduled run is a server calling, for no player; a rule's call is a server calling, for the event's player.
            var scheduled = schedule != null;
            var fromRule = !scheduled && @event != null;
            var context = new FunctionContext(functionName, "call_test_" + Guid.NewGuid().ToString("N"),
                scheduled || fromRule ? FunctionCaller.Server : caller, "test-project", scope,
                scheduled ? null : fromRule ? @event.playerId : playerId, null, null, CancellationToken.None,
                secrets == null ? null : new Dictionary<string, string>(secrets, StringComparer.Ordinal));
            context._backend = backend;
            context._http = http;
            context.schedule = schedule;
            if (fromRule)
            {
                context.@event = @event;
                context.rule = rule ?? "test";
            }
            return context;
        }

        /// <summary>
        /// The schedule that ran this call (the backend's scheduled functions: <see cref="caller"/> is then a server, for no
        /// player), or null for a call from a game or a game server.
        /// </summary>
        public string schedule { get; internal set; }

        /// <summary>
        /// The event a rule called this function about (the backend's events and rules: <see cref="caller"/> is then a
        /// server, and <see cref="playerId"/> the event's player), or null for any other call. <c>ctx.@event</c> in C#:
        /// <c>event</c> is a keyword. At least once: a function that must act once per event keys it on
        /// <see cref="FunctionEvent.id"/>.
        /// </summary>
        public FunctionEvent @event { get; internal set; }

        /// <summary>The name of the rule that made this call, or null when no rule did (see <c>@event</c>).</summary>
        public string rule { get; internal set; }

        public string functionName { get; }

        /// <summary>
        /// This call's id (<c>call_...</c>). The backend never retries a call, but a game may call again after a timeout:
        /// key a change on this id when doing it twice would be wrong.
        /// </summary>
        public string callId { get; }

        /// <summary>
        /// Who called: a signed-in player for themself, or a game server with the project's secret key (for the player it
        /// named, or for none: then <see cref="playerId"/> is null). Only what the function's <c>callers</c> allow arrives.
        /// </summary>
        public FunctionCaller caller { get; }

        public string projectId { get; }

        /// <summary>The scope the game called in (<c>production</c>, <c>editor</c>, ...).</summary>
        public string scope { get; }

        /// <summary>
        /// The player the call is for, as the backend's sign-in knows them (<c>steam:7656...</c>): the player who called,
        /// or the one a game server named. Null when a server called for no player.
        /// </summary>
        public string playerId { get; }

        /// <summary>Where the backend is; null when it has no public address set (then <see cref="backend"/> is unavailable).</summary>
        public string backendUrl { get; }

        /// <summary>Ends when the game's request ends (the backend's timeout, or the connection closing), and when the call returns.</summary>
        public CancellationToken cancellationToken { get; }

        /// <summary>
        /// PurrNet Backend acting for <see cref="playerId"/> with the call grant: that player's data, files, stats,
        /// inventory, entities, friends and passes. Another player is refused by the backend; for that, keep the
        /// project's secret key on this host and make your own <see cref="PlayerServerClient"/>.
        /// </summary>
        public PlayerServerClient backend
        {
            get
            {
                if (_ended) throw new InvalidOperationException("This call has ended: its backend client is closed with it");
                if (_backend != null) return _backend;
                if (string.IsNullOrEmpty(playerId))
                    throw new InvalidOperationException("This call is for no player (a game server called it without one), so it has no grant: keep the project's secret key on this host and make your own PlayerServerClient");
                if (string.IsNullOrEmpty(backendUrl))
                    throw new InvalidOperationException("The backend sent no address of its own (PURR_BACKEND_PUBLIC_URL is not set there), so this call cannot reach it");
                if (_transport != null && _madeTransport == null) _madeTransport = _transport();
                return _backend = PlayerServerClient.ForFunctionCall(backendUrl, _grant, scope, _madeTransport);
            }
        }

        /// <summary>The longest one request through <see cref="http"/> may take: a call is never longer (15 s).</summary>
        internal static readonly TimeSpan HttpTimeout = TimeSpan.FromSeconds(15);

        /// <summary>
        /// For services outside PurrNet, such as a game server provider's API: an <see cref="HttpClient"/> for this call,
        /// closed with it. Pass <see cref="cancellationToken"/> to each request. Hosted by PurrNet it reaches only https
        /// addresses on the scope's allowed hosts (the dashboard's Cloud code page), and only from a function whose
        /// <c>callers</c> are <see cref="FunctionCallers.Servers"/>; on a studio's own host, anything that host can. It
        /// follows no redirects and carries nothing of the backend's.
        /// </summary>
        public HttpClient http
        {
            get
            {
                if (_ended) throw new InvalidOperationException("This call has ended: its HTTP client is closed with it");
                return _http ??= _makeHttp != null ? _makeHttp() : new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { Timeout = HttpTimeout };
            }
        }

        /// <summary>The caller's saved values: <c>backend.Data(playerId)</c>.</summary>
        public IPlayerDataClient data => backend.Data(playerId);

        /// <summary>The caller's stats: <c>backend.Stats(playerId)</c>.</summary>
        public IPlayerStatsClient stats => backend.Stats(playerId);

        /// <summary>The caller's inventory: <c>backend.Inventory(playerId)</c>.</summary>
        public IServerInventoryClient inventory => backend.Inventory(playerId);

        /// <summary>The caller's files: <c>backend.Files(playerId)</c>.</summary>
        public IPlayerFilesClient files => backend.Files(playerId);
    }

    /// <summary>
    /// What happened, as PurrNet Backend raised it (its stats, inventory, payments, trades, friends, an account deleted)
    /// or a game server sent it (<c>custom.&lt;name&gt;</c>): handed to the function a rule calls about it,
    /// <see cref="FunctionContext.@event"/>.
    /// </summary>
    public sealed class FunctionEvent
    {
        public FunctionEvent(string id, string type, DateTimeOffset at, string playerId, FunctionEventEntity entity, string source, JObject data)
        {
            this.id = id ?? throw new ArgumentNullException(nameof(id));
            this.type = type ?? throw new ArgumentNullException(nameof(type));
            this.at = at;
            this.playerId = playerId;
            this.entity = entity;
            this.source = source;
            this.data = data ?? new JObject();
        }

        /// <summary>
        /// A made-up event for a test (<c>source</c> "test", raised now), with <paramref name="data"/> as its fields (an
        /// object, or null for none): <c>FunctionContext.ForTest(null, @event: FunctionEvent.ForTest("stat.changed", new { stat = "kills", value = 100 }, "steam:1"))</c>.
        /// </summary>
        public static FunctionEvent ForTest(string type, object data = null, string playerId = null, FunctionEventEntity entity = null) =>
            new FunctionEvent("evt_test_" + Guid.NewGuid().ToString("N"), type, DateTimeOffset.UtcNow, playerId, entity, "test",
                data == null ? new JObject() : PurrFunctions.WriteJsonObject(data));

        /// <summary><c>evt_...</c>, unique: a delivery may come more than once, so act once per id.</summary>
        public string id { get; }

        /// <summary>
        /// <c>stat.changed</c>, <c>inventory.changed</c>, <c>payment.paid</c>, <c>payment.refunded</c>, <c>trade.done</c>,
        /// <c>friend.added</c>, <c>player.deleted</c>, or a game server's <c>custom.&lt;name&gt;</c>.
        /// </summary>
        public string type { get; }

        /// <summary>When it was raised (UTC).</summary>
        public DateTimeOffset at { get; }

        /// <summary>The player it is about, or null for an event about nobody.</summary>
        public string playerId { get; }

        /// <summary>The player's entity it is about (stats and inventory of a character), or null for the player's own.</summary>
        public FunctionEventEntity entity { get; }

        /// <summary>Who caused it: <c>player</c>, <c>server</c>, <c>backend</c> (payments) or <c>test</c> (the dashboard's Test).</summary>
        public string source { get; }

        /// <summary>
        /// The type's fields (<c>stat.changed</c>: <c>stat</c>, <c>previous</c>, <c>value</c>, <c>period</c>; a custom
        /// event: what the server sent), as JSON: <c>(string)data["stat"]</c>, <c>(double)data["value"]</c>, or
        /// <see cref="DataAs{T}"/>. Empty, never null, for a type without fields.
        /// </summary>
        public JObject data { get; }

        /// <summary><see cref="data"/> read as <typeparamref name="T"/>, with the same JSON settings as a call's arguments.</summary>
        public T DataAs<T>() => PurrFunctions.ReadJson<T>(data);
    }

    /// <summary>One of a player's entities an event is about: its type (<c>characters</c>) and id.</summary>
    public sealed class FunctionEventEntity
    {
        public FunctionEventEntity(string type, string id)
        {
            this.type = type;
            this.id = id;
        }

        public string type { get; }
        public string id { get; }
    }

    /// <summary>
    /// Refuses a call with a code the game receives as <c>function_error</c> with <c>functionError</c> = <see cref="code"/>.
    /// Nothing else from the function reaches the game: the message is for this host's own logs.
    /// </summary>
    public sealed class FunctionError : Exception
    {
        static readonly Regex CodeRe = new Regex("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

        /// <param name="code">Lower-case letters, digits and _, starting with a letter, 64 at most (e.g. <c>already_claimed</c>).</param>
        /// <param name="message">For this host's logs only; never sent to the game.</param>
        public FunctionError(string code, string message = null) : base(message ?? code)
        {
            if (code == null || !CodeRe.IsMatch(code))
                throw new ArgumentException("A function error code is lower-case letters, digits and _, starting with a letter, 64 at most", nameof(code));
            this.code = code;
        }

        public string code { get; }
    }
}
