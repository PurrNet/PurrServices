using System;
using System.Collections.Generic;
using System.Text;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;

namespace PurrNet.Services
{
    public struct HttpResult<T>
    {
        public bool success;
        public T data;
        public int statusCode;
        public string error;
        /// <summary>The service's machine-readable reason for a failure (e.g. "version_conflict"), or null.</summary>
        public string errorCode;
        /// <summary>Server-requested backoff, in seconds; zero when no Retry-After was supplied.</summary>
        public int retryAfterSeconds;
        /// <summary>
        /// What the failure is about, when the service said: the limit that was hit, the operation of a
        /// batch that failed, the stored version of a conflict. Null on success and when it said nothing more.
        /// </summary>
        public ServiceErrorDetail errorDetail;
    }

    /// <summary>
    /// The <see cref="HttpResult{T}.errorCode"/> values of a failure on this side of the network: the service never
    /// answered, or its answer could not be used. <see cref="HttpResult{T}.statusCode"/> is 0 for all but
    /// <see cref="InvalidResponse"/>. Every other code is the service's own (PurrNet Backend README, "Error codes").
    /// </summary>
    public static class ClientErrors
    {
        /// <summary>No connection to the service (offline, DNS, refused, TLS failed). Nothing reached it: safe to send again.</summary>
        public const string Unreachable = "unreachable";
        /// <summary>
        /// No answer within <see cref="ServiceHttp.timeoutSeconds"/>. The request may have reached the service and been
        /// carried out: before sending a write again, read whether it landed.
        /// </summary>
        public const string Timeout = "request_timeout";
        /// <summary>No service address is set (PurrServices settings): nothing was sent.</summary>
        public const string NotConfigured = "not_configured";
        /// <summary>The service address is plain HTTP to another machine, and this client sends only over HTTPS: nothing was sent.</summary>
        public const string InsecureTransport = "insecure_transport";
        /// <summary>The service answered success with something this client could not read (an older client, or a proxy's page).</summary>
        public const string InvalidResponse = "invalid_response";
    }

    /// <summary>
    /// The fields an error answer may carry next to its code (README of PurrNet Backend, "Error codes").
    /// Each is null when the answer did not include it.
    /// </summary>
    [Serializable]
    public sealed class ServiceErrorDetail
    {
        /// <summary>In a batch: the position of the operation that failed, from 0.</summary>
        public int? index;
        /// <summary>In a batch: the key of the operation that failed.</summary>
        public string key;
        /// <summary>For <c>version_conflict</c>: the version stored now (0 = nothing is stored).</summary>
        public int? version;
        /// <summary>For a count limit (<c>key_limit</c>, <c>file_limit</c>, <c>byte_limit</c>, <c>too_many_operations</c>): the limit.</summary>
        public long? limit;
        /// <summary><see cref="FunctionErrors.QuotaExceeded"/>: the month's calls used so far, against <see cref="limit"/>.</summary>
        public long? used;
        /// <summary><see cref="FunctionErrors.QuotaExceeded"/>: when the month turns and calls are allowed again (ISO 8601, UTC).</summary>
        public string resetsAt;
        /// <summary>
        /// <see cref="FunctionErrors.QuotaExceeded"/>: whose calls ran out, <c>project</c> (this project's plan) or
        /// <c>account</c> (the calls its account's free projects share).
        /// </summary>
        public string scope;
        /// <summary>For <c>body_too_large</c> and <c>value_too_large</c>: the most bytes allowed.</summary>
        [JsonProperty("max_bytes")]
        public long? maxBytes;
        /// <summary>For <c>unknown_field</c>: the field that is not taken here.</summary>
        public string field;
        /// <summary>For <c>unknown_field</c>: the fields that are.</summary>
        public string[] allowed;
        /// <summary>For a stats error: the stat it is about.</summary>
        public string name;
        /// <summary>For a value or parameter out of range: the smallest allowed.</summary>
        public long? min;
        /// <summary>For a value or parameter out of range: the largest allowed.</summary>
        public long? max;
        /// <summary>For <c>stat_change_too_large</c>: the most one write may move the stat.</summary>
        public long? maxChange;
        /// <summary>For <c>unknown_parameter</c> and <c>duplicate_parameter</c>: the query parameter.</summary>
        public string parameter;
        /// <summary>For <c>friends_mode</c>: how friends work in this project (one of <see cref="FriendsMode"/>).</summary>
        public string mode;
        /// <summary>For <c>entity_limit</c>: the entity type that is full.</summary>
        public string type;
        /// <summary>
        /// For <c>stat_wrong_entity</c> and <c>entity_leaderboard</c>: the entity type the stat is kept per. Null for a
        /// stat kept per player (the service sends null then, which reads the same as not sent).
        /// </summary>
        public string entity;
        /// <summary>For an inventory error: the item it is about (for a purchase that cannot be paid, the currency).</summary>
        public string item;
        /// <summary>For <c>stack_limit</c>: the most of <see cref="item"/> one holder may have.</summary>
        public long? maxStack;
        /// <summary>For <c>price_changed</c>: the catalog's current price for one of <see cref="item"/>, <c>{ currency: amount }</c>.</summary>
        public Dictionary<string, long> price;
        /// <summary>For an inventory change about one instance (<c>not_found</c>, <c>version_conflict</c>, <c>duplicate_instance</c>, <c>item_held</c>): its id.</summary>
        public string instance;
        /// <summary>For <c>purchase_limit</c>: the period the limit counts in (one of <see cref="PurchasePeriod"/>).</summary>
        public string per;
        /// <summary>For a trade error about a line or a limit: <c>give</c> or <c>want</c> (an offer), <c>from</c> or <c>to</c> (a server's approve).</summary>
        public string side;
        /// <summary>
        /// For <c>trade_closed</c>: where the offer is (one of <see cref="TradeState"/>). For <c>order_closed</c>: where the
        /// order is (one of <see cref="PurchaseOrderState"/>).
        /// </summary>
        public string state;
        /// <summary>For a season or battle pass error: the season.</summary>
        public string season;
        /// <summary>For <c>season_misconfigured</c>: the battle pass's stat.</summary>
        public string stat;
        /// <summary>For <c>pass_required</c>: the pass item.</summary>
        public string pass;
        /// <summary>For a claim refused for one tier: its number.</summary>
        public int? tier;
        /// <summary>For <c>tier_locked</c>: the progress the tier unlocks at.</summary>
        public long? at;
        /// <summary>For <c>tier_locked</c>: the holder's progress.</summary>
        public long? progress;
        /// <summary>For a payment error about a provider (<c>unknown_provider</c>, <c>provider_flow</c>, <c>provider_unavailable</c>): its id.</summary>
        public string provider;
        /// <summary>For <c>provider_flow</c>: the way the provider takes purchases (one of <see cref="PaymentFlow"/>).</summary>
        public string flow;
        /// <summary>For a payment error about a product (<c>unknown_product</c>, <c>product_limit</c>, <c>product_unavailable</c>): its id.</summary>
        public string product;
        /// <summary>For <c>function_error</c>: the code the studio's function refused the call with (e.g. <c>already_claimed</c>).</summary>
        public string functionError;
        /// <summary>For <c>player_already_imported</c>: the legacy id of the same source the player already took.</summary>
        public string legacyId;
        /// <summary>For <c>import_invalid</c>: what is wrong with the staged account.</summary>
        public List<LegacyImportProblem> problems;
        /// <summary>
        /// For <c>name_taken</c>: the pool of unique names the name is taken in, <c>players</c> (display names),
        /// <c>type:&lt;entity type&gt;</c> or <c>group:&lt;name group&gt;</c>.
        /// </summary>
        public string pool;
        /// <summary>For <c>rename_item_required</c>: how many of <see cref="item"/> a rename takes.</summary>
        public long? amount;
        /// <summary>For <c>rename_cooldown</c>: when the player may rename again (ISO 8601, UTC).</summary>
        public string until;

        internal bool isEmpty => pool == null && amount == null && until == null
                                 && index == null && key == null && version == null && limit == null && maxBytes == null && field == null && allowed == null
                                 && name == null && min == null && max == null && maxChange == null && parameter == null && mode == null
                                 && type == null && entity == null && item == null && maxStack == null && price == null
                                 && instance == null && per == null && side == null && state == null && season == null && stat == null
                                 && pass == null && tier == null && at == null && progress == null
                                 && provider == null && flow == null && product == null && functionError == null
                                 && legacyId == null && problems == null && used == null && resetsAt == null && scope == null;
    }

    /// <summary>A download that may not have needed to cross the network.</summary>
    public sealed class BytesDownload
    {
        /// <summary>The content is the one already held: <see cref="data"/> is null.</summary>
        public bool unchanged;
        public byte[] data;
        /// <summary>The ETag of the content, without quotes; null when the service sent none.</summary>
        public string etag;
    }

    public class ServiceHttp
    {
        // Game-wide JsonConvert settings must not change the wire protocol or
        // enable polymorphic type construction from a service response. JsonConvert.SerializeObject(x, settings)
        // starts from JsonConvert.DefaultSettings and only overrides what is set here, so a game's
        // DefaultValueHandling.Ignore would drop a stat's 0 and its MissingMemberHandling.Error would fail every
        // answer with a field this client does not know. JsonSerializer.Create never reads DefaultSettings, and every
        // setting the protocol depends on is spelled out.
        static readonly JsonSerializer Json = JsonSerializer.Create(new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver(),
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            NullValueHandling = NullValueHandling.Include,
            DefaultValueHandling = DefaultValueHandling.Include,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            // A saved string that looks like a date stays the string it was.
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Double,
            CheckAdditionalContent = true,
            Culture = CultureInfo.InvariantCulture,
        });

        internal static string Serialize(object value)
        {
            var writer = new System.IO.StringWriter(CultureInfo.InvariantCulture);
            Json.Serialize(writer, value);
            return writer.ToString();
        }

        internal static T Deserialize<T>(string json)
        {
            if (json == null) throw new ArgumentNullException(nameof(json));
            using var reader = new JsonTextReader(new System.IO.StringReader(json));
            return Json.Deserialize<T>(reader);
        }
        readonly Func<string> _getBaseUrl;
        readonly Func<string> _getApiKey;
        readonly Func<string> _getEnvironmentScope;
        readonly Func<string> _getLobbyCompatibility;
        readonly Func<string> _getSessionToken;
        readonly Func<string> _getPlayerToken;
        readonly IServiceTransport _transport;
        int _timeoutSeconds = 15;

        /// <summary>
        /// When set, a request is refused before anything is sent unless the base URL is HTTPS
        /// (plain HTTP is accepted for this machine only). Every request carries the player's
        /// session, so a client for a service that holds player data sets this.
        /// </summary>
        public bool requireSecureTransport { get; set; }

        int _busyRetries = 3;

        /// <summary>
        /// How many times a request is sent again when PurrNet Backend answers that it did nothing because it was busy
        /// (<see cref="PlayerDataErrors.TooManyConcurrentRequests"/>, <see cref="PlayerDataErrors.DatabaseBusy"/>), after
        /// the wait it asks for. Safe for every request, writes included: the service did nothing. 0 hands the first such
        /// answer to the caller. Defaults to 3. Only with a transport that can wait (<see cref="IServiceDelay"/>; both
        /// built-in ones can).
        /// </summary>
        public int busyRetries
        {
            get => _busyRetries;
            set
            {
                if (value < 0 || value > 10) throw new ArgumentOutOfRangeException(nameof(value), "Busy retries must be between 0 and 10");
                _busyRetries = value;
            }
        }

        /// <summary>The scope every request is sent with (X-Purr-Scope).</summary>
        internal string environmentScope => _getEnvironmentScope();

        /// <summary>Finite timeout for every request, including on disconnect. Defaults to 15 seconds.</summary>
        public int timeoutSeconds
        {
            get => _timeoutSeconds;
            set
            {
                if (value < 1 || value > 300) throw new ArgumentOutOfRangeException(nameof(value), "Timeout must be between 1 and 300 seconds");
                _timeoutSeconds = value;
            }
        }

        public ServiceHttp(
            Func<string> getBaseUrl,
            Func<string> getApiKey,
            Func<string> getEnvironmentScope,
            Func<string> getLobbyCompatibility,
            Func<string> getSessionToken,
            Func<string> getPlayerToken)
            : this(getBaseUrl, getApiKey, getEnvironmentScope, getLobbyCompatibility, getSessionToken, getPlayerToken, null)
        {
        }

        /// <param name="transport">
        /// How requests reach the network. Null: UnityWebRequest in Unity (start calls on the Unity thread that created
        /// this client), HttpClient in plain .NET (any thread).
        /// </param>
        public ServiceHttp(
            Func<string> getBaseUrl,
            Func<string> getApiKey,
            Func<string> getEnvironmentScope,
            Func<string> getLobbyCompatibility,
            Func<string> getSessionToken,
            Func<string> getPlayerToken,
            IServiceTransport transport)
        {
            _getBaseUrl = getBaseUrl;
            _getApiKey = getApiKey;
            _getEnvironmentScope = getEnvironmentScope;
            _getLobbyCompatibility = getLobbyCompatibility;
            _getSessionToken = getSessionToken;
            _getPlayerToken = getPlayerToken;
#if UNITY_5_3_OR_NEWER
            _transport = transport ?? new UnityWebRequestTransport();
#else
            _transport = transport ?? new HttpClientTransport();
#endif
        }

        internal string BuildUrl(string path)
        {
            var baseUrl = _getBaseUrl().TrimEnd('/');
            return $"{baseUrl}{path}";
        }

        /// <summary>
        /// Freeze the request identity and namespace for one operation's lifetime.
        /// A later login/settings change must not send its cleanup under another player.
        /// The captured credentials remain private to this client.
        /// </summary>
        public virtual ServiceHttp CaptureContext()
        {
            var baseUrl = _getBaseUrl();
            var apiKey = _getApiKey();
            var scope = _getEnvironmentScope();
            var compatibility = _getLobbyCompatibility();
            var session = _getSessionToken();
            var playerToken = _getPlayerToken();
            return new ServiceHttp(() => baseUrl, () => apiKey, () => scope, () => compatibility, () => session, () => playerToken, _transport)
            {
                timeoutSeconds = _timeoutSeconds,
                busyRetries = _busyRetries,
                requireSecureTransport = requireSecureTransport
            };
        }

        /// <summary>A socket's address on the same server, and the first message that signs this player in to it.</summary>
        internal Uri SocketUri(string path) => new Uri(BuildUrl(path).Replace("https://", "wss://").Replace("http://", "ws://"));

        internal WsAuthMessage SocketSignIn()
        {
            var apiKey = _getApiKey();
            return new WsAuthMessage
            {
                type = "auth",
                apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim(),
                scope = _getEnvironmentScope(),
                lobbyCompatibility = _getLobbyCompatibility(),
                sessionToken = _getSessionToken()
            };
        }

        /// <summary>The player session the next request is sent with.</summary>
        internal string sessionToken => _getSessionToken();

        /// <summary>
        /// This client with another player session, for checking a session before it is adopted: the unchecked
        /// token is never the one the game's other requests are sent with.
        /// </summary>
        internal virtual ServiceHttp WithSession(string sessionToken) =>
            new ServiceHttp(_getBaseUrl, _getApiKey, _getEnvironmentScope, _getLobbyCompatibility, () => sessionToken, _getPlayerToken, _transport)
            {
                timeoutSeconds = _timeoutSeconds,
                busyRetries = _busyRetries,
                requireSecureTransport = requireSecureTransport
            };

        void SetHeaders(ServiceRequest request)
        {
            var apiKey = _getApiKey()?.Trim();
            if (!string.IsNullOrEmpty(apiKey))
                request.SetHeader("Authorization", $"Bearer {apiKey}");

            request.SetHeader("X-Purr-Scope", _getEnvironmentScope());
            request.SetHeader("X-Purr-Lobby-Compatibility", _getLobbyCompatibility());

            var session = _getSessionToken();
            if (!string.IsNullOrEmpty(session))
                request.SetHeader("X-Player-Session", session);

            var playerToken = _getPlayerToken();
            if (!string.IsNullOrEmpty(playerToken))
                request.SetHeader("X-Player-Token", playerToken);
        }

        static HttpResult<T> ParseResponse<T>(ServiceResponse response)
            => ParseResponseBody<T>(response.statusCode, response.succeeded, response.text, response.Header("Retry-After"));

        internal static HttpResult<T> ParseResponseBody<T>(int statusCode, bool succeeded, string body, string retryAfter)
        {
            var result = new HttpResult<T>
            {
                statusCode = statusCode,
                retryAfterSeconds = ParseRetryAfter(retryAfter)
            };

            if (succeeded)
            {
                try
                {
                    result.data = Deserialize<T>(body);
                    result.success = true;
                }
                catch (Exception)
                {
                    // JSON parser messages include the value that failed conversion.
                    // Match responses contain private admission and allocation tokens.
                    result.error = $"The service answered (HTTP {statusCode}) with something this client could not read. If it keeps " +
                                   "happening, update PurrServices: this version may be older than the service, or a proxy " +
                                   "(a captive portal, a firewall) answered instead of it.";
                    result.errorCode = ClientErrors.InvalidResponse;
                }
            }
            else
            {
                result.error = ParseErrorMessage(statusCode, body);
                result.errorCode = ParseErrorCode(body);
                result.errorDetail = ParseErrorDetail(body);
            }

            return result;
        }

        static ServiceErrorDetail ParseErrorDetail(string body)
        {
            if (string.IsNullOrEmpty(body))
                return null;
            try
            {
                var detail = Deserialize<ServiceErrorDetail>(body);
                if (detail == null)
                    return null;
                // Numbers pass as numbers. A name passes only if it has the shape of a key or field name, so
                // nothing else from an answer (markup, a token a proxy echoed) reaches the game this way.
                if (!IsName(detail.key)) detail.key = null;
                if (!IsName(detail.field)) detail.field = null;
                if (!IsName(detail.name)) detail.name = null;
                if (!IsName(detail.parameter)) detail.parameter = null;
                if (detail.allowed != null && (detail.allowed.Length > 16 || !Array.TrueForAll(detail.allowed, IsName)))
                    detail.allowed = null;
                if (detail.mode != FriendsMode.Mutual && detail.mode != FriendsMode.Follow && detail.mode != FriendsMode.Both)
                    detail.mode = null;
                if (detail.type != null && !PlayerEntityTypes.IsValidType(detail.type)) detail.type = null;
                if (detail.entity != null && !PlayerEntityTypes.IsValidType(detail.entity)) detail.entity = null;
                if (!IsName(detail.item)) detail.item = null;
                if (detail.price != null && !IsPrice(detail.price)) detail.price = null;
                if (detail.instance != null && !InventoryInstance.IsWellFormedId(detail.instance)) detail.instance = null;
                if (detail.per != null && !PurchasePeriod.IsValid(detail.per)) detail.per = null;
                if (detail.side != "give" && detail.side != "want" && detail.side != "from" && detail.side != "to") detail.side = null;
                if (detail.state != TradeState.Open && detail.state != TradeState.PendingApproval && detail.state != TradeState.Done
                    && detail.state != TradeState.Cancelled && detail.state != TradeState.Declined && detail.state != TradeState.Expired
                    && !PurchaseOrderState.IsValid(detail.state))
                    detail.state = null;
                if (detail.provider != null && !PaymentProviderIds.IsWellFormed(detail.provider)) detail.provider = null;
                if (detail.flow != PaymentFlow.Receipt && detail.flow != PaymentFlow.Checkout) detail.flow = null;
                if (!IsName(detail.product)) detail.product = null;
                if (!IsName(detail.season)) detail.season = null;
                if (!IsName(detail.stat)) detail.stat = null;
                if (!IsName(detail.pass)) detail.pass = null;
                if (detail.functionError != null && !FunctionErrors.IsFunctionCode(detail.functionError)) detail.functionError = null;
                if (detail.scope != "project" && detail.scope != "account") detail.scope = null;
                if (detail.resetsAt != null && (detail.resetsAt.Length > 40
                        || !DateTimeOffset.TryParse(detail.resetsAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)))
                    detail.resetsAt = null;
                if (detail.until != null && (detail.until.Length > 40
                        || !DateTimeOffset.TryParse(detail.until, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)))
                    detail.until = null;
                if (detail.legacyId != null && !LegacyImportName.IsValidLegacyId(detail.legacyId)) detail.legacyId = null;
                if (detail.problems != null) detail.problems = SanitizeProblems(detail.problems);
                if (detail.pool != null && !IsNamePool(detail.pool)) detail.pool = null;
                return detail.isEmpty ? null : detail;
            }
            catch
            {
                // A field of an unexpected type: the code and message still say what happened.
                return null;
            }
        }

        static bool IsName(string name) => name == null || PlayerDataName.IsValid(name);

        /// <summary>A pool of unique names as the service names one: <c>type:</c> or <c>group:</c> and an entity type's shape.</summary>
        static bool IsNamePool(string pool) =>
            pool == "players"
            || (pool.StartsWith("type:", StringComparison.Ordinal) && PlayerEntityTypes.IsValidType(pool.Substring(5)))
            || (pool.StartsWith("group:", StringComparison.Ordinal) && PlayerEntityTypes.IsValidType(pool.Substring(6)));

        // At most 50 problems, each with a short path, a lower-case code and a bounded message; anything else is dropped.
        static List<LegacyImportProblem> SanitizeProblems(List<LegacyImportProblem> problems)
        {
            var kept = new List<LegacyImportProblem>();
            foreach (var problem in problems)
            {
                if (kept.Count == 50) break;
                if (problem == null || string.IsNullOrEmpty(problem.at) || problem.at.Length > 200) continue;
                if (string.IsNullOrEmpty(problem.code) || problem.code.Length > 40) continue;
                var codeOk = true;
                foreach (var c in problem.code)
                    if ((c < 'a' || c > 'z') && c != '_') { codeOk = false; break; }
                if (!codeOk) continue;
                if (problem.message != null && problem.message.Length > 300) problem.message = problem.message.Substring(0, 300);
                kept.Add(problem);
            }
            return kept.Count == 0 ? null : kept;
        }

        static bool IsPrice(Dictionary<string, long> price)
        {
            if (price.Count < 1 || price.Count > PlayerDataLimits.MaxPriceCurrencies) return false;
            foreach (var pair in price)
                if (!PlayerDataName.IsValid(pair.Key) || pair.Value < 1 || pair.Value > PlayerDataLimits.MaxItemCount) return false;
            return true;
        }

        static string ParseErrorCode(string body)
        {
            if (string.IsNullOrEmpty(body))
                return null;

            try
            {
                var code = Deserialize<ErrorResponse>(body).code;
                // A code is a short lower-case token; anything else is not passed on.
                if (string.IsNullOrEmpty(code) || code.Length > 40)
                    return null;
                foreach (var c in code)
                {
                    if ((c < 'a' || c > 'z') && c != '_')
                        return null;
                }
                return code;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>HTTPS anywhere, or plain HTTP to this machine (local development).</summary>
        public static bool IsSecureUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return false;
            if (uri.Scheme == Uri.UriSchemeHttps)
                return true;
            return uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback;
        }

        const string InsecureTransportError = "Nothing was sent: this service requires HTTPS, and its address is plain HTTP to another " +
                                              "machine (plain HTTP is accepted only for a server on this machine). Use the https:// address " +
                                              "in PurrServices' settings (Tools > PurrNet > PurrServices).";

        const string NotConfiguredError = "Nothing was sent: no address is set for this service. Set it in PurrServices' settings " +
                                          "(Tools > PurrNet > PurrServices), or with PurrServicesSettings.OverrideForThisRun.";

        // The host (and port) only: never the path, a query, or anything a request carries.
        static string HostOf(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Authority : "the service";

        static string UnreachableError(string url) =>
            $"Could not connect to {HostOf(url)}, so nothing was sent. Check the internet connection (in development: that the " +
            "server is running and the address in PurrServices' settings is right), then try again.";

        string TimeoutError(string url) =>
            $"{HostOf(url)} did not answer within {_timeoutSeconds} seconds. The request may still have been carried out: " +
            "before repeating a change, read whether it landed. Try again; if it keeps happening, the connection is slow " +
            "or the service is overloaded (timeoutSeconds sets how long to wait).";

        static string StatusFallback(int statusCode)
        {
            if (statusCode == 502 || statusCode == 503 || statusCode == 504)
                return $"The service is unavailable right now (HTTP {statusCode}, without a reason): it may be restarting or " +
                       "overloaded, or a proxy in front of it could not reach it. Try again in a moment.";
            if (statusCode >= 500)
                return $"The service failed (HTTP {statusCode}, without a reason). Try again in a moment; if it keeps happening, report it.";
            if (statusCode == 404 || statusCode == 405)
                return $"Nothing answers this request at this address (HTTP {statusCode}). Check the service address in " +
                       "PurrServices' settings, and update PurrServices if the service is newer.";
            if (statusCode == 429)
                return "Too many requests (HTTP 429). Wait a moment and try again.";
            if (statusCode == 401 || statusCode == 403)
                return $"The service refused the request (HTTP {statusCode}) without a reason. Check the project key in " +
                       "PurrServices' settings and that the player is signed in.";
            if (statusCode >= 300 && statusCode < 400)
                return $"The service answered with a redirect (HTTP {statusCode}), which is never followed. Use the service's " +
                       "own address (https://) in PurrServices' settings.";
            return $"The service refused the request (HTTP {statusCode}) without a reason.";
        }

        static string ParseErrorMessage(int statusCode, string body)
        {
            var fallback = statusCode > 0 ? StatusFallback(statusCode) : "Could not connect to the service, so nothing was sent.";
            if (string.IsNullOrEmpty(body))
                return fallback;

            try
            {
                var obj = Deserialize<ErrorResponse>(body);
                if (!string.IsNullOrEmpty(obj.error))
                    return obj.error;
            }
            catch
            {
                // not JSON or wrong shape — fall through
            }

            // Never expose an unexpected JSON/HTML body or a transport error that
            // may contain the response, URL, request headers, or private tokens.
            return fallback;
        }

        [Serializable]
        struct ErrorResponse
        {
            [JsonProperty("error")]
            public string error;

            [JsonProperty("code")]
            public string code;
        }

        public Task<HttpResult<T>> GetAsync<T>(string path, CancellationToken cancellationToken = default) =>
            SendAsync<T>("GET", path, null, cancellationToken);

        public Task<HttpResult<T>> PostAsync<T>(string path, object body = null, CancellationToken cancellationToken = default) =>
            SendAsync<T>("POST", path, body, cancellationToken);

        public Task<HttpResult<T>> PutAsync<T>(string path, object body, CancellationToken cancellationToken = default) =>
            SendAsync<T>("PUT", path, body, cancellationToken);

        public Task<HttpResult<T>> PatchAsync<T>(string path, object body, CancellationToken cancellationToken = default) =>
            SendAsync<T>("PATCH", path, body, cancellationToken);

        public Task<HttpResult<T>> DeleteAsync<T>(string path, object body = null, CancellationToken cancellationToken = default) =>
            SendAsync<T>("DELETE", path, body, cancellationToken);

        /// <summary>
        /// In Unity, start on Unity's main thread. Cancellation is observed by that same thread:
        /// a CancellationToken callback may run on a worker and must not call Unity APIs.
        /// In plain .NET, any thread. Virtual to let game integrations test request contracts without real credentials.
        /// </summary>
        public virtual async Task<HttpResult<T>> SendAsync<T>(string method, string path, object body, CancellationToken cancellationToken = default)
        {
            byte[] payload = body == null ? null : Encoding.UTF8.GetBytes(Serialize(body));
            return await ExecuteAsync(method, path, payload, "application/json", ParseResponse<T>,
                (error, code) => new HttpResult<T> { error = error, errorCode = code }, cancellationToken);
        }

        /// <summary>
        /// Send raw bytes (a file) and read a JSON answer. Same threading rules as <see cref="SendAsync{T}"/>.
        /// </summary>
        public virtual Task<HttpResult<T>> SendBytesAsync<T>(string method, string path, byte[] body, string contentType, CancellationToken cancellationToken = default)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            return ExecuteAsync(method, path, body, string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType,
                ParseResponse<T>, (error, code) => new HttpResult<T> { error = error, errorCode = code }, cancellationToken);
        }

        /// <summary>
        /// Download raw bytes (a file). Same threading rules as <see cref="SendAsync{T}"/>.
        /// </summary>
        public virtual Task<HttpResult<byte[]>> GetBytesAsync(string path, CancellationToken cancellationToken = default) =>
            ExecuteAsync("GET", path, null, "application/json", response =>
            {
                if (response.succeeded)
                    return new HttpResult<byte[]> { success = true, statusCode = response.statusCode, data = response.body ?? Array.Empty<byte>() };
                return BytesFailure<byte[]>(response);
            }, (error, code) => new HttpResult<byte[]> { error = error, errorCode = code }, cancellationToken);

        /// <summary>
        /// Download raw bytes unless they are the ones named by <paramref name="etag"/> (If-None-Match): then the
        /// service answers 304 with no body and <see cref="BytesDownload.unchanged"/> is set. Same threading rules
        /// as <see cref="SendAsync{T}"/>; virtual for the same reason.
        /// </summary>
        public virtual Task<HttpResult<BytesDownload>> GetBytesIfChangedAsync(string path, string etag, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(etag)) throw new ArgumentException("An etag is required", nameof(etag));
            return ExecuteAsync("GET", path, null, "application/json", response =>
            {
                var statusCode = response.statusCode;
                var answered = Unquote(response.Header("ETag"));
                if (statusCode == 304)
                    return new HttpResult<BytesDownload> { success = true, statusCode = statusCode, data = new BytesDownload { unchanged = true, etag = answered ?? etag } };
                if (response.succeeded)
                    return new HttpResult<BytesDownload>
                    {
                        success = true, statusCode = statusCode,
                        data = new BytesDownload { data = response.body ?? Array.Empty<byte>(), etag = answered }
                    };
                return BytesFailure<BytesDownload>(response);
            }, (error, code) => new HttpResult<BytesDownload> { error = error, errorCode = code }, cancellationToken,
                request => request.SetHeader("If-None-Match", "\"" + etag + "\""));
        }

        static string Unquote(string etag)
        {
            if (string.IsNullOrEmpty(etag)) return null;
            if (etag.StartsWith("W/", StringComparison.Ordinal)) etag = etag.Substring(2);
            return etag.Length >= 2 && etag[0] == '"' && etag[etag.Length - 1] == '"' ? etag.Substring(1, etag.Length - 2) : etag;
        }

        // A failure is JSON like every other answer; parse it the same way.
        static HttpResult<T> BytesFailure<T>(ServiceResponse response)
        {
            var failure = ParseResponseBody<object>(response.statusCode, false, response.text, response.Header("Retry-After"));
            return new HttpResult<T>
            {
                statusCode = response.statusCode, error = failure.error, errorCode = failure.errorCode,
                retryAfterSeconds = failure.retryAfterSeconds, errorDetail = failure.errorDetail
            };
        }

        /// <summary>
        /// Answers this client already has, by path, for <see cref="GetConditionalAsync{T}"/>: the ETag the service
        /// gave and the body it came with. In memory only, and bounded.
        /// </summary>
        public sealed class ConditionalCache
        {
            internal const int MaxEntries = 256;
            internal readonly Dictionary<string, (string etag, string body)> entries = new Dictionary<string, (string, string)>();

            /// <summary>How many answers are remembered.</summary>
            public int count => entries.Count;
        }

        /// <summary>
        /// A GET that sends the ETag of the answer this client already has (If-None-Match): when the service says
        /// nothing changed (304), the remembered answer is returned without a body crossing the network. For data
        /// every client reads often and that rarely changes, such as publisher data. Same threading rules as
        /// <see cref="SendAsync{T}"/>; virtual for the same reason.
        /// </summary>
        public virtual Task<HttpResult<T>> GetConditionalAsync<T>(string path, ConditionalCache cache, CancellationToken cancellationToken = default)
        {
            if (cache == null) throw new ArgumentNullException(nameof(cache));
            cache.entries.TryGetValue(path, out var known);
            return ExecuteAsync("GET", path, null, "application/json", response =>
            {
                var status = response.statusCode;
                if (status == 304 && known.body != null)
                    return ParseResponseBody<T>(200, true, known.body, null);
                var result = ParseResponse<T>(response);
                var etag = response.Header("ETag");
                if (result.success && !string.IsNullOrEmpty(etag))
                {
                    if (cache.entries.Count >= ConditionalCache.MaxEntries && !cache.entries.ContainsKey(path))
                        cache.entries.Clear();
                    cache.entries[path] = (etag, response.text);
                }
                else if (!result.success)
                {
                    cache.entries.Remove(path);
                }
                return result;
            }, (error, code) => new HttpResult<T> { error = error, errorCode = code }, cancellationToken, request =>
            {
                if (known.etag != null)
                    request.SetHeader("If-None-Match", known.etag);
            });
        }

        async Task<TResult> ExecuteAsync<TResult>(string method, string path, byte[] payload, string contentType,
            Func<ServiceResponse, TResult> read, Func<string, string, TResult> refuse, CancellationToken cancellationToken,
            Action<ServiceRequest> configure = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(_getBaseUrl()))
                return refuse(NotConfiguredError, ClientErrors.NotConfigured);
            var url = BuildUrl(path);
            // Before anything else: nothing, not even a header, leaves over an unsafe connection.
            if (requireSecureTransport && !IsSecureUrl(url))
                return refuse(InsecureTransportError, ClientErrors.InsecureTransport);
            var delay = _transport as IServiceDelay;
            for (var attempt = 0; ; attempt++)
            {
                var request = new ServiceRequest
                {
                    method = method,
                    url = url,
                    body = payload,
                    contentType = contentType,
                    timeoutSeconds = _timeoutSeconds,
                };
                SetHeaders(request);
                configure?.Invoke(request);
                // The transport returns an answer that arrived even if a cancel came meanwhile: a write the service applied
                // is never reported as cancelled (and retried: a stat sum counted twice).
                var response = await _transport.SendAsync(request, cancellationToken);
                // No answer at all: say which kind, apart from anything the service could have said.
                if (response.statusCode == 0 && !response.succeeded)
                    return response.timedOut
                        ? refuse(TimeoutError(url), ClientErrors.Timeout)
                        : refuse(UnreachableError(url), ClientErrors.Unreachable);
                if (delay == null || attempt >= _busyRetries || !DidNothingBusy(response, out var waitSeconds))
                    return read(response);
                await delay.DelayAsync(waitSeconds, cancellationToken);
            }
        }

        /// <summary>
        /// Whether the answer is one PurrNet Backend gives only when it did nothing because it was busy, so sending the
        /// request again is safe whatever it was (a grant, a sum): too many requests for this player or project at once,
        /// no database connection free, or file transfers and large answers in flight at their limit. Never another code:
        /// a 500 or a rate limit may not be safe, or not worth it now.
        /// </summary>
        static bool DidNothingBusy(ServiceResponse response, out double waitSeconds)
        {
            waitSeconds = 0;
            if (response.succeeded || (response.statusCode != 429 && response.statusCode != 503)) return false;
            var failure = ParseResponseBody<object>(response.statusCode, false, response.text, response.Header("Retry-After"));
            if (!BusyCodes.Contains(failure.errorCode ?? ""))
                return false;
            // What the service asked for (1 s), at most MaxBusyWaitSeconds, and spread a little so the requests of one
            // burst do not all come back in the same instant.
            var asked = Math.Clamp(failure.retryAfterSeconds, 1, MaxBusyWaitSeconds);
            lock (Jitter) waitSeconds = asked * (1 + Jitter.NextDouble() * 0.5);
            return true;
        }

        /// <summary>The codes PurrNet Backend answers only when it did nothing because it was busy (README, "Error codes").</summary>
        static readonly HashSet<string> BusyCodes = new HashSet<string>
        {
            PlayerDataErrors.TooManyConcurrentRequests,
            PlayerDataErrors.DatabaseBusy,
            PlayerDataErrors.ProjectRequestsBusy,
            PlayerDataErrors.TooManyFileTransfers,
            PlayerDataErrors.ProjectFileTransfersBusy,
            PlayerDataErrors.FileTransfersBusy,
            PlayerDataErrors.TooManyLargeAnswers,
            PlayerDataErrors.ProjectLargeAnswersBusy,
            PlayerDataErrors.LargeAnswersBusy,
        };

        const int MaxBusyWaitSeconds = 5;
        static readonly Random Jitter = new Random();

        internal static int ParseRetryAfter(string value)
        {
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
                return Math.Clamp(seconds, 0, 86400);
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until))
                return (int)Math.Clamp(Math.Ceiling((until - DateTimeOffset.UtcNow).TotalSeconds), 0, 86400);
            return 0;
        }
    }
}
