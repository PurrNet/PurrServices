using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PurrNet.Functions.Builder;

namespace PurrNet.Functions.DevHost
{
    /// <summary>
    /// PurrNet-hosted functions on a developer's machine, driven by PurrNet Backend's dev hosting
    /// (<c>src/local/dev-hosting.ts</c>). Two commands:
    /// <list type="bullet">
    /// <item><c>build &lt;dir&gt;</c>: reads <c>{"files": [{"path", "text"}]}</c> on stdin, compiles it as the hosting's
    /// builder does, writes <c>Purr.Studio.dll</c> into the directory and prints <c>{"ok": true, "functions"}</c> or
    /// <c>{"ok": false, "problems"}</c>.</item>
    /// <item><c>run &lt;dir&gt;</c>: serves the version built in the directory (its <c>purr-hosting.json</c> next to it)
    /// through <see cref="PurrLambdaRuntime"/> against <c>AWS_LAMBDA_RUNTIME_API</c>, until stdin closes.</item>
    /// </list>
    /// It runs the developer's own code with their own rights: no sandbox, never a hosting platform.
    /// </summary>
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            if (args.Length != 2 || (args[0] != "build" && args[0] != "run"))
            {
                Console.Error.WriteLine("usage: PurrNet.Functions.DevHost build|run <directory>");
                return 2;
            }
            var directory = Path.GetFullPath(args[1]);
            return args[0] == "build" ? Build(directory) : await RunAsync(directory);
        }

        static int Build(string directory)
        {
            JObject request;
            using (var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)))
            using (var reader = new JsonTextReader(stdin) { DateParseHandling = DateParseHandling.None })
                request = JToken.Load(reader) as JObject;
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            if (request?["files"] is JArray list)
                foreach (var file in list)
                    if (file is JObject f && f["path"]?.Type == JTokenType.String && f["text"]?.Type == JTokenType.String)
                        files[(string)f["path"]] = (string)f["text"];

            var builder = PurrBuilder.FromDirectory(Path.Combine(AppContext.BaseDirectory, "refs"));
            var result = builder.Build(files);
            JObject answer;
            if (result.ok)
            {
                Directory.CreateDirectory(directory);
                File.WriteAllBytes(Path.Combine(directory, PurrBuilder.AssemblyName + ".dll"), result.assembly);
                answer = new JObject { ["ok"] = true, ["functions"] = result.manifest["functions"] };
            }
            else
            {
                var problems = new JArray();
                foreach (var p in result.problems)
                    problems.Add(new JObject
                    {
                        ["file"] = p.file,
                        ["line"] = p.line > 0 ? p.line : null,
                        ["code"] = p.code,
                        ["message"] = p.message,
                    });
                answer = new JObject { ["ok"] = false, ["problems"] = problems };
            }
            Console.Out.Write(answer.ToString(Formatting.None));
            return 0;
        }

        static async Task<int> RunAsync(string directory)
        {
            var api = Environment.GetEnvironmentVariable("AWS_LAMBDA_RUNTIME_API");
            if (string.IsNullOrEmpty(api))
            {
                Console.Error.WriteLine("AWS_LAMBDA_RUNTIME_API is not set");
                return 2;
            }
            var studio = Assembly.LoadFrom(Path.Combine(directory, PurrBuilder.AssemblyName + ".dll"));
            var options = PurrHostedOptions.FromPackage(directory);
            options.assemblies = new[] { studio };
            using var stop = new CancellationTokenSource();
            // The backend ends a version by closing stdin (or killing it): never left running behind a stopped backend.
            _ = Task.Run(() =>
            {
                try
                {
                    Console.OpenStandardInput().CopyTo(Stream.Null);
                }
                catch (IOException) { }
                stop.Cancel();
            });
            await PurrLambdaRuntime.RunAsync(new PurrHosted(options), api, stop.Token);
            return 0;
        }
    }
}
