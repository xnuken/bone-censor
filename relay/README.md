# BoneCensor relay

The server behind **live control**: players' control codes go through it
instead of being pasted, so they arrive by themselves within a few
seconds. It's a set of mailboxes, each holding only the latest message.

BoneCensor doesn't run a public relay. Whoever wants live control runs their
own, usually the controller, and gives its address to the people they
control. Each relay only serves the people who know its address.

What it can see is limited by design:

- A mailbox's id is a hash of the pairing secret in the controller's key
  code, so it isn't linked to either player or to the controller's key.
- Messages are encrypted (ChaCha20-Poly1305) with a key derived from that
  secret. The relay can't read them; inside is an ordinary signed control
  code that the plugin checks the same way as a pasted one.
- Writes are signed with a key derived from the secret. The first write fixes
  a mailbox's key, so nobody without the secret can replace its message, and
  each write must be newer than the last.
- Messages are deleted after 7 days. Nothing else is stored.

Like any server, it does see the IP addresses that connect to it.

The protocol is described at the top of [core.js](core.js), which both
versions below share. `npm test` runs its tests (Node 22 or later).

## Cloudflare Worker

Each mailbox is a Durable Object, so a new message is seen at once from
anywhere. The free plan allows 100,000 requests a day. A player checking
every 5 seconds (the plugin's default) makes 720 an hour while logged in,
so it's enough for a group of 20 or so playing a few hours a day; checking
less often stretches it.

1. Log in to Cloudflare (opens a browser). The first time, Cloudflare also
   asks you to choose a workers.dev subdomain, which becomes part of the
   relay's address; it's under Workers & Pages in the dashboard.

   ```sh
   cd relay/worker
   npx wrangler login
   ```

2. Deploy:

   ```sh
   npx wrangler deploy
   ```

   It prints the Worker's address, like
   `https://bonecensor-relay.<you>.workers.dev`. Opening it in a browser
   shows `BoneCensor relay`.

3. Put that address in the plugin's **Control > Live control > Relay**, and
   give it to the people you control to put in theirs.

`npx wrangler dev` runs it locally, with local storage, for testing.

## Self-hosted (Docker)

```sh
cd relay
docker compose up -d --build
```

It listens on port 8080 and keeps mailboxes in the `relay-data` volume.
Put it behind a reverse proxy that does TLS, and set `TRUST_PROXY: "1"` in
`docker-compose.yml` so its rate limit (60 requests a minute per address,
`RATE_LIMIT`) sees players' addresses rather than the proxy's. With
[Caddy](https://caddyserver.com), for example:

```
relay.example.com {
    reverse_proxy localhost:8080
}
```

Without Docker: `PORT=8080 DATA_DIR=./data node server/server.js`, with
Node 22 or later.

## Testing the plugin against a relay

With a relay running locally, the plugin's tests include one that sends and
fetches codes through it:

```sh
BONECENSOR_RELAY=http://localhost:8080 dotnet test
```
