// PurrNet Backend's trusted-server routes (`/api/server/...`) from a function: with the call grant (`fg_...`) for the
// one player who called, or with the project's secret key (`sk_...`) kept on the studio's own host for anyone else.
// The same answers PurrServices' PlayerServerClient reads; the README of PurrNet Backend lists the routes and bodies.

/** What the backend answered: the JSON on success, or the rule that refused it (`code`, README "Error codes"). */
export type BackendResult<T> =
  | { ok: true; status: number; data: T }
  | { ok: false; status: number; code: string; error: string; detail: Record<string, unknown> };

/** PurrNet's backend: where a client with neither `backendUrl` nor `context` goes. */
export const DEFAULT_BACKEND_URL = "https://backend.purrnet.dev";

export interface BackendClientOptions {
  /**
   * https (plain http only for this machine). Left out: PurrNet's backend (`DEFAULT_BACKEND_URL`), or for a call
   * grant (`fg_...`) the `context`'s backend. With the secret key (`sk_...`) on a self-hosted backend, always give it:
   * the secret key never goes to the address a call names.
   */
  backendUrl?: string;
  /**
   * The function call this client is made in (`ctx`): its scope, unless `scope` says otherwise, and for a call grant
   * its backend's address, unless `backendUrl` does. A grant's context whose backend sent no address of its own is
   * refused rather than sent elsewhere. The secret key takes only the scope from it.
   */
  context?: { readonly backendUrl: string | null; readonly scope: string };
  /** `fg_...` (one call's grant) or `sk_...` (the project's secret key). Never a public or admin key. */
  credential: string;
  /** The scope to act in: a function's own call's (`ctx.scope`, the default with `context`). */
  scope?: string;
  /** For tests: what makes the requests. */
  fetch?: typeof fetch;
  /** How long one request may take. */
  timeoutMs?: number;
}

export type DataEntry<T = unknown> = { key: string; value: T; version: number; updatedAt: string; visibility: "owner" | "public" };
export type DataOperation =
  | { op: "set"; key: string; value: unknown; ifVersion?: number; visibility?: "owner" | "public" }
  | { op: "delete"; key: string; ifVersion?: number };
export type InventoryOperation =
  | { op: "grant" | "consume" | "purchase"; item: string; amount: number; data?: unknown }
  | { op: "revoke"; item: string }
  | { op: "consume"; item: string; instances: string[] }
  | { op: "update"; instance: string; data?: unknown; bound?: boolean; ifVersion?: number };

/** A custom event's name (sent as `custom.<name>`): like a function's. */
const EVENT_NAME_RE = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;

/**
 * The codes PurrNet Backend answers only when it did nothing because it was busy (its README, "Error codes"): too many
 * requests for a player or project at once, no database connection free, file transfers or large answers in flight at
 * their limit. Never a rate limit or a failure: those may not be safe, or not worth it now.
 */
const BUSY_CODES = new Set([
  "too_many_concurrent_requests",
  "database_busy",
  "project_requests_busy",
  "too_many_file_transfers",
  "project_file_transfers_busy",
  "file_transfers_busy",
  "too_many_large_answers",
  "project_large_answers_busy",
  "large_answers_busy",
]);
const BUSY_RETRIES = 3;
const MAX_BUSY_WAIT_SECONDS = 5;

function isLoopback(host: string): boolean {
  return host === "localhost" || host === "127.0.0.1" || host === "[::1]";
}

export class BackendClient {
  readonly #base: string;
  readonly #credential: string;
  readonly #scope: string;
  readonly #fetch: typeof fetch;
  readonly #timeoutMs: number;

  constructor(options: BackendClientOptions) {
    const credential = options.credential?.trim() ?? "";
    // A public key acts as a game, an admin key changes configuration: neither belongs in a function.
    if (!credential.startsWith("fg_") && !credential.startsWith("sk_")) {
      throw new Error("A call grant (fg_...) or the project's secret key (sk_...) is required");
    }
    let backendUrl = options.backendUrl;
    // The context's address came with the call, so whoever sent the call chose it. A call grant is for that call's
    // backend alone and may go there. The secret key outlives every call: it goes only to the address the studio set
    // (`backendUrl`) or to PurrNet's backend, never to one a call names.
    if (!backendUrl && options.context && credential.startsWith("fg_")) {
      if (!options.context.backendUrl) {
        throw new Error("The backend sent no address of its own (PURR_BACKEND_PUBLIC_URL is not set there): give backendUrl");
      }
      backendUrl = options.context.backendUrl;
    }
    const url = new URL(backendUrl || DEFAULT_BACKEND_URL);
    if (url.protocol !== "https:" && !(url.protocol === "http:" && isLoopback(url.hostname))) {
      throw new Error("An https backend URL is required (plain http only for this machine)");
    }
    const scope = (options.scope ?? options.context?.scope)?.trim();
    if (!scope) throw new Error("A scope is required (or a context to take it from)");
    this.#base = url.toString().replace(/\/+$/, "");
    this.#credential = credential;
    this.#scope = scope;
    // Called as a plain function: Cloudflare Workers refuse fetch with any other `this` ("Illegal invocation").
    this.#fetch = options.fetch ?? ((input, init) => fetch(input, init));
    this.#timeoutMs = options.timeoutMs ?? 10_000;
  }

  /**
   * Any trusted-server route, e.g. `request("GET", "/api/server/leaderboards/kills")`. An answer the backend gives only
   * when it did nothing because it was busy (`BUSY_CODES`) is sent again after the wait it asks for, up to
   * `BUSY_RETRIES` times, so a write is safe to resend; any other answer, a rate limit included, is the caller's.
   */
  async request<T = unknown>(method: "GET" | "PUT" | "POST" | "DELETE", path: string, body?: unknown): Promise<BackendResult<T>> {
    if (!path.startsWith("/api/")) throw new Error("A backend path starts with /api/");
    for (let attempt = 0; ; attempt++) {
      const { result, retryAfter } = await this.#send<T>(method, path, body);
      if (result.ok || attempt >= BUSY_RETRIES || !BUSY_CODES.has(result.code)) return result;
      // What the backend asked for (1 s), at most MAX_BUSY_WAIT_SECONDS, spread a little so one burst does not all
      // come back in the same instant.
      const seconds = Math.min(Math.max(retryAfter ?? 1, 0), MAX_BUSY_WAIT_SECONDS);
      if (seconds > 0) await new Promise((resolve) => setTimeout(resolve, seconds * 1000 * (1 + Math.random() * 0.5)));
    }
  }

  async #send<T>(method: string, path: string, body: unknown): Promise<{ result: BackendResult<T>; retryAfter: number | null }> {
    const headers: Record<string, string> = { authorization: `Bearer ${this.#credential}`, "x-purr-scope": this.#scope };
    if (body !== undefined) headers["content-type"] = "application/json";
    const response = await this.#fetch(this.#base + path, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      // Not followed: the credential would go along to wherever a redirect points. A 3xx answer is then a failure
      // (http_3xx). "manual", not "error": Cloudflare Workers refuse "error".
      redirect: "manual",
      signal: AbortSignal.timeout(this.#timeoutMs),
    });
    const text = await response.text();
    let json: unknown = null;
    try {
      json = text ? JSON.parse(text) : null;
    } catch {
      // Not JSON: the status says enough.
    }
    if (response.ok) return { result: { ok: true, status: response.status, data: json as T }, retryAfter: null };
    const { error, code, ...detail } = (json && typeof json === "object" ? json : {}) as Record<string, unknown>;
    const retryHeader = response.headers.get("retry-after");
    const retryAfter = retryHeader !== null && /^\d{1,6}$/.test(retryHeader.trim()) ? Number(retryHeader.trim()) : null;
    return {
      result: {
        ok: false,
        status: response.status,
        code: typeof code === "string" ? code : `http_${response.status}`,
        error: typeof error === "string" ? error : `HTTP ${response.status}`,
        detail,
      },
      retryAfter,
    };
  }

  /**
   * A game server calling one of the project's functions (`POST /api/server/functions/<name>`): only with the secret
   * key, only functions whose `callers` are `servers` or `any`. `playerId` names the player it is for (the function
   * then acts for them with a grant), or none. Answers `{ result }`; the studio's refusal is code `function_error` with
   * `detail.functionError`.
   */
  callFunction<T = unknown>(name: string, args: unknown = null, options: { playerId?: string } = {}): Promise<BackendResult<{ result: T }>> {
    if (!this.#credential.startsWith("sk_")) throw new Error("Only the project's secret key (sk_...) calls functions as a server; a call grant never does");
    const body: Record<string, unknown> = { args };
    if (options.playerId !== undefined) body.playerId = options.playerId;
    return this.request<{ result: T }>("POST", `/api/server/functions/${encodeURIComponent(name)}`, body);
  }

  /**
   * A game server's own event, `custom.<name>` (`POST /api/server/events`): only with the secret key. A rule waiting for
   * it calls one of the scope's functions about it (as the server, for `playerId`; leave it out for an event about
   * nobody). `data` is a JSON object of at most 4 KB whose top-level fields a rule's conditions read. Answers 202
   * `{ id, type }` whether or not a rule wants it; `id` is what the function sees as `ctx.event.id`. Refusals:
   * `invalid_event`, `event_too_large`, `invalid_player_id`, `rate_limited`.
   */
  sendEvent(name: string, data: Record<string, unknown> | null = null, options: { playerId?: string } = {}): Promise<BackendResult<{ id: string; type: string }>> {
    if (!this.#credential.startsWith("sk_")) throw new Error("Only the project's secret key (sk_...) sends events; a call grant never does");
    if (typeof name !== "string" || !EVENT_NAME_RE.test(name)) {
      throw new Error("An event's name is the part after custom.: a letter, then letters, digits and _, 64 at most");
    }
    const body: Record<string, unknown> = { name };
    if (options.playerId !== undefined) body.playerId = options.playerId;
    if (data !== null && data !== undefined) body.data = data;
    return this.request<{ id: string; type: string }>("POST", "/api/server/events", body);
  }

  /** One player's data, stats and inventory. With a call grant, only the caller's id is accepted by the backend. */
  player(playerId: string): PlayerClient {
    return new PlayerClient(this, playerId);
  }
}

export class PlayerClient {
  readonly #backend: BackendClient;
  readonly #path: string;

  constructor(backend: BackendClient, playerId: string) {
    if (!playerId) throw new Error("A player id is required");
    this.#backend = backend;
    this.#path = `/api/server/players/${encodeURIComponent(playerId)}`;
  }

  readonly data = {
    list: () => this.#backend.request<{ entries: DataEntry[] }>("GET", `${this.#path}/data`),
    get: <T = unknown>(key: string) => this.#backend.request<DataEntry<T>>("GET", `${this.#path}/data/${encodeURIComponent(key)}`),
    /** `ifVersion`: written only if the stored version matches (0 = only if new), else 409 `version_conflict`. */
    set: <T = unknown>(key: string, value: T, options: { ifVersion?: number; visibility?: "owner" | "public" } = {}) =>
      this.#backend.request<DataEntry<T>>("PUT", `${this.#path}/data/${encodeURIComponent(key)}`, { value, ...options }),
    delete: (key: string, options: { ifVersion?: number } = {}) =>
      this.#backend.request<unknown>("DELETE", `${this.#path}/data/${encodeURIComponent(key)}${options.ifVersion === undefined ? "" : `?ifVersion=${options.ifVersion}`}`),
    /** Several changes as one: all happen or none does (1-25). */
    batch: (operations: DataOperation[]) => this.#backend.request<{ results: unknown[] }>("POST", `${this.#path}/data`, { operations }),
  };

  readonly stats = {
    get: () => this.#backend.request<{ stats: unknown[] }>("GET", `${this.#path}/stats`),
    update: (updates: { name: string; value: number }[]) => this.#backend.request<{ stats: unknown[] }>("POST", `${this.#path}/stats`, { updates }),
  };

  readonly inventory = {
    get: () => this.#backend.request<{ items: unknown[] }>("GET", `${this.#path}/inventory`),
    /** Grants, consumes, revokes and instance updates, all or none (1-25). */
    apply: (operations: InventoryOperation[]) => this.#backend.request<{ items: unknown[] }>("POST", `${this.#path}/inventory`, { operations }),
  };
}
