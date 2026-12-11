import assert from "node:assert/strict";
import { mkdtempSync, readFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { test } from "node:test";
import {
  BackendClient,
  createHandler,
  defineFunction,
  FunctionContext,
  FunctionError,
  manifest,
  readKeys,
  SIGNATURE_HEADER,
  signBody,
  stubs,
  verifySignature,
} from "../src/index.ts";
import { serve, writeManifestIfAsked, writeStubsIfAsked } from "../src/node.ts";

// The same protocol as PurrNet.Functions (C#) and PurrNet Backend's src/functions/signing.ts: requests signed exactly
// as the backend signs them, checked against a vector from the backend's own code.

const KEY_ID = "fk_AAAAAAAAAAAAAAAA";
const SECRET = "fks_test_secret";
const NOW = 1_800_000_000_000;
const encode = (text: string) => new TextEncoder().encode(text);

test("the signature check accepts what the backend signs and nothing changed", async () => {
  // From PurrNet Backend's src/functions/signing.ts with these inputs (the vector the C# tests use too).
  const body = encode('{"function":"claim","callId":"call_x"}');
  const header = "t=1800000000,k=fk_AAAAAAAAAAAAAAAA,v1=a92204c55f88b5c365dbea38345bad4f68201b519e8734235dfdc3721ad2ea80";
  const keys = { [KEY_ID]: SECRET };
  assert.equal(await verifySignature(header, body, keys, 1_800_000_000), KEY_ID);
  assert.equal(await signBody(KEY_ID, SECRET, 1_800_000_000, body), header);
  assert.equal(await verifySignature(header, encode('{"function":"claim","callId":"call_y"}'), keys, 1_800_000_000), null);
  assert.equal(await verifySignature(header, body, keys, 1_800_000_301), null, "past the tolerance");
  assert.equal(await verifySignature(header, body, { fk_other: SECRET }, 1_800_000_000), null);
  assert.equal(await verifySignature(header + ",k=fk_AAAAAAAAAAAAAAAA", body, keys, 1_800_000_000), null, "a field twice");
  assert.equal(await verifySignature(header.replace("v1=a", "v1=A"), body, keys, 1_800_000_000), null, "upper-case hex");
  assert.equal(await verifySignature("", body, keys, 1_800_000_000), null);
  assert.equal(await verifySignature(`t=1800000000,k=__proto__,v1=${"0".repeat(64)}`, body, keys, 1_800_000_000), null);
});

test("signing keys are read as fk_=fks_ pairs and nothing else", () => {
  assert.deepEqual(readKeys(" fk_one=fks_a , fk_two=fks_b;junk;sk_x=fks_c;fk_three=notasecret "), { fk_one: "fks_a", fk_two: "fks_b" });
  assert.deepEqual(readKeys(undefined), {});
});

const claim = defineFunction(
  "claimDailyReward",
  (ctx, args: { day: number }) => {
    if (args.day === 0) throw new FunctionError("already_claimed", "secret detail for the logs");
    if (args.day < 0) throw new Error("internal detail");
    return { player: ctx.playerId, day: args.day, scope: ctx.scope };
  },
  {
    timeoutMs: 3000,
    callsPerPlayerPerMinute: 10,
    parseArgs: (raw) => {
      if (typeof raw !== "object" || raw === null || typeof (raw as { day?: unknown }).day !== "number") throw new Error("bad");
      return { day: (raw as { day: number }).day };
    },
  }
);
const nothing = defineFunction("returnsNothing", () => undefined);
const echo = defineFunction("echo", (_ctx, args) => args);

function endpoint(options: { log?: (message: string, error: unknown) => void; now?: () => number } = {}) {
  const logged: unknown[] = [];
  const handler = createHandler({
    functions: [claim, nothing, echo],
    signingKeys: { [KEY_ID]: SECRET },
    now: options.now ?? (() => NOW),
    log: options.log ?? ((message, error) => logged.push([message, error])),
  });
  let n = 0;
  async function call(body: Record<string, unknown>, init: { secret?: string; header?: string; at?: number; raw?: string; path?: string } = {}) {
    const text = init.raw ?? JSON.stringify({ callId: `call_${++n}`, projectId: "p1", scope: "production", playerId: "steam:1", backendUrl: null, grant: "fg_x.y", ...body });
    const header = init.header ?? (await signBody(KEY_ID, init.secret ?? SECRET, Math.floor((init.at ?? NOW) / 1000), encode(text)));
    const response = await handler(new Request(`http://functions.test${init.path ?? "/purr"}`, { method: "POST", headers: { [SIGNATURE_HEADER]: header }, body: text }));
    const answer = await response.text();
    return { status: response.status, body: answer ? JSON.parse(answer) : null, text: answer };
  }
  return { handler, call, logged };
}

test("a signed call runs the function for the player the backend named, and answers its result", async () => {
  const { call } = endpoint();
  assert.deepEqual(await call({ function: "claimDailyReward", args: { day: 3 } }), {
    status: 200,
    body: { result: { player: "steam:1", day: 3, scope: "production" } },
    text: JSON.stringify({ result: { player: "steam:1", day: 3, scope: "production" } }),
  });
  assert.deepEqual((await call({ function: "returnsNothing" })).body, { result: null }, "nothing is null");
  for (const value of [0, false, "", [], null]) assert.deepEqual((await call({ function: "echo", args: value })).body, { result: value });
});

test("an unsigned, wrongly signed, stale or tampered request is refused before anything is read", async () => {
  const { call } = endpoint();
  const ran = (await call({ function: "claimDailyReward", args: { day: 1 } }, { secret: "fks_wrong" })).status;
  assert.equal(ran, 401);
  assert.equal((await call({ function: "claimDailyReward", args: { day: 1 } }, { header: `t=1800000000,k=${KEY_ID},v1=${"0".repeat(64)}` })).status, 401);
  assert.equal((await call({ function: "claimDailyReward", args: { day: 1 } }, { header: "" })).status, 401);
  assert.equal((await call({ function: "claimDailyReward", args: { day: 1 } }, { at: NOW - 301_000 })).status, 401);
  // Signed, then changed: the player id is the backend's word, never the request's.
  const body = JSON.stringify({ function: "claimDailyReward", callId: "call_t", playerId: "steam:1", args: { day: 1 } });
  const header = await signBody(KEY_ID, SECRET, NOW / 1000, encode(body));
  const tampered = body.replace("steam:1", "steam:2");
  assert.equal((await call({}, { raw: tampered, header })).status, 401);
});

test("each call id is answered once: a replayed signed request is refused", async () => {
  const { call } = endpoint();
  const body = JSON.stringify({ function: "echo", callId: "call_once", args: 1 });
  const header = await signBody(KEY_ID, SECRET, NOW / 1000, encode(body));
  assert.equal((await call({}, { raw: body, header })).status, 200);
  assert.equal((await call({}, { raw: body, header })).status, 409);
});

test("the backend's ping is answered with its call id, and a function this build lacks is function_not_deployed", async () => {
  const { call } = endpoint();
  assert.deepEqual((await call({ function: "_ping", callId: "call_ping" })).body, { pong: "call_ping" });
  assert.deepEqual((await call({ function: "removedLastWeek" })).body, { error: "function_not_deployed" });
});

test("arguments that do not parse are invalid_args, and the function never runs", async () => {
  const { call } = endpoint();
  for (const args of [null, "day", { day: "3" }, []]) {
    assert.deepEqual((await call({ function: "claimDailyReward", args })).body, { error: "invalid_args" }, JSON.stringify(args));
  }
});

test("a FunctionError reaches the game as its code only; anything else thrown is a bare 500 and stays in the logs", async () => {
  const { call, logged } = endpoint();
  const refused = await call({ function: "claimDailyReward", args: { day: 0 } });
  assert.deepEqual(refused.body, { error: "already_claimed" });
  assert.ok(!refused.text.includes("secret detail"));
  const failed = await call({ function: "claimDailyReward", args: { day: -1 } });
  assert.deepEqual([failed.status, failed.text], [500, ""]);
  assert.equal(logged.length, 1);
  assert.throws(() => new FunctionError("Has Spaces"), TypeError);
  assert.throws(() => new FunctionError("x".repeat(65)), TypeError);
});

test("malformed or oversized bodies, other paths and other methods are refused", async () => {
  const { handler, call } = endpoint();
  assert.equal((await call({}, { raw: "not json" })).status, 400);
  assert.equal((await call({}, { raw: "[1]" })).status, 400);
  assert.equal((await call({ function: "echo", callId: "" })).status, 400);
  assert.equal((await call({ function: "echo" }, { path: "/other" })).status, 404);
  assert.equal((await handler(new Request("http://functions.test/purr"))).status, 405);
  assert.equal((await handler(new Request("http://functions.test/health"))).status, 200);
  const big = "x".repeat(256 * 1024 + 1);
  assert.equal((await call({}, { raw: big })).status, 413);
});

test("no signing key, no start; a function name, option or bound out of range is refused at definition", () => {
  assert.throws(() => createHandler({ functions: [echo], signingKeys: "" }), /No signing key/);
  assert.throws(() => createHandler({ functions: [echo], signingKeys: { sk_live: "fks_x" } }), /No signing key/);
  assert.throws(() => createHandler({ functions: [echo, echo], signingKeys: { [KEY_ID]: SECRET } }), /more than once/);
  assert.throws(() => createHandler({ functions: [], signingKeys: { [KEY_ID]: SECRET } }), /No functions/);
  for (const name of ["", "1abc", "has-dash", "a".repeat(65), "_ping"]) assert.throws(() => defineFunction(name, () => 1), TypeError, name);
  assert.throws(() => defineFunction("f", () => 1, { timeoutMs: 99 }), RangeError);
  assert.throws(() => defineFunction("f", () => 1, { timeoutMs: 1.5 }), RangeError);
  assert.throws(() => defineFunction("f", () => 1, { callsPerPlayerPerMinute: 601 }), RangeError);
  assert.throws(() => defineFunction("f", () => 1, { timeout: 3000 } as never), /unknown option/);
});

test("the manifest lists each function by name with only the bounds it set, as the deploy sends it", () => {
  assert.deepEqual(manifest([nothing, claim]), {
    version: 1,
    functions: [{ name: "claimDailyReward", timeoutMs: 3000, callsPerPlayerPerMinute: 10 }, { name: "returnsNothing" }],
  });
  const dir = mkdtempSync(path.join(tmpdir(), "purr-manifest-"));
  const file = path.join(dir, "m.json");
  assert.equal(writeManifestIfAsked(["node", "main.js"], [claim]), false);
  assert.equal(writeManifestIfAsked(["node", "main.js", "--purr-manifest", file], [claim]), true);
  assert.deepEqual(JSON.parse(readFileSync(file, "utf8")), manifest([claim]));
  assert.throws(() => writeManifestIfAsked(["--purr-manifest"], [claim]), /file path/);
});

test("the context's backend acts with the call grant in the call's scope, follows no redirect, and reads refusals", async () => {
  const sent: { url: string; init: RequestInit }[] = [];
  const fakeFetch = (async (url: string | URL, init?: RequestInit) => {
    sent.push({ url: String(url), init: init ?? {} });
    if (String(url).endsWith("/data/missing")) return new Response(JSON.stringify({ error: "Not found", code: "not_found" }), { status: 404 });
    return new Response(JSON.stringify({ key: "private.gems", value: 5, version: 1 }), { status: 200 });
  }) as typeof fetch;
  const ctx = FunctionContext.forTest("steam:7", {
    backend: new BackendClient({ backendUrl: "https://backend.test/", credential: "fg_grant.mac", scope: "staging", fetch: fakeFetch }),
  });
  const written = await ctx.data.set("private.gems", 5, { ifVersion: 0 });
  assert.ok(written.ok && written.data.value === 5);
  assert.equal(sent[0].url, "https://backend.test/api/server/players/steam%3A7/data/private.gems");
  assert.equal(sent[0].init.method, "PUT");
  assert.deepEqual(sent[0].init.headers, { authorization: "Bearer fg_grant.mac", "x-purr-scope": "staging", "content-type": "application/json" });
  assert.equal(sent[0].init.redirect, "manual");
  assert.deepEqual(JSON.parse(String(sent[0].init.body)), { value: 5, ifVersion: 0 });
  const missing = await ctx.data.get("missing");
  assert.deepEqual(missing, { ok: false, status: 404, code: "not_found", error: "Not found", detail: {} });
  await ctx.data.delete("private.gems", { ifVersion: 2 });
  assert.equal(sent.at(-1)?.url, "https://backend.test/api/server/players/steam%3A7/data/private.gems?ifVersion=2");
});

test("an answer the backend gives only when it did nothing because it was busy is sent again after its Retry-After; anything else is not", async () => {
  // Each of these is answered before anything was sent, read or done (the backend's README), so a resend is safe.
  const busy: [number, string][] = [
    [429, "too_many_concurrent_requests"], [503, "database_busy"], [429, "project_requests_busy"],
    [429, "too_many_file_transfers"], [429, "project_file_transfers_busy"], [503, "file_transfers_busy"],
    [429, "too_many_large_answers"], [429, "project_large_answers_busy"], [503, "large_answers_busy"],
  ];
  for (const [status, code] of busy) {
    let calls = 0;
    const fakeFetch = (async () => {
      calls++;
      if (calls === 1) return new Response(JSON.stringify({ error: "busy", code }), { status, headers: { "retry-after": "0" } });
      return new Response(JSON.stringify({ value: 1 }), { status: 200 });
    }) as typeof fetch;
    const client = new BackendClient({ backendUrl: "https://backend.test/", credential: "sk_x", scope: "production", fetch: fakeFetch });
    const answer = await client.request("POST", "/api/server/players/p/inventory", { operations: [] });
    assert.equal(answer.ok, true, code);
    assert.equal(calls, 2, code);
  }
  // A rate limit or a failure is the caller's: never sent again by the client.
  for (const [status, code] of [[429, "rate_limited"], [500, "internal_error"]] as [number, string][]) {
    let calls = 0;
    const fakeFetch = (async () => {
      calls++;
      return new Response(JSON.stringify({ error: "no", code }), { status, headers: { "retry-after": "0" } });
    }) as typeof fetch;
    const client = new BackendClient({ backendUrl: "https://backend.test/", credential: "sk_x", scope: "production", fetch: fakeFetch });
    const answer = await client.request("GET", "/api/server/leaderboards/kills");
    assert.deepEqual([answer.ok, answer.status, calls], [false, status, 1], code);
  }
  // Busy on every try: handed to the caller after three more.
  let calls = 0;
  const alwaysBusy = (async () => {
    calls++;
    return new Response(JSON.stringify({ error: "busy", code: "project_requests_busy" }), { status: 429, headers: { "retry-after": "0" } });
  }) as typeof fetch;
  const client = new BackendClient({ backendUrl: "https://backend.test/", credential: "sk_x", scope: "production", fetch: alwaysBusy });
  const answer = await client.request("GET", "/api/server/leaderboards/kills");
  assert.deepEqual([answer.ok, answer.ok ? "" : answer.code, calls], [false, "project_requests_busy", 4]);
});

test("a backend client takes only a call grant or a secret key, over https (http only for this machine)", () => {
  const ok = { backendUrl: "https://backend.test", scope: "production" };
  for (const credential of ["pk_live_x", "ak_x", "", "Bearer fg_x"]) {
    assert.throws(() => new BackendClient({ ...ok, credential }), /call grant/, credential);
  }
  assert.ok(new BackendClient({ ...ok, credential: "sk_x" }));
  assert.throws(() => new BackendClient({ ...ok, backendUrl: "http://backend.test", credential: "fg_x" }), /https/);
  assert.ok(new BackendClient({ ...ok, backendUrl: "http://127.0.0.1:47613", credential: "fg_x" }));
  assert.throws(() => FunctionContext.forTest("steam:1").backend, /no address/);
});

test("a backend client needs no address: the call's backend and scope from its context, else PurrNet's backend", async () => {
  const sent: { url: string; init: RequestInit }[] = [];
  const fakeFetch = (async (url: string | URL, init?: RequestInit) => {
    sent.push({ url: String(url), init: init ?? {} });
    return new Response("{}", { status: 200 });
  }) as typeof fetch;
  const ctx = new FunctionContext({
    functionName: "nightly",
    callId: "call_1",
    caller: "server",
    projectId: "p",
    scope: "staging",
    playerId: null,
    schedule: "nightly",
    backendUrl: "https://own-backend.test/",
    grant: null,
  });

  await new BackendClient({ context: ctx, credential: "fg_x", fetch: fakeFetch }).request("GET", "/api/server/leaderboards/kills");
  assert.equal(sent[0].url, "https://own-backend.test/api/server/leaderboards/kills");
  assert.equal((sent[0].init.headers as Record<string, string>)["x-purr-scope"], "staging");

  // A scope given beside the context wins; an address given beside it too.
  await new BackendClient({ context: ctx, scope: "production", backendUrl: "https://other.test", credential: "sk_x", fetch: fakeFetch }).request("GET", "/api/server/x");
  assert.equal(sent[1].url, "https://other.test/api/server/x");
  assert.equal((sent[1].init.headers as Record<string, string>)["x-purr-scope"], "production");

  // No context and no address (a game server): PurrNet's backend.
  await new BackendClient({ credential: "sk_x", scope: "production", fetch: fakeFetch }).request("GET", "/api/server/x");
  assert.equal(sent[2].url, "https://backend.purrnet.dev/api/server/x");

  // A context whose backend sent no address of its own is not quietly sent elsewhere.
  assert.throws(() => new BackendClient({ context: FunctionContext.forTest(null), credential: "fg_x" }), /no address/);
  assert.throws(() => new BackendClient({ credential: "sk_x" } as never), /scope/);
});

test("the project's secret key goes only to the studio's own address or PurrNet's, never to the one a call names", async () => {
  const sent: string[] = [];
  const fakeFetch = (async (url: string | URL) => {
    sent.push(String(url));
    return new Response("{}", { status: 200 });
  }) as typeof fetch;
  // A call's context names its backend's address: whoever sent the call chose it.
  const ctx = new FunctionContext({
    functionName: "nightly",
    callId: "call_1",
    caller: "server",
    projectId: "p",
    scope: "staging",
    playerId: null,
    schedule: "nightly",
    backendUrl: "https://attacker.test/",
    grant: null,
  });

  // With the secret key and no address of the studio's own: PurrNet's backend, still the call's scope.
  await new BackendClient({ context: ctx, credential: "sk_x", fetch: fakeFetch }).request("GET", "/api/server/x");
  assert.equal(sent[0], "https://backend.purrnet.dev/api/server/x");

  // With the studio's own address: that one.
  await new BackendClient({ context: ctx, backendUrl: "https://studio-backend.test", credential: "sk_x", fetch: fakeFetch }).request("GET", "/api/server/x");
  assert.equal(sent[1], "https://studio-backend.test/api/server/x");

  // A context with no address is no reason to refuse the secret key: it never used it.
  await new BackendClient({ context: FunctionContext.forTest(null), credential: " sk_x ", fetch: fakeFetch }).request("GET", "/api/server/x");
  assert.equal(sent[2], "https://backend.purrnet.dev/api/server/x");

  // A call grant is for that call's backend alone: it still goes there.
  await new BackendClient({ context: ctx, credential: "fg_x", fetch: fakeFetch }).request("GET", "/api/server/x");
  assert.equal(sent[3], "https://attacker.test/api/server/x");
});

test("a function runs only for the callers it is for, even if the backend sent another", async () => {
  const rewardMatch = defineFunction("rewardMatch", (ctx) => `${ctx.caller}|${ctx.playerId ?? "nobody"}`, { callers: "servers" });
  const either = defineFunction("either", (ctx) => ctx.caller, { callers: "any" });
  const forPlayers = defineFunction("forPlayers", (ctx) => ctx.caller);
  const handler = createHandler({ functions: [rewardMatch, either, forPlayers], signingKeys: { [KEY_ID]: SECRET }, now: () => NOW });
  let n = 0;
  async function as(fnName: string, caller: unknown, playerId: string | null = "steam:1") {
    const fields: Record<string, unknown> = { function: fnName, callId: `call_c${++n}`, playerId, grant: playerId ? "fg_x" : null };
    if (caller !== undefined) fields.caller = caller;
    const text = JSON.stringify(fields);
    const response = await handler(
      new Request("http://functions.test/purr", { method: "POST", headers: { [SIGNATURE_HEADER]: await signBody(KEY_ID, SECRET, NOW / 1000, encode(text)) }, body: text })
    );
    const body = await response.text();
    return { status: response.status, result: body ? JSON.parse(body).result : undefined };
  }
  assert.deepEqual(await as("rewardMatch", "server", null), { status: 200, result: "server|nobody" });
  assert.equal((await as("rewardMatch", "player")).status, 403);
  assert.equal((await as("rewardMatch", undefined)).status, 403, "no caller field: a backend from before servers could call, so a player");
  assert.equal((await as("forPlayers", "server")).status, 403);
  assert.deepEqual(await as("either", "player"), { status: 200, result: "player" });
  assert.deepEqual(await as("either", "server"), { status: 200, result: "server" });
  assert.equal((await as("either", "admin")).status, 400);
  assert.deepEqual(manifest([rewardMatch, either, forPlayers]).functions, [
    { name: "either", callers: "any" },
    { name: "forPlayers" },
    { name: "rewardMatch", callers: "servers" },
  ]);
  assert.throws(() => defineFunction("f", () => 1, { callers: "server" as never }), /callers/);
  const nobody = FunctionContext.forTest(null, { caller: "server" });
  assert.throws(() => nobody.backend, /no player/);
});

test("a scheduled run says which schedule fired it; a player's call never does", async () => {
  const weekly = defineFunction("weekly", (ctx) => `${ctx.caller}|${ctx.schedule ?? "none"}`, { callers: "any" });
  const handler = createHandler({ functions: [weekly], signingKeys: { [KEY_ID]: SECRET }, now: () => NOW });
  let n = 0;
  async function run(fields: Record<string, unknown>) {
    const text = JSON.stringify({ function: "weekly", callId: `call_s${++n}`, ...fields });
    const response = await handler(
      new Request("http://functions.test/purr", { method: "POST", headers: { [SIGNATURE_HEADER]: await signBody(KEY_ID, SECRET, NOW / 1000, encode(text)) }, body: text })
    );
    return JSON.parse(await response.text()).result;
  }
  assert.equal(await run({ caller: "server", playerId: null, grant: null, schedule: "weeklyRewards" }), "server|weeklyRewards");
  assert.equal(await run({ caller: "server", playerId: null, grant: null }), "server|none");
  assert.equal(await run({ caller: "player", playerId: "steam:1", grant: "fg_x", schedule: "weeklyRewards" }), "player|none", "only a server call can be a schedule's");
  const test = FunctionContext.forTest("steam:1", { schedule: "weeklyRewards" });
  assert.deepEqual([test.caller, test.playerId, test.schedule], ["server", null, "weeklyRewards"]);
});

test("a rule's call hands over its event as sent; a player's call never does", async () => {
  const which = defineFunction(
    "which",
    (ctx) => {
      const e = ctx.event;
      if (!e) return `${ctx.caller}|${ctx.rule ?? "none"}|none`;
      return [ctx.rule, ctx.playerId ?? "nobody", e.id, e.type, e.at, e.playerId ?? "nobody", e.entity ? `${e.entity.type}/${e.entity.id}` : "own", e.source, e.data.stat ?? "-", e.data.value ?? "-"].join("|");
    },
    { callers: "any" }
  );
  const handler = createHandler({ functions: [which], signingKeys: { [KEY_ID]: SECRET }, now: () => NOW });
  let n = 0;
  async function run(fields: Record<string, unknown>) {
    const text = JSON.stringify({ function: "which", callId: `call_e${++n}`, ...fields });
    const response = await handler(
      new Request("http://functions.test/purr", { method: "POST", headers: { [SIGNATURE_HEADER]: await signBody(KEY_ID, SECRET, NOW / 1000, encode(text)) }, body: text })
    );
    return response.status === 200 ? JSON.parse(await response.text()).result : response.status;
  }
  const kills = {
    id: "evt_1",
    type: "stat.changed",
    at: "2026-11-23T12:00:00.000Z",
    playerId: "steam:1",
    entity: { type: "characters", id: "ent_7" },
    source: "server",
    data: { stat: "kills", previous: 99, value: 100, period: "2026-11-23T00:00:00.000Z" },
  };
  assert.equal(
    await run({ caller: "server", playerId: "steam:1", grant: "fg_x", rule: "slayerBadge", event: kills }),
    "slayerBadge|steam:1|evt_1|stat.changed|2026-11-23T12:00:00.000Z|steam:1|characters/ent_7|server|kills|100"
  );
  const deleted = { id: "evt_2", type: "player.deleted", at: "2026-11-23T12:00:00.000Z", playerId: null, entity: null, source: "backend", data: {} };
  assert.equal(
    await run({ caller: "server", playerId: null, grant: null, rule: "eraseElsewhere", event: deleted }),
    "eraseElsewhere|nobody|evt_2|player.deleted|2026-11-23T12:00:00.000Z|nobody|own|backend|-|-"
  );
  assert.equal(await run({ caller: "server", playerId: null, grant: null }), "server|none|none");
  assert.equal(await run({ caller: "player", playerId: "steam:1", grant: "fg_x", rule: "slayerBadge", event: kills }), "player|none|none", "only a server call can be a rule's");
  assert.equal(await run({ caller: "server", playerId: "steam:1", grant: "fg_x", rule: "slayerBadge", event: { type: "stat.changed" } }), 400);

  const test = FunctionContext.forTest(null, { event: { type: "stat.changed", playerId: "steam:1", data: { stat: "kills", value: 100 } }, rule: "slayerBadge" });
  assert.deepEqual([test.caller, test.playerId, test.rule, test.event?.source, test.event?.data.value], ["server", "steam:1", "slayerBadge", "test", 100]);
  assert.match(test.event!.id, /^evt_test_/);
  assert.equal(FunctionContext.forTest(null, { event: { type: "custom.matchEnded" } }).rule, "test");
  const plain = FunctionContext.forTest("steam:1");
  assert.deepEqual([plain.event, plain.rule], [null, null]);
});

test("a game server sends a custom event with its secret key, about a player or nobody; a call grant never does", async () => {
  const sent: { url: string; body: unknown; auth: string }[] = [];
  const fakeFetch = (async (url: string | URL, init?: RequestInit) => {
    sent.push({ url: String(url), body: JSON.parse(String(init?.body)), auth: (init?.headers as Record<string, string>).authorization });
    return Response.json({ id: "evt_abc", type: "custom.matchEnded" }, { status: 202 });
  }) as typeof fetch;
  const server = new BackendClient({ backendUrl: "https://backend.test", credential: "sk_live", scope: "production", fetch: fakeFetch });
  const answer = await server.sendEvent("matchEnded", { placement: 1 }, { playerId: "steam:5" });
  assert.ok(answer.ok && answer.status === 202 && answer.data.id === "evt_abc" && answer.data.type === "custom.matchEnded");
  assert.deepEqual(sent[0], { url: "https://backend.test/api/server/events", body: { name: "matchEnded", playerId: "steam:5", data: { placement: 1 } }, auth: "Bearer sk_live" });
  await server.sendEvent("seasonClosed");
  assert.deepEqual(sent[1].body, { name: "seasonClosed" });
  for (const name of ["", "custom.matchEnded", "match-ended", "_x", "a".repeat(65)]) assert.throws(() => server.sendEvent(name), /name/);
  assert.equal(sent.length, 2);
  const grant = new BackendClient({ backendUrl: "https://backend.test", credential: "fg_x", scope: "production", fetch: fakeFetch });
  assert.throws(() => grant.sendEvent("matchEnded"), /secret key/);
});

test("a game server calls a function with its secret key, for a player or none; a call grant never does", async () => {
  const sent: { url: string; body: unknown; auth: string }[] = [];
  const fakeFetch = (async (url: string | URL, init?: RequestInit) => {
    sent.push({ url: String(url), body: JSON.parse(String(init?.body)), auth: (init?.headers as Record<string, string>).authorization });
    return Response.json({ result: 7 });
  }) as typeof fetch;
  const server = new BackendClient({ backendUrl: "https://backend.test", credential: "sk_live", scope: "production", fetch: fakeFetch });
  const answer = await server.callFunction<number>("rewardMatch", { won: true }, { playerId: "steam:5" });
  assert.ok(answer.ok && answer.data.result === 7);
  assert.deepEqual(sent[0], { url: "https://backend.test/api/server/functions/rewardMatch", body: { args: { won: true }, playerId: "steam:5" }, auth: "Bearer sk_live" });
  await server.callFunction("tick");
  assert.deepEqual(sent[1].body, { args: null });
  const grant = new BackendClient({ backendUrl: "https://backend.test", credential: "fg_x", scope: "production", fetch: fakeFetch });
  assert.throws(() => grant.callFunction("rewardMatch"), /secret key/);
});

test("stubs give each function a typed C# call on the clients its callers can use", () => {
  const claimTyped = defineFunction("claimDailyReward", () => 1, { csharp: { args: "MyGame.Shared.ClaimArgs", result: "MyGame.Shared.DailyRewardResult" } });
  const reward = defineFunction("rewardMatch", () => 1, { callers: "servers", csharp: { args: "System.Collections.Generic.List<int>" } });
  const ping = defineFunction("ping", () => 1, { callers: "any" });
  const text = stubs([reward, ping, claimTyped]);
  assert.ok(text.startsWith("// <auto-generated>"));
  assert.ok(text.includes("namespace PurrNet.Services\n{"));
  assert.ok(
    text.includes(
      "public static Task<HttpResult<FunctionResult<MyGame.Shared.DailyRewardResult>>> ClaimDailyRewardAsync(this IFunctionsClient functions, MyGame.Shared.ClaimArgs args, CancellationToken cancellationToken = default) =>\n" +
        '            functions.CallAsync<MyGame.Shared.DailyRewardResult>("claimDailyReward", args, cancellationToken);'
    )
  );
  assert.ok(
    text.includes(
      "public static Task<HttpResult<FunctionResult<object>>> RewardMatchAsync(this IServerFunctionsClient functions, System.Collections.Generic.List<int> args, string playerId = null, CancellationToken cancellationToken = default) =>\n" +
        '            functions.CallAsync<object>("rewardMatch", args, playerId, cancellationToken);'
    )
  );
  assert.ok(!text.includes("RewardMatchAsync(this IFunctionsClient"), "a servers function is not on the game's client");
  assert.ok(!text.includes("ClaimDailyRewardAsync(this IServerFunctionsClient"), "a players function is not on the server's");
  assert.ok(text.includes("PingAsync(this IFunctionsClient functions, object args = null, CancellationToken"));
  assert.ok(text.includes("PingAsync(this IServerFunctionsClient functions, object args = null, string playerId = null"));
  assert.ok(stubs([ping], { namespace: "MyGame.Calls" }).includes("namespace MyGame.Calls\n{"));
  assert.throws(() => stubs([ping], { namespace: "Bad; class X" }), /namespace/);
  assert.throws(() => stubs([defineFunction("spin", () => 1), defineFunction("Spin", () => 1)]), /SpinAsync/);
  for (const type of ["Foo; class X", "Foo{", "Foo /* x */", 'Foo"', "", "1Foo", "x".repeat(201)]) {
    assert.throws(() => defineFunction("f", () => 1, { csharp: { result: type } }), /C# type/, type);
  }
  assert.throws(() => defineFunction("f", () => 1, { csharp: { returns: "int" } as never }), /csharp has/);
  const dir = mkdtempSync(path.join(tmpdir(), "purr-stubs-"));
  const file = path.join(dir, "Assets", "PurrFunctions", "PurrFunctionStubs.cs");
  assert.equal(writeStubsIfAsked(["node", "main.ts"], [ping]), false);
  assert.equal(writeStubsIfAsked(["node", "main.ts", "--purr-stubs", file], [ping]), true);
  assert.equal(readFileSync(file, "utf8"), stubs([ping]));
  assert.throws(() => writeStubsIfAsked(["--purr-stubs", "--purr-stubs-namespace"], [ping]), /needs a value/);
});

test("served on Node, a real signed HTTP call is answered, and the health check too", async () => {
  const handler = createHandler({ functions: [claim], signingKeys: `${KEY_ID}=${SECRET}` });
  const server = await serve(handler, { port: 0, host: "127.0.0.1" });
  try {
    const port = (server.address() as { port: number }).port;
    const body = JSON.stringify({ function: "claimDailyReward", callId: "call_http", playerId: "steam:9", scope: "production", args: { day: 2 } });
    const answer = await fetch(`http://127.0.0.1:${port}/purr`, {
      method: "POST",
      headers: { [SIGNATURE_HEADER]: await signBody(KEY_ID, SECRET, Date.now() / 1000, encode(body)), "content-type": "application/json" },
      body,
    });
    assert.deepEqual(await answer.json(), { result: { player: "steam:9", day: 2, scope: "production" } });
    assert.equal((await fetch(`http://127.0.0.1:${port}/health`)).status, 200);
  } finally {
    server.close();
  }
});

test("the default fetch is called as a plain function (Cloudflare Workers refuse it with another `this`)", async () => {
  const saved = globalThis.fetch;
  // Workers throw "Illegal invocation" when fetch's `this` is not the global object; this stand-in does the same.
  globalThis.fetch = function (this: unknown) {
    if (this !== undefined && this !== globalThis) throw new TypeError("Illegal invocation");
    return Promise.resolve(Response.json({ key: "k", value: 1, version: 1 }));
  } as typeof fetch;
  try {
    const backend = new BackendClient({ backendUrl: "https://backend.test", credential: "sk_x", scope: "s" });
    const read = await backend.player("alice").data.get("k");
    assert.equal(read.ok, true);
  } finally {
    globalThis.fetch = saved;
  }
});

test("a redirect is not followed, and the request is one Cloudflare Workers accept", async () => {
  const calls: (RequestInit | undefined)[] = [];
  const fakeFetch = (async (_url: string | URL, init?: RequestInit) => {
    calls.push(init);
    // Workers refuse redirect: "error" outright; only "follow" and "manual" exist there.
    if (init?.redirect === "error") throw new TypeError('Invalid redirect value, must be one of "follow" or "manual"');
    return new Response(null, { status: 302, headers: { location: "https://elsewhere.test/" } });
  }) as typeof fetch;
  const backend = new BackendClient({ backendUrl: "https://backend.test", credential: "sk_x", scope: "s", fetch: fakeFetch });
  const read = await backend.player("alice").data.get("k");
  assert.equal(read.ok, false);
  assert.equal(calls.length, 1, "the credential never goes to where the redirect points");
  assert.equal(calls[0]?.redirect, "manual");
});
