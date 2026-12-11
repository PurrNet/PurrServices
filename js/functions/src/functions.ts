// Cloud code functions for PurrNet Backend in TypeScript or JavaScript: the same protocol as PurrNet.Functions (C#).
// The backend signs a POST to the studio's endpoint with the caller's id from sign-in, the arguments and a call grant;
// the endpoint answers `{"result": ...}` or `{"error": "<code>"}`. docs/CLOUD_CODE_DESIGN.md in PurrNet Backend.

import { BackendClient, type PlayerClient } from "./backend.ts";
import { readKeys, SIGNATURE_HEADER, TOLERANCE_SECONDS, verifySignature } from "./signature.ts";

const NAME_RE = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;
const CODE_RE = /^[a-z][a-z0-9_]{0,63}$/;
/** A C# type as source: names, dots, generics, arrays, nullable, global::. No ;, braces, slashes or quotes. */
const CSHARP_TYPE_RE = /^(global::)?[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*(<[A-Za-z0-9_.:, <>\[\]?]+>)?(\[\])*\??$/;
const PING = "_ping";
const MAX_FUNCTIONS = 100;
const MAX_CALL_IDS = 100_000;

/** The bounds the deploy sets in the backend's registry; left out, the backend's defaults apply. */
export interface FunctionLimits {
  /** How long the backend waits for the answer (100 to 15000 ms). Default 5000. */
  timeoutMs?: number;
  /** The largest arguments a game may send, as JSON bytes (2 to 65536). Default 16384. */
  argsMaxBytes?: number;
  /** The largest result, as JSON bytes (2 to 262144). Default 65536. */
  resultMaxBytes?: number;
  /** How often one player may call it per minute (1 to 600). Default 60. */
  callsPerPlayerPerMinute?: number;
}

/**
 * Who may call a function: `players` (the default) from the game, `servers` only from the project's game servers with
 * the secret key (what a player must never trigger, such as rewards for a match result), or `any`. To anyone else the
 * backend says the function is not there, and this endpoint refuses such a call too.
 */
export type FunctionCallers = "players" | "servers" | "any";
const CALLERS: readonly FunctionCallers[] = ["players", "servers", "any"];

/** Who called this time: a signed-in player for themself, or a game server for the player it named or for none. */
export type FunctionCaller = "player" | "server";

/**
 * The C# types the game's stubs use for this function (`--purr-stubs`), as C# source: types the Unity project has,
 * e.g. `{ args: "MyGame.Shared.ClaimArgs", result: "MyGame.Shared.DailyRewardResult" }`. Left out: `object`.
 */
export interface CSharpTypes {
  args?: string;
  result?: string;
}

export interface FunctionOptions<Args> extends FunctionLimits {
  /** Who may call it. Default `players`. */
  callers?: FunctionCallers;
  /** The C# types of its arguments and result, for the game's typed stubs. */
  csharp?: CSharpTypes;
  /**
   * Checks and shapes the call's arguments (a game sent them: never trust their shape). Throw, or answer
   * `undefined`, to refuse the call as `invalid_args`. Works with any validator: `(raw) => schema.parse(raw)`.
   * Left out, the function gets them as they came (`unknown`).
   */
  parseArgs?: (raw: unknown) => Args;
}

export interface PurrFunction<Args = unknown, Result = unknown> {
  readonly name: string;
  readonly callers: FunctionCallers;
  readonly csharp: Readonly<CSharpTypes>;
  readonly limits: Readonly<FunctionLimits>;
  readonly parseArgs?: (raw: unknown) => Args;
  readonly run: (ctx: FunctionContext, args: Args) => Result | Promise<Result>;
}

/**
 * Refuses a call with a code the game receives as `function_error` with `functionError` = `code`. Nothing else from
 * the function reaches the game: the message is for this host's own logs.
 */
export class FunctionError extends Error {
  readonly code: string;

  /** @param code lower-case letters, digits and _, starting with a letter, 64 at most (e.g. `already_claimed`). */
  constructor(code: string, message?: string) {
    if (typeof code !== "string" || !CODE_RE.test(code)) {
      throw new TypeError("A function error code is lower-case letters, digits and _, starting with a letter, 64 at most");
    }
    super(message ?? code);
    this.name = "FunctionError";
    this.code = code;
  }
}

/**
 * What happened, as PurrNet Backend raised it (its stats, inventory, payments, trades, friends, an account deleted) or a
 * game server sent it (`custom.<name>`): handed to the function a rule calls about it, `ctx.event`.
 */
export interface FunctionEvent {
  /** `evt_...`, unique: a delivery may come more than once, so act once per id. */
  readonly id: string;
  /**
   * `stat.changed`, `inventory.changed`, `payment.paid`, `payment.refunded`, `trade.done`, `friend.added`,
   * `player.deleted`, or a game server's `custom.<name>`.
   */
  readonly type: string;
  /** When it was raised (ISO 8601, UTC). */
  readonly at: string;
  /** The player it is about, or null for an event about nobody. */
  readonly playerId: string | null;
  /** The player's entity it is about (stats and inventory of a character), or null for the player's own. */
  readonly entity: { readonly type: string; readonly id: string } | null;
  /** Who caused it: `player`, `server`, `backend` (payments) or `test` (the dashboard's Test). */
  readonly source: string;
  /** The type's fields (`stat.changed`: `stat`, `previous`, `value`, `period`; a custom event: what the server sent). */
  readonly data: Readonly<Record<string, unknown>>;
}

/** The `event` of a rule's call, or null when there is none; undefined when it is there but not an event's shape. */
function readEvent(value: unknown): FunctionEvent | null | undefined {
  if (value === undefined || value === null) return null;
  if (typeof value !== "object" || Array.isArray(value)) return undefined;
  const e = value as Record<string, unknown>;
  const id = str(e.id);
  const type = str(e.type);
  const at = str(e.at);
  if (!id || !type || !at) return undefined;
  const en = e.entity && typeof e.entity === "object" && !Array.isArray(e.entity) ? (e.entity as Record<string, unknown>) : null;
  const data = e.data && typeof e.data === "object" && !Array.isArray(e.data) ? (e.data as Record<string, unknown>) : {};
  return Object.freeze({
    id,
    type,
    at,
    playerId: str(e.playerId),
    entity: en ? Object.freeze({ type: str(en.type) ?? "", id: str(en.id) ?? "" }) : null,
    source: str(e.source) ?? "",
    data,
  });
}

/** One call of a function: who called it (from the backend's sign-in, never from the game) and how to act for them. */
export class FunctionContext {
  readonly functionName: string;
  /** This call's id (`call_...`). A game may call again after a timeout: key a change on it when twice would be wrong. */
  readonly callId: string;
  /** Who called. Only what the function's `callers` allow arrives. */
  readonly caller: FunctionCaller;
  readonly projectId: string;
  /** The scope the game called in (`production`, `editor`, ...). */
  readonly scope: string;
  /**
   * The player the call is for, as the backend's sign-in knows them (`steam:7656...`): the player who called, or the one
   * a game server named. Null when a server called for no player.
   */
  readonly playerId: string | null;
  /**
   * The schedule that ran this call (the backend's scheduled functions: `caller` is then "server", for no player), or
   * null for a call from a game or a game server.
   */
  readonly schedule: string | null;
  /**
   * The event a rule called this function about (the backend's events and rules: `caller` is then "server", and
   * `playerId` the event's player), or null for any other call. At least once: a function that must act once per event
   * keys it on `event.id`.
   */
  readonly event: FunctionEvent | null;
  /** The name of the rule that made this call, or null when no rule did (see `event`). */
  readonly rule: string | null;
  /** Where the backend is; null when it sent no address of its own (then `backend` is unavailable). */
  readonly backendUrl: string | null;
  /** Aborted when the game's request ends (the backend's timeout, or the connection closing). */
  readonly signal: AbortSignal;
  readonly #grant: string | null;
  #backend: BackendClient | null;

  constructor(init: {
    functionName: string;
    callId: string;
    caller: FunctionCaller;
    projectId: string;
    scope: string;
    playerId: string | null;
    schedule?: string | null;
    event?: FunctionEvent | null;
    rule?: string | null;
    backendUrl: string | null;
    grant: string | null;
    signal?: AbortSignal;
    backend?: BackendClient | null;
  }) {
    this.functionName = init.functionName;
    this.callId = init.callId;
    this.caller = init.caller;
    this.projectId = init.projectId;
    this.scope = init.scope;
    this.playerId = init.playerId;
    this.schedule = init.schedule ?? null;
    this.event = init.event ?? null;
    this.rule = this.event ? init.rule ?? null : null;
    this.backendUrl = init.backendUrl;
    this.signal = init.signal ?? new AbortController().signal;
    this.#grant = init.grant;
    this.#backend = init.backend ?? null;
  }

  /**
   * A context for calling a function directly in a test, as `playerId`. `backend` is what `backend` answers (a client
   * against a local backend, or one over a fake fetch); left out, using `backend` throws. `schedule`: as a scheduled run
   * (the caller is then a server, for no player). `event`: as a rule's call about that event (`type` and `data` at
   * least; the rest is made up, `source` "test"), from the rule `rule` ("test" when left out): the caller is then a
   * server, for the event's player.
   */
  static forTest(
    playerId: string | null,
    options: {
      backend?: BackendClient;
      scope?: string;
      functionName?: string;
      caller?: FunctionCaller;
      schedule?: string;
      event?: Partial<FunctionEvent> & { type: string };
      rule?: string;
    } = {}
  ): FunctionContext {
    const scheduled = !!options.schedule;
    const event: FunctionEvent | null =
      !scheduled && options.event
        ? Object.freeze({
            id: options.event.id ?? `evt_test_${crypto.randomUUID().replaceAll("-", "")}`,
            type: options.event.type,
            at: options.event.at ?? new Date().toISOString(),
            playerId: options.event.playerId ?? null,
            entity: options.event.entity ?? null,
            source: options.event.source ?? "test",
            data: options.event.data ?? {},
          })
        : null;
    return new FunctionContext({
      functionName: options.functionName ?? "test",
      callId: `call_test_${crypto.randomUUID().replaceAll("-", "")}`,
      caller: scheduled || event ? "server" : options.caller ?? "player",
      projectId: "test-project",
      scope: options.scope ?? "editor",
      playerId: scheduled ? null : event ? event.playerId : playerId,
      schedule: options.schedule ?? null,
      event,
      rule: event ? options.rule ?? "test" : null,
      backendUrl: null,
      grant: null,
      backend: options.backend ?? null,
    });
  }

  /**
   * PurrNet Backend acting for `playerId` with the call grant: that player's data, files, stats, inventory, entities,
   * friends and passes (`backend.request` for any trusted-server route). Another player is refused by the backend;
   * for that, keep the project's secret key on this host and make your own `BackendClient`.
   */
  get backend(): BackendClient {
    if (this.#backend) return this.#backend;
    if (!this.playerId) {
      throw new Error("This call is for no player (a game server called it without one), so it has no grant: keep the project's secret key on this host and make your own BackendClient");
    }
    if (!this.backendUrl || !this.#grant) {
      throw new Error("The backend sent no address of its own (PURR_BACKEND_PUBLIC_URL is not set there), so this call cannot reach it");
    }
    return (this.#backend = new BackendClient({ backendUrl: this.backendUrl, credential: this.#grant, scope: this.scope }));
  }

  get #player(): PlayerClient {
    const backend = this.backend;
    return backend.player(this.playerId as string);
  }

  /** The player's saved values. */
  get data(): PlayerClient["data"] {
    return this.#player.data;
  }

  /** The player's stats. */
  get stats(): PlayerClient["stats"] {
    return this.#player.stats;
  }

  /** The player's inventory. */
  get inventory(): PlayerClient["inventory"] {
    return this.#player.inventory;
  }
}

function checkLimit(name: string, field: keyof FunctionLimits, value: number | undefined, min: number, max: number): void {
  if (value === undefined) return;
  if (!Number.isInteger(value) || value < min || value > max) {
    throw new RangeError(`Function "${name}": ${field} is ${value}; it must be a whole number from ${min} to ${max}`);
  }
}

/**
 * A function games call by `name` (1-64 letters, digits and _, starting with a letter). `run` gets the call's context
 * and its arguments and answers its result (any JSON value, or a promise of one). Throw `FunctionError` to refuse a call
 * with a code the game sees.
 *
 *   export const claimDailyReward = defineFunction("claimDailyReward", async (ctx) => { ... }, { timeoutMs: 3000 });
 */
export function defineFunction<Args = unknown, Result = unknown>(
  name: string,
  run: (ctx: FunctionContext, args: Args) => Result | Promise<Result>,
  options: FunctionOptions<Args> = {}
): PurrFunction<Args, Result> {
  if (typeof name !== "string" || !NAME_RE.test(name)) {
    throw new TypeError(`"${name}" is not a function name (a letter, then letters, digits and _, 64 at most)`);
  }
  if (typeof run !== "function") throw new TypeError(`Function "${name}" needs a function to run`);
  const { parseArgs, callers = "players", csharp = {}, ...limits } = options;
  if (!CALLERS.includes(callers)) throw new TypeError(`Function "${name}": callers is "${callers}", not one of ${CALLERS.join(", ")}`);
  for (const [field, type] of Object.entries(csharp)) {
    if (field !== "args" && field !== "result") throw new TypeError(`Function "${name}": csharp has args and result, not ${field}`);
    // Written into C# source: a type name and nothing that could end it.
    if (typeof type !== "string" || type.length > 200 || !CSHARP_TYPE_RE.test(type)) {
      throw new TypeError(`Function "${name}": csharp.${field} "${type}" is not a C# type name`);
    }
  }
  for (const field of Object.keys(limits)) {
    if (!["timeoutMs", "argsMaxBytes", "resultMaxBytes", "callsPerPlayerPerMinute"].includes(field)) {
      throw new TypeError(`Function "${name}": unknown option ${field}`);
    }
  }
  checkLimit(name, "timeoutMs", limits.timeoutMs, 100, 15_000);
  checkLimit(name, "argsMaxBytes", limits.argsMaxBytes, 2, 64 * 1024);
  checkLimit(name, "resultMaxBytes", limits.resultMaxBytes, 2, 256 * 1024);
  checkLimit(name, "callsPerPlayerPerMinute", limits.callsPerPlayerPerMinute, 1, 600);
  return Object.freeze({ name, callers, csharp: Object.freeze({ ...csharp }), limits: Object.freeze({ ...limits }), parseArgs, run });
}

/** Checked at start: each name once, at most 100. Sorted by name. */
function checkFunctions(functions: readonly PurrFunction<any, any>[]): PurrFunction<any, any>[] {
  if (!Array.isArray(functions) || functions.length === 0) throw new TypeError("No functions: pass the defineFunction(...) results");
  if (functions.length > MAX_FUNCTIONS) throw new RangeError(`At most ${MAX_FUNCTIONS} functions per endpoint`);
  const seen = new Set<string>();
  for (const fn of functions) {
    if (!fn || typeof fn.run !== "function" || typeof fn.name !== "string") throw new TypeError("Every function must come from defineFunction(...)");
    if (seen.has(fn.name)) throw new Error(`Function "${fn.name}" is defined more than once`);
    seen.add(fn.name);
  }
  return [...functions].sort((a, b) => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0));
}

/**
 * The functions as the backend's registry lists them (`functions` of `PUT /api/admin/functions`): what the deploy
 * Action sends. Bounds left out are left out, so the backend's defaults apply.
 */
export function manifest(functions: readonly PurrFunction<any, any>[]): {
  version: 1;
  functions: ({ name: string; callers?: FunctionCallers } & FunctionLimits)[];
} {
  return {
    version: 1,
    // callers left out for players, the backend's default (so a backend from before callers takes the list too).
    functions: checkFunctions(functions).map((fn) => ({ name: fn.name, ...(fn.callers === "players" ? {} : { callers: fn.callers }), ...fn.limits })),
  };
}

export interface HandlerOptions {
  functions: readonly PurrFunction<any, any>[];
  /**
   * The signing secrets this endpoint accepts, by key id, or the same as text (`fk_one=fks_...,fk_two=fks_...`, two
   * while a key is being replaced). Default: the environment's `PURR_FUNCTION_KEYS`. No key, no start.
   */
  signingKeys?: Record<string, string> | string;
  /** Where the backend calls (POST). Default `/purr`. `GET /health` answers 200 for the host's checks. */
  path?: string;
  /** The largest request body read, in bytes. The backend's own cap on arguments is 64 KiB. */
  maxBodyBytes?: number;
  /** For tests: now, in milliseconds. */
  now?: () => number;
  /** Where a function's failure is logged (never sent to the game). Default: console.error. */
  log?: (message: string, error: unknown) => void;
}

function environmentKeys(): string | undefined {
  return (globalThis as { process?: { env?: Record<string, string | undefined> } }).process?.env?.PURR_FUNCTION_KEYS;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
}

/** The request's body, read up to `max` bytes; null past it. */
async function readBody(request: Request, max: number): Promise<Uint8Array | null> {
  const declared = Number(request.headers.get("content-length"));
  if (Number.isFinite(declared) && declared > max) return null;
  if (!request.body) return new Uint8Array(0);
  const chunks: Uint8Array[] = [];
  let length = 0;
  const reader = request.body.getReader();
  for (;;) {
    const { done, value } = await reader.read();
    if (done) break;
    length += value.length;
    if (length > max) {
      await reader.cancel().catch(() => {});
      return null;
    }
    chunks.push(value);
  }
  const body = new Uint8Array(length);
  let at = 0;
  for (const chunk of chunks) {
    body.set(chunk, at);
    at += chunk.length;
  }
  return body;
}

function str(value: unknown): string | null {
  return typeof value === "string" && value.length > 0 ? value : null;
}

/**
 * The endpoint, as a fetch handler (`(request) => Promise<Response>`): `Bun.serve({ fetch })`, `Deno.serve(handler)`,
 * a Cloudflare Worker's `fetch`, or Node with `serve` from `@purrnet/functions/node`. The backend's signature is
 * checked over the exact bytes received before anything is read, a call id is taken once, and the function named runs
 * for the caller. A thrown FunctionError is the game's `function_error`; anything else thrown is logged here and
 * answered 500, which the game sees only as `function_failed`.
 */
export function createHandler(options: HandlerOptions): (request: Request) => Promise<Response> {
  const keys = typeof options.signingKeys === "object" && options.signingKeys !== null
    ? Object.fromEntries(Object.entries(options.signingKeys).filter(([id, secret]) => id.startsWith("fk_") && typeof secret === "string" && secret.startsWith("fks_")))
    : readKeys(options.signingKeys ?? environmentKeys());
  if (Object.keys(keys).length === 0) {
    throw new Error("No signing key: set PURR_FUNCTION_KEYS (fk_...=fks_...) to the secret PurrNet Backend gave when the key was made");
  }
  const byName = new Map(checkFunctions(options.functions).map((fn) => [fn.name, fn]));
  const path = options.path ?? "/purr";
  const maxBodyBytes = options.maxBodyBytes ?? 256 * 1024;
  const now = options.now ?? Date.now;
  const log = options.log ?? ((message, error) => console.error(message, error));
  // Call ids taken in the last signature window: each is answered once.
  const seen = new Map<string, number>();

  function takeOnce(callId: string, at: number): boolean {
    if (seen.size > MAX_CALL_IDS) for (const [id, until] of seen) if (until < at) seen.delete(id);
    const held = seen.get(callId);
    if (held !== undefined && held >= at) return false;
    // A signature is good for the tolerance either side of now: keep the id twice that long.
    seen.set(callId, at + TOLERANCE_SECONDS * 2 * 1000);
    return true;
  }

  return async (request) => {
    const url = new URL(request.url);
    if (request.method === "GET" && url.pathname === "/health") return new Response("ok");
    if (url.pathname !== path) return new Response(null, { status: 404 });
    if (request.method !== "POST") return new Response(null, { status: 405 });

    const body = await readBody(request, maxBodyBytes);
    if (body === null) return new Response(null, { status: 413 });
    const at = now();
    // Nothing is parsed before the signature checks out: an unsigned request is refused unread.
    if ((await verifySignature(request.headers.get(SIGNATURE_HEADER), body, keys, Math.floor(at / 1000))) === null) {
      return new Response(null, { status: 401 });
    }
    let call: Record<string, unknown>;
    try {
      const parsed: unknown = JSON.parse(new TextDecoder().decode(body));
      if (typeof parsed !== "object" || parsed === null || Array.isArray(parsed)) return new Response(null, { status: 400 });
      call = parsed as Record<string, unknown>;
    } catch {
      return new Response(null, { status: 400 });
    }
    const name = str(call.function);
    const callId = str(call.callId);
    if (!name || !callId) return new Response(null, { status: 400 });
    // A signed request seen before is a replay: the backend sends each call once.
    if (!takeOnce(callId, at)) return new Response(null, { status: 409 });
    if (name === PING) return json({ pong: callId });

    const fn = byName.get(name);
    // The registry names a function this build does not have: deployed out of step.
    if (!fn) return json({ error: "function_not_deployed" });
    // Who called is in the signed body. Missing: a backend from before servers could call, so a player.
    const caller = call.caller === undefined ? "player" : call.caller;
    if (caller !== "player" && caller !== "server") return new Response(null, { status: 400 });
    // The backend already answers "not there" to a caller a function is not for; this is the second lock.
    if (fn.callers !== "any" && fn.callers !== `${caller}s`) return new Response(null, { status: 403 });

    let args: unknown = call.args === undefined ? null : call.args;
    if (fn.parseArgs) {
      try {
        args = fn.parseArgs(args);
      } catch {
        return json({ error: "invalid_args" });
      }
      if (args === undefined) return json({ error: "invalid_args" });
    }
    // Only a server-caller call can come from a rule, as from a schedule; an event that is not one is refused unread.
    const rule = caller === "server" ? str(call.rule) : null;
    const event = rule ? readEvent(call.event) : null;
    if (event === undefined) return new Response(null, { status: 400 });
    const ctx = new FunctionContext({
      functionName: name,
      callId,
      caller,
      projectId: str(call.projectId) ?? "",
      scope: str(call.scope) ?? "",
      playerId: str(call.playerId),
      // Only a server-caller call can come from a schedule; anything else naming one is not believed.
      schedule: caller === "server" ? str(call.schedule) : null,
      event,
      rule,
      backendUrl: str(call.backendUrl),
      grant: str(call.grant),
      signal: request.signal,
    });
    try {
      const result = await fn.run(ctx, args);
      return json({ result: result === undefined ? null : result });
    } catch (err) {
      if (err instanceof FunctionError) return json({ error: err.code });
      // The studio's logs, not the game: the backend passes on only that it failed.
      log(`[purrnet-functions] ${name} failed (call ${callId})`, err);
      return new Response(null, { status: 500 });
    }
  };
}

const NAMESPACE_RE = /^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*$/;

/**
 * The game's typed calls (C#, for Unity): one extension method per function, the same file PurrNet.Functions writes
 * for C# functions. Functions for players extend `IFunctionsClient` (`PurrServices.instance.functions`), functions for
 * servers `IServerFunctionsClient` (`PlayerServerClient.Functions`), `any` both. Argument and result types are the
 * function's `csharp` types, or `object`.
 */
export function stubs(functions: readonly PurrFunction<any, any>[], options: { namespace?: string } = {}): string {
  const ns = options.namespace ?? "PurrNet.Services";
  if (!NAMESPACE_RE.test(ns)) throw new TypeError(`"${ns}" is not a namespace`);
  const player: string[] = [];
  const server: string[] = [];
  const playerNames = new Set<string>();
  const serverNames = new Set<string>();
  const who = { players: "players", servers: "game servers only", any: "players and game servers" } as const;
  for (const fn of checkFunctions(functions)) {
    const method = `${fn.name[0].toUpperCase()}${fn.name.slice(1)}Async`;
    const result = fn.csharp.result ?? "object";
    const argsParam = fn.csharp.args ? `${fn.csharp.args} args, ` : "object args = null, ";
    const summary = `        /// <summary><c>${fn.name}</c>, for ${who[fn.callers]}. A refusal is <see cref="FunctionErrors.FunctionError"/> with its code in <c>errorDetail.functionError</c>.</summary>\n`;
    const returns = `Task<HttpResult<FunctionResult<${result}>>>`;
    const collision = () => new Error(`Two functions would both be ${method} in the stubs ("${fn.name}" and another differing only in its first letter's case): rename one`);
    if (fn.callers !== "servers") {
      if (playerNames.has(method)) throw collision();
      playerNames.add(method);
      player.push(
        summary +
          `        public static ${returns} ${method}(this IFunctionsClient functions, ${argsParam}CancellationToken cancellationToken = default) =>\n` +
          `            functions.CallAsync<${result}>("${fn.name}", args, cancellationToken);\n`
      );
    }
    if (fn.callers !== "players") {
      if (serverNames.has(method)) throw collision();
      serverNames.add(method);
      // Optional arguments cannot come before playerId's default in C#: with no C# type, args stays optional first.
      server.push(
        summary +
          `        public static ${returns} ${method}(this IServerFunctionsClient functions, ${argsParam}string playerId = null, CancellationToken cancellationToken = default) =>\n` +
          `            functions.CallAsync<${result}>("${fn.name}", args, playerId, cancellationToken);\n`
      );
    }
  }
  const cls = (name: string, summary: string, members: string[]) =>
    members.length === 0 ? "" : `    /// <summary>${summary}</summary>\n    public static class ${name}\n    {\n${members.join("\n")}    }\n`;
  const classes = [
    cls("PurrFunctionStubs", "The functions a signed-in player calls: <c>PurrServices.instance.functions</c>.", player),
    cls("PurrServerFunctionStubs", "The functions a game server calls with the secret key: <c>PlayerServerClient.Functions</c>, for the player it names or none.", server),
  ].filter(Boolean);
  return (
    "// <auto-generated>\n" +
    "// Typed calls to this project's cloud code functions, written by @purrnet/functions (--purr-stubs) from its\n" +
    "// defineFunction(...) list. Do not edit: run the functions with --purr-stubs again after changing one.\n" +
    "// </auto-generated>\n" +
    "using System.Threading;\nusing System.Threading.Tasks;\nusing PurrNet.Services;\n\n" +
    `namespace ${ns}\n{\n${classes.join("\n")}}\n`
  );
}

/**
 * For the deploy: when the program was started with `--purr-manifest <path>`, answers the manifest to write there
 * (the deploy Action then sends it). Answers null otherwise. `writeManifestIfAsked` in `@purrnet/functions/node`
 * writes the file.
 */
export function manifestRequested(argv: readonly string[]): string | null {
  const at = argv.indexOf("--purr-manifest");
  if (at < 0) return null;
  const file = argv[at + 1];
  if (!file) throw new Error("--purr-manifest needs a file path after it");
  return file;
}
