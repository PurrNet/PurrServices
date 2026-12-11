using PurrNet.Functions;

// The deploy asks for the list of functions first (dotnet run -- --purr-manifest functions.json): written, then exit.
if (PurrFunctions.WriteManifestIfAsked(args)) return;

// The game's typed calls, after changing a function (dotnet run starts in Functions/, so the paths are from there):
//   dotnet run --project Functions -- --purr-stubs ../Assets/PurrFunctions/PurrFunctionStubs.cs --purr-shared ../Assets/Shared
// A test fails while the file is out of date.
if (FunctionStubs.WriteIfAsked(args)) return;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// For the host's health check (Fly, Azure). Not signed: it says nothing.
app.MapGet("/health", () => "ok");

// The functions PurrNet Backend calls. Its signing secret comes from PURR_FUNCTION_KEYS (fk_...=fks_...), set in this
// host's secrets; without one the app does not start.
app.MapPurrFunctions("/purr");

app.Run();
