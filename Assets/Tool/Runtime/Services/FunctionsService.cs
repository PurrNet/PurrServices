using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// The studio's cloud code functions (PurrNet Backend, docs/CLOUD_CODE_DESIGN.md), called by the signed-in player:
    /// <c>PurrServices.functions</c>. The function runs on the studio's server, knows the caller from the
    /// backend's sign-in (never from the arguments), and acts on PurrNet Backend for that player only.
    /// </summary>
    public interface IFunctionsClient
    {
        /// <summary>
        /// Calls <paramref name="name"/> with <paramref name="args"/> (any JSON value, or null) and reads its result as
        /// <typeparamref name="T"/>. A refusal by the function is <see cref="FunctionErrors.FunctionError"/> with the
        /// function's own code in <see cref="ServiceErrorDetail.functionError"/>. Other failures:
        /// <see cref="FunctionErrors.NotFound"/>, <see cref="FunctionErrors.ArgsTooLarge"/>, <see cref="FunctionErrors.Failed"/>,
        /// <see cref="FunctionErrors.Timeout"/> (it may still have run), <see cref="PlayerDataErrors.RateLimited"/>,
        /// <see cref="FunctionErrors.QuotaExceeded"/>; for PurrNet-hosted functions also <see cref="FunctionErrors.Paused"/>,
        /// <see cref="FunctionErrors.HostingBusy"/> and <see cref="FunctionErrors.Waking"/> (the function did not run: try
        /// again after <see cref="HttpResult{T}.retryAfterSeconds"/>). On this side: <see cref="ClientErrors"/> (no
        /// connection, a timeout, nothing configured). <see cref="HttpResult{T}.error"/> is always a sentence for the
        /// developer saying what happened; show players your own text, chosen by code. A call is never retried by the
        /// backend; retry only what is safe to do twice.
        /// </summary>
        Task<HttpResult<FunctionResult<T>>> CallAsync<T>(string name, object args = null, CancellationToken cancellationToken = default);

        /// <summary>As <see cref="CallAsync{T}"/>, for a function whose result the game does not read.</summary>
        Task<HttpResult<FunctionResult<object>>> CallAsync(string name, object args = null, CancellationToken cancellationToken = default);
    }

    /// <summary>What a function answered.</summary>
    public sealed class FunctionResult<T>
    {
        public T result;
    }

    /// <summary>The <see cref="HttpResult{T}.errorCode"/> values a function call can fail with.</summary>
    public static class FunctionErrors
    {
        /// <summary>The function refused the call; its own code is <see cref="ServiceErrorDetail.functionError"/>.</summary>
        public const string FunctionError = "function_error";
        /// <summary>No function of that name is deployed in this project and scope.</summary>
        public const string NotFound = "function_not_found";
        /// <summary>The arguments, as JSON, are larger than the function takes (<see cref="ServiceErrorDetail.limit"/>).</summary>
        public const string ArgsTooLarge = "function_args_too_large";
        /// <summary>The function failed or answered something that is not a result.</summary>
        public const string Failed = "function_failed";
        /// <summary>
        /// The function was not called (HTTP 503): its endpoint (or hosted version) failed 5 calls in a row, so the backend
        /// leaves it alone for a short while. Safe to call again after <see cref="HttpResult{T}.retryAfterSeconds"/>.
        /// </summary>
        public const string BackingOff = "function_backing_off";
        /// <summary>
        /// The function was not called (HTTP 429): this scope already runs as many hosted calls at once as it may (five).
        /// Safe to call again after <see cref="HttpResult{T}.retryAfterSeconds"/>.
        /// </summary>
        public const string Busy = "function_busy";
        /// <summary>
        /// The function was not called (HTTP 429): this player already runs as many PurrNet-hosted calls at once in the
        /// scope as one player may (two), so one player never holds every place of the scope. Safe to call again once
        /// their calls answered, after <see cref="HttpResult{T}.retryAfterSeconds"/>.
        /// </summary>
        public const string PlayerBusy = "function_player_busy";
        /// <summary>
        /// The function was not called (HTTP 429): the project already holds its share of the backend server's
        /// PurrNet-hosted calls in flight (32). Safe to call again after <see cref="HttpResult{T}.retryAfterSeconds"/>.
        /// </summary>
        public const string ProjectBusy = "function_project_busy";
        /// <summary>No answer within the function's timeout. It may still have run.</summary>
        public const string Timeout = "function_timeout";
        /// <summary>This backend has functions switched off.</summary>
        public const string Unavailable = "functions_unavailable";
        /// <summary>
        /// The project (or, for a free project, its account's free projects together) has used this month's calls; refused
        /// until the UTC month turns (<see cref="ServiceErrorDetail.resetsAt"/>, <see cref="HttpResult{T}.retryAfterSeconds"/>).
        /// A plan on the project raises it. Retrying sooner does not help.
        /// </summary>
        public const string QuotaExceeded = "function_quota_exceeded";
        /// <summary>
        /// The project's PurrNet-hosted functions have used this month's compute ceiling (HTTP 429); hosted calls are refused
        /// until the UTC month turns (<see cref="ServiceErrorDetail.resetsAt"/>, <see cref="HttpResult{T}.retryAfterSeconds"/>;
        /// <see cref="ServiceErrorDetail.used"/> and <see cref="ServiceErrorDetail.limit"/> in compute seconds). The function
        /// did not run. Retrying sooner does not help; a studio's own endpoint is never held to it.
        /// </summary>
        public const string HostingComputeExceeded = "hosting_compute_exceeded";
        /// <summary>
        /// The project was deleted on the PurrNet website (HTTP 403): none of its cloud code runs, and the function was not
        /// called. Retrying does not help; the project is purged 30 days after its deletion unless PurrNet restores it.
        /// </summary>
        public const string ProjectDeleted = "project_deleted";
        /// <summary>
        /// The project's PurrNet Backend service lapsed on the PurrNet website (HTTP 403): paused, canceled or expired, so
        /// the project is read-only. Not only function calls get it: every write is refused (data, files, stats, inventory
        /// and the rest, from players, servers and the studio's tools), and no cloud code runs. Reads, exports and a player's
        /// account deletion still work. Retrying does not help; the studio renews the backend service on the PurrNet
        /// website. 90 days into the lapse the project's backend data is erased.
        /// </summary>
        public const string BackendServiceLapsed = "backend_service_lapsed";
        /// <summary>
        /// PurrNet has paused the game's hosted functions (HTTP 503): every call is refused until they are resumed, and the
        /// function did not run. Retrying soon does not help; tell the player online features are paused.
        /// </summary>
        public const string Paused = "functions_paused";
        /// <summary>
        /// PurrNet's hosted functions are at capacity (HTTP 503); the function did not run, so the call is safe to make
        /// again after <see cref="HttpResult{T}.retryAfterSeconds"/> (about 30 s).
        /// </summary>
        public const string HostingBusy = "hosting_busy";
        /// <summary>
        /// The game's hosted functions are starting after a quiet spell, or a deploy is finishing (HTTP 503); the function
        /// did not run, so the call is safe to make again after <see cref="HttpResult{T}.retryAfterSeconds"/> (about 5 s).
        /// </summary>
        public const string Waking = "function_waking";
        /// <summary>
        /// PurrNet hosting cannot take calls for this scope right now (HTTP 503); the function did not run. Try again later.
        /// </summary>
        public const string HostingUnavailable = "hosting_unavailable";

        static readonly Regex CodeRe = new Regex("^[a-z][a-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

        /// <summary>Whether <paramref name="code"/> has the shape of a function's own error code.</summary>
        public static bool IsFunctionCode(string code) => code != null && CodeRe.IsMatch(code);
    }

    /// <summary>
    /// The studio's cloud code functions, called by a game server with the project's secret key:
    /// <see cref="PlayerServerClient.Functions"/>. Only functions deployed with <c>callers</c> Servers or Any answer;
    /// to a server every other function is <see cref="FunctionErrors.NotFound"/>.
    /// </summary>
    public interface IServerFunctionsClient
    {
        /// <summary>
        /// Calls <paramref name="name"/> with <paramref name="args"/> for <paramref name="playerId"/> (the function then acts
        /// for that player with a grant), or for no player when it is null. The answers are those of
        /// <see cref="IFunctionsClient.CallAsync{T}"/>; <see cref="PlayerDataErrors.InvalidPlayerId"/> for a malformed id.
        /// </summary>
        Task<HttpResult<FunctionResult<T>>> CallAsync<T>(string name, object args = null, string playerId = null, CancellationToken cancellationToken = default);

        /// <summary>As <see cref="CallAsync{T}"/>, for a function whose result the server does not read.</summary>
        Task<HttpResult<FunctionResult<object>>> CallAsync(string name, object args = null, string playerId = null, CancellationToken cancellationToken = default);
    }

    public sealed class FunctionsService : IFunctionsClient
    {
        internal const string BasePath = "/api/functions/";
        static readonly Regex NameRe = new Regex("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
        readonly ServiceHttp _http;

        public FunctionsService(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        /// <summary>The name, checked: a valid name is safe in a path as it is.</summary>
        internal static string CheckName(string name)
        {
            if (name == null || !NameRe.IsMatch(name))
                throw new ArgumentException("A function's name is a letter, then letters, digits and _, 64 at most", nameof(name));
            return name;
        }

        public Task<HttpResult<FunctionResult<T>>> CallAsync<T>(string name, object args = null, CancellationToken cancellationToken = default) =>
            _http.PostAsync<FunctionResult<T>>(BasePath + CheckName(name), new Dictionary<string, object> { ["args"] = args }, cancellationToken);

        public Task<HttpResult<FunctionResult<object>>> CallAsync(string name, object args = null, CancellationToken cancellationToken = default) =>
            CallAsync<object>(name, args, cancellationToken);
    }

    public sealed class ServerFunctionsClient : IServerFunctionsClient
    {
        internal const string BasePath = "/api/server/functions/";
        readonly ServiceHttp _http;

        public ServerFunctionsClient(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        public Task<HttpResult<FunctionResult<T>>> CallAsync<T>(string name, object args = null, string playerId = null, CancellationToken cancellationToken = default)
        {
            var body = new Dictionary<string, object> { ["args"] = args };
            // Left out, not null: the backend takes a player id or nothing.
            if (playerId != null) body["playerId"] = playerId;
            return _http.PostAsync<FunctionResult<T>>(BasePath + FunctionsService.CheckName(name), body, cancellationToken);
        }

        public Task<HttpResult<FunctionResult<object>>> CallAsync(string name, object args = null, string playerId = null, CancellationToken cancellationToken = default) =>
            CallAsync<object>(name, args, playerId, cancellationToken);
    }

    /// <summary>
    /// A game server's own events (PurrNet Backend's events and rules), sent with the project's secret key:
    /// <see cref="PlayerServerClient.Events"/>. A rule waiting for <c>custom.&lt;name&gt;</c> calls one of the scope's
    /// functions about it (as the server, for the player the event names). Players never send events.
    /// </summary>
    public interface IServerEventsClient
    {
        /// <summary>
        /// Sends <c>custom.<paramref name="name"/></c> about <paramref name="playerId"/> (null: about nobody) with
        /// <paramref name="data"/>, a JSON object of at most <see cref="EventLimits.MaxDataBytes"/> bytes (null for none)
        /// whose top-level fields a rule's conditions read. The answer (202) is the same whether or not a rule wants it:
        /// <see cref="SentEvent.id"/> is what the function sees as the event's id. Failures:
        /// <see cref="EventErrors.InvalidEvent"/> (data that is not an object), <see cref="EventErrors.TooLarge"/>,
        /// <see cref="PlayerDataErrors.InvalidPlayerId"/>, <see cref="PlayerDataErrors.RateLimited"/> (the server's budget).
        /// A name no event can have is refused before anything is sent (<see cref="ArgumentException"/>).
        /// </summary>
        Task<HttpResult<SentEvent>> SendAsync(string name, object data = null, string playerId = null, CancellationToken cancellationToken = default);
    }

    /// <summary>What the backend answered to a custom event.</summary>
    public sealed class SentEvent
    {
        /// <summary><c>evt_...</c>: the id a rule's function gets as the event's.</summary>
        public string id;
        /// <summary><c>custom.&lt;name&gt;</c>.</summary>
        public string type;
    }

    public static class EventLimits
    {
        /// <summary>The most a custom event's data may take, as JSON bytes.</summary>
        public const int MaxDataBytes = 4 * 1024;
    }

    /// <summary>The <see cref="HttpResult{T}.errorCode"/> values sending an event can fail with.</summary>
    public static class EventErrors
    {
        /// <summary>The name or data is not an event's (data must be a JSON object).</summary>
        public const string InvalidEvent = "invalid_event";
        /// <summary>The data is larger than <see cref="EventLimits.MaxDataBytes"/> as JSON (HTTP 413).</summary>
        public const string TooLarge = "event_too_large";
    }

    public sealed class ServerEventsClient : IServerEventsClient
    {
        internal const string Path = "/api/server/events";
        readonly ServiceHttp _http;

        public ServerEventsClient(ServiceHttp http) => _http = http ?? throw new ArgumentNullException(nameof(http));

        public Task<HttpResult<SentEvent>> SendAsync(string name, object data = null, string playerId = null, CancellationToken cancellationToken = default)
        {
            // An event's name follows a function's rule (it becomes custom.<name>).
            if (name == null || name.StartsWith("custom.", StringComparison.Ordinal))
                throw new ArgumentException("An event's name is the part after custom.: a letter, then letters, digits and _, 64 at most", nameof(name));
            var body = new Dictionary<string, object> { ["name"] = FunctionsService.CheckName(name) };
            // Left out, not null: the backend takes a player id and data, or nothing.
            if (playerId != null) body["playerId"] = playerId;
            if (data != null) body["data"] = data;
            return _http.PostAsync<SentEvent>(Path, body, cancellationToken);
        }
    }
}
