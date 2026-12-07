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

The protocol is described at the top of [src/relay.rs](src/relay.rs). It's a
small Rust server; `cargo test` runs its tests.

## Running it

With Docker:

```sh
cd relay
docker compose up -d --build
```

It listens on port 8080 and keeps mailboxes in the `relay-data` volume.
The image is just the relay, a few megabytes.

Without Docker, build it with [Rust](https://rustup.rs) and run the binary
it makes, which needs nothing else installed:

```sh
cargo build --release
PORT=8080 DATA_DIR=./data ./target/release/bonecensor-relay
```

Put it behind a reverse proxy that does TLS, and set `TRUST_PROXY: "1"` in
`docker-compose.yml` so its rate limit (60 requests a minute per address,
`RATE_LIMIT`) sees players' addresses rather than the proxy's. It then takes
the **last** `X-Forwarded-For` entry, the one your proxy added; anything before
it was sent by the client and could be made up. So keep the relay's port
reachable only by the proxy (otherwise anyone can send that header directly),
and don't put a second proxy in front that adds its own entry. With
[Caddy](https://caddyserver.com), for example:

```
relay.example.com {
    reverse_proxy localhost:8080
}
```

Then put its address, like `https://relay.example.com`, in the plugin's
**Control > Live control > Relay**, and give it to the people you control
to put in theirs.

A player checking every 5 seconds (the plugin's default) makes 720 requests
an hour while logged in. Each is a small file read, so even the smallest VPS
serves a large group.

## Testing the plugin against a relay

With a relay running locally, the plugin's tests include one that sends and
fetches codes through it:

```sh
BONECENSOR_RELAY=http://localhost:8080 dotnet test
```
