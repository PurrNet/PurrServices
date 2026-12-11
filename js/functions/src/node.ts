// Node's side of @purrnet/functions: serving the fetch handler on node:http, and writing the manifest for the deploy.
// Bun, Deno and Cloudflare Workers take the handler as it is and need none of this.

import { mkdirSync, writeFileSync } from "node:fs";
import { createServer, type IncomingMessage, type Server } from "node:http";
import path from "node:path";
import { Readable } from "node:stream";
import { manifest, manifestRequested, stubs, type PurrFunction } from "./functions.ts";

/**
 * When the program was started with `--purr-manifest <path>`, writes the function list there and answers true: the
 * program then exits without serving. Call it first thing.
 */
export function writeManifestIfAsked(argv: readonly string[], functions: readonly PurrFunction<any, any>[]): boolean {
  const file = manifestRequested(argv);
  if (file === null) return false;
  writeFileSync(file, JSON.stringify(manifest(functions), null, 2) + "\n", "utf8");
  return true;
}

/**
 * When the program was started with `--purr-stubs <file>` (and optionally `--purr-stubs-namespace <ns>`), writes the
 * game's typed C# calls there (`stubs`) and answers true: point it into the Unity project, e.g.
 * `--purr-stubs ../MyGame/Assets/PurrFunctions/PurrFunctionStubs.cs`.
 */
export function writeStubsIfAsked(argv: readonly string[], functions: readonly PurrFunction<any, any>[]): boolean {
  const value = (flag: string) => {
    const at = argv.indexOf(flag);
    if (at < 0) return undefined;
    const next = argv[at + 1];
    if (!next || next.startsWith("--")) throw new Error(`${flag} needs a value after it`);
    return next;
  };
  const file = value("--purr-stubs");
  if (file === undefined) return false;
  const text = stubs(functions, { namespace: value("--purr-stubs-namespace") });
  mkdirSync(path.dirname(path.resolve(file)), { recursive: true });
  writeFileSync(file, text, "utf8");
  return true;
}

function toRequest(message: IncomingMessage, signal: AbortSignal): Request {
  const headers = new Headers();
  for (const [name, value] of Object.entries(message.headers)) {
    if (Array.isArray(value)) for (const v of value) headers.append(name, v);
    else if (value !== undefined) headers.set(name, value);
  }
  const method = message.method ?? "GET";
  const hasBody = method !== "GET" && method !== "HEAD";
  return new Request(`http://${message.headers.host ?? "localhost"}${message.url ?? "/"}`, {
    method,
    headers,
    body: hasBody ? (Readable.toWeb(message) as ReadableStream<Uint8Array>) : undefined,
    signal,
    // Node's fetch Request needs this for a streamed body.
    ...(hasBody ? { duplex: "half" } : {}),
  } as RequestInit);
}

/** Serves `handler` on `port` (all addresses by default, as a container needs). Resolves once it listens. */
export function serve(handler: (request: Request) => Promise<Response>, options: { port: number; host?: string }): Promise<Server> {
  const server = createServer(async (message, reply) => {
    const aborted = new AbortController();
    reply.on("close", () => {
      if (!reply.writableFinished) aborted.abort();
    });
    try {
      const response = await handler(toRequest(message, aborted.signal));
      reply.writeHead(response.status, Object.fromEntries(response.headers));
      reply.end(Buffer.from(await response.arrayBuffer()));
    } catch (err) {
      console.error("[purrnet-functions] the request could not be answered", err);
      if (!reply.headersSent) reply.writeHead(500);
      reply.end();
    }
  });
  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(options.port, options.host ?? "0.0.0.0", () => resolve(server));
  });
}
