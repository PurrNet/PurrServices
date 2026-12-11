// The deploy step of PurrNet's deploy-functions Action: tells PurrNet Backend which functions exist and where they run,
// proving the workflow with GitHub's own OIDC token (no stored key). Node's standard library only.
//
//   PURR_BACKEND_URL      https://backend.purrnet.dev (http only for this machine)
//   PURR_PROJECT_ID       the project's id
//   PURR_SCOPE            production, editor, ...
//   PURR_ENDPOINT_URL     where the functions answer (https)
//   PURR_SIGNING_KEY_ID   fk_... (its secret is in the endpoint's PURR_FUNCTION_KEYS)
//   PURR_MANIFEST         the file `--purr-manifest <file>` wrote (C#: dotnet run; TypeScript/JavaScript: node)
//   ACTIONS_ID_TOKEN_REQUEST_URL, ACTIONS_ID_TOKEN_REQUEST_TOKEN: set by GitHub when the job has `id-token: write`.

import { readFileSync } from "node:fs";

function fail(message) {
  console.log(`::error::${message}`);
  process.exit(1);
}

function setting(name) {
  const value = (process.env[name] ?? "").trim();
  if (!value) fail(`${name} is not set`);
  return value;
}

function isLoopback(host) {
  return host === "localhost" || host === "127.0.0.1" || host === "[::1]";
}

const backend = new URL(setting("PURR_BACKEND_URL"));
if (backend.protocol !== "https:" && !(backend.protocol === "http:" && isLoopback(backend.hostname))) {
  fail("PURR_BACKEND_URL must be https");
}
const projectId = setting("PURR_PROJECT_ID");
if (!/^[A-Za-z0-9-]{1,64}$/.test(projectId)) fail("PURR_PROJECT_ID is not a project id");
const scope = process.env.PURR_SCOPE?.trim() || "production";
const endpointUrl = setting("PURR_ENDPOINT_URL");
const signingKeyId = setting("PURR_SIGNING_KEY_ID");
let manifest;
try {
  manifest = JSON.parse(readFileSync(setting("PURR_MANIFEST"), "utf8"));
} catch {
  fail("The function manifest could not be read: did the manifest command (`--purr-manifest`) run?");
}
if (!Array.isArray(manifest?.functions)) fail("The function manifest has no functions list");

// GitHub's token for this job, minted for PurrNet Backend only.
const requestUrl = process.env.ACTIONS_ID_TOKEN_REQUEST_URL;
const requestToken = process.env.ACTIONS_ID_TOKEN_REQUEST_TOKEN;
if (!requestUrl || !requestToken) {
  fail("No GitHub OIDC token: give the job `permissions: id-token: write` (and contents: read)");
}
const tokenUrl = new URL(requestUrl);
// For this backend only: it takes a token whose audience is its own public address (its origin), so a token sent to
// one deployment (staging, a tunnelled one) is never taken by another.
tokenUrl.searchParams.set("audience", backend.origin);
const tokenAnswer = await fetch(tokenUrl, { headers: { authorization: `bearer ${requestToken}` }, signal: AbortSignal.timeout(15_000) });
if (!tokenAnswer.ok) fail(`GitHub did not give an OIDC token (${tokenAnswer.status})`);
const token = (await tokenAnswer.json())?.value;
if (typeof token !== "string" || !token) fail("GitHub's OIDC answer held no token");
// Never printed, even by mistake.
console.log(`::add-mask::${token}`);

const registry = { version: 1, endpoint: { url: endpointUrl, signingKeyId }, functions: manifest.functions };
console.log(`Deploying ${registry.functions.length} function(s) to project ${projectId}, scope ${scope}: ${registry.functions.map((f) => f.name).join(", ")}`);
const answer = await fetch(new URL("/api/admin/functions", backend), {
  method: "PUT",
  headers: {
    authorization: `Bearer ${token}`,
    "content-type": "application/json",
    "x-purr-deploy": "github",
    "x-purr-project": projectId,
    "x-purr-scope": scope,
  },
  body: JSON.stringify(registry),
  redirect: "error",
  signal: AbortSignal.timeout(30_000),
});
let body = null;
try {
  body = await answer.json();
} catch {
  // Not JSON: the status says enough.
}
if (!answer.ok) {
  const why = body?.code ? `${body.code}: ${body.error ?? ""}` : `HTTP ${answer.status}`;
  const hints = {
    deploy_not_trusted: "Add this repository (with its id) and ref to the project's deploy trust (PUT /api/admin/functions/github, admin key).",
    endpoint_check_failed: "The endpoint did not answer the signed ping: is it deployed, reachable over https, and does its PURR_FUNCTION_KEYS hold this signing key?",
    invalid_functions: "The function list or endpoint is not valid: see the problems above.",
    deploy_endpoint_changed:
      "A deploy keeps the endpoint the project set: set PURR_ENDPOINT_URL's address once on the dashboard (Cloud code > Functions > Endpoint), then deploy.",
    deploy_token_invalid: "The token was not taken: is PURR_BACKEND_URL the backend's public address exactly (its audience)?",
  };
  if (body?.problems) for (const p of body.problems) console.log(`  ${p.path || "/"}: ${p.message}`);
  fail(`PurrNet Backend refused the deploy (${why}).${hints[body?.code] ? " " + hints[body.code] : ""}`);
}
console.log(`Deployed: ${(body?.registry?.functions ?? []).map((f) => f.name).join(", ")}`);
