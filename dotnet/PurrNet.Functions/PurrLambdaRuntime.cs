using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace PurrNet.Functions
{
    /// <summary>
    /// The hosting platform's side of a hosted package: AWS Lambda's runtime API (a custom runtime), with no AWS library.
    /// Takes each invocation, runs it through <see cref="PurrHosted"/>, posts the answer. One call at a time, as Lambda
    /// gives them.
    /// </summary>
    public static class PurrLambdaRuntime
    {
        const string Api = "/2018-06-01/runtime";

        /// <summary>
        /// The package's entry: its settings from <see cref="PurrHostedOptions.PackageFile"/> next to it, the functions of
        /// <paramref name="studio"/>, and the runtime API Lambda names in <c>AWS_LAMBDA_RUNTIME_API</c> (Lambda's own
        /// variable; nothing of ours is in the environment). Never returns while Lambda runs it.
        /// </summary>
        public static Task RunAsync(Assembly studio)
        {
            var api = Environment.GetEnvironmentVariable("AWS_LAMBDA_RUNTIME_API");
            if (string.IsNullOrEmpty(api)) throw new InvalidOperationException("AWS_LAMBDA_RUNTIME_API is not set: this is run by the hosting platform only");
            var options = PurrHostedOptions.FromPackage(AppContext.BaseDirectory);
            options.assemblies = new[] { studio };
            return RunAsync(new PurrHosted(options), api, CancellationToken.None);
        }

        /// <summary>The loop over <paramref name="runtimeApi"/> (<c>host:port</c>), until <paramref name="stop"/>.</summary>
        public static async Task RunAsync(PurrHosted host, string runtimeApi, CancellationToken stop)
        {
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri("http://" + runtimeApi),
                // `next` waits for as long as no call comes.
                Timeout = Timeout.InfiniteTimeSpan,
            };
            while (!stop.IsCancellationRequested)
            {
                HttpResponseMessage next;
                try
                {
                    next = await http.GetAsync(Api + "/invocation/next", stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                string requestId;
                byte[] envelope;
                long deadlineMs;
                using (next)
                {
                    requestId = Header(next, "Lambda-Runtime-Aws-Request-Id");
                    deadlineMs = long.TryParse(Header(next, "Lambda-Runtime-Deadline-Ms"), out var d) ? d : 0;
                    envelope = await next.Content.ReadAsByteArrayAsync(stop);
                }
                // Lambda gives an id or nothing can be answered: wait for the next one.
                if (string.IsNullOrEmpty(requestId) || requestId.IndexOfAny(new[] { '/', '?', '#' }) >= 0) continue;
                byte[] answer;
                // The call's token ends at Lambda's deadline, a little before it, so the answer still goes out.
                using (var deadline = new CancellationTokenSource())
                {
                    if (deadlineMs > 0)
                    {
                        var left = DateTimeOffset.FromUnixTimeMilliseconds(deadlineMs) - DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(250);
                        deadline.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                    }
                    answer = await host.HandleAsync(envelope, deadline.Token);
                }
                using var content = new ByteArrayContent(answer);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                try
                {
                    using var posted = await http.PostAsync($"{Api}/invocation/{requestId}/response", content, stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
            }
        }

        static string Header(HttpResponseMessage message, string name) =>
            message.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
    }
}
