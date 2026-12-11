using MyGame.Functions;
using PurrNet.Functions;
using Xunit;

public class StubsTests
{
    static string TemplateRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "Assets", "Shared")) && Directory.Exists(Path.Combine(dir.FullName, "Functions")))
                return dir.FullName;
        throw new DirectoryNotFoundException("The template's root (Assets/Shared next to Functions/) was not found above the test's folder");
    }

    [Fact]
    public void The_games_stubs_match_the_functions()
    {
        var root = TemplateRoot();
        var file = Path.Combine(root, "Assets", "PurrFunctions", "PurrFunctionStubs.cs");
        var expected = FunctionStubs.Generate(
            PurrFunctions.Discover(typeof(DailyRewardFunctions).Assembly),
            new StubOptions { sharedFolder = Path.Combine(root, "Assets", "Shared") });
        Assert.True(File.Exists(file), "No stubs yet: dotnet run --project Functions -- --purr-stubs ../Assets/PurrFunctions/PurrFunctionStubs.cs --purr-shared ../Assets/Shared");
        // Line endings as git checked them out.
        Assert.True(expected == File.ReadAllText(file).Replace("\r\n", "\n"),
            "The stubs are out of date: dotnet run --project Functions -- --purr-stubs ../Assets/PurrFunctions/PurrFunctionStubs.cs --purr-shared ../Assets/Shared");
    }
}
