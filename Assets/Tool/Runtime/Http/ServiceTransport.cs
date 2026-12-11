using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// How <see cref="ServiceHttp"/> puts one request on the network. In Unity it is <c>UnityWebRequestTransport</c>
    /// (Unity's main thread, WebGL included); in plain .NET (a dedicated server outside Unity, a cloud code function) it
    /// is <c>HttpClientTransport</c>. Everything else, headers, JSON, errors, is <see cref="ServiceHttp"/>'s and the same
    /// on both.
    /// </summary>
    public interface IServiceTransport
    {
        /// <summary>
        /// Sends the request and returns what came back. A request that never got an answer (no connection, the
        /// timeout) is a response with status 0, never an exception; a cancellation by the caller before the answer
        /// arrived throws <see cref="OperationCanceledException"/>. Once the answer has arrived it is returned, even if
        /// the caller cancels meanwhile: a write the service applied is never reported as cancelled.
        /// </summary>
        Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A transport that can wait without blocking its thread or needing a background timer (WebGL has none). Through it
    /// <see cref="ServiceHttp"/> sends again the two answers PurrNet Backend promises did nothing,
    /// <see cref="PlayerDataErrors.TooManyConcurrentRequests"/> and <see cref="PlayerDataErrors.DatabaseBusy"/>
    /// (<see cref="ServiceHttp.busyRetries"/>). A transport without it is never retried: the answer goes to the caller.
    /// </summary>
    public interface IServiceDelay
    {
        /// <summary>Completes after about <paramref name="seconds"/>; a cancellation throws <see cref="OperationCanceledException"/>.</summary>
        Task DelayAsync(double seconds, CancellationToken cancellationToken);
    }

    /// <summary>One request, as <see cref="ServiceHttp"/> built it.</summary>
    public sealed class ServiceRequest
    {
        public string method;
        public string url;
        /// <summary>Null for a request without a body.</summary>
        public byte[] body;
        public string contentType = "application/json";
        /// <summary>Every header but Content-Type, in order.</summary>
        public readonly List<KeyValuePair<string, string>> headers = new List<KeyValuePair<string, string>>();
        public int timeoutSeconds = 15;

        public void SetHeader(string name, string value)
        {
            headers.RemoveAll(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase));
            headers.Add(new KeyValuePair<string, string>(name, value));
        }
    }

    /// <summary>What came back for one request.</summary>
    public sealed class ServiceResponse
    {
        readonly Dictionary<string, string> _headers;

        /// <summary>0 when no answer arrived.</summary>
        public int statusCode { get; }
        /// <summary>
        /// An answer arrived and it is one to read: 2xx, or 304. A redirect is never followed by either transport, and
        /// is not a success.
        /// </summary>
        public bool succeeded { get; }
        public byte[] body { get; }

        public ServiceResponse(int statusCode, bool succeeded, byte[] body, IDictionary<string, string> headers)
        {
            this.statusCode = statusCode;
            this.succeeded = succeeded;
            this.body = body;
            _headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (headers != null)
                foreach (var pair in headers)
                    _headers[pair.Key] = pair.Value;
        }

        /// <summary>
        /// No answer arrived within <see cref="ServiceRequest.timeoutSeconds"/>: unlike <see cref="Unreachable"/>, the
        /// request may have reached the service and been carried out. Status 0.
        /// </summary>
        public bool timedOut { get; private set; }

        /// <summary>No answer: no connection (or a timeout the transport cannot tell apart).</summary>
        public static ServiceResponse Unreachable() => new ServiceResponse(0, false, null, null);

        /// <summary>No answer within the request's timeout.</summary>
        public static ServiceResponse TimedOut() => new ServiceResponse(0, false, null, null) { timedOut = true };

        /// <summary>The body as UTF-8 text, or null.</summary>
        public string text => body == null ? null : Encoding.UTF8.GetString(body);

        /// <summary>A response header by name, any case; null when absent.</summary>
        public string Header(string name) => _headers.TryGetValue(name, out var value) ? value : null;
    }
}
