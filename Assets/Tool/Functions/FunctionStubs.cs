using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace PurrNet.Functions
{
    /// <summary>Where and how <see cref="FunctionStubs.Generate"/> writes the game's typed calls.</summary>
    public sealed class StubOptions
    {
        /// <summary>
        /// The folder of the code the game and the functions share (<c>Assets/Shared</c> in the template). When set, every
        /// type an argument or result uses must be declared in a .cs file there, or generation fails naming the function:
        /// a type only the functions compile is one the game cannot use. Null: not checked.
        /// </summary>
        public string sharedFolder { get; set; }

        /// <summary>The namespace of the generated classes. Default <c>PurrNet.Services</c>, so no extra using is needed.</summary>
        public string @namespace { get; set; } = "PurrNet.Services";
    }

    /// <summary>
    /// Typed calls for the game: one extension method per function, so a game writes
    /// <c>PurrServices.functions.ClaimDailyRewardAsync()</c> instead of a name in a string and a type to match.
    /// Functions for players extend <c>IFunctionsClient</c>; functions for servers extend <c>IServerFunctionsClient</c>
    /// (<c>PlayerServerClient.Functions</c>); <c>Any</c> gets both. Run the functions project with
    /// <c>--purr-stubs &lt;file&gt;</c> after changing a function.
    /// </summary>
    public static class FunctionStubs
    {
        static readonly Regex NamespaceRe = new Regex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$", RegexOptions.CultureInvariant);

        static readonly Dictionary<Type, string> Keywords = new Dictionary<Type, string>
        {
            [typeof(bool)] = "bool", [typeof(byte)] = "byte", [typeof(sbyte)] = "sbyte", [typeof(short)] = "short",
            [typeof(ushort)] = "ushort", [typeof(int)] = "int", [typeof(uint)] = "uint", [typeof(long)] = "long",
            [typeof(ulong)] = "ulong", [typeof(float)] = "float", [typeof(double)] = "double", [typeof(decimal)] = "decimal",
            [typeof(char)] = "char", [typeof(string)] = "string", [typeof(object)] = "object",
        };

        /// <summary>Types the game has without the shared folder: the framework's and Newtonsoft's JSON tokens.</summary>
        static readonly HashSet<Type> Known = new HashSet<Type>
        {
            typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan), typeof(Guid),
            typeof(JToken), typeof(JObject), typeof(JArray), typeof(JValue),
        };

        static readonly HashSet<Type> KnownGenerics = new HashSet<Type>
        {
            typeof(Nullable<>), typeof(List<>), typeof(IList<>), typeof(IReadOnlyList<>), typeof(IEnumerable<>),
            typeof(Dictionary<,>), typeof(IDictionary<,>), typeof(IReadOnlyDictionary<,>), typeof(HashSet<>),
        };

        /// <summary>The stubs file for <paramref name="functions"/>. Throws, naming the function, on a type the game cannot use.</summary>
        public static string Generate(IReadOnlyList<FunctionDescriptor> functions, StubOptions options = null)
        {
            options ??= new StubOptions();
            if (options.@namespace == null || !NamespaceRe.IsMatch(options.@namespace))
                throw new ArgumentException($"\"{options.@namespace}\" is not a namespace");
            var shared = options.sharedFolder == null ? null : SharedDeclarations(options.sharedFolder);

            var player = new StringBuilder();
            var server = new StringBuilder();
            var playerNames = new HashSet<string>(StringComparer.Ordinal);
            var serverNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var fn in functions.OrderBy(f => f.name, StringComparer.Ordinal))
            {
                var where = $"function \"{fn.name}\" ({fn.method.DeclaringType?.FullName}.{fn.method.Name})";
                var args = fn.argsType == null ? null : TypeName(fn.argsType, where, "its arguments", shared);
                var result = TypeName(ResultType(fn.method), where, "its result", shared);
                var method = char.ToUpperInvariant(fn.name[0]) + fn.name.Substring(1) + "Async";
                var summary = Summary(fn);
                var returns = $"Task<HttpResult<FunctionResult<{result}>>>";
                var argsParam = args == null ? "" : $"{args} args, ";
                var argsValue = args == null ? "null" : "args";

                if (fn.attribute.callers != FunctionCallers.Servers)
                {
                    if (!playerNames.Add(method)) throw Collision(method, fn.name);
                    player.Append(summary)
                        .Append($"        public static {returns} {method}(this IFunctionsClient functions, {argsParam}CancellationToken cancellationToken = default) =>\n")
                        .Append($"            functions.CallAsync<{result}>(\"{fn.name}\", {argsValue}, cancellationToken);\n\n");
                }
                if (fn.attribute.callers != FunctionCallers.Players)
                {
                    if (!serverNames.Add(method)) throw Collision(method, fn.name);
                    server.Append(summary)
                        .Append($"        public static {returns} {method}(this IServerFunctionsClient functions, {argsParam}string playerId = null, CancellationToken cancellationToken = default) =>\n")
                        .Append($"            functions.CallAsync<{result}>(\"{fn.name}\", {argsValue}, playerId, cancellationToken);\n\n");
                }
            }

            var file = new StringBuilder();
            file.Append("// <auto-generated>\n")
                .Append("// Typed calls to this project's cloud code functions, written by PurrNet.Functions (--purr-stubs) from its\n")
                .Append("// [PurrFunction] methods. Do not edit: run the functions project with --purr-stubs again after changing one.\n")
                .Append("// </auto-generated>\n")
                .Append("using System.Threading;\nusing System.Threading.Tasks;\nusing PurrNet.Services;\n\n")
                .Append($"namespace {options.@namespace}\n{{\n");
            Class(file, "PurrFunctionStubs", "The functions a signed-in player calls: <c>PurrServices.instance.functions</c>.", player);
            if (player.Length > 0 && server.Length > 0) file.Append('\n');
            Class(file, "PurrServerFunctionStubs", "The functions a game server calls with the secret key: <c>PlayerServerClient.Functions</c>, for the player it names or none.", server);
            file.Append("}\n");
            return file.ToString();
        }

        /// <summary>
        /// For the template's Program: when started with <c>--purr-stubs &lt;file&gt;</c> (and optionally
        /// <c>--purr-shared &lt;folder&gt;</c>, <c>--purr-stubs-namespace &lt;ns&gt;</c>), writes the stubs there and answers true.
        /// </summary>
        public static bool WriteIfAsked(string[] args, params Assembly[] assemblies)
        {
            args ??= Array.Empty<string>();
            var file = Value(args, "--purr-stubs");
            if (file == null) return false;
            if (assemblies == null || assemblies.Length == 0) assemblies = new[] { Assembly.GetEntryAssembly() };
            var options = new StubOptions { sharedFolder = Value(args, "--purr-shared") };
            var ns = Value(args, "--purr-stubs-namespace");
            if (ns != null) options.@namespace = ns;
            var text = Generate(PurrFunctions.Discover(assemblies), options);
            var folder = Path.GetDirectoryName(Path.GetFullPath(file));
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
            File.WriteAllText(file, text, new UTF8Encoding(false));
            return true;
        }

        static string Value(string[] args, string flag)
        {
            var at = Array.IndexOf(args, flag);
            if (at < 0) return null;
            if (at + 1 >= args.Length || args[at + 1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException($"{flag} needs a value after it");
            return args[at + 1];
        }

        static void Class(StringBuilder file, string name, string summary, StringBuilder members)
        {
            if (members.Length == 0) return;
            file.Append($"    /// <summary>{summary}</summary>\n")
                .Append($"    public static class {name}\n    {{\n")
                .Append(members.ToString().TrimEnd('\n')).Append('\n')
                .Append("    }\n");
        }

        static string Summary(FunctionDescriptor fn)
        {
            var who = fn.attribute.callers switch
            {
                FunctionCallers.Servers => "game servers only",
                FunctionCallers.Any => "players and game servers",
                _ => "players",
            };
            return $"        /// <summary><c>{fn.name}</c>, for {who}. A refusal is <see cref=\"FunctionErrors.FunctionError\"/> with its code in <c>errorDetail.functionError</c>.</summary>\n";
        }

        static Exception Collision(string method, string name) =>
            new InvalidOperationException($"Two functions would both be {method} in the stubs (\"{name}\" and another differing only in its first letter's case): rename one");

        /// <summary>What a [PurrFunction] method answers: T of T or Task&lt;T&gt;; object for void or Task.</summary>
        static Type ResultType(MethodInfo method)
        {
            var type = method.ReturnType;
            if (type == typeof(void) || type == typeof(Task)) return typeof(object);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>)) return type.GetGenericArguments()[0];
            return type;
        }

        /// <summary>The type as C# source, global:: qualified; checked to be one the game has.</summary>
        static string TypeName(Type type, string where, string what, HashSet<string> shared)
        {
            if (Keywords.TryGetValue(type, out var keyword)) return keyword;
            if (type.IsArray)
            {
                if (type.GetArrayRank() != 1) throw Unusable(type, where, what, "only one-dimensional arrays are JSON");
                return TypeName(type.GetElementType(), where, what, shared) + "[]";
            }
            if (type.IsGenericParameter) throw Unusable(type, where, what, "a generic method cannot be called by name");
            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();
                var arguments = type.GetGenericArguments().Select(a => TypeName(a, where, what, shared)).ToArray();
                if (definition == typeof(Nullable<>)) return arguments[0] + "?";
                if (!KnownGenerics.Contains(definition)) CheckShared(definition, where, what, shared);
                var name = Qualified(definition);
                return name.Substring(0, name.IndexOf('`')) + "<" + string.Join(", ", arguments) + ">";
            }
            if (!Known.Contains(type)) CheckShared(type, where, what, shared);
            return Qualified(type);
        }

        static void CheckShared(Type type, string where, string what, HashSet<string> shared)
        {
            if (!IsPublic(type)) throw Unusable(type, where, what, "it is not public");
            if (shared == null) return;
            var name = type.Name;
            var tick = name.IndexOf('`');
            if (tick >= 0) name = name.Substring(0, tick);
            if (!shared.Contains(name))
                throw Unusable(type, where, what, "it is not declared in the shared folder, so the game cannot see it: move it there");
        }

        static bool IsPublic(Type type)
        {
            for (var t = type; t != null; t = t.DeclaringType)
                if (!(t.IsPublic || t.IsNestedPublic)) return false;
            return true;
        }

        static Exception Unusable(Type type, string where, string what, string why) =>
            new InvalidOperationException($"The stubs cannot use {type.FullName ?? type.Name} as {what} of {where}: {why}");

        static string Qualified(Type type)
        {
            var name = (type.FullName ?? type.Name).Replace('+', '.');
            return "global::" + name;
        }

        /// <summary>Every type name declared in the .cs files under <paramref name="folder"/>.</summary>
        static HashSet<string> SharedDeclarations(string folder)
        {
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"The shared folder {folder} does not exist");
            var declared = new HashSet<string>(StringComparer.Ordinal);
            var re = new Regex(@"\b(?:class|struct|enum|interface|record)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant);
            foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories))
            foreach (Match m in re.Matches(File.ReadAllText(file)))
                declared.Add(m.Groups[1].Value);
            return declared;
        }
    }
}
