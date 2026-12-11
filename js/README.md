# Cloud code in TypeScript or JavaScript

| Folder | What |
| --- | --- |
| `functions/` | `@purrnet/functions`: cloud code functions for PurrNet Backend, the same protocol as `dotnet/PurrNet.Functions` |
| `template/` | a studio's starting point: a daily reward function, a test, Dockerfile, `fly.toml`, the deploy workflow |

The deploy Action is shared with C#: `../dotnet/deploy-functions`, with `manifest-command`. Where the npm package and the
Action are published is not decided; until then `@purrnet/functions` is `"private": true` and the template takes it
from `../functions` (`file:`). After publishing, change the template's dependency to `"^0.1.0"`: its Dockerfile needs
the package from npm.

```ts
import { defineFunction, FunctionError } from "@purrnet/functions";

export const claimDailyReward = defineFunction(
  "claimDailyReward",
  async (ctx) => {
    if (alreadyClaimedToday) throw new FunctionError("already_claimed"); // the game gets function_error + this code
    await ctx.data.set("private.gems", gems);                            // as the caller, with the call grant
    return { gems, streak };                                             // the game gets { result }
  },
  { timeoutMs: 5000, callsPerPlayerPerMinute: 10 }
);

// main.ts: Node (serve from "@purrnet/functions/node"), or the handler as it is on Bun, Deno or a Worker
const handler = createHandler({ functions: [claimDailyReward] }); // keys from PURR_FUNCTION_KEYS
Bun.serve({ port: 8080, fetch: handler });
```

- **The endpoint** (`createHandler`, a fetch handler) checks the backend's `PurrNet-Signature` over the exact bytes
  before reading anything (Web Crypto, constant time), answers each call id once, answers the backend's `_ping`, and
  serves `GET /health`. A thrown `FunctionError` is the game's `function_error` with its code; anything else thrown is
  logged on the host and is only `function_failed` to the game. No signing key, no start.
- **Arguments** come from a game: give a function `parseArgs` (any validator: `(raw) => schema.parse(raw)`) to check
  their shape; a throw is `invalid_args` and the function does not run.
- **Calls a month** are the same for every language: past the plan's, games get `function_quota_exceeded` (see
  `../dotnet/README.md`).
- **Who may call**: `callers: "players"` (the default), `"servers"` (only the project's game servers, with the secret
  key: what a player must never trigger, such as a match's rewards) or `"any"`. The backend shows a function only to
  the callers it is for, and the endpoint refuses (403) any other caller the request names too.
- **`ctx`** carries `caller` (`"player"` or `"server"`), `playerId` (the player who called, from the backend's sign-in,
  or the one a server named; null for a server's call for no player), `schedule` (the schedule's name when the backend
  ran it on a schedule, as the server for no player; else null), `event` and `rule` (below), `scope`, `callId` (key a
  change on it when twice would be wrong), `signal`, and `backend` / `data` / `stats` / `inventory` acting for that
  player with the call grant (`backend.request(...)` for any trusted-server route). `BackendClient` takes only `fg_` or
  `sk_`, https only (http for this machine), and follows no redirect. `sk_` goes only to the `backendUrl` you give or
  to PurrNet's backend, never to the address a call's `context` names (only an `fg_` grant takes that); with `sk_` on a studio's own server,
  `callFunction(name, args, { playerId })` calls a servers function and `sendEvent(name, data, { playerId })` sends a
  custom event (`custom.<name>`, data a JSON object of at most 4 KB; answers `{ id, type }`).
  `FunctionContext.forTest(playerId, { backend })` for tests.
- **Rules** (events and rules): when something happens (`stat.changed`, `inventory.changed`, `payment.paid`,
  `payment.refunded`, `trade.done`, `friend.added`, `player.deleted`, or a game server's `custom.<name>`) and a rule's
  conditions hold, the backend calls a `"servers"`/`"any"` function about it, as the server, for the event's player
  with a grant (none for `player.deleted` or an event about nobody). `ctx.event` is `{ id, type, at, playerId, entity,
  source, data }` and `ctx.rule` names the rule; both null for every other call. Delivery is at least once: key a
  change on `ctx.event.id`. What the function writes with its grant sets off no rules. `FunctionContext.forTest(null,
  { event: { type: "stat.changed", playerId, data: { stat: "kills", value: 100 } }, rule: "slayerBadge" })` builds
  such a call for a test.
- **Typed calls for the game** (stubs, C# for Unity): `npm run stubs -- <Unity project>/Assets/PurrFunctions/PurrFunctionStubs.cs`
  writes the same file PurrNet.Functions writes for C# functions (`PurrServices.functions.ClaimDailyRewardAsync()`,
  `server.Functions.RewardMatchAsync(args, playerId)`). TypeScript types cannot become C# ones, so a function names
  its C# types if it wants them typed: `csharp: { args: "MyGame.ClaimArgs", result: "MyGame.DailyRewardResult" }`
  (checked to be a type name and nothing else); left out, `object`. Output checked to compile against PurrServices'
  clients on 2026-11-23 (scratch build in the C# template).
- **Deploying**: `node src/main.ts --purr-manifest <file>` writes the function list; the workflow passes that as the
  Action's `manifest-command`.

Tests: `npm test` in `functions/` (the backend's signature vector, a real local endpoint) and in `template/`
(`npm install` in `functions/` and `npm run build` there first: the template uses the built package). End to end
against the real backend server passed on 2026-11-23 (scratch script, not kept). In PurrNet Backend,
`PURR_DEMO_FUNCTIONS=ts npm run demo` runs this template instead of the C# one.
