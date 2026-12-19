using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PurrNet.Services;

// PurrNet-hosted functions (PurrNet Backend docs/CLOUD_CODE_DESIGN.md, "Phase 2 after the security review"; review
// findings 6, 14, 15, 16, 18): the same [PurrFunction] methods and the same call rules as a studio's own endpoint
// (FunctionCalls), run inside PurrNet's hosting. No ASP.NET: one envelope in, one JSON answer out.

namespace PurrNet.Functions
{
    /// <summary>Settings of a hosted package. In the hosting platform they come from the package (<see cref="FromPackage"/>).</summary>
    public sealed class PurrHostedOptions
    {
        /// <summary>The file in the package that holds the signing keys and the proxy's address.</summary>
        public const string PackageFile = "purr-hosting.json";

        /// <summary>The signing secrets accepted, by key id (<c>fk_...</c> to <c>fks_...</c>).</summary>
        public Dictionary<string, string> signingKeys { get; set; }

        /// <summary>Where to find the [PurrFunction] methods. Default: the entry assembly.</summary>
        public Assembly[] assemblies { get; set; }

        /// <summary>Instead of <see cref="assemblies"/>: exactly these types' [PurrFunction] methods.</summary>
        public Type[] types { get; set; }

        /// <summary>For tests: the time signatures are checked against.</summary>
        public Func<DateTimeOffset> now { get; set; }

        /// <summary>The egress proxy, as an IP address: hosted code has no DNS (review finding 11).</summary>
        public string proxyAddress { get; set; }

        public int proxyPort { get; set; }

        /// <summary>The largest envelope read, in bytes: the call's 64 KiB of arguments, its secrets and the rest.</summary>
        public int maxEnvelopeBytes { get; set; } = 1024 * 1024;

        /// <summary>
        /// The settings the deployer put in the package (<see cref="PackageFile"/> in <paramref name="directory"/>):
        /// <c>{"signingKeys": {"fk_...": "fks_..."}, "proxy": "10.0.1.5:3128"}</c>. Nothing of ours is in the
        /// environment. Throws when the file is missing, has no key, or names the proxy by anything but an address.
        /// </summary>
        public static PurrHostedOptions FromPackage(string directory)
        {
            var path = Path.Combine(directory, PackageFile);
            if (!File.Exists(path)) throw new InvalidOperationException($"No {PackageFile} in the package: it was not built by PurrNet's deployer");
            JObject settings;
            try
            {
                settings = JObject.Parse(File.ReadAllText(path));
            }
            catch (JsonException)
            {
                throw new InvalidOperationException($"{PackageFile} is not JSON");
            }
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            if (settings["signingKeys"] is JObject given)
                foreach (var p in given.Properties())
                    if (p.Name.StartsWith("fk_", StringComparison.Ordinal) && p.Value.Type == JTokenType.String && ((string)p.Value).StartsWith("fks_", StringComparison.Ordinal))
                        keys[p.Name] = (string)p.Value;
            if (keys.Count == 0) throw new InvalidOperationException($"{PackageFile} has no signing key");
            var proxy = settings["proxy"]?.Type == JTokenType.String ? (string)settings["proxy"] : null;
            if (proxy == null || !IPEndPoint.TryParse(proxy, out var endpoint) || endpoint.Port == 0)
                throw new InvalidOperationException($"{PackageFile}: proxy is an IP address and a port (hosted code has no DNS)");
            return new PurrHostedOptions { signingKeys = keys, proxyAddress = endpoint.Address.ToString(), proxyPort = endpoint.Port };
        }
    }

    /// <summary>
    /// Runs [PurrFunction] methods for PurrNet's hosting. The backend sends one envelope per call,
    /// <c>{"purr":1,"signature":"...","body":"&lt;the call's JSON&gt;"}</c>; the answer is <c>{"result", "logs"}</c>,
    /// <c>{"error", "logs"}</c>, <c>{"pong"}</c>, <c>{"failed": true, "logs"}</c> (it threw: what it logged before goes
    /// out, never what it threw) or
    /// <c>{"refused": "envelope" | "signature" | "call" | "replay" | "caller"}</c> (it did not run). The backend reads
    /// the last two as a failed call.
    /// </summary>
    public sealed class PurrHosted
    {
        readonly FunctionCalls _calls;
        readonly int _maxEnvelopeBytes;

        public PurrHosted(PurrHostedOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (options.signingKeys == null || options.signingKeys.Count == 0) throw new InvalidOperationException("No signing key");
            if (!IPAddress.TryParse(options.proxyAddress ?? "", out var proxyAddress) || options.proxyPort <= 0 || options.proxyPort > 65535)
                throw new InvalidOperationException("The egress proxy is an IP address and a port");
            var proxy = new IPEndPoint(proxyAddress, options.proxyPort);
            _maxEnvelopeBytes = options.maxEnvelopeBytes;
            _calls = new FunctionCalls(FunctionCalls.Find(options.types, options.assemblies), options.signingKeys, options.now, new CallHost
            {
                // The backend only through the proxy, with this call's egress token: no other way out.
                transport = egress => new EgressTransport(proxy, egress),
                // Outside services the same way, with a client of their own: a header set on it never reaches the backend.
                http = egress => EgressTransport.ClientThrough(proxy, egress, FunctionContext.HttpTimeout),
            });
        }

        /// <summary>One call: the envelope as the backend sent it, the answer as UTF-8 JSON.</summary>
        public async Task<byte[]> HandleAsync(byte[] envelope, CancellationToken cancellationToken)
        {
            var answer = await AnswerAsync(envelope, cancellationToken);
            return Encoding.UTF8.GetBytes(PurrFunctions.WriteJson(answer));
        }

        async Task<JObject> AnswerAsync(byte[] envelope, CancellationToken cancellationToken)
        {
            if (envelope == null || envelope.Length == 0 || envelope.Length > _maxEnvelopeBytes) return Refused("envelope");
            JObject parsed;
            try
            {
                using var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(envelope))) { DateParseHandling = DateParseHandling.None };
                parsed = JToken.Load(reader) as JObject;
            }
            catch (JsonException)
            {
                return Refused("envelope");
            }
            if (parsed == null || parsed["purr"]?.Type != JTokenType.Integer || (long)parsed["purr"] != 1 ||
                parsed["signature"]?.Type != JTokenType.String || parsed["body"]?.Type != JTokenType.String)
                return Refused("envelope");
            var outcome = await _calls.RunAsync((string)parsed["signature"], Encoding.UTF8.GetBytes((string)parsed["body"]), cancellationToken);
            switch (outcome.refused)
            {
                case CallRefusal.Signature: return Refused("signature");
                case CallRefusal.Call: return Refused("call");
                case CallRefusal.Replay: return Refused("replay");
                case CallRefusal.Caller: return Refused("caller");
            }
            // That it failed and what it logged before, never what it threw: the message may hold anything, a secret
            // included. The lines are the studio's own ctx.Log calls, cut at the same bound as any call's.
            if (outcome.failure != null)
            {
                var failed = new JObject { ["failed"] = true };
                if (outcome.context != null) failed["logs"] = new JArray(outcome.context.logs);
                return failed;
            }
            var answer = outcome.answer;
            if (outcome.context != null) answer["logs"] = new JArray(outcome.context.logs);
            return answer;
        }

        static JObject Refused(string why) => new JObject { ["refused"] = why };
    }

    /// <summary>
    /// A call's way to the backend: every connection is a CONNECT tunnel through the egress proxy, authorized with the
    /// call's egress token, to the host the backend URL names (no DNS here: the proxy resolves and pins it). Owned by one
    /// call and disposed with it.
    /// </summary>
    internal sealed class EgressTransport : IServiceTransport, IServiceDelay, IDisposable
    {
        const int MaxProxyAnswerBytes = 8 * 1024;
        readonly HttpClient _client;
        readonly HttpClientTransport _inner;

        public EgressTransport(IPEndPoint proxy, string token)
        {
            _client = ClientThrough(proxy, token, Timeout.InfiniteTimeSpan);
            _inner = new HttpClientTransport(_client);
        }

        /// <summary>A client whose every connection is a tunnel through the proxy with this token.</summary>
        public static HttpClient ClientThrough(IPEndPoint proxy, string token, TimeSpan timeout) => new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectCallback = (context, ct) => ConnectThroughAsync(proxy, token, context.DnsEndPoint, ct),
        }) { Timeout = timeout };

        /// <summary>Why the proxy opened no tunnel, for the function's own author.</summary>
        static string RefusedBecause(string status, string target) => status switch
        {
            "403" => $"{target} is not a host this function may reach: hosted functions reach only https (port 443) addresses on the scope's allowed hosts, set on the dashboard's Cloud code page, and only functions with callers = FunctionCallers.Servers do",
            "429" => $"No connection to {target}: the project is over its limit of outside connections or bytes for now",
            "502" => $"No connection to {target}: it has no public address or did not answer",
            _ => $"No connection to {target}: PurrNet's proxy answered {status}",
        };

        public Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken) => _inner.SendAsync(request, cancellationToken);

        public Task DelayAsync(double seconds, CancellationToken cancellationToken) => _inner.DelayAsync(seconds, cancellationToken);

        public void Dispose() => _client.Dispose();

        static async ValueTask<Stream> ConnectThroughAsync(IPEndPoint proxy, string token, DnsEndPoint target, CancellationToken cancellationToken)
        {
            // No token, no tunnel: the proxy would refuse it anyway, and nothing else is tried.
            if (string.IsNullOrEmpty(token) || token.IndexOfAny(new[] { '\r', '\n', ' ' }) >= 0)
                throw new HttpRequestException("This call has no egress token");
            var host = target.Host.Contains(':') ? "[" + target.Host + "]" : target.Host;
            if (host.IndexOfAny(new[] { '\r', '\n', ' ' }) >= 0) throw new HttpRequestException("Not a host");
            var socket = new Socket(proxy.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            NetworkStream stream = null;
            try
            {
                await socket.ConnectAsync(proxy, cancellationToken);
                stream = new NetworkStream(socket, ownsSocket: true);
                var head = $"CONNECT {host}:{target.Port} HTTP/1.1\r\nHost: {host}:{target.Port}\r\nProxy-Authorization: Bearer {token}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken);
                // The proxy's answer, a byte at a time: whatever follows it is the tunnel's, never read here.
                var answer = new StringBuilder();
                var one = new byte[1];
                while (!answer.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (answer.Length >= MaxProxyAnswerBytes) throw new HttpRequestException("The proxy's answer is too long");
                    if (await stream.ReadAsync(one, cancellationToken) == 0) throw new HttpRequestException("The proxy closed the connection");
                    answer.Append((char)one[0]);
                }
                var status = answer.ToString().Split(' ', 3);
                if (status.Length < 2 || !status[0].StartsWith("HTTP/1.", StringComparison.Ordinal)) throw new HttpRequestException("The proxy's answer is not HTTP");
                if (status[1] != "200") throw new HttpRequestException(RefusedBecause(status[1], $"{host}:{target.Port}"));
                return stream;
            }
            catch
            {
                if (stream != null) stream.Dispose();
                else socket.Dispose();
                throw;
            }
        }
    }
}
