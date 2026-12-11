using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PurrNet.Functions.Builder;

namespace PurrNet.Functions.BuilderHost
{
    /// <summary>
    /// The builder function: Lambda's runtime API by hand (no AWS library), one build per invocation. Takes
    /// <c>{"files": [{"path", "text"}]}</c> from the deployer and answers <c>{"ok": true, "assembly": base64,
    /// "functions", "versions"}</c> or <c>{"ok": false, "problems"}</c>. The bounds are PurrBuilder's; the network,
    /// permissions and tenant isolation are the infrastructure's.
    /// </summary>
    public static class Program
    {
        const string Api = "/2018-06-01/runtime";
        /// <summary>The deployer's request: 1 MB of source and its JSON around it.</summary>
        const int MaxRequestBytes = 4 * 1024 * 1024;

        public static async Task<int> Main()
        {
            var api = Environment.GetEnvironmentVariable("AWS_LAMBDA_RUNTIME_API");
            if (string.IsNullOrEmpty(api))
            {
                Console.Error.WriteLine("AWS_LAMBDA_RUNTIME_API is not set: this is run by Lambda only");
                return 2;
            }
            // Lambda keeps /tmp for the environment's next process (review finding 2): empty it before anything is read,
            // so nothing an earlier build left there is in this one.
            ScratchSpace.Wipe("/tmp");
            var builder = PurrBuilder.FromDirectory(Path.Combine(AppContext.BaseDirectory, "refs"));
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri("http://" + api),
                Timeout = Timeout.InfiniteTimeSpan,
            };
            for (;;)
            {
                using var next = await http.GetAsync(Api + "/invocation/next");
                var requestId = next.Headers.TryGetValues("Lambda-Runtime-Aws-Request-Id", out var ids) ? ids.FirstOrDefault() : null;
                if (string.IsNullOrEmpty(requestId) || requestId.IndexOfAny(new[] { '/', '?', '#' }) >= 0) continue;
                var body = await next.Content.ReadAsByteArrayAsync();
                string answer;
                try
                {
                    answer = Build(builder, body);
                }
                catch (Exception)
                {
                    // Nothing of the source or the exception leaves: the deployer reads a failed build.
                    await Post(http, $"{Api}/invocation/{requestId}/error", "{\"errorType\":\"BuildFailed\"}");
                    return 0;
                }
                await Post(http, $"{Api}/invocation/{requestId}/response", answer);
                // One build per process (review finding 2): the process ends, so nothing a hostile source did to its
                // memory reaches the next build. Lambda may run the next process in this environment; /tmp, the only
                // writable place, is emptied when it starts.
                return 0;
            }
        }

        static string Build(PurrBuilder builder, byte[] body)
        {
            if (body.Length > MaxRequestBytes) throw new InvalidDataException("request too large");
            JObject request;
            using (var reader = new JsonTextReader(new StringReader(Encoding.UTF8.GetString(body))) { DateParseHandling = DateParseHandling.None, MaxDepth = 8 })
                request = JToken.Load(reader) as JObject;
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            if (request?["files"] is JArray list)
                foreach (var file in list)
                    if (file is JObject f && f["path"]?.Type == JTokenType.String && f["text"]?.Type == JTokenType.String)
                        files[(string)f["path"]] = (string)f["text"];

            var result = builder.Build(files);
            JObject answer;
            if (result.ok)
            {
                answer = new JObject
                {
                    ["ok"] = true,
                    ["assembly"] = Convert.ToBase64String(result.assembly),
                    ["functions"] = result.manifest["functions"],
                    ["versions"] = result.versions,
                };
            }
            else
            {
                var problems = new JArray();
                foreach (var p in result.problems)
                    problems.Add(new JObject { ["file"] = p.file, ["line"] = p.line > 0 ? p.line : null, ["code"] = p.code, ["message"] = p.message });
                answer = new JObject { ["ok"] = false, ["problems"] = problems };
            }
            return answer.ToString(Formatting.None);
        }

        static async Task Post(HttpClient http, string path, string json)
        {
            using var content = new StringContent(json, Encoding.UTF8);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var posted = await http.PostAsync(path, content);
        }
    }
}
