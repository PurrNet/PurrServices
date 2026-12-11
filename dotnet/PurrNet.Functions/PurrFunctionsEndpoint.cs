using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

// The studio's own host (phase 1): an ASP.NET Core endpoint. Left out of the hosted build
// (PurrNet.Functions.Hosted.csproj), which runs without ASP.NET.

namespace PurrNet.Functions
{
    /// <summary>Settings of the endpoint. Anything left out is read from the environment.</summary>
    public sealed class PurrFunctionsOptions
    {
        /// <summary>
        /// The signing secrets this endpoint accepts, by key id. Default: <c>PURR_FUNCTION_KEYS</c>, as
        /// <c>fk_one=fks_...,fk_two=fks_...</c> (two while a key is being replaced). The endpoint refuses to start without one.
        /// </summary>
        public Dictionary<string, string> signingKeys { get; set; }

        /// <summary>Where to find the [PurrFunction] methods. Default: the entry assembly.</summary>
        public Assembly[] assemblies { get; set; }

        /// <summary>Instead of <see cref="assemblies"/>: exactly these types' [PurrFunction] methods.</summary>
        public Type[] types { get; set; }

        /// <summary>For tests: the time signatures are checked against.</summary>
        public Func<DateTimeOffset> now { get; set; }

        /// <summary>The largest request body read, in bytes. The backend's own cap on arguments is 64 KiB.</summary>
        public int maxBodyBytes { get; set; } = 256 * 1024;
    }

    public static partial class PurrFunctions
    {
        /// <summary>
        /// Serves the functions at <paramref name="pattern"/> (POST only): the backend's signature is checked over the
        /// exact bytes received before anything is read, a call id is taken once, and the method named runs with a
        /// <see cref="FunctionContext"/> for the caller. Answers <c>{"result": ...}</c>, or <c>{"error": "code"}</c> for a
        /// <see cref="FunctionError"/>; anything else thrown is logged here and answered 500, which the game sees only
        /// as <c>function_failed</c>. What a function logs (<see cref="FunctionContext.Log"/>) goes to this host's logger.
        /// </summary>
        public static IEndpointConventionBuilder MapPurrFunctions(this IEndpointRouteBuilder endpoints, string pattern = "/purr", PurrFunctionsOptions options = null)
        {
            options ??= new PurrFunctionsOptions();
            var keys = options.signingKeys ?? ReadKeys(Environment.GetEnvironmentVariable("PURR_FUNCTION_KEYS"));
            if (keys.Count == 0)
                throw new InvalidOperationException("No signing key: set PURR_FUNCTION_KEYS (fk_...=fks_...) to the secret PurrNet Backend gave when the key was made");
            var logger = endpoints.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("PurrNet.Functions");
            var calls = new FunctionCalls(FunctionCalls.Find(options.types, options.assemblies), keys, options.now, new CallHost
            {
                onLog = (ctx, line) => logger?.LogInformation("{Function} ({CallId}): {Line}", ctx.functionName, ctx.callId, line),
            });

            return endpoints.MapPost(pattern, async context =>
            {
                var body = await ReadBody(context.Request, options.maxBodyBytes);
                if (body == null)
                {
                    context.Response.StatusCode = 413;
                    return;
                }
                var outcome = await calls.RunAsync(context.Request.Headers[FunctionSignature.Header], body, context.RequestAborted);
                switch (outcome.refused)
                {
                    case CallRefusal.Signature:
                        context.Response.StatusCode = 401;
                        return;
                    case CallRefusal.Call:
                        context.Response.StatusCode = 400;
                        return;
                    case CallRefusal.Replay:
                        context.Response.StatusCode = 409;
                        return;
                    case CallRefusal.Caller:
                        context.Response.StatusCode = 403;
                        return;
                }
                if (outcome.failure != null)
                {
                    // The studio's logs, not the game: the backend passes on only that it failed.
                    logger?.LogError(outcome.failure, "Function {Function} failed (call {CallId})", outcome.functionName, outcome.callId);
                    context.Response.StatusCode = 500;
                    return;
                }
                await Answer(context, outcome.answer);
            });
        }

        static async Task Answer(HttpContext context, JObject body)
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(WriteJson(body));
        }

        static async Task<byte[]> ReadBody(HttpRequest request, int max)
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await request.Body.ReadAsync(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > max) return null;
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
    }
}
