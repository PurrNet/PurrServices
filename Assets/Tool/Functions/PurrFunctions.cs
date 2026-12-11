using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;

namespace PurrNet.Functions
{
    /// <summary>One discovered function.</summary>
    public sealed class FunctionDescriptor
    {
        internal FunctionDescriptor(PurrFunctionAttribute attribute, MethodInfo method)
        {
            this.attribute = attribute;
            this.method = method;
            var parameters = method.GetParameters();
            argsType = parameters.Length == 2 ? parameters[1].ParameterType : null;
        }

        public string name => attribute.name;
        public PurrFunctionAttribute attribute { get; }
        public MethodInfo method { get; }
        /// <summary>The type the call's arguments are read as; null when the method takes none.</summary>
        public Type argsType { get; }
    }

    /// <summary>
    /// Finding [PurrFunction] methods and listing them for the backend. Serving them: <c>MapPurrFunctions</c> on a
    /// studio's own ASP.NET host (PurrFunctionsEndpoint.cs), or <see cref="PurrHosted"/> on PurrNet's hosting.
    /// </summary>
    public static partial class PurrFunctions
    {
        static readonly Regex NameRe = new Regex("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);

        // The wire's JSON, the same safe settings as PurrServices' ServiceHttp: no type names from a request, nulls
        // and defaults written, dates left as the strings they were.
        internal static readonly JsonSerializer Json = JsonSerializer.Create(new JsonSerializerSettings
        {
            ContractResolver = new DefaultContractResolver(),
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            NullValueHandling = NullValueHandling.Include,
            DefaultValueHandling = DefaultValueHandling.Include,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Double,
            Culture = CultureInfo.InvariantCulture,
        });

        internal static T ReadJson<T>(JToken token) => token.ToObject<T>(Json);

        internal static JObject WriteJsonObject(object value) =>
            JToken.FromObject(value, Json) as JObject ?? throw new ArgumentException("An event's data is an object", nameof(value));

        /// <summary>An answer as the wire's JSON text.</summary>
        internal static string WriteJson(JObject body)
        {
            var writer = new StringWriter(CultureInfo.InvariantCulture);
            Json.Serialize(writer, body);
            return writer.ToString();
        }

        /// <summary>
        /// The <c>event</c> of a rule's call, or null when the call has none. Throws <see cref="FormatException"/> when it is
        /// there but not an event's shape.
        /// </summary>
        internal static FunctionEvent ReadEvent(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (!(token is JObject e)) throw new FormatException("event is not an object");
            string Text(JToken t) => t?.Type == JTokenType.String ? (string)t : null;
            var id = Text(e["id"]);
            var type = Text(e["type"]);
            var atText = Text(e["at"]);
            if (id == null || type == null || atText == null ||
                !DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
                throw new FormatException("event has no id, type or time");
            FunctionEventEntity entity = null;
            if (e["entity"] is JObject en) entity = new FunctionEventEntity(Text(en["type"]), Text(en["id"]));
            return new FunctionEvent(id, type, at, Text(e["playerId"]), entity, Text(e["source"]), e["data"] as JObject ?? new JObject());
        }

        /// <summary>
        /// The [PurrFunction] methods of <paramref name="assemblies"/>, checked: static, a <see cref="FunctionContext"/>
        /// first, at most one argument after it, names valid and each once. Throws on anything else, at start.
        /// </summary>
        public static IReadOnlyList<FunctionDescriptor> Discover(params Assembly[] assemblies) =>
            DiscoverTypes(assemblies.SelectMany(a => a.GetTypes()));

        /// <summary>As <see cref="Discover"/>, over exactly these types.</summary>
        public static IReadOnlyList<FunctionDescriptor> DiscoverTypes(IEnumerable<Type> types)
        {
            var found = new List<FunctionDescriptor>();
            foreach (var type in types)
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var attribute = method.GetCustomAttribute<PurrFunctionAttribute>();
                if (attribute == null) continue;
                var where = $"{type.FullName}.{method.Name}";
                if (!method.IsStatic) throw new InvalidOperationException($"[PurrFunction] {where} must be static");
                if (attribute.name == null || !NameRe.IsMatch(attribute.name))
                    throw new InvalidOperationException($"[PurrFunction] {where}: \"{attribute.name}\" is not a function name (a letter, then letters, digits and _, 64 at most)");
                var parameters = method.GetParameters();
                if (parameters.Length < 1 || parameters.Length > 2 || parameters[0].ParameterType != typeof(FunctionContext))
                    throw new InvalidOperationException($"[PurrFunction] {where} takes a FunctionContext, then at most one argument");
                if (!Enum.IsDefined(typeof(FunctionCallers), attribute.callers))
                    throw new InvalidOperationException($"[PurrFunction] {where}: callers is {(int)attribute.callers}, not one of Players, Servers, Any");
                Check(where, "timeoutMs", attribute.timeoutMs, 100, 15_000);
                Check(where, "argsMaxBytes", attribute.argsMaxBytes, 2, 64 * 1024);
                Check(where, "resultMaxBytes", attribute.resultMaxBytes, 2, 256 * 1024);
                Check(where, "callsPerPlayerPerMinute", attribute.callsPerPlayerPerMinute, 1, 600);
                found.Add(new FunctionDescriptor(attribute, method));
            }
            var twice = found.GroupBy(f => f.name).FirstOrDefault(g => g.Count() > 1);
            if (twice != null) throw new InvalidOperationException($"[PurrFunction] \"{twice.Key}\" is used by more than one method");
            if (found.Count > 100) throw new InvalidOperationException("At most 100 functions per endpoint");
            return found.OrderBy(f => f.name, StringComparer.Ordinal).ToList();
        }

        static void Check(string where, string name, int value, int min, int max)
        {
            if (value != 0 && (value < min || value > max))
                throw new InvalidOperationException($"[PurrFunction] {where}: {name} is {value}; it must be from {min} to {max}, or 0 for the default");
        }

        /// <summary>
        /// The functions as the backend's registry lists them (<c>functions</c> of <c>PUT /api/admin/functions</c>): what
        /// the deploy Action sends. Bounds left at 0 are left out, so the backend's defaults apply.
        /// </summary>
        public static JObject Manifest(params Assembly[] assemblies) => ManifestOf(Discover(assemblies));

        /// <summary>As <see cref="Manifest"/>, of functions already discovered.</summary>
        public static JObject ManifestOf(IEnumerable<FunctionDescriptor> discovered)
        {
            var functions = new JArray();
            foreach (var f in discovered)
            {
                var entry = new JObject { ["name"] = f.name };
                // Left out for players, the backend's default (so a backend from before callers takes the list too).
                if (f.attribute.callers == FunctionCallers.Servers) entry["callers"] = "servers";
                else if (f.attribute.callers == FunctionCallers.Any) entry["callers"] = "any";
                if (f.attribute.timeoutMs != 0) entry["timeoutMs"] = f.attribute.timeoutMs;
                if (f.attribute.argsMaxBytes != 0) entry["argsMaxBytes"] = f.attribute.argsMaxBytes;
                if (f.attribute.resultMaxBytes != 0) entry["resultMaxBytes"] = f.attribute.resultMaxBytes;
                if (f.attribute.callsPerPlayerPerMinute != 0) entry["callsPerPlayerPerMinute"] = f.attribute.callsPerPlayerPerMinute;
                functions.Add(entry);
            }
            return new JObject { ["version"] = 1, ["functions"] = functions };
        }

        /// <summary>
        /// For the deploy: when the program was started with <c>--purr-manifest &lt;path&gt;</c>, writes the manifest
        /// there and answers true (the program then exits without serving). Call it first thing in Program.
        /// </summary>
        public static bool WriteManifestIfAsked(string[] args, params Assembly[] assemblies)
        {
            var at = Array.IndexOf(args ?? Array.Empty<string>(), "--purr-manifest");
            if (at < 0) return false;
            if (at + 1 >= args.Length) throw new ArgumentException("--purr-manifest needs a file path after it");
            if (assemblies == null || assemblies.Length == 0) assemblies = new[] { Assembly.GetEntryAssembly() };
            File.WriteAllText(args[at + 1], Manifest(assemblies).ToString(Formatting.Indented) + "\n", new UTF8Encoding(false));
            return true;
        }

        /// <summary><c>fk_one=fks_...,fk_two=fks_...</c> as a dictionary; entries that are not that shape are skipped.</summary>
        public static Dictionary<string, string> ReadKeys(string text)
        {
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in (text ?? "").Split(new[] { ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var at = part.IndexOf('=');
                if (at <= 0) continue;
                var id = part.Substring(0, at).Trim();
                var secret = part.Substring(at + 1).Trim();
                if (id.StartsWith("fk_", StringComparison.Ordinal) && secret.StartsWith("fks_", StringComparison.Ordinal)) keys[id] = secret;
            }
            return keys;
        }
    }
}
