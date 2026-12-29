# PurrServices

Connects your Unity game to PurrBackend and PurrNet's lobbies and matchmaking.

- **Sign-in:** device, password, Steam, Google, Apple, your own accounts and more
- **Lobbies:** create, join by code, list, chat, live updates
- **Matchmaking:** queues, parties, ready checks, skill and latency
- **Player data:** cloud saves, files, stats, leaderboards, friends, inventory
- **Game servers:** act on players' data with a secret key
- **Web games:** publish a web build and share its link

It works with [PurrNet Lion](https://github.com/PurrNet/PurrNet) 1.26.0 or newer, with [PurrNet Cheetah](https://purrnet.dev/docs/cheetah), or with any other networking.

## Install

In Unity, open **Window > Package Manager**, press **+**, choose the git URL option and paste:

```
https://github.com/PurrNet/PurrServices.git?path=Installer#dev
```

It adds PurrServices and what it needs, then removes itself. Unity needs [Git](https://git-scm.com) installed for this.

If you have PurrNet Lion, you can also install **PurrServices** from **Tools > PurrNet > PurrNet Packages**.

<details>
<summary>By hand</summary>

Add these to `dependencies` in `Packages/manifest.json`:

```json
"dev.purrnet.essentials": "https://github.com/PurrNet/PurrNet.git?path=/Assets/PurrNet/Essentials#release",
"dev.purrnet.services": "https://github.com/PurrNet/PurrServices.git?path=Assets/Tool#dev",
```

Leave out `dev.purrnet.essentials` if the project has PurrNet Lion, which includes it.

</details>

If you add PurrNet Lion later, remove PurrNet Essentials first.

## Quick start

1. Open **Tools > PurrNet > PurrServices**, sign in, and create or link a project.
2. For player data, enable the backend on your [project's dashboard](https://purrnet.dev/dashboard) under **Services**.
3. Call it from any script. There's nothing to add to a scene.

```csharp
// Sign the player in
await PurrServices.auth.SignInAsync(SignIn.Device(SystemInfo.deviceUniqueIdentifier));

// Create a lobby, or join one by code
var lobby = await PurrServices.lobbies.CreateAsync(new CreateLobbyOptions { name = "My Lobby", maxPlayers = 4 });
var joined = await PurrServices.lobbies.JoinByCodeAsync("ABC123");

// Save something for the player
await PurrServices.data.SetAsync("coins", 300);
```

## Keys

| Key | Where it goes | What it does |
|-----|---------------|--------------|
| Public | Ships in your game | Acts for the signed-in player |
| Secret (`sk_`) | Your game server only | Acts on any player's data |
| Admin (`ak_`) | Editor scripts and CI only | Changes the project's configuration |

Never put a secret or admin key in your project's files. The build stops if it finds one.

## Guides

- [Full API tour](GUIDE.md), including Steam tickets, browser sign-in and PlayFab imports
- [Getting started](https://purrnet.dev/docs/services/backend/getting-started)
- [Sign-in](https://purrnet.dev/docs/services/backend/sign-in), including [Steam](https://purrnet.dev/docs/services/backend/sign-in/steam)
- [Lobbies](https://purrnet.dev/docs/services/backend/lobbies) and [matchmaking](https://purrnet.dev/docs/services/backend/matchmaking) ([API notes](Assets/Tool/MATCHMAKING.md))
- [Player data](https://purrnet.dev/docs/services/backend/player-data) and [game servers](https://purrnet.dev/docs/services/backend/game-servers)
- [Deleting and exporting accounts](https://purrnet.dev/docs/services/backend/accounts), which Apple and Google Play require
- [Web games](https://purrnet.dev/docs/services/web-games)
- Outside Unity: [.NET](dotnet/README.md) and [JavaScript](js/README.md)

[Discord](https://discord.gg/HnNKdkq9ta) · [MIT license](LICENSE)
