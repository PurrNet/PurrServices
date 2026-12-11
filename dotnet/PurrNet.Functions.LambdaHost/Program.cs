using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using PurrNet.Functions;

namespace PurrNet.Functions.LambdaHost
{
    /// <summary>
    /// A hosted function's entry on AWS Lambda: the studio's assembly and the package's settings from the package's own
    /// directory, the runtime API from Lambda's <c>AWS_LAMBDA_RUNTIME_API</c>. Nothing of ours is read from the
    /// environment (review finding 1).
    /// </summary>
    public static class Program
    {
        public const string StudioAssembly = "Purr.Studio.dll";

        public static Task Main()
        {
            var studio = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, StudioAssembly));
            return PurrLambdaRuntime.RunAsync(studio);
        }
    }
}
