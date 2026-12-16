using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text;
using Newtonsoft.Json.Linq;
using PurrNet.Functions;
using PurrNet.Functions.Builder;
using Xunit;

// The builder (PurrNet Backend docs/CLOUD_CODE_PHASE2_SECURITY_REVIEW.md, finding 2): compiles a studio's [PurrFunction]
// source with fixed options and a fixed reference set, within bounds, and reads the manifest from the compilation's
// symbols. It never loads what it built (these tests do, only to compare). Its rules are correctness aids that no
// pragma or attribute switches off, not a security boundary.

public class BuilderTests
{
    static readonly PurrBuilder Builder = PurrBuilder.FromDirectory(Path.Combine(AppContext.BaseDirectory, "refs"));

    const string Rewards = @"using System.Threading.Tasks;
using PurrNet.Functions;

namespace Studio
{
    public static class Rewards
    {
        [PurrFunction(""claimDaily"", timeoutMs = 3000)]
        public static async Task<int> Claim(FunctionContext ctx)
        {
            ctx.Log(""claiming"");
            await Task.Yield();
            return Amounts.Daily;
        }

        [PurrFunction(""matchResult"", callers = FunctionCallers.Servers, argsMaxBytes = 2048)]
        public static string Match(FunctionContext ctx, MatchArgs args) => args.winner;
    }
}";

    const string Helpers = @"namespace Studio
{
    public sealed class MatchArgs { public string winner; }
    static class Amounts { public const int Daily = 50; }
}";

    static Dictionary<string, string> Project(params (string name, string text)[] files) => files.ToDictionary(f => f.name, f => f.text);

    static BuildResult Build(params (string name, string text)[] files) => Builder.Build(Project(files));

    static BuildResult BuildFunction(string body) => Build(("F.cs", "using PurrNet.Functions;\nnamespace Studio {\n" + body + "\n}"));

    static void AssertRefused(BuildResult result, string code)
    {
        Assert.False(result.ok);
        Assert.Null(result.assembly);
        Assert.Contains(result.problems, p => p.code == code);
    }

    [Fact]
    public void A_project_builds_and_its_manifest_comes_from_the_compilation()
    {
        var result = Build(("Rewards.cs", Rewards), ("Helpers.cs", Helpers));
        Assert.True(result.ok, string.Join("\n", result.problems.Select(p => p.code + " " + p.message)));
        Assert.Equal(new JObject
        {
            ["version"] = 1,
            ["functions"] = new JArray
            {
                new JObject { ["name"] = "claimDaily", ["timeoutMs"] = 3000 },
                new JObject { ["name"] = "matchResult", ["callers"] = "servers", ["argsMaxBytes"] = 2048 },
            },
        }.ToString(), result.manifest.ToString());
    }

    [Fact]
    public void The_manifest_is_what_the_runtime_finds_in_the_built_assembly()
    {
        var result = Build(("Rewards.cs", Rewards), ("Helpers.cs", Helpers));
        // Loaded here only to compare: the builder itself never loads it.
        var context = new AssemblyLoadContext("built", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(new MemoryStream(result.assembly));
            Assert.Equal(PurrFunctions.Manifest(assembly).ToString(), result.manifest.ToString());
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void A_function_that_calls_an_outside_service_builds()
    {
        var result = BuildFunction("public static class A { [PurrFunction(\"a\", callers = FunctionCallers.Servers)] public static async System.Threading.Tasks.Task<string> F(FunctionContext ctx) { " +
            "using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Post, \"https://api.provider.example/servers\"); " +
            "request.Headers.Add(\"Authorization\", ctx.secrets[\"PROVIDER_TOKEN\"]); " +
            "using var answer = await ctx.http.SendAsync(request, ctx.cancellationToken); return await answer.Content.ReadAsStringAsync(); } }");
        Assert.True(result.ok, string.Join("\n", result.problems.Select(p => p.code + " " + p.message)));
    }

    [Fact]
    public void The_same_source_builds_the_same_bytes_and_says_what_built_it()
    {
        var first = Build(("Rewards.cs", Rewards), ("Helpers.cs", Helpers));
        var second = Build(("Helpers.cs", Helpers), ("Rewards.cs", Rewards));
        Assert.Equal(first.assembly, second.assembly);
        Assert.Equal("12.0", (string)first.versions["languageVersion"]);
        Assert.False(string.IsNullOrEmpty((string)first.versions["compiler"]));
        Assert.False(string.IsNullOrEmpty((string)first.versions["wrapper"]));
        Assert.Matches("^[0-9a-f]{64}$", (string)first.versions["referenceSet"]);
    }

    [Fact]
    public void The_function_rules_hold_and_no_pragma_or_attribute_turns_them_off()
    {
        const string quiet = "#pragma warning disable\n[System.Diagnostics.CodeAnalysis.SuppressMessage(\"PurrNet\", \"PURR001\")]\n";
        AssertRefused(BuildFunction("public class A { " + quiet + "[PurrFunction(\"a\")] public int F(FunctionContext ctx) => 1; }"), "PURR001");
        AssertRefused(BuildFunction("public static class A { [PurrFunction(\"a\")] public static int F(int x) => 1; }"), "PURR002");
        AssertRefused(BuildFunction("public static class A { [PurrFunction(\"a\")] public static int F(FunctionContext ctx, int x, int y) => 1; }"), "PURR002");
        AssertRefused(BuildFunction("public static class A { [PurrFunction(\"1bad\")] public static int F(FunctionContext ctx) => 1; }"), "PURR003");
        AssertRefused(BuildFunction("public static class A { [PurrFunction(\"a\", timeoutMs = 99999)] public static int F(FunctionContext ctx) => 1; }"), "PURR004");
        AssertRefused(BuildFunction("public static class A { [PurrFunction(\"a\", callers = (FunctionCallers)7)] public static int F(FunctionContext ctx) => 1; }"), "PURR004");
        AssertRefused(BuildFunction("public static class A { [PurrFunction(\"a\")] public static int F(FunctionContext ctx) => 1; [PurrFunction(\"a\")] public static int G(FunctionContext ctx) => 2; }"), "PURR005");
        AssertRefused(BuildFunction("public static class A { static int F(int x) => x; }"), "PURR007");
    }

    [Fact]
    public void State_kept_in_a_static_is_refused_as_it_would_leak_between_calls()
    {
        const string f = "[PurrFunction(\"a\")] public static int F(FunctionContext ctx) => 1;";
        AssertRefused(BuildFunction("public static class A { " + f + " static int count; }"), "PURR008");
        AssertRefused(BuildFunction("public static class A { " + f + " public static string last { get; set; } }"), "PURR008");
        AssertRefused(BuildFunction("public static class A { " + f + " } class B { internal static System.Collections.Generic.List<int> seen; }"), "PURR008");
        // Constants and readonly fields are fine (a readonly collection can still change: these are aids, not a boundary).
        Assert.True(BuildFunction("public static class A { " + f + " const int Max = 3; static readonly int[] Steps = { 1, 2 }; public static int max => Max; }").ok);
    }

    [Fact]
    public void Only_the_fixed_reference_set_and_options_are_there()
    {
        const string f = "[PurrFunction(\"a\")] public static int F(FunctionContext ctx) => 1;";
        // Unity is simply not in the set.
        Assert.False(Build(("F.cs", "using UnityEngine;\n" + "using PurrNet.Functions;\npublic static class A { " + f + " }")).ok);
        // Unsafe code is off.
        Assert.False(BuildFunction("public static class A { " + f + " static unsafe int G() { int x = 1; int* p = &x; return *p; } }").ok);
        // #r and #load are script-only.
        Assert.False(Build(("F.cs", "#r \"System.Net.Http.dll\"\nusing PurrNet.Functions;\npublic static class A { " + f + " }")).ok);
        // A newer language version than the fixed one is refused, not followed.
        // (params collections are C# 13; the compiler knows them, the fixed version 12 does not allow them.)
        var newer = BuildFunction("public static class A { " + f + " static int G(params System.Collections.Generic.List<int> xs) => xs.Count; }");
        Assert.False(newer.ok);
        Assert.Contains(newer.problems, p => p.message.Contains("12.0") || p.message.Contains("C# 12"));
    }

    [Fact]
    public void A_project_over_its_bounds_is_refused_before_it_is_compiled()
    {
        const string f = "using PurrNet.Functions;\npublic static class A { [PurrFunction(\"a\")] public static int F(FunctionContext ctx) => 1; }";
        AssertRefused(Builder.Build(new Dictionary<string, string>()), "no_source");
        AssertRefused(Builder.Build(Enumerable.Range(0, 201).ToDictionary(i => $"F{i}.cs", i => i == 0 ? f : "")), "too_many_files");
        AssertRefused(Build(("F.cs", f), ("Big.cs", "// " + new string('x', 1024 * 1024))), "too_large");
        AssertRefused(Build(("F.cs", f), ("Deep.cs", "class D { int x = " + new string('(', 300) + "1" + new string(')', 300) + "; }")), "too_deep");
        foreach (var bad in new[] { "../F.cs", "/abs/F.cs", "C:\\F.cs", "F.txt", "a b.cs", "dir\\F.cs", "" })
            AssertRefused(Build((bad, f)), "file_name");
        // Folders are fine.
        Assert.True(Build(("Scripts/Functions/F.cs", f)).ok);
    }

    [Fact]
    public void Compile_time_and_output_are_bounded()
    {
        const string f = "using PurrNet.Functions;\npublic static class A { [PurrFunction(\"a\")] public static int F(FunctionContext ctx) => 1; }";
        AssertRefused(Builder.Build(Project(("F.cs", f)), new BuildLimits { timeout = TimeSpan.Zero }), "timeout");
        AssertRefused(Builder.Build(Project(("F.cs", f)), new BuildLimits { maxOutputBytes = 512 }), "too_large_output");
    }

    // PurrNet Backend audit of 2026-12-04, finding 13: the builder answers the assembly in base64 through Lambda, whose
    // synchronous answer holds 6 MB; 5 MB in base64 is about 6.7 MB, so the bound is 4 MiB (about 5.6 MB in base64).
    [Fact]
    public void The_output_bound_fits_Lambdas_answer_in_base64()
    {
        var limits = new BuildLimits();
        Assert.Equal(4 * 1024 * 1024, limits.maxOutputBytes);
        Assert.True((limits.maxOutputBytes + 2) / 3 * 4 + 64 * 1024 < 6 * 1024 * 1024);
    }

    [Fact]
    public void Problems_are_bounded_text_whatever_the_source_says_about_itself()
    {
        var lines = new StringBuilder("#line 7 \"C:\\\\Windows\\\\" + new string('p', 2000) + ".cs\"\n");
        for (var i = 0; i < 500; i++) lines.Append($"class C{i} {{ void M() {{ undefined{i}(); }} }}\n");
        var result = Build(("F.cs", lines.ToString()));
        Assert.False(result.ok);
        Assert.InRange(result.problems.Count, 1, 51);
        Assert.Contains(result.problems, p => p.code == "more_problems");
        Assert.All(result.problems, p =>
        {
            Assert.True(p.message.Length <= 500);
            Assert.True((p.file ?? "").Length <= 200);
        });
    }
}

// Lambda keeps /tmp between invocations of one environment, and the builder's next process starts in it (review
// finding 2): the builder empties it before every build.
public class ScratchSpaceTests
{
    [Fact]
    public void Wipe_empties_what_an_earlier_build_left_and_never_follows_a_link_out()
    {
        var root = Path.Combine(Path.GetTempPath(), "purr-scratch-" + Guid.NewGuid().ToString("N"));
        var scratch = Path.Combine(root, "tmp");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(Path.Combine(scratch, "nested", "deeper"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(scratch, "left.dll"), "x");
        File.WriteAllText(Path.Combine(scratch, ".hidden"), "x");
        File.WriteAllText(Path.Combine(scratch, "nested", "deeper", "f"), "x");
        var readOnly = Path.Combine(scratch, "nested", "read-only");
        File.WriteAllText(readOnly, "x");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var kept = Path.Combine(outside, "kept");
        File.WriteAllText(kept, "x");
        var linked = false;
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(scratch, "link"), outside);
            linked = true;
        }
        catch (IOException) { } // Windows without developer mode: no symbolic links here; Lambda's Linux has them.
        catch (UnauthorizedAccessException) { }
        try
        {
            ScratchSpace.Wipe(scratch);
            Assert.True(Directory.Exists(scratch), "the directory itself stays");
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            if (linked) Assert.True(File.Exists(kept), "a link is removed, never what it points at");
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Wipe_of_a_directory_that_is_not_there_does_nothing()
    {
        ScratchSpace.Wipe(Path.Combine(Path.GetTempPath(), "purr-none-" + Guid.NewGuid().ToString("N")));
    }
}
