using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Newtonsoft.Json.Linq;

namespace PurrNet.Functions.Builder
{
    /// <summary>The bounds of one build (PurrNet Backend's phase 2 security review, finding 2). The defaults are the review's.</summary>
    public sealed class BuildLimits
    {
        public int maxFiles { get; set; } = 200;
        /// <summary>All files together, as UTF-8.</summary>
        public int maxSourceBytes { get; set; } = 1024 * 1024;
        /// <summary>Brackets open at once, counted before parsing (the compiler recurses on nesting).</summary>
        public int maxDepth { get; set; } = 128;
        public TimeSpan timeout { get; set; } = TimeSpan.FromSeconds(60);
        /// <summary>
        /// The assembly, before base64. The builder Lambda answers it base64-encoded inside Lambda's 6 MB synchronous
        /// answer: 4 MiB is 5.33 MiB encoded, leaving room for the rest of the answer.
        /// </summary>
        public int maxOutputBytes { get; set; } = 4 * 1024 * 1024;
        /// <summary>Problems listed; past it, one more says how many were left out.</summary>
        public int maxProblems { get; set; } = 50;
        public int maxProblemChars { get; set; } = 500;
    }

    /// <summary>
    /// One problem with the source. All of it is untrusted text (<c>#line</c> lets source name any file and line): shown
    /// as text, never used as a path.
    /// </summary>
    public sealed class BuildProblem
    {
        /// <summary>The compiler's (<c>CS0246</c>), a rule's (<c>PURR001</c>), or a bound's (<c>too_large</c>).</summary>
        public string code { get; set; }
        public string message { get; set; }
        public string file { get; set; }
        /// <summary>1-based; 0 when the problem is about no line.</summary>
        public int line { get; set; }
    }

    public sealed class BuildResult
    {
        public bool ok { get; set; }
        /// <summary>The built assembly (<c>Purr.Studio</c>); null when not ok.</summary>
        public byte[] assembly { get; set; }
        /// <summary>The functions as the backend's registry lists them, read from the compilation; null when not ok.</summary>
        public JObject manifest { get; set; }
        public IReadOnlyList<BuildProblem> problems { get; set; } = Array.Empty<BuildProblem>();
        /// <summary>What built it: the compiler, the language version, the wrapper and the reference set, by hash.</summary>
        public JObject versions { get; set; }
    }

    /// <summary>
    /// Compiles a studio's [PurrFunction] source. Fixed: C# 12, no unsafe code, deterministic, release, no analyzers, no
    /// generators, no <c>#r</c>, and only the reference set it was made with. It never loads what it built. Its rules
    /// (PURR001-PURR008) are its own checks over the compilation, so no pragma or attribute turns them off; they keep
    /// functions working as hosted code runs them and are not a security boundary.
    /// </summary>
    public sealed class PurrBuilder
    {
        public const string AssemblyName = "Purr.Studio";
        const string AttributeName = "PurrNet.Functions.PurrFunctionAttribute";
        const string ContextName = "PurrNet.Functions.FunctionContext";
        static readonly LanguageVersion Language = LanguageVersion.CSharp12;
        static readonly Regex FileNameRe = new Regex(@"^[A-Za-z0-9_][A-Za-z0-9_.\-]*(/[A-Za-z0-9_][A-Za-z0-9_.\-]*)*\.cs$", RegexOptions.CultureInvariant);
        static readonly Regex FunctionNameRe = new Regex("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant);
        const int MaxFileNameChars = 200;
        // Roslyn guards its own stack; this thread's is large so that guard, not the process, decides.
        const int CompileStackBytes = 64 * 1024 * 1024;

        readonly IReadOnlyList<MetadataReference> _references;
        readonly JObject _versions;

        PurrBuilder(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0) throw new InvalidOperationException("No reference set");
            _references = paths.Select(p => (MetadataReference)MetadataReference.CreateFromFile(p)).ToList();
            var set = new StringBuilder();
            string wrapper = null;
            foreach (var path in paths)
            {
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
                set.Append(Path.GetFileName(path)).Append('\0').Append(hash).Append('\n');
                if (Path.GetFileName(path) == "PurrNet.Functions.dll") wrapper = hash;
            }
            if (wrapper == null) throw new InvalidOperationException("The reference set has no PurrNet.Functions.dll");
            _versions = new JObject
            {
                ["compiler"] = typeof(CSharpCompilation).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown",
                ["languageVersion"] = Language.ToDisplayString(),
                ["targetFramework"] = "net8.0",
                ["wrapper"] = wrapper,
                ["referenceSet"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(set.ToString()))).ToLowerInvariant(),
            };
        }

        /// <summary>A builder over every <c>.dll</c> in <paramref name="directory"/> (its <c>refs</c>), in name order.</summary>
        public static PurrBuilder FromDirectory(string directory) =>
            new PurrBuilder(Directory.GetFiles(directory, "*.dll").OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal).ToList());

        /// <summary>Builds <paramref name="files"/> (path in the project to its text). Never throws for anything in the source.</summary>
        public BuildResult Build(IReadOnlyDictionary<string, string> files, BuildLimits limits = null)
        {
            limits ??= new BuildLimits();
            var refused = Bounds(files, limits);
            if (refused != null) return Failed(new List<BuildProblem> { refused }, limits);

            BuildResult result = null;
            using var cancel = new CancellationTokenSource();
            if (limits.timeout <= TimeSpan.Zero) cancel.Cancel();
            else cancel.CancelAfter(limits.timeout);
            var thread = new Thread(() => result = Compile(files, limits, cancel.Token), CompileStackBytes) { IsBackground = true, Name = "purr-build" };
            thread.Start();
            // Cancellation is the compiler's to notice; past a grace period the build is given up on (the builder's
            // environment is then not reused: step 8).
            if (!thread.Join(limits.timeout + TimeSpan.FromSeconds(5)) || result == null)
                return Failed(new List<BuildProblem> { Problem("timeout", $"The build took longer than {limits.timeout.TotalSeconds:0} s") }, limits);
            return result;
        }

        BuildResult Compile(IReadOnlyDictionary<string, string> files, BuildLimits limits, CancellationToken cancellationToken)
        {
            try
            {
                var parse = new CSharpParseOptions(Language, DocumentationMode.None, SourceCodeKind.Regular);
                // In path order, so the same files build the same bytes whatever order they came in.
                var trees = files.OrderBy(f => f.Key, StringComparer.Ordinal)
                    .Select(f => CSharpSyntaxTree.ParseText(f.Value, parse, f.Key, Encoding.UTF8, cancellationToken))
                    .ToList();
                var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                        optimizationLevel: OptimizationLevel.Release,
                        allowUnsafe: false,
                        deterministic: true,
                        concurrentBuild: false,
                        nullableContextOptions: NullableContextOptions.Disable)
                    .WithMetadataImportOptions(MetadataImportOptions.Public);
                var compilation = CSharpCompilation.Create(AssemblyName, trees, _references, options);

                var problems = new List<BuildProblem>();
                using var output = new MemoryStream();
                // No debug information: nothing of the build machine's goes into the output.
                var emitted = compilation.Emit(output, cancellationToken: cancellationToken);
                problems.AddRange(emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(FromDiagnostic));
                var functions = Rules(compilation, problems, cancellationToken);
                if (problems.Count > 0 || !emitted.Success) return Failed(problems, limits);
                if (output.Length > limits.maxOutputBytes)
                    return Failed(new List<BuildProblem> { Problem("too_large_output", $"The build is {output.Length} bytes; {limits.maxOutputBytes} at most") }, limits);
                return new BuildResult { ok = true, assembly = output.ToArray(), manifest = Manifest(functions), versions = (JObject)_versions.DeepClone() };
            }
            catch (OperationCanceledException)
            {
                return Failed(new List<BuildProblem> { Problem("timeout", $"The build took longer than {limits.timeout.TotalSeconds:0} s") }, limits);
            }
        }

        /// <summary>The bounds, checked before any parsing: null when the project is within them.</summary>
        static BuildProblem Bounds(IReadOnlyDictionary<string, string> files, BuildLimits limits)
        {
            if (files == null || files.Count == 0) return Problem("no_source", "No source files");
            if (files.Count > limits.maxFiles) return Problem("too_many_files", $"{files.Count} files; {limits.maxFiles} at most");
            long bytes = 0;
            foreach (var file in files)
            {
                if (file.Key == null || file.Key.Length > MaxFileNameChars || !FileNameRe.IsMatch(file.Key))
                    return Problem("file_name", "A file is named as a relative path of letters, digits, _ . and -, ending in .cs");
                bytes += Encoding.UTF8.GetByteCount(file.Value ?? "");
                if (bytes > limits.maxSourceBytes) return Problem("too_large", $"The source is over {limits.maxSourceBytes} bytes");
            }
            foreach (var file in files)
            {
                // Every bracket counts, in strings and comments too: real code is nowhere near the bound.
                var depth = 0;
                foreach (var c in file.Value ?? "")
                {
                    if (c == '(' || c == '[' || c == '{')
                    {
                        if (++depth > limits.maxDepth) return Problem("too_deep", $"Brackets nest more than {limits.maxDepth} deep", file.Key);
                    }
                    else if ((c == ')' || c == ']' || c == '}') && depth > 0) depth--;
                }
            }
            return null;
        }

        sealed class Found
        {
            public string name;
            public int callers;
            public Dictionary<string, int> bounds = new Dictionary<string, int>();
        }

        static readonly (string name, int min, int max)[] BoundRules =
        {
            ("timeoutMs", 100, 15_000),
            ("argsMaxBytes", 2, 64 * 1024),
            ("resultMaxBytes", 2, 256 * 1024),
            ("callsPerPlayerPerMinute", 1, 600),
        };

        /// <summary>
        /// The rules, over the compilation's symbols (what PurrFunctions.Discover checks at run time, and no state in
        /// statics). Adds a problem per broken rule and answers the functions found, in name order.
        /// </summary>
        static List<Found> Rules(CSharpCompilation compilation, List<BuildProblem> problems, CancellationToken cancellationToken)
        {
            var attribute = compilation.GetTypeByMetadataName(AttributeName);
            var context = compilation.GetTypeByMetadataName(ContextName);
            var found = new List<Found>();
            foreach (var type in TypesOf(compilation.Assembly.GlobalNamespace))
            {
                cancellationToken.ThrowIfCancellationRequested();
                MutableStatics(type, problems);
                if (attribute == null) continue;
                foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
                {
                    var marked = method.GetAttributes().FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attribute));
                    if (marked == null) continue;
                    var where = $"{type.ToDisplayString()}.{method.Name}";
                    if (!method.IsStatic) problems.Add(At("PURR001", $"[PurrFunction] {where} must be static", method));
                    var parameters = method.Parameters;
                    if (parameters.Length < 1 || parameters.Length > 2 || !SymbolEqualityComparer.Default.Equals(parameters[0].Type, context) ||
                        method.IsGenericMethod || type.IsGenericType)
                        problems.Add(At("PURR002", $"[PurrFunction] {where} takes a FunctionContext, then at most one argument, and is not generic", method));
                    var name = marked.ConstructorArguments.Length == 1 ? marked.ConstructorArguments[0].Value as string : null;
                    if (name == null || !FunctionNameRe.IsMatch(name))
                    {
                        problems.Add(At("PURR003", $"[PurrFunction] {where}: \"{name}\" is not a function name (a letter, then letters, digits and _, 64 at most)", method));
                        continue;
                    }
                    var function = new Found { name = name };
                    foreach (var named in marked.NamedArguments)
                    {
                        var value = named.Value.Value is int i ? i : -1;
                        if (named.Key == "callers")
                        {
                            if (value < 0 || value > 2) problems.Add(At("PURR004", $"[PurrFunction] {where}: callers is not one of Players, Servers, Any", method));
                            function.callers = value;
                            continue;
                        }
                        var rule = BoundRules.FirstOrDefault(r => r.name == named.Key);
                        if (rule.name == null) continue;
                        if (value != 0 && (value < rule.min || value > rule.max))
                            problems.Add(At("PURR004", $"[PurrFunction] {where}: {rule.name} is {value}; it must be from {rule.min} to {rule.max}, or 0 for the default", method));
                        function.bounds[rule.name] = value;
                    }
                    found.Add(function);
                }
            }
            var twice = found.GroupBy(f => f.name).FirstOrDefault(g => g.Count() > 1);
            if (twice != null) problems.Add(Problem("PURR005", $"[PurrFunction] \"{twice.Key}\" is used by more than one method"));
            if (found.Count > 100) problems.Add(Problem("PURR006", "At most 100 functions per project"));
            if (found.Count == 0) problems.Add(Problem("PURR007", "No [PurrFunction] method: nothing to deploy"));
            return found.OrderBy(f => f.name, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// PURR008: a static that can change keeps state between calls, and differs between the copies that run them.
        /// Constants and readonly fields are left alone (a readonly collection can still change: an aid, not a boundary).
        /// </summary>
        static void MutableStatics(INamedTypeSymbol type, List<BuildProblem> problems)
        {
            foreach (var member in type.GetMembers())
            {
                if (!member.IsStatic || member.IsImplicitlyDeclared) continue;
                var mutable = member switch
                {
                    IFieldSymbol field => !field.IsConst && !field.IsReadOnly,
                    IPropertySymbol property => property.SetMethod != null && IsAutoProperty(property),
                    IEventSymbol e => e.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is VariableDeclaratorSyntax),
                    _ => false,
                };
                if (mutable)
                    problems.Add(At("PURR008", $"{type.ToDisplayString()}.{member.Name} is static and can change: it would carry state from one call to the next. Keep state in the backend (ctx.data) or make it const or readonly", member));
            }
        }

        static bool IsAutoProperty(IPropertySymbol property) =>
            property.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is PropertyDeclarationSyntax p && p.AccessorList != null &&
                p.AccessorList.Accessors.All(a => a.Body == null && a.ExpressionBody == null));

        static IEnumerable<INamedTypeSymbol> TypesOf(INamespaceSymbol ns)
        {
            foreach (var type in ns.GetTypeMembers())
            foreach (var t in WithNested(type))
                yield return t;
            foreach (var child in ns.GetNamespaceMembers())
            foreach (var t in TypesOf(child))
                yield return t;
        }

        static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol type)
        {
            yield return type;
            foreach (var nested in type.GetTypeMembers())
            foreach (var t in WithNested(nested))
                yield return t;
        }

        /// <summary>The same shape as PurrFunctions.ManifestOf: bounds left at 0 are left out, players is the default.</summary>
        static JObject Manifest(List<Found> functions)
        {
            var list = new JArray();
            foreach (var f in functions)
            {
                var entry = new JObject { ["name"] = f.name };
                if (f.callers == 1) entry["callers"] = "servers";
                else if (f.callers == 2) entry["callers"] = "any";
                foreach (var rule in BoundRules)
                    if (f.bounds.TryGetValue(rule.name, out var value) && value != 0) entry[rule.name] = value;
                list.Add(entry);
            }
            return new JObject { ["version"] = 1, ["functions"] = list };
        }

        BuildResult Failed(List<BuildProblem> problems, BuildLimits limits)
        {
            var listed = problems.Take(limits.maxProblems).Select(p => new BuildProblem
            {
                code = Cut(p.code, 64),
                message = Cut(p.message, limits.maxProblemChars),
                file = p.file == null ? null : Cut(p.file, MaxFileNameChars),
                line = p.line,
            }).ToList();
            if (problems.Count > limits.maxProblems)
                listed.Add(Problem("more_problems", $"{problems.Count - limits.maxProblems} more problems are not listed"));
            return new BuildResult { ok = false, problems = listed, versions = (JObject)_versions.DeepClone() };
        }

        static string Cut(string text, int max) => text == null || text.Length <= max ? text : text.Substring(0, max);

        static BuildProblem Problem(string code, string message, string file = null) => new BuildProblem { code = code, message = message, file = file };

        static BuildProblem At(string code, string message, ISymbol symbol)
        {
            var location = symbol.Locations.FirstOrDefault(l => l.IsInSource);
            if (location == null) return Problem(code, message);
            var span = location.GetMappedLineSpan();
            return new BuildProblem { code = code, message = message, file = span.Path, line = span.StartLinePosition.Line + 1 };
        }

        static BuildProblem FromDiagnostic(Diagnostic diagnostic)
        {
            var span = diagnostic.Location.IsInSource ? diagnostic.Location.GetMappedLineSpan() : default;
            return new BuildProblem
            {
                code = diagnostic.Id,
                message = diagnostic.GetMessage(CultureInfo.InvariantCulture),
                file = diagnostic.Location.IsInSource ? span.Path : null,
                line = diagnostic.Location.IsInSource ? span.StartLinePosition.Line + 1 : 0,
            };
        }
    }
}
