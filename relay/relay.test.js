import { test } from 'node:test';
import assert from 'node:assert/strict';
import { handle, signedBytes } from './core.js';

const ID = 'ab'.repeat(32);
const BASE = 'http://relay/v1/box/';

function memoryStore() {
  const boxes = new Map();
  return { get: async id => boxes.get(id) ?? null, put: async (id, v) => void boxes.set(id, v) };
}

const b64 = bytes => btoa(String.fromCharCode(...new Uint8Array(bytes)));

async function keyPair() {
  const k = await crypto.subtle.generateKey({ name: 'Ed25519' }, true, ['sign', 'verify']);
  return { ...k, raw: b64(await crypto.subtle.exportKey('raw', k.publicKey)) };
}

async function message(k, ts, data = new Uint8Array([1, 2, 3]), id = ID) {
  const sig = await crypto.subtle.sign({ name: 'Ed25519' }, k.privateKey, signedBytes(id, ts, data));
  return JSON.stringify({ key: k.raw, ts, data: b64(data), sig: b64(sig) });
}

const put = (store, body, id = ID) => handle(new Request(BASE + id, { method: 'PUT', body }), store, 10_000);
const get = (store, since = 0) => handle(new Request(`${BASE}${ID}?since=${since}`), store, 10_000);

test('a signed message is stored and read back', async () => {
  const store = memoryStore();
  const k = await keyPair();
  assert.equal((await put(store, await message(k, 1000))).status, 204);

  const res = await get(store);
  assert.equal(res.status, 200);
  assert.deepEqual(await res.json(), { ts: 1000, data: b64([1, 2, 3]) });
  assert.equal((await get(store, 1000)).status, 204);
});

test('an empty mailbox is 404', async () => {
  assert.equal((await get(memoryStore())).status, 404);
});

test('only the first key can write to a mailbox', async () => {
  const store = memoryStore();
  await put(store, await message(await keyPair(), 1000));
  assert.equal((await put(store, await message(await keyPair(), 2000))).status, 403);
});

test('older messages and bad signatures are refused', async () => {
  const store = memoryStore();
  const k = await keyPair();
  await put(store, await message(k, 2000));
  assert.equal((await put(store, await message(k, 1500))).status, 409);

  const forged = JSON.parse(await message(k, 3000));
  forged.data = b64([9, 9, 9]);
  assert.equal((await put(store, JSON.stringify(forged))).status, 403);

  // Signed for another mailbox.
  assert.equal((await put(store, await message(k, 4000, undefined, 'cd'.repeat(32)))).status, 403);
});

test('bad ids, bodies and far-future times are refused', async () => {
  const store = memoryStore();
  const k = await keyPair();
  assert.equal((await handle(new Request('http://relay/v1/box/nothex'), store)).status, 404);
  assert.equal((await put(store, 'not json')).status, 400);
  assert.equal((await put(store, await message(k, 10_000 + 2 * 24 * 3600 * 1000))).status, 400);
});
