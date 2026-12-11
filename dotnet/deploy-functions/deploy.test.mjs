// node --test deploy.test.mjs: the deploy step against a fake GitHub token service and a fake backend on this machine.

import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtempSync, writeFileSync } from "node:fs";
import { createServer } from "node:http";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const SCRIPT = fileURLToPath(new URL("./deploy.mjs", import.meta.url));
const TOKEN = "eyJhbGciOiJSUzI1NiJ9.payload.signature";

async function serve(handler) {
  const seen = [];
  const server = createServer((request, response) => {
    let body = "";
    request.on("data", (chunk) => (body += chunk));
    request.on("end", () => {
      seen.push({ method: request.method, url: request.url, headers: request.headers, body });
      handler(request, response, body);
    });
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  return { url: `http://127.0.0.1:${server.address().port}`, seen, close: () => new Promise((r) => server.close(r)) };
}

function manifest() {
  const dir = mkdtempSync(join(tmpdir(), "purr-deploy-"));
  const file = join(dir, "purr-functions.json");
  writeFileSync(file, JSON.stringify({ version: 1, functions: [{ name: "claimDailyReward", timeoutMs: 5000 }] }));
  return file;
}

/** Runs the script with only these settings. Async: the fake servers in this process keep answering meanwhile. */
function run(env) {
  return new Promise((resolve) => {
    const child = spawn(process.execPath, [SCRIPT], { env: { PATH: process.env.PATH, ...env } });
    let out = "";
    child.stdout.on("data", (c) => (out += c));
    child.stderr.on("data", (c) => (out += c));
    child.on("close", (status) => resolve({ status, out }));
  });
}

test("the deploy asks GitHub for a token for this backend's own address and sends the registry with it, never printing it", async () => {
  const github = await serve((req, res) => res.end(JSON.stringify({ value: TOKEN })));
  const backend = await serve((req, res, body) => {
    res.setHeader("content-type", "application/json");
    res.end(JSON.stringify({ registry: JSON.parse(body) }));
  });
  try {
    const result = await run({
      PURR_BACKEND_URL: backend.url,
      PURR_PROJECT_ID: "p1",
      PURR_SCOPE: "editor",
      PURR_ENDPOINT_URL: "https://my-game-functions.fly.dev/purr",
      PURR_SIGNING_KEY_ID: "fk_AAAAAAAAAAAAAAAA",
      PURR_MANIFEST: manifest(),
      ACTIONS_ID_TOKEN_REQUEST_URL: `${github.url}/token?api-version=2.0`,
      ACTIONS_ID_TOKEN_REQUEST_TOKEN: "runner-request-token",
    });
    assert.equal(result.status, 0, result.out);
    const tokenRequest = github.seen[0];
    // The backend takes only tokens for its own public address, so one sent to another deployment is never reused here.
    assert.equal(new URL(tokenRequest.url, github.url).searchParams.get("audience"), new URL(backend.url).origin);
    assert.equal(tokenRequest.headers.authorization, "bearer runner-request-token");
    const put = backend.seen[0];
    assert.deepEqual([put.method, put.url], ["PUT", "/api/admin/functions"]);
    assert.equal(put.headers.authorization, `Bearer ${TOKEN}`);
    assert.deepEqual([put.headers["x-purr-deploy"], put.headers["x-purr-project"], put.headers["x-purr-scope"]], ["github", "p1", "editor"]);
    assert.deepEqual(JSON.parse(put.body), {
      version: 1,
      endpoint: { url: "https://my-game-functions.fly.dev/purr", signingKeyId: "fk_AAAAAAAAAAAAAAAA" },
      functions: [{ name: "claimDailyReward", timeoutMs: 5000 }],
    });
    assert.ok(result.out.includes(`::add-mask::${TOKEN}`), "the token is masked before anything else is printed");
    assert.equal(result.out.split(TOKEN).length, 2, "and appears nowhere else");
    assert.match(result.out, /Deployed: claimDailyReward/);
  } finally {
    await github.close();
    await backend.close();
  }
});

test("a refusal fails the job with the backend's code and a hint", async () => {
  const github = await serve((req, res) => res.end(JSON.stringify({ value: TOKEN })));
  const backend = await serve((req, res) => {
    res.statusCode = 403;
    res.setHeader("content-type", "application/json");
    res.end(JSON.stringify({ error: "This repository may not deploy", code: "deploy_not_trusted" }));
  });
  try {
    const result = await run({
      PURR_BACKEND_URL: backend.url, PURR_PROJECT_ID: "p1", PURR_ENDPOINT_URL: "https://x.test/purr", PURR_SIGNING_KEY_ID: "fk_AAAAAAAAAAAAAAAA",
      PURR_MANIFEST: manifest(), ACTIONS_ID_TOKEN_REQUEST_URL: `${github.url}/token?x=1`, ACTIONS_ID_TOKEN_REQUEST_TOKEN: "t",
    });
    assert.equal(result.status, 1);
    assert.match(result.out, /::error::PurrNet Backend refused the deploy \(deploy_not_trusted/);
    assert.match(result.out, /deploy trust/);
  } finally {
    await github.close();
    await backend.close();
  }
});

test("without id-token permission, or with a backend that is not https, nothing is sent", async () => {
  const backend = await serve((req, res) => res.end("{}"));
  try {
    const common = { PURR_PROJECT_ID: "p1", PURR_ENDPOINT_URL: "https://x.test/purr", PURR_SIGNING_KEY_ID: "fk_AAAAAAAAAAAAAAAA", PURR_MANIFEST: manifest() };
    const noPermission = await run({ ...common, PURR_BACKEND_URL: backend.url });
    assert.equal(noPermission.status, 1);
    assert.match(noPermission.out, /id-token: write/);
    const plain = await run({ ...common, PURR_BACKEND_URL: "http://backend.purrnet.dev", ACTIONS_ID_TOKEN_REQUEST_URL: "http://127.0.0.1:1/x?y", ACTIONS_ID_TOKEN_REQUEST_TOKEN: "t" });
    assert.equal(plain.status, 1);
    assert.match(plain.out, /must be https/);
    assert.equal(backend.seen.length, 0);
  } finally {
    await backend.close();
  }
});
