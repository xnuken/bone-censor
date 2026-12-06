// The relay as a small server, with mailboxes as files in
// DATA_DIR. See ../README.md. Put it behind a reverse proxy that does TLS
// (Caddy, nginx, ...), and set TRUST_PROXY=1 there so rate limits see the
// player's address rather than the proxy's.
import { createServer } from 'node:http';
import { mkdir, readFile, readdir, rename, unlink, writeFile } from 'node:fs/promises';
import { join } from 'node:path';
import { handle, MAX_BODY } from '../core.js';

const PORT = Number(process.env.PORT ?? 8080);
const DATA_DIR = process.env.DATA_DIR ?? './data';
const TRUST_PROXY = process.env.TRUST_PROXY === '1';

/// Requests a minute from one address. A player checks every 5 seconds by
/// default, and at most every 2.
const RATE_LIMIT = Number(process.env.RATE_LIMIT ?? 60);

await mkdir(DATA_DIR, { recursive: true });

// Ids are 64 hex characters, checked by core.js, so they're safe file names.
const store = {
  async get(id) {
    try {
      const box = JSON.parse(await readFile(join(DATA_DIR, `${id}.json`), 'utf8'));
      return box.expires > Date.now() ? box : null;
    } catch {
      return null;
    }
  },
  async put(id, value, ttl) {
    const file = join(DATA_DIR, `${id}.json`);
    const tmp = `${file}.${process.pid}.tmp`;
    await writeFile(tmp, JSON.stringify({ ...value, expires: Date.now() + ttl * 1000 }));
    await rename(tmp, file);
  },
};

async function sweep() {
  for (const name of await readdir(DATA_DIR).catch(() => [])) {
    if (!name.endsWith('.json')) continue;
    const file = join(DATA_DIR, name);
    try {
      if (JSON.parse(await readFile(file, 'utf8')).expires <= Date.now()) await unlink(file);
    } catch {
      await unlink(file).catch(() => {});
    }
  }
}

setInterval(sweep, 3600 * 1000).unref();
await sweep();

const hits = new Map();
setInterval(() => hits.clear(), 60 * 1000).unref();

function limited(req) {
  const forwarded = TRUST_PROXY ? req.headers['x-forwarded-for']?.split(',')[0].trim() : undefined;
  const ip = forwarded || req.socket.remoteAddress || '?';
  const n = (hits.get(ip) ?? 0) + 1;
  hits.set(ip, n);
  return n > RATE_LIMIT;
}

// Writes to one mailbox run one at a time. core.js reads the mailbox, checks
// the new message against it and then writes, so two overlapping writes
// could otherwise both pass the check and let the older one land last.
const queues = new Map();

function oneAtATime(key, fn) {
  const run = (queues.get(key) ?? Promise.resolve()).then(fn);
  const tail = run.catch(() => {});
  queues.set(key, tail);
  tail.then(() => {
    if (queues.get(key) === tail) queues.delete(key);
  });
  return run;
}

async function readBody(req) {
  const chunks = [];
  let size = 0;
  for await (const chunk of req) {
    size += chunk.length;
    if (size > MAX_BODY) return null;
    chunks.push(chunk);
  }
  return Buffer.concat(chunks);
}

createServer(async (req, res) => {
  try {
    if (limited(req)) {
      res.writeHead(429, { 'content-type': 'text/plain', 'retry-after': '60' }).end('slow down');
      return;
    }

    const body = req.method === 'PUT' ? await readBody(req) : undefined;
    if (body === null) {
      res.writeHead(413, { 'content-type': 'text/plain' }).end('too large');
      return;
    }

    const request = new Request(`http://relay${req.url}`, { method: req.method, headers: req.headers, body });
    const response = req.method === 'PUT'
      ? await oneAtATime(req.url.split('?')[0], () => handle(request, store))
      : await handle(request, store);
    res.writeHead(response.status, Object.fromEntries(response.headers));
    res.end(Buffer.from(await response.arrayBuffer()));
  } catch (err) {
    console.error(err);
    if (!res.headersSent) res.writeHead(500, { 'content-type': 'text/plain' });
    res.end('relay error');
  }
}).listen(PORT, () => console.log(`BoneCensor relay on :${PORT}, mailboxes in ${DATA_DIR}`));
