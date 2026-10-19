// The relay as a Cloudflare Worker. Each mailbox is a Durable Object, so a
// new message is seen everywhere as soon as it's written (Workers KV caches
// reads for a minute at each location). See ../README.md to deploy it.
import { DurableObject } from 'cloudflare:workers';
import { handle } from '../core.js';

const BOX = /^\/v1\/box\/([0-9a-f]{64})$/;

export class Mailbox extends DurableObject {
  async fetch(request) {
    const storage = this.ctx.storage;
    return handle(request, {
      async get() {
        const box = await storage.get('box');
        return box && box.expires > Date.now() ? box : null;
      },
      async put(_id, value, ttl) {
        const expires = Date.now() + ttl * 1000;
        await storage.put('box', { ...value, expires });
        await storage.setAlarm(expires);
      },
    });
  }

  // The message expired.
  async alarm() {
    await this.ctx.storage.deleteAll();
  }
}

export default {
  async fetch(request, env) {
    const m = new URL(request.url).pathname.match(BOX);
    if (!m) return handle(request, null);    // health check and 404s need no mailbox
    return env.MAILBOX.get(env.MAILBOX.idFromName(m[1])).fetch(request);
  },
};
