// The relay itself, with no storage of its own; server/ runs it over HTTP
// and keeps the mailboxes. It is a set of mailboxes:
//
//   PUT /v1/box/<id>              store the latest message
//   GET /v1/box/<id>?since=<ts>   200 with it if newer than ts, 204 if not,
//                                 404 if there's none
//
// A mailbox id is a hash of the pairing secret, and its message is encrypted
// with a key derived from that secret, so the relay can't read it or tell
// who it belongs to. Writes are signed with a key also derived from the
// secret; the first write to a mailbox fixes that key, and later writes
// must use it, so nobody without the secret can replace a message. Each
// write must be newer than the one it replaces. Messages expire after
// TTL_SECONDS.
//
// A PUT body is JSON: { key, ts, data, sig }, with key (Ed25519 public key,
// 32 bytes), data and sig (64 bytes) in base64, and ts the message's issue
// time in Unix milliseconds. sig covers
//   UTF-8 "bcrelay1\n<id>\n<ts>\n" followed by the bytes of data.

export const TTL_SECONDS = 7 * 24 * 3600;
export const MAX_BODY = 400 * 1024;

const MAX_DATA = 256 * 1024;
const MAX_FUTURE_MS = 24 * 3600 * 1000;
const BOX = /^\/v1\/box\/([0-9a-f]{64})$/;
const BASE64 = /^[A-Za-z0-9+/]*={0,2}$/;

/// store: { get(id) -> {key, ts, data} | null, put(id, value, ttlSeconds) }
/// The caller must run PUTs to one mailbox one at a time: a PUT reads the
/// mailbox, checks against it, then writes.
export async function handle(request, store, now = Date.now()) {
  const url = new URL(request.url);
  if (url.pathname === '/' || url.pathname === '/v1/health') return text(200, 'BoneCensor relay');

  const m = url.pathname.match(BOX);
  if (!m) return text(404, 'not found');
  const id = m[1];

  if (request.method === 'GET') {
    const since = Number(url.searchParams.get('since') ?? 0);
    const box = await store.get(id);
    if (!box) return text(404, 'no message');
    if (Number.isFinite(since) && box.ts <= since) return new Response(null, { status: 204, headers: NO_STORE });
    return json(200, { ts: box.ts, data: box.data });
  }

  if (request.method === 'PUT') return put(request, store, id, now);
  return text(405, 'use GET or PUT');
}

async function put(request, store, id, now) {
  const length = Number(request.headers.get('content-length') ?? 0);
  if (length > MAX_BODY) return text(413, 'too large');

  let body;
  try {
    const raw = await request.text();
    if (raw.length > MAX_BODY) return text(413, 'too large');
    body = JSON.parse(raw);
  } catch {
    return text(400, 'body must be JSON');
  }

  const { key, ts, data, sig } = body ?? {};
  const keyBytes = fromBase64(key);
  const sigBytes = fromBase64(sig);
  const dataBytes = fromBase64(data);
  if (keyBytes?.length !== 32 || sigBytes?.length !== 64 || !dataBytes || dataBytes.length === 0)
    return text(400, 'key, data and sig must be base64: a 32-byte key and a 64-byte signature');
  if (dataBytes.length > MAX_DATA) return text(413, 'message too large');
  if (!Number.isSafeInteger(ts) || ts <= 0 || ts > now + MAX_FUTURE_MS) return text(400, 'bad ts');

  const box = await store.get(id);
  if (box && box.key !== key) return text(403, 'this mailbox belongs to another key');
  if (box && ts <= box.ts) return text(409, 'a newer message is already here');

  if (!(await verify(keyBytes, sigBytes, signedBytes(id, ts, dataBytes)))) return text(403, 'bad signature');

  await store.put(id, { key, ts, data }, TTL_SECONDS);
  return new Response(null, { status: 204, headers: NO_STORE });
}

export function signedBytes(id, ts, dataBytes) {
  const head = new TextEncoder().encode(`bcrelay1\n${id}\n${ts}\n`);
  const all = new Uint8Array(head.length + dataBytes.length);
  all.set(head);
  all.set(dataBytes, head.length);
  return all;
}

async function verify(keyBytes, sigBytes, message) {
  try {
    const k = await crypto.subtle.importKey('raw', keyBytes, { name: 'Ed25519' }, false, ['verify']);
    return await crypto.subtle.verify({ name: 'Ed25519' }, k, sigBytes, message);
  } catch {
    return false;
  }
}

function fromBase64(s) {
  if (typeof s !== 'string' || s.length % 4 !== 0 || !BASE64.test(s)) return null;
  try {
    return Uint8Array.from(atob(s), c => c.charCodeAt(0));
  } catch {
    return null;
  }
}

const NO_STORE = { 'cache-control': 'no-store' };

function text(status, body) {
  return new Response(body, { status, headers: { ...NO_STORE, 'content-type': 'text/plain; charset=utf-8' } });
}

function json(status, body) {
  return new Response(JSON.stringify(body), { status, headers: { ...NO_STORE, 'content-type': 'application/json' } });
}
