// The backend's signature on what it sends:
//   PurrNet-Signature: t=<unix seconds>,k=<key id>,v1=<hex HMAC-SHA256 of "<t>.<body>">
// the same as PurrNet Backend's src/functions/signing.ts and PurrNet.Functions' FunctionSignature.cs. Web Crypto only,
// so it runs on Node, Bun, Deno and Cloudflare Workers alike.

export const SIGNATURE_HEADER = "PurrNet-Signature";
export const TOLERANCE_SECONDS = 300;

const DIGITS_RE = /^[0-9]{1,12}$/;
const HEX64_RE = /^[0-9a-f]{64}$/;
const encoder = new TextEncoder();

function hmacKey(secret: string, usage: "sign" | "verify"): Promise<CryptoKey> {
  return crypto.subtle.importKey("raw", encoder.encode(secret), { name: "HMAC", hash: "SHA-256" }, false, [usage]);
}

function signed(t: string, body: Uint8Array): Uint8Array<ArrayBuffer> {
  const prefix = encoder.encode(`${t}.`);
  const data = new Uint8Array(prefix.length + body.length);
  data.set(prefix, 0);
  data.set(body, prefix.length);
  return data;
}

function fromHex(hex: string): Uint8Array<ArrayBuffer> {
  const bytes = new Uint8Array(hex.length / 2);
  for (let i = 0; i < bytes.length; i++) bytes[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  return bytes;
}

function toHex(bytes: ArrayBuffer): string {
  return [...new Uint8Array(bytes)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

/**
 * Whether `header` signs `body` (the exact bytes received) with one of `secrets` (key id to secret), within
 * TOLERANCE_SECONDS of `nowSeconds`. Compared in constant time (Web Crypto's HMAC verify). Answers the key id that
 * signed it, or null.
 */
export async function verifySignature(
  header: string | null | undefined,
  body: Uint8Array,
  secrets: Readonly<Record<string, string>>,
  nowSeconds: number
): Promise<string | null> {
  if (!header) return null;
  const fields = new Map<string, string>();
  for (const part of header.split(",")) {
    const at = part.indexOf("=");
    if (at <= 0) return null;
    const name = part.slice(0, at).trim();
    if (fields.has(name)) return null;
    fields.set(name, part.slice(at + 1).trim());
  }
  const t = fields.get("t");
  const k = fields.get("k");
  const v1 = fields.get("v1");
  if (t === undefined || k === undefined || v1 === undefined) return null;
  if (!DIGITS_RE.test(t) || !HEX64_RE.test(v1)) return null;
  if (Math.abs(nowSeconds - Number(t)) > TOLERANCE_SECONDS) return null;
  const secret = Object.hasOwn(secrets, k) ? secrets[k] : undefined;
  if (!secret) return null;
  const ok = await crypto.subtle.verify("HMAC", await hmacKey(secret, "verify"), fromHex(v1), signed(t, body));
  return ok ? k : null;
}

/** The header value the backend would send: for tests and tools that call an endpoint as the backend does. */
export async function signBody(keyId: string, secret: string, timestamp: number, body: Uint8Array): Promise<string> {
  const t = String(Math.floor(timestamp));
  const mac = await crypto.subtle.sign("HMAC", await hmacKey(secret, "sign"), signed(t, body));
  return `t=${t},k=${keyId},v1=${toHex(mac)}`;
}

/** `fk_one=fks_...,fk_two=fks_...` (also `;` or new lines) as key id to secret; entries not of that shape are skipped. */
export function readKeys(text: string | null | undefined): Record<string, string> {
  const keys: Record<string, string> = {};
  for (const part of (text ?? "").split(/[,;\n]/)) {
    const at = part.indexOf("=");
    if (at <= 0) continue;
    const id = part.slice(0, at).trim();
    const secret = part.slice(at + 1).trim();
    if (id.startsWith("fk_") && secret.startsWith("fks_")) keys[id] = secret;
  }
  return keys;
}
