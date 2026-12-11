#if UNITY_5_3_OR_NEWER
using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace PurrNet.Services
{
    /// <summary>
    /// Requests through UnityWebRequest: what every client in a Unity game uses. Start on the Unity thread that created
    /// it. Cancellation is observed by that same thread: a CancellationToken callback may run on a worker and must not
    /// call Unity APIs. Works in WebGL without background timers or threads.
    /// </summary>
    public sealed class UnityWebRequestTransport : IServiceTransport, IServiceDelay
    {
        readonly int _ownerThreadId = Thread.CurrentThread.ManagedThreadId;

        /// <summary>
        /// Waits on Unity's main thread by yielding a frame at a time, as <see cref="SendAsync"/> waits for its request:
        /// no timer and no thread, so it works in WebGL too. Real time, so a paused game (timeScale 0) still retries.
        /// </summary>
        public async Task DelayAsync(double seconds, CancellationToken cancellationToken)
        {
            var until = UnityEngine.Time.realtimeSinceStartupAsDouble + seconds;
            while (UnityEngine.Time.realtimeSinceStartupAsDouble < until)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }

        public async Task<ServiceResponse> SendAsync(ServiceRequest request, CancellationToken cancellationToken)
        {
            if (Thread.CurrentThread.ManagedThreadId != _ownerThreadId)
                throw new InvalidOperationException("PurrServices HTTP calls must start on the Unity thread that created the client");
            if (SynchronizationContext.Current == null)
                throw new InvalidOperationException("PurrServices HTTP calls require Unity's main-thread synchronization context");
            using var web = new UnityWebRequest(request.url, request.method);
            web.downloadHandler = new DownloadHandlerBuffer();
            web.timeout = request.timeoutSeconds;
            // Never follow a redirect: every request carries the project key and often the player's session, and they
            // would go along to wherever the answer pointed. No PurrNet service redirects its API.
            web.redirectLimit = 0;
            if (request.body != null)
                web.uploadHandler = new UploadHandlerRaw(request.body);
            web.SetRequestHeader("Content-Type", request.contentType);
            foreach (var header in request.headers)
                web.SetRequestHeader(header.Key, header.Value);

            var operation = web.SendWebRequest();
            while (!operation.isDone)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    web.Abort();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                // Unity's synchronization context resumes this on the main thread.
                await Task.Yield();
            }
            // The request finished: a cancel that arrives now is too late to stop it. Its answer is returned, so a
            // write the service applied is never reported as cancelled (and retried: a stat sum counted twice).
            // No answer within web.timeout: Unity says so only in its error text ("Request timeout").
            if (web.responseCode == 0 && web.result == UnityWebRequest.Result.ConnectionError
                && web.error != null && web.error.IndexOf("timeout", StringComparison.OrdinalIgnoreCase) >= 0)
                return ServiceResponse.TimedOut();
            return new ServiceResponse((int)web.responseCode, web.result == UnityWebRequest.Result.Success,
                web.downloadHandler?.data, web.GetResponseHeaders());
        }
    }
}
#endif
