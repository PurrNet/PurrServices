#if !UNITY_5_3_OR_NEWER
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Services
{
    /// <summary>
    /// Requests through <see cref="HttpClient"/>: what the plain .NET build (<c>PurrNet.Services.Server</c>) uses, for a
    /// dedicated server outside Unity, a studio's own backend or a cloud code function. Any thread, any number at once.
    /// Not compiled in Unity, which uses <c>UnityWebRequestTransport</c>.
    /// </summary>
    public sealed class HttpClientTransport : IServiceTransport, IServiceDelay
    {
        public Task DelayAsync(double seconds, CancellationToken cancellationToken) =>
            Task.Delay(TimeSpan.FromSeconds(seconds), cancellationToken);

        // One client for the process: HttpClient pools its connections and is safe to share. Redirects are never
        // followed (the key and the session would go with them to wherever the answer pointed) and no cookie is kept
        // (PurrNet Backend authenticates by headers only).
        static readonly HttpClient Shared = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        readonly HttpClient _client;

        /// <param name="client">
        /// A client of your own (a test's, or one with a proxy). Its handler should not follow redirects. Null: a shared one.
        /// Its own Timeout is not used: each request's <see cref="ServiceRequest.timeoutSeconds"/> is.
        /// </param>
        public HttpClientTransport(HttpClient client = null)
        {
            _client = client ?? Shared;
        }

        public async Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(request.timeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            using var message = new HttpRequestMessage(new HttpMethod(request.method), request.url);
            if (request.body != null)
            {
                message.Content = new ByteArrayContent(request.body);
                message.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(request.contentType);
            }
            foreach (var header in request.headers)
                message.Headers.TryAddWithoutValidation(header.Key, header.Value);

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                return ServiceResponse.TimedOut();
            }
            catch (Exception)
            {
                // No connection, TLS refused: no answer. The exception's text (it may name the URL) is
                // not passed on; ServiceHttp says it could not connect (ClientErrors.Unreachable).
                return ServiceResponse.Unreachable();
            }

            using (response)
            {
                // The answer has started to arrive, so the service acted on the request: it is read to the end even if
                // the caller cancels now (only the timeout stops it), as UnityWebRequestTransport does.
                byte[] body;
                try
                {
                    using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using var buffer = new MemoryStream();
                    await stream.CopyToAsync(buffer, 81920, timeout.Token).ConfigureAwait(false);
                    body = buffer.ToArray();
                }
                catch (Exception)
                {
                    // The answer started and then stopped: the service acted on the request either way.
                    return timeout.IsCancellationRequested ? ServiceResponse.TimedOut() : ServiceResponse.Unreachable();
                }
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var header in response.Headers)
                    headers[header.Key] = string.Join(", ", header.Value);
                foreach (var header in response.Content.Headers)
                    headers[header.Key] = string.Join(", ", header.Value);
                var status = (int)response.StatusCode;
                // 2xx, and 304 (not modified: ServiceHttp reads it as "what you have"). A redirect is not followed and
                // not a success either: its empty body would otherwise read as a default value.
                return new ServiceResponse(status, (status >= 200 && status < 300) || status == 304, body, headers);
            }
        }
    }
}
#endif
