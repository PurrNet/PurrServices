using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PurrNet.Services;

namespace PurrNet.Functions
{
    /// <summary>Why a call was not run: each host answers it its own way (a status code, or <c>{"refused": ...}</c>).</summary>
    internal enum CallRefusal
    {
        None,
        /// <summary>No valid signature of the backend's over the exact body, in the time window.</summary>
        Signature,
        /// <summary>Signed, but not a call's shape (not JSON, no function or call id, an unknown caller, a bad event).</summary>
        Call,
        /// <summary>A call id already taken: the backend sends each call once.</summary>
        Replay,
        /// <summary>The function is not for this kind of caller.</summary>
        Caller,
    }

    /// <summary>What one call came to.</summary>
    internal sealed class CallOutcome
    {
        public CallRefusal refused;
        /// <summary><c>{"result"}</c>, <c>{"error"}</c> or <c>{"pong"}</c>; null when refused or failed.</summary>
        public JObject answer;
        /// <summary>What the function threw, other than a <see cref="FunctionError"/>: the call failed.</summary>
        public Exception failure;
        public string functionName;
        public string callId;
        /// <summary>The call's context, ended; null when the function never ran.</summary>
        public FunctionContext context;
    }

    /// <summary>What a host gives each call: how its backend client reaches the backend, and where its log lines go.</summary>
    internal sealed class CallHost
    {
        /// <summary>The transport for a call's backend client, from its <c>egress</c> token; null: the default transport.</summary>
        public Func<string, IServiceTransport> transport { get; set; }
        /// <summary>The client for <see cref="FunctionContext.http"/>, from the call's <c>egress</c> token; null: a plain one.</summary>
        public Func<string, HttpClient> http { get; set; }
        /// <summary>Each line a function logs, as it logs it (the ASP.NET host's own logger).</summary>
        public Action<FunctionContext, string> onLog { get; set; }
    }

    /// <summary>
    /// The one implementation of a call, for both hosts (the studio's ASP.NET endpoint and PurrNet's hosting): the
    /// signature over the exact bytes before anything is read, the call id once, the caller, then the method.
    /// </summary>
    internal sealed class FunctionCalls
    {
        const string Ping = "_ping";
        /// <summary>The longest a call's <c>timeoutMs</c> may be: the registry's bound (15 s).</summary>
        const long MaxTimeoutMs = 15_000;

        readonly Dictionary<string, FunctionDescriptor> _functions;
        readonly Dictionary<string, string> _keys;
        readonly Func<DateTimeOffset> _now;
        readonly CallIds _seen = new CallIds();
        readonly CallHost _host;

        public FunctionCalls(IEnumerable<FunctionDescriptor> functions, Dictionary<string, string> keys, Func<DateTimeOffset> now, CallHost host)
        {
            if (keys == null || keys.Count == 0) throw new InvalidOperationException("No signing key");
            _functions = functions.ToDictionary(f => f.name, StringComparer.Ordinal);
            _keys = new Dictionary<string, string>(keys, StringComparer.Ordinal);
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _host = host ?? new CallHost();
        }

        public static IReadOnlyList<FunctionDescriptor> Find(Type[] types, Assembly[] assemblies) =>
            types is { Length: > 0 }
                ? PurrFunctions.DiscoverTypes(types)
                : PurrFunctions.Discover(assemblies is { Length: > 0 } ? assemblies : new[] { Assembly.GetEntryAssembly() });

        public async Task<CallOutcome> RunAsync(string signature, byte[] body, CancellationToken cancellationToken)
        {
            var at = _now();
            // Nothing is parsed before the signature checks out: an unsigned request is refused unread.
            if (FunctionSignature.Verify(signature, body, _keys, at.ToUnixTimeSeconds()) == null)
                return new CallOutcome { refused = CallRefusal.Signature };
            JObject call;
            try
            {
                // Dates left as the strings they were (JObject.Parse would turn an ISO string into a DateTime).
                using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(body)))
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Double,
                };
                call = JObject.Load(reader);
            }
            catch (JsonException)
            {
                return new CallOutcome { refused = CallRefusal.Call };
            }
            var name = Text(call["function"]);
            var callId = Text(call["callId"]);
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(callId)) return new CallOutcome { refused = CallRefusal.Call };
            // A signed request seen before is a replay: the backend sends each call once.
            if (!_seen.TakeOnce(callId, at)) return new CallOutcome { refused = CallRefusal.Replay };
            var outcome = new CallOutcome { functionName = name, callId = callId };
            if (name == Ping)
            {
                outcome.answer = new JObject { ["pong"] = callId };
                return outcome;
            }
            if (!_functions.TryGetValue(name, out var function))
            {
                // The registry names a function this build does not have: deployed out of step.
                outcome.answer = new JObject { ["error"] = "function_not_deployed" };
                return outcome;
            }
            // Who called is in the signed body. Missing: a backend from before servers could call, so a player.
            var callerText = call["caller"] == null || call["caller"].Type == JTokenType.Null ? "player" : Text(call["caller"]);
            if (callerText != "player" && callerText != "server") return new CallOutcome { refused = CallRefusal.Call };
            var caller = callerText == "server" ? FunctionCaller.Server : FunctionCaller.Player;
            // The backend already answers "not there" to a caller a function is not for; this is the second lock.
            if (!Allows(function.attribute.callers, caller)) return new CallOutcome { refused = CallRefusal.Caller };

            string schedule = null, rule = null;
            FunctionEvent @event = null;
            // Only a server-caller call can come from a schedule or a rule; anything else naming one is not believed.
            if (caller == FunctionCaller.Server && call["schedule"]?.Type == JTokenType.String) schedule = (string)call["schedule"];
            if (caller == FunctionCaller.Server && call["rule"]?.Type == JTokenType.String)
            {
                try
                {
                    @event = PurrFunctions.ReadEvent(call["event"]);
                }
                catch (FormatException)
                {
                    return new CallOutcome { refused = CallRefusal.Call };
                }
                if (@event != null) rule = (string)call["rule"];
            }
            object args = null;
            if (function.argsType != null)
            {
                try
                {
                    var token = call["args"];
                    args = token == null || token.Type == JTokenType.Null ? Default(function.argsType) : token.ToObject(function.argsType, PurrFunctions.Json);
                }
                catch (Exception)
                {
                    outcome.answer = new JObject { ["error"] = "invalid_args" };
                    return outcome;
                }
            }

            // How long the backend waits for this call's answer, from when it sent it (`timeoutMs`, in the signed body): the
            // call's token ends then, so code that honours it stops when its answer could no longer be used, rather than
            // running on to the platform's own end. A backend of before sends none; a value that is not a bound is unused.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var waitMs = call["timeoutMs"];
            if (waitMs?.Type == JTokenType.Integer && (long)waitMs >= 1 && (long)waitMs <= MaxTimeoutMs)
                budget.CancelAfter(TimeSpan.FromMilliseconds((long)waitMs));

            var egress = Text(call["egress"]);
            var transport = _host.transport;
            var http = _host.http;
            var ctx = new FunctionContext(name, callId, caller, Text(call["projectId"]), Text(call["scope"]), Text(call["playerId"]),
                Text(call["backendUrl"]), Text(call["grant"]), budget.Token,
                SecretsOf(call["secrets"]), transport == null ? null : () => transport(egress), _host.onLog,
                http == null ? null : () => http(egress))
            {
                schedule = schedule,
                @event = @event,
                rule = rule,
            };
            outcome.context = ctx;
            try
            {
                var result = await Invoke(function, ctx, args);
                outcome.answer = new JObject { ["result"] = result == null ? JValue.CreateNull() : JToken.FromObject(result, PurrFunctions.Json) };
            }
            catch (FunctionError refusal)
            {
                outcome.answer = new JObject { ["error"] = refusal.code };
            }
            catch (Exception err)
            {
                outcome.failure = err;
            }
            finally
            {
                // Nothing of a call outlives it: its token is cancelled, its client closed, its secrets cleared.
                ctx.End();
            }
            return outcome;
        }

        static string Text(JToken token) => token?.Type == JTokenType.String ? (string)token : null;

        /// <summary>The call's <c>secrets</c>: names to string values; anything else is no secret.</summary>
        static Dictionary<string, string> SecretsOf(JToken token)
        {
            var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
            if (token is JObject o)
                foreach (var p in o.Properties())
                    if (p.Value.Type == JTokenType.String) secrets[p.Name] = (string)p.Value;
            return secrets;
        }

        static object Default(Type type) => type.IsValueType ? Activator.CreateInstance(type) : null;

        static bool Allows(FunctionCallers callers, FunctionCaller caller) =>
            callers == FunctionCallers.Any ||
            (callers == FunctionCallers.Players && caller == FunctionCaller.Player) ||
            (callers == FunctionCallers.Servers && caller == FunctionCaller.Server);

        static async Task<object> Invoke(FunctionDescriptor function, FunctionContext ctx, object args)
        {
            object returned;
            try
            {
                returned = function.method.Invoke(null, function.argsType == null ? new object[] { ctx } : new[] { ctx, args });
            }
            catch (TargetInvocationException wrapped) when (wrapped.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(wrapped.InnerException).Throw();
                throw;
            }
            if (returned is Task task)
            {
                await task;
                var type = task.GetType();
                // Task<T> has a Result; a plain Task (or the runtime's VoidTaskResult) answers null.
                if (type.IsGenericType && function.method.ReturnType.IsGenericType)
                    return type.GetProperty("Result")?.GetValue(task);
                return null;
            }
            return returned;
        }

        /// <summary>Call ids taken in the last signature window: each is answered once. The only state kept across calls.</summary>
        sealed class CallIds
        {
            const int MaxEntries = 100_000;
            readonly ConcurrentDictionary<string, DateTimeOffset> _until = new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);

            public bool TakeOnce(string callId, DateTimeOffset at)
            {
                if (_until.Count > MaxEntries)
                    foreach (var pair in _until)
                        if (pair.Value < at) _until.TryRemove(pair.Key, out _);
                // A signature is good for the tolerance either side of now: keep the id twice that long.
                var until = at.AddSeconds(FunctionSignature.ToleranceSeconds * 2);
                if (_until.TryAdd(callId, until)) return true;
                if (_until.TryGetValue(callId, out var held) && held < at && _until.TryUpdate(callId, until, held)) return true;
                return false;
            }
        }
    }

    /// <summary>
    /// What one call logged, bounded as PurrNet Backend keeps it (src/functions/logs.ts): 200 lines and 16 KB of UTF-8
    /// at most, then one line saying the rest was cut.
    /// </summary>
    internal sealed class FunctionLog
    {
        public const int MaxLines = 200;
        public const int MaxBytes = 16 * 1024;
        public const string CutLine = "[the rest of this call's log was cut: 16 KB and 200 lines at most]";

        readonly List<string> _lines = new List<string>();
        int _bytes;
        bool _cut;

        public bool Add(string line)
        {
            line ??= "";
            lock (_lines)
            {
                if (_cut) return false;
                var size = Encoding.UTF8.GetByteCount(line);
                if (_lines.Count >= MaxLines || _bytes + size > MaxBytes)
                {
                    _cut = true;
                    return false;
                }
                _lines.Add(line);
                _bytes += size;
                return true;
            }
        }

        public List<string> Lines()
        {
            lock (_lines)
            {
                var lines = new List<string>(_lines);
                if (_cut) lines.Add(CutLine);
                return lines;
            }
        }
    }
}
