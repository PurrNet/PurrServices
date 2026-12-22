using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.Networking;

namespace PurrNet.Services.Editor
{
    /// <summary>
    /// The editor's side of PurrNet-hosted functions: the website's editor routes (PurrNet Backend docs/CLOUD_CODE_DESIGN.md,
    /// "(b) The website"). The editor signs in with a code typed on the website, never a pasted key, and holds an editor
    /// session (<c>pes_...</c>); each hosting request goes to the website, which checks the member and forwards it to the
    /// backend with a grant for that one request. The editor never talks to the backend for this.
    /// </summary>
    public sealed class EditorHostingClient
    {
        public sealed class Request
        {
            public string method;
            public string url;
            public Dictionary<string, string> headers;
            /// <summary>JSON, or null for none.</summary>
            public string body;
        }

        public sealed class Response
        {
            /// <summary>The HTTP status; 0 when nothing came back.</summary>
            public int status;
            public string text;
            /// <summary>The answer's Retry-After, in seconds; 0 when it had none.</summary>
            public int retryAfterSeconds;
            /// <summary>When nothing came back: why, as the network layer said it (no URL, no header, no token).</summary>
            public string networkError;
        }

        /// <summary>An answer: <see cref="data"/> when <see cref="ok"/>, else what refused it.</summary>
        public sealed class Result<T>
        {
            public bool ok;
            public T data;
            public int status;
            public string code;
            public string error;
            /// <summary>Seconds the answer asked to wait before trying again; 0 when it did not say.</summary>
            public int retryAfterSeconds;
            public List<BuildProblem> problems = new List<BuildProblem>();
            /// <summary>A rollback refused with <c>below_rollback_floor</c>: the floor it is below. Null otherwise.</summary>
            public string rollbackFloor;
        }

        public sealed class BuildProblem
        {
            [JsonProperty("file")] public string file;
            [JsonProperty("line")] public int? line;
            [JsonProperty("code")] public string code;
            [JsonProperty("message")] public string message;
        }

        public sealed class SignInStart
        {
            [JsonProperty("url")] public string url;
            [JsonProperty("userCode")] public string userCode;
            [JsonProperty("pollToken")] public string pollToken;
            [JsonProperty("interval")] public int interval;
            [JsonProperty("expiresIn")] public int expiresIn;
        }

        public sealed class SignInPoll
        {
            /// <summary><c>pending</c>, <c>signed_in</c> (with the session, given once) or <c>expired</c>.</summary>
            [JsonProperty("status")] public string status;
            [JsonProperty("sessionToken")] public string sessionToken;
            [JsonProperty("userName")] public string userName;
        }

        public sealed class Session
        {
            [JsonProperty("userName")] public string userName;
            [JsonProperty("deviceName")] public string deviceName;
            [JsonProperty("projects")] public SessionProject[] projects;
        }

        public sealed class SessionProject
        {
            [JsonProperty("id")] public string id;
            [JsonProperty("name")] public string name;
            /// <summary>Whether the project is on PurrNet Backend: hosting needs it.</summary>
            [JsonProperty("backend")] public bool backend;
            /// <summary><c>owner</c> or <c>member</c>: only its owner publishes a project's web games.</summary>
            [JsonProperty("role")] public string role;
        }

        public sealed class Versions
        {
            /// <summary>Null while hosting is off for the scope (the admin key turns it on, from the dashboard).</summary>
            [JsonProperty("hosting")] public HostingSetting hosting;
            [JsonProperty("live")] public string live;
            /// <summary>
            /// The studio's rollback floor ("never roll back past this"): no rollback, a member's or PurrNet's own after a
            /// broken deploy, makes a version older than it live. Null for none, and on a backend without it. Set only by the
            /// project's owner on the dashboard (or the admin key): read-only here, the editor's grant never changes it.
            /// It may name a version no longer kept; it still bounds rollbacks by its number.
            /// </summary>
            [JsonIgnore] public string rollbackFloor;
            [JsonProperty("versions")] public HostedVersion[] versions = Array.Empty<HostedVersion>();
            /// <summary>Set by a deploy: the version it made.</summary>
            [JsonProperty("version")] public string version;
            /// <summary>Set by a deploy of the source already live: nothing changed.</summary>
            [JsonProperty("unchanged")] public bool unchanged;

            // Read by hand, like a version's mark: a floor of an unexpected shape must not make the versions unreadable.
            [JsonProperty("rollbackFloor")] JToken _rollbackFloor;

            [OnDeserialized]
            void ReadRollbackFloor(StreamingContext context)
            {
                rollbackFloor = VersionNumber(_rollbackFloor);
                _rollbackFloor = null;
            }
        }

        /// <summary>A version number from its JSON (a string, or a whole number); null for anything else.</summary>
        static string VersionNumber(JToken token)
        {
            switch (token?.Type)
            {
                case JTokenType.String: return string.IsNullOrEmpty((string)token) ? null : (string)token;
                case JTokenType.Integer: return ((long)token).ToString(System.Globalization.CultureInfo.InvariantCulture);
                default: return null;
            }
        }

        public sealed class HostingSetting
        {
            /// <summary>Who may deploy: <c>editor</c>, <c>github</c> or <c>both</c>.</summary>
            [JsonProperty("deployFrom")] public string deployFrom;
        }

        public sealed class HostedVersion
        {
            [JsonProperty("version")] public string version;
            [JsonProperty("sourceSha256")] public string sourceSha256;
            [JsonProperty("baseline")] public int baseline;
            [JsonProperty("deployedAt")] public string deployedAt;
            [JsonProperty("functions")] public HostedFunction[] functions = Array.Empty<HostedFunction>();
            /// <summary>
            /// Set when the backend's check after this version's deploy found it broken; null otherwise, and on a backend
            /// that has no such check (the field is absent there). Read by hand: a mark of an unexpected shape must not
            /// make the whole versions answer unreadable.
            /// </summary>
            [JsonIgnore] public BrokenAfterDeploy brokenAfterDeploy;

            [JsonProperty("brokenAfterDeploy")] JToken _brokenAfterDeploy;

            [OnDeserialized]
            void ReadBrokenAfterDeploy(StreamingContext context)
            {
                brokenAfterDeploy = BrokenAfterDeploy.From(_brokenAfterDeploy);
                _brokenAfterDeploy = null;
            }
        }

        /// <summary>
        /// What the backend did when its own check, in the minutes after a deploy, found the version broken (PurrNet
        /// Backend README, "The check after a deploy").
        /// </summary>
        public sealed class BrokenAfterDeploy
        {
            /// <summary>When it was found broken (ISO 8601), or null.</summary>
            public string at;
            /// <summary><c>rolled_back</c>, <c>no_previous_version</c>, <c>previous_below_baseline</c>,
            /// <c>previous_check_failed</c> or <c>hosting_off</c>; null when the answer had none this editor can read.</summary>
            public string reason;
            /// <summary>The version PurrNet made live instead; null when nothing was rolled back.</summary>
            public string rolledBackTo;
            /// <summary>The backend's own words: what happened and what to do. Null when it sent none.</summary>
            public string message;

            public bool rolledBack => reason == "rolled_back" && !string.IsNullOrEmpty(rolledBackTo);

            /// <summary>A mark from its JSON: anything but an object is no mark; a field of the wrong type is null.</summary>
            public static BrokenAfterDeploy From(JToken token)
            {
                if (!(token is JObject mark)) return null;
                return new BrokenAfterDeploy
                {
                    at = Text(mark["at"]),
                    reason = mark["reason"]?.Type == JTokenType.String ? (string)mark["reason"] : null,
                    rolledBackTo = Text(mark["rolledBackTo"]),
                    message = mark["message"]?.Type == JTokenType.String ? (string)mark["message"] : null,
                };
            }

            static string Text(JToken token)
            {
                switch (token?.Type)
                {
                    case JTokenType.String: return (string)token;
                    case JTokenType.Integer: return ((long)token).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    // Json.NET reads an ISO time as a date unless told not to.
                    case JTokenType.Date: return ((DateTime)token).ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);
                    default: return null;
                }
            }
        }

        public sealed class HostedFunction
        {
            [JsonProperty("name")] public string name;
            [JsonProperty("callers")] public string callers;
        }

        public sealed class Logs
        {
            [JsonProperty("logs")] public LogEntry[] logs = Array.Empty<LogEntry>();
        }

        public sealed class LogEntry
        {
            [JsonProperty("playerId")] public string playerId;
            [JsonProperty("callId")] public string callId;
            [JsonProperty("function")] public string function;
            [JsonProperty("at")] public string at;
            /// <summary><c>ok</c>, <c>error</c>, <c>failed</c> or <c>timeout</c>.</summary>
            [JsonProperty("outcome")] public string outcome;
            /// <summary>What the call logged: text, never rendered as anything else.</summary>
            [JsonProperty("lines")] public string[] lines = Array.Empty<string>();
        }

        readonly string _website;
        readonly Func<string> _session;
        readonly Func<Request, Task<Response>> _send;

        /// <param name="websiteUrl">The PurrNet website (PurrServicesSettings.serverUrl).</param>
        /// <param name="session">The editor session, or null when signed out.</param>
        /// <param name="send">How a request goes out; UnityWebRequest when left out.</param>
        public EditorHostingClient(string websiteUrl, Func<string> session, Func<Request, Task<Response>> send = null)
        {
            _website = (websiteUrl ?? "").TrimEnd('/');
            _session = session;
            _send = send ?? SendWithUnity;
        }

        /// <summary>
        /// For a PurrNet Backend that runs without the website (local identity): the operator's standalone hosting key
        /// (<c>akh_...</c>) sent straight to the backend's <c>/api/hosting/...</c>. The key names the project.
        /// </summary>
        public static EditorHostingClient Standalone(string backendUrl, Func<string> hostingKey, Func<Request, Task<Response>> send = null) =>
            new EditorHostingClient(backendUrl, hostingKey, send) { _standalone = true };

        /// <summary>Talks to the backend with a standalone hosting key instead of the website with an editor session.</summary>
        public bool standalone => _standalone;

        bool _standalone;

        public Task<Result<SignInStart>> StartSignInAsync(string deviceName) =>
            SendAsync<SignInStart>("POST", "/api/editor/sign-in", null, new JObject { ["deviceName"] = deviceName }, false);

        public Task<Result<SignInPoll>> PollSignInAsync(string pollToken) =>
            SendAsync<SignInPoll>("POST", "/api/editor/sign-in/poll", null, new JObject { ["pollToken"] = pollToken }, false);

        public Task<Result<Session>> SessionAsync() => SendAsync<Session>("GET", "/api/editor/session", null, null, true);

        public Task<Result<JObject>> SignOutAsync() => SendAsync<JObject>("DELETE", "/api/editor/session", null, null, true);

        public Task<Result<Versions>> VersionsAsync(string projectId, string scope) =>
            SendAsync<Versions>("GET", HostingPath(projectId, "versions"), scope, null, true);

        public Task<Result<Logs>> LogsAsync(string projectId, string scope, int limit) =>
            SendAsync<Logs>("GET", HostingPath(projectId, "logs") + "?limit=" + Math.Max(1, Math.Min(200, limit)), scope, null, true);

        /// <param name="replaces">The live version this deploy replaces, or null when none is: a deploy made against a
        /// version that is no longer live is refused (someone else deployed meanwhile).</param>
        public Task<Result<Versions>> DeployAsync(string projectId, string scope, List<FunctionsFolders.SourceFile> files, string replaces) =>
            SendAsync<Versions>("POST", HostingPath(projectId, "deploy"), scope,
                new JObject { ["files"] = JArray.FromObject(files), ["replaces"] = replaces == null ? JValue.CreateNull() : (JToken)replaces }, true);

        /// <summary>
        /// How many times a deploy is sent again while the backend prepares the scope's hosting (<c>hosting_preparing</c>):
        /// six minutes, a little past what a new network takes, and within the backend's 10 deploys an hour.
        /// </summary>
        public const int PreparingRetries = 6;

        /// <summary>The wait before each new try when the answer does not say (its <c>retry-after</c> does, from 5 to 120 s).</summary>
        public const int PreparingWaitSeconds = 60;

        /// <summary>
        /// <see cref="DeployAsync"/>, sent again after <paramref name="wait"/> while the backend answers
        /// <c>hosting_preparing</c>: a scope's first deploy makes its hosted function, which takes a few minutes, and
        /// nothing is changed until it is ready.
        /// </summary>
        /// <param name="wait">Waits the seconds it is given (and may show them).</param>
        public async Task<Result<Versions>> DeployWhenReadyAsync(string projectId, string scope, List<FunctionsFolders.SourceFile> files, string replaces,
            Func<int, Task> wait)
        {
            for (var attempt = 0; ; attempt++)
            {
                var result = await DeployAsync(projectId, scope, files, replaces);
                if (Unanswered(result)) return await WentLive(projectId, scope, files, result);
                if (result.code != "hosting_preparing" || attempt >= PreparingRetries) return result;
                await wait(result.retryAfterSeconds > 0 ? Math.Max(5, Math.Min(120, result.retryAfterSeconds)) : PreparingWaitSeconds);
            }
        }

        // No answer about the deploy itself: the connection failed or timed out, the website gave up waiting for the backend,
        // or something in between answered a 5xx without a reason. The backend may have finished it anyway.
        static bool Unanswered<T>(Result<T> result) =>
            !result.ok && (result.code == "unreachable" || result.code == "backend_unavailable" ||
                           (result.code != null && result.code.StartsWith("http_5", StringComparison.Ordinal)));

        /// <summary>
        /// After a deploy with no answer: whether the version live now was built from <paramref name="files"/>. If it was,
        /// the deploy went through and that version is the answer; if not, <c>deploy_not_live</c> names the live one.
        /// When the versions cannot be read either, the first failure stands (its text says to refresh first).
        /// </summary>
        async Task<Result<Versions>> WentLive(string projectId, string scope, List<FunctionsFolders.SourceFile> files, Result<Versions> failure)
        {
            var versions = await VersionsAsync(projectId, scope);
            if (!versions.ok || versions.data == null) return failure;
            var hash = FunctionsFolders.SourceSha256(files);
            var live = Array.Find(versions.data.versions ?? Array.Empty<HostedVersion>(), v => v.version == versions.data.live);
            if (live != null && live.sourceSha256 == hash)
            {
                versions.data.version = live.version;
                return versions;
            }
            return new Result<Versions>
            {
                status = failure.status, code = "deploy_not_live",
                error = (versions.data.live == null ? "Nothing is live in this scope" : $"Version {versions.data.live} is live") +
                        $": the deploy got no answer ({(failure.error ?? "no reason").TrimEnd('.')}) and did not go live. Deploy again.",
            };
        }

        public Task<Result<Versions>> RollbackAsync(string projectId, string scope, string version, string replaces) =>
            SendAsync<Versions>("POST", HostingPath(projectId, "rollback"), scope,
                new JObject { ["version"] = version, ["replaces"] = replaces == null ? JValue.CreateNull() : (JToken)replaces }, true);

        // With a standalone key the backend's own route, where the key names the project; else the website's, per project.
        string HostingPath(string projectId, string operation) =>
            _standalone ? "/api/hosting/" + operation : "/api/editor/projects/" + Uri.EscapeDataString(projectId ?? "") + "/hosting/" + operation;

        async Task<Result<T>> SendAsync<T>(string method, string path, string scope, JObject body, bool signedIn)
        {
            var headers = new Dictionary<string, string>();
            if (signedIn)
            {
                var session = _session?.Invoke();
                if (string.IsNullOrEmpty(session))
                    return _standalone
                        ? new Result<T> { code = "hosting_key_required", error = "No hosting key is entered: paste the backend's standalone hosting key (akh_...) in Tools > PurrNet > PurrBackend first." }
                        : new Result<T> { code = "editor_session_required", error = "The editor is not signed in to PurrNet: sign in from Tools > PurrNet > PurrBackend first." };
                headers["Authorization"] = "Bearer " + session;
            }
            if (scope != null) headers["X-Purr-Scope"] = scope;
            if (!Uri.TryCreate(_website, UriKind.Absolute, out _))
                return new Result<T> { code = "not_configured", error = $"No {Target} address is set: set it in Tools > PurrNet > PurrServices." };
            var request = new Request { method = method, url = _website + path, headers = headers, body = body?.ToString(Formatting.None) };
            Response response;
            try
            {
                response = await _send(request);
            }
            catch (Exception e)
            {
                return new Result<T> { code = "unreachable", error = Unreachable(e.Message) };
            }
            return Read<T>(response);
        }

        // Who answers: the website (with an editor session) or the backend itself (with a standalone key).
        string Target => _standalone ? "PurrNet Backend" : "PurrNet website";

        // The host only: never the path or a header.
        string Host => Uri.TryCreate(_website, UriKind.Absolute, out var uri) ? uri.Authority : _website;

        string Unreachable(string why) =>
            $"Could not reach the {Target} at {Host}" + (string.IsNullOrEmpty(why) ? "" : $" ({why})") +
            ". Check the internet connection and the address in Tools > PurrNet > PurrServices, then try again. A deploy that " +
            "timed out may still have gone through: refresh the versions before deploying again.";

        Result<T> Read<T>(Response response)
        {
            JToken parsed = null;
            try
            {
                if (!string.IsNullOrEmpty(response.text)) parsed = JToken.Parse(response.text);
            }
            catch (JsonException)
            {
            }
            var retryAfter = Math.Max(0, response.retryAfterSeconds);
            if (response.status >= 200 && response.status < 300 && parsed is JObject)
                return new Result<T> { ok = true, status = response.status, data = parsed.ToObject<T>() };
            if (response.status >= 200 && response.status < 300)
                return new Result<T>
                {
                    status = response.status, code = "invalid_response",
                    error = $"The {Target} answered (HTTP {response.status}) with something this editor could not read: update PurrServices " +
                            "(if it is up to date, a proxy may have answered instead).",
                };
            if (response.status == 0)
                return new Result<T> { status = 0, code = "unreachable", error = Unreachable(response.networkError) };
            var answer = parsed as JObject;
            var result = new Result<T>
            {
                status = response.status,
                retryAfterSeconds = retryAfter,
                code = answer?["code"]?.Type == JTokenType.String ? (string)answer["code"] : "http_" + response.status,
                error = answer?["error"]?.Type == JTokenType.String ? (string)answer["error"] : StatusFallback(response.status),
                rollbackFloor = VersionNumber(answer?["rollbackFloor"]),
            };
            if ((parsed as JObject)?["problems"] is JArray problems)
                foreach (var problem in problems)
                    if (problem is JObject) result.problems.Add(problem.ToObject<BuildProblem>());
            return result;
        }

        string StatusFallback(int status)
        {
            if (status == 502 || status == 503 || status == 504)
                return $"The {Target} is unavailable right now (HTTP {status}, without a reason): it may be restarting. Try again in a moment.";
            if (status >= 500)
                return $"The {Target} failed (HTTP {status}, without a reason). Try again in a moment; if it keeps happening, report it.";
            if (status == 404 || status == 405)
                return $"Nothing answers this at {Host} (HTTP {status}). Check the address in Tools > PurrNet > PurrServices, and update PurrServices.";
            return $"The {Target} refused this (HTTP {status}) without a reason.";
        }

        static async Task<Response> SendWithUnity(Request request)
        {
            using var web = new UnityWebRequest(request.url, request.method) { downloadHandler = new DownloadHandlerBuffer() };
            // A deploy waits for a build, its publish and a check: longer than the backend may take (about 5.5 minutes)
            // and the website's 6, so a slow deploy is answered. One that is not anyway is checked against the versions.
            web.timeout = 380;
            if (request.body != null)
            {
                web.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(request.body));
                web.SetRequestHeader("Content-Type", "application/json");
            }
            foreach (var header in request.headers) web.SetRequestHeader(header.Key, header.Value);
            var operation = web.SendWebRequest();
            while (!operation.isDone) await Task.Yield();
            var retryAfter = web.GetResponseHeader("Retry-After");
            return new Response
            {
                status = (int)web.responseCode,
                text = web.downloadHandler?.text,
                retryAfterSeconds = int.TryParse(retryAfter, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                    ? Math.Min(seconds, 3600) : 0,
                // Unity's own words ("Cannot resolve destination host", "Request timeout"): never the URL or a header.
                networkError = web.responseCode == 0 ? web.error : null,
            };
        }
    }
}
