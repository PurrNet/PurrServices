# PurrServices


Unity client package for PurrNet's lobby and matchmaking backend services. Provides authentication, lobby management, real-time WebSocket connections, and chat functionality.

## Features

- **Authentication** - Device-based login, username/password registration and login, Steam sign-in, and sign-in through the player's browser with Google, Steam or your own OAuth/OpenID service (the game never handles a token)
- **Lobby Management** - Create, join (by ID or code), leave, destroy, and list lobbies
- **Real-time Connection** - WebSocket-based lobby connections with automatic reconnection and exponential backoff
- **Player Management** - Kick players, manage metadata, track lobby state
- **Chat** - Send and receive chat messages within lobbies
- **Competitive matchmaking** - Party tickets, ready checks, skill/latency queues, private admission credentials, and dedicated or player-hosted assignments
- **Trusted server client** - Allocation claims/renewal, connection publication, admission verification, results and failed-game recovery
- **Web game hosting** - `Tools > PurrNet > Publish Web Game` builds your game for the web and gives you a link anyone can play it from
- **Debug GUI** - Built-in debug UI for testing all services at runtime

## Installation

For matchmaking setup and the player/server API, see [Matchmaking integration](Assets/Tool/MATCHMAKING.md). The Unity SDK requires the matchmaking website service to be deployed and enabled for the project.

### Unity Package Manager (UPM)

Open the Unity Package Manager (`Window > Package Manager`), click the `+` button, and select **Add package from git URL...**

**Release (recommended):**
```
https://github.com/PurrNet/PurrServices.git?path=Assets/Tool#release
```

**Development branch:**
```
https://github.com/PurrNet/PurrServices.git?path=Assets/Tool#dev
```

## Quick Start

1. Open **Tools > PurrNet > PurrServices**. PurrServices initializes automatically at runtime, so no scene component is required. Sign in and create or link a project (**Create & Link**): every service request carries that project's key, and the server rejects requests without one.

   The selected project key and service URL are stored through PurrNet's `ApplicationConstants` and compiled into player builds.

   Player builds and the Unity Editor have separate profiles. Each app remembers its own environment scope within each profile, defaulting to `production` for builds and `editor` in the Unity Editor. The Editor can instead use the build profile or a different linked project.

   Lobby compatibility is derived from `Application.version` and enforced by listing, quick join, direct join, join codes, polling, and WebSocket connections.

2. **Authenticate:**

   **With no code:** add **PurrDeviceSignIn** (Add Component > PurrNet > Services > Device Sign-In) to an object in
   your first scene. It signs the player in with this device when the scene starts, keeps a session saved last time
   while it still works, and calls **On Signed In** / **On Failed**. In the editor each project folder is its own
   device, so a Multiplayer Play Mode clone plays as another player. Or in code:
   Every service is a static member of `PurrServices` (`PurrServices.auth`, `PurrServices.lobbies`,
   `PurrServices.data`...). The first use sets PurrServices up; there is nothing to add to a scene.
   `PurrServices.instance.auth` from earlier versions still works and is the same object.
```csharp
// Device-based login (anonymous)
await PurrServices.auth.LoginAsync(SystemInfo.deviceUniqueIdentifier);

// Or register with username/password
await PurrServices.auth.RegisterAsync("username", "password");

// Or login with username/password
await PurrServices.auth.LoginWithPasswordAsync("username", "password");

// Or sign in with Steam (see "Steam sign-in" below)
await PurrSteamAuth.LoginAsync();

// Or through the player's browser: Google, Steam, your own accounts (see "Sign in through the browser")
await PurrServices.auth.SignInWithBrowserAsync("google", prompt => codeLabel.text = prompt.userCode);
```

3. **Create and join lobbies:**
```csharp
// Create a lobby
var result = await PurrServices.lobbies.CreateAsync(new CreateLobbyOptions
{
    name = "My Lobby",
    maxPlayers = 4
});

// List available lobbies
var list = await PurrServices.lobbies.ListAsync();

// Join by code
var joined = await PurrServices.lobbies.JoinByCodeAsync("ABC123");

// Everyone in the lobby: join the game when the host starts it
connection.onGameChanged += game => { if (game.isRunning) Join(game.join.address); };

// The host: start it
await PurrServices.lobbies.StartGameAsync(lobbyId);
```
   `connection` is the lobby's `LobbyConnection`. A player who joins late finds the game in `currentSnapshot.game`.

4. **Save player data and files** (PurrNet Backend; the same sign-in, nothing else to set up):
```csharp
// A value: any serializable type
await PurrServices.data.SetAsync("loadout", new Loadout { hat = "wizard" });
var loadout = await PurrServices.data.GetAsync<Loadout>("loadout");
if (loadout.success) Debug.Log(loadout.data.value.hat);
else if (loadout.errorCode == PlayerDataErrors.NotFound) { /* never saved */ }

// Two devices? Write only if nobody else wrote since you read
var saved = await PurrServices.data.SetAsync("coins", 300, ifVersion: loadout.data.version);
if (saved.errorCode == PlayerDataErrors.VersionConflict) { /* read again, merge, retry */ }

// A file: a save slot, a replay, a screenshot
await PurrServices.files.UploadAsync("slot1.sav", bytes);
var file = await PurrServices.files.DownloadAsync("slot1.sav");   // file.data is byte[]
```
   Player data lives on a separate host (`PurrServicesSettings.backendUrl`, default
   `https://backend.purrnet.dev`). Requests are refused before anything is sent unless that URL is
   HTTPS; plain HTTP is accepted only for a backend on this machine.

   **A standalone backend** (one that signs players in itself, or a backend not yet linked to your PurrNet
   project) also takes its own **public** key in `PurrServices.backend.apiKey`, and
   optionally its own scope in `PurrServices.backend.scope`. Backend requests then go with that key and
   with a sign-in of their own, `PurrServices.backendAuth` (sign in there too, for example with the same device
   id); lobbies keep `PurrServices.auth`. Without the key, `PurrServices.backendAuth` is `PurrServices.auth`: one sign-in.
   `PurrServices.account.SetDisplayNameAsync(name)` renames the player on a standalone backend (leaderboards and
   friends show that name).

   **Signing in.** Every way of proving who the player is is a `SignIn`, made with the method for its
   provider; the same value signs in (`PurrServices.auth.SignInAsync`) or adds it to the signed-in account
   (`PurrServices.links.LinkAsync`). A missing field is refused before anything is sent (`SignIn.Problem`).
```csharp
await PurrServices.auth.SignInAsync(SignIn.Device(SystemInfo.deviceUniqueIdentifier));
await PurrServices.auth.SignInAsync(SignIn.Steam(ticketHex));                        // PurrSteamAuth.LoginAsync() gets the ticket
await PurrServices.auth.SignInAsync(SignIn.OpenId(OpenIdProviders.Google, idToken)); // Google, Apple, Microsoft, Epic, your own...
await PurrServices.auth.SignInAsync(SignIn.GameCenter(identity));                    // also GooglePlayGames, MetaQuest, Facebook, Discord
await PurrServices.auth.SignInWithBrowserAsync("google");                            // no token in the game: the player signs in on a web page
```
   **More than one way to sign in.** A player who started with a device sign-in can add another, and then
   sign in on a different device or platform, a web page included, as the same player:
```csharp
await PurrServices.links.LinkAsync(SignIn.NewPassword("whiskers", "a password"));
await PurrServices.auth.SignInAsync(SignIn.Password("whiskers", "a password"));  // elsewhere: the same playerId, the same data
```
   A game server can also sign players in by its own ids: `ServerSignInClient` (secret key) on the server, and
   `PurrServices.auth.UseSessionAsync(token)` in the game. `LoginAsync(deviceId)`, `RegisterAsync`, `LoginWithPasswordAsync`
   and `LoginWithSteamAsync` from earlier versions still work and do the same as their `SignIn`.
   The player id never changes, and a sign-in that already has an account cannot be linked
   (`PlayerAuthErrors.IdentityInUse`): accounts are never merged.

   **Deleting the account, and a copy of the data.** Apple and Google Play require that a player can delete
   their account from inside the game (guest accounts too), so give it a button:
```csharp
var deleted = await PurrServices.account.DeleteAsync();   // the whole account and its data; signs the player out
var copy = await PurrServices.account.ExportAsync();      // everything saved for the player, as one document
```

   **On a dedicated server**, `PlayerServerClient` acts on any player of the project with the project's
   secret key. It hands back the same interfaces and types as `PurrServices.data` and `PurrServices.files`:
```csharp
// The secret key comes from the server's environment. Never put it in a settings asset or a client build.
// The address is the project's backend (PurrServicesSettings.backendUrl); new PlayerServerClient(url, key) for another.
var server = PlayerServerClient.ForProject(Environment.GetEnvironmentVariable("PURR_SECRET_KEY"));
IPlayerDataClient data = server.Data(playerId);            // playerId as sign-in returned it, e.g. "steam:7656..."
await data.SetAsync("coins", 500);
var loadout = await data.GetAsync<Loadout>("loadout");     // the same PlayerDataEntry<Loadout> a client gets
```
   **Server authority needs no setup.** A key or file named `server.*` is read-only for the player's own
   client, and one named `private.*` is hidden from it; everything else is the player's own. So
   `await data.SetAsync("server.coins", 500)` on the server is a value the client can show but cannot change
   (`PlayerDataErrors.ServerOnly`).

   **Values shared by all your games.** News, a cross-promotion, a minimum version: set them once on the
   dashboard (your project's **Backend** page, "Shared data") and every project of your account reads them:
```csharp
var news = await PurrServices.publisher.GetAsync<string>("news");          // in any of your games
var flags = await server.Publisher.GetAsync<Flags>("private.flags"); // on a server; "private." is hidden from players
```
   A game and its server only read them; you change them on the dashboard or, from an editor script, with
   `BackendAdminClient.SetPublisherDataAsync`. They are not per player: anything about a player belongs in
   `PurrServices.data`.

   **One game's shared state (project data).** An event schedule, a daily rotation, balance numbers, feature
   flags: the PlayFab "title data". Unlike the shared data above it belongs to this project only. Players read
   it, the game's server writes it (or you, with the admin key):
```csharp
var evt = await PurrServices.projectData.GetAsync<EventInfo>("event");   // a player's client; read-only, cached with ETags
var all = await PurrServices.projectData.ListAsync();                    // every value a player may see

await server.ProjectData.SetAsync("event", new EventInfo { ... });                 // a server; "private." names are hidden from players
await server.ProjectData.SetAsync("event", info, ifVersion: 2);                    // only if nobody changed it first (0 = only if new)
await server.ProjectData.UpdateAsync(new Dictionary<string, int> { ["a"] = 1 }, remove: new[] { "b" }); // all or none
await admin.SetProjectDataAsync("event", info);                                    // editor only, BackendAdminClient
```
   The entries and batch operations are the same types player data uses (`PlayerDataEntry<T>`,
   `PlayerDataOperation`).

   **Moving players from PlayFab (legacy imports).** Stage the old accounts on the backend with the Node CLI
   tool, then, when a player signs in, give them theirs from your server. Applying is safe to repeat:
```csharp
var staged = await server.GetImportAsync("playfab", playFabId);          // fails with PlayerDataErrors.ImportNotFound if none
var applied = await server.ApplyImportAsync(playerId, "playfab", playFabId);
// applied.data.alreadyApplied, .entities (old entity id -> new), .kept (names the player already had, not overwritten)
```
   It can fail with `ImportClaimed` (another player took that account), `PlayerAlreadyImported`
   (`errorDetail.legacyId` is the one this player took) or `ImportInvalid` (`errorDetail.problems` lists what to
   fix). A cloud function may call it with its call grant for the player it was issued for.

   **Other rules are configuration, and configuration has its own key.** The access policy is changed with
   the project's **admin key** (`ak_...`), from an editor script or a deploy step, never from the game or
   its server:
```csharp
// Editor only (PurrNet.Services.Editor). The key comes from the environment: PURR_ADMIN_KEY.
var admin = BackendAdminClient.FromEnvironment();
await admin.SetPolicyAsync(new PlayerAccessPolicy { ... });
```
   Three keys, three jobs: the public key ships in the game and speaks for the signed-in player; the secret
   key runs on your game server and acts on players' data; the admin key changes configuration and touches
   no player. None does another's job, so a game server that is broken into cannot rewrite the policy, and a
   leaked CI key cannot read a player. The build stops if a secret or admin key is found in the project's files.

5. **Connect via WebSocket for real-time updates:**
```csharp
var connection = PurrServices.lobbies.Connect(lobbyId, playerToken);
```

## Sign in through the browser (Google, Steam, your own)

The game opens a sign-in page in the player's browser and shows a short code; the player checks that the page
shows the same code, signs in there (Google, Steam, your studio's accounts), and the game is signed in by
itself. No password, token or SDK of the provider in the game, and it works wherever a browser can be opened:
desktop, mobile, consoles with a browser, the web.

```csharp
// Sign in. onPrompt hands you the code: show it big, the player types it into the page.
var result = await PurrServices.auth.SignInWithBrowserAsync("google", prompt =>
{
    codeLabel.text = prompt.userCode;   // e.g. "K7Q-4MX"; prompt.url is the page, if the browser did not open
}, cancel.Token);                       // a Cancel button: cancel.Cancel()
if (!result.success) Debug.LogError(result.error);

// Or add it to the signed-in player's account (a device account getting Google, say).
var linked = await PurrServices.links.LinkWithBrowserAsync("google", prompt => codeLabel.text = prompt.userCode);
```

The name is the sign-in's name on your project's **Auth** page (`"google"`, `"studio"`, ...), or `"steam"`.
Results are the usual `AuthResult` and `HttpResult<PlayerLinks>`; requests expire after 10 minutes.

The game waits by polling, so it has to keep running while the player is in the browser. With **Run In
Background** off (Player Settings → Resolution and Presentation), a desktop game pauses as soon as the browser
takes focus and finishes signing in only when the player switches back. Turn it on, or tell the player to
come back to the game.

**Setting it up** (your project → **Auth**):

- **Google**: open **Set up "Sign in with Google"** under "Your own sign-in (OpenID Connect)". It walks you
  through Google Cloud Console (a project, the consent screen, adding yourself as a test user, a "Web
  application" client with the redirect URI it shows you), then **Fill in for Google**, paste the Client ID,
  **Add**, switch **google** on and press **Test sign-in**. *These steps have not been checked against a real
  Google client yet; if Google answers with an error, the message on the sign-in page says which setting it is.*
- **Steam**: switch **Steam** on. Nothing else: Steam's own login page needs no App ID or key, and gives the
  same player (`steam:<steamid64>`) as a Steam ticket in the game (below). **Test with my Steam account** on
  the Auth page tries it.
- **Your own accounts, Apple, Microsoft, Auth0, Keycloak**: the same form as Google, with that service's issuer
  URL and client ID, and the redirect URI added on their side.

## Steam sign-in in the game (tickets)

Players can sign in with their Steam account without leaving the game. Steam verifies who they are, so the
player id is `steam:<steamid64>` and the display name is their Steam persona name. (Through the browser
instead, see above: nothing to set up.)

**On the website** (your project → **Auth**):

1. Under **Steam**, enter your game's **App ID** and a **publisher Web API key**
   (Steamworks → Users & Permissions → Manage Groups → your group → Web API key).
   A personal key from steamcommunity.com/dev will not work, and neither will
   Valve's test app 480: Steam only validates tickets for apps the key's group
   owns. The key is stored encrypted and is never shown again.
2. Click **Check key with Steam** to confirm Steam accepts the key for that App ID.
3. Switch on the **Steam** sign-in provider.

Options: allow family-shared copies (default on; the player is the borrower),
refuse accounts you banned as publisher (default on), refuse VAC-banned accounts
(default off).

**In Unity with [Steamworks.NET](https://github.com/rlabrecque/Steamworks.NET)**
(installed through the Package Manager, `com.rlabrecque.steamworks.net`), the
`PurrServices.Steam` assembly compiles automatically:

```csharp
// Steam must be initialized and SteamAPI.RunCallbacks() pumped every frame
// (SteamManager or PurrNet's Steam transport do both).
var result = await PurrSteamAuth.LoginAsync();
if (!result.success)
    Debug.LogError(result.error);
```

If Steamworks.NET was imported as a `.unitypackage` instead, add the scripting
define `PURR_SERVICES_STEAMWORKS` to enable the assembly.

**With another Steam wrapper** (e.g. Facepunch.Steamworks), request a Web API
ticket for the identity `AuthService.SteamTicketIdentity` (`"purrnet"`) and pass
it hex encoded:

```csharp
var ticket = await Steamworks.SteamUser.GetAuthTicketForWebApiAsync(AuthService.SteamTicketIdentity);
var hex = BitConverter.ToString(ticket.Data).Replace("-", "");
await PurrServices.auth.LoginWithSteamAsync(hex, Steamworks.SteamClient.Name);
ticket.Cancel();
```

Errors: `400` missing or malformed ticket, `401` Steam rejected the ticket, `403`
refused by your options (family sharing, bans), `502` Steam rejected the
project's Web API key, `503` Steam unreachable or Steam sign-in not configured.
