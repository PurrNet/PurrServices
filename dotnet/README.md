# PurrServices for plain .NET, and cloud code in C#

| Folder | What |
| --- | --- |
| `PurrNet.Services.Server/` | `PlayerServerClient` outside Unity (below) |
| `PurrNet.Functions/` | cloud code functions for PurrNet Backend: `[PurrFunction]` methods behind `app.MapPurrFunctions("/purr")` (a studio's own host), or `PurrHosted` (PurrNet's hosting). The API and call rules are the Unity package's own files (`Assets/Tool/Functions`, also the editor-only `PurrNet.Functions` assembly there), compiled here from that folder; only the endpoint and the hosting runtime live here |
| `PurrNet.Functions.DevHost/` | PurrNet hosting on a developer's machine: builds a deploy with `PurrBuilder` and runs each version through `PurrLambdaRuntime` for PurrNet Backend's `PURR_BACKEND_DEV_HOSTING` (`npm run demo`). Unsandboxed: never a hosting platform |
| `PurrNet.Functions.Hosted/` | the same source without the ASP.NET endpoint: the `PurrNet.Functions.dll` a hosted package runs on |
| `PurrNet.Functions.Builder/` | the hosting's compiler: a studio's source to an assembly and its manifest, within bounds (below) |
| `template/` | a studio's starting point: shared code in `Assets/Shared`, a daily reward function, a test, Dockerfile, `fly.toml`, the deploy workflow |
| `deploy-functions/` | the GitHub Action that tells the backend what was deployed, with GitHub's OIDC token |

Each is meant to become its own package or repository once where they are published is decided (NuGet id and owner,
the Action's repository). Until then the template references `PurrNet.Functions` from source when it sits here.

## Cloud code in C#

```csharp
// Assets/Shared/DailyReward.cs: compiled by Unity and by the functions
public static class DailyRewardRules { public static int GemsFor(int streak) => Math.Min(5 + streak * 5, 50); }

// Functions/DailyRewardFunctions.cs
[PurrFunction("claimDailyReward", timeoutMs = 5000, callsPerPlayerPerMinute = 10)]
public static async Task<DailyRewardResult> ClaimDailyReward(FunctionContext ctx)
{
    if (alreadyClaimedToday) throw new FunctionError("already_claimed");    // the game gets function_error + this code
    await ctx.data.SetAsync("private.gems", gems);                           // as the caller, with the call grant
    return new DailyRewardResult { gems = gems, streak = streak };          // the game gets { result }
}

// In the game
var claim = await PurrServices.functions.CallAsync<DailyRewardResult>("claimDailyReward");
if (claim.errorCode == FunctionErrors.FunctionError && claim.errorDetail?.functionError == "already_claimed") { ... }

// Only for game servers: a player cannot call it (to a player it is not there)
[PurrFunction("rewardMatch", callers = FunctionCallers.Servers)]
public static async Task RewardMatch(FunctionContext ctx, MatchResult args) { ... }   // ctx.caller == FunctionCaller.Server

// On the game server, with the secret key, for the player it names (or none)
await server.Functions.CallAsync("rewardMatch", new MatchResult { won = true }, playerId);
```

- **Typed calls for the game** (stubs): `dotnet run --project Functions -- --purr-stubs ../Assets/PurrFunctions/PurrFunctionStubs.cs
  --purr-shared ../Assets/Shared` writes one extension method per function, with its argument and result types:
  `await PurrServices.functions.ClaimDailyRewardAsync()` instead of a name in a string, and
  `await server.Functions.RewardMatchAsync(args, playerId)` for server functions. Each client gets only the functions
  its callers can reach. A type the game cannot see (not declared under `--purr-shared`, or not public) fails the run,
  naming the function. The template's tests compile the stubs against PurrServices' clients and fail while they are
  out of date, so CI catches a function changed without them. `Assets/PurrFunctions/PurrFunctionStubs.asmdef` gives
  them an assembly referencing `MyGame.Shared` and `PurrServices.Runtime`.
- **Calls a month**: each plan includes answered calls (Free 1M); past them a call is `FunctionErrors.QuotaExceeded`
  (`function_quota_exceeded`, with `errorDetail.used`, `limit` and `resetsAt`) until the UTC month turns, unless the
  owner switched pay-as-you-go calls on (paid plans, billing tab). PurrDocs, Cloud code, "Calls a month".
- **Who may call**: `callers = FunctionCallers.Players` (the default), `Servers` or `Any`. The backend shows a function
  only to the callers it is for, and the endpoint refuses (403) any other caller the request names too.
  `ctx.caller` says who called; a server's call for no player has `playerId` null and no `backend`.
- **Scheduled runs**: the backend can call a `Servers`/`Any` function on a schedule by itself (cron in UTC, every N
  minutes, or once; set on the dashboard's Cloud code page or with the Admin API). Such a run is a server call for no
  player, and `ctx.schedule` names the schedule (null for every other call). It has no grant: a function that changes
  players' data from a schedule holds the project's secret key on its host (`PlayerServerClient.ForProject(sk)`).
- **Rules** (events and rules): when something happens (`stat.changed`, `inventory.changed`, `payment.paid`,
  `payment.refunded`, `trade.done`, `friend.added`, `player.deleted`, or a game server's `custom.<name>`) and a rule's
  conditions hold, the backend calls a `Servers`/`Any` function about it, as the server, for the event's player with a
  grant (none for `player.deleted` or an event about nobody). `ctx.@event` (`event` is a C# keyword) has `id`, `type`,
  `at`, `playerId`, `entity` (`type`, `id`, or null), `source` and `data` (a `JObject`; `DataAs<T>()` reads it typed);
  `ctx.rule` names the rule. Both are null for every other call. Delivery is at least once: key a change on
  `ctx.@event.id`. What the function writes with its grant sets off no rules. `FunctionContext.ForTest(null, @event:
  FunctionEvent.ForTest("stat.changed", new { stat = "kills", value = 100 }, playerId), rule: "slayerBadge")` builds
  such a call for a test. A game server sends its own events with `server.Events.SendAsync("matchEnded", new {
  placement = 1 }, playerId)` (secret key only; data a JSON object of at most 4 KB; answers the event's `id`).

- **The endpoint** checks the backend's `PurrNet-Signature` over the exact bytes before reading anything (keys from
  `PURR_FUNCTION_KEYS`, `fk_...=fks_...`, two at once while one is replaced; no key, no start), answers each call id
  once, and answers the backend's `_ping`. A thrown `FunctionError` is the game's `function_error` with its code; any
  other exception is logged on the host and is only `function_failed` to the game.
- **`FunctionContext`** carries the caller (`playerId`, from the backend's sign-in), `scope`, `callId` (key a change on
  it if doing it twice would be wrong), and `backend` / `data` / `stats` / `inventory` / `files` acting for the caller.
  `FunctionContext.ForTest(playerId, backend)` calls a function directly in a test. PurrNet's style throughout:
  camelCase fields and properties (attribute arguments too: `timeoutMs = 3000`), PascalCase types and methods.
  `ctx.Log(line)` writes to the call's log (200 lines and 16 KB a call, then one line saying the rest was cut; on a
  studio's own host it goes to the host's logger, `ctx.logs` reads it back in a test). `ctx.secrets` holds the scope's
  secrets for a hosted call (none on a studio's own host). `ctx.http` is an `HttpClient` for services outside PurrNet (a
  game server provider's API): hosted by PurrNet it reaches only https addresses on the scope's allowed hosts (the
  dashboard's Cloud code page), and only from a function with `callers = FunctionCallers.Servers`; a refused host's error
  says so. It follows no redirects, gives up after 15 s and is closed with the call. `ForTest(..., http: client)` gives a
  test its own. The context's `cancellationToken` is cancelled once the backend stops
  waiting for the answer (the call's `timeoutMs`, which the backend sends with it): pass it to every wait, since a
  hosted call that spins on is ended only at its version's Lambda timeout and is billed until then. When the call
  returns its `cancellationToken` is cancelled, its `backend` client closed and its secrets cleared.
- **Deploying** (`template/.github/workflows/deploy-functions.yml`): test, deploy the endpoint (Fly in the template),
  then `deploy-functions` runs `dotnet run -- --purr-manifest` and sends the list with GitHub's OIDC token. The project
  must trust the repository first: `PUT /api/admin/functions/github` with the admin key, naming the repository, its
  numeric id (`gh api repos/<owner>/<name> --jq .id`) and the ref.

### Hosted by PurrNet (phase 2, being built)

PurrNet Backend `docs/CLOUD_CODE_DESIGN.md` ("Phase 2 after the security review") and
`docs/CLOUD_CODE_PHASE2_SECURITY_REVIEW.md`. The same `[PurrFunction]` methods and the same call rules (`FunctionCalls`:
signature, time window, call id once, caller), with two hosts: the ASP.NET endpoint above, and these.

- **`PurrHosted`** takes the backend's envelope, `{"purr":1,"signature":"...","body":"<the call>"}`, and answers
  `{"result","logs"}`, `{"error","logs"}`, `{"pong"}`, `{"failed":true,"logs"}` (it threw: what it logged before goes out, never what it threw) or
  `{"refused":"envelope"|"signature"|"call"|"replay"|"caller"}` (it did not run). `ctx.backend` reaches the backend only
  through the egress proxy: every connection is a CONNECT with the call's `egress` token as `Proxy-Authorization:
  Bearer`, by host name (hosted code has no DNS; the proxy resolves and pins). Nothing of a call is kept after it but
  its id, for replays.
- **`PurrLambdaRuntime`** is the package's entry: AWS Lambda's runtime API by hand (no AWS library), settings from
  `purr-hosting.json` in the package (signing keys; the proxy as an IP address and port). Nothing of ours is in the
  environment.
- **`PurrNet.Functions.Hosted`** builds the same files without `PurrFunctionsEndpoint.cs`, so a hosted package needs
  only the .NET runtime.
- **`PurrBuilder`** compiles a studio's files with Roslyn (pinned): C# 12, no unsafe code, deterministic, no analyzers,
  generators or `#r`, and only the reference set in `refs/` (.NET 8's reference assemblies, the hosted
  `PurrNet.Functions`, `PurrNet.Services.Server`, Newtonsoft.Json; no Unity). Bounds before parsing: 200 files, 1 MB,
  brackets 128 deep; then 60 s and 4 MiB of output (so the assembly, in base64, fits Lambda's 6 MB answer). Problems are at most 50, each cut to 500 characters, and are
  untrusted text. The manifest is read from the compilation's symbols; what it built is never loaded. Its rules
  (`PURR001`-`PURR008`: static, the signature, the name, the bounds, each name once, 100 at most, at least one, no
  static that can change) are its own checks, so no pragma or attribute turns them off. They keep functions working
  as hosted code runs them; they are not a security boundary. Each build says what built it (`versions`: compiler,
  language version, wrapper and reference set by SHA-256).
- Not built yet: the editor's deploy window (step 7) and the hosting itself (step 8: the builder's and the packages'
  Lambda functions, the deployer, the proxy's deployment). .NET 8 for now; the hosting's runtime is to be `dotnet10`.

Tests: `dotnet test PurrNet.Functions.Tests` (a real local endpoint; the signature check against a vector from the
backend's own code; the hosted handler with a loopback proxy and runtime API; the builder), `dotnet test template/Functions.Tests`, `node --test deploy-functions/deploy.test.mjs`. An end to
end run (real backend app, real template endpoint, deploy.mjs, a player's two calls) passed on 2026-11-20; the script
is not kept in the repository (it needs both repositories side by side).

# The server client for plain .NET

`PurrNet.Services.Server` is `PlayerServerClient` (the trusted-server client: player data, files, stats, inventory,
entities, friends, passes, purchases, trades, tickets) for .NET outside Unity: a dedicated server that is not a Unity
build, a studio's own backend, or a cloud code function (PurrNet Backend, `docs/CLOUD_CODE_DESIGN.md`).

It is built from the Unity package's own files (`Assets/Tool/Runtime/Http`, `Models`, `Services`), never a copy, so
the models, calls and answers are the same ones a Unity game and a Unity server use. The only difference is the
transport: `HttpClientTransport` (any thread, no redirects followed, no cookies) instead of
`UnityWebRequestTransport`. Each is compiled only where it belongs (`#if UNITY_5_3_OR_NEWER`). The lobby is left out:
a server client has none.

```csharp
// A server with the project's secret key, from its own secret store (PurrNet's backend;
// a self-hosted one: new PlayerServerClient(itsUrl, key)):
var server = PlayerServerClient.ForProject(Environment.GetEnvironmentVariable("PURR_SECRET_KEY"));
await server.Data("steam:76561198000000000").SetAsync("private.level", 7);

// A cloud code function, with the call grant the backend sent in this call (acts for that player only):
var me = PlayerServerClient.ForFunctionCall(call.backendUrl, call.grant, call.scope);
await me.Inventory(call.playerId).GrantAsync("gems", 50);
```

## PurrNet-hosted functions from the Unity editor

Functions PurrNet hosts live in a **functions folder**: an assembly definition that references `PurrNet.Functions` and is
built for the Editor platform only (Tools > PurrNet > PurrBackend makes `Assets/PurrFunctions` with an example). The
editor compiles them against the same API the hosting does; no player build compiles them, on Mono or IL2CPP, so server
code never ships in a game. `FunctionsBuildGuard` stops a player build when a functions folder is built for players or a
player assembly uses the API (`PurrFunctionAttribute` or a reference to `PurrNet.Functions`).

The **PurrBackend window** signs in to the PurrNet website with a code typed in the browser (an editor session, kept in
EditorPrefs per website, signed out from the window or the website's profile page), then deploys the folder's `.cs` files
to a project and scope, lists the versions, rolls back and shows the calls' logs. Every request goes to the website,
which checks the member and forwards it to PurrNet Backend with a grant for that one request (`EditorHostingClient`).
The scope's hosting is turned on from the dashboard (the admin key). Tests: `FunctionsHostingTests` (EditMode), and
`FunctionsHostingLiveTests` against `npm run demo` (`PURR_LIVE_EDITOR_SESSION`, `PURR_LIVE_WEBSITE`, `PURR_LIVE_PROJECT`,
`PURR_LIVE_SCOPE`: a scope with hosting on).

## Rules for the shared files

- `Assets/Tool/Functions/*.cs` is compiled by Unity (editor only) and by `PurrNet.Functions` and
  `PurrNet.Functions.Hosted` here: C# 9, `netstandard2.1` APIs (no `Convert.ToHexString`), no `UnityEngine`.

- Unity compiles them too: C# 9, `netstandard2.1`, no `UnityEngine` outside `#if UNITY_5_3_OR_NEWER`. `dotnet build`
  here fails if a shared file starts using Unity, so build it after touching `Runtime/Http`, `Models` or `Services`.
- A file that needs Unity and is not needed by a server is excluded in the `.csproj` (as `LobbyService.cs`).

## Build and test

```
dotnet build PurrNet.Services.Server
dotnet test PurrNet.Services.Server.Tests
```

The tests start a real HTTP server on this machine for each case. One test runs against a real PurrNet Backend when
told where (it passes without doing anything otherwise):

```
# a PurrNet Backend running on this machine (local identity, secret key sk_local)
PURR_LIVE_BACKEND_URL=http://127.0.0.1:47613 PURR_LIVE_SECRET_KEY=sk_local dotnet test PurrNet.Services.Server.Tests
```

Publishing the NuGet package (its id and owner) is not decided yet.
